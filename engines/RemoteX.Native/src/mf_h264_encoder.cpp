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
            int64_t timestampHns,
            bool keepConfiguredSize)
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
            if (!keepConfiguredSize && (alignedW != _width || alignedH != _height))
            {
                int32_t reinit = ReconfigureResolutionLocked(alignedW, alignedH);
                if (reinit != REMOTEX_OK)
                {
                    return reinit;
                }
            }

            const DWORD nv12Size = static_cast<DWORD>(_width * _height * 3 / 2);
            ComPtr<IMFMediaBuffer> buffer = AcquireReusableCpuNv12BufferLocked(nv12Size);
            if (!buffer)
            {
                return REMOTEX_ERR_INTERNAL;
            }

            BYTE* raw = nullptr;
            HRESULT hr = buffer->Lock(&raw, nullptr, nullptr);
            if (FAILED(hr) || !raw)
            {
                return remotex::native::MapHresultToStatus(hr);
            }

            uint8_t* yPlane = raw;
            uint8_t* uvPlane = raw + (static_cast<size_t>(_width) * _height);
            if (keepConfiguredSize)
            {
                remotex::native::ConvertBgraToNv12DownscaledBilinearCpu(
                    bgraData, width, height, stride, yPlane, _width, _height, _width, uvPlane, _width);
            }
            else
            {
                remotex::native::ConvertBgraToNv12Cpu(
                    bgraData, _width, _height, stride, yPlane, _width, uvPlane, _width);
            }

            buffer->Unlock();
            buffer->SetCurrentLength(nv12Size);

            if (!_reusableCpuSample)
            {
                hr = ::MFCreateSample(&_reusableCpuSample);
                if (FAILED(hr) || !_reusableCpuSample)
                {
                    return remotex::native::MapHresultToStatus(hr);
                }
            }
            else
            {
                _reusableCpuSample->RemoveAllBuffers();
            }

            _reusableCpuSample->AddBuffer(buffer.Get());
            _reusableCpuSample->SetSampleTime(timestampHns);
            _reusableCpuSample->SetSampleDuration(10'000'000LL / _fps);

            return SubmitAndDrainLocked(_reusableCpuSample.Get(), false);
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
                if (srcKm->AcquireSync(1, kGpuMutexWaitMs) != S_OK)
                {
                    return REMOTEX_OK;
                }
                kmGuard.mutex = srcKm.Get();
                kmGuard.locked = true;
                kmGuard.releaseKey = 1;
            }

            ComPtr<ID3D11DeviceContext> srcCtx;
            srcDevice->GetImmediateContext(&srcCtx);
            if (!srcCtx)
            {
                return REMOTEX_ERR_INTERNAL;
            }

            if (!_fallbackStaging || _fallbackStagingDev != srcDevice ||
                _fallbackStagingW != srcDesc.Width || _fallbackStagingH != srcDesc.Height)
            {
                _fallbackStaging.Reset();
                D3D11_TEXTURE2D_DESC stDesc{};
                stDesc.Width = srcDesc.Width;
                stDesc.Height = srcDesc.Height;
                stDesc.MipLevels = 1;
                stDesc.ArraySize = 1;
                stDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                stDesc.SampleDesc.Count = 1;
                stDesc.Usage = D3D11_USAGE_STAGING;
                stDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

                HRESULT stHr = srcDevice->CreateTexture2D(&stDesc, nullptr, &_fallbackStaging);
                if (FAILED(stHr) || !_fallbackStaging)
                {
                    return remotex::native::MapHresultToStatus(stHr);
                }
                _fallbackStagingDev = srcDevice;
                _fallbackStagingW = srcDesc.Width;
                _fallbackStagingH = srcDesc.Height;
            }

            D3D11_BOX box{ 0, 0, 0, srcDesc.Width, srcDesc.Height, 1 };
            srcCtx->CopySubresourceRegion(_fallbackStaging.Get(), 0, 0, 0, 0, srcTexture, 0, &box);

            D3D11_MAPPED_SUBRESOURCE mapped{};
            HRESULT hr = srcCtx->Map(_fallbackStaging.Get(), 0, D3D11_MAP_READ, 0, &mapped);
            if (FAILED(hr) || !mapped.pData)
            {
                return remotex::native::MapHresultToStatus(hr);
            }

            const DWORD nv12Size = static_cast<DWORD>(_width * _height * 3 / 2);
            ComPtr<IMFMediaBuffer> buffer = AcquireReusableCpuNv12BufferLocked(nv12Size);
            if (!buffer)
            {
                srcCtx->Unmap(_fallbackStaging.Get(), 0);
                return REMOTEX_ERR_INTERNAL;
            }

            BYTE* raw = nullptr;
            buffer->Lock(&raw, nullptr, nullptr);
            uint8_t* dstY = raw;
            uint8_t* dstUv = raw + (static_cast<size_t>(_width) * _height);
            remotex::native::ConvertBgraToNv12DownscaledBilinearCpu(
                static_cast<const uint8_t*>(mapped.pData),
                static_cast<int32_t>(srcDesc.Width),
                static_cast<int32_t>(srcDesc.Height),
                static_cast<int32_t>(mapped.RowPitch),
                dstY,
                _width,
                _height,
                _width,
                dstUv,
                _width);
            buffer->Unlock();
            buffer->SetCurrentLength(nv12Size);
            srcCtx->Unmap(_fallbackStaging.Get(), 0);

            if (!_reusableCpuSample)
            {
                ::MFCreateSample(&_reusableCpuSample);
            }
            else
            {
                _reusableCpuSample->RemoveAllBuffers();
            }
            _reusableCpuSample->AddBuffer(buffer.Get());
            _reusableCpuSample->SetSampleTime(timestampHns);
            _reusableCpuSample->SetSampleDuration(10'000'000LL / _fps);

            return SubmitAndDrainLocked(_reusableCpuSample.Get(), false);
        }

        void ApplyBitrateAttributesLocked(int32_t kbps)
        {
            if (!_codecApi)
            {
                return;
            }

            VARIANT br{};
            br.vt = VT_UI4;
            br.ulVal = static_cast<ULONG>(kbps) * 1000UL;
            _codecApi->SetValue(&CODECAPI_AVEncCommonMeanBitRate, &br);

            VARIANT maxBr{};
            maxBr.vt = VT_UI4;
            maxBr.ulVal = kbps <= 1000
                ? static_cast<ULONG>(kbps) * 1150UL
                : static_cast<ULONG>(kbps) * 1750UL;
            _codecApi->SetValue(&CODECAPI_AVEncCommonMaxBitRate, &maxBr);

            VARIANT vbv{};
            vbv.vt = VT_UI4;
            vbv.ulVal = kbps <= 1000
                ? std::max<ULONG>(32768UL, static_cast<ULONG>(kbps) * 55UL)
                : static_cast<ULONG>(kbps) * 100UL; // ~440ms VBV <=1Mbps bounds standby IDR bursts; ~800ms above keeps high-res UI text sharp
            _codecApi->SetValue(&CODECAPI_AVEncCommonBufferSize, &vbv);
        }

        int32_t UpdateBitrate(int32_t bitrateKbps)
        {
            std::lock_guard<std::mutex> lock(_mutex);
            const int32_t requestedKbps = std::max(100, bitrateKbps);
            if (!_codecApi)
            {
                return REMOTEX_ERR_UNSUPPORTED;
            }
            if (requestedKbps == _lastAppliedBitrateKbps)
            {
                return REMOTEX_OK;
            }

            VARIANT v{};
            v.vt = VT_UI4;
            v.ulVal = static_cast<ULONG>(requestedKbps) * 1000UL;
            HRESULT hr = _codecApi->SetValue(&CODECAPI_AVEncCommonMeanBitRate, &v);
            if (FAILED(hr))
            {
                return remotex::native::MapHresultToStatus(hr);
            }

            ApplyBitrateAttributesLocked(requestedKbps);

            _bitrateKbps = requestedKbps;
            _lastAppliedBitrateKbps = requestedKbps;
            return REMOTEX_OK;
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

            std::vector<std::pair<int, UINT32>> order;
            order.reserve(count);
            for (UINT32 i = 0; i < count; ++i)
            {
                wchar_t* fn = nullptr;
                UINT32 fnLen = 0;
                std::wstring nm;
                if (SUCCEEDED(activates[i]->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &fn, &fnLen)) && fn)
                {
                    nm = fn;
                    ::CoTaskMemFree(fn);
                }
                int score = hardware ? remotex::native::ScoreHardwareMftName(nm) : 10;
                order.emplace_back(score, i);
            }

            if (hardware && order.size() > 1)
            {
                std::stable_sort(order.begin(), order.end(), [](const auto& a, const auto& b) {
                    return a.first > b.first;
                });
            }

            bool initialized = false;
            for (const auto& [score, idx] : order)
            {
                if (initialized)
                {
                    break;
                }

                ComPtr<IMFTransform> candidate;
                if (FAILED(activates[idx]->ActivateObject(IID_PPV_ARGS(&candidate))) || !candidate)
                {
                    continue;
                }

                wchar_t* friendlyName = nullptr;
                UINT32 nameLen = 0;
                std::wstring name = hardware ? L"Media Foundation Hardware H.264" : L"Media Foundation Software H.264";
                if (SUCCEEDED(activates[idx]->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &friendlyName, &nameLen)) && friendlyName)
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

                attrs->SetUINT32(MF_LOW_LATENCY, TRUE);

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
            qvs.ulVal = _bitrateKbps <= 1000 ? 33 : 75; // Keep low-bitrate standby recovery IDRs compact while sharpening >=1Mbps UI text
            _codecApi->SetValue(&CODECAPI_AVEncCommonQualityVsSpeed, &qvs);

            VARIANT cabac{};
            cabac.vt = VT_BOOL;
            cabac.boolVal = _bitrateKbps <= 1000 ? VARIANT_FALSE : VARIANT_TRUE;
            _codecApi->SetValue(&CODECAPI_AVEncH264CABACEnable, &cabac);

            VARIANT workers{};
            workers.vt = VT_UI4;
            workers.ulVal = 4; // Multi-thread software H.264 MFT cleanly on multi-core laptops
            _codecApi->SetValue(&CODECAPI_AVEncNumWorkerThreads, &workers);

            VARIANT rc{};
            rc.vt = VT_UI4;
            rc.ulVal = _bitrateKbps <= 1000
                ? eAVEncCommonRateControlMode_CBR
                : eAVEncCommonRateControlMode_PeakConstrainedVBR;
            if (FAILED(_codecApi->SetValue(&CODECAPI_AVEncCommonRateControlMode, &rc)))
            {
                rc.ulVal = eAVEncCommonRateControlMode_CBR;
                _codecApi->SetValue(&CODECAPI_AVEncCommonRateControlMode, &rc);
            }

            ApplyBitrateAttributesLocked(_bitrateKbps);

            VARIANT bframes{};
            bframes.vt = VT_UI4;
            bframes.ulVal = 0;
            _codecApi->SetValue(&CODECAPI_AVEncMPVDefaultBPictureCount, &bframes);

            VARIANT maxRefs{};
            maxRefs.vt = VT_UI4;
            maxRefs.ulVal = 1;
            _codecApi->SetValue(&CODECAPI_AVEncVideoMaxNumRefFrame, &maxRefs);

            VARIANT gop{};
            gop.vt = VT_UI4;
            gop.ulVal = static_cast<ULONG>(std::clamp(_fps * 5, 90, 300)); // ~5s GOP prevents unrequested IDR spikes on slow links
            _codecApi->SetValue(&CODECAPI_AVEncMPVGOPSize, &gop);
            _lastAppliedBitrateKbps = _bitrateKbps;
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
            outType->SetUINT32(MF_MT_MPEG2_PROFILE, _bitrateKbps <= 1000 ? eAVEncH264VProfile_Main : eAVEncH264VProfile_High);
            ::MFSetAttributeSize(outType.Get(), MF_MT_FRAME_SIZE, static_cast<UINT32>(_width), static_cast<UINT32>(_height));
            ::MFSetAttributeRatio(outType.Get(), MF_MT_FRAME_RATE, static_cast<UINT32>(_fps), 1);
            ::MFSetAttributeRatio(outType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);

            if (FAILED(_mft->SetOutputType(0, outType.Get(), 0)))
            {
                outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Main);
                if (FAILED(_mft->SetOutputType(0, outType.Get(), 0)))
                {
                    return false;
                }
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
            _gpuOutViews[0].Reset();
            _gpuOutViews[1].Reset();
            _fallbackStaging.Reset();
            _fallbackStagingDev = nullptr;
            _fallbackStagingW = 0;
            _fallbackStagingH = 0;
            _reusableCpuNv12Buffer.Reset();
            _reusableCpuNv12Size = 0;
            _reusableCpuSample.Reset();
            _reusableOutSample.Reset();
            _reusableOutBuffer.Reset();
            _reusableOutSize = 0;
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

        static constexpr DWORD kGpuMutexWaitMs = 5;

        struct KeyedMutexGuard
        {
            IDXGIKeyedMutex* mutex = nullptr;
            bool locked = false;
            UINT64 releaseKey = 0;
            ~KeyedMutexGuard()
            {
                if (mutex && locked)
                {
                    mutex->ReleaseSync(releaseKey);
                }
            }
        };

        struct OpenedKeyedEntry
        {
            ComPtr<ID3D11Texture2D> source;
            ComPtr<ID3D11Texture2D> openedTex;
            ComPtr<IDXGIKeyedMutex> mutex;
        };

        bool TryOpenSharedKeyedTextureLocked(ID3D11Texture2D* srcTexture, ComPtr<ID3D11Texture2D>& outTex, ComPtr<IDXGIKeyedMutex>& outMutex)
        {
            for (const auto& entry : _openedKeyedCache)
            {
                if (entry.source.Get() == srcTexture)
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

                if (openedKm->AcquireSync(1, kGpuMutexWaitMs) != S_OK)
                {
                    return false;
                }

                kmGuard.mutex = openedKm.Get();
                kmGuard.locked = true;
                // Only the captured-frame owner returns this ring slot to the producer.
                kmGuard.releaseKey = 1;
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

                if (srcKm->AcquireSync(0, kGpuMutexWaitMs) != S_OK)
                {
                    return false;
                }
                D3D11_BOX box{ 0, 0, 0, srcW, srcH, 1 };
                srcCtx->CopySubresourceRegion(_sharedGpuBgra.Get(), 0, 0, 0, 0, srcTexture, 0, &box);
                srcCtx->Flush();
                if (FAILED(srcKm->ReleaseSync(1)))
                {
                    _sharedGpuBgra.Reset();
                    _openedGpuBgra.Reset();
                    return false;
                }

                if (dstKm->AcquireSync(1, kGpuMutexWaitMs) != S_OK)
                {
                    _sharedGpuBgra.Reset();
                    _openedGpuBgra.Reset();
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
                _gpuOutViews[0].Reset();
                _gpuOutViews[1].Reset();

                D3D11_VIDEO_PROCESSOR_CONTENT_DESC contentDesc{};
                contentDesc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
                contentDesc.InputWidth = srcW;
                contentDesc.InputHeight = srcH;
                contentDesc.OutputWidth = static_cast<UINT>(_width);
                contentDesc.OutputHeight = static_cast<UINT>(_height);
                contentDesc.Usage = D3D11_VIDEO_USAGE_OPTIMAL_QUALITY;

                if (FAILED(_videoDevice->CreateVideoProcessorEnumerator(&contentDesc, &_vpEnumerator)) ||
                    FAILED(_videoDevice->CreateVideoProcessor(_vpEnumerator.Get(), 0, &_videoProcessor)))
                {
                    return false;
                }

                // Disable driver auto-denoising/sharpening heuristics to preserve thin desktop font stems cleanly
                _videoContext->VideoProcessorSetStreamAutoProcessingMode(_videoProcessor.Get(), 0, FALSE);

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
                    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC outViewDesc{};
                    outViewDesc.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
                    outViewDesc.Texture2D.MipSlice = 0;
                    if (FAILED(_videoDevice->CreateVideoProcessorOutputView(_gpuNv12[i].Get(), _vpEnumerator.Get(), &outViewDesc, &_gpuOutViews[i])))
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

            ID3D11VideoProcessorOutputView* outViewPtr = _gpuOutViews[nv12Idx].Get();
            if (!outViewPtr)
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

            HRESULT vpHr = _videoContext->VideoProcessorBlt(_videoProcessor.Get(), outViewPtr, 0, 1, &stream);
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
            const int32_t gopFrames = std::clamp(_fps * 5, 90, 300);
            if (_framesSinceKeyFrame >= gopFrames)
            {
                _pendingKeyFrame = true;
            }

            if (_pendingKeyFrame && _codecApi)
            {
                VARIANT v{};
                v.vt = VT_UI4;
                v.ulVal = 1;
                _codecApi->SetValue(&CODECAPI_AVEncVideoForceKeyFrame, &v);
                _pendingKeyFrame = false;
                _framesSinceKeyFrame = 0;
            }
            else
            {
                ++_framesSinceKeyFrame;
            }

            if (_isAsync && _eventPump)
            {
                DrainAsyncEventsLocked(usedGpuDirectPath);
                if (_pendingNeedInput == 0)
                {
                    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(6);
                    while (_pendingNeedInput == 0 && std::chrono::steady_clock::now() < deadline)
                    {
                        if (!_eventPump->Wait(3))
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

                if (hr == MF_E_NOTACCEPTING)
                {
                    // Encoder queue full backpressure: drop input cleanly without blocking capture/render
                    return REMOTEX_OK;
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
                    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(4);
                    while (!gotOutput && std::chrono::steady_clock::now() < deadline)
                    {
                        if (!_eventPump->Wait(2))
                        {
                            gotOutput = DrainAsyncEventsLocked(usedGpuDirectPath);
                            break;
                        }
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

        ComPtr<IMFMediaBuffer> AcquireReusableCpuNv12BufferLocked(DWORD requiredBytes)
        {
            if (!_reusableCpuNv12Buffer || _reusableCpuNv12Size < requiredBytes)
            {
                _reusableCpuNv12Buffer.Reset();
                _reusableCpuNv12Size = 0;
                if (FAILED(::MFCreateMemoryBuffer(requiredBytes, &_reusableCpuNv12Buffer)) || !_reusableCpuNv12Buffer)
                {
                    return nullptr;
                }
                _reusableCpuNv12Size = requiredBytes;
            }
            return _reusableCpuNv12Buffer;
        }

        bool DrainSingleOutputLocked(bool usedGpuDirectPath)
        {
            MFT_OUTPUT_DATA_BUFFER outData{};

            if ((_outputStreamInfo.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) == 0)
            {
                DWORD minBytes = std::max<DWORD>(_outputStreamInfo.cbSize, static_cast<DWORD>(_width * _height));
                if (!_reusableOutSample || !_reusableOutBuffer || _reusableOutSize < minBytes)
                {
                    _reusableOutSample.Reset();
                    _reusableOutBuffer.Reset();
                    _reusableOutSize = 0;
                    if (FAILED(::MFCreateSample(&_reusableOutSample)) || !_reusableOutSample ||
                        FAILED(::MFCreateMemoryBuffer(minBytes, &_reusableOutBuffer)) || !_reusableOutBuffer)
                    {
                        return false;
                    }
                    _reusableOutSample->AddBuffer(_reusableOutBuffer.Get());
                    _reusableOutSize = minBytes;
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
                    if (isKey)
                    {
                        _framesSinceKeyFrame = 0;
                    }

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
        int32_t _framesSinceKeyFrame = 0;
        int32_t _pendingNeedInput = 0;
        int32_t _lastAppliedBitrateKbps = 0;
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
        ComPtr<ID3D11VideoProcessorOutputView> _gpuOutViews[2];
        int32_t _nv12Slot = 0;
        ComPtr<IMFSample> _reusableGpuSample;

        ID3D11Device* _fallbackStagingDev = nullptr;
        ComPtr<ID3D11Texture2D> _fallbackStaging;
        UINT _fallbackStagingW = 0;
        UINT _fallbackStagingH = 0;
        ComPtr<IMFMediaBuffer> _reusableCpuNv12Buffer;
        DWORD _reusableCpuNv12Size = 0;
        ComPtr<IMFSample> _reusableCpuSample;
        ComPtr<IMFSample> _reusableOutSample;
        ComPtr<IMFMediaBuffer> _reusableOutBuffer;
        DWORD _reusableOutSize = 0;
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
        virtual int32_t EncodeBgra(const uint8_t* bgraData, int32_t width, int32_t height, int32_t stride, int64_t timestampHns, bool keepConfiguredSize) = 0;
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
        int32_t EncodeBgra(const uint8_t* d, int32_t w, int32_t h, int32_t s, int64_t ts, bool keepConfiguredSize) override
        {
            return _inner->EncodeBgraCpu(d, w, h, s, ts, keepConfiguredSize);
        }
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
