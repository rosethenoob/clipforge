using System.Windows;
using System.Windows.Media;
using ClipForge.Core.Editing;

namespace ClipForge.App.Editor;

/// <summary>
/// Shades the parts of a vertical frame that a social app covers with its
/// own buttons and captions, so text and action can be kept clear of them.
/// Purely a guide: never part of the export.
/// </summary>
public sealed class SafeZoneOverlay : FrameworkElement
{
    public static readonly DependencyProperty ZoneProperty = DependencyProperty.Register(
        nameof(Zone), typeof(SafeZone), typeof(SafeZoneOverlay),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush Shade = Frozen(Color.FromArgb(0x99, 0x50, 0x0A, 0x0A));
    private static readonly Pen Edge = FrozenPen(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF));

    public SafeZone? Zone
    {
        get => (SafeZone?)GetValue(ZoneProperty);
        set => SetValue(ZoneProperty, value);
    }

    public SafeZoneOverlay() => IsHitTestVisible = false;

    protected override void OnRender(DrawingContext drawingContext)
    {
        var dc = drawingContext;
        if (Zone is not { } zone)
            return;
        var w = ActualWidth;
        var h = ActualHeight;
        var top = zone.Top * h;
        var bottom = zone.Bottom * h;
        var right = zone.Right * w;
        var left = zone.Left * w;
        dc.DrawRectangle(Shade, null, new Rect(0, 0, w, top));
        dc.DrawRectangle(Shade, null, new Rect(0, h - bottom, w, bottom));
        dc.DrawRectangle(Shade, null, new Rect(w - right, top, right, h - top - bottom));
        dc.DrawRectangle(Shade, null, new Rect(0, top, left, h - top - bottom));
        dc.DrawRectangle(null, Edge, new Rect(left, top, w - left - right, h - top - bottom));
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Color color)
    {
        var pen = new Pen(new SolidColorBrush(color), 1) { DashStyle = DashStyles.Dash };
        pen.Freeze();
        return pen;
    }
}
