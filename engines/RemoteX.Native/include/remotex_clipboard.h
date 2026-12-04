#pragma once

#include <stdint.h>
#include "remotex_capture.h"

#ifdef __cplusplus
extern "C" {
#endif

typedef void (REMOTEX_CALL *RemoteXClipboardTextCallback)(
    const uint8_t* utf8Data,
    int32_t utf8ByteLength,
    uint32_t sequenceNumber,
    void* userData);

REMOTEX_API int32_t REMOTEX_CALL remotex_clipboard_create(
    int32_t maxTextBytes,
    RemoteXClipboardTextCallback onTextChanged,
    void* userData,
    void** outMonitorHandle);

REMOTEX_API int32_t REMOTEX_CALL remotex_clipboard_start(void* monitorHandle);

REMOTEX_API int32_t REMOTEX_CALL remotex_clipboard_stop(void* monitorHandle);

REMOTEX_API int32_t REMOTEX_CALL remotex_clipboard_set_text(
    void* monitorHandle,
    const uint8_t* utf8Data,
    int32_t utf8ByteLength,
    uint32_t* outSequenceNumber);

REMOTEX_API uint32_t REMOTEX_CALL remotex_clipboard_get_sequence_number(void);

REMOTEX_API void REMOTEX_CALL remotex_clipboard_destroy(void* monitorHandle);

#ifdef __cplusplus
}
#endif
