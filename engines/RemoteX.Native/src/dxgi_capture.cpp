#include "capture_internal.h"

#include <atomic>
#include <chrono>
#include <mutex>
#include <thread>

namespace
{
    using Microsoft::WRL::ComPtr;

    class DxgiCaptureSession final : public remotex::native::ICaptureBackendSession
    {
    public:
        DxgiCaptureSession(
            HMONITOR hmonitor,
            int32_t targetFps,
            RemoteXFrameCallback onFrame,
            RemoteXStatusCallback onStatus,
            void* userContext)
            : _hmonitor(hmonitor)
            , _targetFps(targetFps > 0 ? targetFps : 60)
            , _onFrame(onFrame)
            , _onStatus(onStatus)
            , _userContext(userContext)
        {
        }

        ~DxgiCaptureSession() override
        {
            Stop();
        }

        int32_t BackendKind() const noexcept override
        {
            return REMOTEX_BACKEND_DXGI;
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
            ComPtr<IDXGIFactory1> factory;
            HRESULT hr = ::CreateDXGIFactory1(__uuidof(IDXGIFactory1), &factory);
            if (FAILED(hr))
            {
                remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(L"CreateDXGIFactory1 failed", hr));
                return remotex::native::MapHresultToStatus(hr);
            }

            ComPtr<IDXGIAdapter1> matchedAdapter;
            ComPtr<IDXGIOutput> matchedOutput;

            for (UINT adapterIdx = 0; factory->EnumAdapters1(adapterIdx, &matchedAdapter) != DXGI_ERROR_NOT_FOUND; ++adapterIdx)
            {
                for (UINT outIdx = 0; matchedAdapter->EnumOutputs(outIdx, &matchedOutput) != DXGI_ERROR_NOT_FOUND; ++outIdx)
                {
                    DXGI_OUTPUT_DESC desc{};
                    if (SUCCEEDED(matchedOutput->GetDesc(&desc)) && desc.Monitor == _hmonitor)
                    {
                        _adapter = matchedAdapter;
                        _output = matchedOutput;
                        break;
                    }
                    matchedOutput.Reset();
                }

                if (_output)
                {
                    break;
                }
                matchedAdapter.Reset();
            }

            if (!_adapter || !_output)
            {
                remotex::native::SetLastErrorMessage(L"No DXGI output matches the requested HMONITOR.");
                return REMOTEX_ERR_MONITOR_NOT_FOUND;
            }

            UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
            D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1 };
            hr = ::D3D11CreateDevice(
                _adapter.Get(),
                D3D_DRIVER_TYPE_UNKNOWN,
                nullptr,
                flags,
                levels,
                ARRAYSIZE(levels),
                D3D11_SDK_VERSION,
                &_d3dDevice,
                nullptr,
                &_d3dContext);

            if (FAILED(hr))
            {
                remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(L"D3D11CreateDevice for DXGI failed", hr));
                return remotex::native::MapHresultToStatus(hr);
            }

            return RecreateDuplication();
        }

        int32_t Start() override
        {
            std::lock_guard<std::mutex> lock(_lifecycleMutex);
            if (_running.load(std::memory_order_acquire))
            {
                return REMOTEX_ERR_ALREADY_RUNNING;
            }

            if (!_duplication)
            {
                int32_t status = RecreateDuplication();
                if (status != REMOTEX_OK)
                {
                    return status;
                }
            }

            _running.store(true, std::memory_order_release);
            _worker = std::thread(&DxgiCaptureSession::CaptureLoop, this);
            return REMOTEX_OK;
        }

        int32_t Stop() override
        {
            std::lock_guard<std::mutex> lock(_lifecycleMutex);
            _running.store(false, std::memory_order_release);
            if (_worker.joinable())
            {
                _worker.join();
            }
            _stagingTexture.Reset();
            _stagingWidth = 0;
            _stagingHeight = 0;
            return REMOTEX_OK;
        }

    private:
        int32_t RecreateDuplication()
        {
            _duplication.Reset();
            _stagingTexture.Reset();
            _stagingWidth = 0;
            _stagingHeight = 0;

            ComPtr<IDXGIOutput1> output1;
            HRESULT hr = _output.As(&output1);
            if (FAILED(hr))
            {
                remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(L"IDXGIOutput1 unsupported", hr));
                return REMOTEX_ERR_UNSUPPORTED;
            }

            hr = output1->DuplicateOutput(_d3dDevice.Get(), &_duplication);
            if (FAILED(hr))
            {
                remotex::native::SetLastErrorMessage(remotex::native::FormatHresultMessage(L"IDXGIOutput1::DuplicateOutput failed", hr));
                return remotex::native::MapHresultToStatus(hr);
            }

            return REMOTEX_OK;
        }

        void CaptureLoop()
        {
            const auto frameInterval = std::chrono::microseconds(1'000'000 / std::max(1, _targetFps));
            bool emittedFirstFrame = false;

            while (_running.load(std::memory_order_acquire))
            {
                const auto iterStart = std::chrono::steady_clock::now();

                if (!_duplication)
                {
                    if (RecreateDuplication() != REMOTEX_OK)
                    {
                        if (_onStatus)
                        {
                            _onStatus(_userContext, REMOTEX_ERR_DISPLAY_DISCONNECTED, L"DXGI Desktop Duplication lost display access.");
                        }
                        _running.store(false, std::memory_order_release);
                        break;
                    }
                }

                DXGI_OUTDUPL_FRAME_INFO frameInfo{};
                ComPtr<IDXGIResource> desktopResource;
                HRESULT hr = _duplication->AcquireNextFrame(100, &frameInfo, &desktopResource);

                if (hr == DXGI_ERROR_WAIT_TIMEOUT)
                {
                    continue;
                }

                if (hr == DXGI_ERROR_ACCESS_LOST)
                {
                    // Resolution/mode switch or secure desktop transition; recreate duplication cleanly.
                    _duplication.Reset();
                    std::this_thread::sleep_for(std::chrono::milliseconds(50));
                    continue;
                }

                if (FAILED(hr))
                {
                    if (_onStatus)
                    {
                        _onStatus(_userContext, remotex::native::MapHresultToStatus(hr), remotex::native::FormatHresultMessage(L"DXGI AcquireNextFrame failed", hr).c_str());
                    }
                    _running.store(false, std::memory_order_release);
                    break;
                }

                if (frameInfo.LastPresentTime.QuadPart != 0 || !emittedFirstFrame)
                {
                    ComPtr<ID3D11Texture2D> desktopTexture;
                    if (SUCCEEDED(desktopResource.As(&desktopTexture)) && desktopTexture)
                    {
                        D3D11_TEXTURE2D_DESC desc{};
                        desktopTexture->GetDesc(&desc);

                        bool skipCpuReadback = false;
                        {
                            std::lock_guard<std::mutex> gpuLock(_gpuCallbackMutex);
                            if (_onGpuFrame)
                            {
                                LARGE_INTEGER qpcNow{};
                                ::QueryPerformanceCounter(&qpcNow);
                                emittedFirstFrame = true;
                                _onGpuFrame(
                                    _gpuUserContext,
                                    _d3dDevice.Get(),
                                    desktopTexture.Get(),
                                    static_cast<int32_t>(desc.Width),
                                    static_cast<int32_t>(desc.Height),
                                    qpcNow.QuadPart,
                                    REMOTEX_BACKEND_DXGI);
                                skipCpuReadback = _suppressCpuWhenGpu;
                            }
                        }

                        if (!skipCpuReadback)
                        {
                            if (!_stagingTexture || _stagingWidth != static_cast<int32_t>(desc.Width) || _stagingHeight != static_cast<int32_t>(desc.Height))
                            {
                                _stagingTexture.Reset();
                                D3D11_TEXTURE2D_DESC stagingDesc = desc;
                                stagingDesc.BindFlags = 0;
                                stagingDesc.MiscFlags = 0;
                                stagingDesc.Usage = D3D11_USAGE_STAGING;
                                stagingDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

                                if (SUCCEEDED(_d3dDevice->CreateTexture2D(&stagingDesc, nullptr, &_stagingTexture)))
                                {
                                    _stagingWidth = static_cast<int32_t>(desc.Width);
                                    _stagingHeight = static_cast<int32_t>(desc.Height);
                                }
                            }

                            if (_stagingTexture)
                            {
                                _d3dContext->CopyResource(_stagingTexture.Get(), desktopTexture.Get());
                                D3D11_MAPPED_SUBRESOURCE mapped{};
                                if (SUCCEEDED(_d3dContext->Map(_stagingTexture.Get(), 0, D3D11_MAP_READ, 0, &mapped)) && mapped.pData)
                                {
                                    LARGE_INTEGER qpcNow{};
                                    ::QueryPerformanceCounter(&qpcNow);
                                    emittedFirstFrame = true;
                                    if (_onFrame)
                                    {
                                        _onFrame(
                                            _userContext,
                                            static_cast<const uint8_t*>(mapped.pData),
                                            _stagingWidth,
                                            _stagingHeight,
                                            static_cast<int32_t>(mapped.RowPitch),
                                            qpcNow.QuadPart,
                                            REMOTEX_BACKEND_DXGI);
                                    }
                                    _d3dContext->Unmap(_stagingTexture.Get(), 0);
                                }
                            }
                        }
                    }
                }

                _duplication->ReleaseFrame();

                const auto elapsed = std::chrono::steady_clock::now() - iterStart;
                if (elapsed < frameInterval)
                {
                    std::this_thread::sleep_for(frameInterval - elapsed);
                }
            }
        }

        HMONITOR _hmonitor;
        int32_t _targetFps;
        RemoteXFrameCallback _onFrame;
        RemoteXStatusCallback _onStatus;
        void* _userContext;

        std::mutex _lifecycleMutex;
        std::mutex _gpuCallbackMutex;
        RemoteXGpuFrameCallback _onGpuFrame = nullptr;
        void* _gpuUserContext = nullptr;
        bool _suppressCpuWhenGpu = false;
        std::atomic<bool> _running{ false };
        std::thread _worker;

        ComPtr<IDXGIAdapter1> _adapter;
        ComPtr<IDXGIOutput> _output;
        ComPtr<ID3D11Device> _d3dDevice;
        ComPtr<ID3D11DeviceContext> _d3dContext;
        ComPtr<IDXGIOutputDuplication> _duplication;
        ComPtr<ID3D11Texture2D> _stagingTexture;
        int32_t _stagingWidth = 0;
        int32_t _stagingHeight = 0;
    };
}

namespace remotex::native
{
    int32_t CreateDxgiCaptureSession(
        HMONITOR hmonitor,
        int32_t targetFps,
        bool,
        RemoteXFrameCallback onFrame,
        RemoteXStatusCallback onStatus,
        void* userContext,
        ICaptureBackendSession** outSession)
    {
        auto session = new (std::nothrow) DxgiCaptureSession(hmonitor, targetFps, onFrame, onStatus, userContext);
        if (!session)
        {
            SetLastErrorMessage(L"Out of memory creating DxgiCaptureSession.");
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
