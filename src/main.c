#include <SDL3/SDL.h>
#include <SDL3/SDL_main.h>
#include <FNA3D.h>

#include "coreclr_host.h"
#include "crash_trace.h"
#include "hud_overlay.h"
#include "jit_probe.h"
#include "steam_ui.h"
#include "wifi_kbm_bridge.h"

#include <math.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>

static FNA3D_Device *g_device = NULL;
static SDL_Window *g_window = NULL;
static SDL_Gamepad *g_gamepad = NULL;
static void *g_ui_window = NULL;
static atomic_bool g_launch_tml_requested = false;
static atomic_bool g_launch_tml_preparing = false;

static void fna_log_info(const char *msg) {
    char buf[512];
    snprintf(buf, sizeof(buf), "[FNA3D INFO] %s", msg ? msg : "");
    hud_log(buf);
}

static void fna_log_warn(const char *msg) {
    char buf[512];
    snprintf(buf, sizeof(buf), "[FNA3D WARN] %s", msg ? msg : "");
    hud_log(buf);
}

static void fna_log_error(const char *msg) {
    char buf[512];
    snprintf(buf, sizeof(buf), "[FNA3D ERR ] %s", msg ? msg : "");
    hud_log(buf);
}

static void log_environment_report(void) {
    char machine[128];
    char os_ver[64];
    char docs_dir[512];
    char bundle_id[256];
    char line[768];

    jit_get_machine_model(machine, sizeof(machine));
    hud_get_ios_info(os_ver, sizeof(os_ver), docs_dir, sizeof(docs_dir));
    hud_get_bundle_id(bundle_id, sizeof(bundle_id));

    uint32_t cs_flags = 0;
    bool cs_ok = jit_get_cs_status(&cs_flags);
    bool cs_debugged = cs_ok && ((cs_flags & 0x10000000u) != 0);
    size_t avail_mb = jit_get_available_memory_mb();
    int cpus = SDL_GetNumLogicalCPUCores();
    int sdl_ver = SDL_GetVersion();

    hud_log("------------------------------------------------------------");
    snprintf(
        line,
        sizeof(line),
        "[SYS] Device: %s | iPadOS: %s | CPUs: %d | PID: %d | Bundle: %s",
        machine,
        os_ver,
        cpus,
        (int)getpid(),
        bundle_id
    );
    hud_log(line);

    snprintf(
        line,
        sizeof(line),
        "[MEM] Available proc memory: %zu MB (%s)",
        avail_mb,
        avail_mb >= 3500 ? "High-RAM entitlement likely ACTIVE" : "Standard RAM ceiling"
    );
    hud_log(line);

    snprintf(
        line,
        sizeof(line),
        "[JIT] csops ok=%s | flags=0x%08x | CS_DEBUGGED=%s",
        cs_ok ? "yes" : "no",
        cs_flags,
        cs_debugged ? "YES" : "NO"
    );
    hud_log(line);

    snprintf(line, sizeof(line), "[FS ] Documents: %s", docs_dir);
    hud_log(line);

    snprintf(
        line,
        sizeof(line),
        "[SDL] Version: %d.%d.%d | GPU driver hint: metal",
        SDL_VERSIONNUM_MAJOR(sdl_ver),
        SDL_VERSIONNUM_MINOR(sdl_ver),
        SDL_VERSIONNUM_MICRO(sdl_ver)
    );
    hud_log(line);

    if (g_device) {
        int32_t max_tex_slots = 0;
        int32_t max_vtx_slots = 0;
        FNA3D_GetMaxTextureSlots(g_device, &max_tex_slots, &max_vtx_slots);
        uint8_t dxt1 = FNA3D_SupportsDXT1(g_device);
        int w_px = 0;
        int h_px = 0;
        SDL_GetWindowSizeInPixels(g_window, &w_px, &h_px);
        snprintf(
            line,
            sizeof(line),
            "[FNA] Backbuffer: %dx%d | MaxTexSlots=%d/%d | SupportsDXT1=%u",
            w_px,
            h_px,
            max_tex_slots,
            max_vtx_slots,
            (unsigned)dxt1
        );
        hud_log(line);
    }

    if (g_gamepad) {
        const char *name = SDL_GetGamepadName(g_gamepad);
        const char *serial = SDL_GetGamepadSerial(g_gamepad);
        snprintf(
            line,
            sizeof(line),
            "[PAD] Connected: %s (serial=%s)",
            name ? name : "Unknown",
            serial ? serial : "n/a"
        );
        hud_log(line);
    } else {
        hud_log("[PAD] No gamepad connected yet. Connect DualSense via Bluetooth/USB-C.");
    }

    {
        char kbm_status[256];
        wifi_kbm_bridge_get_status(kbm_status, sizeof(kbm_status));
        snprintf(line, sizeof(line), "[KBM] %s", kbm_status);
        hud_log(line);
    }
}

static void on_refresh_clicked(void) {
    log_environment_report();
}

static void on_map_jit_clicked(void) {
    char res[512];
    jit_probe_classic_map_jit(res, sizeof(res));
    hud_log(res);
}

static void on_jit26_clicked(void) {
    char res[512];
    jit_probe_stikdebug_jit26(res, sizeof(res));
    hud_log(res);
}

static void on_open_steam_ui_clicked(void) {
    steam_ui_present(g_ui_window);
}

static void on_tml_prepared(bool ok) {
    atomic_store(&g_launch_tml_preparing, false);
    if (ok) {
        hud_log("[TML] Prepared! Transitioning UIKit main thread to tModLoader 1.4.5...");
        atomic_store(&g_launch_tml_requested, true);
    } else {
        hud_log("[TML] Prepare failed. Check log / StikDebug JIT / Steam & Mods setup.");
    }
}

static void on_launch_tml_clicked(void) {
    bool expected = false;
    if (!atomic_compare_exchange_strong(&g_launch_tml_preparing, &expected, true)) {
        hud_log("[TML] tModLoader preparation already in progress...");
        return;
    }
    hud_log("[TML] Preparing tModLoader 1.4.5 on 8 MiB worker thread...");
    coreclr_host_prepare_tml_async(on_tml_prepared);
}

static void open_first_available_gamepad(void) {
    if (g_gamepad) {
        return;
    }
    int count = 0;
    SDL_JoystickID *ids = SDL_GetGamepads(&count);
    if (ids) {
        if (count > 0) {
            g_gamepad = SDL_OpenGamepad(ids[0]);
            if (g_gamepad) {
                char msg[256];
                snprintf(msg, sizeof(msg), "[PAD] Opened: %s", SDL_GetGamepadName(g_gamepad));
                hud_log(msg);
            }
        }
        SDL_free(ids);
    }
}

static float norm_axis(SDL_Gamepad *pad, SDL_GamepadAxis axis) {
    if (!pad) {
        return 0.0f;
    }
    Sint16 v = SDL_GetGamepadAxis(pad, axis);
    float f = (float)v / 32767.0f;
    if (fabsf(f) < 0.06f) {
        return 0.0f;
    }
    if (f > 1.0f) f = 1.0f;
    if (f < -1.0f) f = -1.0f;
    return f;
}

int main(int argc, char *argv[]) {
    (void)argc;
    (void)argv;

    FNA3D_HookLogFunctions(fna_log_info, fna_log_warn, fna_log_error);

    SDL_SetHint("FNA3D_FORCE_DRIVER", "Metal");
    SDL_SetHint(SDL_HINT_GPU_DRIVER, "metal");

    if (!SDL_Init(SDL_INIT_VIDEO | SDL_INIT_GAMEPAD | SDL_INIT_EVENTS)) {
        fprintf(stderr, "SDL_Init failed: %s\n", SDL_GetError());
        return 1;
    }

    if (!wifi_kbm_bridge_start(WIFI_KBM_DEFAULT_PORT)) {
        fprintf(stderr, "Warning: WiFi KBM UDP bridge failed to bind port %u.\n", (unsigned)WIFI_KBM_DEFAULT_PORT);
    }

    uint32_t fna_flags = FNA3D_PrepareWindowAttributes();
    g_window = SDL_CreateWindow(
        "tModLoader iOS Probe",
        1280,
        800,
        SDL_WINDOW_FULLSCREEN | SDL_WINDOW_HIGH_PIXEL_DENSITY | fna_flags
    );
    if (!g_window) {
        fprintf(stderr, "SDL_CreateWindow failed: %s\n", SDL_GetError());
        SDL_Quit();
        return 1;
    }

    int w_px = 0;
    int h_px = 0;
    SDL_GetWindowSizeInPixels(g_window, &w_px, &h_px);

    FNA3D_PresentationParameters pp;
    memset(&pp, 0, sizeof(pp));
    pp.backBufferWidth = w_px > 0 ? w_px : 1280;
    pp.backBufferHeight = h_px > 0 ? h_px : 800;
    pp.backBufferFormat = 0; /* FNA3D_SURFACEFORMAT_COLOR */
    pp.multiSampleCount = 0;
    pp.deviceWindowHandle = g_window;
    pp.isFullScreen = 1;
    pp.depthStencilFormat = 0; /* FNA3D_DEPTHFORMAT_NONE */
    pp.presentationInterval = FNA3D_PRESENTINTERVAL_ONE;
    pp.displayOrientation = FNA3D_DISPLAYORIENTATION_DEFAULT;
    pp.renderTargetUsage = FNA3D_RENDERTARGETUSAGE_DISCARDCONTENTS;

    g_device = FNA3D_CreateDevice(&pp, 0);

    void *ui_window = SDL_GetPointerProperty(
        SDL_GetWindowProperties(g_window),
        SDL_PROP_WINDOW_UIKIT_WINDOW_POINTER,
        NULL
    );
    g_ui_window = ui_window;
    hud_attach_to_uikit_window(
        ui_window,
        on_refresh_clicked,
        on_map_jit_clicked,
        on_jit26_clicked,
        coreclr_host_boot_async,
        coreclr_host_test_monomod_async,
        on_open_steam_ui_clicked,
        on_launch_tml_clicked
    );
    steam_ui_set_launch_callback(on_launch_tml_clicked);

    if (!g_device) {
        char err_buf[256];
        snprintf(err_buf, sizeof(err_buf), "[FNA] FNA3D_CreateDevice FAILED! SDL_GetError=%s", SDL_GetError());
        hud_log(err_buf);
    }

    open_first_available_gamepad();
    log_environment_report();

    {
        char os_ver_tmp[64];
        char docs_tmp[512];
        hud_get_ios_info(os_ver_tmp, sizeof(os_ver_tmp), docs_tmp, sizeof(docs_tmp));
        crash_trace_init(docs_tmp);
        crash_trace_install_handlers();
    }

    bool running = true;
    bool launch_tml = false;
    Uint64 last_fps_tick = SDL_GetTicks();
    Uint64 last_hud_tick = last_fps_tick;
    Uint32 frames = 0;
    float fps = 0.0f;
    float smooth_lx = 0.0f;
    float smooth_ly = 0.0f;

    while (running) {
        SDL_Event ev;
        while (SDL_PollEvent(&ev)) {
            switch (ev.type) {
                case SDL_EVENT_QUIT:
                case SDL_EVENT_TERMINATING:
                    running = false;
                    break;
                case SDL_EVENT_GAMEPAD_ADDED:
                    if (!g_gamepad) {
                        g_gamepad = SDL_OpenGamepad(ev.gdevice.which);
                        if (g_gamepad) {
                            char msg[256];
                            snprintf(msg, sizeof(msg), "[PAD] Added: %s", SDL_GetGamepadName(g_gamepad));
                            hud_log(msg);
                        }
                    }
                    break;
                case SDL_EVENT_GAMEPAD_REMOVED:
                    if (g_gamepad && SDL_GetGamepadID(g_gamepad) == ev.gdevice.which) {
                        hud_log("[PAD] Gamepad disconnected.");
                        SDL_CloseGamepad(g_gamepad);
                        g_gamepad = NULL;
                        open_first_available_gamepad();
                    }
                    break;
                case SDL_EVENT_WINDOW_PIXEL_SIZE_CHANGED:
                    if (g_device && g_window) {
                        SDL_GetWindowSizeInPixels(g_window, &w_px, &h_px);
                        if (w_px > 0 && h_px > 0) {
                            pp.backBufferWidth = w_px;
                            pp.backBufferHeight = h_px;
                            FNA3D_ResetBackbuffer(g_device, &pp);
                        }
                    }
                    break;
                default:
                    break;
            }
        }

        float lx = norm_axis(g_gamepad, SDL_GAMEPAD_AXIS_LEFTX);
        float ly = norm_axis(g_gamepad, SDL_GAMEPAD_AXIS_LEFTY);
        smooth_lx += (lx - smooth_lx) * 0.35f;
        smooth_ly += (ly - smooth_ly) * 0.35f;
        float rx = norm_axis(g_gamepad, SDL_GAMEPAD_AXIS_RIGHTX);
        float ry = norm_axis(g_gamepad, SDL_GAMEPAD_AXIS_RIGHTY);
        float lt = norm_axis(g_gamepad, SDL_GAMEPAD_AXIS_LEFT_TRIGGER);
        float rt = norm_axis(g_gamepad, SDL_GAMEPAD_AXIS_RIGHT_TRIGGER);

        bool btn_s = g_gamepad && SDL_GetGamepadButton(g_gamepad, SDL_GAMEPAD_BUTTON_SOUTH);
        bool btn_e = g_gamepad && SDL_GetGamepadButton(g_gamepad, SDL_GAMEPAD_BUTTON_EAST);
        bool btn_w = g_gamepad && SDL_GetGamepadButton(g_gamepad, SDL_GAMEPAD_BUTTON_WEST);
        bool btn_n = g_gamepad && SDL_GetGamepadButton(g_gamepad, SDL_GAMEPAD_BUTTON_NORTH);
        bool btn_l1 = g_gamepad && SDL_GetGamepadButton(g_gamepad, SDL_GAMEPAD_BUTTON_LEFT_SHOULDER);
        bool btn_r1 = g_gamepad && SDL_GetGamepadButton(g_gamepad, SDL_GAMEPAD_BUTTON_RIGHT_SHOULDER);
        bool any_face = btn_s || btn_e || btn_w || btn_n;

        Uint64 now = SDL_GetTicks();
        float t = (float)now * 0.001f;

        if (g_device) {
            FNA3D_Vec4 clear_color;
            clear_color.x = 0.06f + 0.25f * rt + (btn_e ? 0.20f : 0.0f);
            clear_color.y = 0.10f + 0.06f * sinf(t * 1.4f) + 0.20f * lt + (btn_s ? 0.15f : 0.0f);
            clear_color.z = 0.18f + 0.08f * cosf(t * 1.1f) + (btn_w ? 0.22f : 0.0f);
            clear_color.w = 1.0f;

            FNA3D_Clear(
                g_device,
                FNA3D_CLEAROPTIONS_TARGET,
                &clear_color,
                1.0f,
                0
            );
            FNA3D_SwapBuffers(g_device, NULL, NULL, g_window);
        }

        frames++;
        if (now - last_fps_tick >= 500) {
            fps = (float)frames * 1000.0f / (float)(now - last_fps_tick);
            frames = 0;
            last_fps_tick = now;
        }

        if (now - last_hud_tick >= 8) {
            last_hud_tick = now;
            char status[256];
            if (g_gamepad) {
                snprintf(
                    status,
                    sizeof(status),
                    "FPS: %.1f | DualSense L(%.2f,%.2f) R(%.2f,%.2f) LT:%.2f RT:%.2f | %s%s%s%s%s%s",
                    fps,
                    lx,
                    ly,
                    rx,
                    ry,
                    lt,
                    rt,
                    btn_s ? "X " : "",
                    btn_e ? "O " : "",
                    btn_w ? "[] " : "",
                    btn_n ? "/\\ " : "",
                    btn_l1 ? "L1 " : "",
                    btn_r1 ? "R1 " : ""
                );
            } else {
                snprintf(status, sizeof(status), "FPS: %.1f | Gamepad: none (pair DualSense to test sticks)", fps);
            }
            hud_update_gamepad_status(status, smooth_lx, smooth_ly, any_face);
        }

        if (atomic_load(&g_launch_tml_requested)) {
            launch_tml = true;
            running = false;
            break;
        }
    }

    steam_ui_dismiss();
    hud_detach();

    if (g_gamepad) {
        SDL_CloseGamepad(g_gamepad);
        g_gamepad = NULL;
    }
    if (g_device) {
        FNA3D_DestroyDevice(g_device);
        g_device = NULL;
    }
    if (g_window) {
        SDL_DestroyWindow(g_window);
        g_window = NULL;
    }

    if (launch_tml) {
        SDL_QuitSubSystem(SDL_INIT_GAMEPAD | SDL_INIT_VIDEO | SDL_INIT_EVENTS);

        SDL_SetHint("FNA3D_FORCE_DRIVER", "Metal");
        SDL_SetHint(SDL_HINT_GPU_DRIVER, "metal");
        SDL_SetHint("SDL_IOS_HIDE_HOME_INDICATOR", "1");
        SDL_SetHint(SDL_HINT_VIDEO_ALLOW_SCREENSAVER, "0");
        SDL_DisableScreenSaver();
        hud_set_idle_timer_disabled(true);

        crash_trace_step("[TML] Handing UIKit main thread to tModLoader 1.4.5...");
        crash_trace_enter_gameplay_mode();
        int rc = coreclr_host_run_tml_on_main_thread();
        hud_set_idle_timer_disabled(false);
        char msg[128];
        snprintf(msg, sizeof(msg), "[TML] tModLoader 1.4.5 exited with code %d.", rc);
        crash_trace_step(msg);
        wifi_kbm_bridge_stop();
        SDL_Quit();
        return rc;
    }

    wifi_kbm_bridge_stop();
    SDL_Quit();
    return 0;
}
