#include "crash_trace.h"
#include "hud_overlay.h"

#include <dlfcn.h>
#include <execinfo.h>
#include <fcntl.h>
#include <pthread.h>
#include <signal.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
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

static void log_frame_symbol(const char *tag, uintptr_t addr) {
    if (addr == 0) {
        return;
    }

    Dl_info dl;
    uintptr_t lookup = addr;
    int ok = dladdr((const void *)lookup, &dl);
    if (ok == 0 && (addr >> 40) != 0) {
        lookup = addr & (uintptr_t)0x0000007fffffffffULL;
        ok = dladdr((const void *)lookup, &dl);
    }

    char sym[512];
    int n = 0;
    if (ok != 0) {
        const char *fname = dl.dli_fname ? strrchr(dl.dli_fname, '/') : NULL;
        const char *img = fname ? (fname + 1) : (dl.dli_fname ? dl.dli_fname : "?");
        unsigned long off = (unsigned long)(lookup - (uintptr_t)dl.dli_fbase);
        unsigned long soff = dl.dli_saddr ? (unsigned long)(lookup - (uintptr_t)dl.dli_saddr) : 0;
        n = snprintf(
            sym,
            sizeof(sym),
            "[CRASH %s] %s + 0x%lx | sym=%s + 0x%lx\n",
            tag,
            img,
            off,
            dl.dli_sname ? dl.dli_sname : "(none)",
            soff
        );
    } else {
        n = snprintf(sym, sizeof(sym), "[CRASH %s] 0x%016lx (no dladdr)\n", tag, (unsigned long)addr);
    }

    if (n > 0) {
        append_raw(sym, (size_t)(n < (int)sizeof(sym) ? n : (int)sizeof(sym) - 1));
    }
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

    /* Best-effort symbolication of PC, LR, and full native stack trace */
    log_frame_symbol("PC", pc);
    log_frame_symbol("LR", lr);

    void *frames[32];
    int nframes = backtrace(frames, 32);
    for (int i = 0; i < nframes; i++) {
        char tag[16];
        snprintf(tag, sizeof(tag), "BT #%02d", i);
        log_frame_symbol(tag, (uintptr_t)frames[i]);
    }

#if defined(__aarch64__)
    if (nframes <= 2 && uctx != NULL) {
        ucontext_t *uc = (ucontext_t *)uctx;
        uintptr_t sp = (uintptr_t)uc->uc_mcontext->__ss.__sp;
        uintptr_t fp = (uintptr_t)uc->uc_mcontext->__ss.__fp;
        for (int i = 0; i < 24 && fp != 0 && (fp & 7u) == 0 && fp >= sp && (fp - sp) < (8u * 1024u * 1024u); i++) {
            const uintptr_t *pair = (const uintptr_t *)fp;
            uintptr_t next_fp = pair[0];
            uintptr_t ret_pc = pair[1];
            char tag[16];
            snprintf(tag, sizeof(tag), "FP #%02d", i);
            log_frame_symbol(tag, ret_pc);
            if (next_fp <= fp || (next_fp - fp) >= (8u * 1024u * 1024u)) {
                break;
            }
            fp = next_fp;
        }
    }
#endif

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

    const size_t max_bytes = 32768;
    char *buf = (char *)malloc(max_bytes);
    if (!buf) {
        close(fd);
        return;
    }

    off_t file_size = lseek(fd, 0, SEEK_END);
    if (file_size > (off_t)(max_bytes - 1)) {
        lseek(fd, -(off_t)(max_bytes - 1), SEEK_END);
    } else {
        lseek(fd, 0, SEEK_SET);
    }

    ssize_t n = read(fd, buf, max_bytes - 1);
    close(fd);
    if (n <= 0) {
        free(buf);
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
    free(buf);
}

void crash_trace_capture_stdio(void) {
    if (g_trace_path[0] == '\0') {
        return;
    }
    int fd = open(g_trace_path, O_WRONLY | O_CREAT | O_APPEND, 0644);
    if (fd < 0) {
        return;
    }
    fflush(stdout);
    fflush(stderr);
    dup2(fd, STDOUT_FILENO);
    dup2(fd, STDERR_FILENO);
    close(fd);
    setvbuf(stdout, NULL, _IONBF, 0);
    setvbuf(stderr, NULL, _IONBF, 0);
}

void crash_trace_enter_gameplay_mode(void) {
    fflush(stdout);
    fflush(stderr);
    int devnull = open("/dev/null", O_WRONLY);
    if (devnull >= 0) {
        dup2(devnull, STDOUT_FILENO);
        close(devnull);
    }
    setvbuf(stderr, NULL, _IOLBF, 4096);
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
