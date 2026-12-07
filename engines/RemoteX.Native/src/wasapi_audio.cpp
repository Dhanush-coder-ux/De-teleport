#include "capture_internal.h"
#include "remotex_audio.h"

#include <audioclient.h>
#include <mmdeviceapi.h>
#include <mmreg.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <deque>
#include <mutex>
#include <thread>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace
{
    constexpr GUID kSubTypePcm = {
        0x00000001, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 }
    };
    constexpr GUID kSubTypeIeeeFloat = {
        0x00000003, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 }
    };

    enum class PcmSampleKind
    {
        Unknown = 0,
        Float32 = 1,
        Int16 = 2,
        Int32 = 3,
        Int24Packed = 4
    };

    struct MixFormatDescriptor
    {
        PcmSampleKind sampleKind = PcmSampleKind::Unknown;
        int32_t sampleRate = 48000;
        int32_t channels = 2;
        int32_t blockAlign = 8;
        int32_t validBitsPerSample = 32;
    };

    MixFormatDescriptor ParseMixFormat(const WAVEFORMATEX* wf) noexcept
    {
        MixFormatDescriptor d;
        if (!wf)
        {
            return d;
        }

        d.sampleRate = static_cast<int32_t>(wf->nSamplesPerSec);
        d.channels = static_cast<int32_t>(wf->nChannels);
        d.blockAlign = static_cast<int32_t>(wf->nBlockAlign);
        d.validBitsPerSample = static_cast<int32_t>(wf->wBitsPerSample);

        if (wf->wFormatTag == WAVE_FORMAT_IEEE_FLOAT && wf->wBitsPerSample == 32)
        {
            d.sampleKind = PcmSampleKind::Float32;
        }
        else if (wf->wFormatTag == WAVE_FORMAT_PCM)
        {
            if (wf->wBitsPerSample == 16)
            {
                d.sampleKind = PcmSampleKind::Int16;
            }
            else if (wf->wBitsPerSample == 24)
            {
                d.sampleKind = PcmSampleKind::Int24Packed;
            }
            else if (wf->wBitsPerSample == 32)
            {
                d.sampleKind = PcmSampleKind::Int32;
            }
        }
        else if (wf->wFormatTag == WAVE_FORMAT_EXTENSIBLE && wf->cbSize >= 22)
        {
            const auto* wfe = reinterpret_cast<const WAVEFORMATEXTENSIBLE*>(wf);
            d.validBitsPerSample = static_cast<int32_t>(wfe->Samples.wValidBitsPerSample);
            if (IsEqualGUID(wfe->SubFormat, kSubTypeIeeeFloat) && wf->wBitsPerSample == 32)
            {
                d.sampleKind = PcmSampleKind::Float32;
            }
            else if (IsEqualGUID(wfe->SubFormat, kSubTypePcm))
            {
                if (wf->wBitsPerSample == 16)
                {
                    d.sampleKind = PcmSampleKind::Int16;
                }
                else if (wf->wBitsPerSample == 24)
                {
                    d.sampleKind = PcmSampleKind::Int24Packed;
                }
                else if (wf->wBitsPerSample == 32)
                {
                    d.sampleKind = PcmSampleKind::Int32;
                }
            }
        }

        return d;
    }

    float ReadNormalizedSample(const uint8_t* framePtr, int32_t chIndex, const MixFormatDescriptor& fmt) noexcept
    {
        switch (fmt.sampleKind)
        {
        case PcmSampleKind::Float32:
        {
            float v = 0.0f;
            std::memcpy(&v, framePtr + static_cast<size_t>(chIndex) * 4, sizeof(float));
            return std::clamp(v, -1.0f, 1.0f);
        }
        case PcmSampleKind::Int16:
        {
            int16_t v = 0;
            std::memcpy(&v, framePtr + static_cast<size_t>(chIndex) * 2, sizeof(int16_t));
            return static_cast<float>(v) / 32768.0f;
        }
        case PcmSampleKind::Int24Packed:
        {
            const uint8_t* p = framePtr + static_cast<size_t>(chIndex) * 3;
            int32_t v = (static_cast<int32_t>(p[0]) << 8) |
                        (static_cast<int32_t>(p[1]) << 16) |
                        (static_cast<int32_t>(p[2]) << 24);
            return static_cast<float>(v >> 8) / 8388608.0f;
        }
        case PcmSampleKind::Int32:
        {
            int32_t v = 0;
            std::memcpy(&v, framePtr + static_cast<size_t>(chIndex) * 4, sizeof(int32_t));
            return static_cast<float>(v) / 2147483648.0f;
        }
        default:
            return 0.0f;
        }
    }

    void WriteNormalizedSample(uint8_t* framePtr, int32_t chIndex, const MixFormatDescriptor& fmt, float value) noexcept
    {
        float clamped = std::clamp(value, -1.0f, 1.0f);
        switch (fmt.sampleKind)
        {
        case PcmSampleKind::Float32:
        {
            std::memcpy(framePtr + static_cast<size_t>(chIndex) * 4, &clamped, sizeof(float));
            break;
        }
        case PcmSampleKind::Int16:
        {
            int32_t scaled = static_cast<int32_t>(std::lrintf(clamped * 32767.0f));
            int16_t v = static_cast<int16_t>(std::clamp(scaled, -32768, 32767));
            std::memcpy(framePtr + static_cast<size_t>(chIndex) * 2, &v, sizeof(int16_t));
            break;
        }
        case PcmSampleKind::Int24Packed:
        {
            int32_t scaled = static_cast<int32_t>(std::lrintf(clamped * 8388607.0f));
            scaled = std::clamp(scaled, -8388608, 8388607);
            uint8_t* p = framePtr + static_cast<size_t>(chIndex) * 3;
            p[0] = static_cast<uint8_t>(scaled & 0xFF);
            p[1] = static_cast<uint8_t>((scaled >> 8) & 0xFF);
            p[2] = static_cast<uint8_t>((scaled >> 16) & 0xFF);
            break;
        }
        case PcmSampleKind::Int32:
        {
            int64_t scaled = static_cast<int64_t>(std::llround(static_cast<double>(clamped) * 2147483647.0));
            int32_t v = static_cast<int32_t>(std::clamp<int64_t>(scaled, INT32_MIN, INT32_MAX));
            std::memcpy(framePtr + static_cast<size_t>(chIndex) * 4, &v, sizeof(int32_t));
            break;
        }
        default:
            break;
        }
    }

    int16_t FloatToInt16(float sample) noexcept
    {
        float clamped = std::clamp(sample, -1.0f, 1.0f);
        int32_t scaled = static_cast<int32_t>(std::lrintf(clamped * 32767.0f));
        return static_cast<int16_t>(std::clamp(scaled, -32768, 32767));
    }

    int32_t MapAudioHresult(const wchar_t* prefix, HRESULT hr)
    {
        remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(prefix, hr));
        if (hr == E_ACCESSDENIED)
        {
            return REMOTEX_ERR_ACCESS_DENIED;
        }
        if (hr == AUDCLNT_E_DEVICE_INVALIDATED || hr == AUDCLNT_E_SERVICE_NOT_RUNNING)
        {
            return REMOTEX_ERR_DEVICE_LOST;
        }
        if (hr == HRESULT_FROM_WIN32(ERROR_NOT_FOUND) || hr == AUDCLNT_E_UNSUPPORTED_FORMAT)
        {
            return REMOTEX_ERR_UNSUPPORTED;
        }
        return REMOTEX_ERR_INTERNAL;
    }

    struct CoTaskMemWaveFormatDeleter
    {
        void operator()(WAVEFORMATEX* p) const noexcept
        {
            if (p)
            {
                ::CoTaskMemFree(p);
            }
        }
    };

    using UniqueWaveFormat = std::unique_ptr<WAVEFORMATEX, CoTaskMemWaveFormatDeleter>;

    class WasapiLoopbackCapture final
    {
    public:
        WasapiLoopbackCapture(
            int32_t targetSampleRate,
            int32_t targetChannels,
            int32_t frameDurationMs,
            RemoteXAudioPcmCallback callback,
            void* userData)
            : _targetSampleRate(targetSampleRate)
            , _targetChannels(targetChannels)
            , _frameDurationMs(frameDurationMs)
            , _callback(callback)
            , _userData(userData)
        {
        }

        ~WasapiLoopbackCapture()
        {
            Stop();
        }

        int32_t Start()
        {
            std::lock_guard<std::mutex> lock(_lifecycleMutex);
            if (_running.load(std::memory_order_acquire))
            {
                return REMOTEX_ERR_ALREADY_RUNNING;
            }

            _stopEvent = ::CreateEventW(nullptr, TRUE, FALSE, nullptr);
            if (!_stopEvent)
            {
                remotex::native::SetLastErrorMessage(L"Failed to create audio capture stop event.");
                return REMOTEX_ERR_INTERNAL;
            }

            _readyEvent = ::CreateEventW(nullptr, TRUE, FALSE, nullptr);
            if (!_readyEvent)
            {
                ::CloseHandle(_stopEvent);
                _stopEvent = nullptr;
                remotex::native::SetLastErrorMessage(L"Failed to create audio capture ready event.");
                return REMOTEX_ERR_INTERNAL;
            }

            _initStatus = REMOTEX_ERR_INTERNAL;
            _running.store(true, std::memory_order_release);
            _thread = std::thread(&WasapiLoopbackCapture::CaptureThreadProc, this);

            ::WaitForSingleObject(_readyEvent, 5000);
            if (_initStatus != REMOTEX_OK)
            {
                _running.store(false, std::memory_order_release);
                ::SetEvent(_stopEvent);
                if (_thread.joinable())
                {
                    _thread.join();
                }
                ::CloseHandle(_readyEvent);
                ::CloseHandle(_stopEvent);
                _readyEvent = nullptr;
                _stopEvent = nullptr;
                return _initStatus;
            }

            return REMOTEX_OK;
        }

        int32_t Stop()
        {
            std::lock_guard<std::mutex> lock(_lifecycleMutex);
            _running.store(false, std::memory_order_release);
            if (_stopEvent)
            {
                ::SetEvent(_stopEvent);
            }
            if (_thread.joinable())
            {
                _thread.join();
            }
            if (_readyEvent)
            {
                ::CloseHandle(_readyEvent);
                _readyEvent = nullptr;
            }
            if (_stopEvent)
            {
                ::CloseHandle(_stopEvent);
                _stopEvent = nullptr;
            }
            return REMOTEX_OK;
        }

    private:
        void CaptureThreadProc()
        {
            remotex::native::ComApartmentScope comScope;
            ::SetThreadPriority(::GetCurrentThread(), THREAD_PRIORITY_HIGHEST);

            ComPtr<IMMDeviceEnumerator> enumerator;
            HRESULT hr = ::CoCreateInstance(
                __uuidof(MMDeviceEnumerator),
                nullptr,
                CLSCTX_ALL,
                __uuidof(IMMDeviceEnumerator),
                reinterpret_cast<void**>(enumerator.GetAddressOf()));
            if (FAILED(hr))
            {
                _initStatus = MapAudioHresult(L"Failed to create MMDeviceEnumerator", hr);
                ::SetEvent(_readyEvent);
                return;
            }

            ComPtr<IMMDevice> device;
            hr = enumerator->GetDefaultAudioEndpoint(eRender, eConsole, device.GetAddressOf());
            if (FAILED(hr))
            {
                _initStatus = MapAudioHresult(L"No default Windows audio render endpoint found for loopback capture", hr);
                ::SetEvent(_readyEvent);
                return;
            }

            ComPtr<IAudioClient> audioClient;
            hr = device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, reinterpret_cast<void**>(audioClient.GetAddressOf()));
            if (FAILED(hr))
            {
                _initStatus = MapAudioHresult(L"Failed to activate WASAPI IAudioClient for loopback capture", hr);
                ::SetEvent(_readyEvent);
                return;
            }

            WAVEFORMATEX* rawMixFmt = nullptr;
            hr = audioClient->GetMixFormat(&rawMixFmt);
            if (FAILED(hr) || !rawMixFmt)
            {
                _initStatus = MapAudioHresult(L"Failed to read WASAPI mix format", hr);
                ::SetEvent(_readyEvent);
                return;
            }
            UniqueWaveFormat mixFmt(rawMixFmt);

            MixFormatDescriptor srcFmt = ParseMixFormat(mixFmt.get());
            if (srcFmt.sampleKind == PcmSampleKind::Unknown || srcFmt.channels <= 0 || srcFmt.sampleRate <= 0)
            {
                remotex::native::SetLastErrorMessage(L"Unsupported WASAPI loopback mix format.");
                _initStatus = REMOTEX_ERR_UNSUPPORTED;
                ::SetEvent(_readyEvent);
                return;
            }

            const REFERENCE_TIME bufferDuration = 400000; // 40 ms shared buffer
            hr = audioClient->Initialize(
                AUDCLNT_SHAREMODE_SHARED,
                AUDCLNT_STREAMFLAGS_LOOPBACK,
                bufferDuration,
                0,
                mixFmt.get(),
                nullptr);
            if (FAILED(hr))
            {
                _initStatus = MapAudioHresult(L"Failed to initialize WASAPI loopback audio client", hr);
                ::SetEvent(_readyEvent);
                return;
            }

            ComPtr<IAudioCaptureClient> captureClient;
            hr = audioClient->GetService(__uuidof(IAudioCaptureClient), reinterpret_cast<void**>(captureClient.GetAddressOf()));
            if (FAILED(hr))
            {
                _initStatus = MapAudioHresult(L"Failed to acquire WASAPI IAudioCaptureClient", hr);
                ::SetEvent(_readyEvent);
                return;
            }

            hr = audioClient->Start();
            if (FAILED(hr))
            {
                _initStatus = MapAudioHresult(L"Failed to start WASAPI loopback capture", hr);
                ::SetEvent(_readyEvent);
                return;
            }

            _initStatus = REMOTEX_OK;
            ::SetEvent(_readyEvent);

            const int32_t targetFramesPerChunk = (_targetSampleRate * _frameDurationMs) / 1000;
            const size_t targetSamplesPerChunk = static_cast<size_t>(targetFramesPerChunk) * static_cast<size_t>(_targetChannels);
            std::vector<int16_t> outAccum;
            outAccum.reserve(targetSamplesPerChunk * 4);
            std::vector<float> scratchStereo;

            while (_running.load(std::memory_order_acquire))
            {
                DWORD waitRes = ::WaitForSingleObject(_stopEvent, 5);
                if (waitRes == WAIT_OBJECT_0 || !_running.load(std::memory_order_acquire))
                {
                    break;
                }

                UINT32 packetLength = 0;
                hr = captureClient->GetNextPacketSize(&packetLength);
                if (FAILED(hr))
                {
                    break;
                }

                while (packetLength > 0 && _running.load(std::memory_order_acquire))
                {
                    BYTE* dataPtr = nullptr;
                    UINT32 numFrames = 0;
                    DWORD flags = 0;
                    hr = captureClient->GetBuffer(&dataPtr, &numFrames, &flags, nullptr, nullptr);
                    if (FAILED(hr))
                    {
                        break;
                    }

                    if (numFrames > 0)
                    {
                        const bool isSilent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == nullptr;
                        ConvertAndAppendFrames(dataPtr, numFrames, isSilent, srcFmt, scratchStereo, outAccum);
                    }

                    captureClient->ReleaseBuffer(numFrames);

                    while (outAccum.size() >= targetSamplesPerChunk && _running.load(std::memory_order_acquire))
                    {
                        LARGE_INTEGER qpc{};
                        ::QueryPerformanceCounter(&qpc);
                        _callback(
                            outAccum.data(),
                            targetFramesPerChunk,
                            _targetSampleRate,
                            _targetChannels,
                            qpc.QuadPart,
                            _userData);

                        outAccum.erase(outAccum.begin(), outAccum.begin() + static_cast<ptrdiff_t>(targetSamplesPerChunk));
                    }

                    hr = captureClient->GetNextPacketSize(&packetLength);
                    if (FAILED(hr))
                    {
                        packetLength = 0;
                    }
                }
            }

            audioClient->Stop();
        }

        void ConvertAndAppendFrames(
            const BYTE* srcBytes,
            UINT32 srcFrames,
            bool isSilent,
            const MixFormatDescriptor& srcFmt,
            std::vector<float>& scratchStereo,
            std::vector<int16_t>& outAccum)
        {
            if (isSilent)
            {
                size_t dstFrames = srcFmt.sampleRate == _targetSampleRate
                    ? static_cast<size_t>(srcFrames)
                    : static_cast<size_t>(std::llround(static_cast<double>(srcFrames) * _targetSampleRate / srcFmt.sampleRate));
                outAccum.insert(outAccum.end(), dstFrames * static_cast<size_t>(_targetChannels), 0);
                return;
            }

            scratchStereo.resize(static_cast<size_t>(srcFrames) * 2);
            for (UINT32 i = 0; i < srcFrames; ++i)
            {
                const uint8_t* framePtr = srcBytes + static_cast<size_t>(i) * static_cast<size_t>(srcFmt.blockAlign);
                float left = 0.0f;
                float right = 0.0f;
                if (srcFmt.channels == 1)
                {
                    left = ReadNormalizedSample(framePtr, 0, srcFmt);
                    right = left;
                }
                else if (srcFmt.channels == 2)
                {
                    left = ReadNormalizedSample(framePtr, 0, srcFmt);
                    right = ReadNormalizedSample(framePtr, 1, srcFmt);
                }
                else
                {
                    // Fold multi-channel (e.g., 5.1/7.1) down to stereo cleanly (FL/FR + center + surrounds)
                    float fl = ReadNormalizedSample(framePtr, 0, srcFmt);
                    float fr = ReadNormalizedSample(framePtr, 1, srcFmt);
                    float center = srcFmt.channels >= 3 ? ReadNormalizedSample(framePtr, 2, srcFmt) * 0.707f : 0.0f;
                    float sl = srcFmt.channels >= 5 ? ReadNormalizedSample(framePtr, 4, srcFmt) * 0.5f : 0.0f;
                    float sr = srcFmt.channels >= 6 ? ReadNormalizedSample(framePtr, 5, srcFmt) * 0.5f : 0.0f;
                    left = std::clamp(fl + center + sl, -1.0f, 1.0f);
                    right = std::clamp(fr + center + sr, -1.0f, 1.0f);
                }

                scratchStereo[static_cast<size_t>(i) * 2] = left;
                scratchStereo[static_cast<size_t>(i) * 2 + 1] = right;
            }

            if (srcFmt.sampleRate == _targetSampleRate)
            {
                for (UINT32 i = 0; i < srcFrames; ++i)
                {
                    float l = scratchStereo[static_cast<size_t>(i) * 2];
                    float r = scratchStereo[static_cast<size_t>(i) * 2 + 1];
                    if (_targetChannels == 1)
                    {
                        outAccum.push_back(FloatToInt16(0.5f * (l + r)));
                    }
                    else
                    {
                        outAccum.push_back(FloatToInt16(l));
                        outAccum.push_back(FloatToInt16(r));
                    }
                }
                return;
            }

            const double ratio = static_cast<double>(srcFmt.sampleRate) / static_cast<double>(_targetSampleRate);
            double pos = _capResamplePhase;
            while (pos < static_cast<double>(srcFrames))
            {
                float l = 0.0f;
                float r = 0.0f;
                if (pos < 0.0)
                {
                    float t = static_cast<float>(pos + 1.0);
                    l = _capPrevL * (1.0f - t) + scratchStereo[0] * t;
                    r = _capPrevR * (1.0f - t) + scratchStereo[1] * t;
                }
                else
                {
                    size_t idx0 = static_cast<size_t>(pos);
                    size_t idx1 = idx0 + 1;
                    float t = static_cast<float>(pos - static_cast<double>(idx0));
                    if (idx1 < static_cast<size_t>(srcFrames))
                    {
                        l = scratchStereo[idx0 * 2] * (1.0f - t) + scratchStereo[idx1 * 2] * t;
                        r = scratchStereo[idx0 * 2 + 1] * (1.0f - t) + scratchStereo[idx1 * 2 + 1] * t;
                    }
                    else
                    {
                        l = scratchStereo[idx0 * 2];
                        r = scratchStereo[idx0 * 2 + 1];
                    }
                }

                if (_targetChannels == 1)
                {
                    outAccum.push_back(FloatToInt16(0.5f * (l + r)));
                }
                else
                {
                    outAccum.push_back(FloatToInt16(l));
                    outAccum.push_back(FloatToInt16(r));
                }

                pos += ratio;
            }

            _capPrevL = scratchStereo[(static_cast<size_t>(srcFrames) - 1) * 2];
            _capPrevR = scratchStereo[(static_cast<size_t>(srcFrames) - 1) * 2 + 1];
            _capResamplePhase = pos - static_cast<double>(srcFrames);
        }

        double _capResamplePhase = 0.0;
        float _capPrevL = 0.0f;
        float _capPrevR = 0.0f;

        int32_t _targetSampleRate;
        int32_t _targetChannels;
        int32_t _frameDurationMs;
        RemoteXAudioPcmCallback _callback;
        void* _userData;

        std::mutex _lifecycleMutex;
        std::atomic<bool> _running{ false };
        HANDLE _stopEvent = nullptr;
        HANDLE _readyEvent = nullptr;
        int32_t _initStatus = REMOTEX_ERR_INTERNAL;
        std::thread _thread;
    };

    class WasapiAudioPlayer final
    {
    public:
        WasapiAudioPlayer(int32_t inputSampleRate, int32_t inputChannels)
            : _inputSampleRate(inputSampleRate)
            , _inputChannels(inputChannels)
        {
            // Keep ~60 ms jitter prefill and cap ring buffer at ~300 ms for WAN resilience
            _prefillSamples = static_cast<size_t>((_inputSampleRate / 1000) * 60 * _inputChannels);
            _maxRingSamples = static_cast<size_t>((_inputSampleRate * 3 / 10) * _inputChannels);
        }

        ~WasapiAudioPlayer()
        {
            Stop();
        }

        int32_t Start()
        {
            std::lock_guard<std::mutex> lock(_lifecycleMutex);
            if (_running.load(std::memory_order_acquire))
            {
                return REMOTEX_ERR_ALREADY_RUNNING;
            }

            {
                std::lock_guard<std::mutex> qLock(_queueMutex);
                _ringQueue.clear();
            }

            _stopEvent = ::CreateEventW(nullptr, TRUE, FALSE, nullptr);
            _readyEvent = ::CreateEventW(nullptr, TRUE, FALSE, nullptr);
            if (!_stopEvent || !_readyEvent)
            {
                if (_stopEvent) ::CloseHandle(_stopEvent);
                if (_readyEvent) ::CloseHandle(_readyEvent);
                _stopEvent = nullptr;
                _readyEvent = nullptr;
                remotex::native::SetLastErrorMessage(L"Failed to create audio playback synchronization events.");
                return REMOTEX_ERR_INTERNAL;
            }

            _initStatus = REMOTEX_ERR_INTERNAL;
            _running.store(true, std::memory_order_release);
            _thread = std::thread(&WasapiAudioPlayer::RenderThreadProc, this);

            ::WaitForSingleObject(_readyEvent, 5000);
            if (_initStatus != REMOTEX_OK)
            {
                _running.store(false, std::memory_order_release);
                ::SetEvent(_stopEvent);
                if (_thread.joinable())
                {
                    _thread.join();
                }
                ::CloseHandle(_readyEvent);
                ::CloseHandle(_stopEvent);
                _readyEvent = nullptr;
                _stopEvent = nullptr;
                return _initStatus;
            }

            return REMOTEX_OK;
        }

        int32_t Submit(const int16_t* pcmInterleaved, int32_t framesPerChannel)
        {
            if (!_running.load(std::memory_order_acquire) || !pcmInterleaved || framesPerChannel <= 0)
            {
                return REMOTEX_OK;
            }

            const size_t sampleCount = static_cast<size_t>(framesPerChannel) * static_cast<size_t>(_inputChannels);
            std::lock_guard<std::mutex> lock(_queueMutex);
            for (size_t i = 0; i < sampleCount; ++i)
            {
                _ringQueue.push_back(pcmInterleaved[i]);
            }

            while (_ringQueue.size() > _maxRingSamples)
            {
                size_t dropSamples = std::min(_ringQueue.size(), static_cast<size_t>(_inputChannels) * 480);
                _ringQueue.erase(_ringQueue.begin(), _ringQueue.begin() + static_cast<ptrdiff_t>(dropSamples));
                _droppedFrames.fetch_add(dropSamples / static_cast<size_t>(_inputChannels), std::memory_order_relaxed);
            }

            return REMOTEX_OK;
        }

        void SetVolume(float volume, bool muted) noexcept
        {
            _volume.store(std::clamp(volume, 0.0f, 1.0f), std::memory_order_release);
            _muted.store(muted, std::memory_order_release);
        }

        uint64_t GetDroppedFrames() const noexcept
        {
            return _droppedFrames.load(std::memory_order_relaxed);
        }

        int32_t Stop()
        {
            std::lock_guard<std::mutex> lock(_lifecycleMutex);
            _running.store(false, std::memory_order_release);
            if (_stopEvent)
            {
                ::SetEvent(_stopEvent);
            }
            if (_thread.joinable())
            {
                _thread.join();
            }
            if (_readyEvent)
            {
                ::CloseHandle(_readyEvent);
                _readyEvent = nullptr;
            }
            if (_stopEvent)
            {
                ::CloseHandle(_stopEvent);
                _stopEvent = nullptr;
            }
            {
                std::lock_guard<std::mutex> qLock(_queueMutex);
                _ringQueue.clear();
            }
            return REMOTEX_OK;
        }

    private:
        void RenderThreadProc()
        {
            remotex::native::ComApartmentScope comScope;
            ::SetThreadPriority(::GetCurrentThread(), THREAD_PRIORITY_HIGHEST);

            ComPtr<IMMDeviceEnumerator> enumerator;
            HRESULT hr = ::CoCreateInstance(
                __uuidof(MMDeviceEnumerator),
                nullptr,
                CLSCTX_ALL,
                __uuidof(IMMDeviceEnumerator),
                reinterpret_cast<void**>(enumerator.GetAddressOf()));
            if (FAILED(hr))
            {
                _initStatus = MapAudioHresult(L"Failed to create MMDeviceEnumerator for playback", hr);
                ::SetEvent(_readyEvent);
                return;
            }

            ComPtr<IMMDevice> device;
            hr = enumerator->GetDefaultAudioEndpoint(eRender, eConsole, device.GetAddressOf());
            if (FAILED(hr))
            {
                _initStatus = MapAudioHresult(L"No default Windows audio render endpoint found for playback", hr);
                ::SetEvent(_readyEvent);
                return;
            }

            ComPtr<IAudioClient> audioClient;
            hr = device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, reinterpret_cast<void**>(audioClient.GetAddressOf()));
            if (FAILED(hr))
            {
                _initStatus = MapAudioHresult(L"Failed to activate WASAPI playback IAudioClient", hr);
                ::SetEvent(_readyEvent);
                return;
            }

            WAVEFORMATEX* rawMixFmt = nullptr;
            hr = audioClient->GetMixFormat(&rawMixFmt);
            if (FAILED(hr) || !rawMixFmt)
            {
                _initStatus = MapAudioHresult(L"Failed to read WASAPI playback mix format", hr);
                ::SetEvent(_readyEvent);
                return;
            }
            UniqueWaveFormat mixFmt(rawMixFmt);

            MixFormatDescriptor dstFmt = ParseMixFormat(mixFmt.get());
            if (dstFmt.sampleKind == PcmSampleKind::Unknown || dstFmt.channels <= 0 || dstFmt.sampleRate <= 0)
            {
                remotex::native::SetLastErrorMessage(L"Unsupported WASAPI playback mix format.");
                _initStatus = REMOTEX_ERR_UNSUPPORTED;
                ::SetEvent(_readyEvent);
                return;
            }

            const REFERENCE_TIME bufferDuration = 800000; // 80 ms shared WASAPI buffer for WAN jitter stability
            hr = audioClient->Initialize(
                AUDCLNT_SHAREMODE_SHARED,
                0,
                bufferDuration,
                0,
                mixFmt.get(),
                nullptr);
            if (FAILED(hr))
            {
                _initStatus = MapAudioHresult(L"Failed to initialize WASAPI playback client", hr);
                ::SetEvent(_readyEvent);
                return;
            }

            UINT32 bufferFrameCount = 0;
            hr = audioClient->GetBufferSize(&bufferFrameCount);
            if (FAILED(hr) || bufferFrameCount == 0)
            {
                _initStatus = MapAudioHresult(L"Failed to query WASAPI playback buffer size", hr);
                ::SetEvent(_readyEvent);
                return;
            }

            ComPtr<IAudioRenderClient> renderClient;
            hr = audioClient->GetService(__uuidof(IAudioRenderClient), reinterpret_cast<void**>(renderClient.GetAddressOf()));
            if (FAILED(hr))
            {
                _initStatus = MapAudioHresult(L"Failed to acquire WASAPI IAudioRenderClient", hr);
                ::SetEvent(_readyEvent);
                return;
            }

            hr = audioClient->Start();
            if (FAILED(hr))
            {
                _initStatus = MapAudioHresult(L"Failed to start WASAPI playback stream", hr);
                ::SetEvent(_readyEvent);
                return;
            }

            _initStatus = REMOTEX_OK;
            ::SetEvent(_readyEvent);

            std::vector<int16_t> pulledPcm;
            bool primed = false;
            double resamplePos = 0.0;
            float prevL = 0.0f;
            float prevR = 0.0f;

            while (_running.load(std::memory_order_acquire))
            {
                DWORD waitRes = ::WaitForSingleObject(_stopEvent, 5);
                if (waitRes == WAIT_OBJECT_0 || !_running.load(std::memory_order_acquire))
                {
                    break;
                }

                UINT32 padding = 0;
                hr = audioClient->GetCurrentPadding(&padding);
                if (FAILED(hr))
                {
                    break;
                }

                UINT32 framesAvailable = bufferFrameCount > padding ? (bufferFrameCount - padding) : 0;
                if (framesAvailable == 0)
                {
                    continue;
                }

                const float gain = _muted.load(std::memory_order_acquire)
                    ? 0.0f
                    : _volume.load(std::memory_order_acquire);
                const double srcPerDst = static_cast<double>(_inputSampleRate) / static_cast<double>(dstFmt.sampleRate);

                UINT32 framesToWrite = 0;
                size_t availableSamples = 0;
                bool emitSilence = false;

                {
                    std::lock_guard<std::mutex> lock(_queueMutex);
                    const size_t queuedSamples = _ringQueue.size();
                    if (!primed)
                    {
                        if (queuedSamples >= _prefillSamples)
                        {
                            primed = true;
                            resamplePos = 0.0;
                            prevL = 0.0f;
                            prevR = 0.0f;
                        }
                        else
                        {
                            emitSilence = true;
                            framesToWrite = framesAvailable;
                        }
                    }

                    if (primed)
                    {
                        const size_t queuedFrames = queuedSamples / static_cast<size_t>(_inputChannels);
                        if (queuedFrames < 2 && queuedFrames == 0)
                        {
                            primed = false;
                            emitSilence = true;
                            framesToWrite = framesAvailable;
                        }
                        else
                        {
                            // Compute how many destination frames can be rendered cleanly without zero-padding gaps
                            size_t maxRenderable = 0;
                            if (queuedFrames > 0)
                            {
                                double availSrc = static_cast<double>(queuedFrames) - resamplePos;
                                if (availSrc > 0.5)
                                {
                                    maxRenderable = static_cast<size_t>(std::floor(availSrc / srcPerDst));
                                }
                            }

                            framesToWrite = static_cast<UINT32>(std::min<size_t>(framesAvailable, maxRenderable));
                            if (framesToWrite == 0)
                            {
                                // Wait briefly for incoming packet unless hardware buffer is nearly drained
                                if (padding <= (bufferFrameCount / 6))
                                {
                                    primed = false;
                                    emitSilence = true;
                                    framesToWrite = framesAvailable;
                                }
                                else
                                {
                                    continue;
                                }
                            }
                            else
                            {
                                double endSrcPos = resamplePos + static_cast<double>(framesToWrite) * srcPerDst;
                                size_t consumeFrames = std::min(queuedFrames, static_cast<size_t>(std::floor(endSrcPos)));
                                size_t needCopyFrames = std::min(queuedFrames, consumeFrames + 2);
                                availableSamples = needCopyFrames * static_cast<size_t>(_inputChannels);
                                pulledPcm.assign(_ringQueue.begin(), _ringQueue.begin() + static_cast<ptrdiff_t>(availableSamples));
                                if (consumeFrames > 0)
                                {
                                    size_t eraseSamples = consumeFrames * static_cast<size_t>(_inputChannels);
                                    _ringQueue.erase(_ringQueue.begin(), _ringQueue.begin() + static_cast<ptrdiff_t>(eraseSamples));
                                }

                                if (consumeFrames > 0)
                                {
                                    size_t lastIdx = (consumeFrames - 1) * static_cast<size_t>(_inputChannels);
                                    prevL = static_cast<float>(pulledPcm[lastIdx]) / 32768.0f;
                                    prevR = _inputChannels == 1 ? prevL : (static_cast<float>(pulledPcm[lastIdx + 1]) / 32768.0f);
                                }
                            }
                        }
                    }
                }

                BYTE* renderBuffer = nullptr;
                hr = renderClient->GetBuffer(framesToWrite, &renderBuffer);
                if (FAILED(hr) || !renderBuffer)
                {
                    continue;
                }

                if (emitSilence || pulledPcm.empty() || gain <= 0.0001f)
                {
                    renderClient->ReleaseBuffer(framesToWrite, AUDCLNT_BUFFERFLAGS_SILENT);
                    continue;
                }

                const size_t pulledFrames = pulledPcm.size() / static_cast<size_t>(_inputChannels);
                for (UINT32 f = 0; f < framesToWrite; ++f)
                {
                    uint8_t* dstFrame = renderBuffer + static_cast<size_t>(f) * static_cast<size_t>(dstFmt.blockAlign);
                    double srcPos = resamplePos + static_cast<double>(f) * srcPerDst;

                    float left = 0.0f;
                    float right = 0.0f;
                    if (srcPos < 0.0)
                    {
                        float t = static_cast<float>(srcPos + 1.0);
                        float nL = static_cast<float>(pulledPcm[0]) / 32768.0f;
                        float nR = _inputChannels == 1 ? nL : (static_cast<float>(pulledPcm[1]) / 32768.0f);
                        left = (prevL * (1.0f - t) + nL * t) * gain;
                        right = (prevR * (1.0f - t) + nR * t) * gain;
                    }
                    else
                    {
                        size_t idx0 = std::min(static_cast<size_t>(srcPos), pulledFrames - 1);
                        size_t idx1 = std::min(idx0 + 1, pulledFrames - 1);
                        float t = static_cast<float>(srcPos - static_cast<double>(idx0));
                        if (_inputChannels == 1)
                        {
                            float s0 = static_cast<float>(pulledPcm[idx0]) / 32768.0f;
                            float s1 = static_cast<float>(pulledPcm[idx1]) / 32768.0f;
                            left = (s0 * (1.0f - t) + s1 * t) * gain;
                            right = left;
                        }
                        else
                        {
                            float l0 = static_cast<float>(pulledPcm[idx0 * 2]) / 32768.0f;
                            float r0 = static_cast<float>(pulledPcm[idx0 * 2 + 1]) / 32768.0f;
                            float l1 = static_cast<float>(pulledPcm[idx1 * 2]) / 32768.0f;
                            float r1 = static_cast<float>(pulledPcm[idx1 * 2 + 1]) / 32768.0f;
                            left = (l0 * (1.0f - t) + l1 * t) * gain;
                            right = (r0 * (1.0f - t) + r1 * t) * gain;
                        }
                    }

                    if (dstFmt.channels == 1)
                    {
                        WriteNormalizedSample(dstFrame, 0, dstFmt, 0.5f * (left + right));
                    }
                    else
                    {
                        WriteNormalizedSample(dstFrame, 0, dstFmt, left);
                        WriteNormalizedSample(dstFrame, 1, dstFmt, right);
                        for (int32_t ch = 2; ch < dstFmt.channels; ++ch)
                        {
                            WriteNormalizedSample(dstFrame, ch, dstFmt, 0.0f);
                        }
                    }
                }

                double consumedTotal = resamplePos + static_cast<double>(framesToWrite) * srcPerDst;
                size_t consumedWhole = static_cast<size_t>(std::floor(consumedTotal));
                resamplePos = consumedTotal - static_cast<double>(consumedWhole);
                if (resamplePos >= 1.0)
                {
                    resamplePos = 0.0;
                }

                renderClient->ReleaseBuffer(framesToWrite, 0);
            }

            audioClient->Stop();
        }

        int32_t _inputSampleRate;
        int32_t _inputChannels;
        size_t _prefillSamples = 0;
        size_t _maxRingSamples;

        std::mutex _lifecycleMutex;
        std::mutex _queueMutex;
        std::deque<int16_t> _ringQueue;
        std::atomic<bool> _running{ false };
        std::atomic<float> _volume{ 1.0f };
        std::atomic<bool> _muted{ false };
        std::atomic<uint64_t> _droppedFrames{ 0 };
        HANDLE _stopEvent = nullptr;
        HANDLE _readyEvent = nullptr;
        int32_t _initStatus = REMOTEX_ERR_INTERNAL;
        std::thread _thread;
    };
}

extern "C"
{
    REMOTEX_API int32_t REMOTEX_CALL remotex_audio_capture_create(
        int32_t targetSampleRate,
        int32_t targetChannels,
        int32_t frameDurationMs,
        RemoteXAudioPcmCallback onPcmCaptured,
        void* userData,
        void** outCaptureHandle)
    {
        if (!outCaptureHandle || !onPcmCaptured ||
            (targetSampleRate != 48000 && targetSampleRate != 24000 && targetSampleRate != 16000) ||
            (targetChannels != 1 && targetChannels != 2) ||
            (frameDurationMs != 10 && frameDurationMs != 20))
        {
            remotex::native::SetLastErrorMessage(L"Invalid audio capture configuration.");
            return REMOTEX_ERR_INVALID_ARG;
        }

        auto* cap = new (std::nothrow) WasapiLoopbackCapture(
            targetSampleRate,
            targetChannels,
            frameDurationMs,
            onPcmCaptured,
            userData);
        if (!cap)
        {
            return REMOTEX_ERR_INTERNAL;
        }

        *outCaptureHandle = cap;
        return REMOTEX_OK;
    }

    REMOTEX_API int32_t REMOTEX_CALL remotex_audio_capture_start(void* captureHandle)
    {
        if (!captureHandle)
        {
            return REMOTEX_ERR_INVALID_ARG;
        }
        return static_cast<WasapiLoopbackCapture*>(captureHandle)->Start();
    }

    REMOTEX_API int32_t REMOTEX_CALL remotex_audio_capture_stop(void* captureHandle)
    {
        if (!captureHandle)
        {
            return REMOTEX_ERR_INVALID_ARG;
        }
        return static_cast<WasapiLoopbackCapture*>(captureHandle)->Stop();
    }

    REMOTEX_API void REMOTEX_CALL remotex_audio_capture_destroy(void* captureHandle)
    {
        delete static_cast<WasapiLoopbackCapture*>(captureHandle);
    }

    REMOTEX_API int32_t REMOTEX_CALL remotex_audio_playback_create(
        int32_t inputSampleRate,
        int32_t inputChannels,
        void** outPlaybackHandle)
    {
        if (!outPlaybackHandle ||
            (inputSampleRate != 48000 && inputSampleRate != 24000 && inputSampleRate != 16000) ||
            (inputChannels != 1 && inputChannels != 2))
        {
            remotex::native::SetLastErrorMessage(L"Invalid audio playback configuration.");
            return REMOTEX_ERR_INVALID_ARG;
        }

        auto* player = new (std::nothrow) WasapiAudioPlayer(inputSampleRate, inputChannels);
        if (!player)
        {
            return REMOTEX_ERR_INTERNAL;
        }

        *outPlaybackHandle = player;
        return REMOTEX_OK;
    }

    REMOTEX_API int32_t REMOTEX_CALL remotex_audio_playback_start(void* playbackHandle)
    {
        if (!playbackHandle)
        {
            return REMOTEX_ERR_INVALID_ARG;
        }
        return static_cast<WasapiAudioPlayer*>(playbackHandle)->Start();
    }

    REMOTEX_API int32_t REMOTEX_CALL remotex_audio_playback_submit(
        void* playbackHandle,
        const int16_t* pcmInterleaved,
        int32_t framesPerChannel)
    {
        if (!playbackHandle)
        {
            return REMOTEX_ERR_INVALID_ARG;
        }
        return static_cast<WasapiAudioPlayer*>(playbackHandle)->Submit(pcmInterleaved, framesPerChannel);
    }

    REMOTEX_API int32_t REMOTEX_CALL remotex_audio_playback_set_volume(
        void* playbackHandle,
        float volume,
        int32_t muted)
    {
        if (!playbackHandle)
        {
            return REMOTEX_ERR_INVALID_ARG;
        }
        static_cast<WasapiAudioPlayer*>(playbackHandle)->SetVolume(volume, muted != 0);
        return REMOTEX_OK;
    }

    REMOTEX_API uint64_t REMOTEX_CALL remotex_audio_playback_get_dropped_frames(void* playbackHandle)
    {
        if (!playbackHandle)
        {
            return 0;
        }
        return static_cast<WasapiAudioPlayer*>(playbackHandle)->GetDroppedFrames();
    }

    REMOTEX_API int32_t REMOTEX_CALL remotex_audio_playback_stop(void* playbackHandle)
    {
        if (!playbackHandle)
        {
            return REMOTEX_ERR_INVALID_ARG;
        }
        return static_cast<WasapiAudioPlayer*>(playbackHandle)->Stop();
    }

    REMOTEX_API void REMOTEX_CALL remotex_audio_playback_destroy(void* playbackHandle)
    {
        delete static_cast<WasapiAudioPlayer*>(playbackHandle);
    }
}
