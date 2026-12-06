#import "coreclr_host.h"
#import "hud_overlay.h"
#import "jit_probe.h"

#import <Foundation/Foundation.h>
#include <dlfcn.h>
#include <pthread.h>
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

static atomic_bool g_clr_busy = false;
static bool g_clr_initialized = false;
static void *g_clr_lib = NULL;
static void *g_host_handle = NULL;
static unsigned int g_domain_id = 0;
static coreclr_create_delegate_fn g_create_delegate = NULL;
static NSString *g_plugins_dir = nil;

static void coreclr_error_writer(const char *message) {
    char buf[1024];
    snprintf(buf, sizeof(buf), "[CLR ERR] %s", message ? message : "(null)");
    hud_log(buf);
}

static bool spawn_8mb_thread(void *(*fn)(void *)) {
    pthread_attr_t attr;
    if (pthread_attr_init(&attr) != 0) {
        return false;
    }
    pthread_attr_setdetachstate(&attr, PTHREAD_CREATE_DETACHED);
    pthread_attr_setstacksize(&attr, 8 * 1024 * 1024);

    pthread_t tid;
    int rc = pthread_create(&tid, &attr, fn, NULL);
    pthread_attr_destroy(&attr);
    return rc == 0;
}

static NSString *build_tpa_list(NSString *dotnetDir, NSUInteger *outCount) {
    NSFileManager *fm = [NSFileManager defaultManager];
    NSError *err = nil;
    NSArray<NSString *> *entries = [fm contentsOfDirectoryAtPath:dotnetDir error:&err];
    if (!entries) {
        if (outCount) *outCount = 0;
        return @"";
    }

    NSArray<NSString *> *sorted = [entries sortedArrayUsingSelector:@selector(compare:)];
    NSMutableArray<NSString *> *paths = [NSMutableArray arrayWithCapacity:sorted.count];
    for (NSString *name in sorted) {
        if (![name.lowercaseString hasSuffix:@".dll"]) {
            continue;
        }
        NSString *full = [dotnetDir stringByAppendingPathComponent:name];
        BOOL isDir = NO;
        if ([fm fileExistsAtPath:full isDirectory:&isDir] && !isDir) {
            [paths addObject:full];
        }
    }
    if (outCount) *outCount = paths.count;
    return [paths componentsJoinedByString:@":"];
}

static void *boot_coreclr_worker(void *arg) {
    (void)arg;
    @autoreleasepool {
        if (g_clr_initialized) {
            hud_log("[CLR] CoreCLR is already initialized. Running ManagedProbe core tests...");
        } else {
            const size_t total_pool = 64u * 1024u * 1024u;
            const size_t clr_pool = 56u * 1024u * 1024u;
            const size_t tramp_pool = total_pool - clr_pool;

            void *rx = NULL;
            void *rw = NULL;
            double ms = 0.0;
            char err_buf[512];

            hud_log("[CLR] Acquiring 64 MiB TXM JIT pool via JIT26 + vm_remap...");
            if (!jit_txm_acquire_pool(total_pool, &rx, &rw, &ms, err_buf, sizeof(err_buf))) {
                hud_log(err_buf);
                hud_log("[CLR] Hint: If you ran 'Test JIT26' earlier, it detached StikDebug. Tap 'Attach StikDebug' first.");
                atomic_store(&g_clr_busy, false);
                return NULL;
            }

            char msg[512];
            snprintf(
                msg,
                sizeof(msg),
                "[CLR] Acquired 64 MiB TXM pool in %.1f ms (rx=%p rw=%p; 56 MiB CLR / 8 MiB tramp)",
                ms,
                rx,
                rw
            );
            hud_log(msg);

            jit_txm_set_trampoline_region((uint8_t *)rx + clr_pool, (uint8_t *)rw + clr_pool, tramp_pool);

            NSBundle *bundle = [NSBundle mainBundle];
            NSString *frameworksDir = bundle.privateFrameworksPath ?: [bundle.bundlePath stringByAppendingPathComponent:@"Frameworks"];
            NSString *resourceDir = bundle.resourcePath ?: bundle.bundlePath;
            NSString *dotnetDir = [resourceDir stringByAppendingPathComponent:@"dotnet"];
            g_plugins_dir = [dotnetDir stringByAppendingPathComponent:@"plugins"];

            NSString *coreclrPath = [frameworksDir stringByAppendingPathComponent:@"libcoreclr.dylib"];
            if (![[NSFileManager defaultManager] fileExistsAtPath:coreclrPath]) {
                snprintf(msg, sizeof(msg), "[CLR] Missing %s", coreclrPath.UTF8String);
                hud_log(msg);
                atomic_store(&g_clr_busy, false);
                return NULL;
            }

            NSString *probeDll = [dotnetDir stringByAppendingPathComponent:@"ManagedProbe.dll"];
            if (![[NSFileManager defaultManager] fileExistsAtPath:probeDll]) {
                snprintf(msg, sizeof(msg), "[CLR] Missing %s", probeDll.UTF8String);
                hud_log(msg);
                atomic_store(&g_clr_busy, false);
                return NULL;
            }

            g_clr_lib = dlopen(coreclrPath.UTF8String, RTLD_NOW | RTLD_GLOBAL);
            if (!g_clr_lib) {
                snprintf(msg, sizeof(msg), "[CLR] dlopen(libcoreclr.dylib) failed: %s", dlerror());
                hud_log(msg);
                atomic_store(&g_clr_busy, false);
                return NULL;
            }

            coreclr_txm_set_jit_pool_fn set_pool = (coreclr_txm_set_jit_pool_fn)dlsym(g_clr_lib, "coreclr_txm_set_jit_pool");
            coreclr_set_error_writer_fn set_err_writer = (coreclr_set_error_writer_fn)dlsym(g_clr_lib, "coreclr_set_error_writer");
            coreclr_initialize_fn clr_init = (coreclr_initialize_fn)dlsym(g_clr_lib, "coreclr_initialize");
            g_create_delegate = (coreclr_create_delegate_fn)dlsym(g_clr_lib, "coreclr_create_delegate");

            if (!set_pool || !clr_init || !g_create_delegate) {
                snprintf(
                    msg,
                    sizeof(msg),
                    "[CLR] Missing CoreCLR symbol(s): set_pool=%p init=%p create_del=%p",
                    (void *)set_pool,
                    (void *)clr_init,
                    (void *)g_create_delegate
                );
                hud_log(msg);
                atomic_store(&g_clr_busy, false);
                return NULL;
            }

            set_pool(rx, rw, clr_pool);
            if (set_err_writer) {
                set_err_writer(coreclr_error_writer);
            }

            setenv("DOTNET_EnableDiagnostics", "0", 1);
            setenv("DOTNET_EnableWriteXorExecute", "1", 1);
            setenv("DOTNET_GCHeapHardLimit", "0x100000000", 1);
            setenv("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", "0", 1);

            NSUInteger tpaCount = 0;
            NSString *tpaList = build_tpa_list(dotnetDir, &tpaCount);
            NSString *nativeSearchDirs = [NSString stringWithFormat:@"%@:%@", frameworksDir, dotnetDir];
            const char *exePath = bundle.executablePath.UTF8String ?: "tModLoaderProbe";

            snprintf(msg, sizeof(msg), "[CLR] Initializing CoreCLR (TPA=%lu assemblies)...", (unsigned long)tpaCount);
            hud_log(msg);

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

            int hr = clr_init(
                exePath,
                "tModLoaderProbe",
                4,
                keys,
                values,
                &g_host_handle,
                &g_domain_id
            );
            if (hr < 0) {
                snprintf(msg, sizeof(msg), "[CLR] coreclr_initialize FAILED: hr=0x%08x", (unsigned)hr);
                hud_log(msg);
                atomic_store(&g_clr_busy, false);
                return NULL;
            }

            g_clr_initialized = true;
            snprintf(msg, sizeof(msg), "[CLR] coreclr_initialize PASS! domainId=%u", g_domain_id);
            hud_log(msg);
        }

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
            char msg[256];
            snprintf(msg, sizeof(msg), "[CLR] coreclr_create_delegate(RunCoreTests) failed: hr=0x%08x", (unsigned)hr);
            hud_log(msg);
            atomic_store(&g_clr_busy, false);
            return NULL;
        }

        managed_run_core_tests_fn run_tests = (managed_run_core_tests_fn)del_ptr;
        int rc = run_tests((void *)&hud_log, g_plugins_dir.UTF8String);
        char msg[128];
        snprintf(msg, sizeof(msg), "[CLR] ManagedProbe.RunCoreTests returned %d", rc);
        hud_log(msg);
    }

    atomic_store(&g_clr_busy, false);
    return NULL;
}

static void *test_monomod_worker(void *arg) {
    (void)arg;
    @autoreleasepool {
        if (!g_clr_initialized || !g_create_delegate) {
            hud_log("[MonoMod] CoreCLR is not booted yet. Tap 'Boot CoreCLR' first.");
            atomic_store(&g_clr_busy, false);
            return NULL;
        }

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
            char msg[256];
            snprintf(msg, sizeof(msg), "[MonoMod] coreclr_create_delegate(RunMonoModTest) failed: hr=0x%08x", (unsigned)hr);
            hud_log(msg);
            atomic_store(&g_clr_busy, false);
            return NULL;
        }

        managed_run_monomod_test_fn run_mm = (managed_run_monomod_test_fn)del_ptr;
        int rc = run_mm((void *)&hud_log);
        char msg[128];
        snprintf(msg, sizeof(msg), "[MonoMod] ManagedProbe.RunMonoModTest returned %d", rc);
        hud_log(msg);
    }

    atomic_store(&g_clr_busy, false);
    return NULL;
}

void coreclr_host_boot_async(void) {
    bool expected = false;
    if (!atomic_compare_exchange_strong(&g_clr_busy, &expected, true)) {
        hud_log("[CLR] Another CoreCLR task is already running...");
        return;
    }
    if (!spawn_8mb_thread(boot_coreclr_worker)) {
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
    if (!spawn_8mb_thread(test_monomod_worker)) {
        atomic_store(&g_clr_busy, false);
        hud_log("[MonoMod] Failed to spawn 8 MiB MonoMod worker thread.");
    }
}
