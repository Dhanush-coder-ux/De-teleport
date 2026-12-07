using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace RemoteX.Desktop.Controls;

/// <summary>
/// Layered frosted macOS-inspired glass surface with specular top rim and ambient elevation shadow.
/// </summary>
public class GlassSurface : ContentControl
{
    public new static readonly StyledProperty<CornerRadius> CornerRadiusProperty =
        Avalonia.Controls.Primitives.TemplatedControl.CornerRadiusProperty.AddOwner<GlassSurface>(
            new StyledPropertyMetadata<CornerRadius>(new CornerRadius(18)));

    public static readonly StyledProperty<Thickness> SurfacePaddingProperty =
        AvaloniaProperty.Register<GlassSurface, Thickness>(nameof(SurfacePadding), new Thickness(20));

    public static readonly StyledProperty<bool> IsElevatedProperty =
        AvaloniaProperty.Register<GlassSurface, bool>(nameof(IsElevated), false);

    public new CornerRadius CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public Thickness SurfacePadding
    {
        get => GetValue(SurfacePaddingProperty);
        set => SetValue(SurfacePaddingProperty, value);
    }

    public bool IsElevated
    {
        get => GetValue(IsElevatedProperty);
        set => SetValue(IsElevatedProperty, value);
    }
}

public sealed class FloatingPanel : GlassSurface;

public sealed class GlassPopover : GlassSurface;

public sealed class FloatingSidebar : GlassSurface;

public sealed class FloatingToolbar : GlassSurface;

public sealed class StatusIndicator : Control
{
    public static readonly StyledProperty<IBrush?> IndicatorBrushProperty =
        AvaloniaProperty.Register<StatusIndicator, IBrush?>(nameof(IndicatorBrush), Brushes.LimeGreen);

    public static readonly StyledProperty<double> DotSizeProperty =
        AvaloniaProperty.Register<StatusIndicator, double>(nameof(DotSize), 8.0);

    public IBrush? IndicatorBrush
    {
        get => GetValue(IndicatorBrushProperty);
        set => SetValue(IndicatorBrushProperty, value);
    }

    public double DotSize
    {
        get => GetValue(DotSizeProperty);
        set => SetValue(DotSizeProperty, value);
    }

    static StatusIndicator()
    {
        AffectsRender<StatusIndicator>(IndicatorBrushProperty, DotSizeProperty);
    }

    protected override Size MeasureOverride(Size availableSize) => new(DotSize + 6, DotSize + 6);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (IndicatorBrush is null)
        {
            return;
        }

        double cx = Bounds.Width * 0.5;
        double cy = Bounds.Height * 0.5;
        double r = DotSize * 0.5;

        // Soft outer halo + crisp inner dot
        using (context.PushOpacity(0.24))
        {
            context.DrawEllipse(IndicatorBrush, null, new Point(cx, cy), r + 3.0, r + 3.0);
        }
        context.DrawEllipse(IndicatorBrush, null, new Point(cx, cy), r, r);
    }
}

public sealed class ConnectionBadge : ContentControl
{
    public static readonly StyledProperty<IBrush?> IndicatorBrushProperty =
        AvaloniaProperty.Register<ConnectionBadge, IBrush?>(nameof(IndicatorBrush));

    public static readonly StyledProperty<IBrush?> BadgeBackgroundProperty =
        AvaloniaProperty.Register<ConnectionBadge, IBrush?>(nameof(BadgeBackground));

    public IBrush? IndicatorBrush
    {
        get => GetValue(IndicatorBrushProperty);
        set => SetValue(IndicatorBrushProperty, value);
    }

    public IBrush? BadgeBackground
    {
        get => GetValue(BadgeBackgroundProperty);
        set => SetValue(BadgeBackgroundProperty, value);
    }
}

public sealed class EmptyState : ContentControl
{
    public static readonly StyledProperty<Geometry?> IconDataProperty =
        AvaloniaProperty.Register<EmptyState, Geometry?>(nameof(IconData));

    public static readonly StyledProperty<string> TitleProperty =
        AvaloniaProperty.Register<EmptyState, string>(nameof(Title), string.Empty);

    public static readonly StyledProperty<string> DescriptionProperty =
        AvaloniaProperty.Register<EmptyState, string>(nameof(Description), string.Empty);

    public Geometry? IconData
    {
        get => GetValue(IconDataProperty);
        set => SetValue(IconDataProperty, value);
    }

    public string Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Description
    {
        get => GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }
}

public sealed class NotificationToast : ContentControl;
