#include "capture_internal.h"
#include "remotex_input.h"

#include <algorithm>

namespace
{
    LONG ComputeAbsoluteCoordinate(int32_t targetPixel, int32_t virtualOrigin, int32_t virtualSpan) noexcept
    {
        if (virtualSpan <= 1)
        {
            return 0;
        }

        const int32_t maxPixel = virtualOrigin + virtualSpan - 1;
        const int32_t clamped = std::clamp(targetPixel, virtualOrigin, maxPixel);
        const int64_t relative = static_cast<int64_t>(clamped) - static_cast<int64_t>(virtualOrigin);
        const int64_t denom = static_cast<int64_t>(virtualSpan) - 1;
        return static_cast<LONG>((relative * 65535LL + (denom / 2)) / denom);
    }

    int32_t DispatchSendInput(INPUT* inputs, UINT count, const wchar_t* opName)
    {
        UINT sent = ::SendInput(count, inputs, sizeof(INPUT));
        if (sent == count)
        {
            return REMOTEX_OK;
        }

        DWORD err = ::GetLastError();
        if (err == ERROR_ACCESS_DENIED)
        {
            remotex::native::SetLastErrorMessage(
                std::wstring(opName) + L" blocked by Windows UIPI/privilege isolation (ERROR_ACCESS_DENIED).");
            return REMOTEX_ERR_ACCESS_DENIED;
        }

        remotex::native::SetLastErrorMessage(
            std::wstring(opName) + L" failed via SendInput (Win32 error=" + std::to_wstring(err) + L").");
        return REMOTEX_ERR_INTERNAL;
    }

    bool IsStandardExtendedVirtualKey(uint16_t vk) noexcept
    {
        switch (vk)
        {
        case VK_RMENU:
        case VK_RCONTROL:
        case VK_LWIN:
        case VK_RWIN:
        case VK_APPS:
        case VK_INSERT:
        case VK_DELETE:
        case VK_HOME:
        case VK_END:
        case VK_PRIOR:
        case VK_NEXT:
        case VK_LEFT:
        case VK_UP:
        case VK_RIGHT:
        case VK_DOWN:
        case VK_NUMLOCK:
        case VK_DIVIDE:
        case VK_SNAPSHOT:
        case VK_CANCEL:
            return true;
        default:
            return false;
        }
    }

    bool ValidateVirtualDesktopArgs(int32_t virtualWidth, int32_t virtualHeight)
    {
        if (virtualWidth <= 0 || virtualHeight <= 0)
        {
            remotex::native::SetLastErrorMessage(L"Virtual desktop dimensions must be positive.");
            return false;
        }
        return true;
    }
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_input_get_virtual_desktop(
    int32_t* outLeft,
    int32_t* outTop,
    int32_t* outWidth,
    int32_t* outHeight)
{
    if (!outLeft || !outTop || !outWidth || !outHeight)
    {
        remotex::native::SetLastErrorMessage(L"Virtual desktop output pointers must not be null.");
        return REMOTEX_ERR_INVALID_ARG;
    }

    *outLeft = ::GetSystemMetrics(SM_XVIRTUALSCREEN);
    *outTop = ::GetSystemMetrics(SM_YVIRTUALSCREEN);
    *outWidth = ::GetSystemMetrics(SM_CXVIRTUALSCREEN);
    *outHeight = ::GetSystemMetrics(SM_CYVIRTUALSCREEN);

    if (*outWidth <= 0 || *outHeight <= 0)
    {
        remotex::native::SetLastErrorMessage(L"GetSystemMetrics returned invalid virtual screen bounds.");
        return REMOTEX_ERR_INTERNAL;
    }

    return REMOTEX_OK;
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_input_inject_mouse_move(
    int32_t virtualLeft,
    int32_t virtualTop,
    int32_t virtualWidth,
    int32_t virtualHeight,
    int32_t targetPixelX,
    int32_t targetPixelY)
{
    if (!ValidateVirtualDesktopArgs(virtualWidth, virtualHeight))
    {
        return REMOTEX_ERR_INVALID_ARG;
    }

    INPUT input{};
    input.type = INPUT_MOUSE;
    input.mi.dx = ComputeAbsoluteCoordinate(targetPixelX, virtualLeft, virtualWidth);
    input.mi.dy = ComputeAbsoluteCoordinate(targetPixelY, virtualTop, virtualHeight);
    input.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;

    return DispatchSendInput(&input, 1, L"MouseMove");
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_input_inject_mouse_button(
    int32_t button,
    int32_t isPressed,
    int32_t virtualLeft,
    int32_t virtualTop,
    int32_t virtualWidth,
    int32_t virtualHeight,
    int32_t targetPixelX,
    int32_t targetPixelY)
{
    if (!ValidateVirtualDesktopArgs(virtualWidth, virtualHeight))
    {
        return REMOTEX_ERR_INVALID_ARG;
    }

    DWORD buttonFlag = 0;
    DWORD mouseData = 0;
    switch (button)
    {
    case REMOTEX_MOUSE_LEFT:
        buttonFlag = isPressed ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
        break;
    case REMOTEX_MOUSE_RIGHT:
        buttonFlag = isPressed ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
        break;
    case REMOTEX_MOUSE_MIDDLE:
        buttonFlag = isPressed ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
        break;
    case REMOTEX_MOUSE_X1:
        buttonFlag = isPressed ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP;
        mouseData = XBUTTON1;
        break;
    case REMOTEX_MOUSE_X2:
        buttonFlag = isPressed ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP;
        mouseData = XBUTTON2;
        break;
    default:
        remotex::native::SetLastErrorMessage(L"Unsupported mouse button code.");
        return REMOTEX_ERR_INVALID_ARG;
    }

    INPUT input{};
    input.type = INPUT_MOUSE;
    input.mi.dx = ComputeAbsoluteCoordinate(targetPixelX, virtualLeft, virtualWidth);
    input.mi.dy = ComputeAbsoluteCoordinate(targetPixelY, virtualTop, virtualHeight);
    input.mi.mouseData = mouseData;
    input.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | buttonFlag;

    return DispatchSendInput(&input, 1, L"MouseButton");
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_input_inject_scroll(
    int32_t deltaX,
    int32_t deltaY)
{
    if (deltaX == 0 && deltaY == 0)
    {
        return REMOTEX_OK;
    }

    constexpr int32_t kMaxWheelDelta = 120000;
    const int32_t clampedX = std::clamp(deltaX, -kMaxWheelDelta, kMaxWheelDelta);
    const int32_t clampedY = std::clamp(deltaY, -kMaxWheelDelta, kMaxWheelDelta);

    INPUT inputs[2]{};
    UINT count = 0;

    if (clampedY != 0)
    {
        inputs[count].type = INPUT_MOUSE;
        inputs[count].mi.dwFlags = MOUSEEVENTF_WHEEL;
        inputs[count].mi.mouseData = static_cast<DWORD>(clampedY);
        ++count;
    }

    if (clampedX != 0)
    {
        inputs[count].type = INPUT_MOUSE;
        inputs[count].mi.dwFlags = MOUSEEVENTF_HWHEEL;
        inputs[count].mi.mouseData = static_cast<DWORD>(clampedX);
        ++count;
    }

    return DispatchSendInput(inputs, count, L"MouseScroll");
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_input_inject_key(
    uint16_t virtualKeyCode,
    uint16_t scanCode,
    int32_t isPressed,
    int32_t isExtended)
{
    if (virtualKeyCode == 0 || virtualKeyCode > 0xFE)
    {
        remotex::native::SetLastErrorMessage(L"Virtual key code must be in [1..254].");
        return REMOTEX_ERR_INVALID_ARG;
    }

    UINT resolvedScan = scanCode != 0
        ? scanCode
        : ::MapVirtualKeyW(virtualKeyCode, MAPVK_VK_TO_VSC);

    DWORD flags = 0;
    if (isExtended != 0 || IsStandardExtendedVirtualKey(virtualKeyCode))
    {
        flags |= KEYEVENTF_EXTENDEDKEY;
    }
    if (isPressed == 0)
    {
        flags |= KEYEVENTF_KEYUP;
    }

    INPUT input{};
    input.type = INPUT_KEYBOARD;
    input.ki.wVk = static_cast<WORD>(virtualKeyCode);
    input.ki.wScan = static_cast<WORD>(resolvedScan);
    input.ki.dwFlags = flags;

    return DispatchSendInput(&input, 1, L"KeyInput");
}
