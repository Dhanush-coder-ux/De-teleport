#pragma once

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32)
  #ifdef REMOTEX_NATIVE_EXPORTS
    #define REMOTEX_API __declspec(dllexport)
  #else
    #define REMOTEX_API __declspec(dllimport)
  #endif
  #define REMOTEX_CALL __stdcall
#else
  #define REMOTEX_API
  #define REMOTEX_CALL
#endif

typedef enum RemoteXCaptureStatus
{
    REMOTEX_OK = 0,
    REMOTEX_ERR_INVALID_ARG = 1,
    REMOTEX_ERR_UNSUPPORTED = 2,
    REMOTEX_ERR_ACCESS_DENIED = 3,
    REMOTEX_ERR_MONITOR_NOT_FOUND = 4,
    REMOTEX_ERR_DISPLAY_DISCONNECTED = 5,
    REMOTEX_ERR_DEVICE_LOST = 6,
    REMOTEX_ERR_ALREADY_RUNNING = 7,
    REMOTEX_ERR_NOT_RUNNING = 8,
    REMOTEX_ERR_INTERNAL = 9
} RemoteXCaptureStatus;

typedef enum RemoteXBackendKind
{
    REMOTEX_BACKEND_AUTO = 0,
    REMOTEX_BACKEND_WGC = 1,
    REMOTEX_BACKEND_DXGI = 2
} RemoteXBackendKind;

typedef struct RemoteXMonitorInfo
{
    uint64_t hmonitor;
    int32_t left;
    int32_t top;
    int32_t width;
    int32_t height;
    int32_t isPrimary;
    double scaleFactor;
    wchar_t monitorId[128];
    wchar_t friendlyName[128];
} RemoteXMonitorInfo;

typedef void (REMOTEX_CALL *RemoteXFrameCallback)(
    void* userContext,
    const uint8_t* bgraData,
    int32_t width,
    int32_t height,
    int32_t stride,
    int64_t qpcTimestamp,
    int32_t backendUsed);

typedef void (REMOTEX_CALL *RemoteXGpuFrameCallback)(
    void* userContext,
    void* d3d11Device,
    void* d3d11Texture2D,
    int32_t width,
    int32_t height,
    int64_t qpcTimestamp,
    int32_t backendUsed);

typedef void (REMOTEX_CALL *RemoteXStatusCallback)(
    void* userContext,
    int32_t statusCode,
    const wchar_t* message);

REMOTEX_API int32_t REMOTEX_CALL remotex_capture_is_wgc_supported(void);

REMOTEX_API int32_t REMOTEX_CALL remotex_enumerate_monitors(
    RemoteXMonitorInfo* buffer,
    int32_t capacity,
    int32_t* outCount);

REMOTEX_API int32_t REMOTEX_CALL remotex_capture_create(
    uint64_t hmonitor,
    int32_t targetFps,
    int32_t captureCursor,
    int32_t preferredBackend,
    RemoteXFrameCallback onFrame,
    RemoteXStatusCallback onStatus,
    void* userContext,
    void** outSessionHandle,
    int32_t* outSelectedBackend);

REMOTEX_API int32_t REMOTEX_CALL remotex_capture_set_gpu_callback(
    void* sessionHandle,
    RemoteXGpuFrameCallback onGpuFrame,
    void* gpuUserContext,
    int32_t suppressCpuReadbackWhenGpuAttached);

REMOTEX_API void REMOTEX_CALL remotex_capture_release_gpu_frame(void* d3d11Texture2D);

REMOTEX_API int32_t REMOTEX_CALL remotex_capture_start(void* sessionHandle);
REMOTEX_API int32_t REMOTEX_CALL remotex_capture_stop(void* sessionHandle);
REMOTEX_API void REMOTEX_CALL remotex_capture_destroy(void* sessionHandle);
REMOTEX_API void REMOTEX_CALL remotex_capture_get_last_error(wchar_t* buffer, int32_t capacity);

#ifdef __cplusplus
}
#endif
