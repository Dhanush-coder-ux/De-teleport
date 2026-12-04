using Avalonia;
using Avalonia.Controls;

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
}
