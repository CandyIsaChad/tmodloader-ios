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
    uint32_t flags = 0;
    if (!jit_get_cs_status(&flags) || (flags & CS_DEBUGGED) == 0) {
        snprintf(
            out,
            out_len,
            "JIT26 BLOCKED: CS_DEBUGGED is NOT set (csops=0x%08x). Tap 'Attach StikDebug' or enable StikDebug universal.js in LiveContainer first.",
            flags
        );
        return;
    }

    const size_t pool_size = 1024 * 1024; /* 1 MiB (64 x 16 KiB pages) */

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
            out,
            out_len,
            "JIT26 NOT ATTACHED (SIGTRAP caught cleanly): StikDebug universal.js is not actively listening. Tap 'Attach StikDebug' or select universal.js in LiveContainer's JIT settings."
        );
        return;
    }

    if (rx == NULL || rx == MAP_FAILED) {
        sigaction(SIGTRAP, &old_sa, NULL);
        snprintf(
            out,
            out_len,
            "JIT26 FAIL: JIT26PrepareRegion(NULL, %zu) returned %p",
            pool_size,
            rx
        );
        return;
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
            out,
            out_len,
            "JIT26 FAIL: vm_remap(rx=%p) failed (kr=%d, cur=0x%x, max=0x%x)",
            rx,
            kr,
            cur_prot,
            max_prot
        );
        return;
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
            out,
            out_len,
            "JIT26 FAIL: vm_protect(RW) failed (kr=%d, cur=0x%x, max=0x%x)",
            kr_prot,
            cur_prot,
            max_prot
        );
        return;
    }

    typedef int (*fn_t)(void);
    volatile uint32_t *rw_code = (volatile uint32_t *)rw_addr;

    rw_code[0] = 0x5280A720u; /* movz w0, #1337 */
    rw_code[1] = 0xD65F03C0u; /* ret */
    sys_icache_invalidate(rx, 8);
    int r1 = ((fn_t)rx)();

    rw_code[0] = 0x5280FD40u; /* movz w0, #2026 */
    rw_code[1] = 0xD65F03C0u; /* ret */
    sys_icache_invalidate(rx, 8);
    int r2 = ((fn_t)rx)();

    g_jit_trap_caught = 0;
    g_expecting_jit_trap = 1;
    JIT26Detach();
    g_expecting_jit_trap = 0;
    int detach_trap = (int)g_jit_trap_caught;

    sigaction(SIGTRAP, &old_sa, NULL);

    rw_code[0] = 0x5284E1E0u; /* movz w0, #9999 */
    rw_code[1] = 0xD65F03C0u; /* ret */
    sys_icache_invalidate(rx, 8);
    int r3 = ((fn_t)rx)();

    vm_deallocate(mach_task_self(), rw_addr, pool_size);
    vm_deallocate(mach_task_self(), (vm_address_t)rx, pool_size);

    snprintf(
        out,
        out_len,
        "JIT26 PASS (1 MiB in %.1f ms): rx=%p rw=%p | r1=%d r2=%d post-detach r3=%d | detach_trap=%d",
        elapsed_ms(t0, t1),
        rx,
        (void *)rw_addr,
        r1,
        r2,
        r3,
        detach_trap
    );
#endif
}
