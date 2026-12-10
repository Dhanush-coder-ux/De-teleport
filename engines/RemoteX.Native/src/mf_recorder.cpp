#include "mf_common.h"
#include "remotex_codec.h"
#include <mfreadwrite.h>
#include <algorithm>
#include <mutex>

namespace
{
    using Microsoft::WRL::ComPtr;

    class MfMp4Recorder final
    {
    public:
        MfMp4Recorder(const wchar_t* filePath, int32_t width, int32_t height, int32_t fps, int32_t bitrateKbps)
            : _filePath(filePath ? filePath : L"")
            , _width(std::max<int32_t>(2, width & ~1))
            , _height(std::max<int32_t>(2, height & ~1))
            , _fps(std::clamp(fps, 1, 60))
            , _bitrateKbps(std::clamp(bitrateKbps, 500, 50000))
        {
        }

        ~MfMp4Recorder()
        {
            Shutdown();
        }

        int32_t Initialize()
        {
            if (_filePath.empty())
            {
                remotex::native::SetLastErrorMessage(L"Recording output file path is empty.");
                return REMOTEX_ERR_INVALID_ARG;
            }

            if (!remotex::native::EnsureMediaFoundationLoaded())
            {
                return REMOTEX_ERR_UNSUPPORTED;
            }

            remotex::native::ComApartmentScope com;
            HRESULT hr = ::MFStartup(MF_VERSION);
            if (FAILED(hr))
            {
                remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(L"MFStartup failed", hr));
                return REMOTEX_ERR_INTERNAL;
            }
            _mfStarted = true;

            ComPtr<IMFAttributes> attrs;
            hr = ::MFCreateAttributes(&attrs, 2);
            if (SUCCEEDED(hr) && attrs)
            {
                attrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, TRUE);
                attrs->SetUINT32(MF_SINK_WRITER_DISABLE_THROTTLING, TRUE);
            }

            hr = ::MFCreateSinkWriterFromURL(_filePath.c_str(), nullptr, attrs.Get(), &_writer);
            if (FAILED(hr) || !_writer)
            {
                remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(L"MFCreateSinkWriterFromURL failed", hr));
                return remotex::native::MapHresultToStatus(hr);
            }

            ComPtr<IMFMediaType> outType;
            hr = ::MFCreateMediaType(&outType);
            if (FAILED(hr))
            {
                return REMOTEX_ERR_INTERNAL;
            }

            outType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            outType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
            outType->SetUINT32(MF_MT_AVG_BITRATE, static_cast<UINT32>(_bitrateKbps) * 1000U);
            outType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_High);
            ::MFSetAttributeSize(outType.Get(), MF_MT_FRAME_SIZE, static_cast<UINT32>(_width), static_cast<UINT32>(_height));
            ::MFSetAttributeRatio(outType.Get(), MF_MT_FRAME_RATE, static_cast<UINT32>(_fps), 1U);
            ::MFSetAttributeRatio(outType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1U, 1U);

            hr = _writer->AddStream(outType.Get(), &_streamIndex);
            if (FAILED(hr))
            {
                outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Main);
                hr = _writer->AddStream(outType.Get(), &_streamIndex);
                if (FAILED(hr))
                {
                    remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(L"SinkWriter AddStream failed", hr));
                    return remotex::native::MapHresultToStatus(hr);
                }
            }

            ComPtr<IMFMediaType> inType;
            hr = ::MFCreateMediaType(&inType);
            if (FAILED(hr))
            {
                return REMOTEX_ERR_INTERNAL;
            }

            inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            inType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32);
            inType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            inType->SetUINT32(MF_MT_DEFAULT_STRIDE, static_cast<UINT32>(_width * 4));
            ::MFSetAttributeSize(inType.Get(), MF_MT_FRAME_SIZE, static_cast<UINT32>(_width), static_cast<UINT32>(_height));
            ::MFSetAttributeRatio(inType.Get(), MF_MT_FRAME_RATE, static_cast<UINT32>(_fps), 1U);
            ::MFSetAttributeRatio(inType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1U, 1U);

            hr = _writer->SetInputMediaType(_streamIndex, inType.Get(), nullptr);
            if (FAILED(hr))
            {
                remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(L"SinkWriter SetInputMediaType failed", hr));
                return remotex::native::MapHresultToStatus(hr);
            }

            hr = _writer->BeginWriting();
            if (FAILED(hr))
            {
                remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(L"SinkWriter BeginWriting failed", hr));
                return remotex::native::MapHresultToStatus(hr);
            }

            _writing = true;
            return REMOTEX_OK;
        }

        int32_t WriteBgra(const uint8_t* bgraData, int32_t srcW, int32_t srcH, int32_t srcStride, int64_t timestampHns)
        {
            if (!bgraData || srcW <= 0 || srcH <= 0 || srcStride < srcW * 4)
            {
                return REMOTEX_ERR_INVALID_ARG;
            }

            std::lock_guard<std::mutex> lock(_mutex);
            if (!_writer || !_writing)
            {
                return REMOTEX_ERR_NOT_RUNNING;
            }

            const DWORD dstStride = static_cast<DWORD>(_width * 4);
            const DWORD totalBytes = dstStride * static_cast<DWORD>(_height);

            ComPtr<IMFMediaBuffer> buffer;
            HRESULT hr = ::MFCreateMemoryBuffer(totalBytes, &buffer);
            if (FAILED(hr) || !buffer)
            {
                return REMOTEX_ERR_INTERNAL;
            }

            BYTE* dst = nullptr;
            hr = buffer->Lock(&dst, nullptr, nullptr);
            if (FAILED(hr) || !dst)
            {
                return REMOTEX_ERR_INTERNAL;
            }

            // SinkWriter RGB32 expects bottom-up orientation; flip rows while optionally scaling
            if (srcW == _width && srcH == _height)
            {
                for (int32_t y = 0; y < _height; ++y)
                {
                    const uint8_t* srcRow = bgraData + static_cast<size_t>(y) * srcStride;
                    BYTE* dstRow = dst + static_cast<size_t>(_height - 1 - y) * dstStride;
                    memcpy(dstRow, srcRow, dstStride);
                }
            }
            else
            {
                for (int32_t y = 0; y < _height; ++y)
                {
                    int32_t sy = static_cast<int32_t>((static_cast<int64_t>(y) * srcH) / _height);
                    sy = std::clamp(sy, 0, srcH - 1);
                    const uint32_t* srcRow = reinterpret_cast<const uint32_t*>(bgraData + static_cast<size_t>(sy) * srcStride);
                    uint32_t* dstRow = reinterpret_cast<uint32_t*>(dst + static_cast<size_t>(_height - 1 - y) * dstStride);
                    for (int32_t x = 0; x < _width; ++x)
                    {
                        int32_t sx = static_cast<int32_t>((static_cast<int64_t>(x) * srcW) / _width);
                        sx = std::clamp(sx, 0, srcW - 1);
                        dstRow[x] = srcRow[sx];
                    }
                }
            }

            buffer->Unlock();
            buffer->SetCurrentLength(totalBytes);

            ComPtr<IMFSample> sample;
            hr = ::MFCreateSample(&sample);
            if (FAILED(hr) || !sample)
            {
                return REMOTEX_ERR_INTERNAL;
            }

            sample->AddBuffer(buffer.Get());
            const int64_t safeTs = std::max<int64_t>(timestampHns, _lastTimestampHns + 10000LL);
            const int64_t duration = _lastTimestampHns >= 0
                ? std::clamp<int64_t>(safeTs - _lastTimestampHns, 10000LL, 2'000'000LL)
                : (10'000'000LL / _fps);
            _lastTimestampHns = safeTs;

            sample->SetSampleTime(safeTs);
            sample->SetSampleDuration(duration);

            hr = _writer->WriteSample(_streamIndex, sample.Get());
            if (FAILED(hr))
            {
                return remotex::native::MapHresultToStatus(hr);
            }

            return REMOTEX_OK;
        }

        void Shutdown()
        {
            std::lock_guard<std::mutex> lock(_mutex);
            if (_writer)
            {
                if (_writing)
                {
                    _writer->Finalize();
                    _writing = false;
                }
                _writer.Reset();
            }
            if (_mfStarted)
            {
                ::MFShutdown();
                _mfStarted = false;
            }
        }

    private:
        std::wstring _filePath;
        int32_t _width;
        int32_t _height;
        int32_t _fps;
        int32_t _bitrateKbps;
        std::mutex _mutex;
        ComPtr<IMFSinkWriter> _writer;
        DWORD _streamIndex = 0;
        bool _writing = false;
        bool _mfStarted = false;
        int64_t _lastTimestampHns = -1;
    };
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_recorder_create(
    const wchar_t* outputFilePath,
    int32_t width,
    int32_t height,
    int32_t fps,
    int32_t bitrateKbps,
    void** outRecorderHandle)
{
    if (!outputFilePath || !outRecorderHandle)
    {
        return REMOTEX_ERR_INVALID_ARG;
    }

    *outRecorderHandle = nullptr;
    auto rec = new (std::nothrow) MfMp4Recorder(outputFilePath, width, height, fps, bitrateKbps);
    if (!rec)
    {
        return REMOTEX_ERR_INTERNAL;
    }

    const int32_t status = rec->Initialize();
    if (status != REMOTEX_OK)
    {
        delete rec;
        return status;
    }

    *outRecorderHandle = rec;
    return REMOTEX_OK;
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_recorder_write_bgra(
    void* recorderHandle,
    const uint8_t* bgraData,
    int32_t width,
    int32_t height,
    int32_t stride,
    int64_t timestampHns)
{
    if (!recorderHandle)
    {
        return REMOTEX_ERR_INVALID_ARG;
    }
    return reinterpret_cast<MfMp4Recorder*>(recorderHandle)->WriteBgra(bgraData, width, height, stride, timestampHns);
}

extern "C" REMOTEX_API void REMOTEX_CALL remotex_recorder_destroy(void* recorderHandle)
{
    if (recorderHandle)
    {
        auto rec = reinterpret_cast<MfMp4Recorder*>(recorderHandle);
        rec->Shutdown();
        delete rec;
    }
}
