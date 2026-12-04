#include "capture_internal.h"

#include <cwchar>
#include <unordered_map>
#include <vector>

namespace
{
    std::unordered_map<std::wstring, std::wstring> BuildFriendlyMonitorNameMap()
    {
        std::unordered_map<std::wstring, std::wstring> names;

        UINT32 pathCount = 0;
        UINT32 modeCount = 0;
        if (::GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &pathCount, &modeCount) != ERROR_SUCCESS || pathCount == 0)
        {
            return names;
        }

        std::vector<DISPLAYCONFIG_PATH_INFO> paths(pathCount);
        std::vector<DISPLAYCONFIG_MODE_INFO> modes(modeCount);
        if (::QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &pathCount, paths.data(), &modeCount, modes.data(), nullptr) != ERROR_SUCCESS)
        {
            return names;
        }

        for (UINT32 i = 0; i < pathCount; ++i)
        {
            const auto& path = paths[i];

            DISPLAYCONFIG_SOURCE_DEVICE_NAME sourceName{};
            sourceName.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
            sourceName.header.size = sizeof(sourceName);
            sourceName.header.adapterId = path.sourceInfo.adapterId;
            sourceName.header.id = path.sourceInfo.id;

            if (::DisplayConfigGetDeviceInfo(&sourceName.header) != ERROR_SUCCESS)
            {
                continue;
            }

            DISPLAYCONFIG_TARGET_DEVICE_NAME targetName{};
            targetName.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
            targetName.header.size = sizeof(targetName);
            targetName.header.adapterId = path.targetInfo.adapterId;
            targetName.header.id = path.targetInfo.id;

            if (::DisplayConfigGetDeviceInfo(&targetName.header) == ERROR_SUCCESS &&
                targetName.monitorFriendlyDeviceName[0] != L'\0')
            {
                names[sourceName.viewGdiDeviceName] = targetName.monitorFriendlyDeviceName;
            }
        }

        return names;
    }

    struct EnumMonitorContext
    {
        std::vector<RemoteXMonitorInfo>* items;
        const std::unordered_map<std::wstring, std::wstring>* friendlyNames;
    };

    BOOL CALLBACK MonitorEnumProc(HMONITOR hMonitor, HDC, LPRECT, LPARAM dwData)
    {
        auto* ctx = reinterpret_cast<EnumMonitorContext*>(dwData);
        if (!ctx || !ctx->items)
        {
            return FALSE;
        }

        MONITORINFOEXW mi{};
        mi.cbSize = sizeof(mi);
        if (!::GetMonitorInfoW(hMonitor, &mi))
        {
            return TRUE;
        }

        RemoteXMonitorInfo info{};
        info.hmonitor = reinterpret_cast<uint64_t>(hMonitor);
        info.left = mi.rcMonitor.left;
        info.top = mi.rcMonitor.top;
        info.width = mi.rcMonitor.right - mi.rcMonitor.left;
        info.height = mi.rcMonitor.bottom - mi.rcMonitor.top;
        info.isPrimary = (mi.dwFlags & MONITORINFOF_PRIMARY) ? 1 : 0;

        DEVMODEW dm{};
        dm.dmSize = sizeof(dm);
        if (::EnumDisplaySettingsW(mi.szDevice, ENUM_CURRENT_SETTINGS, &dm) && dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0)
        {
            info.left = dm.dmPosition.x;
            info.top = dm.dmPosition.y;
            info.width = static_cast<int32_t>(dm.dmPelsWidth);
            info.height = static_cast<int32_t>(dm.dmPelsHeight);
        }

        UINT dpiX = 96;
        UINT dpiY = 96;
        if (SUCCEEDED(::GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, &dpiX, &dpiY)) && dpiX > 0)
        {
            info.scaleFactor = static_cast<double>(dpiX) / 96.0;
        }
        else
        {
            info.scaleFactor = 1.0;
        }

        std::wstring gdiName(mi.szDevice);
        wcsncpy_s(info.monitorId, gdiName.c_str(), _TRUNCATE);

        std::wstring friendly = gdiName;
        if (ctx->friendlyNames)
        {
            auto it = ctx->friendlyNames->find(gdiName);
            if (it != ctx->friendlyNames->end() && !it->second.empty())
            {
                friendly = it->second;
            }
        }

        if (friendly == gdiName)
        {
            friendly = info.isPrimary ? L"Primary Display" : L"External Display";
        }

        wcsncpy_s(info.friendlyName, friendly.c_str(), _TRUNCATE);
        ctx->items->push_back(info);
        return TRUE;
    }
}

extern "C" REMOTEX_API int32_t REMOTEX_CALL remotex_enumerate_monitors(
    RemoteXMonitorInfo* buffer,
    int32_t capacity,
    int32_t* outCount)
{
    if (!outCount)
    {
        remotex::native::SetLastErrorMessage(L"outCount pointer must not be null.");
        return REMOTEX_ERR_INVALID_ARG;
    }

    auto friendlyNames = BuildFriendlyMonitorNameMap();
    std::vector<RemoteXMonitorInfo> monitors;
    EnumMonitorContext ctx{ &monitors, &friendlyNames };

    if (!::EnumDisplayMonitors(nullptr, nullptr, MonitorEnumProc, reinterpret_cast<LPARAM>(&ctx)))
    {
        DWORD err = ::GetLastError();
        remotex::native::SetLastErrorMessage(L"EnumDisplayMonitors failed with Win32 error " + std::to_wstring(err));
        return REMOTEX_ERR_INTERNAL;
    }

    *outCount = static_cast<int32_t>(monitors.size());

    if (!buffer || capacity <= 0)
    {
        return REMOTEX_OK;
    }

    int32_t toCopy = std::min(capacity, static_cast<int32_t>(monitors.size()));
    for (int32_t i = 0; i < toCopy; ++i)
    {
        buffer[i] = monitors[i];
    }

    return REMOTEX_OK;
}
