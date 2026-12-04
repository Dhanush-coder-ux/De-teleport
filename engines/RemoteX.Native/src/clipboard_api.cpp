#include "capture_internal.h"
#include "remotex_clipboard.h"

#include <algorithm>
#include <atomic>
#include <cstring>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace
{
    constexpr UINT WM_REMOTEX_SET_CLIPBOARD = WM_APP + 0x41;
    constexpr wchar_t kClipboardWindowClass[] = L"RemoteXNativeClipboardWatcherWindow";

    struct SetClipboardPayload
    {
        const uint8_t* utf8 = nullptr;
        int32_t byteLength = 0;
        uint32_t outSeq = 0;
        int32_t status = REMOTEX_ERR_INTERNAL;
    };

    bool TryOpenClipboardWithRetry(HWND owner) noexcept
    {
        for (int attempt = 0; attempt < 8; ++attempt)
        {
            if (::OpenClipboard(owner))
            {
                return true;
            }
            ::Sleep(4);
        }
        return false;
    }

    int32_t WriteUtf8TextToOpenClipboard(HWND owner, const uint8_t* utf8Data, int32_t utf8ByteLength, uint32_t& outSeq)
    {
        std::wstring wide;
        if (utf8ByteLength > 0)
        {
            int wideLen = ::MultiByteToWideChar(
                CP_UTF8,
                MB_ERR_INVALID_CHARS,
                reinterpret_cast<const char*>(utf8Data),
                utf8ByteLength,
                nullptr,
                0);
            if (wideLen <= 0)
            {
                remotex::native::SetLastErrorMessage(L"Clipboard text contains invalid UTF-8.");
                return REMOTEX_ERR_INVALID_ARG;
            }

            wide.resize(static_cast<size_t>(wideLen));
            if (::MultiByteToWideChar(
                CP_UTF8,
                MB_ERR_INVALID_CHARS,
                reinterpret_cast<const char*>(utf8Data),
                utf8ByteLength,
                wide.data(),
                wideLen) <= 0)
            {
                return REMOTEX_ERR_INVALID_ARG;
            }
        }

        const size_t allocBytes = (wide.size() + 1) * sizeof(wchar_t);
        HGLOBAL hMem = ::GlobalAlloc(GMEM_MOVEABLE, allocBytes);
        if (!hMem)
        {
            return REMOTEX_ERR_INTERNAL;
        }

        void* locked = ::GlobalLock(hMem);
        if (!locked)
        {
            ::GlobalFree(hMem);
            return REMOTEX_ERR_INTERNAL;
        }

        if (!wide.empty())
        {
            std::memcpy(locked, wide.data(), wide.size() * sizeof(wchar_t));
        }
        static_cast<wchar_t*>(locked)[wide.size()] = L'\0';
        ::GlobalUnlock(hMem);

        if (!TryOpenClipboardWithRetry(owner))
        {
            ::GlobalFree(hMem);
            remotex::native::SetLastErrorMessage(L"Could not open Windows clipboard (locked by another process).");
            return REMOTEX_ERR_INTERNAL;
        }

        ::EmptyClipboard();
        if (!::SetClipboardData(CF_UNICODETEXT, hMem))
        {
            DWORD err = ::GetLastError();
            ::CloseClipboard();
            ::GlobalFree(hMem);
            remotex::native::SetLastErrorMessage(L"SetClipboardData failed (Win32 error=" + std::to_wstring(err) + L").");
            return REMOTEX_ERR_INTERNAL;
        }

        // Clipboard owns hMem after SetClipboardData succeeds.
        outSeq = static_cast<uint32_t>(::GetClipboardSequenceNumber());
        ::CloseClipboard();
        return REMOTEX_OK;
    }

    class NativeClipboardMonitor
    {
    public:
        NativeClipboardMonitor(
            int32_t maxTextBytes,
            RemoteXClipboardTextCallback callback,
            void* userData)
            : _maxTextBytes(std::clamp(maxTextBytes, 1024, 8 * 1024 * 1024))
            , _callback(callback)
            , _userData(userData)
        {
        }

        ~NativeClipboardMonitor()
        {
            Stop();
        }

        int32_t Start()
        {
            std::lock_guard<std::mutex> lock(_lifecycleMutex);
            if (_running.load())
            {
                return REMOTEX_OK;
            }

            HANDLE readyEvent = ::CreateEventW(nullptr, TRUE, FALSE, nullptr);
            if (!readyEvent)
            {
                return REMOTEX_ERR_INTERNAL;
            }

            _startStatus = REMOTEX_ERR_INTERNAL;
            _running.store(true);

            _thread = std::thread([this, readyEvent]()
            {
                RunMessageLoop(readyEvent);
            });

            ::WaitForSingleObject(readyEvent, 5000);
            ::CloseHandle(readyEvent);

            if (_startStatus != REMOTEX_OK)
            {
                _running.store(false);
                if (_thread.joinable())
                {
                    _thread.join();
                }
                return _startStatus;
            }

            return REMOTEX_OK;
        }

        int32_t Stop()
        {
            std::lock_guard<std::mutex> lock(_lifecycleMutex);
            _running.store(false);

            HWND hwnd = _hwnd.load();
            if (hwnd)
            {
                ::PostMessageW(hwnd, WM_CLOSE, 0, 0);
            }

            if (_thread.joinable())
            {
                _thread.join();
            }

            _hwnd.store(nullptr);
            return REMOTEX_OK;
        }

        int32_t SetText(const uint8_t* utf8Data, int32_t utf8ByteLength, uint32_t* outSequenceNumber)
        {
            if (utf8ByteLength < 0 || utf8ByteLength > _maxTextBytes || (utf8ByteLength > 0 && !utf8Data))
            {
                return REMOTEX_ERR_INVALID_ARG;
            }

            HWND hwnd = _hwnd.load();
            if (hwnd && _running.load())
            {
                SetClipboardPayload payload{};
                payload.utf8 = utf8Data;
                payload.byteLength = utf8ByteLength;
                ::SendMessageW(hwnd, WM_REMOTEX_SET_CLIPBOARD, 0, reinterpret_cast<LPARAM>(&payload));
                if (outSequenceNumber)
                {
                    *outSequenceNumber = payload.outSeq;
                }
                return payload.status;
            }

            uint32_t seq = 0;
            int32_t status = WriteUtf8TextToOpenClipboard(nullptr, utf8Data, utf8ByteLength, seq);
            if (status == REMOTEX_OK)
            {
                std::lock_guard<std::mutex> g(_suppressMutex);
                _suppressedSeq = seq;
                _suppressUntilTickMs = ::GetTickCount64() + 250;
            }
            if (outSequenceNumber)
            {
                *outSequenceNumber = seq;
            }
            return status;
        }

    private:
        static LRESULT CALLBACK WindowProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam)
        {
            if (msg == WM_NCCREATE)
            {
                auto* cs = reinterpret_cast<CREATESTRUCTW*>(lParam);
                ::SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
                return TRUE;
            }

            auto* self = reinterpret_cast<NativeClipboardMonitor*>(::GetWindowLongPtrW(hwnd, GWLP_USERDATA));
            if (self)
            {
                switch (msg)
                {
                case WM_CLIPBOARDUPDATE:
                    self->HandleClipboardUpdate(hwnd);
                    return 0;

                case WM_REMOTEX_SET_CLIPBOARD:
                    self->HandleSetClipboard(hwnd, reinterpret_cast<SetClipboardPayload*>(lParam));
                    return 0;

                case WM_CLOSE:
                    ::RemoveClipboardFormatListener(hwnd);
                    ::DestroyWindow(hwnd);
                    return 0;

                case WM_DESTROY:
                    ::PostQuitMessage(0);
                    return 0;
                }
            }

            return ::DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        void RunMessageLoop(HANDLE readyEvent)
        {
            HINSTANCE hInst = ::GetModuleHandleW(nullptr);
            WNDCLASSEXW wc{};
            wc.cbSize = sizeof(wc);
            wc.lpfnWndProc = WindowProc;
            wc.hInstance = hInst;
            wc.lpszClassName = kClipboardWindowClass;
            ::RegisterClassExW(&wc);

            HWND hwnd = ::CreateWindowExW(
                0,
                kClipboardWindowClass,
                L"RemoteXClipboardListener",
                0,
                0, 0, 0, 0,
                HWND_MESSAGE,
                nullptr,
                hInst,
                this);

            if (!hwnd)
            {
                DWORD err = ::GetLastError();
                remotex::native::SetLastErrorMessage(
                    L"Failed to create message-only clipboard window (Win32 error=" + std::to_wstring(err) + L").");
                _startStatus = REMOTEX_ERR_INTERNAL;
                ::SetEvent(readyEvent);
                return;
            }

            if (!::AddClipboardFormatListener(hwnd))
            {
                DWORD err = ::GetLastError();
                ::DestroyWindow(hwnd);
                remotex::native::SetLastErrorMessage(
                    L"AddClipboardFormatListener failed (Win32 error=" + std::to_wstring(err) + L").");
                _startStatus = REMOTEX_ERR_INTERNAL;
                ::SetEvent(readyEvent);
                return;
            }

            _hwnd.store(hwnd);
            _startStatus = REMOTEX_OK;
            ::SetEvent(readyEvent);

            MSG msg{};
            while (::GetMessageW(&msg, nullptr, 0, 0) > 0)
            {
                ::TranslateMessage(&msg);
                ::DispatchMessageW(&msg);
            }

            _hwnd.store(nullptr);
        }

        void HandleSetClipboard(HWND hwnd, SetClipboardPayload* payload)
        {
            if (!payload)
            {
                return;
            }

            _isSelfWriting = true;
            uint32_t seq = 0;
            int32_t status = WriteUtf8TextToOpenClipboard(hwnd, payload->utf8, payload->byteLength, seq);
            if (status == REMOTEX_OK)
            {
                std::lock_guard<std::mutex> g(_suppressMutex);
                _suppressedSeq = seq;
                _suppressUntilTickMs = ::GetTickCount64() + 250;
            }
            _isSelfWriting = false;

            payload->outSeq = seq;
            payload->status = status;
        }

        void HandleClipboardUpdate(HWND hwnd)
        {
            if (!_running.load() || _isSelfWriting || !_callback)
            {
                return;
            }

            const uint32_t seq = static_cast<uint32_t>(::GetClipboardSequenceNumber());
            {
                std::lock_guard<std::mutex> g(_suppressMutex);
                if (_suppressedSeq != 0 && seq == _suppressedSeq && ::GetTickCount64() <= _suppressUntilTickMs)
                {
                    _suppressedSeq = 0;
                    return;
                }
            }

            if (!::IsClipboardFormatAvailable(CF_UNICODETEXT))
            {
                return;
            }

            if (!TryOpenClipboardWithRetry(hwnd))
            {
                return;
            }

            std::vector<uint8_t> utf8;
            bool hasValidText = false;

            HANDLE hData = ::GetClipboardData(CF_UNICODETEXT);
            if (hData)
            {
                const SIZE_T rawBytes = ::GlobalSize(hData);
                const auto* widePtr = static_cast<const wchar_t*>(::GlobalLock(hData));
                if (widePtr && rawBytes >= sizeof(wchar_t))
                {
                    const size_t maxChars = rawBytes / sizeof(wchar_t);
                    const size_t charLen = ::wcsnlen(widePtr, maxChars);

                    // Early bound: each UTF-16 code unit maps to at most 4 UTF-8 bytes
                    if (charLen > 0 && charLen <= static_cast<size_t>(_maxTextBytes))
                    {
                        const int utf8Len = ::WideCharToMultiByte(
                            CP_UTF8,
                            WC_ERR_INVALID_CHARS,
                            widePtr,
                            static_cast<int>(charLen),
                            nullptr,
                            0,
                            nullptr,
                            nullptr);

                        if (utf8Len > 0 && utf8Len <= _maxTextBytes)
                        {
                            utf8.resize(static_cast<size_t>(utf8Len));
                            if (::WideCharToMultiByte(
                                CP_UTF8,
                                WC_ERR_INVALID_CHARS,
                                widePtr,
                                static_cast<int>(charLen),
                                reinterpret_cast<char*>(utf8.data()),
                                utf8Len,
                                nullptr,
                                nullptr) == utf8Len)
                            {
                                hasValidText = true;
                            }
                        }
                    }

                    ::GlobalUnlock(hData);
                }
            }

            ::CloseClipboard();

            if (hasValidText && !utf8.empty() && _running.load())
            {
                _callback(utf8.data(), static_cast<int32_t>(utf8.size()), seq, _userData);
            }
        }

        int32_t _maxTextBytes;
        RemoteXClipboardTextCallback _callback;
        void* _userData;

        std::mutex _lifecycleMutex;
        std::thread _thread;
        std::atomic<HWND> _hwnd{ nullptr };
        std::atomic<bool> _running{ false };
        int32_t _startStatus = REMOTEX_OK;

        bool _isSelfWriting = false;
        std::mutex _suppressMutex;
        uint32_t _suppressedSeq = 0;
        ULONGLONG _suppressUntilTickMs = 0;
    };
}

extern "C" {

REMOTEX_API int32_t REMOTEX_CALL remotex_clipboard_create(
    int32_t maxTextBytes,
    RemoteXClipboardTextCallback onTextChanged,
    void* userData,
    void** outMonitorHandle)
{
    if (!outMonitorHandle || !onTextChanged)
    {
        return REMOTEX_ERR_INVALID_ARG;
    }

    *outMonitorHandle = nullptr;
    auto* monitor = new (std::nothrow) NativeClipboardMonitor(maxTextBytes, onTextChanged, userData);
    if (!monitor)
    {
        return REMOTEX_ERR_INTERNAL;
    }

    *outMonitorHandle = monitor;
    return REMOTEX_OK;
}

REMOTEX_API int32_t REMOTEX_CALL remotex_clipboard_start(void* monitorHandle)
{
    if (!monitorHandle)
    {
        return REMOTEX_ERR_INVALID_ARG;
    }

    return static_cast<NativeClipboardMonitor*>(monitorHandle)->Start();
}

REMOTEX_API int32_t REMOTEX_CALL remotex_clipboard_stop(void* monitorHandle)
{
    if (!monitorHandle)
    {
        return REMOTEX_ERR_INVALID_ARG;
    }

    return static_cast<NativeClipboardMonitor*>(monitorHandle)->Stop();
}

REMOTEX_API int32_t REMOTEX_CALL remotex_clipboard_set_text(
    void* monitorHandle,
    const uint8_t* utf8Data,
    int32_t utf8ByteLength,
    uint32_t* outSequenceNumber)
{
    if (!monitorHandle)
    {
        return REMOTEX_ERR_INVALID_ARG;
    }

    return static_cast<NativeClipboardMonitor*>(monitorHandle)->SetText(utf8Data, utf8ByteLength, outSequenceNumber);
}

REMOTEX_API uint32_t REMOTEX_CALL remotex_clipboard_get_sequence_number(void)
{
    return static_cast<uint32_t>(::GetClipboardSequenceNumber());
}

REMOTEX_API void REMOTEX_CALL remotex_clipboard_destroy(void* monitorHandle)
{
    if (!monitorHandle)
    {
        return;
    }

    delete static_cast<NativeClipboardMonitor*>(monitorHandle);
}

}
