#include "capture_internal.h"

#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Metadata.h>
#include <winrt/Windows.Graphics.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <Windows.Graphics.Capture.Interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>

#include <algorithm>
#include <atomic>
#include <mutex>

namespace
{
    using Microsoft::WRL::ComPtr;
    namespace wgc = winrt::Windows::Graphics::Capture;
    namespace wgdx = winrt::Windows::Graphics::DirectX;
    namespace wgdx11 = winrt::Windows::Graphics::DirectX::Direct3D11;

    HRESULT CreateD3D11DeviceWithFallback(ComPtr<ID3D11Device>& device, ComPtr<ID3D11DeviceContext>& context)
    {
        UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
        D3D_FEATURE_LEVEL featureLevels[] = {
            D3D_FEATURE_LEVEL_11_1,
            D3D_FEATURE_LEVEL_11_0,
            D3D_FEATURE_LEVEL_10_1,
            D3D_FEATURE_LEVEL_10_0
        };

        HRESULT hr = ::D3D11CreateDevice(
            nullptr,
            D3D_DRIVER_TYPE_HARDWARE,
            nullptr,
            flags,
            featureLevels,
            ARRAYSIZE(featureLevels),
            D3D11_SDK_VERSION,
            &device,
            nullptr,
            &context);

        if (FAILED(hr))
        {
            hr = ::D3D11CreateDevice(
                nullptr,
                D3D_DRIVER_TYPE_WARP,
                nullptr,
                flags,
                featureLevels,
                ARRAYSIZE(featureLevels),
                D3D11_SDK_VERSION,
                &device,
                nullptr,
                &context);
        }

        if (SUCCEEDED(hr) && device)
        {
            ComPtr<ID3D10Multithread> multithread;
            if (SUCCEEDED(device.As(&multithread)) && multithread)
            {
                multithread->SetMultithreadProtected(TRUE);
            }
        }

        return hr;
    }

    class WgcCaptureSession final : public remotex::native::ICaptureBackendSession
    {
    public:
        WgcCaptureSession(
            HMONITOR hmonitor,
            int32_t targetFps,
            bool captureCursor,
            RemoteXFrameCallback onFrame,
            RemoteXStatusCallback onStatus,
            void* userContext)
            : _hmonitor(hmonitor)
            , _targetFps(targetFps)
            , _captureCursor(captureCursor)
            , _onFrame(onFrame)
            , _onStatus(onStatus)
            , _userContext(userContext)
        {
            LARGE_INTEGER freq{};
            ::QueryPerformanceFrequency(&freq);
            _qpcFrequency = freq.QuadPart > 0 ? freq.QuadPart : 10'000'000;
        }

        ~WgcCaptureSession() override
        {
            Stop();
        }

        int32_t BackendKind() const noexcept override
        {
            return REMOTEX_BACKEND_WGC;
        }

        void SetGpuFrameCallback(
            RemoteXGpuFrameCallback callback,
            void* gpuUserContext,
            bool suppressCpuReadback) noexcept override
        {
            std::lock_guard<std::mutex> lock(_gpuCallbackMutex);
            _onGpuFrame = callback;
            _gpuUserContext = gpuUserContext;
            _suppressCpuWhenGpu = suppressCpuReadback;
        }

        int32_t Initialize()
        {
            remotex::native::ComApartmentScope comScope;

            try
            {
                if (!wgc::GraphicsCaptureSession::IsSupported())
                {
                    remotex::native::SetLastErrorMessage(L"Windows Graphics Capture is not supported on this system.");
                    return REMOTEX_ERR_UNSUPPORTED;
                }

                HRESULT hr = CreateD3D11DeviceWithFallback(_d3dDevice, _d3dContext);
                if (FAILED(hr))
                {
                    remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(L"D3D11CreateDevice failed", hr));
                    return remotex::native::MapHresultToStatus(hr);
                }

                ComPtr<IDXGIDevice> dxgiDevice;
                hr = _d3dDevice.As(&dxgiDevice);
                if (FAILED(hr))
                {
                    remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(L"QueryInterface(IDXGIDevice) failed", hr));
                    return remotex::native::MapHresultToStatus(hr);
                }

                winrt::com_ptr<IInspectable> rawDevice;
                hr = ::CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.Get(), rawDevice.put());
                if (FAILED(hr))
                {
                    remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(L"CreateDirect3D11DeviceFromDXGIDevice failed", hr));
                    return remotex::native::MapHresultToStatus(hr);
                }
                _winrtDevice = rawDevice.as<wgdx11::IDirect3DDevice>();

                auto interop = winrt::get_activation_factory<wgc::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
                winrt::com_ptr<ABI::Windows::Graphics::Capture::IGraphicsCaptureItem> abiItem;
                hr = interop->CreateForMonitor(
                    _hmonitor,
                    winrt::guid_of<ABI::Windows::Graphics::Capture::IGraphicsCaptureItem>(),
                    abiItem.put_void());
                if (FAILED(hr) || !abiItem)
                {
                    remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(L"CreateForMonitor failed", hr));
                    return remotex::native::MapHresultToStatus(hr);
                }

                _item = abiItem.as<wgc::GraphicsCaptureItem>();
                _contentSize = _item.Size();
                if (_contentSize.Width <= 0 || _contentSize.Height <= 0)
                {
                    remotex::native::SetLastErrorMessage(L"Target monitor returned empty capture dimensions.");
                    return REMOTEX_ERR_MONITOR_NOT_FOUND;
                }

                return REMOTEX_OK;
            }
            catch (const winrt::hresult_error& ex)
            {
                remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(ex.message().c_str(), ex.code()));
                return remotex::native::MapHresultToStatus(ex.code());
            }
            catch (const std::exception& ex)
            {
                std::string narrow(ex.what());
                remotex::native::SetLastErrorMessage(std::wstring(narrow.begin(), narrow.end()));
                return REMOTEX_ERR_INTERNAL;
            }
        }

        int32_t Start() override
        {
            std::lock_guard<std::mutex> lock(_mutex);
            if (_running.load(std::memory_order_acquire))
            {
                return REMOTEX_ERR_ALREADY_RUNNING;
            }

            remotex::native::ComApartmentScope comScope;

            try
            {
                _contentSize = _item.Size();
                if (_contentSize.Width <= 0 || _contentSize.Height <= 0)
                {
                    remotex::native::SetLastErrorMessage(L"Capture monitor is no longer available.");
                    return REMOTEX_ERR_DISPLAY_DISCONNECTED;
                }

                _framePool = wgc::Direct3D11CaptureFramePool::CreateFreeThreaded(
                    _winrtDevice,
                    wgdx::DirectXPixelFormat::B8G8R8A8UIntNormalized,
                    3,
                    _contentSize);

                _frameArrivedToken = _framePool.FrameArrived({ this, &WgcCaptureSession::OnFrameArrived });
                _closedToken = _item.Closed({ this, &WgcCaptureSession::OnItemClosed });

                _session = _framePool.CreateCaptureSession(_item);

                // Configure cursor capture when supported (Windows 10 2004+)
                try
                {
                    if (winrt::Windows::Foundation::Metadata::ApiInformation::IsPropertyPresent(
                        L"Windows.Graphics.Capture.GraphicsCaptureSession", L"IsCursorCaptureEnabled"))
                    {
                        _session.IsCursorCaptureEnabled(_captureCursor);
                    }
                }
                catch (...)
                {
                    // Ignore if cursor toggle is unsupported on older OS builds
                }

                _lastDeliveredQpc = 0;
                _stagingTexture.Reset();
                _stagingWidth = 0;
                _stagingHeight = 0;

                _running.store(true, std::memory_order_release);
                _session.StartCapture();
                return REMOTEX_OK;
            }
            catch (const winrt::hresult_error& ex)
            {
                _running.store(false, std::memory_order_release);
                CleanupCaptureObjectsLocked();
                remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(ex.message().c_str(), ex.code()));
                return remotex::native::MapHresultToStatus(ex.code());
            }
        }

        int32_t Stop() override
        {
            std::lock_guard<std::mutex> lock(_mutex);
            if (!_running.exchange(false, std::memory_order_acq_rel))
            {
                CleanupCaptureObjectsLocked();
                return REMOTEX_OK;
            }

            remotex::native::ComApartmentScope comScope;
            CleanupCaptureObjectsLocked();
            return REMOTEX_OK;
        }

    private:
        void CleanupCaptureObjectsLocked()
        {
            try
            {
                if (_framePool && _frameArrivedToken.value != 0)
                {
                    _framePool.FrameArrived(_frameArrivedToken);
                    _frameArrivedToken = {};
                }
                if (_item && _closedToken.value != 0)
                {
                    _item.Closed(_closedToken);
                    _closedToken = {};
                }
                if (_session)
                {
                    _session.Close();
                    _session = nullptr;
                }
                if (_framePool)
                {
                    _framePool.Close();
                    _framePool = nullptr;
                }
            }
            catch (...)
            {
                _session = nullptr;
                _framePool = nullptr;
            }

            _stagingTexture.Reset();
            _stagingWidth = 0;
            _stagingHeight = 0;
            ResetGpuRingLocked();
        }

        void ResetGpuRingLocked()
        {
            for (int i = 0; i < 2; ++i)
            {
                _gpuRingMutex[i].Reset();
                _gpuRingTex[i].Reset();
            }
            _gpuRingW = 0;
            _gpuRingH = 0;
            _gpuRingSlot = 0;
        }

        bool EnsureGpuRingLocked(int32_t width, int32_t height)
        {
            if (_gpuRingTex[0] && _gpuRingTex[1] && _gpuRingW == width && _gpuRingH == height)
            {
                return true;
            }

            ResetGpuRingLocked();

            D3D11_TEXTURE2D_DESC desc{};
            desc.Width = static_cast<UINT>(width);
            desc.Height = static_cast<UINT>(height);
            desc.MipLevels = 1;
            desc.ArraySize = 1;
            desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            desc.SampleDesc.Count = 1;
            desc.Usage = D3D11_USAGE_DEFAULT;
            desc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
            desc.MiscFlags = D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;

            for (int i = 0; i < 2; ++i)
            {
                if (FAILED(_d3dDevice->CreateTexture2D(&desc, nullptr, &_gpuRingTex[i])) || !_gpuRingTex[i])
                {
                    ResetGpuRingLocked();
                    return false;
                }
                if (FAILED(_gpuRingTex[i].As(&_gpuRingMutex[i])) || !_gpuRingMutex[i])
                {
                    ResetGpuRingLocked();
                    return false;
                }
            }

            _gpuRingW = width;
            _gpuRingH = height;
            return true;
        }

        void OnItemClosed(wgc::GraphicsCaptureItem const&, winrt::Windows::Foundation::IInspectable const&)
        {
            _running.store(false, std::memory_order_release);
            if (_onStatus)
            {
                _onStatus(_userContext, REMOTEX_ERR_DISPLAY_DISCONNECTED, L"Display capture source was closed or disconnected.");
            }
        }

        void OnFrameArrived(wgc::Direct3D11CaptureFramePool const& sender, winrt::Windows::Foundation::IInspectable const&)
        {
            if (!_running.load(std::memory_order_acquire))
            {
                return;
            }

            std::lock_guard<std::mutex> lock(_mutex);
            if (!_running.load(std::memory_order_acquire) || !_framePool)
            {
                return;
            }

            try
            {
                wgc::Direct3D11CaptureFrame frame = sender.TryGetNextFrame();
                if (!frame)
                {
                    return;
                }

                LARGE_INTEGER qpcNow{};
                ::QueryPerformanceCounter(&qpcNow);

                // Optional frame-rate pacing while still draining the pool
                if (_targetFps > 0 && _lastDeliveredQpc != 0)
                {
                    const int64_t minTicks = (_qpcFrequency / _targetFps) * 85 / 100; // allow 15% jitter margin
                    if ((qpcNow.QuadPart - _lastDeliveredQpc) < minTicks)
                    {
                        return;
                    }
                }

                auto contentSize = frame.ContentSize();
                if (contentSize.Width <= 0 || contentSize.Height <= 0)
                {
                    return;
                }

                if (contentSize.Width != _contentSize.Width || contentSize.Height != _contentSize.Height)
                {
                    _contentSize = contentSize;
                    _framePool.Recreate(
                        _winrtDevice,
                        wgdx::DirectXPixelFormat::B8G8R8A8UIntNormalized,
                        3,
                        _contentSize);
                    _stagingTexture.Reset();
                    _stagingWidth = 0;
                    _stagingHeight = 0;
                    ResetGpuRingLocked();
                }

                auto surfaceAccess = frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
                ComPtr<ID3D11Texture2D> frameTexture;
                HRESULT hr = surfaceAccess->GetInterface(__uuidof(ID3D11Texture2D), &frameTexture);
                if (FAILED(hr) || !frameTexture)
                {
                    return;
                }

                D3D11_TEXTURE2D_DESC srcDesc{};
                frameTexture->GetDesc(&srcDesc);

                const int32_t copyWidth = std::min(static_cast<int32_t>(srcDesc.Width), contentSize.Width);
                const int32_t copyHeight = std::min(static_cast<int32_t>(srcDesc.Height), contentSize.Height);
                if (copyWidth <= 0 || copyHeight <= 0)
                {
                    return;
                }

                bool skipCpuReadback = false;
                RemoteXGpuFrameCallback gpuCb = nullptr;
                void* gpuCtx = nullptr;
                {
                    std::lock_guard<std::mutex> gpuLock(_gpuCallbackMutex);
                    gpuCb = _onGpuFrame;
                    gpuCtx = _gpuUserContext;
                    skipCpuReadback = (gpuCb != nullptr) && _suppressCpuWhenGpu;
                }

                if (gpuCb != nullptr && EnsureGpuRingLocked(copyWidth, copyHeight))
                {
                    int chosenSlot = -1;
                    for (int attempt = 0; attempt < 2; ++attempt)
                    {
                        int candidate = (_gpuRingSlot + attempt) & 1;
                        const HRESULT acquired = _gpuRingMutex[candidate]->AcquireSync(0, 0);
                        if (acquired == S_OK)
                        {
                            chosenSlot = candidate;
                            break;
                        }
                        if (acquired == WAIT_ABANDONED)
                        {
                            ResetGpuRingLocked();
                            return;
                        }
                    }

                    if (chosenSlot >= 0)
                    {
                        _gpuRingSlot = (chosenSlot + 1) & 1;
                        D3D11_BOX srcBox{ 0, 0, 0, static_cast<UINT>(copyWidth), static_cast<UINT>(copyHeight), 1 };
                        _d3dContext->CopySubresourceRegion(_gpuRingTex[chosenSlot].Get(), 0, 0, 0, 0, frameTexture.Get(), 0, &srcBox);
                        _d3dContext->Flush();
                        if (FAILED(_gpuRingMutex[chosenSlot]->ReleaseSync(1)))
                        {
                            ResetGpuRingLocked();
                            return;
                        }

                        _lastDeliveredQpc = qpcNow.QuadPart;
                        // Transfer owned COM ref to consumer (must release via remotex_capture_release_gpu_frame)
                        _gpuRingTex[chosenSlot]->AddRef();
                        gpuCb(
                            gpuCtx,
                            _d3dDevice.Get(),
                            _gpuRingTex[chosenSlot].Get(),
                            copyWidth,
                            copyHeight,
                            qpcNow.QuadPart,
                            REMOTEX_BACKEND_WGC);
                    }

                    if (skipCpuReadback)
                    {
                        return;
                    }
                }

                if (!_stagingTexture || _stagingWidth != copyWidth || _stagingHeight != copyHeight)
                {
                    _stagingTexture.Reset();
                    D3D11_TEXTURE2D_DESC stagingDesc{};
                    stagingDesc.Width = static_cast<UINT>(copyWidth);
                    stagingDesc.Height = static_cast<UINT>(copyHeight);
                    stagingDesc.MipLevels = 1;
                    stagingDesc.ArraySize = 1;
                    stagingDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                    stagingDesc.SampleDesc.Count = 1;
                    stagingDesc.Usage = D3D11_USAGE_STAGING;
                    stagingDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

                    hr = _d3dDevice->CreateTexture2D(&stagingDesc, nullptr, &_stagingTexture);
                    if (FAILED(hr) || !_stagingTexture)
                    {
                        if (_onStatus)
                        {
                            _onStatus(_userContext, remotex::native::MapHresultToStatus(hr), L"Failed to allocate D3D11 staging texture.");
                        }
                        return;
                    }

                    _stagingWidth = copyWidth;
                    _stagingHeight = copyHeight;
                }

                D3D11_BOX box{};
                box.left = 0;
                box.top = 0;
                box.front = 0;
                box.right = static_cast<UINT>(copyWidth);
                box.bottom = static_cast<UINT>(copyHeight);
                box.back = 1;

                _d3dContext->CopySubresourceRegion(_stagingTexture.Get(), 0, 0, 0, 0, frameTexture.Get(), 0, &box);

                D3D11_MAPPED_SUBRESOURCE mapped{};
                hr = _d3dContext->Map(_stagingTexture.Get(), 0, D3D11_MAP_READ, 0, &mapped);
                if (SUCCEEDED(hr) && mapped.pData)
                {
                    _lastDeliveredQpc = qpcNow.QuadPart;
                    if (_onFrame)
                    {
                        _onFrame(
                            _userContext,
                            static_cast<const uint8_t*>(mapped.pData),
                            copyWidth,
                            copyHeight,
                            static_cast<int32_t>(mapped.RowPitch),
                            qpcNow.QuadPart,
                            REMOTEX_BACKEND_WGC);
                    }
                    _d3dContext->Unmap(_stagingTexture.Get(), 0);
                }
            }
            catch (const winrt::hresult_error& ex)
            {
                if (_onStatus)
                {
                    _onStatus(_userContext, remotex::native::MapHresultToStatus(ex.code()), ex.message().c_str());
                }
            }
            catch (...)
            {
                if (_onStatus)
                {
                    _onStatus(_userContext, REMOTEX_ERR_INTERNAL, L"Unexpected exception during WGC frame processing.");
                }
            }
        }

        HMONITOR _hmonitor;
        int32_t _targetFps;
        bool _captureCursor;
        RemoteXFrameCallback _onFrame;
        RemoteXStatusCallback _onStatus;
        void* _userContext;

        int64_t _qpcFrequency = 10'000'000;
        int64_t _lastDeliveredQpc = 0;

        std::mutex _mutex;
        std::mutex _gpuCallbackMutex;
        RemoteXGpuFrameCallback _onGpuFrame = nullptr;
        void* _gpuUserContext = nullptr;
        bool _suppressCpuWhenGpu = false;
        std::atomic<bool> _running{ false };

        ComPtr<ID3D11Device> _d3dDevice;
        ComPtr<ID3D11DeviceContext> _d3dContext;
        ComPtr<ID3D11Texture2D> _stagingTexture;
        int32_t _stagingWidth = 0;
        int32_t _stagingHeight = 0;
        ComPtr<ID3D11Texture2D> _gpuRingTex[2];
        ComPtr<IDXGIKeyedMutex> _gpuRingMutex[2];
        int32_t _gpuRingW = 0;
        int32_t _gpuRingH = 0;
        int32_t _gpuRingSlot = 0;

        wgdx11::IDirect3DDevice _winrtDevice{ nullptr };
        wgc::GraphicsCaptureItem _item{ nullptr };
        wgc::Direct3D11CaptureFramePool _framePool{ nullptr };
        wgc::GraphicsCaptureSession _session{ nullptr };
        winrt::Windows::Graphics::SizeInt32 _contentSize{};
        winrt::event_token _frameArrivedToken{};
        winrt::event_token _closedToken{};
    };
}

namespace remotex::native
{
    int32_t CreateWgcCaptureSession(
        HMONITOR hmonitor,
        int32_t targetFps,
        bool captureCursor,
        RemoteXFrameCallback onFrame,
        RemoteXStatusCallback onStatus,
        void* userContext,
        ICaptureBackendSession** outSession)
    {
        auto session = new (std::nothrow) WgcCaptureSession(
            hmonitor, targetFps, captureCursor, onFrame, onStatus, userContext);
        if (!session)
        {
            SetLastErrorMessage(L"Out of memory creating WgcCaptureSession.");
            return REMOTEX_ERR_INTERNAL;
        }

        int32_t status = session->Initialize();
        if (status != REMOTEX_OK)
        {
            delete session;
            return status;
        }

        *outSession = session;
        return REMOTEX_OK;
    }
}
