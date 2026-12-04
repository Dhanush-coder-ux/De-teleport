#include "mf_common.h"
#include <mutex>

namespace
{
    using Microsoft::WRL::ComPtr;

    class MfH264Encoder final
    {
    public:
        MfH264Encoder(
            int32_t width,
            int32_t height,
            int32_t fps,
            int32_t bitrateKbps,
            bool preferHardware,
            RemoteXEncodedPacketCallback onPacket,
            void* userContext)
            : _width(remotex::native::AlignEven(width))
            , _height(remotex::native::AlignEven(height))
            , _fps(std::max(1, fps))
            , _bitrateKbps(std::max(100, bitrateKbps))
            , _preferHardware(preferHardware)
            , _onPacket(onPacket)
            , _userContext(userContext)
        {
        }

        ~MfH264Encoder()
        {
            Shutdown();
        }

        bool IsHardware() const noexcept { return _isHardware; }
        bool IsGpuDirectCapable() const noexcept { return _isGpuDirectCapable; }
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

            if (_preferHardware)
            {
                if (TryInitializeMft(true))
                {
                    return REMOTEX_OK;
                }
            }

            if (TryInitializeMft(false))
            {
                return REMOTEX_OK;
            }

            remotex::native::SetLastErrorMessage(L"Unable to initialize either hardware or software Media Foundation H.264 encoder.");
            return REMOTEX_ERR_UNSUPPORTED;
        }

        int32_t EncodeBgraCpu(
            const uint8_t* bgraData,
            int32_t width,
            int32_t height,
            int32_t stride,
            int64_t timestampHns)
        {
            if (!bgraData || width <= 0 || height <= 0 || stride < width * 4)
            {
                return REMOTEX_ERR_INVALID_ARG;
            }

            std::lock_guard<std::mutex> lock(_mutex);
            if (!_mft)
            {
                return REMOTEX_ERR_NOT_RUNNING;
            }

            const int32_t alignedW = remotex::native::AlignEven(width);
            const int32_t alignedH = remotex::native::AlignEven(height);
            if (alignedW != _width || alignedH != _height)
            {
                int32_t reinit = ReconfigureResolutionLocked(alignedW, alignedH);
                if (reinit != REMOTEX_OK)
                {
                    return reinit;
                }
            }

            const DWORD nv12Size = static_cast<DWORD>(_width * _height * 3 / 2);
            ComPtr<IMFMediaBuffer> buffer;
            HRESULT hr = ::MFCreateMemoryBuffer(nv12Size, &buffer);
            if (FAILED(hr))
            {
                return remotex::native::MapHresultToStatus(hr);
            }

            BYTE* raw = nullptr;
            hr = buffer->Lock(&raw, nullptr, nullptr);
            if (FAILED(hr) || !raw)
            {
                return remotex::native::MapHresultToStatus(hr);
            }

            uint8_t* yPlane = raw;
            uint8_t* uvPlane = raw + (static_cast<size_t>(_width) * _height);
            remotex::native::ConvertBgraToNv12Cpu(
                bgraData, _width, _height, stride,
                yPlane, _width, uvPlane, _width);

            buffer->Unlock();
            buffer->SetCurrentLength(nv12Size);

            ComPtr<IMFSample> sample;
            hr = ::MFCreateSample(&sample);
            if (FAILED(hr))
            {
                return remotex::native::MapHresultToStatus(hr);
            }

            sample->AddBuffer(buffer.Get());
            sample->SetSampleTime(timestampHns);
            sample->SetSampleDuration(10'000'000LL / _fps);

            return SubmitAndDrainLocked(sample.Get(), false);
        }

        int32_t EncodeGpuD3D11(
            ID3D11Device* srcDevice,
            ID3D11Texture2D* srcTexture,
            int32_t width,
            int32_t height,
            int64_t timestampHns)
        {
            if (!srcDevice || !srcTexture || width <= 0 || height <= 0)
            {
                return REMOTEX_ERR_INVALID_ARG;
            }

            std::lock_guard<std::mutex> lock(_mutex);
            if (!_mft)
            {
                return REMOTEX_ERR_NOT_RUNNING;
            }

            if (_isGpuDirectCapable && TryBuildGpuNv12SampleLocked(srcDevice, srcTexture))
            {
                ComPtr<IMFSample> gpuSample = _reusableGpuSample;
                gpuSample->SetSampleTime(timestampHns);
                gpuSample->SetSampleDuration(10'000'000LL / _fps);
                return SubmitAndDrainLocked(gpuSample.Get(), true);
            }

            // Fallback: copy via staging on srcDevice at source size and scale into configured _width x _height NV12
            D3D11_TEXTURE2D_DESC srcDesc{};
            srcTexture->GetDesc(&srcDesc);
            if (srcDesc.Width == 0 || srcDesc.Height == 0)
            {
                return REMOTEX_ERR_INVALID_ARG;
            }

            KeyedMutexGuard kmGuard;
            ComPtr<IDXGIKeyedMutex> srcKm;
            if ((srcDesc.MiscFlags & D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX) != 0 &&
                SUCCEEDED(srcTexture->QueryInterface(IID_PPV_ARGS(&srcKm))) && srcKm)
            {
                if (FAILED(srcKm->AcquireSync(1, 250)))
                {
                    return REMOTEX_OK;
                }
                kmGuard.mutex = srcKm.Get();
                kmGuard.locked = true;
            }

            ComPtr<ID3D11DeviceContext> srcCtx;
            srcDevice->GetImmediateContext(&srcCtx);
            if (!srcCtx)
            {
                return REMOTEX_ERR_INTERNAL;
            }

            D3D11_TEXTURE2D_DESC stDesc{};
            stDesc.Width = srcDesc.Width;
            stDesc.Height = srcDesc.Height;
            stDesc.MipLevels = 1;
            stDesc.ArraySize = 1;
            stDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            stDesc.SampleDesc.Count = 1;
            stDesc.Usage = D3D11_USAGE_STAGING;
            stDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

            ComPtr<ID3D11Texture2D> staging;
            HRESULT hr = srcDevice->CreateTexture2D(&stDesc, nullptr, &staging);
            if (FAILED(hr) || !staging)
            {
                return remotex::native::MapHresultToStatus(hr);
            }

            D3D11_BOX box{ 0, 0, 0, srcDesc.Width, srcDesc.Height, 1 };
            srcCtx->CopySubresourceRegion(staging.Get(), 0, 0, 0, 0, srcTexture, 0, &box);

            D3D11_MAPPED_SUBRESOURCE mapped{};
            hr = srcCtx->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped);
            if (FAILED(hr) || !mapped.pData)
            {
                return remotex::native::MapHresultToStatus(hr);
            }

            const DWORD nv12Size = static_cast<DWORD>(_width * _height * 3 / 2);
            ComPtr<IMFMediaBuffer> buffer;
            hr = ::MFCreateMemoryBuffer(nv12Size, &buffer);
            if (FAILED(hr))
            {
                srcCtx->Unmap(staging.Get(), 0);
                return remotex::native::MapHresultToStatus(hr);
            }

            BYTE* raw = nullptr;
            buffer->Lock(&raw, nullptr, nullptr);
            uint8_t* dstY = raw;
            uint8_t* dstUv = raw + (static_cast<size_t>(_width) * _height);
            if (static_cast<int32_t>(srcDesc.Width) == _width && static_cast<int32_t>(srcDesc.Height) == _height)
            {
                remotex::native::ConvertBgraToNv12Cpu(
                    static_cast<const uint8_t*>(mapped.pData),
                    _width,
                    _height,
                    static_cast<int32_t>(mapped.RowPitch),
                    dstY,
                    _width,
                    dstUv,
                    _width);
            }
            else
            {
                const uint8_t* srcBytes = static_cast<const uint8_t*>(mapped.pData);
                const int32_t srcStride = static_cast<int32_t>(mapped.RowPitch);
                const uint32_t srcW = srcDesc.Width;
                const uint32_t srcH = srcDesc.Height;
                for (int32_t y = 0; y < _height; ++y)
                {
                    const uint32_t sy = static_cast<uint32_t>((static_cast<uint64_t>(y) * srcH) / static_cast<uint64_t>(_height));
                    const uint8_t* srcRow = srcBytes + static_cast<size_t>(sy) * srcStride;
                    uint8_t* yRow = dstY + static_cast<size_t>(y) * _width;
                    uint8_t* uvRow = (y & 1) == 0 ? (dstUv + static_cast<size_t>(y / 2) * _width) : nullptr;
                    for (int32_t x = 0; x < _width; ++x)
                    {
                        const uint32_t sx = static_cast<uint32_t>((static_cast<uint64_t>(x) * srcW) / static_cast<uint64_t>(_width));
                        const uint8_t* px = srcRow + static_cast<size_t>(sx) * 4;
                        const int32_t b = px[0], g = px[1], r = px[2];
                        int32_t yy = ((66 * r + 129 * g + 25 * b + 128) >> 8) + 16;
                        yRow[x] = static_cast<uint8_t>(std::clamp(yy, 0, 255));
                        if (uvRow && (x & 1) == 0)
                        {
                            int32_t uu = ((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128;
                            int32_t vv = ((112 * r - 94 * g - 18 * b + 128) >> 8) + 128;
                            uvRow[x] = static_cast<uint8_t>(std::clamp(uu, 0, 255));
                            uvRow[x + 1] = static_cast<uint8_t>(std::clamp(vv, 0, 255));
                        }
                    }
                }
            }
            buffer->Unlock();
            buffer->SetCurrentLength(nv12Size);
            srcCtx->Unmap(staging.Get(), 0);

            ComPtr<IMFSample> sample;
            ::MFCreateSample(&sample);
            sample->AddBuffer(buffer.Get());
            sample->SetSampleTime(timestampHns);
            sample->SetSampleDuration(10'000'000LL / _fps);

            return SubmitAndDrainLocked(sample.Get(), false);
        }

        int32_t UpdateBitrate(int32_t bitrateKbps)
        {
            std::lock_guard<std::mutex> lock(_mutex);
            _bitrateKbps = std::max(100, bitrateKbps);
            if (!_codecApi)
            {
                return REMOTEX_OK;
            }

            VARIANT v{};
            v.vt = VT_UI4;
            v.ulVal = static_cast<ULONG>(_bitrateKbps) * 1000UL;
            HRESULT hr = _codecApi->SetValue(&CODECAPI_AVEncCommonMeanBitRate, &v);
            return SUCCEEDED(hr) ? REMOTEX_OK : remotex::native::MapHresultToStatus(hr);
        }

        int32_t RequestKeyFrame()
        {
            std::lock_guard<std::mutex> lock(_mutex);
            _pendingKeyFrame = true;
            if (!_codecApi)
            {
                return REMOTEX_OK;
            }

            VARIANT v{};
            v.vt = VT_UI4;
            v.ulVal = 1;
            HRESULT hr = _codecApi->SetValue(&CODECAPI_AVEncVideoForceKeyFrame, &v);
            return SUCCEEDED(hr) ? REMOTEX_OK : REMOTEX_OK;
        }

    private:
        bool TryInitializeMft(bool hardware)
        {
            CleanupMftLocked();

            MFT_REGISTER_TYPE_INFO outTypeInfo{ MFMediaType_Video, MFVideoFormat_H264 };
            UINT32 flags = hardware
                ? (MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_ASYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER)
                : (MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER);

            IMFActivate** activates = nullptr;
            UINT32 count = 0;
            HRESULT hr = ::MFTEnumEx(
                MFT_CATEGORY_VIDEO_ENCODER,
                flags,
                nullptr,
                &outTypeInfo,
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
                std::wstring name = hardware ? L"Media Foundation Hardware H.264" : L"Media Foundation Software H.264";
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
                    _eventPump.Attach(new remotex::native::MfAsyncEventPump(_eventGen));
                    if (!_eventPump->Start())
                    {
                        return false;
                    }
                }
                else
                {
                    _isAsync = false;
                }

                UINT32 d3dAware = 0;
                if (hardware && SUCCEEDED(attrs->GetUINT32(MF_SA_D3D11_AWARE, &d3dAware)) && d3dAware != 0)
                {
                    if (EnsureD3D11VideoProcessorLocked())
                    {
                        if (SUCCEEDED(_mft->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(_dxgiManager.Get()))))
                        {
                            _isGpuDirectCapable = (_videoDevice && _videoContext);
                        }
                    }
                }
            }

            if (FAILED(_mft.As(&_codecApi)))
            {
                _codecApi.Reset();
            }

            ConfigureCodecApiLocked();

            if (!SetOutputAndInputTypesLocked())
            {
                return false;
            }

            // Re-apply low-latency / bitrate / B-frame settings after media types are bound (required by software H264 MFT)
            ConfigureCodecApiLocked();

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

            _mft->GetOutputStreamInfo(0, &_outputStreamInfo);
            return true;
        }

        void ConfigureCodecApiLocked()
        {
            if (!_codecApi)
            {
                return;
            }

            VARIANT v{};
            v.vt = VT_BOOL;
            v.boolVal = VARIANT_TRUE;
            _codecApi->SetValue(&CODECAPI_AVLowLatencyMode, &v);

            VARIANT qvs{};
            qvs.vt = VT_UI4;
            qvs.ulVal = 33; // Favor low-latency real-time encoding speed over offline quality
            _codecApi->SetValue(&CODECAPI_AVEncCommonQualityVsSpeed, &qvs);

            VARIANT rc{};
            rc.vt = VT_UI4;
            rc.ulVal = eAVEncCommonRateControlMode_CBR;
            _codecApi->SetValue(&CODECAPI_AVEncCommonRateControlMode, &rc);

            VARIANT br{};
            br.vt = VT_UI4;
            br.ulVal = static_cast<ULONG>(_bitrateKbps) * 1000UL;
            _codecApi->SetValue(&CODECAPI_AVEncCommonMeanBitRate, &br);

            VARIANT bframes{};
            bframes.vt = VT_UI4;
            bframes.ulVal = 0;
            _codecApi->SetValue(&CODECAPI_AVEncMPVDefaultBPictureCount, &bframes);

            VARIANT gop{};
            gop.vt = VT_UI4;
            gop.ulVal = static_cast<ULONG>(std::max(15, _fps)); // Keyframe every ~1s for fast loss recovery
            _codecApi->SetValue(&CODECAPI_AVEncMPVGOPSize, &gop);
        }

        bool SetOutputAndInputTypesLocked()
        {
            ComPtr<IMFMediaType> outType;
            if (FAILED(::MFCreateMediaType(&outType)))
            {
                return false;
            }

            outType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            outType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
            outType->SetUINT32(MF_MT_AVG_BITRATE, static_cast<UINT32>(_bitrateKbps * 1000));
            outType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Base);
            ::MFSetAttributeSize(outType.Get(), MF_MT_FRAME_SIZE, static_cast<UINT32>(_width), static_cast<UINT32>(_height));
            ::MFSetAttributeRatio(outType.Get(), MF_MT_FRAME_RATE, static_cast<UINT32>(_fps), 1);
            ::MFSetAttributeRatio(outType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);

            if (FAILED(_mft->SetOutputType(0, outType.Get(), 0)))
            {
                return false;
            }

            ComPtr<IMFMediaType> inType;
            if (FAILED(::MFCreateMediaType(&inType)))
            {
                return false;
            }

            inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            inType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
            inType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            ::MFSetAttributeSize(inType.Get(), MF_MT_FRAME_SIZE, static_cast<UINT32>(_width), static_cast<UINT32>(_height));
            ::MFSetAttributeRatio(inType.Get(), MF_MT_FRAME_RATE, static_cast<UINT32>(_fps), 1);
            ::MFSetAttributeRatio(inType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);

            return SUCCEEDED(_mft->SetInputType(0, inType.Get(), 0));
        }

        int32_t ReconfigureResolutionLocked(int32_t newWidth, int32_t newHeight)
        {
            _width = newWidth;
            _height = newHeight;
            ResetGpuResourcesLocked();

            // Cleanly re-instantiate MFT for the new resolution so SPS/PPS/IDR and VideoProcessor state reset cleanly
            bool hw = _isHardware;
            if (!TryInitializeMft(hw) && (!hw || !TryInitializeMft(false)))
            {
                return REMOTEX_ERR_INTERNAL;
            }

            _pendingKeyFrame = true;
            return REMOTEX_OK;
        }

        void ResetGpuResourcesLocked()
        {
            _sharedGpuBgra.Reset();
            _openedGpuBgra.Reset();
            _openedKeyedCache.clear();
            _gpuNv12[0].Reset();
            _gpuNv12[1].Reset();
            _reusableGpuSample.Reset();
            _vpEnumerator.Reset();
            _videoProcessor.Reset();
            _vpSrcW = 0;
            _vpSrcH = 0;
        }

        bool EnsureD3D11VideoProcessorLocked()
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

            if (!_videoDevice)
            {
                _d3dDevice.As(&_videoDevice);
                _d3dContext.As(&_videoContext);
            }

            return (_videoDevice && _videoContext);
        }

        struct KeyedMutexGuard
        {
            IDXGIKeyedMutex* mutex = nullptr;
            bool locked = false;
            ~KeyedMutexGuard()
            {
                if (mutex && locked)
                {
                    mutex->ReleaseSync(0);
                }
            }
        };

        struct OpenedKeyedEntry
        {
            ID3D11Texture2D* srcPtr = nullptr;
            ComPtr<ID3D11Texture2D> openedTex;
            ComPtr<IDXGIKeyedMutex> mutex;
        };

        bool TryOpenSharedKeyedTextureLocked(ID3D11Texture2D* srcTexture, ComPtr<ID3D11Texture2D>& outTex, ComPtr<IDXGIKeyedMutex>& outMutex)
        {
            for (const auto& entry : _openedKeyedCache)
            {
                if (entry.srcPtr == srcTexture)
                {
                    outTex = entry.openedTex;
                    outMutex = entry.mutex;
                    return true;
                }
            }

            ComPtr<IDXGIResource> dxgiRes;
            HANDLE sharedHandle = nullptr;
            if (FAILED(srcTexture->QueryInterface(IID_PPV_ARGS(&dxgiRes))) || !dxgiRes ||
                FAILED(dxgiRes->GetSharedHandle(&sharedHandle)) || !sharedHandle)
            {
                return false;
            }

            ComPtr<ID3D11Texture2D> opened;
            if (FAILED(_d3dDevice->OpenSharedResource(sharedHandle, IID_PPV_ARGS(&opened))) || !opened)
            {
                return false;
            }

            ComPtr<IDXGIKeyedMutex> km;
            if (FAILED(opened.As(&km)) || !km)
            {
                return false;
            }

            if (_openedKeyedCache.size() >= 4)
            {
                _openedKeyedCache.erase(_openedKeyedCache.begin());
            }
            _openedKeyedCache.push_back({ srcTexture, opened, km });
            outTex = opened;
            outMutex = km;
            return true;
        }

        bool TryBuildGpuNv12SampleLocked(ID3D11Device* srcDevice, ID3D11Texture2D* srcTexture)
        {
            if (!EnsureD3D11VideoProcessorLocked())
            {
                return false;
            }

            D3D11_TEXTURE2D_DESC srcDesc{};
            srcTexture->GetDesc(&srcDesc);
            const uint32_t srcW = srcDesc.Width;
            const uint32_t srcH = srcDesc.Height;
            if (srcW == 0 || srcH == 0)
            {
                return false;
            }

            ComPtr<ID3D11Texture2D> encoderInputBgra;
            KeyedMutexGuard kmGuard;

            if (srcDevice == _d3dDevice.Get())
            {
                encoderInputBgra = srcTexture;
            }
            else if ((srcDesc.MiscFlags & D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX) != 0)
            {
                ComPtr<ID3D11Texture2D> openedTex;
                ComPtr<IDXGIKeyedMutex> openedKm;
                if (!TryOpenSharedKeyedTextureLocked(srcTexture, openedTex, openedKm))
                {
                    return false;
                }

                if (FAILED(openedKm->AcquireSync(1, 250)))
                {
                    return false;
                }

                kmGuard.mutex = openedKm.Get();
                kmGuard.locked = true;
                encoderInputBgra = openedTex;
            }
            else
            {
                if (!_sharedGpuBgra || _sharedSrcDevice != srcDevice || _vpSrcW != static_cast<int32_t>(srcW) || _vpSrcH != static_cast<int32_t>(srcH))
                {
                    _sharedGpuBgra.Reset();
                    _openedGpuBgra.Reset();
                    _sharedSrcDevice = srcDevice;

                    D3D11_TEXTURE2D_DESC desc{};
                    desc.Width = srcW;
                    desc.Height = srcH;
                    desc.MipLevels = 1;
                    desc.ArraySize = 1;
                    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                    desc.SampleDesc.Count = 1;
                    desc.Usage = D3D11_USAGE_DEFAULT;
                    desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
                    desc.MiscFlags = D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;

                    if (FAILED(srcDevice->CreateTexture2D(&desc, nullptr, &_sharedGpuBgra)))
                    {
                        return false;
                    }

                    ComPtr<IDXGIResource> dxgiRes;
                    HANDLE sharedHandle = nullptr;
                    if (FAILED(_sharedGpuBgra.As(&dxgiRes)) || FAILED(dxgiRes->GetSharedHandle(&sharedHandle)) || !sharedHandle)
                    {
                        _sharedGpuBgra.Reset();
                        return false;
                    }

                    if (FAILED(_d3dDevice->OpenSharedResource(sharedHandle, IID_PPV_ARGS(&_openedGpuBgra))))
                    {
                        _sharedGpuBgra.Reset();
                        return false;
                    }
                }

                ComPtr<IDXGIKeyedMutex> srcKm;
                ComPtr<IDXGIKeyedMutex> dstKm;
                if (FAILED(_sharedGpuBgra.As(&srcKm)) || FAILED(_openedGpuBgra.As(&dstKm)))
                {
                    return false;
                }

                ComPtr<ID3D11DeviceContext> srcCtx;
                srcDevice->GetImmediateContext(&srcCtx);
                if (!srcCtx)
                {
                    return false;
                }

                if (FAILED(srcKm->AcquireSync(0, 250)))
                {
                    return false;
                }
                D3D11_BOX box{ 0, 0, 0, srcW, srcH, 1 };
                srcCtx->CopySubresourceRegion(_sharedGpuBgra.Get(), 0, 0, 0, 0, srcTexture, 0, &box);
                srcCtx->Flush();
                srcKm->ReleaseSync(1);

                if (FAILED(dstKm->AcquireSync(1, 250)))
                {
                    return false;
                }
                kmGuard.mutex = dstKm.Get();
                kmGuard.locked = true;
                encoderInputBgra = _openedGpuBgra;
            }

            if (!_videoProcessor || !_gpuNv12[0] || !_gpuNv12[1] ||
                _vpSrcW != static_cast<int32_t>(srcW) || _vpSrcH != static_cast<int32_t>(srcH))
            {
                _vpEnumerator.Reset();
                _videoProcessor.Reset();
                _gpuNv12[0].Reset();
                _gpuNv12[1].Reset();

                D3D11_VIDEO_PROCESSOR_CONTENT_DESC contentDesc{};
                contentDesc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
                contentDesc.InputWidth = srcW;
                contentDesc.InputHeight = srcH;
                contentDesc.OutputWidth = static_cast<UINT>(_width);
                contentDesc.OutputHeight = static_cast<UINT>(_height);
                contentDesc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;

                if (FAILED(_videoDevice->CreateVideoProcessorEnumerator(&contentDesc, &_vpEnumerator)) ||
                    FAILED(_videoDevice->CreateVideoProcessor(_vpEnumerator.Get(), 0, &_videoProcessor)))
                {
                    return false;
                }

                D3D11_TEXTURE2D_DESC nv12Desc{};
                nv12Desc.Width = static_cast<UINT>(_width);
                nv12Desc.Height = static_cast<UINT>(_height);
                nv12Desc.MipLevels = 1;
                nv12Desc.ArraySize = 1;
                nv12Desc.Format = DXGI_FORMAT_NV12;
                nv12Desc.SampleDesc.Count = 1;
                nv12Desc.Usage = D3D11_USAGE_DEFAULT;
                nv12Desc.BindFlags = D3D11_BIND_RENDER_TARGET;

                for (int i = 0; i < 2; ++i)
                {
                    if (FAILED(_d3dDevice->CreateTexture2D(&nv12Desc, nullptr, &_gpuNv12[i])))
                    {
                        return false;
                    }
                }

                _vpSrcW = static_cast<int32_t>(srcW);
                _vpSrcH = static_cast<int32_t>(srcH);
            }

            const int nv12Idx = _nv12Slot;
            _nv12Slot = (_nv12Slot + 1) & 1;

            ComPtr<ID3D11VideoProcessorInputView> inView;
            D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC inViewDesc{};
            inViewDesc.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
            inViewDesc.Texture2D.MipSlice = 0;
            if (FAILED(_videoDevice->CreateVideoProcessorInputView(encoderInputBgra.Get(), _vpEnumerator.Get(), &inViewDesc, &inView)))
            {
                return false;
            }

            ComPtr<ID3D11VideoProcessorOutputView> outView;
            D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC outViewDesc{};
            outViewDesc.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
            outViewDesc.Texture2D.MipSlice = 0;
            if (FAILED(_videoDevice->CreateVideoProcessorOutputView(_gpuNv12[nv12Idx].Get(), _vpEnumerator.Get(), &outViewDesc, &outView)))
            {
                return false;
            }

            RECT srcRect{ 0, 0, static_cast<LONG>(srcW), static_cast<LONG>(srcH) };
            RECT dstRect{ 0, 0, static_cast<LONG>(_width), static_cast<LONG>(_height) };
            _videoContext->VideoProcessorSetStreamSourceRect(_videoProcessor.Get(), 0, TRUE, &srcRect);
            _videoContext->VideoProcessorSetStreamDestRect(_videoProcessor.Get(), 0, TRUE, &dstRect);
            _videoContext->VideoProcessorSetOutputTargetRect(_videoProcessor.Get(), TRUE, &dstRect);

            D3D11_VIDEO_PROCESSOR_STREAM stream{};
            stream.Enable = TRUE;
            stream.pInputSurface = inView.Get();

            HRESULT vpHr = _videoContext->VideoProcessorBlt(_videoProcessor.Get(), outView.Get(), 0, 1, &stream);
            _d3dContext->Flush();
            if (FAILED(vpHr))
            {
                return false;
            }

            ComPtr<IMFMediaBuffer> dxgiBuf;
            if (FAILED(::MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), _gpuNv12[nv12Idx].Get(), 0, FALSE, &dxgiBuf)))
            {
                return false;
            }

            ComPtr<IMF2DBuffer> buf2d;
            if (SUCCEEDED(dxgiBuf.As(&buf2d)) && buf2d)
            {
                DWORD maxLen = 0;
                if (SUCCEEDED(buf2d->GetContiguousLength(&maxLen)))
                {
                    dxgiBuf->SetCurrentLength(maxLen);
                }
            }

            _reusableGpuSample.Reset();
            if (FAILED(::MFCreateSample(&_reusableGpuSample)))
            {
                return false;
            }

            _reusableGpuSample->AddBuffer(dxgiBuf.Get());
            return true;
        }

        int32_t SubmitAndDrainLocked(IMFSample* inputSample, bool usedGpuDirectPath)
        {
            if (_pendingKeyFrame && _codecApi)
            {
                VARIANT v{};
                v.vt = VT_UI4;
                v.ulVal = 1;
                _codecApi->SetValue(&CODECAPI_AVEncVideoForceKeyFrame, &v);
                _pendingKeyFrame = false;
            }

            if (_isAsync && _eventPump)
            {
                DrainAsyncEventsLocked(usedGpuDirectPath);
                if (_pendingNeedInput == 0)
                {
                    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(16);
                    while (_pendingNeedInput == 0 && std::chrono::steady_clock::now() < deadline)
                    {
                        if (!_eventPump->Wait(8))
                        {
                            DrainAsyncEventsLocked(usedGpuDirectPath);
                            break;
                        }
                        DrainAsyncEventsLocked(usedGpuDirectPath);
                    }
                }

                if (_pendingNeedInput > 0)
                {
                    --_pendingNeedInput;
                }
            }

            HRESULT hr = _mft->ProcessInput(0, inputSample, 0);
            if (FAILED(hr))
            {
                if (hr == MF_E_NOTACCEPTING)
                {
                    DrainAsyncOrSyncOutputLocked(usedGpuDirectPath);
                    hr = _mft->ProcessInput(0, inputSample, 0);
                }

                if (FAILED(hr))
                {
                    return remotex::native::MapHresultToStatus(hr);
                }
            }

            if (_isAsync && _eventPump)
            {
                bool gotOutput = DrainAsyncEventsLocked(usedGpuDirectPath);
                if (!gotOutput)
                {
                    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(10);
                    while (!gotOutput && _pendingNeedInput == 0 && std::chrono::steady_clock::now() < deadline)
                    {
                        _eventPump->Wait(5);
                        gotOutput = DrainAsyncEventsLocked(usedGpuDirectPath);
                    }
                }
            }
            else
            {
                DrainSyncOutputLocked(usedGpuDirectPath);
            }

            return REMOTEX_OK;
        }

        bool DrainAsyncEventsLocked(bool usedGpuDirectPath)
        {
            if (!_eventPump)
            {
                return false;
            }

            bool gotOutput = false;
            ComPtr<IMFMediaEvent> ev;
            while (_eventPump->TryPop(ev))
            {
                MediaEventType type = MEUnknown;
                ev->GetType(&type);
                if (type == METransformNeedInput)
                {
                    ++_pendingNeedInput;
                }
                else if (type == METransformHaveOutput)
                {
                    DrainSingleOutputLocked(usedGpuDirectPath);
                    gotOutput = true;
                }
            }
            return gotOutput;
        }

        void DrainAsyncOrSyncOutputLocked(bool usedGpuDirectPath)
        {
            if (_isAsync)
            {
                DrainAsyncEventsLocked(usedGpuDirectPath);
            }
            else
            {
                DrainSyncOutputLocked(usedGpuDirectPath);
            }
        }

        void DrainSyncOutputLocked(bool usedGpuDirectPath)
        {
            for (;;)
            {
                if (!DrainSingleOutputLocked(usedGpuDirectPath))
                {
                    break;
                }
            }
        }

        bool DrainSingleOutputLocked(bool usedGpuDirectPath)
        {
            MFT_OUTPUT_DATA_BUFFER outData{};
            ComPtr<IMFSample> allocatedSample;

            if ((_outputStreamInfo.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) == 0)
            {
                if (FAILED(::MFCreateSample(&allocatedSample)))
                {
                    return false;
                }
                ComPtr<IMFMediaBuffer> outBuf;
                DWORD minBytes = std::max<DWORD>(_outputStreamInfo.cbSize, static_cast<DWORD>(_width * _height));
                if (FAILED(::MFCreateMemoryBuffer(minBytes, &outBuf)))
                {
                    return false;
                }
                allocatedSample->AddBuffer(outBuf.Get());
                outData.pSample = allocatedSample.Get();
            }

            DWORD status = 0;
            HRESULT hr = _mft->ProcessOutput(0, 1, &outData, &status);

            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
            {
                return false;
            }

            if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
            {
                ComPtr<IMFMediaType> newType;
                if (SUCCEEDED(_mft->GetOutputAvailableType(0, 0, &newType)) && newType)
                {
                    _mft->SetOutputType(0, newType.Get(), 0);
                }
                return true;
            }

            if (FAILED(hr))
            {
                return false;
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
                return false;
            }

            ComPtr<IMFMediaBuffer> contiguous;
            if (SUCCEEDED(outSample->ConvertToContiguousBuffer(&contiguous)) && contiguous)
            {
                BYTE* data = nullptr;
                DWORD len = 0;
                if (SUCCEEDED(contiguous->Lock(&data, nullptr, &len)) && data && len > 0)
                {
                    LONGLONG sampleTime = 0;
                    outSample->GetSampleTime(&sampleTime);

                    UINT32 cleanPoint = 0;
                    bool isKey = (SUCCEEDED(outSample->GetUINT32(MFSampleExtension_CleanPoint, &cleanPoint)) && cleanPoint != 0)
                                 || remotex::native::ContainsH264IdrOrSps(data, static_cast<int32_t>(len));

                    if (_onPacket)
                    {
                        _onPacket(
                            _userContext,
                            data,
                            static_cast<int32_t>(len),
                            sampleTime,
                            isKey ? 1 : 0,
                            _isHardware ? 1 : 0,
                            usedGpuDirectPath ? 1 : 0);
                    }

                    contiguous->Unlock();
                }
            }

            return true;
        }

        void CleanupMftLocked()
        {
            if (_eventPump)
            {
                _eventPump->Stop();
                _eventPump.Reset();
            }

            if (_mft)
            {
                _mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
                _mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
            }

            _codecApi.Reset();
            _eventGen.Reset();
            _mft.Reset();
            _pendingNeedInput = 0;
            _isAsync = false;
            _isGpuDirectCapable = false;
        }

        void Shutdown()
        {
            std::lock_guard<std::mutex> lock(_mutex);
            CleanupMftLocked();
            ResetGpuResourcesLocked();
            _videoContext.Reset();
            _videoDevice.Reset();
            _dxgiManager.Reset();
            _d3dContext.Reset();
            _d3dDevice.Reset();

            if (_mfStarted)
            {
                ::MFShutdown();
                _mfStarted = false;
            }
        }

        int32_t _width;
        int32_t _height;
        int32_t _fps;
        int32_t _bitrateKbps;
        bool _preferHardware;
        RemoteXEncodedPacketCallback _onPacket;
        void* _userContext;

        std::mutex _mutex;
        bool _mfStarted = false;
        bool _isHardware = false;
        bool _isAsync = false;
        bool _isGpuDirectCapable = false;
        bool _pendingKeyFrame = true;
        int32_t _pendingNeedInput = 0;
        std::wstring _adapterName;
        MFT_OUTPUT_STREAM_INFO _outputStreamInfo{};

        ComPtr<IMFTransform> _mft;
        ComPtr<IMFMediaEventGenerator> _eventGen;
        ComPtr<remotex::native::MfAsyncEventPump> _eventPump;
        ComPtr<ICodecAPI> _codecApi;

        ComPtr<ID3D11Device> _d3dDevice;
        ComPtr<ID3D11DeviceContext> _d3dContext;
        ComPtr<IMFDXGIDeviceManager> _dxgiManager;
        UINT _dxgiResetToken = 0;
        ComPtr<ID3D11VideoDevice> _videoDevice;
        ComPtr<ID3D11VideoContext> _videoContext;
        ComPtr<ID3D11VideoProcessorEnumerator> _vpEnumerator;
        ComPtr<ID3D11VideoProcessor> _videoProcessor;
        int32_t _vpSrcW = 0;
        int32_t _vpSrcH = 0;

        ID3D11Device* _sharedSrcDevice = nullptr;
        ComPtr<ID3D11Texture2D> _sharedGpuBgra;
        ComPtr<ID3D11Texture2D> _openedGpuBgra;
        std::vector<OpenedKeyedEntry> _openedKeyedCache;
        ComPtr<ID3D11Texture2D> _gpuNv12[2];
        int32_t _nv12Slot = 0;
        ComPtr<IMFSample> _reusableGpuSample;
    };
}

namespace remotex::native
{
    class IMfEncoderInstance
    {
    public:
        virtual ~IMfEncoderInstance() = default;
        virtual bool IsHardware() const noexcept = 0;
        virtual bool IsGpuDirectCapable() const noexcept = 0;
        virtual const std::wstring& AdapterName() const noexcept = 0;
        virtual int32_t EncodeBgra(const uint8_t* bgraData, int32_t width, int32_t height, int32_t stride, int64_t timestampHns) = 0;
        virtual int32_t EncodeGpu(ID3D11Device* srcDevice, ID3D11Texture2D* srcTexture, int32_t width, int32_t height, int64_t timestampHns) = 0;
        virtual int32_t UpdateBitrate(int32_t bitrateKbps) = 0;
        virtual int32_t RequestKeyFrame() = 0;
    };

    class MfEncoderWrapper final : public IMfEncoderInstance
    {
    public:
        explicit MfEncoderWrapper(MfH264Encoder* inner) : _inner(inner) {}
        ~MfEncoderWrapper() override { delete _inner; }
        bool IsHardware() const noexcept override { return _inner->IsHardware(); }
        bool IsGpuDirectCapable() const noexcept override { return _inner->IsGpuDirectCapable(); }
        const std::wstring& AdapterName() const noexcept override { return _inner->AdapterName(); }
        int32_t EncodeBgra(const uint8_t* d, int32_t w, int32_t h, int32_t s, int64_t ts) override { return _inner->EncodeBgraCpu(d, w, h, s, ts); }
        int32_t EncodeGpu(ID3D11Device* dev, ID3D11Texture2D* tex, int32_t w, int32_t h, int64_t ts) override { return _inner->EncodeGpuD3D11(dev, tex, w, h, ts); }
        int32_t UpdateBitrate(int32_t kbps) override { return _inner->UpdateBitrate(kbps); }
        int32_t RequestKeyFrame() override { return _inner->RequestKeyFrame(); }
    private:
        MfH264Encoder* _inner;
    };

    int32_t CreateMfH264Encoder(
        int32_t width,
        int32_t height,
        int32_t fps,
        int32_t bitrateKbps,
        bool preferHardware,
        RemoteXEncodedPacketCallback onPacket,
        void* userContext,
        void** outHandle,
        bool* outIsHardware,
        bool* outIsGpuDirect,
        std::wstring* outAdapterName)
    {
        auto* enc = new (std::nothrow) MfH264Encoder(width, height, fps, bitrateKbps, preferHardware, onPacket, userContext);
        if (!enc)
        {
            SetLastErrorMessage(L"Out of memory allocating MfH264Encoder.");
            return REMOTEX_ERR_INTERNAL;
        }

        int32_t st = enc->Initialize();
        if (st != REMOTEX_OK)
        {
            delete enc;
            return st;
        }

        auto* wrapper = new (std::nothrow) MfEncoderWrapper(enc);
        if (!wrapper)
        {
            delete enc;
            return REMOTEX_ERR_INTERNAL;
        }

        *outHandle = wrapper;
        if (outIsHardware) *outIsHardware = wrapper->IsHardware();
        if (outIsGpuDirect) *outIsGpuDirect = wrapper->IsGpuDirectCapable();
        if (outAdapterName) *outAdapterName = wrapper->AdapterName();
        return REMOTEX_OK;
    }
}
