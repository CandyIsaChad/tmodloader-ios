#include "crash_trace.h"
#include "hud_overlay.h"

#include <dlfcn.h>
#include <fcntl.h>
#include <pthread.h>
#include <signal.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/ucontext.h>
#include <unistd.h>

static char g_trace_path[768] = "";
static pthread_mutex_t g_trace_mutex = PTHREAD_MUTEX_INITIALIZER;

static volatile uintptr_t g_txm_rx_start = 0;
static volatile uintptr_t g_txm_rx_end = 0;
static volatile uintptr_t g_txm_rw_start = 0;
static volatile uintptr_t g_txm_rw_end = 0;

static void append_raw(const char *buf, size_t len) {
    if (g_trace_path[0] == '\0' || !buf || len == 0) {
        return;
    }
    int fd = open(g_trace_path, O_WRONLY | O_CREAT | O_APPEND, 0644);
    if (fd >= 0) {
        size_t off = 0;
        while (off < len) {
            ssize_t w = write(fd, buf + off, len - off);
            if (w <= 0) {
                break;
            }
            off += (size_t)w;
        }
        fsync(fd);
        close(fd);
    }
}

static void u64_to_hex(uint64_t val, char *out) {
    static const char hex[] = "0123456789abcdef";
    out[0] = '0';
    out[1] = 'x';
    for (int i = 0; i < 16; i++) {
        out[2 + i] = hex[(val >> ((15 - i) * 4)) & 0xF];
    }
    out[18] = '\0';
}

static void i32_to_dec(int val, char *out) {
    char tmp[16];
    int n = 0;
    unsigned int u = (val < 0) ? (unsigned int)(-val) : (unsigned int)val;
    if (u == 0) {
        tmp[n++] = '0';
    } else {
        while (u > 0) {
            tmp[n++] = (char)('0' + (u % 10));
            u /= 10;
        }
    }
    int pos = 0;
    if (val < 0) {
        out[pos++] = '-';
    }
    while (n > 0) {
        out[pos++] = tmp[--n];
    }
    out[pos] = '\0';
}

static const char *sig_name(int sig) {
    switch (sig) {
        case SIGSEGV: return "SIGSEGV";
        case SIGBUS:  return "SIGBUS";
        case SIGILL:  return "SIGILL";
        case SIGABRT: return "SIGABRT";
        case SIGFPE:  return "SIGFPE";
        default:      return "SIGNAL";
    }
}

static const char *classify_ptr(uintptr_t ptr) {
    uintptr_t rx0 = g_txm_rx_start;
    uintptr_t rx1 = g_txm_rx_end;
    uintptr_t rw0 = g_txm_rw_start;
    uintptr_t rw1 = g_txm_rw_end;
    if (rx0 != 0 && ptr >= rx0 && ptr < rx1) {
        return "TXM_RX";
    }
    if (rw0 != 0 && ptr >= rw0 && ptr < rw1) {
        return "TXM_RW";
    }
    return "OTHER";
}

static void crash_signal_handler(int sig, siginfo_t *info, void *uctx) {
    char line[512];
    char hex_pc[20] = "n/a";
    char hex_lr[20] = "n/a";
    char hex_sp[20] = "n/a";
    char hex_x0[20] = "n/a";
    char hex_addr[20] = "n/a";
    char dec_sig[16];
    char dec_code[16];

    uintptr_t pc = 0;
    uintptr_t lr = 0;
    uintptr_t addr = info ? (uintptr_t)info->si_addr : 0;

    i32_to_dec(sig, dec_sig);
    i32_to_dec(info ? info->si_code : 0, dec_code);
    u64_to_hex((uint64_t)addr, hex_addr);

#if defined(__aarch64__)
    if (uctx) {
        ucontext_t *uc = (ucontext_t *)uctx;
        pc = (uintptr_t)uc->uc_mcontext->__ss.__pc;
        lr = (uintptr_t)uc->uc_mcontext->__ss.__lr;
        u64_to_hex((uint64_t)pc, hex_pc);
        u64_to_hex((uint64_t)lr, hex_lr);
        u64_to_hex((uint64_t)uc->uc_mcontext->__ss.__sp, hex_sp);
        u64_to_hex((uint64_t)uc->uc_mcontext->__ss.__x[0], hex_x0);
    }
#else
    (void)uctx;
#endif

    /* Async-signal-safe flush of raw crash state before calling dladdr */
    size_t pos = 0;
    const char *sname = sig_name(sig);
    const char *addr_region = classify_ptr(addr);
    const char *pc_region = classify_ptr(pc);

#define APPEND_STR(s) do { \
    const char *_s = (s); \
    while (*_s && pos < sizeof(line) - 2) line[pos++] = *_s++; \
} while (0)

    APPEND_STR("[CRASH] ");
    APPEND_STR(sname);
    APPEND_STR(" sig=");
    APPEND_STR(dec_sig);
    APPEND_STR(" code=");
    APPEND_STR(dec_code);
    APPEND_STR(" addr=");
    APPEND_STR(hex_addr);
    APPEND_STR("(");
    APPEND_STR(addr_region);
    APPEND_STR(") pc=");
    APPEND_STR(hex_pc);
    APPEND_STR("(");
    APPEND_STR(pc_region);
    APPEND_STR(") lr=");
    APPEND_STR(hex_lr);
    APPEND_STR(" sp=");
    APPEND_STR(hex_sp);
    APPEND_STR(" x0=");
    APPEND_STR(hex_x0);
    APPEND_STR("\n");
    line[pos] = '\0';
#undef APPEND_STR

    append_raw(line, pos);

    /* Best-effort symbolication of PC and LR */
    if (pc != 0) {
        Dl_info dl_pc;
        if (dladdr((const void *)pc, &dl_pc) != 0) {
            char sym[512];
            const char *fname = dl_pc.dli_fname ? strrchr(dl_pc.dli_fname, '/') : NULL;
            const char *img = fname ? (fname + 1) : (dl_pc.dli_fname ? dl_pc.dli_fname : "?");
            unsigned long off = (unsigned long)(pc - (uintptr_t)dl_pc.dli_fbase);
            unsigned long soff = dl_pc.dli_saddr ? (unsigned long)(pc - (uintptr_t)dl_pc.dli_saddr) : 0;
            int n = snprintf(
                sym,
                sizeof(sym),
                "[CRASH PC] %s + 0x%lx | sym=%s + 0x%lx\n",
                img,
                off,
                dl_pc.dli_sname ? dl_pc.dli_sname : "(none)",
                soff
            );
            if (n > 0) {
                append_raw(sym, (size_t)(n < (int)sizeof(sym) ? n : (int)sizeof(sym) - 1));
            }
        }
    }
    if (lr != 0) {
        Dl_info dl_lr;
        if (dladdr((const void *)lr, &dl_lr) != 0) {
            char sym[512];
            const char *fname = dl_lr.dli_fname ? strrchr(dl_lr.dli_fname, '/') : NULL;
            const char *img = fname ? (fname + 1) : (dl_lr.dli_fname ? dl_lr.dli_fname : "?");
            unsigned long off = (unsigned long)(lr - (uintptr_t)dl_lr.dli_fbase);
            unsigned long soff = dl_lr.dli_saddr ? (unsigned long)(lr - (uintptr_t)dl_lr.dli_saddr) : 0;
            int n = snprintf(
                sym,
                sizeof(sym),
                "[CRASH LR] %s + 0x%lx | sym=%s + 0x%lx\n",
                img,
                off,
                dl_lr.dli_sname ? dl_lr.dli_sname : "(none)",
                soff
            );
            if (n > 0) {
                append_raw(sym, (size_t)(n < (int)sizeof(sym) ? n : (int)sizeof(sym) - 1));
            }
        }
    }

    signal(sig, SIG_DFL);
    raise(sig);
}

void crash_trace_init(const char *docs_dir) {
    if (!docs_dir || docs_dir[0] == '\0') {
        return;
    }
    snprintf(g_trace_path, sizeof(g_trace_path), "%s/boot_trace.log", docs_dir);

    int fd = open(g_trace_path, O_RDONLY);
    if (fd < 0) {
        return;
    }

    char buf[8192];
    ssize_t n = read(fd, buf, sizeof(buf) - 1);
    close(fd);
    if (n <= 0) {
        return;
    }
    buf[n] = '\0';

    hud_log("=== PREVIOUS BOOT TRACE ===");
    char *cursor = buf;
    while (cursor && *cursor) {
        char *nl = strchr(cursor, '\n');
        if (nl) {
            *nl = '\0';
            if (*cursor) {
                hud_log(cursor);
            }
            cursor = nl + 1;
        } else {
            if (*cursor) {
                hud_log(cursor);
            }
            break;
        }
    }
    hud_log("=== END PREVIOUS BOOT TRACE ===");
}

void crash_trace_reset(void) {
    if (g_trace_path[0] == '\0') {
        return;
    }
    pthread_mutex_lock(&g_trace_mutex);
    int fd = open(g_trace_path, O_WRONLY | O_CREAT | O_TRUNC, 0644);
    if (fd >= 0) {
        char hdr[128];
        int n = snprintf(hdr, sizeof(hdr), "[TRACE] Boot trace started (pid=%d)\n", (int)getpid());
        if (n > 0) {
            write(fd, hdr, (size_t)n);
        }
        fsync(fd);
        close(fd);
    }
    pthread_mutex_unlock(&g_trace_mutex);
}

void crash_trace_step(const char *msg) {
    if (!msg) {
        return;
    }
    pthread_mutex_lock(&g_trace_mutex);
    if (g_trace_path[0] != '\0') {
        int fd = open(g_trace_path, O_WRONLY | O_CREAT | O_APPEND, 0644);
        if (fd >= 0) {
            size_t len = strlen(msg);
            write(fd, msg, len);
            write(fd, "\n", 1);
            fsync(fd);
            close(fd);
        }
    }
    pthread_mutex_unlock(&g_trace_mutex);
    hud_log(msg);
}

void crash_trace_set_txm_range(void *rx, void *rw, size_t size) {
    g_txm_rx_start = (uintptr_t)rx;
    g_txm_rx_end = (uintptr_t)rx + size;
    g_txm_rw_start = (uintptr_t)rw;
    g_txm_rw_end = (uintptr_t)rw + size;
}

void crash_trace_install_handlers(void) {
    static const int sigs[] = { SIGSEGV, SIGBUS, SIGILL, SIGABRT, SIGFPE };
    struct sigaction sa;
    memset(&sa, 0, sizeof(sa));
    sa.sa_sigaction = crash_signal_handler;
    sigemptyset(&sa.sa_mask);
    sa.sa_flags = SA_SIGINFO;
    for (size_t i = 0; i < sizeof(sigs) / sizeof(sigs[0]); i++) {
        sigaction(sigs[i], &sa, NULL);
    }
}
