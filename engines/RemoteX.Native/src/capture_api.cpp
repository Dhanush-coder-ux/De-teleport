#include "capture_internal.h"
#include <winrt/Windows.Graphics.Capture.h>
#include <cwchar>
#include <sstream>

namespace
{
    thread_local std::wstring g_lastError;

    struct NativeSessionHandle
    {
        remotex::native::ICaptureBackendSession* backend = nullptr;
    };
}

namespace remotex::native
{
    void SetLastErrorMessage(const std::wstring& msg)
    {
        g_lastError = msg;
    }

    std::wstring FormatHresultMessage(const wchar_t* prefix, HRESULT hr)
    {
        std::wostringstream ss;
        ss << (prefix ? prefix : L"Native error") << L" (HRESULT=0x" << std::hex << static_cast<uint32_t>(hr) << L")";
        return ss.str();
    }

    int32_t MapHresultToStatus(HRESULT hr)
    {
        switch (hr)
        {
        case S_OK:
            return REMOTEX_OK;
        case E_ACCESSDENIED:
        case DXGI_ERROR_ACCESS_DENIED:
            return REMOTEX_ERR_ACCESS_DENIED;
        case DXGI_ERROR_UNSUPPORTED:
        case E_NOTIMPL:
            return REMOTEX_ERR_UNSUPPORTED;
        case DXGI_ERROR_NOT_FOUND:
            return REMOTEX_ERR_MONITOR_NOT_FOUND;
        case DXGI_ERROR_ACCESS_LOST:
        case DXGI_ERROR_DEVICE_REMOVED:
        case DXGI_ERROR_DEVICE_RESET:
            return REMOTEX_ERR_DEVICE_LOST;
        case DXGI_ERROR_NOT_CURRENTLY_AVAILABLE:
            return REMOTEX_ERR_ACCESS_DENIED;
        default:
            return REMOTEX_ERR_INTERNAL;
        }
    }
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_capture_is_wgc_supported(void)
{
    remotex::native::ComApartmentScope comScope;
    try
    {
        return winrt::Windows::Graphics::Capture::GraphicsCaptureSession::IsSupported() ? 1 : 0;
    }
    catch (...)
    {
        return 0;
    }
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_capture_create(
    uint64_t hmonitor,
    int32_t targetFps,
    int32_t captureCursor,
    int32_t preferredBackend,
    RemoteXFrameCallback onFrame,
    RemoteXStatusCallback onStatus,
    void* userContext,
    void** outSessionHandle,
    int32_t* outSelectedBackend)
{
    if (!hmonitor || !onFrame || !outSessionHandle)
    {
        remotex::native::SetLastErrorMessage(L"Invalid arguments supplied to remotex_capture_create.");
        return REMOTEX_ERR_INVALID_ARG;
    }

    *outSessionHandle = nullptr;
    if (outSelectedBackend)
    {
        *outSelectedBackend = REMOTEX_BACKEND_AUTO;
    }

    HMONITOR monitor = reinterpret_cast<HMONITOR>(static_cast<uintptr_t>(hmonitor));
    MONITORINFO mi{};
    mi.cbSize = sizeof(mi);
    if (!::GetMonitorInfoW(monitor, &mi))
    {
        remotex::native::SetLastErrorMessage(L"Target HMONITOR is invalid or disconnected.");
        return REMOTEX_ERR_MONITOR_NOT_FOUND;
    }

    remotex::native::ICaptureBackendSession* backend = nullptr;
    int32_t status = REMOTEX_ERR_UNSUPPORTED;

    if (preferredBackend == REMOTEX_BACKEND_DXGI)
    {
        status = remotex::native::CreateDxgiCaptureSession(
            monitor, targetFps, captureCursor != 0, onFrame, onStatus, userContext, &backend);
    }
    else if (preferredBackend == REMOTEX_BACKEND_WGC)
    {
        status = remotex::native::CreateWgcCaptureSession(
            monitor, targetFps, captureCursor != 0, onFrame, onStatus, userContext, &backend);
    }
    else
    {
        // Auto: WGC primary, DXGI Desktop Duplication fallback
        status = remotex::native::CreateWgcCaptureSession(
            monitor, targetFps, captureCursor != 0, onFrame, onStatus, userContext, &backend);

        if (status != REMOTEX_OK)
        {
            std::wstring wgcErr = g_lastError;
            int32_t dxgiStatus = remotex::native::CreateDxgiCaptureSession(
                monitor, targetFps, captureCursor != 0, onFrame, onStatus, userContext, &backend);

            if (dxgiStatus == REMOTEX_OK)
            {
                status = REMOTEX_OK;
            }
            else
            {
                remotex::native::SetLastErrorMessage(
                    L"WGC failed (" + wgcErr + L"); DXGI fallback also failed (" + g_lastError + L").");
                status = dxgiStatus;
            }
        }
    }

    if (status != REMOTEX_OK || !backend)
    {
        return status;
    }

    auto* handle = new (std::nothrow) NativeSessionHandle{ backend };
    if (!handle)
    {
        delete backend;
        remotex::native::SetLastErrorMessage(L"Out of memory allocating session handle.");
        return REMOTEX_ERR_INTERNAL;
    }

    *outSessionHandle = handle;
    if (outSelectedBackend)
    {
        *outSelectedBackend = backend->BackendKind();
    }

    return REMOTEX_OK;
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_capture_set_gpu_callback(
    void* sessionHandle,
    RemoteXGpuFrameCallback onGpuFrame,
    void* gpuUserContext,
    int32_t suppressCpuReadbackWhenGpuAttached)
{
    auto* handle = static_cast<NativeSessionHandle*>(sessionHandle);
    if (!handle || !handle->backend)
    {
        remotex::native::SetLastErrorMessage(L"Invalid session handle.");
        return REMOTEX_ERR_INVALID_ARG;
    }

    handle->backend->SetGpuFrameCallback(
        onGpuFrame,
        gpuUserContext,
        suppressCpuReadbackWhenGpuAttached != 0);
    return REMOTEX_OK;
}

extern "C" REMOTEX_API void REMOTEX_CALL remotex_capture_release_gpu_frame(void* d3d11Texture2D)
{
    auto* tex = static_cast<ID3D11Texture2D*>(d3d11Texture2D);
    if (!tex)
    {
        return;
    }

    Microsoft::WRL::ComPtr<IDXGIKeyedMutex> km;
    if (SUCCEEDED(tex->QueryInterface(IID_PPV_ARGS(&km))) && km)
    {
        // The consumer keeps key 1 reserved until it releases the captured frame.
        if (km->AcquireSync(1, 0) == S_OK)
        {
            km->ReleaseSync(0);
        }
    }

    tex->Release();
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_capture_start(void* sessionHandle)
{
    auto* handle = static_cast<NativeSessionHandle*>(sessionHandle);
    if (!handle || !handle->backend)
    {
        remotex::native::SetLastErrorMessage(L"Invalid session handle.");
        return REMOTEX_ERR_INVALID_ARG;
    }

    return handle->backend->Start();
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_capture_stop(void* sessionHandle)
{
    auto* handle = static_cast<NativeSessionHandle*>(sessionHandle);
    if (!handle || !handle->backend)
    {
        return REMOTEX_ERR_INVALID_ARG;
    }

    return handle->backend->Stop();
}

extern "C" REMOTEX_API void REMOTEX_CALL remotex_capture_destroy(void* sessionHandle)
{
    auto* handle = static_cast<NativeSessionHandle*>(sessionHandle);
    if (!handle)
    {
        return;
    }

    if (handle->backend)
    {
        handle->backend->Stop();
        delete handle->backend;
        handle->backend = nullptr;
    }

    delete handle;
}

extern "C" REMOTEX_API void REMOTEX_CALL remotex_capture_get_last_error(wchar_t* buffer, int32_t capacity)
{
    if (!buffer || capacity <= 0)
    {
        return;
    }

    if (g_lastError.empty())
    {
        buffer[0] = L'\0';
        return;
    }

    wcsncpy_s(buffer, static_cast<size_t>(capacity), g_lastError.c_str(), _TRUNCATE);
}
