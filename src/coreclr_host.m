#import "coreclr_host.h"
#import "crash_trace.h"
#import "hud_overlay.h"
#import "jit_probe.h"

#import <Foundation/Foundation.h>
#include <dlfcn.h>
#include <mach/mach.h>
#include <mach/vm_statistics.h>
#include <malloc/malloc.h>
#include <pthread.h>

extern void *objc_autoreleasePoolPush(void);
extern void objc_autoreleasePoolPop(void *pool);
#include <stdatomic.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef void (*coreclr_txm_set_jit_pool_fn)(void *rxBase, void *rwBase, size_t poolSize);
typedef void (*coreclr_error_writer_cb)(const char *message);
typedef int (*coreclr_set_error_writer_fn)(coreclr_error_writer_cb error_writer);
typedef int (*coreclr_initialize_fn)(
    const char *exePath,
    const char *appDomainFriendlyName,
    int propertyCount,
    const char **propertyKeys,
    const char **propertyValues,
    void **hostHandle,
    unsigned int *domainId
);
typedef int (*coreclr_create_delegate_fn)(
    void *hostHandle,
    unsigned int domainId,
    const char *entryPointAssemblyName,
    const char *entryPointTypeName,
    const char *entryPointMethodName,
    void **delegate
);

typedef int (*managed_run_core_tests_fn)(void *log_fn_ptr, const char *plugins_dir);
typedef int (*managed_run_monomod_test_fn)(void *log_fn_ptr);
typedef int (*managed_steam_init_fn)(const char *docs_dir, void *log_fn_ptr, void *event_fn_ptr, void *prompt_fn_ptr);
typedef int (*managed_steam_dispatch_fn)(const char *cmd_name, const char *json_args);
typedef int (*managed_tml_prepare_fn)(const char *docs_dir, const char *frameworks_dir, void *log_fn_ptr);
typedef int (*managed_tml_run_fn)(void);

typedef void (*steam_boot_done_cb)(bool ok);
typedef void (*tml_prepare_done_cb)(bool ok);

static atomic_bool g_clr_busy = false;
static bool g_clr_initialized = false;
static bool g_steam_initialized = false;
static bool g_tml_prepared = false;
static void *g_clr_lib = NULL;
static void *g_host_handle = NULL;
static unsigned int g_domain_id = 0;
static coreclr_create_delegate_fn g_create_delegate = NULL;
static NSString *g_plugins_dir = nil;
static NSString *g_frameworks_dir = nil;

static managed_steam_init_fn g_steam_init = NULL;
static managed_steam_dispatch_fn g_steam_dispatch = NULL;
static managed_tml_prepare_fn g_tml_prepare = NULL;
static managed_tml_run_fn g_tml_run = NULL;
static coreclr_steam_event_cb g_steam_event_cb = NULL;
static coreclr_steam_prompt_cb g_steam_prompt_cb = NULL;

typedef void (*tml_mem_pressure_cb)(int level);
static tml_mem_pressure_cb g_mem_pressure_cb = NULL;
static dispatch_source_t g_mem_pressure_source = nil;

__attribute__((visibility("default")))
int tml_get_available_memory_mb(void) {
    return (int)jit_get_available_memory_mb();
}

__attribute__((visibility("default")))
void *tml_autorelease_push(void) {
    return objc_autoreleasePoolPush();
}

__attribute__((visibility("default")))
void tml_autorelease_pop(void *pool) {
    objc_autoreleasePoolPop(pool);
}

__attribute__((visibility("default")))
int tml_trim_native_memory(void) {
    malloc_zone_pressure_relief(NULL, 0);

    uint64_t metal_bytes = 0;
    uint64_t malloc_bytes = 0;
    uint64_t anon_bytes = 0;
    uint64_t other_bytes = 0;
    vm_address_t addr = 0;
    vm_size_t size = 0;
    natural_t depth = 1;
    while (1) {
        vm_region_submap_info_data_64_t info;
        mach_msg_type_number_t count = VM_REGION_SUBMAP_INFO_COUNT_64;
        kern_return_t kr = vm_region_recurse_64(
            mach_task_self(), &addr, &size, &depth,
            (vm_region_recurse_info_t)&info, &count
        );
        if (kr != KERN_SUCCESS) {
            break;
        }
        if (info.is_submap) {
            depth++;
            continue;
        }
        uint64_t dirty = (uint64_t)(info.pages_dirtied + info.pages_swapped_out) * (uint64_t)vm_page_size;
        if (dirty > 0) {
            unsigned int tag = info.user_tag;
            if (tag == VM_MEMORY_IOACCELERATOR || tag == VM_MEMORY_IOSURFACE) {
                metal_bytes += dirty;
            } else if ((tag >= VM_MEMORY_MALLOC && tag <= VM_MEMORY_MALLOC_LARGE_REUSABLE)
#ifdef VM_MEMORY_MALLOC_NANO
                       || tag == VM_MEMORY_MALLOC_NANO
#endif
#ifdef VM_MEMORY_MALLOC_MEDIUM
                       || tag == VM_MEMORY_MALLOC_MEDIUM
#endif
            ) {
                malloc_bytes += dirty;
            } else if (tag == 0) {
                anon_bytes += dirty;
            } else {
                other_bytes += dirty;
            }
        }
        addr += size;
    }

    char vm_msg[256];
    snprintf(
        vm_msg,
        sizeof(vm_msg),
        "[MemVM] dirty+swap: Metal=%llu MB, Malloc=%llu MB, Anon/CLR=%llu MB, Other=%llu MB",
        (unsigned long long)(metal_bytes / (1024ULL * 1024ULL)),
        (unsigned long long)(malloc_bytes / (1024ULL * 1024ULL)),
        (unsigned long long)(anon_bytes / (1024ULL * 1024ULL)),
        (unsigned long long)(other_bytes / (1024ULL * 1024ULL))
    );
    crash_trace_step(vm_msg);

    task_vm_info_data_t vmInfo;
    mach_msg_type_number_t count = TASK_VM_INFO_COUNT;
    if (task_info(mach_task_self(), TASK_VM_INFO, (task_info_t)&vmInfo, &count) == KERN_SUCCESS) {
        return (int)(vmInfo.phys_footprint / (1024ULL * 1024ULL));
    }
    return -1;
}

__attribute__((visibility("default")))
void tml_register_memory_pressure_callback(tml_mem_pressure_cb cb) {
    g_mem_pressure_cb = cb;
    if (!cb || g_mem_pressure_source) {
        return;
    }
    dispatch_queue_t q = dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0);
    g_mem_pressure_source = dispatch_source_create(
        DISPATCH_SOURCE_TYPE_MEMORYPRESSURE,
        0,
        DISPATCH_MEMORYPRESSURE_WARN | DISPATCH_MEMORYPRESSURE_CRITICAL,
        q
    );
    if (!g_mem_pressure_source) {
        return;
    }
    dispatch_source_set_event_handler(g_mem_pressure_source, ^{
        malloc_zone_pressure_relief(NULL, 0);
        unsigned long flags = dispatch_source_get_data(g_mem_pressure_source);
        int level = (flags & DISPATCH_MEMORYPRESSURE_CRITICAL) ? 2 : 1;
        tml_mem_pressure_cb active = g_mem_pressure_cb;
        if (active) {
            active(level);
        }
    });
    dispatch_resume(g_mem_pressure_source);
}

static void coreclr_error_writer(const char *message) {
    char buf[1024];
    snprintf(buf, sizeof(buf), "[CLR ERR] %s", message ? message : "(null)");
    crash_trace_step(buf);
}

static void managed_trace_log(const char *message) {
    crash_trace_step(message ? message : "(null)");
}

static void steam_event_trampoline(const char *event_type, const char *json_payload) {
    coreclr_steam_event_cb cb = g_steam_event_cb;
    if (!cb) {
        return;
    }
    /* Copy UTF-8 buffers before crossing async dispatch boundary. */
    NSString *typeCopy = event_type ? [NSString stringWithUTF8String:event_type] : @"";
    NSString *jsonCopy = json_payload ? [NSString stringWithUTF8String:json_payload] : @"{}";
    if (!typeCopy) typeCopy = @"";
    if (!jsonCopy) jsonCopy = @"{}";

    dispatch_async(dispatch_get_main_queue(), ^{
        coreclr_steam_event_cb activeCb = g_steam_event_cb;
        if (activeCb) {
            activeCb(typeCopy.UTF8String, jsonCopy.UTF8String);
        }
    });
}

static void steam_prompt_trampoline(const char *title, const char *message, int request_id) {
    coreclr_steam_prompt_cb cb = g_steam_prompt_cb;
    if (!cb) {
        return;
    }
    NSString *titleCopy = title ? [NSString stringWithUTF8String:title] : @"Input Required";
    NSString *msgCopy = message ? [NSString stringWithUTF8String:message] : @"";
    if (!titleCopy) titleCopy = @"Input Required";
    if (!msgCopy) msgCopy = @"";

    dispatch_async(dispatch_get_main_queue(), ^{
        coreclr_steam_prompt_cb activeCb = g_steam_prompt_cb;
        if (activeCb) {
            activeCb(titleCopy.UTF8String, msgCopy.UTF8String, request_id);
        }
    });
}

static bool spawn_8mb_thread(void *(*fn)(void *), void *ctx) {
    pthread_attr_t attr;
    if (pthread_attr_init(&attr) != 0) {
        return false;
    }
    pthread_attr_setdetachstate(&attr, PTHREAD_CREATE_DETACHED);
    pthread_attr_setstacksize(&attr, 8 * 1024 * 1024);

    pthread_t tid;
    int rc = pthread_create(&tid, &attr, fn, ctx);
    pthread_attr_destroy(&attr);
    return rc == 0;
}

static NSString *build_tpa_list(NSString *frameworksDir, NSString *dotnetDir, NSUInteger *outCount) {
    NSFileManager *fm = [NSFileManager defaultManager];
    NSMutableArray<NSString *> *paths = [NSMutableArray array];

    NSString *fwCoreLib = [frameworksDir stringByAppendingPathComponent:@"System.Private.CoreLib.dll"];
    BOOL hasFwCoreLib = [fm fileExistsAtPath:fwCoreLib];
    if (hasFwCoreLib) {
        [paths addObject:fwCoreLib];
    }

    NSError *err = nil;
    NSArray<NSString *> *entries = [fm contentsOfDirectoryAtPath:dotnetDir error:&err];
    if (entries) {
        NSArray<NSString *> *sorted = [entries sortedArrayUsingSelector:@selector(compare:)];
        for (NSString *name in sorted) {
            if (![name.lowercaseString hasSuffix:@".dll"]) {
                continue;
            }
            if (hasFwCoreLib && [name caseInsensitiveCompare:@"System.Private.CoreLib.dll"] == NSOrderedSame) {
                continue;
            }
            NSString *full = [dotnetDir stringByAppendingPathComponent:name];
            BOOL isDir = NO;
            if ([fm fileExistsAtPath:full isDirectory:&isDir] && !isDir) {
                [paths addObject:full];
            }
        }
    }
    if (outCount) *outCount = paths.count;
    return [paths componentsJoinedByString:@":"];
}

static bool ensure_coreclr_booted(void) {
    if (g_clr_initialized) {
        return true;
    }

    char msg[1024];
    crash_trace_reset();
    crash_trace_capture_stdio();

    static const struct {
        size_t total_mb;
        size_t clr_mb;
    } kTxmTiers[] = {
        { 128u, 112u },
        { 64u,  56u  },
    };

    size_t total_pool = 0;
    size_t clr_pool = 0;
    size_t tramp_pool = 0;
    void *rx = NULL;
    void *rw = NULL;
    double ms = 0.0;
    char err_buf[512];
    bool acquired = false;

    for (size_t i = 0; i < sizeof(kTxmTiers) / sizeof(kTxmTiers[0]); i++) {
        size_t cand_total = kTxmTiers[i].total_mb * 1024u * 1024u;
        size_t cand_clr = kTxmTiers[i].clr_mb * 1024u * 1024u;
        snprintf(msg, sizeof(msg), "[STEP 1] Acquiring %zu MiB TXM JIT pool via JIT26 + vm_remap...", kTxmTiers[i].total_mb);
        crash_trace_step(msg);
        if (jit_txm_acquire_pool(cand_total, &rx, &rw, &ms, err_buf, sizeof(err_buf))) {
            total_pool = cand_total;
            clr_pool = cand_clr;
            tramp_pool = total_pool - clr_pool;
            acquired = true;
            break;
        }
        crash_trace_step(err_buf);
        if (strstr(err_buf, "NOT ATTACHED") != NULL || strstr(err_buf, "BLOCKED") != NULL) {
            break;
        }
    }

    if (!acquired) {
        crash_trace_step("[CLR] Hint: If you ran 'Test JIT26' earlier, it detached StikDebug. Tap 'Attach StikDebug' first.");
        return false;
    }

    crash_trace_set_txm_range(rx, rw, total_pool);
    snprintf(
        msg,
        sizeof(msg),
        "[STEP 2] Acquired %zu MiB TXM pool in %.1f ms (rx=%p rw=%p; %zu MiB CLR / %zu MiB tramp)",
        total_pool / (1024u * 1024u),
        ms,
        rx,
        rw,
        clr_pool / (1024u * 1024u),
        tramp_pool / (1024u * 1024u)
    );
    crash_trace_step(msg);

    jit_txm_set_trampoline_region((uint8_t *)rx + clr_pool, (uint8_t *)rw + clr_pool, tramp_pool);

    NSBundle *bundle = [NSBundle mainBundle];
    NSString *frameworksDir = bundle.privateFrameworksPath ?: [bundle.bundlePath stringByAppendingPathComponent:@"Frameworks"];
    NSString *resourceDir = bundle.resourcePath ?: bundle.bundlePath;
    NSString *dotnetDir = [resourceDir stringByAppendingPathComponent:@"dotnet"];
    g_frameworks_dir = frameworksDir;
    g_plugins_dir = [dotnetDir stringByAppendingPathComponent:@"plugins"];

    NSString *coreclrPath = [frameworksDir stringByAppendingPathComponent:@"libcoreclr.dylib"];
    snprintf(msg, sizeof(msg), "[STEP 3a] frameworksDir=%s", frameworksDir.UTF8String);
    crash_trace_step(msg);
    snprintf(msg, sizeof(msg), "[STEP 3b] dotnetDir=%s", dotnetDir.UTF8String);
    crash_trace_step(msg);

    if (![[NSFileManager defaultManager] fileExistsAtPath:coreclrPath]) {
        snprintf(msg, sizeof(msg), "[CLR] Missing %s", coreclrPath.UTF8String);
        crash_trace_step(msg);
        return false;
    }

    NSString *probeDll = [dotnetDir stringByAppendingPathComponent:@"ManagedProbe.dll"];
    if (![[NSFileManager defaultManager] fileExistsAtPath:probeDll]) {
        snprintf(msg, sizeof(msg), "[CLR] Missing %s", probeDll.UTF8String);
        crash_trace_step(msg);
        return false;
    }

    snprintf(msg, sizeof(msg), "[STEP 3c] dlopen(%s)...", coreclrPath.UTF8String);
    crash_trace_step(msg);

    g_clr_lib = dlopen(coreclrPath.UTF8String, RTLD_NOW | RTLD_GLOBAL);
    if (!g_clr_lib) {
        snprintf(msg, sizeof(msg), "[CLR] dlopen(libcoreclr.dylib) failed: %s", dlerror());
        crash_trace_step(msg);
        return false;
    }

    snprintf(msg, sizeof(msg), "[STEP 4] dlopen succeeded handle=%p", g_clr_lib);
    crash_trace_step(msg);

    coreclr_txm_set_jit_pool_fn set_pool = (coreclr_txm_set_jit_pool_fn)dlsym(g_clr_lib, "coreclr_txm_set_jit_pool");
    coreclr_set_error_writer_fn set_err_writer = (coreclr_set_error_writer_fn)dlsym(g_clr_lib, "coreclr_set_error_writer");
    coreclr_initialize_fn clr_init = (coreclr_initialize_fn)dlsym(g_clr_lib, "coreclr_initialize");
    g_create_delegate = (coreclr_create_delegate_fn)dlsym(g_clr_lib, "coreclr_create_delegate");

    snprintf(
        msg,
        sizeof(msg),
        "[STEP 5] dlsym: set_pool=%p set_err=%p init=%p create_del=%p",
        (void *)set_pool,
        (void *)set_err_writer,
        (void *)clr_init,
        (void *)g_create_delegate
    );
    crash_trace_step(msg);

    if (!set_pool || !clr_init || !g_create_delegate) {
        crash_trace_step("[CLR] Missing required CoreCLR symbol(s)!");
        return false;
    }

    set_pool(rx, rw, clr_pool);
    if (set_err_writer) {
        set_err_writer(coreclr_error_writer);
    }

    size_t avail_mb = jit_get_available_memory_mb();
    size_t gc_limit_mb = 2816u;
    if (avail_mb >= 4096u) {
        // Reserve ~62% of unified iPad RAM for Metal textures, FAudio buffers, and native libs
        // when running large 30+ mod packs (Calamity + Infernum + Thorium + MagicStorage).
        gc_limit_mb = (avail_mb * 38u) / 100u;
        if (gc_limit_mb < 2560u) gc_limit_mb = 2560u;
        if (gc_limit_mb > 3200u) gc_limit_mb = 3200u;
        gc_limit_mb &= ~(size_t)63u;
    } else if (avail_mb > 0) {
        gc_limit_mb = (avail_mb * 45u) / 100u;
        if (gc_limit_mb < 1024u) gc_limit_mb = 1024u;
        if (gc_limit_mb > 2304u) gc_limit_mb = 2304u;
        gc_limit_mb &= ~(size_t)63u;
    }
    uint64_t gc_limit_bytes = (uint64_t)gc_limit_mb * 1024ULL * 1024ULL;
    char gc_limit_hex[32];
    snprintf(gc_limit_hex, sizeof(gc_limit_hex), "0x%llx", (unsigned long long)gc_limit_bytes);

    setenv("DOTNET_EnableDiagnostics", "0", 1);
    setenv("DOTNET_EnableWriteXorExecute", "1", 1);
    setenv("DOTNET_GCHeapHardLimit", gc_limit_hex, 1);
    setenv("DOTNET_gcServer", "0", 1);
    setenv("DOTNET_gcConcurrent", "1", 1);
    setenv("DOTNET_GCConserveMemory", "9", 1);
    setenv("DOTNET_gcTrimCommitOnLowMemory", "1", 1);
    setenv("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", "0", 1);
    setenv("DOTNET_ReadyToRun", "0", 1);
    setenv("DOTNET_TieredCompilation", "0", 1);
    setenv("DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK", "1", 1);
    // CoreCLR defaults Apple worker/ThreadPool stacks to 1.5 MiB, which can overflow
    // during deep modded worldgen recursion (e.g., Infernum/Calamity TileFrame cascades).
    // Value is hexadecimal bytes (0x400000 = 4 MiB; virtual reservation, faulted on demand).
    setenv("DOTNET_Thread_DefaultStackSize", "400000", 1);
    snprintf(
        msg,
        sizeof(msg),
        "[STEP 6] TXM pool set, error writer set, GC limit=%zu MiB (avail=%zu MiB, concurrent workstation GC, conserve=9, trim=1, stack=4 MiB).",
        gc_limit_mb,
        avail_mb
    );
    crash_trace_step(msg);

    NSUInteger tpaCount = 0;
    NSString *tpaList = build_tpa_list(frameworksDir, dotnetDir, &tpaCount);
    NSString *nativeSearchDirs = [NSString stringWithFormat:@"%@:%@", frameworksDir, dotnetDir];
    const char *exePath = bundle.executablePath.UTF8String ?: "tModLoaderProbe";

    snprintf(msg, sizeof(msg), "[STEP 7] TPA=%lu assemblies, exePath=%s", (unsigned long)tpaCount, exePath);
    crash_trace_step(msg);

    const char *keys[] = {
        "TRUSTED_PLATFORM_ASSEMBLIES",
        "APP_PATHS",
        "NATIVE_DLL_SEARCH_DIRECTORIES",
        "System.Runtime.EnableWriteXorExecute"
    };
    const char *values[] = {
        tpaList.UTF8String,
        dotnetDir.UTF8String,
        nativeSearchDirs.UTF8String,
        "1"
    };

    crash_trace_step("[STEP 8] Calling coreclr_initialize...");
    int hr = clr_init(
        exePath,
        "tModLoaderProbe",
        4,
        keys,
        values,
        &g_host_handle,
        &g_domain_id
    );
    snprintf(msg, sizeof(msg), "[STEP 9] coreclr_initialize returned hr=0x%08x (domain=%u)", (unsigned)hr, g_domain_id);
    crash_trace_step(msg);

    if (hr < 0) {
        return false;
    }

    g_clr_initialized = true;
    return true;
}

static bool ensure_steam_bridge_initialized(void) {
    if (!g_clr_initialized || !g_create_delegate) {
        return false;
    }

    char msg[256];
    if (!g_steam_init) {
        void *initPtr = NULL;
        int hr = g_create_delegate(
            g_host_handle,
            g_domain_id,
            "ManagedProbe",
            "ManagedProbe.SteamBridge",
            "Initialize",
            &initPtr
        );
        if (hr < 0 || !initPtr) {
            snprintf(msg, sizeof(msg), "[SteamBridge] create_delegate(Initialize) failed: hr=0x%08x", (unsigned)hr);
            crash_trace_step(msg);
            return false;
        }
        g_steam_init = (managed_steam_init_fn)initPtr;
    }

    if (!g_steam_dispatch) {
        void *dispPtr = NULL;
        int hr = g_create_delegate(
            g_host_handle,
            g_domain_id,
            "ManagedProbe",
            "ManagedProbe.SteamBridge",
            "DispatchCommand",
            &dispPtr
        );
        if (hr < 0 || !dispPtr) {
            snprintf(msg, sizeof(msg), "[SteamBridge] create_delegate(DispatchCommand) failed: hr=0x%08x", (unsigned)hr);
            crash_trace_step(msg);
            return false;
        }
        g_steam_dispatch = (managed_steam_dispatch_fn)dispPtr;
    }

    char os_ver[64];
    char docs_dir[1024];
    hud_get_ios_info(os_ver, sizeof(os_ver), docs_dir, sizeof(docs_dir));

    int rc = g_steam_init(
        docs_dir,
        (void *)&managed_trace_log,
        (void *)&steam_event_trampoline,
        (void *)&steam_prompt_trampoline
    );
    if (rc != 0) {
        snprintf(msg, sizeof(msg), "[SteamBridge] Initialize returned %d", rc);
        crash_trace_step(msg);
        return false;
    }

    g_steam_initialized = true;
    return true;
}

static void *boot_coreclr_worker(void *arg) {
    (void)arg;
    @autoreleasepool {
        char msg[256];
        bool already = g_clr_initialized;
        if (!ensure_coreclr_booted()) {
            atomic_store(&g_clr_busy, false);
            return NULL;
        }
        if (already) {
            crash_trace_step("[STEP 0] CoreCLR already initialized. Running ManagedProbe core tests...");
        }

        crash_trace_step("[STEP 10] Calling coreclr_create_delegate(RunCoreTests)...");
        void *del_ptr = NULL;
        int hr = g_create_delegate(
            g_host_handle,
            g_domain_id,
            "ManagedProbe",
            "ManagedProbe.ProbeEntry",
            "RunCoreTests",
            &del_ptr
        );
        if (hr < 0 || !del_ptr) {
            snprintf(msg, sizeof(msg), "[CLR] coreclr_create_delegate(RunCoreTests) failed: hr=0x%08x", (unsigned)hr);
            crash_trace_step(msg);
            atomic_store(&g_clr_busy, false);
            return NULL;
        }

        crash_trace_step("[STEP 11] Invoking ManagedProbe.RunCoreTests...");
        managed_run_core_tests_fn run_tests = (managed_run_core_tests_fn)del_ptr;
        int rc = run_tests((void *)&managed_trace_log, g_plugins_dir.UTF8String);
        snprintf(msg, sizeof(msg), "[STEP 12] ManagedProbe.RunCoreTests returned %d", rc);
        crash_trace_step(msg);
    }

    atomic_store(&g_clr_busy, false);
    return NULL;
}

static void *test_monomod_worker(void *arg) {
    (void)arg;
    @autoreleasepool {
        char msg[256];
        if (!g_clr_initialized || !g_create_delegate) {
            hud_log("[MonoMod] CoreCLR is not booted yet. Tap 'Boot CoreCLR' first.");
            atomic_store(&g_clr_busy, false);
            return NULL;
        }

        crash_trace_step("[MonoMod STEP 1] Resolving RunMonoModTest delegate...");
        void *del_ptr = NULL;
        int hr = g_create_delegate(
            g_host_handle,
            g_domain_id,
            "ManagedProbe",
            "ManagedProbe.ProbeEntry",
            "RunMonoModTest",
            &del_ptr
        );
        if (hr < 0 || !del_ptr) {
            snprintf(msg, sizeof(msg), "[MonoMod] coreclr_create_delegate(RunMonoModTest) failed: hr=0x%08x", (unsigned)hr);
            crash_trace_step(msg);
            atomic_store(&g_clr_busy, false);
            return NULL;
        }

        crash_trace_step("[MonoMod STEP 2] Invoking ManagedProbe.RunMonoModTest...");
        managed_run_monomod_test_fn run_mm = (managed_run_monomod_test_fn)del_ptr;
        int rc = run_mm((void *)&managed_trace_log);
        snprintf(msg, sizeof(msg), "[MonoMod STEP 3] ManagedProbe.RunMonoModTest returned %d", rc);
        crash_trace_step(msg);
    }

    atomic_store(&g_clr_busy, false);
    return NULL;
}

static void *boot_and_init_steam_worker(void *arg) {
    steam_boot_done_cb done_cb = (steam_boot_done_cb)arg;
    bool ok = false;
    @autoreleasepool {
        if (ensure_coreclr_booted()) {
            ok = ensure_steam_bridge_initialized();
        }
    }

    atomic_store(&g_clr_busy, false);
    if (done_cb) {
        dispatch_async(dispatch_get_main_queue(), ^{
            done_cb(ok);
        });
    }
    return NULL;
}

static bool ensure_tml_host_prepared(void) {
    if (!g_clr_initialized || !g_create_delegate) {
        return false;
    }
    if (g_tml_prepared && g_tml_run) {
        return true;
    }

    char msg[256];
    if (!g_tml_prepare) {
        void *prepPtr = NULL;
        int hr = g_create_delegate(
            g_host_handle,
            g_domain_id,
            "ManagedProbe",
            "ManagedProbe.TmlIosHost",
            "Prepare",
            &prepPtr
        );
        if (hr < 0 || !prepPtr) {
            snprintf(msg, sizeof(msg), "[TmlHost] create_delegate(Prepare) failed: hr=0x%08x", (unsigned)hr);
            crash_trace_step(msg);
            return false;
        }
        g_tml_prepare = (managed_tml_prepare_fn)prepPtr;
    }

    if (!g_tml_run) {
        void *runPtr = NULL;
        int hr = g_create_delegate(
            g_host_handle,
            g_domain_id,
            "ManagedProbe",
            "ManagedProbe.TmlIosHost",
            "RunOnMainThread",
            &runPtr
        );
        if (hr < 0 || !runPtr) {
            snprintf(msg, sizeof(msg), "[TmlHost] create_delegate(RunOnMainThread) failed: hr=0x%08x", (unsigned)hr);
            crash_trace_step(msg);
            return false;
        }
        g_tml_run = (managed_tml_run_fn)runPtr;
    }

    char os_ver[64];
    char docs_dir[1024];
    hud_get_ios_info(os_ver, sizeof(os_ver), docs_dir, sizeof(docs_dir));

    int rc = g_tml_prepare(
        docs_dir,
        g_frameworks_dir.UTF8String ?: "",
        (void *)&managed_trace_log
    );
    if (rc != 0) {
        snprintf(msg, sizeof(msg), "[TmlHost] Prepare returned %d", rc);
        crash_trace_step(msg);
        return false;
    }

    g_tml_prepared = true;
    return true;
}

static void *prepare_tml_worker(void *arg) {
    tml_prepare_done_cb done_cb = (tml_prepare_done_cb)arg;
    bool ok = false;
    @autoreleasepool {
        if (ensure_coreclr_booted()) {
            ok = ensure_tml_host_prepared();
        }
    }

    atomic_store(&g_clr_busy, false);
    if (done_cb) {
        dispatch_async(dispatch_get_main_queue(), ^{
            done_cb(ok);
        });
    }
    return NULL;
}

bool coreclr_host_is_ready(void) {
    return g_clr_initialized;
}

void coreclr_host_set_steam_callbacks(coreclr_steam_event_cb on_event, coreclr_steam_prompt_cb on_prompt) {
    g_steam_event_cb = on_event;
    g_steam_prompt_cb = on_prompt;
}

void coreclr_host_boot_async(void) {
    bool expected = false;
    if (!atomic_compare_exchange_strong(&g_clr_busy, &expected, true)) {
        hud_log("[CLR] Another CoreCLR task is already running...");
        return;
    }
    if (!spawn_8mb_thread(boot_coreclr_worker, NULL)) {
        atomic_store(&g_clr_busy, false);
        hud_log("[CLR] Failed to spawn 8 MiB CoreCLR worker thread.");
    }
}

void coreclr_host_test_monomod_async(void) {
    bool expected = false;
    if (!atomic_compare_exchange_strong(&g_clr_busy, &expected, true)) {
        hud_log("[MonoMod] Another CoreCLR task is already running...");
        return;
    }
    if (!spawn_8mb_thread(test_monomod_worker, NULL)) {
        atomic_store(&g_clr_busy, false);
        hud_log("[MonoMod] Failed to spawn 8 MiB MonoMod worker thread.");
    }
}

void coreclr_host_boot_and_init_steam_async(void (*on_done)(bool ok)) {
    if (g_clr_initialized && g_steam_initialized && g_steam_dispatch) {
        dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{
            bool ok = ensure_steam_bridge_initialized();
            if (on_done) {
                dispatch_async(dispatch_get_main_queue(), ^{
                    on_done(ok);
                });
            }
        });
        return;
    }

    bool expected = false;
    if (!atomic_compare_exchange_strong(&g_clr_busy, &expected, true)) {
        hud_log("[Steam] CoreCLR worker is busy; retrying shortly...");
        if (on_done) {
            dispatch_async(dispatch_get_main_queue(), ^{
                on_done(false);
            });
        }
        return;
    }

    if (!spawn_8mb_thread(boot_and_init_steam_worker, (void *)on_done)) {
        atomic_store(&g_clr_busy, false);
        hud_log("[Steam] Failed to spawn 8 MiB SteamBridge worker thread.");
        if (on_done) {
            dispatch_async(dispatch_get_main_queue(), ^{
                on_done(false);
            });
        }
    }
}

void coreclr_host_steam_command(const char *cmd, const char *json_args) {
    if (!g_clr_initialized || !g_steam_initialized || !g_steam_dispatch) {
        hud_log("[SteamBridge] Runtime is not ready yet. Boot CoreCLR / attach StikDebug first.");
        return;
    }

    NSString *cmdCopy = cmd ? [NSString stringWithUTF8String:cmd] : @"";
    NSString *argsCopy = json_args ? [NSString stringWithUTF8String:json_args] : @"{}";
    if (!cmdCopy) cmdCopy = @"";
    if (!argsCopy) argsCopy = @"{}";

    dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{
        managed_steam_dispatch_fn dispatchFn = g_steam_dispatch;
        if (dispatchFn) {
            dispatchFn(cmdCopy.UTF8String, argsCopy.UTF8String);
        }
    });
}

void coreclr_host_prepare_tml_async(void (*on_done)(bool ok)) {
    if (g_clr_initialized && g_tml_prepared && g_tml_run) {
        if (on_done) {
            dispatch_async(dispatch_get_main_queue(), ^{
                on_done(true);
            });
        }
        return;
    }

    bool expected = false;
    if (!atomic_compare_exchange_strong(&g_clr_busy, &expected, true)) {
        hud_log("[TML] CoreCLR worker is busy; wait for active task to finish.");
        if (on_done) {
            dispatch_async(dispatch_get_main_queue(), ^{
                on_done(false);
            });
        }
        return;
    }

    if (!spawn_8mb_thread(prepare_tml_worker, (void *)on_done)) {
        atomic_store(&g_clr_busy, false);
        hud_log("[TML] Failed to spawn 8 MiB tModLoader prepare thread.");
        if (on_done) {
            dispatch_async(dispatch_get_main_queue(), ^{
                on_done(false);
            });
        }
    }
}

int coreclr_host_run_tml_on_main_thread(void) {
    if (!g_clr_initialized || !g_tml_prepared || !g_tml_run) {
        crash_trace_step("[TML] ERROR: coreclr_host_run_tml_on_main_thread called before prepare.");
        return -1;
    }
    return g_tml_run();
}

__attribute__((used, visibility("default")))
int tml_probe_https(const char *url_cstr, char *out_buf, int out_buf_len) {
    if (!out_buf || out_buf_len <= 0) {
        return -1;
    }
    out_buf[0] = '\0';
    if (!url_cstr || url_cstr[0] == '\0') {
        snprintf(out_buf, (size_t)out_buf_len, "Invalid URL (null or empty)");
        return -1;
    }

    @autoreleasepool {
        NSString *urlStr = [NSString stringWithUTF8String:url_cstr];
        NSURL *url = urlStr ? [NSURL URLWithString:urlStr] : nil;
        if (!url) {
            snprintf(out_buf, (size_t)out_buf_len, "Invalid URL");
            return -1;
        }

        NSURLSessionConfiguration *cfg = [NSURLSessionConfiguration ephemeralSessionConfiguration];
        cfg.timeoutIntervalForRequest = 6.0;
        cfg.timeoutIntervalForResource = 6.0;

        NSURLSession *session = [NSURLSession sessionWithConfiguration:cfg];
        dispatch_semaphore_t sem = dispatch_semaphore_create(0);
        __block int rc = -1;
        __block NSString *resultDesc = @"Unknown";
        CFAbsoluteTime start = CFAbsoluteTimeGetCurrent();

        NSURLSessionDataTask *task = [session dataTaskWithURL:url completionHandler:^(NSData *data, NSURLResponse *response, NSError *error) {
            double elapsedMs = (CFAbsoluteTimeGetCurrent() - start) * 1000.0;
            if (error) {
                rc = -1;
                resultDesc = [NSString stringWithFormat:@"ERR domain=%@ code=%ld %@ (%.0f ms)",
                    error.domain ?: @"?",
                    (long)error.code,
                    error.localizedDescription ?: @"",
                    elapsedMs];
            } else if ([response isKindOfClass:[NSHTTPURLResponse class]]) {
                NSHTTPURLResponse *httpResp = (NSHTTPURLResponse *)response;
                rc = (int)httpResp.statusCode;
                resultDesc = [NSString stringWithFormat:@"HTTP %ld (%lu bytes) in %.0f ms",
                    (long)httpResp.statusCode,
                    (unsigned long)data.length,
                    elapsedMs];
            } else {
                rc = -1;
                resultDesc = [NSString stringWithFormat:@"Non-HTTP response (%lu bytes) in %.0f ms",
                    (unsigned long)data.length,
                    elapsedMs];
            }
            dispatch_semaphore_signal(sem);
        }];
        [task resume];

        long waitRes = dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, (int64_t)(7LL * NSEC_PER_SEC)));
        if (waitRes != 0) {
            [session invalidateAndCancel];
            snprintf(out_buf, (size_t)out_buf_len, "TIMEOUT (7000 ms)");
            return -1;
        }

        [session finishTasksAndInvalidate];
        const char *descUtf8 = resultDesc.UTF8String;
        snprintf(out_buf, (size_t)out_buf_len, "%s", descUtf8 ? descUtf8 : "");
        return rc;
    }
}
