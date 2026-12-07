#include "mf_common.h"
#include <mutex>

namespace
{
    using Microsoft::WRL::ComPtr;

    class MfH264Decoder final
    {
    public:
        MfH264Decoder(
            bool preferHardware,
            RemoteXDecodedFrameCallback onFrame,
            void* userContext)
            : _preferHardware(preferHardware)
            , _onFrame(onFrame)
            , _userContext(userContext)
        {
        }

        ~MfH264Decoder()
        {
            Shutdown();
        }

        bool IsHardware() const noexcept { return _isHardware; }
        const std::wstring& AdapterName() const noexcept { return _adapterName; }

        int32_t Initialize()
        {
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

            if (_preferHardware && TryInitializeMft(true))
            {
                return REMOTEX_OK;
            }

            if (TryInitializeMft(false))
            {
                return REMOTEX_OK;
            }

            remotex::native::SetLastErrorMessage(L"Unable to initialize either hardware or software Media Foundation H.264 decoder.");
            return REMOTEX_ERR_UNSUPPORTED;
        }

        int32_t DecodeH264(const uint8_t* data, int32_t length, int64_t timestampHns)
        {
            if (!data || length <= 0)
            {
                return REMOTEX_ERR_INVALID_ARG;
            }

            std::lock_guard<std::mutex> lock(_mutex);
            if (!_mft)
            {
                return REMOTEX_ERR_NOT_RUNNING;
            }

            // Wait for first keyframe after initialization or error recovery
            if (!_receivedFirstKeyframe)
            {
                if (!remotex::native::ContainsH264IdrOrSps(data, length))
                {
                    return REMOTEX_OK;
                }
                _receivedFirstKeyframe = true;
            }

            if (!_reusableInBuffer || _reusableInBufSize < static_cast<DWORD>(length))
            {
                _reusableInBuffer.Reset();
                _reusableInBufSize = 0;
                DWORD allocSize = std::max<DWORD>(static_cast<DWORD>(length), 64 * 1024);
                HRESULT hrBuf = ::MFCreateMemoryBuffer(allocSize, &_reusableInBuffer);
                if (FAILED(hrBuf) || !_reusableInBuffer)
                {
                    return remotex::native::MapHresultToStatus(hrBuf);
                }
                _reusableInBufSize = allocSize;
            }

            BYTE* dst = nullptr;
            HRESULT hr = _reusableInBuffer->Lock(&dst, nullptr, nullptr);
            if (FAILED(hr) || !dst)
            {
                return remotex::native::MapHresultToStatus(hr);
            }

            memcpy(dst, data, static_cast<size_t>(length));
            _reusableInBuffer->Unlock();
            _reusableInBuffer->SetCurrentLength(static_cast<DWORD>(length));

            if (!_reusableInSample)
            {
                hr = ::MFCreateSample(&_reusableInSample);
                if (FAILED(hr) || !_reusableInSample)
                {
                    return remotex::native::MapHresultToStatus(hr);
                }
                _reusableInSample->AddBuffer(_reusableInBuffer.Get());
            }
            else
            {
                _reusableInSample->RemoveAllBuffers();
                _reusableInSample->AddBuffer(_reusableInBuffer.Get());
            }

            _reusableInSample->SetSampleTime(timestampHns);
            ComPtr<IMFSample> sample = _reusableInSample;

            if (_isAsync && _eventGen)
            {
                if (_pendingNeedInput == 0)
                {
                    PumpAsyncEventsLocked(std::chrono::milliseconds(30));
                }
                if (_pendingNeedInput > 0)
                {
                    --_pendingNeedInput;
                }
            }

            hr = _mft->ProcessInput(0, sample.Get(), 0);
            if (FAILED(hr))
            {
                if (hr == MF_E_NOTACCEPTING)
                {
                    DrainOutputLocked();
                    hr = _mft->ProcessInput(0, sample.Get(), 0);
                }

                if (FAILED(hr))
                {
                    // Error recovery: flush and wait for next keyframe
                    _mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
                    _receivedFirstKeyframe = false;
                    return remotex::native::MapHresultToStatus(hr);
                }
            }

            if (_isAsync && _eventGen)
            {
                PumpAsyncEventsLocked(std::chrono::milliseconds(30));
            }
            else
            {
                DrainOutputLocked();
            }

            return REMOTEX_OK;
        }

    private:
        bool TryInitializeMft(bool hardware)
        {
            CleanupMftLocked();

            MFT_REGISTER_TYPE_INFO inTypeInfo{ MFMediaType_Video, MFVideoFormat_H264 };
            UINT32 flags = hardware
                ? (MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_ASYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER)
                : (MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER);

            IMFActivate** activates = nullptr;
            UINT32 count = 0;
            HRESULT hr = ::MFTEnumEx(
                MFT_CATEGORY_VIDEO_DECODER,
                flags,
                &inTypeInfo,
                nullptr,
                &activates,
                &count);

            if (FAILED(hr) || count == 0 || !activates)
            {
                return false;
            }

            bool initialized = false;
            for (UINT32 i = 0; i < count && !initialized; ++i)
            {
                ComPtr<IMFTransform> candidate;
                if (FAILED(activates[i]->ActivateObject(IID_PPV_ARGS(&candidate))) || !candidate)
                {
                    continue;
                }

                wchar_t* friendlyName = nullptr;
                UINT32 nameLen = 0;
                std::wstring name = hardware ? L"Media Foundation Hardware H.264 Decoder" : L"Media Foundation Software H.264 Decoder";
                if (SUCCEEDED(activates[i]->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &friendlyName, &nameLen)) && friendlyName)
                {
                    name = friendlyName;
                    ::CoTaskMemFree(friendlyName);
                }

                if (ConfigureMftLocked(candidate, hardware, name))
                {
                    initialized = true;
                }
                else
                {
                    CleanupMftLocked();
                }
            }

            for (UINT32 i = 0; i < count; ++i)
            {
                activates[i]->Release();
            }
            ::CoTaskMemFree(activates);
            return initialized;
        }

        bool ConfigureMftLocked(ComPtr<IMFTransform> mft, bool hardware, const std::wstring& friendlyName)
        {
            _mft = mft;
            _isHardware = hardware;
            _adapterName = friendlyName;

            ComPtr<IMFAttributes> attrs;
            if (SUCCEEDED(_mft->GetAttributes(&attrs)) && attrs)
            {
                UINT32 isAsync = 0;
                if (SUCCEEDED(attrs->GetUINT32(MF_TRANSFORM_ASYNC, &isAsync)) && isAsync != 0)
                {
                    if (FAILED(attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE)))
                    {
                        return false;
                    }
                    _isAsync = true;
                    if (FAILED(_mft.As(&_eventGen)) || !_eventGen)
                    {
                        return false;
                    }
                }
                else
                {
                    _isAsync = false;
                }

                // Enable low-latency decoding (no B-frame reordering hold)
                attrs->SetUINT32(CODECAPI_AVLowLatencyMode, TRUE);
                attrs->SetUINT32(MF_LOW_LATENCY, TRUE);

                UINT32 d3dAware = 0;
                if (_preferHardware && SUCCEEDED(attrs->GetUINT32(MF_SA_D3D11_AWARE, &d3dAware)) && d3dAware != 0)
                {
                    if (EnsureD3D11DeviceLocked())
                    {
                        if (SUCCEEDED(_mft->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(_dxgiManager.Get()))))
                        {
                            _isHardware = true;
                        }
                    }
                }
            }

            ComPtr<ICodecAPI> decApi;
            if (_preferHardware && SUCCEEDED(_mft.As(&decApi)) && decApi)
            {
                VARIANT v{};
                v.vt = VT_BOOL;
                v.boolVal = VARIANT_TRUE;
                decApi->SetValue(&CODECAPI_AVDecVideoAcceleration_H264, &v);
            }

            ComPtr<IMFMediaType> inType;
            if (FAILED(::MFCreateMediaType(&inType)))
            {
                return false;
            }
            inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            inType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
            inType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);

            if (FAILED(_mft->SetInputType(0, inType.Get(), 0)))
            {
                return false;
            }

            if (!NegotiateOutputTypeLocked())
            {
                return false;
            }

            HRESULT hr = _mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
            if (FAILED(hr) && hr != E_NOTIMPL)
            {
                return false;
            }
            hr = _mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
            if (FAILED(hr) && hr != E_NOTIMPL)
            {
                return false;
            }

            return true;
        }

        bool NegotiateOutputTypeLocked()
        {
            for (DWORD i = 0; ; ++i)
            {
                ComPtr<IMFMediaType> avail;
                HRESULT hr = _mft->GetOutputAvailableType(0, i, &avail);
                if (hr == MF_E_NO_MORE_TYPES || FAILED(hr))
                {
                    break;
                }

                GUID subtype{};
                if (SUCCEEDED(avail->GetGUID(MF_MT_SUBTYPE, &subtype)) && subtype == MFVideoFormat_NV12)
                {
                    if (SUCCEEDED(_mft->SetOutputType(0, avail.Get(), 0)))
                    {
                        UpdateOutputGeometryLocked(avail.Get());
                        _mft->GetOutputStreamInfo(0, &_outputStreamInfo);
                        return true;
                    }
                }
            }
            return false;
        }

        void UpdateOutputGeometryLocked(IMFMediaType* mediaType)
        {
            UINT32 w = 0, h = 0;
            if (SUCCEEDED(::MFGetAttributeSize(mediaType, MF_MT_FRAME_SIZE, &w, &h)) && w > 0 && h > 0)
            {
                _codedWidth = static_cast<int32_t>(w);
                _codedHeight = static_cast<int32_t>(h);
                _visibleWidth = _codedWidth;
                _visibleHeight = _codedHeight;
            }

            MFVideoArea aperture{};
            UINT32 cb = 0;
            if (SUCCEEDED(mediaType->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE, reinterpret_cast<UINT8*>(&aperture), sizeof(aperture), &cb)) &&
                cb == sizeof(aperture) && aperture.Area.cx > 0 && aperture.Area.cy > 0)
            {
                _visibleWidth = aperture.Area.cx;
                _visibleHeight = aperture.Area.cy;
            }

            UINT32 defaultStride = 0;
            if (SUCCEEDED(mediaType->GetUINT32(MF_MT_DEFAULT_STRIDE, &defaultStride)) && defaultStride > 0)
            {
                _nv12Stride = static_cast<int32_t>(defaultStride);
            }
            else
            {
                _nv12Stride = _codedWidth;
            }
        }

        bool EnsureD3D11DeviceLocked()
        {
            if (!_d3dDevice)
            {
                if (FAILED(remotex::native::CreateD3D11VideoDevice(_d3dDevice, _d3dContext)))
                {
                    return false;
                }
                if (FAILED(::MFCreateDXGIDeviceManager(&_dxgiResetToken, &_dxgiManager)))
                {
                    return false;
                }
                if (FAILED(_dxgiManager->ResetDevice(_d3dDevice.Get(), _dxgiResetToken)))
                {
                    return false;
                }
            }
            return true;
        }

        void PumpAsyncEventsLocked(std::chrono::milliseconds maxWait)
        {
            const auto deadline = std::chrono::steady_clock::now() + maxWait;
            bool gotOutput = false;

            while (std::chrono::steady_clock::now() < deadline)
            {
                ComPtr<IMFMediaEvent> ev;
                HRESULT hr = _eventGen->GetEvent(MF_EVENT_FLAG_NO_WAIT, &ev);
                if (hr == MF_E_NO_EVENTS_AVAILABLE)
                {
                    if (gotOutput && _pendingNeedInput > 0)
                    {
                        break;
                    }
                    std::this_thread::sleep_for(std::chrono::microseconds(200));
                    continue;
                }
                if (FAILED(hr) || !ev)
                {
                    break;
                }

                MediaEventType type = MEUnknown;
                ev->GetType(&type);
                if (type == METransformNeedInput)
                {
                    ++_pendingNeedInput;
                }
                else if (type == METransformHaveOutput)
                {
                    DrainOutputLocked();
                    gotOutput = true;
                }
            }
        }

        void DrainOutputLocked()
        {
            for (;;)
            {
                MFT_OUTPUT_DATA_BUFFER outData{};
                ComPtr<IMFSample> allocatedSample;

                if ((_outputStreamInfo.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) == 0)
                {
                    DWORD minBytes = std::max<DWORD>(_outputStreamInfo.cbSize, static_cast<DWORD>(_codedWidth * _codedHeight * 3 / 2));
                    if (minBytes == 0) minBytes = 1920 * 1088 * 3 / 2;
                    if (!_reusableOutSample || !_reusableOutBuffer || _reusableOutBufSize < minBytes)
                    {
                        _reusableOutSample.Reset();
                        _reusableOutBuffer.Reset();
                        _reusableOutBufSize = 0;
                        if (FAILED(::MFCreateSample(&_reusableOutSample)) || !_reusableOutSample ||
                            FAILED(::MFCreateMemoryBuffer(minBytes, &_reusableOutBuffer)) || !_reusableOutBuffer)
                        {
                            return;
                        }
                        _reusableOutSample->AddBuffer(_reusableOutBuffer.Get());
                        _reusableOutBufSize = minBytes;
                    }
                    else
                    {
                        _reusableOutBuffer->SetCurrentLength(0);
                    }
                    outData.pSample = _reusableOutSample.Get();
                }

                DWORD status = 0;
                HRESULT hr = _mft->ProcessOutput(0, 1, &outData, &status);

                if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
                {
                    break;
                }

                if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    NegotiateOutputTypeLocked();
                    continue;
                }

                if (FAILED(hr))
                {
                    break;
                }

                ComPtr<IMFSample> outSample = outData.pSample;
                if ((_outputStreamInfo.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0 && outData.pSample)
                {
                    outData.pSample->Release();
                }
                if (outData.pEvents)
                {
                    outData.pEvents->Release();
                }

                if (!outSample)
                {
                    break;
                }

                EmitDecodedSampleLocked(outSample.Get());
            }
        }

        void EmitDecodedSampleLocked(IMFSample* sample)
        {
            if (_visibleWidth <= 0 || _visibleHeight <= 0 || !_onFrame)
            {
                return;
            }

            LONGLONG sampleTime = 0;
            sample->GetSampleTime(&sampleTime);

            ComPtr<IMFMediaBuffer> buf;
            if (FAILED(sample->GetBufferByIndex(0, &buf)) || !buf)
            {
                return;
            }

            // Handle D3D11 DXGI surface output from hardware decoders by copying to staging texture
            ComPtr<IMFDXGIBuffer> dxgiBuf;
            if (SUCCEEDED(buf.As(&dxgiBuf)) && dxgiBuf)
            {
                ComPtr<ID3D11Texture2D> gpuTex;
                UINT subresource = 0;
                if (SUCCEEDED(dxgiBuf->GetResource(IID_PPV_ARGS(&gpuTex))) &&
                    SUCCEEDED(dxgiBuf->GetSubresourceIndex(&subresource)) &&
                    gpuTex && _d3dDevice && _d3dContext)
                {
                    D3D11_TEXTURE2D_DESC desc{};
                    gpuTex->GetDesc(&desc);

                    if (!_hwStagingTex || _hwStagingW != desc.Width || _hwStagingH != desc.Height || _hwStagingFormat != desc.Format)
                    {
                        _hwStagingTex.Reset();
                        D3D11_TEXTURE2D_DESC stDesc = desc;
                        stDesc.ArraySize = 1;
                        stDesc.MipLevels = 1;
                        stDesc.BindFlags = 0;
                        stDesc.MiscFlags = 0;
                        stDesc.Usage = D3D11_USAGE_STAGING;
                        stDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

                        if (SUCCEEDED(_d3dDevice->CreateTexture2D(&stDesc, nullptr, &_hwStagingTex)) && _hwStagingTex)
                        {
                            _hwStagingW = desc.Width;
                            _hwStagingH = desc.Height;
                            _hwStagingFormat = desc.Format;
                        }
                    }

                    if (_hwStagingTex)
                    {
                        _d3dContext->CopySubresourceRegion(_hwStagingTex.Get(), 0, 0, 0, 0, gpuTex.Get(), subresource, nullptr);
                        D3D11_MAPPED_SUBRESOURCE mapped{};
                        if (SUCCEEDED(_d3dContext->Map(_hwStagingTex.Get(), 0, D3D11_MAP_READ, 0, &mapped)) && mapped.pData)
                        {
                            const uint8_t* yPlane = static_cast<const uint8_t*>(mapped.pData);
                            const uint8_t* uvPlane = yPlane + (static_cast<size_t>(mapped.RowPitch) * desc.Height);
                            ConvertAndDeliverBgraLocked(yPlane, static_cast<int32_t>(mapped.RowPitch), uvPlane, static_cast<int32_t>(mapped.RowPitch), sampleTime);
                            _d3dContext->Unmap(_hwStagingTex.Get(), 0);
                            return;
                        }
                    }
                }
            }

            // Software / 2D buffer path
            ComPtr<IMFMediaBuffer> contiguous;
            if (SUCCEEDED(sample->ConvertToContiguousBuffer(&contiguous)) && contiguous)
            {
                BYTE* raw = nullptr;
                DWORD len = 0;
                if (SUCCEEDED(contiguous->Lock(&raw, nullptr, &len)) && raw && len > 0)
                {
                    int32_t stride = _nv12Stride > 0 ? _nv12Stride : _codedWidth;
                    int32_t yHeight = _codedHeight > 0 ? _codedHeight : _visibleHeight;
                    const uint8_t* yPlane = raw;
                    const uint8_t* uvPlane = raw + (static_cast<size_t>(stride) * yHeight);
                    ConvertAndDeliverBgraLocked(yPlane, stride, uvPlane, stride, sampleTime);
                    contiguous->Unlock();
                }
            }
        }

        void ConvertAndDeliverBgraLocked(
            const uint8_t* yPlane,
            int32_t yStride,
            const uint8_t* uvPlane,
            int32_t uvStride,
            int64_t timestampHns)
        {
            const int32_t bgraStride = _visibleWidth * 4;
            const size_t needed = static_cast<size_t>(bgraStride) * _visibleHeight;
            if (_bgraScratch.size() < needed)
            {
                _bgraScratch.resize(needed);
            }

            remotex::native::ConvertNv12ToBgraCpu(
                yPlane, yStride, uvPlane, uvStride,
                _visibleWidth, _visibleHeight,
                _bgraScratch.data(), bgraStride);

            _onFrame(
                _userContext,
                _bgraScratch.data(),
                _visibleWidth,
                _visibleHeight,
                bgraStride,
                timestampHns,
                _isHardware ? 1 : 0);
        }

        void CleanupMftLocked()
        {
            if (_mft)
            {
                _mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
                _mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
            }

            _reusableInSample.Reset();
            _reusableInBuffer.Reset();
            _reusableInBufSize = 0;
            _reusableOutSample.Reset();
            _reusableOutBuffer.Reset();
            _reusableOutBufSize = 0;
            _eventGen.Reset();
            _mft.Reset();
            _pendingNeedInput = 0;
            _isAsync = false;
            _receivedFirstKeyframe = false;
        }

        void Shutdown()
        {
            std::lock_guard<std::mutex> lock(_mutex);
            CleanupMftLocked();
            _hwStagingTex.Reset();
            _hwStagingW = 0;
            _hwStagingH = 0;
            _dxgiManager.Reset();
            _d3dContext.Reset();
            _d3dDevice.Reset();
            _bgraScratch.clear();

            if (_mfStarted)
            {
                ::MFShutdown();
                _mfStarted = false;
            }
        }

        bool _preferHardware;
        RemoteXDecodedFrameCallback _onFrame;
        void* _userContext;

        std::mutex _mutex;
        bool _mfStarted = false;
        bool _isHardware = false;
        bool _isAsync = false;
        bool _receivedFirstKeyframe = false;
        int32_t _pendingNeedInput = 0;
        std::wstring _adapterName;
        MFT_OUTPUT_STREAM_INFO _outputStreamInfo{};

        int32_t _codedWidth = 0;
        int32_t _codedHeight = 0;
        int32_t _visibleWidth = 0;
        int32_t _visibleHeight = 0;
        int32_t _nv12Stride = 0;
        std::vector<uint8_t> _bgraScratch;

        ComPtr<IMFSample> _reusableInSample;
        ComPtr<IMFMediaBuffer> _reusableInBuffer;
        DWORD _reusableInBufSize = 0;
        ComPtr<IMFSample> _reusableOutSample;
        ComPtr<IMFMediaBuffer> _reusableOutBuffer;
        DWORD _reusableOutBufSize = 0;

        ComPtr<IMFTransform> _mft;
        ComPtr<IMFMediaEventGenerator> _eventGen;
        ComPtr<ID3D11Device> _d3dDevice;
        ComPtr<ID3D11DeviceContext> _d3dContext;
        ComPtr<ID3D11Texture2D> _hwStagingTex;
        UINT _hwStagingW = 0;
        UINT _hwStagingH = 0;
        DXGI_FORMAT _hwStagingFormat = DXGI_FORMAT_UNKNOWN;
        ComPtr<IMFDXGIDeviceManager> _dxgiManager;
        UINT _dxgiResetToken = 0;
    };
}

namespace remotex::native
{
    class IMfDecoderInstance
    {
    public:
        virtual ~IMfDecoderInstance() = default;
        virtual bool IsHardware() const noexcept = 0;
        virtual const std::wstring& AdapterName() const noexcept = 0;
        virtual int32_t Decode(const uint8_t* data, int32_t length, int64_t timestampHns) = 0;
    };

    class MfDecoderWrapper final : public IMfDecoderInstance
    {
    public:
        explicit MfDecoderWrapper(MfH264Decoder* inner) : _inner(inner) {}
        ~MfDecoderWrapper() override { delete _inner; }
        bool IsHardware() const noexcept override { return _inner->IsHardware(); }
        const std::wstring& AdapterName() const noexcept override { return _inner->AdapterName(); }
        int32_t Decode(const uint8_t* data, int32_t length, int64_t timestampHns) override { return _inner->DecodeH264(data, length, timestampHns); }
    private:
        MfH264Decoder* _inner;
    };

    int32_t CreateMfH264Decoder(
        bool preferHardware,
        RemoteXDecodedFrameCallback onFrame,
        void* userContext,
        void** outHandle,
        bool* outIsHardware,
        std::wstring* outAdapterName)
    {
        auto* dec = new (std::nothrow) MfH264Decoder(preferHardware, onFrame, userContext);
        if (!dec)
        {
            SetLastErrorMessage(L"Out of memory allocating MfH264Decoder.");
            return REMOTEX_ERR_INTERNAL;
        }

        int32_t st = dec->Initialize();
        if (st != REMOTEX_OK)
        {
            delete dec;
            return st;
        }

        auto* wrapper = new (std::nothrow) MfDecoderWrapper(dec);
        if (!wrapper)
        {
            delete dec;
            return REMOTEX_ERR_INTERNAL;
        }

        *outHandle = wrapper;
        if (outIsHardware) *outIsHardware = wrapper->IsHardware();
        if (outAdapterName) *outAdapterName = wrapper->AdapterName();
        return REMOTEX_OK;
    }
}
