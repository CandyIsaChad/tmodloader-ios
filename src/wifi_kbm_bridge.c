#include "wifi_kbm_bridge.h"

#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <ifaddrs.h>
#include <net/if.h>
#include <netinet/in.h>
#include <poll.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/sysctl.h>
#include <time.h>
#include <unistd.h>

typedef void (*SDL_TML_PumpCallback)(void);
extern void SDL_TML_SetPumpCallback(SDL_TML_PumpCallback cb);
extern void SDL_TML_GetWindowMetrics(int *out_win_w, int *out_win_h, int *out_px_w, int *out_px_h);
extern void SDL_TML_RemoteMouseDelta(float dx, float dy);
extern void SDL_TML_RemoteMouseButton(uint8_t button, bool down);
extern void SDL_TML_RemoteMouseWheel(float x, float y);
extern void SDL_TML_RemoteKey(int scancode, bool down);
extern void SDL_TML_RemoteText(const char *utf8);

enum {
    TMLKBM_MAGIC_0 = 0x54, /* 'T' */
    TMLKBM_MAGIC_1 = 0x4B, /* 'K' */
    TMLKBM_VERSION = 1,

    TMLKBM_MSG_DISCOVER_REQ = 0x01,
    TMLKBM_MSG_DISCOVER_RESP = 0x02,
    TMLKBM_MSG_PING = 0x03,
    TMLKBM_MSG_PONG = 0x04,
    TMLKBM_MSG_INPUT_FRAME = 0x10,
    TMLKBM_MSG_TEXT_UTF8 = 0x11,
    TMLKBM_MSG_RELEASE_ALL = 0x12,

    TMLKBM_EV_KEY_DOWN = 1,
    TMLKBM_EV_KEY_UP = 2,
    TMLKBM_EV_MOUSE_BTN_DOWN = 3,
    TMLKBM_EV_MOUSE_BTN_UP = 4,
    TMLKBM_EV_WHEEL = 5,

    TMLKBM_HEADER_LEN = 12,
    TMLKBM_EVENT_WIRE_LEN = 10,
    TMLKBM_MAX_FRAME_EVENTS = 8,
    TMLKBM_KEY_BITMAP_BYTES = 32,
    TMLKBM_KEY_COUNT = 256,
    TMLKBM_TEXT_MAX_LEN = 64,
    TMLKBM_QUEUE_CAP = 512,
    TMLKBM_WATCHDOG_NS = 600000000ULL,
};

typedef struct {
    uint8_t kind; /* 1..5 or TMLKBM_MSG_TEXT_UTF8 */
    int16_t a;
    int16_t b;
    char text[TMLKBM_TEXT_MAX_LEN + 1];
} queued_kbm_event_t;

static uint16_t read_u16_le(const uint8_t *p) {
    return (uint16_t)p[0] | ((uint16_t)p[1] << 8);
}

static int16_t read_i16_le(const uint8_t *p) {
    return (int16_t)read_u16_le(p);
}

static uint32_t read_u32_le(const uint8_t *p) {
    return (uint32_t)p[0] |
           ((uint32_t)p[1] << 8) |
           ((uint32_t)p[2] << 16) |
           ((uint32_t)p[3] << 24);
}

static uint64_t read_u64_le(const uint8_t *p) {
    return (uint64_t)p[0] |
           ((uint64_t)p[1] << 8) |
           ((uint64_t)p[2] << 16) |
           ((uint64_t)p[3] << 24) |
           ((uint64_t)p[4] << 32) |
           ((uint64_t)p[5] << 40) |
           ((uint64_t)p[6] << 48) |
           ((uint64_t)p[7] << 56);
}

static void write_u16_le(uint8_t *p, uint16_t v) {
    p[0] = (uint8_t)(v & 0xffu);
    p[1] = (uint8_t)((v >> 8) & 0xffu);
}

static void write_u32_le(uint8_t *p, uint32_t v) {
    p[0] = (uint8_t)(v & 0xffu);
    p[1] = (uint8_t)((v >> 8) & 0xffu);
    p[2] = (uint8_t)((v >> 16) & 0xffu);
    p[3] = (uint8_t)((v >> 24) & 0xffu);
}

static void write_u64_le(uint8_t *p, uint64_t v) {
    for (int i = 0; i < 8; i++) {
        p[i] = (uint8_t)((v >> (8 * i)) & 0xffu);
    }
}

static uint64_t monotonic_now_ns(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (uint64_t)ts.tv_sec * 1000000000ULL + (uint64_t)ts.tv_nsec;
}

static void write_header(uint8_t *buf, uint8_t msg_type, uint32_t seq, uint32_t session_id) {
    buf[0] = TMLKBM_MAGIC_0;
    buf[1] = TMLKBM_MAGIC_1;
    buf[2] = TMLKBM_VERSION;
    buf[3] = msg_type;
    write_u32_le(buf + 4, seq);
    write_u32_le(buf + 8, session_id);
}

static struct {
    int sock_fd;
    uint16_t port;
    pthread_t thread;
    bool running;
    atomic_bool stop_requested;
    atomic_uint_fast32_t rx_packets;

    atomic_int cached_win_w;
    atomic_int cached_win_h;
    atomic_int cached_px_w;
    atomic_int cached_px_h;
    char device_name[64];

    pthread_mutex_t lock;
    uint32_t active_session_id;
    uint32_t last_motion_seq;
    uint32_t last_state_seq;
    uint32_t last_event_id;
    uint64_t last_rx_ns;
    char peer_ip[INET_ADDRSTRLEN];

    int32_t pending_dx_fp16;
    int32_t pending_dy_fp16;
    bool pending_release_all;

    uint8_t target_mouse_buttons;
    uint8_t target_key_bitmap[TMLKBM_KEY_BITMAP_BYTES];
    bool has_target_bitmap;
    bool bitmap_dirty;

    queued_kbm_event_t queue[TMLKBM_QUEUE_CAP];
    uint32_t queue_head;
    uint32_t queue_tail;
    uint32_t queue_count;

    /* Main-thread only held state */
    uint8_t held_buttons;
    uint8_t held_keys[TMLKBM_KEY_COUNT];
    uint8_t held_key_bitmap[TMLKBM_KEY_BITMAP_BYTES];
    uint64_t last_metrics_ns;
} g_bridge = {
    .sock_fd = -1,
    .lock = PTHREAD_MUTEX_INITIALIZER,
};

static void enqueue_event_locked(const queued_kbm_event_t *ev) {
    if (g_bridge.queue_count >= TMLKBM_QUEUE_CAP) {
        /* Drop oldest event on overflow so latest transitions win. */
        g_bridge.queue_head = (g_bridge.queue_head + 1u) % TMLKBM_QUEUE_CAP;
        g_bridge.queue_count--;
    }
    g_bridge.queue[g_bridge.queue_tail] = *ev;
    g_bridge.queue_tail = (g_bridge.queue_tail + 1u) % TMLKBM_QUEUE_CAP;
    g_bridge.queue_count++;
}

static void reset_session_state_locked(uint32_t session_id, const char *peer_ip) {
    if (g_bridge.active_session_id != 0) {
        g_bridge.pending_release_all = true;
    }
    g_bridge.active_session_id = session_id;
    g_bridge.last_motion_seq = 0;
    g_bridge.last_state_seq = 0;
    g_bridge.last_event_id = 0;
    g_bridge.pending_dx_fp16 = 0;
    g_bridge.pending_dy_fp16 = 0;
    g_bridge.target_mouse_buttons = 0;
    memset(g_bridge.target_key_bitmap, 0, sizeof(g_bridge.target_key_bitmap));
    g_bridge.has_target_bitmap = false;
    g_bridge.bitmap_dirty = false;
    g_bridge.queue_head = 0;
    g_bridge.queue_tail = 0;
    g_bridge.queue_count = 0;
    if (peer_ip) {
        snprintf(g_bridge.peer_ip, sizeof(g_bridge.peer_ip), "%s", peer_ip);
    }
}

static void release_all_held_main_thread(void) {
    for (int b = 0; b < 5; b++) {
        uint8_t mask = (uint8_t)(1u << b);
        if (g_bridge.held_buttons & mask) {
            SDL_TML_RemoteMouseButton((uint8_t)(b + 1), false);
            g_bridge.held_buttons &= (uint8_t)~mask;
        }
    }
    for (int sc = 1; sc < TMLKBM_KEY_COUNT; sc++) {
        if (g_bridge.held_keys[sc]) {
            SDL_TML_RemoteKey(sc, false);
            g_bridge.held_keys[sc] = 0;
        }
    }
    memset(g_bridge.held_key_bitmap, 0, sizeof(g_bridge.held_key_bitmap));
}

static void apply_button_state_main_thread(uint8_t button, bool down) {
    if (button < 1 || button > 5) {
        return;
    }
    uint8_t mask = (uint8_t)(1u << (button - 1));
    bool currently_down = (g_bridge.held_buttons & mask) != 0;
    if (down == currently_down) {
        return;
    }
    SDL_TML_RemoteMouseButton(button, down);
    if (down) {
        g_bridge.held_buttons |= mask;
    } else {
        g_bridge.held_buttons &= (uint8_t)~mask;
    }
}

static void apply_key_state_main_thread(int scancode, bool down) {
    if (scancode <= 0 || scancode >= TMLKBM_KEY_COUNT) {
        return;
    }
    bool currently_down = g_bridge.held_keys[scancode] != 0;
    if (down == currently_down) {
        return;
    }
    SDL_TML_RemoteKey(scancode, down);
    g_bridge.held_keys[scancode] = down ? 1 : 0;
    if (down) {
        g_bridge.held_key_bitmap[scancode >> 3] |= (uint8_t)(1u << (scancode & 7));
    } else {
        g_bridge.held_key_bitmap[scancode >> 3] &= (uint8_t)~(1u << (scancode & 7));
    }
}

static bool has_any_held_input_main_thread(void) {
    if (g_bridge.held_buttons != 0) {
        return true;
    }
    for (int i = 0; i < TMLKBM_KEY_BITMAP_BYTES; i++) {
        if (g_bridge.held_key_bitmap[i] != 0) {
            return true;
        }
    }
    return false;
}

static void wifi_kbm_bridge_pump_main_thread(void) {
    uint64_t now_ns = monotonic_now_ns();
    int cached_w = atomic_load_explicit(&g_bridge.cached_win_w, memory_order_relaxed);
    if (cached_w <= 0 || g_bridge.last_metrics_ns == 0 || (now_ns - g_bridge.last_metrics_ns) >= 250000000ULL) {
        int ww = 0, wh = 0, pw = 0, ph = 0;
        SDL_TML_GetWindowMetrics(&ww, &wh, &pw, &ph);
        if (ww > 0 && wh > 0) {
            atomic_store_explicit(&g_bridge.cached_win_w, ww, memory_order_relaxed);
            atomic_store_explicit(&g_bridge.cached_win_h, wh, memory_order_relaxed);
        }
        if (pw > 0 && ph > 0) {
            atomic_store_explicit(&g_bridge.cached_px_w, pw, memory_order_relaxed);
            atomic_store_explicit(&g_bridge.cached_px_h, ph, memory_order_relaxed);
        }
        g_bridge.last_metrics_ns = now_ns;
    }

    queued_kbm_event_t local_events[TMLKBM_QUEUE_CAP];
    uint32_t event_count = 0;
    int32_t dx_fp16 = 0;
    int32_t dy_fp16 = 0;
    bool release_all = false;
    uint8_t target_buttons = 0;
    uint8_t target_bitmap[TMLKBM_KEY_BITMAP_BYTES];
    bool do_reconcile = false;
    uint64_t last_rx_ns = 0;

    pthread_mutex_lock(&g_bridge.lock);
    release_all = g_bridge.pending_release_all;
    g_bridge.pending_release_all = false;
    dx_fp16 = g_bridge.pending_dx_fp16;
    dy_fp16 = g_bridge.pending_dy_fp16;
    g_bridge.pending_dx_fp16 = 0;
    g_bridge.pending_dy_fp16 = 0;
    target_buttons = g_bridge.target_mouse_buttons;
    do_reconcile = g_bridge.has_target_bitmap && g_bridge.bitmap_dirty;
    g_bridge.bitmap_dirty = false;
    if (do_reconcile) {
        memcpy(target_bitmap, g_bridge.target_key_bitmap, sizeof(target_bitmap));
    }
    last_rx_ns = g_bridge.last_rx_ns;
    while (g_bridge.queue_count > 0 && event_count < TMLKBM_QUEUE_CAP) {
        local_events[event_count++] = g_bridge.queue[g_bridge.queue_head];
        g_bridge.queue_head = (g_bridge.queue_head + 1u) % TMLKBM_QUEUE_CAP;
        g_bridge.queue_count--;
    }
    pthread_mutex_unlock(&g_bridge.lock);

    if (release_all) {
        release_all_held_main_thread();
    }

    if (dx_fp16 != 0 || dy_fp16 != 0) {
        SDL_TML_RemoteMouseDelta((float)dx_fp16 / 16.0f, (float)dy_fp16 / 16.0f);
    }

    for (uint32_t i = 0; i < event_count; i++) {
        const queued_kbm_event_t *ev = &local_events[i];
        switch (ev->kind) {
            case TMLKBM_EV_KEY_DOWN:
                apply_key_state_main_thread((int)ev->a, true);
                break;
            case TMLKBM_EV_KEY_UP:
                apply_key_state_main_thread((int)ev->a, false);
                break;
            case TMLKBM_EV_MOUSE_BTN_DOWN:
                apply_button_state_main_thread((uint8_t)ev->a, true);
                break;
            case TMLKBM_EV_MOUSE_BTN_UP:
                apply_button_state_main_thread((uint8_t)ev->a, false);
                break;
            case TMLKBM_EV_WHEEL:
                SDL_TML_RemoteMouseWheel((float)ev->a / 16.0f, (float)ev->b / 16.0f);
                break;
            case TMLKBM_MSG_TEXT_UTF8:
                SDL_TML_RemoteText(ev->text);
                break;
            default:
                break;
        }
    }

    if (last_rx_ns != 0 && has_any_held_input_main_thread()) {
        if (now_ns > last_rx_ns && (now_ns - last_rx_ns) > TMLKBM_WATCHDOG_NS) {
            release_all_held_main_thread();
            return;
        }
    }

    if (do_reconcile) {
        if (target_buttons != g_bridge.held_buttons) {
            for (int b = 0; b < 5; b++) {
                bool want = (target_buttons & (uint8_t)(1u << b)) != 0;
                apply_button_state_main_thread((uint8_t)(b + 1), want);
            }
        }
        for (int byte_idx = 0; byte_idx < TMLKBM_KEY_BITMAP_BYTES; byte_idx++) {
            uint8_t diff = target_bitmap[byte_idx] ^ g_bridge.held_key_bitmap[byte_idx];
            if (diff == 0) {
                continue;
            }
            for (int bit = 0; bit < 8; bit++) {
                if ((diff & (uint8_t)(1u << bit)) == 0) {
                    continue;
                }
                int sc = (byte_idx << 3) + bit;
                if (sc <= 0 || sc >= TMLKBM_KEY_COUNT) {
                    continue;
                }
                bool want = (target_bitmap[byte_idx] & (uint8_t)(1u << bit)) != 0;
                apply_key_state_main_thread(sc, want);
            }
        }
    }
}

static void handle_packet(const uint8_t *pkt, ssize_t len, const struct sockaddr_in *peer) {
    if (len < TMLKBM_HEADER_LEN) {
        return;
    }
    if (pkt[0] != TMLKBM_MAGIC_0 || pkt[1] != TMLKBM_MAGIC_1 || pkt[2] != TMLKBM_VERSION) {
        return;
    }

    uint8_t msg_type = pkt[3];
    uint32_t seq = read_u32_le(pkt + 4);
    uint32_t session_id = read_u32_le(pkt + 8);
    char peer_ip[INET_ADDRSTRLEN] = {0};
    inet_ntop(AF_INET, &peer->sin_addr, peer_ip, sizeof(peer_ip));

    if (msg_type == TMLKBM_MSG_DISCOVER_REQ) {
        uint8_t resp[96];
        size_t name_len = strlen(g_bridge.device_name);
        if (name_len > 63) {
            name_len = 63;
        }
        int ww = atomic_load_explicit(&g_bridge.cached_win_w, memory_order_relaxed);
        int wh = atomic_load_explicit(&g_bridge.cached_win_h, memory_order_relaxed);
        int pw = atomic_load_explicit(&g_bridge.cached_px_w, memory_order_relaxed);
        int ph = atomic_load_explicit(&g_bridge.cached_px_h, memory_order_relaxed);

        write_header(resp, TMLKBM_MSG_DISCOVER_RESP, seq, session_id);
        write_u16_le(resp + 12, (uint16_t)(ww > 0 ? ww : 0));
        write_u16_le(resp + 14, (uint16_t)(wh > 0 ? wh : 0));
        write_u16_le(resp + 16, (uint16_t)(pw > 0 ? pw : 0));
        write_u16_le(resp + 18, (uint16_t)(ph > 0 ? ph : 0));
        resp[20] = (uint8_t)name_len;
        if (name_len > 0) {
            memcpy(resp + 21, g_bridge.device_name, name_len);
        }
        sendto(g_bridge.sock_fd, resp, 21 + name_len, 0, (const struct sockaddr *)peer, sizeof(*peer));
        return;
    }

    if (msg_type == TMLKBM_MSG_PING) {
        if (len < TMLKBM_HEADER_LEN + 8) {
            return;
        }
        uint64_t client_us = read_u64_le(pkt + 12);
        int ww = atomic_load_explicit(&g_bridge.cached_win_w, memory_order_relaxed);
        int wh = atomic_load_explicit(&g_bridge.cached_win_h, memory_order_relaxed);

        uint8_t resp[25];
        write_header(resp, TMLKBM_MSG_PONG, seq, session_id);
        write_u64_le(resp + 12, client_us);
        write_u16_le(resp + 20, (uint16_t)(ww > 0 ? ww : 0));
        write_u16_le(resp + 22, (uint16_t)(wh > 0 ? wh : 0));
        resp[24] = (ww > 0 && wh > 0) ? 0x01u : 0x00u;
        sendto(g_bridge.sock_fd, resp, sizeof(resp), 0, (const struct sockaddr *)peer, sizeof(*peer));
        return;
    }

    if (session_id == 0) {
        return;
    }

    uint64_t now_ns = monotonic_now_ns();
    atomic_fetch_add_explicit(&g_bridge.rx_packets, 1, memory_order_relaxed);

    if (msg_type == TMLKBM_MSG_RELEASE_ALL) {
        pthread_mutex_lock(&g_bridge.lock);
        if (session_id != g_bridge.active_session_id) {
            reset_session_state_locked(session_id, peer_ip);
        }
        g_bridge.last_rx_ns = now_ns;
        g_bridge.last_state_seq = seq;
        g_bridge.last_motion_seq = seq;
        g_bridge.pending_dx_fp16 = 0;
        g_bridge.pending_dy_fp16 = 0;
        g_bridge.target_mouse_buttons = 0;
        memset(g_bridge.target_key_bitmap, 0, sizeof(g_bridge.target_key_bitmap));
        g_bridge.has_target_bitmap = true;
        g_bridge.bitmap_dirty = true;
        g_bridge.pending_release_all = true;
        pthread_mutex_unlock(&g_bridge.lock);
        return;
    }

    if (msg_type == TMLKBM_MSG_TEXT_UTF8) {
        if (len < TMLKBM_HEADER_LEN + 5) {
            return;
        }
        uint32_t event_id = read_u32_le(pkt + 12);
        uint8_t text_len = pkt[16];
        if (text_len == 0 || text_len > TMLKBM_TEXT_MAX_LEN || len < TMLKBM_HEADER_LEN + 5 + (ssize_t)text_len) {
            return;
        }
        pthread_mutex_lock(&g_bridge.lock);
        if (session_id != g_bridge.active_session_id) {
            reset_session_state_locked(session_id, peer_ip);
        }
        g_bridge.last_rx_ns = now_ns;
        if (event_id != 0 && (int32_t)(event_id - g_bridge.last_event_id) > 0) {
            queued_kbm_event_t qev;
            memset(&qev, 0, sizeof(qev));
            qev.kind = TMLKBM_MSG_TEXT_UTF8;
            memcpy(qev.text, pkt + 17, text_len);
            qev.text[text_len] = '\0';
            enqueue_event_locked(&qev);
            g_bridge.last_event_id = event_id;
        }
        pthread_mutex_unlock(&g_bridge.lock);
        return;
    }

    if (msg_type == TMLKBM_MSG_INPUT_FRAME) {
        if (len < TMLKBM_HEADER_LEN + 8) {
            return;
        }
        int16_t dx_fp16 = read_i16_le(pkt + 12);
        int16_t dy_fp16 = read_i16_le(pkt + 14);
        uint8_t mouse_buttons = pkt[16];
        uint8_t ev_count = pkt[17];
        uint8_t has_bitmap = pkt[18];

        if (ev_count > TMLKBM_MAX_FRAME_EVENTS) {
            return;
        }
        ssize_t expected_len = TMLKBM_HEADER_LEN + 8 + (ssize_t)ev_count * TMLKBM_EVENT_WIRE_LEN +
                               (has_bitmap ? TMLKBM_KEY_BITMAP_BYTES : 0);
        if (len < expected_len) {
            return;
        }

        pthread_mutex_lock(&g_bridge.lock);
        if (session_id != g_bridge.active_session_id) {
            reset_session_state_locked(session_id, peer_ip);
        } else if (peer_ip[0] != '\0') {
            snprintf(g_bridge.peer_ip, sizeof(g_bridge.peer_ip), "%s", peer_ip);
        }
        g_bridge.last_rx_ns = now_ns;

        if ((int32_t)(seq - g_bridge.last_motion_seq) > 0) {
            g_bridge.pending_dx_fp16 += dx_fp16;
            g_bridge.pending_dy_fp16 += dy_fp16;
            g_bridge.last_motion_seq = seq;
        }

        const uint8_t *ev_ptr = pkt + 20;
        for (uint8_t i = 0; i < ev_count; i++) {
            const uint8_t *e = ev_ptr + i * TMLKBM_EVENT_WIRE_LEN;
            uint32_t event_id = read_u32_le(e);
            uint8_t kind = e[4];
            int16_t a = read_i16_le(e + 6);
            int16_t b = read_i16_le(e + 8);
            if (event_id != 0 && (int32_t)(event_id - g_bridge.last_event_id) > 0) {
                queued_kbm_event_t qev;
                memset(&qev, 0, sizeof(qev));
                qev.kind = kind;
                qev.a = a;
                qev.b = b;
                enqueue_event_locked(&qev);
                g_bridge.last_event_id = event_id;
            }
        }

        if ((int32_t)(seq - g_bridge.last_state_seq) >= 0) {
            g_bridge.last_state_seq = seq;
            g_bridge.target_mouse_buttons = mouse_buttons & 0x1fu;
            if (has_bitmap) {
                const uint8_t *bmp = ev_ptr + (size_t)ev_count * TMLKBM_EVENT_WIRE_LEN;
                memcpy(g_bridge.target_key_bitmap, bmp, TMLKBM_KEY_BITMAP_BYTES);
                g_bridge.has_target_bitmap = true;
            }
            g_bridge.bitmap_dirty = true;
        }
        pthread_mutex_unlock(&g_bridge.lock);
    }
}

static void *wifi_kbm_rx_thread(void *arg) {
    (void)arg;
    uint8_t buf[512];

    while (!atomic_load_explicit(&g_bridge.stop_requested, memory_order_acquire)) {
        struct pollfd pfd;
        pfd.fd = g_bridge.sock_fd;
        pfd.events = POLLIN;
        pfd.revents = 0;

        int pr = poll(&pfd, 1, 100);
        if (pr <= 0) {
            continue;
        }
        if ((pfd.revents & POLLIN) == 0) {
            continue;
        }

        for (;;) {
            struct sockaddr_in peer;
            socklen_t peer_len = sizeof(peer);
            ssize_t n = recvfrom(
                g_bridge.sock_fd,
                buf,
                sizeof(buf),
                0,
                (struct sockaddr *)&peer,
                &peer_len
            );
            if (n < 0) {
                if (errno == EAGAIN || errno == EWOULDBLOCK || errno == EINTR) {
                    break;
                }
                break;
            }
            if (peer_len >= sizeof(peer) && peer.sin_family == AF_INET) {
                handle_packet(buf, n, &peer);
            }
        }
    }

    return NULL;
}

bool wifi_kbm_bridge_start(uint16_t port) {
    if (g_bridge.running) {
        return true;
    }

    memset(g_bridge.device_name, 0, sizeof(g_bridge.device_name));
    size_t dev_len = sizeof(g_bridge.device_name) - 1;
    if (sysctlbyname("hw.machine", g_bridge.device_name, &dev_len, NULL, 0) != 0 || g_bridge.device_name[0] == '\0') {
        snprintf(g_bridge.device_name, sizeof(g_bridge.device_name), "iPadOS");
    }

    int fd = socket(AF_INET, SOCK_DGRAM, 0);
    if (fd < 0) {
        return false;
    }

    int one = 1;
    setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &one, sizeof(one));
    setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &one, sizeof(one));
    int rcvbuf = 262144;
    int sndbuf = 65536;
    setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &rcvbuf, sizeof(rcvbuf));
    setsockopt(fd, SOL_SOCKET, SO_SNDBUF, &sndbuf, sizeof(sndbuf));

    int flags = fcntl(fd, F_GETFL, 0);
    if (flags >= 0) {
        fcntl(fd, F_SETFL, flags | O_NONBLOCK);
    }

    struct sockaddr_in addr;
    memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_ANY);
    addr.sin_port = htons(port);
    if (bind(fd, (const struct sockaddr *)&addr, sizeof(addr)) != 0) {
        close(fd);
        return false;
    }

    g_bridge.sock_fd = fd;
    g_bridge.port = port;
    atomic_store_explicit(&g_bridge.stop_requested, false, memory_order_release);
    atomic_store_explicit(&g_bridge.rx_packets, 0, memory_order_relaxed);
    SDL_TML_SetPumpCallback(wifi_kbm_bridge_pump_main_thread);

    if (pthread_create(&g_bridge.thread, NULL, wifi_kbm_rx_thread, NULL) != 0) {
        SDL_TML_SetPumpCallback(NULL);
        close(fd);
        g_bridge.sock_fd = -1;
        return false;
    }

    g_bridge.running = true;
    return true;
}

void wifi_kbm_bridge_stop(void) {
    if (!g_bridge.running) {
        return;
    }
    atomic_store_explicit(&g_bridge.stop_requested, true, memory_order_release);
    if (g_bridge.sock_fd >= 0) {
        close(g_bridge.sock_fd);
        g_bridge.sock_fd = -1;
    }
    pthread_join(g_bridge.thread, NULL);
    SDL_TML_SetPumpCallback(NULL);
    release_all_held_main_thread();
    g_bridge.running = false;
}

bool wifi_kbm_bridge_get_local_ip(char *buf, size_t len) {
    if (!buf || len == 0) {
        return false;
    }
    buf[0] = '\0';

    struct ifaddrs *ifaddr = NULL;
    if (getifaddrs(&ifaddr) != 0 || !ifaddr) {
        return false;
    }

    char fallback[INET_ADDRSTRLEN] = {0};
    bool found = false;

    for (struct ifaddrs *ifa = ifaddr; ifa != NULL; ifa = ifa->ifa_next) {
        if (!ifa->ifa_addr || ifa->ifa_addr->sa_family != AF_INET) {
            continue;
        }
        if ((ifa->ifa_flags & IFF_UP) == 0 || (ifa->ifa_flags & IFF_LOOPBACK) != 0) {
            continue;
        }
        const struct sockaddr_in *sa = (const struct sockaddr_in *)ifa->ifa_addr;
        char tmp[INET_ADDRSTRLEN] = {0};
        if (!inet_ntop(AF_INET, &sa->sin_addr, tmp, sizeof(tmp))) {
            continue;
        }
        if (ifa->ifa_name && strcmp(ifa->ifa_name, "en0") == 0) {
            snprintf(buf, len, "%s", tmp);
            found = true;
            break;
        }
        if (fallback[0] == '\0') {
            snprintf(fallback, sizeof(fallback), "%s", tmp);
        }
    }

    freeifaddrs(ifaddr);

    if (!found && fallback[0] != '\0') {
        snprintf(buf, len, "%s", fallback);
        found = true;
    }
    return found;
}

void wifi_kbm_bridge_get_status(char *buf, size_t len) {
    if (!buf || len == 0) {
        return;
    }
    if (!g_bridge.running) {
        snprintf(buf, len, "WiFi KBM bridge not running");
        return;
    }

    char local_ip[INET_ADDRSTRLEN] = "0.0.0.0";
    if (!wifi_kbm_bridge_get_local_ip(local_ip, sizeof(local_ip))) {
        snprintf(local_ip, sizeof(local_ip), "<check WiFi>");
    }

    char peer[INET_ADDRSTRLEN] = {0};
    uint64_t last_rx_ns = 0;
    pthread_mutex_lock(&g_bridge.lock);
    snprintf(peer, sizeof(peer), "%s", g_bridge.peer_ip);
    last_rx_ns = g_bridge.last_rx_ns;
    pthread_mutex_unlock(&g_bridge.lock);

    uint64_t now_ns = monotonic_now_ns();
    bool connected = (peer[0] != '\0' && last_rx_ns != 0 && now_ns >= last_rx_ns &&
                      (now_ns - last_rx_ns) < 5000000000ULL);
    uint32_t pkts = (uint32_t)atomic_load_explicit(&g_bridge.rx_packets, memory_order_relaxed);

    if (connected) {
        snprintf(
            buf,
            len,
            "UDP %s:%u | CONNECTED (%s, rx=%u pkts)",
            local_ip,
            (unsigned)g_bridge.port,
            peer,
            (unsigned)pkts
        );
    } else {
        snprintf(
            buf,
            len,
            "UDP %s:%u | waiting for Linux tml-kbm-bridge",
            local_ip,
            (unsigned)g_bridge.port
        );
    }
}
