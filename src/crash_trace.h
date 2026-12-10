#ifndef CRASH_TRACE_H
#define CRASH_TRACE_H

#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

void crash_trace_init(const char *docs_dir);
void crash_trace_reset(void);
void crash_trace_capture_stdio(void);
void crash_trace_enter_gameplay_mode(void);
void crash_trace_step(const char *msg);
void crash_trace_set_txm_range(void *rx, void *rw, size_t size);
void crash_trace_install_handlers(void);

#ifdef __cplusplus
}
#endif

#endif /* CRASH_TRACE_H */
