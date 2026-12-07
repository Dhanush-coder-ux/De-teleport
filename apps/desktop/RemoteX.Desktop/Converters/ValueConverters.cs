using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using RemoteX.Domain.Enums;

namespace RemoteX.Desktop.Converters;

public sealed class ConnectionStateBrushConverter : IValueConverter
{
    public static readonly ConnectionStateBrushConverter Background = new(isBackground: true);
    public static readonly ConnectionStateBrushConverter Foreground = new(isBackground: false);

    private readonly bool _isBackground;

    private ConnectionStateBrushConverter(bool isBackground)
    {
        _isBackground = isBackground;
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not ConnectionState state)
        {
            return Brushes.Transparent;
        }

        string key = state switch
        {
            ConnectionState.Online or ConnectionState.Connected => _isBackground ? "SuccessSoftBrush" : "SuccessBrush",
            ConnectionState.Connecting or ConnectionState.AwaitingApproval or ConnectionState.Reconnecting or ConnectionState.Disconnecting
                => _isBackground ? "WarningSoftBrush" : "WarningBrush",
            ConnectionState.Failed => _isBackground ? "DangerSoftBrush" : "DangerBrush",
            _ => _isBackground ? "OfflineSoftBrush" : "OfflineBrush"
        };

        if (global::Avalonia.Application.Current is { } app &&
            app.TryGetResource(key, app.ActualThemeVariant, out object? resource) &&
            resource is IBrush brush)
        {
            return brush;
        }

        return _isBackground ? Brushes.LightGray : Brushes.DarkSlateGray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class InverseBooleanConverter : IValueConverter
{
    public static readonly InverseBooleanConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b ? !b : true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b ? !b : false;
}

public sealed class StringNotEmptyConverter : IValueConverter
{
    public static readonly StringNotEmptyConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is string s && !string.IsNullOrWhiteSpace(s);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class IntIsZeroConverter : IValueConverter
{
    public static readonly IntIsZeroConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value switch
        {
            int count => count == 0,
            long longCount => longCount == 0,
            _ => true
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class EnumDisplayConverter : IValueConverter
{
    public static readonly EnumDisplayConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value switch
        {
            PreferredResolution.Auto => "Auto (Native)",
            PreferredResolution.Hd720p => "720p HD",
            PreferredResolution.Fhd1080p => "1080p Full HD",
            PreferredResolution.Qhd1440p => "1440p QHD",
            PreferredResolution.Uhd4K => "4K UHD",
            PreferredFrameRate.Fps30 => "30 FPS",
            PreferredFrameRate.Fps60 => "60 FPS",
            VideoQualityPreset.LowBandwidth => "Performance",
            VideoQualityPreset.Balanced => "Balanced",
            VideoQualityPreset.HighQuality => "Quality",
            AppThemePreference.Light => "Light",
            AppThemePreference.Dark => "Dark",
            SignalingConnectionMode.LanDirect => "LAN Direct",
            SignalingConnectionMode.CentralizedBackend => "Cloud Backend (WAN)",
            IceFallbackStrategy.AutoDirectWithTurnFallback => "Auto P2P + TURN Relay",
            IceFallbackStrategy.LanDirectOnly => "LAN Direct Only",
            IceFallbackStrategy.PreferTurnRelay => "Prefer TURN Relay",
            null => string.Empty,
            _ => value.ToString()
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
