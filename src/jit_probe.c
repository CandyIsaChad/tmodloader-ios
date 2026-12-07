#include "jit_probe.h"

#include <dlfcn.h>
#include <errno.h>
#include <libkern/OSCacheControl.h>
#include <mach/mach.h>
#include <mach/vm_map.h>
#include <os/proc.h>
#include <pthread.h>
#include <signal.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/sysctl.h>
#include <sys/ucontext.h>
#include <time.h>
#include <unistd.h>

#define CS_OPS_STATUS 0
#define CS_DEBUGGED 0x10000000u

extern int csops(pid_t pid, unsigned int ops, void *useraddr, size_t usersize);

static pthread_mutex_t g_txm_mutex = PTHREAD_MUTEX_INITIALIZER;
static void *g_pool_rx = NULL;
static void *g_pool_rw = NULL;
static size_t g_pool_size = 0;

static void *g_tramp_rx = NULL;
static void *g_tramp_rw = NULL;
static size_t g_tramp_size = 0;
static size_t g_tramp_offset = 0;

bool jit_get_cs_status(uint32_t *out_flags) {
    uint32_t flags = 0;
    if (csops(getpid(), CS_OPS_STATUS, &flags, sizeof(flags)) == 0) {
        if (out_flags) {
            *out_flags = flags;
        }
        return true;
    }
    if (out_flags) {
        *out_flags = 0;
    }
    return false;
}

size_t jit_get_available_memory_mb(void) {
    return os_proc_available_memory() / (1024 * 1024);
}

void jit_get_machine_model(char *buf, size_t len) {
    if (!buf || len == 0) {
        return;
    }
    size_t sz = len;
    if (sysctlbyname("hw.machine", buf, &sz, NULL, 0) != 0) {
        snprintf(buf, len, "unknown");
    }
}

#if defined(__aarch64__)
__attribute__((noinline, optnone, naked))
static void JIT26Detach(void) {
    __asm__ volatile(
        "mov x16, #0\n"
        "brk #0xf00d\n"
        "ret\n"
    );
}

__attribute__((noinline, optnone, naked))
static void *JIT26PrepareRegion(void *address, size_t length) {
    __asm__ volatile(
        "mov x16, #1\n"
        "brk #0xf00d\n"
        "ret\n"
    );
}

static volatile sig_atomic_t g_expecting_jit_trap = 0;
static volatile sig_atomic_t g_jit_trap_caught = 0;

static void jit_sigtrap_handler(int sig, siginfo_t *info, void *uctx) {
    (void)sig;
    (void)info;
    if (g_expecting_jit_trap) {
        g_jit_trap_caught = 1;
        ucontext_t *uc = (ucontext_t *)uctx;
        uc->uc_mcontext->__ss.__pc += 4;
        uc->uc_mcontext->__ss.__x[0] = 0;
        return;
    }
    signal(SIGTRAP, SIG_DFL);
    raise(SIGTRAP);
}

static double elapsed_ms(struct timespec a, struct timespec b) {
    double sec = (double)(b.tv_sec - a.tv_sec);
    double nsec = (double)(b.tv_nsec - a.tv_nsec);
    return sec * 1000.0 + nsec / 1000000.0;
}

static bool jit26_prepare_and_remap(
    size_t pool_size,
    bool call_detach,
    void **out_rx,
    void **out_rw,
    double *out_ms,
    int *out_detach_trap,
    char *err_buf,
    size_t err_len
) {
    uint32_t flags = 0;
    if (!jit_get_cs_status(&flags) || (flags & CS_DEBUGGED) == 0) {
        snprintf(
            err_buf,
            err_len,
            "JIT26 BLOCKED: CS_DEBUGGED is NOT set (csops=0x%08x). Tap 'Attach StikDebug' or enable StikDebug universal.js in LiveContainer first.",
            flags
        );
        return false;
    }

    struct sigaction sa;
    struct sigaction old_sa;
    memset(&sa, 0, sizeof(sa));
    sa.sa_sigaction = jit_sigtrap_handler;
    sigemptyset(&sa.sa_mask);
    sa.sa_flags = SA_SIGINFO;
    sigaction(SIGTRAP, &sa, &old_sa);

    struct timespec t0, t1;
    clock_gettime(CLOCK_MONOTONIC, &t0);

    g_jit_trap_caught = 0;
    g_expecting_jit_trap = 1;
    void *rx = JIT26PrepareRegion(NULL, pool_size);
    g_expecting_jit_trap = 0;

    clock_gettime(CLOCK_MONOTONIC, &t1);

    if (g_jit_trap_caught) {
        sigaction(SIGTRAP, &old_sa, NULL);
        snprintf(
            err_buf,
            err_len,
            "JIT26 NOT ATTACHED (SIGTRAP caught cleanly): StikDebug universal.js is not actively listening. Tap 'Attach StikDebug' or select universal.js in LiveContainer's JIT settings."
        );
        return false;
    }

    if (rx == NULL || rx == MAP_FAILED) {
        sigaction(SIGTRAP, &old_sa, NULL);
        snprintf(
            err_buf,
            err_len,
            "JIT26 FAIL: JIT26PrepareRegion(NULL, %zu) returned %p",
            pool_size,
            rx
        );
        return false;
    }

    vm_address_t rw_addr = 0;
    vm_prot_t cur_prot = VM_PROT_NONE;
    vm_prot_t max_prot = VM_PROT_NONE;
    kern_return_t kr = vm_remap(
        mach_task_self(),
        &rw_addr,
        pool_size,
        0,
        VM_FLAGS_ANYWHERE,
        mach_task_self(),
        (vm_address_t)rx,
        FALSE,
        &cur_prot,
        &max_prot,
        VM_INHERIT_NONE
    );
    if (kr != KERN_SUCCESS) {
        sigaction(SIGTRAP, &old_sa, NULL);
        vm_deallocate(mach_task_self(), (vm_address_t)rx, pool_size);
        snprintf(
            err_buf,
            err_len,
            "JIT26 FAIL: vm_remap(rx=%p, size=%zu) failed (kr=%d, cur=0x%x, max=0x%x)",
            rx,
            pool_size,
            kr,
            cur_prot,
            max_prot
        );
        return false;
    }

    kern_return_t kr_prot = vm_protect(
        mach_task_self(),
        rw_addr,
        pool_size,
        FALSE,
        VM_PROT_READ | VM_PROT_WRITE
    );
    if (kr_prot != KERN_SUCCESS) {
        sigaction(SIGTRAP, &old_sa, NULL);
        vm_deallocate(mach_task_self(), rw_addr, pool_size);
        vm_deallocate(mach_task_self(), (vm_address_t)rx, pool_size);
        snprintf(
            err_buf,
            err_len,
            "JIT26 FAIL: vm_protect(RW) failed (kr=%d, cur=0x%x, max=0x%x)",
            kr_prot,
            cur_prot,
            max_prot
        );
        return false;
    }

    int detach_trap = 0;
    if (call_detach) {
        g_jit_trap_caught = 0;
        g_expecting_jit_trap = 1;
        JIT26Detach();
        g_expecting_jit_trap = 0;
        detach_trap = (int)g_jit_trap_caught;
    }

    sigaction(SIGTRAP, &old_sa, NULL);

    if (out_rx) *out_rx = rx;
    if (out_rw) *out_rw = (void *)rw_addr;
    if (out_ms) *out_ms = elapsed_ms(t0, t1);
    if (out_detach_trap) *out_detach_trap = detach_trap;
    return true;
}
#endif

void jit_probe_classic_map_jit(char *out, size_t out_len) {
#if !defined(__aarch64__)
    snprintf(out, out_len, "MAP_JIT probe requires arm64.");
    return;
#else
    long page_size_l = sysconf(_SC_PAGESIZE);
    size_t page_size = (page_size_l > 0) ? (size_t)page_size_l : 16384;

    void *mem = mmap(
        NULL,
        page_size,
        PROT_READ | PROT_WRITE | PROT_EXEC,
        MAP_PRIVATE | MAP_ANON | MAP_JIT,
        -1,
        0
    );
    if (mem == MAP_FAILED) {
        int err = errno;
        snprintf(
            out,
            out_len,
            "MAP_JIT FAIL: mmap(MAP_JIT) returned MAP_FAILED (errno=%d: %s)",
            err,
            strerror(err)
        );
        return;
    }

    typedef void (*jit_wp_fn)(int);
    typedef int (*jit_wp_sup_fn)(void);
    jit_wp_fn jit_wp = (jit_wp_fn)dlsym(RTLD_DEFAULT, "pthread_jit_write_protect_np");
    jit_wp_sup_fn jit_wp_sup = (jit_wp_sup_fn)dlsym(RTLD_DEFAULT, "pthread_jit_write_protect_supported_np");
    bool use_wp = (jit_wp != NULL) && (jit_wp_sup == NULL || jit_wp_sup() != 0);

    if (use_wp) {
        jit_wp(0);
    }
    uint32_t *code = (uint32_t *)mem;
    code[0] = 0x52800540u; /* movz w0, #42 */
    code[1] = 0xD65F03C0u; /* ret */
    sys_icache_invalidate(mem, 8);
    if (use_wp) {
        jit_wp(1);
    }

    typedef int (*fn_t)(void);
    int ret_val = ((fn_t)mem)();
    munmap(mem, page_size);

    if (ret_val == 42) {
        snprintf(
            out,
            out_len,
            "MAP_JIT PASS: executed dynamic arm64 code at %p -> returned %d (wp=%s)",
            mem,
            ret_val,
            use_wp ? "yes" : "no"
        );
    } else {
        snprintf(
            out,
            out_len,
            "MAP_JIT UNEXPECTED: executed at %p -> returned %d (expected 42, wp=%s)",
            mem,
            ret_val,
            use_wp ? "yes" : "no"
        );
    }
#endif
}

void jit_probe_stikdebug_jit26(char *out, size_t out_len) {
#if !defined(__aarch64__)
    snprintf(out, out_len, "JIT26 probe requires arm64.");
    return;
#else
    const size_t pool_size = 1024 * 1024; /* 1 MiB (64 x 16 KiB pages) */
    void *rx = NULL;
    void *rw = NULL;
    double ms = 0.0;
    int detach_trap = 0;

    if (!jit26_prepare_and_remap(pool_size, false, &rx, &rw, &ms, &detach_trap, out, out_len)) {
        return;
    }

    typedef int (*fn_t)(void);
    volatile uint32_t *rw_code = (volatile uint32_t *)rw;

    rw_code[0] = 0x5280A720u; /* movz w0, #1337 */
    rw_code[1] = 0xD65F03C0u; /* ret */
    sys_icache_invalidate(rx, 8);
    int r1 = ((fn_t)rx)();

    rw_code[0] = 0x5280FD40u; /* movz w0, #2026 */
    rw_code[1] = 0xD65F03C0u; /* ret */
    sys_icache_invalidate(rx, 8);
    int r2 = ((fn_t)rx)();

    struct sigaction sa;
    struct sigaction old_sa;
    memset(&sa, 0, sizeof(sa));
    sa.sa_sigaction = jit_sigtrap_handler;
    sigemptyset(&sa.sa_mask);
    sa.sa_flags = SA_SIGINFO;
    sigaction(SIGTRAP, &sa, &old_sa);

    g_jit_trap_caught = 0;
    g_expecting_jit_trap = 1;
    JIT26Detach();
    g_expecting_jit_trap = 0;
    detach_trap = (int)g_jit_trap_caught;

    sigaction(SIGTRAP, &old_sa, NULL);

    rw_code[0] = 0x5284E1E0u; /* movz w0, #9999 */
    rw_code[1] = 0xD65F03C0u; /* ret */
    sys_icache_invalidate(rx, 8);
    int r3 = ((fn_t)rx)();

    vm_deallocate(mach_task_self(), (vm_address_t)rw, pool_size);
    vm_deallocate(mach_task_self(), (vm_address_t)rx, pool_size);

    snprintf(
        out,
        out_len,
        "JIT26 PASS (1 MiB in %.1f ms): rx=%p rw=%p | r1=%d r2=%d post-detach r3=%d | detach_trap=%d",
        ms,
        rx,
        rw,
        r1,
        r2,
        r3,
        detach_trap
    );
#endif
}

bool jit_txm_acquire_pool(
    size_t total_size,
    void **out_rx,
    void **out_rw,
    double *out_ms,
    char *err_buf,
    size_t err_len
) {
#if !defined(__aarch64__)
    snprintf(err_buf, err_len, "TXM JIT pool requires arm64.");
    return false;
#else
    pthread_mutex_lock(&g_txm_mutex);
    if (g_pool_rx != NULL && g_pool_rw != NULL && g_pool_size >= total_size) {
        if (out_rx) *out_rx = g_pool_rx;
        if (out_rw) *out_rw = g_pool_rw;
        if (out_ms) *out_ms = 0.0;
        pthread_mutex_unlock(&g_txm_mutex);
        return true;
    }

    void *rx = NULL;
    void *rw = NULL;
    double ms = 0.0;
    int detach_trap = 0;
    if (!jit26_prepare_and_remap(total_size, true, &rx, &rw, &ms, &detach_trap, err_buf, err_len)) {
        pthread_mutex_unlock(&g_txm_mutex);
        return false;
    }

    g_pool_rx = rx;
    g_pool_rw = rw;
    g_pool_size = total_size;

    if (out_rx) *out_rx = rx;
    if (out_rw) *out_rw = rw;
    if (out_ms) *out_ms = ms;
    pthread_mutex_unlock(&g_txm_mutex);
    return true;
#endif
}

void jit_txm_set_trampoline_region(void *rx, void *rw, size_t size) {
    pthread_mutex_lock(&g_txm_mutex);
    g_tramp_rx = rx;
    g_tramp_rw = rw;
    g_tramp_size = size;
    g_tramp_offset = 0;
    pthread_mutex_unlock(&g_txm_mutex);
}

__attribute__((visibility("default")))
void tml_txm_get_pool_info(void **out_rx, void **out_rw, size_t *out_size) {
    pthread_mutex_lock(&g_txm_mutex);
    if (out_rx) *out_rx = g_pool_rx;
    if (out_rw) *out_rw = g_pool_rw;
    if (out_size) *out_size = g_pool_size;
    pthread_mutex_unlock(&g_txm_mutex);
}

__attribute__((visibility("default")))
bool tml_txm_alloc_trampoline(size_t size, void **out_rx, void **out_rw) {
    if (size == 0) {
        return false;
    }
    size_t aligned = (size + 15u) & ~(size_t)15u;
    pthread_mutex_lock(&g_txm_mutex);
    if (g_tramp_rx == NULL || g_tramp_rw == NULL || aligned > g_tramp_size - g_tramp_offset) {
        pthread_mutex_unlock(&g_txm_mutex);
        return false;
    }
    if (out_rx) *out_rx = (uint8_t *)g_tramp_rx + g_tramp_offset;
    if (out_rw) *out_rw = (uint8_t *)g_tramp_rw + g_tramp_offset;
    g_tramp_offset += aligned;
    pthread_mutex_unlock(&g_txm_mutex);
    return true;
}

__attribute__((visibility("default")))
bool tml_txm_patch_data(void *target, const void *data, size_t len, bool is_exec, void *backup) {
    if (!target || !data) {
        return false;
    }
    if (len == 0) {
        return true;
    }

    if (backup != NULL) {
        memcpy(backup, target, len);
    }

    pthread_mutex_lock(&g_txm_mutex);
    void *rx_base = g_pool_rx;
    void *rw_base = g_pool_rw;
    size_t pool_size = g_pool_size;
    pthread_mutex_unlock(&g_txm_mutex);

    if (rx_base != NULL &&
        (uintptr_t)target >= (uintptr_t)rx_base &&
        len <= pool_size &&
        (uintptr_t)target - (uintptr_t)rx_base <= pool_size - len) {
        uint8_t *rw = (uint8_t *)rw_base + ((const uint8_t *)target - (const uint8_t *)rx_base);
        memcpy(rw, data, len);
        sys_icache_invalidate(target, len);
        return true;
    }

    vm_address_t r_addr = (vm_address_t)target;
    vm_size_t r_size = 0;
    vm_region_basic_info_data_64_t info;
    mach_msg_type_number_t count = VM_REGION_BASIC_INFO_COUNT_64;
    mach_port_t obj = MACH_PORT_NULL;
    kern_return_t kr = vm_region_64(
        mach_task_self(),
        &r_addr,
        &r_size,
        VM_REGION_BASIC_INFO_64,
        (vm_region_info_t)&info,
        &count,
        &obj
    );
    if (obj != MACH_PORT_NULL) {
        mach_port_deallocate(mach_task_self(), obj);
    }
    if (kr != KERN_SUCCESS || r_addr > (vm_address_t)target) {
        return false;
    }

    if ((info.protection & VM_PROT_WRITE) == 0) {
        long ps = sysconf(_SC_PAGESIZE);
        size_t page_size = (ps > 0) ? (size_t)ps : 16384u;
        uintptr_t start = (uintptr_t)target;
        uintptr_t page_start = start & ~(page_size - 1u);
        uintptr_t page_end = (start + len + page_size - 1u) & ~(page_size - 1u);
        kern_return_t pkr = vm_protect(
            mach_task_self(),
            (vm_address_t)page_start,
            (vm_size_t)(page_end - page_start),
            FALSE,
            info.protection | VM_PROT_WRITE
        );
        if (pkr != KERN_SUCCESS) {
            return false;
        }
    }

    memcpy(target, data, len);
    if (is_exec) {
        sys_icache_invalidate(target, len);
    }
    return true;
}

__attribute__((visibility("default")))
size_t tml_vm_readable_size(const void *start, size_t guess) {
    if (!start || guess == 0) {
        return 0;
    }

    pthread_mutex_lock(&g_txm_mutex);
    void *rx_base = g_pool_rx;
    size_t pool_size = g_pool_size;
    pthread_mutex_unlock(&g_txm_mutex);

    if (rx_base != NULL &&
        (uintptr_t)start >= (uintptr_t)rx_base &&
        (uintptr_t)start < (uintptr_t)rx_base + pool_size) {
        size_t avail = ((uintptr_t)rx_base + pool_size) - (uintptr_t)start;
        return (avail < guess) ? avail : guess;
    }

    size_t known = 0;
    while (known < guess) {
        vm_address_t addr = (vm_address_t)((uintptr_t)start + known);
        vm_size_t size = 0;
        vm_region_basic_info_data_64_t info;
        mach_msg_type_number_t count = VM_REGION_BASIC_INFO_COUNT_64;
        mach_port_t obj = MACH_PORT_NULL;
        kern_return_t kr = vm_region_64(
            mach_task_self(),
            &addr,
            &size,
            VM_REGION_BASIC_INFO_64,
            (vm_region_info_t)&info,
            &count,
            &obj
        );
        if (obj != MACH_PORT_NULL) {
            mach_port_deallocate(mach_task_self(), obj);
        }
        if (kr != KERN_SUCCESS ||
            addr > (vm_address_t)((uintptr_t)start + known) ||
            (info.protection & VM_PROT_READ) == 0) {
            break;
        }
        size_t chunk = (size_t)((addr + size) - (vm_address_t)((uintptr_t)start + known));
        if (chunk == 0) {
            break;
        }
        known += chunk;
    }

    return (known > guess) ? guess : known;
}

__attribute__((visibility("default")))
void tml_txm_flush_icache(void *rx, size_t size) {
    if (rx != NULL && size > 0) {
        sys_icache_invalidate(rx, size);
    }
}
