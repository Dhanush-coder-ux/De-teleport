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
