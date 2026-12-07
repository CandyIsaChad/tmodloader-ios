#ifndef CORECLR_HOST_H
#define CORECLR_HOST_H

#include <stdbool.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef void (*coreclr_steam_event_cb)(const char *event_type, const char *json_payload);
typedef void (*coreclr_steam_prompt_cb)(const char *title, const char *message, int request_id);

void coreclr_host_boot_async(void);
void coreclr_host_test_monomod_async(void);

bool coreclr_host_is_ready(void);
void coreclr_host_set_steam_callbacks(coreclr_steam_event_cb on_event, coreclr_steam_prompt_cb on_prompt);
void coreclr_host_boot_and_init_steam_async(void (*on_done)(bool ok));
void coreclr_host_steam_command(const char *cmd, const char *json_args);

void coreclr_host_prepare_tml_async(void (*on_done)(bool ok));
int coreclr_host_run_tml_on_main_thread(void);

#ifdef __cplusplus
}
#endif

#endif /* CORECLR_HOST_H */
