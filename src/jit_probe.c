#include "jit_probe.h"

#include <dlfcn.h>
#include <errno.h>
#include <libkern/OSCacheControl.h>
#include <mach/mach.h>
#include <mach/vm_map.h>
#include <os/proc.h>
#include <pthread.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/sysctl.h>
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
            "JIT26 BLOCKED: CS_DEBUGGED is NOT set (csops=0x%08x). Attach StikDebug (universal.js) first before firing brk #0xf00d.",
            flags
        );
        return;
    }

    long page_size_l = sysconf(_SC_PAGESIZE);
    size_t page_size = (page_size_l > 0) ? (size_t)page_size_l : 16384;

    void *rw = mmap(
        NULL,
        page_size,
        PROT_READ | PROT_WRITE,
        MAP_PRIVATE | MAP_ANON,
        -1,
        0
    );
    if (rw == MAP_FAILED) {
        int err = errno;
        snprintf(
            out,
            out_len,
            "JIT26 FAIL: RW mmap failed (errno=%d: %s)",
            err,
            strerror(err)
        );
        return;
    }

    uint32_t *rw_code = (uint32_t *)rw;
    rw_code[0] = 0x5280A720u; /* movz w0, #1337 */
    rw_code[1] = 0xD65F03C0u; /* ret */

    void *rx = JIT26PrepareRegion(rw, page_size);
    if (rx == NULL || rx == MAP_FAILED) {
        munmap(rw, page_size);
        snprintf(
            out,
            out_len,
            "JIT26 FAIL: JIT26PrepareRegion(rw=%p, len=%zu) returned %p",
            rw,
            page_size,
            rx
        );
        return;
    }

    sys_icache_invalidate(rx, 8);
    typedef int (*fn_t)(void);
    int r1 = ((fn_t)rx)();

    char rewrite_note[256];
    if (rx != rw) {
        rw_code[0] = 0x5280FD40u; /* movz w0, #2026 */
        rw_code[1] = 0xD65F03C0u; /* ret */
        sys_icache_invalidate(rx, 8);
        int r2 = ((fn_t)rx)();
        snprintf(
            rewrite_note,
            sizeof(rewrite_note),
            "dual-mapped rw!=rx; live rewrite r2=%d",
            r2
        );
    } else {
        vm_address_t remap_addr = 0;
        vm_prot_t cur_prot = VM_PROT_NONE;
        vm_prot_t max_prot = VM_PROT_NONE;
        kern_return_t kr = vm_remap(
            mach_task_self(),
            &remap_addr,
            page_size,
            0,
            VM_FLAGS_ANYWHERE,
            mach_task_self(),
            (vm_address_t)rx,
            FALSE,
            &cur_prot,
            &max_prot,
            VM_INHERIT_NONE
        );
        if (kr == KERN_SUCCESS && (cur_prot & VM_PROT_WRITE)) {
            uint32_t *remap_code = (uint32_t *)remap_addr;
            remap_code[0] = 0x5280FD40u; /* movz w0, #2026 */
            remap_code[1] = 0xD65F03C0u; /* ret */
            sys_icache_invalidate(rx, 8);
            int r2 = ((fn_t)rx)();
            vm_deallocate(mach_task_self(), remap_addr, page_size);
            snprintf(
                rewrite_note,
                sizeof(rewrite_note),
                "rx==rw; vm_remap RW ok (cur=0x%x max=0x%x) r2=%d",
                cur_prot,
                max_prot,
                r2
            );
        } else {
            if (kr == KERN_SUCCESS && remap_addr != 0) {
                vm_deallocate(mach_task_self(), remap_addr, page_size);
            }
            snprintf(
                rewrite_note,
                sizeof(rewrite_note),
                "rx==rw; vm_remap kr=%d cur=0x%x max=0x%x",
                kr,
                cur_prot,
                max_prot
            );
        }
    }

    (void)JIT26Detach;
    if (rx != rw) {
        munmap(rx, page_size);
    }
    munmap(rw, page_size);

    snprintf(
        out,
        out_len,
        "JIT26 PASS: rw=%p rx=%p r1=%d | %s",
        rw,
        rx,
        r1,
        rewrite_note
    );
#endif
}
