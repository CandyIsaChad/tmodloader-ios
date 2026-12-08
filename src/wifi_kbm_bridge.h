#ifndef WIFI_KBM_BRIDGE_H
#define WIFI_KBM_BRIDGE_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define WIFI_KBM_DEFAULT_PORT 27410u

bool wifi_kbm_bridge_start(uint16_t port);
void wifi_kbm_bridge_stop(void);
bool wifi_kbm_bridge_get_local_ip(char *buf, size_t len);
void wifi_kbm_bridge_get_status(char *buf, size_t len);

#ifdef __cplusplus
}
#endif

#endif /* WIFI_KBM_BRIDGE_H */
