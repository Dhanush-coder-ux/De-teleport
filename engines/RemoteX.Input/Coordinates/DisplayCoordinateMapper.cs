using RemoteX.Contracts.Engines;

namespace RemoteX.Input.Coordinates;

public readonly record struct VirtualDesktopBounds(int Left, int Top, int Width, int Height);

public readonly record struct HostPixelPoint(int X, int Y);

/// <summary>
/// Maps normalized pointer coordinates across differing viewer aspect ratios, DPI scales,
/// and multi-monitor host desktop layouts (including negative coordinates left/above primary).
/// </summary>
public static class DisplayCoordinateMapper
{
    /// <summary>
    /// Converts a viewer control pointer position inside a <c>Stretch="Uniform"</c> video surface
    /// into normalized host frame coordinates <c>[0.0, 1.0]</c>.
    /// </summary>
    public static bool TryMapViewerPointerToNormalized(
        double pointerX,
        double pointerY,
        double controlWidth,
        double controlHeight,
        int frameWidth,
        int frameHeight,
        out double normalizedX,
        out double normalizedY,
        out bool isWithinVideoArea)
    {
        normalizedX = 0;
        normalizedY = 0;
        isWithinVideoArea = false;

        if (!double.IsFinite(pointerX) || !double.IsFinite(pointerY) ||
            !double.IsFinite(controlWidth) || !double.IsFinite(controlHeight) ||
            controlWidth <= 0 || controlHeight <= 0 || frameWidth <= 0 || frameHeight <= 0)
        {
            return false;
        }

        double scale = Math.Min(controlWidth / frameWidth, controlHeight / frameHeight);
        double renderedWidth = frameWidth * scale;
        double renderedHeight = frameHeight * scale;
        if (renderedWidth <= 0 || renderedHeight <= 0)
        {
            return false;
        }

        double offsetX = (controlWidth - renderedWidth) * 0.5;
        double offsetY = (controlHeight - renderedHeight) * 0.5;

        isWithinVideoArea =
            pointerX >= offsetX && pointerX <= offsetX + renderedWidth &&
            pointerY >= offsetY && pointerY <= offsetY + renderedHeight;

        double rawNormX = (pointerX - offsetX) / renderedWidth;
        double rawNormY = (pointerY - offsetY) / renderedHeight;

        normalizedX = Math.Clamp(rawNormX, 0.0, 1.0);
        normalizedY = Math.Clamp(rawNormY, 0.0, 1.0);
        return true;
    }

    /// <summary>
    /// Computes the bounding rectangle enclosing all connected monitors.
    /// </summary>
    public static VirtualDesktopBounds ComputeVirtualDesktopBounds(IReadOnlyList<MonitorDescriptor> monitors)
    {
        if (monitors is null || monitors.Count == 0)
        {
            return new VirtualDesktopBounds(0, 0, 1920, 1080);
        }

        int minLeft = int.MaxValue;
        int minTop = int.MaxValue;
        int maxRight = int.MinValue;
        int maxBottom = int.MinValue;

        foreach (MonitorDescriptor monitor in monitors)
        {
            if (monitor.Width <= 0 || monitor.Height <= 0)
            {
                continue;
            }

            minLeft = Math.Min(minLeft, monitor.Left);
            minTop = Math.Min(minTop, monitor.Top);
            maxRight = Math.Max(maxRight, monitor.Left + monitor.Width);
            maxBottom = Math.Max(maxBottom, monitor.Top + monitor.Height);
        }

        if (minLeft == int.MaxValue || maxRight <= minLeft || maxBottom <= minTop)
        {
            return new VirtualDesktopBounds(0, 0, 1920, 1080);
        }

        return new VirtualDesktopBounds(minLeft, minTop, maxRight - minLeft, maxBottom - minTop);
    }

    /// <summary>
    /// Resolves a normalized coordinate on a target host monitor into physical host virtual-desktop pixels,
    /// preserving negative desktop coordinates for monitors left of or above the primary display.
    /// </summary>
    public static HostPixelPoint MapNormalizedToHostPixel(
        double normalizedX,
        double normalizedY,
        MonitorDescriptor targetMonitor,
        VirtualDesktopBounds? virtualDesktopClamp = null)
    {
        ArgumentNullException.ThrowIfNull(targetMonitor);

        double clampedX = double.IsFinite(normalizedX) ? Math.Clamp(normalizedX, 0.0, 1.0) : 0.0;
        double clampedY = double.IsFinite(normalizedY) ? Math.Clamp(normalizedY, 0.0, 1.0) : 0.0;

        int maxOffsetX = Math.Max(0, targetMonitor.Width - 1);
        int maxOffsetY = Math.Max(0, targetMonitor.Height - 1);

        int pixelX = targetMonitor.Left + (int)Math.Round(clampedX * maxOffsetX, MidpointRounding.AwayFromZero);
        int pixelY = targetMonitor.Top + (int)Math.Round(clampedY * maxOffsetY, MidpointRounding.AwayFromZero);

        if (virtualDesktopClamp is { Width: > 0, Height: > 0 } bounds)
        {
            pixelX = Math.Clamp(pixelX, bounds.Left, bounds.Left + bounds.Width - 1);
            pixelY = Math.Clamp(pixelY, bounds.Top, bounds.Top + bounds.Height - 1);
        }

        return new HostPixelPoint(pixelX, pixelY);
    }

    public static MonitorDescriptor ResolveTargetMonitor(
        string? requestedMonitorId,
        IReadOnlyList<MonitorDescriptor> monitors,
        MonitorDescriptor? fallbackMonitor)
    {
        if (!string.IsNullOrWhiteSpace(requestedMonitorId))
        {
            MonitorDescriptor? matched = monitors.FirstOrDefault(m =>
                string.Equals(m.MonitorId, requestedMonitorId, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                return matched;
            }
        }

        if (fallbackMonitor is not null)
        {
            return fallbackMonitor;
        }

        return monitors.FirstOrDefault(m => m.IsPrimary)
               ?? monitors.FirstOrDefault()
               ?? new MonitorDescriptor(@"\\.\DISPLAY1", "Primary Display", 1920, 1080, 0, 0, true, 1.0);
    }
}
