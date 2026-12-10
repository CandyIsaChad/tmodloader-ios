#ifndef HUD_OVERLAY_H
#define HUD_OVERLAY_H

#include <stdbool.h>
#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef void (*hud_action_cb)(void);

void hud_attach_to_uikit_window(
    void *ui_window_ptr,
    hud_action_cb on_refresh,
    hud_action_cb on_map_jit,
    hud_action_cb on_jit26,
    hud_action_cb on_boot_coreclr,
    hud_action_cb on_test_monomod,
    hud_action_cb on_open_steam_ui,
    hud_action_cb on_launch_tml
);

void hud_detach(void);
void hud_set_idle_timer_disabled(bool disabled);
void hud_log(const char *line);
void hud_update_gamepad_status(const char *status_line, float norm_x, float norm_y, bool pressed);
void hud_get_ios_info(char *os_ver, size_t os_len, char *docs_dir, size_t docs_len);
void hud_get_bundle_id(char *bundle_id, size_t len);

#ifdef __cplusplus
}
#endif

#endif /* HUD_OVERLAY_H */
