using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace RemoteX.Desktop.Controls;

/// <summary>
/// Presentation-only <see cref="Image"/> control that triggers visual invalidation whenever
/// <see cref="FrameSequence"/> increments, allowing in-place <see cref="Avalonia.Media.Imaging.WriteableBitmap"/> updates
/// without reallocating bitmaps per frame.
/// </summary>
public sealed class LiveBitmapView : Image
{
    public static readonly StyledProperty<long> FrameSequenceProperty =
        AvaloniaProperty.Register<LiveBitmapView, long>(nameof(FrameSequence));

    static LiveBitmapView()
    {
        FrameSequenceProperty.Changed.AddClassHandler<LiveBitmapView>((view, _) => view.InvalidateVisual());
    }

    public long FrameSequence
    {
        get => GetValue(FrameSequenceProperty);
        set => SetValue(FrameSequenceProperty, value);
    }

    internal Rect GetVideoRect()
    {
        if (Source is not { } bitmap)
        {
            return default;
        }

        Size viewport = Bounds.Size;
        Size video = Stretch.CalculateSize(viewport, bitmap.Size, StretchDirection);
        return new Rect(
            (viewport.Width - video.Width) / 2,
            (viewport.Height - video.Height) / 2,
            video.Width,
            video.Height);
    }
}
