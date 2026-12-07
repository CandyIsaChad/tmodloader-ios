#ifndef STEAM_UI_H
#define STEAM_UI_H

#ifdef __cplusplus
extern "C" {
#endif

void steam_ui_present(void *ui_window_ptr);
void steam_ui_set_launch_callback(void (*on_launch_tml)(void));
void steam_ui_dismiss(void);

#ifdef __cplusplus
}
#endif

#endif /* STEAM_UI_H */
