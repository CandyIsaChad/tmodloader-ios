#ifndef CORECLR_HOST_H
#define CORECLR_HOST_H

#ifdef __cplusplus
extern "C" {
#endif

void coreclr_host_boot_async(void);
void coreclr_host_test_monomod_async(void);

#ifdef __cplusplus
}
#endif

#endif /* CORECLR_HOST_H */
