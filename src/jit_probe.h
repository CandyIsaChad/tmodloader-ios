#ifndef JIT_PROBE_H
#define JIT_PROBE_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

bool jit_get_cs_status(uint32_t *out_flags);
size_t jit_get_available_memory_mb(void);
void jit_get_machine_model(char *buf, size_t len);

void jit_probe_classic_map_jit(char *out, size_t out_len);
void jit_probe_stikdebug_jit26(char *out, size_t out_len);

#ifdef __cplusplus
}
#endif

#endif /* JIT_PROBE_H */
