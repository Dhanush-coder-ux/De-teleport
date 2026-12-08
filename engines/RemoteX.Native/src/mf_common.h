#pragma once

#include "capture_internal.h"
#include "remotex_codec.h"

#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <codecapi.h>
#include <wmcodecdsp.h>

#if defined(_M_X64) || defined(__x86_64__)
#include <emmintrin.h>
#endif

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdint>
#include <cstring>
#include <cwctype>
#include <deque>
#include <memory>
#include <mutex>
#include <new>
#include <string>
#include <thread>
#include <vector>

namespace remotex::native
{
    inline uint8_t ClampByte(int v) noexcept
    {
        return static_cast<uint8_t>(v < 0 ? 0 : (v > 255 ? 255 : v));
    }

#if defined(_M_X64) || defined(__x86_64__)
    // BGRA pairs become [B*kB+G*kG, R*kR] in 32-bit lanes.
    inline __m128i ConvertBgraPair(__m128i pixels, __m128i coefficients) noexcept
    {
        const __m128i products = _mm_madd_epi16(pixels, coefficients);
        const __m128i sums = _mm_add_epi32(products, _mm_srli_si128(products, 4));
        return _mm_shuffle_epi32(sums, _MM_SHUFFLE(2, 0, 2, 0));
    }
#endif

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

            int32_t x = 0;
#if defined(_M_X64) || defined(__x86_64__)
            const __m128i zero = _mm_setzero_si128();
            const __m128i yCoefficients = _mm_setr_epi16(25, 129, 66, 0, 25, 129, 66, 0);
            for (; x <= width - 4; x += 4)
            {
                const __m128i pixels = _mm_loadu_si128(reinterpret_cast<const __m128i*>(srcRow + x * 4));
                const __m128i low = ConvertBgraPair(_mm_unpacklo_epi8(pixels, zero), yCoefficients);
                const __m128i high = ConvertBgraPair(_mm_unpackhi_epi8(pixels, zero), yCoefficients);
                const __m128i yValues = _mm_srli_epi32(
                    _mm_add_epi32(_mm_unpacklo_epi64(low, high), _mm_set1_epi32(128 + 16 * 256)), 8);
                const __m128i packedY = _mm_packus_epi16(_mm_packs_epi32(yValues, zero), zero);
                const uint32_t fourY = static_cast<uint32_t>(_mm_cvtsi128_si32(packedY));
                std::memcpy(dstY + x, &fourY, sizeof(fourY));
            }
#endif
            for (; x < width; ++x)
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

                x = 0;
#if defined(_M_X64) || defined(__x86_64__)
                const __m128i uCoefficients = _mm_setr_epi16(112, -74, -38, 0, 112, -74, -38, 0);
                const __m128i vCoefficients = _mm_setr_epi16(-18, -94, 112, 0, -18, -94, 112, 0);
                for (; x <= width - 4; x += 4)
                {
                    const __m128i top = _mm_loadu_si128(reinterpret_cast<const __m128i*>(srcRow + x * 4));
                    const __m128i bottom = _mm_loadu_si128(reinterpret_cast<const __m128i*>(srcNext + x * 4));
                    const __m128i left = _mm_add_epi16(_mm_unpacklo_epi8(top, zero), _mm_unpacklo_epi8(bottom, zero));
                    const __m128i right = _mm_add_epi16(_mm_unpackhi_epi8(top, zero), _mm_unpackhi_epi8(bottom, zero));
                    // Sum each 2x2 block before truncating the average, as in the scalar path.
                    const __m128i average = _mm_srli_epi16(_mm_unpacklo_epi64(
                        _mm_add_epi16(left, _mm_srli_si128(left, 8)),
                        _mm_add_epi16(right, _mm_srli_si128(right, 8))), 2);
                    const __m128i uv = _mm_srai_epi32(_mm_add_epi32(_mm_unpacklo_epi32(
                        ConvertBgraPair(average, uCoefficients),
                        ConvertBgraPair(average, vCoefficients)), _mm_set1_epi32(128 + 128 * 256)), 8);
                    const __m128i packedUv = _mm_packus_epi16(_mm_packs_epi32(uv, zero), zero);
                    const uint32_t fourUv = static_cast<uint32_t>(_mm_cvtsi128_si32(packedUv));
                    std::memcpy(dstUv + x, &fourUv, sizeof(fourUv));
                }
#endif
                for (; x + 1 < width; x += 2)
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

#if defined(_M_X64) || defined(__x86_64__)
    // Compute four pixels in 32-bit lanes. A 16-bit product would overflow
    // for bright pixels and saturated chroma.
    inline __m128i ConvertNv12FourPixels(
        __m128i yAndZero, __m128i uAndV, __m128i coefficients) noexcept
    {
        const __m128i luma = _mm_madd_epi16(yAndZero, _mm_set1_epi32(298));
        return _mm_srai_epi32(_mm_add_epi32(
            _mm_add_epi32(luma, _mm_madd_epi16(uAndV, coefficients)), _mm_set1_epi32(128)), 8);
    }
#endif

    /// BT.601 studio-swing NV12 -> BGRA32 with the same rounding on all paths.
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

            int32_t x = 0;
#if defined(_M_X64) || defined(__x86_64__)
            const __m128i zero = _mm_setzero_si128();
            const __m128i alpha = _mm_set1_epi8(static_cast<char>(0xff));
            const __m128i blue = _mm_setr_epi16(516, 0, 516, 0, 516, 0, 516, 0);
            const __m128i green = _mm_setr_epi16(-100, -208, -100, -208, -100, -208, -100, -208);
            const __m128i red = _mm_setr_epi16(0, 409, 0, 409, 0, 409, 0, 409);
            for (; x <= width - 8; x += 8)
            {
                const __m128i lumaBytes = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(srcY + x));
                const __m128i luma = _mm_unpacklo_epi8(_mm_subs_epu8(lumaBytes, _mm_set1_epi8(16)), zero);
                const __m128i uvBytes = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(srcUv + x));
                const __m128i uv = _mm_sub_epi16(_mm_unpacklo_epi8(uvBytes, zero), _mm_set1_epi16(128));
                // Each interleaved U,V pair belongs to two neighbouring luma samples.
                const __m128i uvLow = _mm_unpacklo_epi32(uv, uv);
                const __m128i uvHigh = _mm_unpackhi_epi32(uv, uv);
                const __m128i yLow = _mm_unpacklo_epi16(luma, zero);
                const __m128i yHigh = _mm_unpackhi_epi16(luma, zero);
                const auto channel = [&](const __m128i coefficients)
                {
                    return _mm_packus_epi16(_mm_packs_epi32(
                        ConvertNv12FourPixels(yLow, uvLow, coefficients),
                        ConvertNv12FourPixels(yHigh, uvHigh, coefficients)), zero);
                };
                const __m128i bg = _mm_unpacklo_epi8(channel(blue), channel(green));
                const __m128i ra = _mm_unpacklo_epi8(channel(red), alpha);
                _mm_storeu_si128(reinterpret_cast<__m128i*>(dst + x * 4), _mm_unpacklo_epi16(bg, ra));
                _mm_storeu_si128(reinterpret_cast<__m128i*>(dst + x * 4 + 16), _mm_unpackhi_epi16(bg, ra));
            }
#endif
            for (; x < width; ++x)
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

    /// Prioritizes dedicated GPU hardware MFTs (NVIDIA NVENC > AMD/Intel > Microsoft DX12 AVC).
    inline int ScoreHardwareMftName(const std::wstring& name) noexcept
    {
        std::wstring lower;
        lower.reserve(name.size());
        for (wchar_t ch : name)
        {
            lower.push_back(static_cast<wchar_t>(std::towlower(ch)));
        }

        if (lower.find(L"nvidia") != std::wstring::npos || lower.find(L"nvenc") != std::wstring::npos)
        {
            return 100;
        }
        if (lower.find(L"amd") != std::wstring::npos || lower.find(L"amf") != std::wstring::npos || lower.find(L"radeon") != std::wstring::npos)
        {
            return 80;
        }
        if (lower.find(L"intel") != std::wstring::npos || lower.find(L"quicksync") != std::wstring::npos || lower.find(L"qsv") != std::wstring::npos)
        {
            return 75;
        }
        if (lower.find(L"dx12") != std::wstring::npos)
        {
            return 25;
        }
        return 50;
    }

    /// Fixed-point bilinear BGRA32 downscaling fused directly with BT.601 studio-swing NV12 conversion
    /// to preserve thin desktop UI typography when downscaling 1080p/1440p -> 720p without extra buffers.
    inline void ConvertBgraToNv12DownscaledBilinearCpu(
        const uint8_t* bgra,
        int32_t srcW,
        int32_t srcH,
        int32_t bgraStride,
        uint8_t* nv12Y,
        int32_t dstW,
        int32_t dstH,
        int32_t yStride,
        uint8_t* nv12Uv,
        int32_t uvStride) noexcept
    {
        if (srcW == dstW && srcH == dstH)
        {
            ConvertBgraToNv12Cpu(bgra, dstW, dstH, bgraStride, nv12Y, yStride, nv12Uv, uvStride);
            return;
        }

        struct Column
        {
            size_t offset0;
            size_t offset1;
            int32_t weight1;
        };
        const uint64_t srcSpanX = static_cast<uint64_t>(std::max(1, srcW - 1)) << 16;
        const uint64_t dstSpanX = static_cast<uint64_t>(std::max(1, dstW - 1));
        const auto columnAt = [=](int32_t x) noexcept
        {
            const uint64_t fxFP = static_cast<uint64_t>(x) * srcSpanX / dstSpanX;
            const int32_t sx0 = static_cast<int32_t>(fxFP >> 16);
            const int32_t sx1 = std::min(sx0 + 1, srcW - 1);
            return Column{ static_cast<size_t>(sx0) * 4, static_cast<size_t>(sx1) * 4,
                static_cast<int32_t>((fxFP & 0xFFFF) >> 8) };
        };
        std::unique_ptr<Column[]> columns(new (std::nothrow) Column[dstW]);
        if (columns)
        {
            for (int32_t x = 0; x < dstW; ++x)
            {
                columns[x] = columnAt(x);
            }
        }

        for (int32_t y = 0; y < dstH; ++y)
        {
            const uint64_t fyFP = (static_cast<uint64_t>(y) * (static_cast<uint64_t>(std::max(1, srcH - 1)) << 16)) / static_cast<uint64_t>(std::max(1, dstH - 1));
            const int32_t sy0 = static_cast<int32_t>(fyFP >> 16);
            const int32_t sy1 = std::min(sy0 + 1, srcH - 1);
            const int32_t wy1 = static_cast<int32_t>((fyFP & 0xFFFF) >> 8); // 0..255
            const int32_t wy0 = 256 - wy1;

            const uint8_t* row0 = bgra + static_cast<size_t>(sy0) * bgraStride;
            const uint8_t* row1 = bgra + static_cast<size_t>(sy1) * bgraStride;
            uint8_t* dstY = nv12Y + static_cast<size_t>(y) * yStride;
            uint8_t* dstUv = (y & 1) == 0 ? (nv12Uv + static_cast<size_t>(y / 2) * uvStride) : nullptr;

            for (int32_t x = 0; x < dstW; ++x)
            {
                const Column column = columns ? columns[x] : columnAt(x);
                const int32_t wx1 = column.weight1;
                const int32_t wx0 = 256 - wx1;

                const uint8_t* p00 = row0 + column.offset0;
                const uint8_t* p01 = row0 + column.offset1;
                const uint8_t* p10 = row1 + column.offset0;
                const uint8_t* p11 = row1 + column.offset1;

                const int32_t w00 = (wx0 * wy0) >> 8;
                const int32_t w01 = (wx1 * wy0) >> 8;
                const int32_t w10 = (wx0 * wy1) >> 8;
                const int32_t w11 = (wx1 * wy1) >> 8;

                const int32_t b = (p00[0] * w00 + p01[0] * w01 + p10[0] * w10 + p11[0] * w11 + 128) >> 8;
                const int32_t g = (p00[1] * w00 + p01[1] * w01 + p10[1] * w10 + p11[1] * w11 + 128) >> 8;
                const int32_t r = (p00[2] * w00 + p01[2] * w01 + p10[2] * w10 + p11[2] * w11 + 128) >> 8;

                dstY[x] = ClampByte(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
                if (dstUv && (x & 1) == 0 && (x + 1) < dstW)
                {
                    dstUv[x] = ClampByte(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
                    dstUv[x + 1] = ClampByte(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
                }
            }
        }
    }
}
