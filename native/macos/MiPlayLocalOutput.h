#pragma once
#include <stdbool.h>
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif
bool mp_local_transport_supported(uint32_t transport);
int mp_local_start(const char *uid, void **handle);
void mp_local_stop(void *handle);
int mp_local_alive(void *handle);
void mp_local_clear(void *handle);
void mp_local_write(void *handle, const int16_t *samples, int frames, uint64_t captureUs,
                   double offsetUs, uint64_t referenceUs, int volume, int trimMs);
#ifdef __cplusplus
}
#endif
