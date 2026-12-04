#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <windows.h>
#include <roapi.h>
#include <shellscalingapi.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>

#include <string>
#include "remotex_capture.h"

namespace remotex::native
{
    void SetLastErrorMessage(const std::wstring& msg);
    std::wstring FormatHresultMessage(const wchar_t* prefix, HRESULT hr);
    int32_t MapHresultToStatus(HRESULT hr);

    class ComApartmentScope
    {
    public:
        ComApartmentScope() noexcept
        {
            HRESULT hr = ::RoInitialize(RO_INIT_MULTITHREADED);
            if (hr == S_OK || hr == S_FALSE)
            {
                _initialized = true;
            }
            else if (hr == RPC_E_CHANGED_MODE)
            {
                // Thread already initialized in STA (e.g., UI thread); WinRT calls still succeed.
                _initialized = false;
            }
        }

        ~ComApartmentScope()
        {
            if (_initialized)
            {
                ::RoUninitialize();
            }
        }

        ComApartmentScope(const ComApartmentScope&) = delete;
        ComApartmentScope& operator=(const ComApartmentScope&) = delete;

    private:
        bool _initialized = false;
    };

    class ICaptureBackendSession
    {
    public:
        virtual ~ICaptureBackendSession() = default;
        virtual int32_t BackendKind() const noexcept = 0;
        virtual void SetGpuFrameCallback(
            RemoteXGpuFrameCallback callback,
            void* gpuUserContext,
            bool suppressCpuReadback) noexcept = 0;
        virtual int32_t Start() = 0;
        virtual int32_t Stop() = 0;
    };

    int32_t CreateWgcCaptureSession(
        HMONITOR hmonitor,
        int32_t targetFps,
        bool captureCursor,
        RemoteXFrameCallback onFrame,
        RemoteXStatusCallback onStatus,
        void* userContext,
        ICaptureBackendSession** outSession);

    int32_t CreateDxgiCaptureSession(
        HMONITOR hmonitor,
        int32_t targetFps,
        bool captureCursor,
        RemoteXFrameCallback onFrame,
        RemoteXStatusCallback onStatus,
        void* userContext,
        ICaptureBackendSession** outSession);
}
