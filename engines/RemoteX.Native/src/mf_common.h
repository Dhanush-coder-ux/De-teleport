#pragma once

#include "capture_internal.h"
#include "remotex_codec.h"

#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <codecapi.h>
#include <wmcodecdsp.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdint>
#include <deque>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace remotex::native
{
    inline uint8_t ClampByte(int v) noexcept
    {
        return static_cast<uint8_t>(v < 0 ? 0 : (v > 255 ? 255 : v));
    }

    /// Fast BT.601 studio-swing BGRA32 -> NV12 software conversion fallback.
    inline void ConvertBgraToNv12Cpu(
        const uint8_t* bgra,
        int32_t width,
        int32_t height,
        int32_t bgraStride,
        uint8_t* nv12Y,
        int32_t yStride,
        uint8_t* nv12Uv,
        int32_t uvStride) noexcept
    {
        for (int32_t y = 0; y < height; ++y)
        {
            const uint8_t* srcRow = bgra + (static_cast<size_t>(y) * bgraStride);
            uint8_t* dstY = nv12Y + (static_cast<size_t>(y) * yStride);

            for (int32_t x = 0; x < width; ++x)
            {
                const int b = srcRow[x * 4 + 0];
                const int g = srcRow[x * 4 + 1];
                const int r = srcRow[x * 4 + 2];
                dstY[x] = ClampByte(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
            }

            if ((y & 1) == 0 && (y + 1) < height)
            {
                const uint8_t* srcNext = bgra + (static_cast<size_t>(y + 1) * bgraStride);
                uint8_t* dstUv = nv12Uv + (static_cast<size_t>(y / 2) * uvStride);

                for (int32_t x = 0; x + 1 < width; x += 2)
                {
                    const int b = (srcRow[x * 4 + 0] + srcRow[(x + 1) * 4 + 0] + srcNext[x * 4 + 0] + srcNext[(x + 1) * 4 + 0]) >> 2;
                    const int g = (srcRow[x * 4 + 1] + srcRow[(x + 1) * 4 + 1] + srcNext[x * 4 + 1] + srcNext[(x + 1) * 4 + 1]) >> 2;
                    const int r = (srcRow[x * 4 + 2] + srcRow[(x + 1) * 4 + 2] + srcNext[x * 4 + 2] + srcNext[(x + 1) * 4 + 2]) >> 2;

                    const int u = ((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128;
                    const int v = ((112 * r - 94 * g - 18 * b + 128) >> 8) + 128;
                    dstUv[x] = ClampByte(u);
                    dstUv[x + 1] = ClampByte(v);
                }
            }
        }
    }

    /// Fast BT.601 studio-swing NV12 -> BGRA32 software conversion fallback.
    inline void ConvertNv12ToBgraCpu(
        const uint8_t* nv12Y,
        int32_t yStride,
        const uint8_t* nv12Uv,
        int32_t uvStride,
        int32_t width,
        int32_t height,
        uint8_t* bgra,
        int32_t bgraStride) noexcept
    {
        for (int32_t y = 0; y < height; ++y)
        {
            const uint8_t* srcY = nv12Y + (static_cast<size_t>(y) * yStride);
            const uint8_t* srcUv = nv12Uv + (static_cast<size_t>(y / 2) * uvStride);
            uint8_t* dst = bgra + (static_cast<size_t>(y) * bgraStride);

            for (int32_t x = 0; x < width; ++x)
            {
                const int uvIdx = (x & ~1);
                const int c = static_cast<int>(srcY[x]) - 16;
                const int d = static_cast<int>(srcUv[uvIdx]) - 128;
                const int e = static_cast<int>(srcUv[uvIdx + 1]) - 128;

                const int c298 = 298 * (c < 0 ? 0 : c);
                const int r = (c298 + 409 * e + 128) >> 8;
                const int g = (c298 - 100 * d - 208 * e + 128) >> 8;
                const int b = (c298 + 516 * d + 128) >> 8;

                dst[x * 4 + 0] = ClampByte(b);
                dst[x * 4 + 1] = ClampByte(g);
                dst[x * 4 + 2] = ClampByte(r);
                dst[x * 4 + 3] = 255;
            }
        }
    }

    inline bool ContainsH264IdrOrSps(const uint8_t* data, int32_t size) noexcept
    {
        if (!data || size < 5)
        {
            return false;
        }

        for (int32_t i = 0; i <= size - 4; ++i)
        {
            int32_t startLen = 0;
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                startLen = 3;
            }
            else if (i <= size - 5 && data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1)
            {
                startLen = 4;
            }

            if (startLen > 0)
            {
                uint8_t nalType = data[i + startLen] & 0x1F;
                if (nalType == 5 || nalType == 7)
                {
                    return true;
                }
                i += startLen;
            }
        }

        return false;
    }

    inline HRESULT CreateD3D11VideoDevice(
        Microsoft::WRL::ComPtr<ID3D11Device>& device,
        Microsoft::WRL::ComPtr<ID3D11DeviceContext>& context)
    {
        UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
        D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1 };

        HRESULT hr = ::D3D11CreateDevice(
            nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags,
            levels, ARRAYSIZE(levels), D3D11_SDK_VERSION, &device, nullptr, &context);

        if (FAILED(hr))
        {
            hr = ::D3D11CreateDevice(
                nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                levels, ARRAYSIZE(levels), D3D11_SDK_VERSION, &device, nullptr, &context);
        }

        if (SUCCEEDED(hr) && device)
        {
            Microsoft::WRL::ComPtr<ID3D10Multithread> mt;
            if (SUCCEEDED(device.As(&mt)) && mt)
            {
                mt->SetMultithreadProtected(TRUE);
            }
        }

        return hr;
    }

    /// Verifies Windows Media Foundation (MFPlat.dll) is loadable before calling delay-loaded MF APIs.
    inline bool EnsureMediaFoundationLoaded() noexcept
    {
        if (::GetModuleHandleW(L"MFPlat.dll") != nullptr)
        {
            return true;
        }

        HMODULE mod = ::LoadLibraryExW(L"MFPlat.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!mod)
        {
            mod = ::LoadLibraryW(L"MFPlat.dll");
        }

        if (!mod)
        {
            SetLastErrorMessage(L"Windows Media Foundation (MFPlat.dll) could not be loaded. Install the Windows Media Feature Pack.");
            return false;
        }

        return true;
    }

    /// Ensures width & height are even for 4:2:0 NV12 H.264 compatibility.
    inline int32_t AlignEven(int32_t v) noexcept
    {
        return std::max(2, v & ~1);
    }

    /// Event-driven Media Foundation async MFT event pump using IMFAsyncCallback + auto-reset Win32 Event,
    /// avoiding 15.6ms Windows timer sleep granularity when waiting for hardware encoder/decoder events.
    class MfAsyncEventPump final : public IMFAsyncCallback
    {
    public:
        explicit MfAsyncEventPump(Microsoft::WRL::ComPtr<IMFMediaEventGenerator> generator)
            : _generator(std::move(generator))
            , _signal(::CreateEventW(nullptr, FALSE, FALSE, nullptr))
        {
        }

        ~MfAsyncEventPump()
        {
            Stop();
            if (_signal)
            {
                ::CloseHandle(_signal);
                _signal = nullptr;
            }
        }

        bool Start()
        {
            if (!_generator || !_signal)
            {
                return false;
            }
            _stopped.store(false, std::memory_order_release);
            return SUCCEEDED(_generator->BeginGetEvent(this, nullptr));
        }

        void Stop()
        {
            _stopped.store(true, std::memory_order_release);
            if (_signal)
            {
                ::SetEvent(_signal);
            }
            std::lock_guard<std::mutex> lock(_queueMutex);
            _events.clear();
        }

        bool TryPop(Microsoft::WRL::ComPtr<IMFMediaEvent>& outEvent)
        {
            std::lock_guard<std::mutex> lock(_queueMutex);
            if (_events.empty())
            {
                return false;
            }
            outEvent = std::move(_events.front());
            _events.pop_front();
            return true;
        }

        bool Wait(uint32_t timeoutMs) const noexcept
        {
            if (!_signal || _stopped.load(std::memory_order_acquire))
            {
                return false;
            }
            return ::WaitForSingleObject(_signal, timeoutMs) == WAIT_OBJECT_0;
        }

        // IUnknown
        IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
        {
            if (!ppv) return E_POINTER;
            if (riid == __uuidof(IUnknown) || riid == __uuidof(IMFAsyncCallback))
            {
                *ppv = static_cast<IMFAsyncCallback*>(this);
                AddRef();
                return S_OK;
            }
            *ppv = nullptr;
            return E_NOINTERFACE;
        }

        IFACEMETHODIMP_(ULONG) AddRef() override
        {
            return static_cast<ULONG>(_refCount.fetch_add(1, std::memory_order_relaxed) + 1);
        }

        IFACEMETHODIMP_(ULONG) Release() override
        {
            ULONG r = static_cast<ULONG>(_refCount.fetch_sub(1, std::memory_order_acq_rel) - 1);
            if (r == 0)
            {
                delete this;
            }
            return r;
        }

        // IMFAsyncCallback
        IFACEMETHODIMP GetParameters(DWORD* pdwFlags, DWORD* pdwQueue) override
        {
            if (!pdwFlags || !pdwQueue) return E_POINTER;
            *pdwFlags = 0;
            *pdwQueue = MFASYNC_CALLBACK_QUEUE_MULTITHREADED;
            return S_OK;
        }

        IFACEMETHODIMP Invoke(IMFAsyncResult* pAsyncResult) override
        {
            if (_stopped.load(std::memory_order_acquire) || !_generator)
            {
                return S_OK;
            }

            Microsoft::WRL::ComPtr<IMFMediaEvent> ev;
            HRESULT hr = _generator->EndGetEvent(pAsyncResult, &ev);
            if (SUCCEEDED(hr) && ev)
            {
                {
                    std::lock_guard<std::mutex> lock(_queueMutex);
                    _events.push_back(ev);
                }
                if (_signal)
                {
                    ::SetEvent(_signal);
                }
            }

            if (!_stopped.load(std::memory_order_acquire))
            {
                _generator->BeginGetEvent(this, nullptr);
            }
            return S_OK;
        }

    private:
        std::atomic<ULONG> _refCount{ 1 };
        std::atomic<bool> _stopped{ false };
        Microsoft::WRL::ComPtr<IMFMediaEventGenerator> _generator;
        HANDLE _signal = nullptr;
        std::mutex _queueMutex;
        std::deque<Microsoft::WRL::ComPtr<IMFMediaEvent>> _events;
    };
}
