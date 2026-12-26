#ifndef QSM_BRIDGE_VERIFY_H
#define QSM_BRIDGE_VERIFY_H

#include <stdint.h>

typedef void (*qsm_add_icall_fn)(const char *name, const void *fn);

/*
 * Overlays the APK's port runtime DLLs into managed_dir and verifies the shim
 * against the build anchor compiled into libil2cpp.so. Returns 1 on success,
 * 0 on any mismatch or I/O error.
 */
int qsm_bridge_verify_managed(const char *managed_dir);

/*
 * Registers native verification internal calls with Mono before managed
 * assemblies are loaded.
 */
void qsm_bridge_register_icalls(qsm_add_icall_fn add_icall);

#endif
