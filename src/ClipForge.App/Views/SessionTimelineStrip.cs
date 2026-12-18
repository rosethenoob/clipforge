using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using ClipForge.App.Themes;
using ClipForge.App.ViewModels;
using ClipForge.Core.Library;

namespace ClipForge.App.Views;

/// <summary>
/// A whole session on one line: saved clips as green spans, loud moments as orange bands along the bottom, bookmarks
/// as accent ticks and screenshots as light dots. Hovering names a mark; clicking one raises <see cref="EntryClicked"/>.
/// </summary>
public sealed class SessionTimelineStrip : FrameworkElement
{
    private const double LaneTop = 6;
    private const double LaneHeight = 30;
    private const double LabelHeight = 16;
    /// <summary>How close the pointer has to be to a point mark to pick it, in pixels.</summary>
    private const double HitSlop = 6;

    public static readonly DependencyProperty EntriesProperty = DependencyProperty.Register(
        nameof(Entries), typeof(IReadOnlyList<TimelineEntry>), typeof(SessionTimelineStrip),
        new FrameworkPropertyMetadata(Array.Empty<TimelineEntry>(), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LengthProperty = DependencyProperty.Register(
        nameof(Length), typeof(double), typeof(SessionTimelineStrip),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<TimelineEntry> Entries
    {
        get => (IReadOnlyList<TimelineEntry>)GetValue(EntriesProperty);
        set => SetValue(EntriesProperty, value);
    }

    /// <summary>Seconds the whole strip stands for.</summary>
    public double Length
    {
        get => (double)GetValue(LengthProperty);
        set => SetValue(LengthProperty, value);
    }

    public event Action<TimelineEntry>? EntryClicked;

    private TimelineEntry? _hovered;

    public SessionTimelineStrip()
    {
        Height = LaneTop + LaneHeight + LabelHeight + 4;
        Focusable = false;
        ToolTipService.SetInitialShowDelay(this, 150);
    }

    private double X(double seconds) => Length <= 0 ? 0 : Math.Clamp(seconds / Length, 0, 1) * ActualWidth;

    protected override void OnRender(DrawingContext drawingContext)
    {
        var dc = drawingContext;
        var width = ActualWidth;
        dc.DrawRoundedRectangle(Palette.Brush("TimelineLane"), null, new Rect(0, LaneTop, width, LaneHeight), 4, 4);
        if (Length <= 0)
            return;

        // Widest first, so a bookmark inside a clip still shows on top of it.
        foreach (var entry in Entries.Where(e => e.Kind == TimelineKind.Clip))
        {
            var left = X(entry.Start);
            var span = Math.Max(3, X(entry.End) - left);
            dc.DrawRoundedRectangle(Brush(entry), Edge(entry), new Rect(left, LaneTop + 4, span, LaneHeight - 8), 2, 2);
        }
        foreach (var entry in Entries.Where(e => e.Kind == TimelineKind.LoudMoment))
        {
            var left = X(entry.Start);
            dc.DrawRectangle(Brush(entry), Edge(entry), new Rect(left, LaneTop + LaneHeight - 7, Math.Max(3, X(entry.End) - left), 5));
        }
        foreach (var entry in Entries.Where(e => e.Kind == TimelineKind.Bookmark))
        {
            var x = Math.Round(X(entry.Start)) + 0.5;
            dc.DrawLine(new Pen(Brush(entry), entry == _hovered ? 3 : 2), new Point(x, LaneTop - 2), new Point(x, LaneTop + LaneHeight + 2));
            dc.DrawEllipse(Brush(entry), null, new Point(x, LaneTop), 4, 4);
        }
        foreach (var entry in Entries.Where(e => e.Kind == TimelineKind.Screenshot))
            dc.DrawEllipse(Brush(entry), Edge(entry), new Point(X(entry.Start), LaneTop + LaneHeight / 2), 4, 4);

        // Start and end times under the line.
        var muted = Palette.Brush("TextMuted");
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var start = Label("0:00", muted, dpi);
        var end = Label(Formatting.Duration(Length), muted, dpi);
        dc.DrawText(start, new Point(0, LaneTop + LaneHeight + 2));
        dc.DrawText(end, new Point(Math.Max(start.Width + 8, width - end.Width), LaneTop + LaneHeight + 2));
    }

    private static Brush Brush(TimelineEntry entry) => entry.Kind switch
    {
        TimelineKind.Clip => Palette.Brush("Success"),
        TimelineKind.LoudMoment => Palette.Brush("Warning"),
        TimelineKind.Screenshot => Palette.Brush("Text"), // Tertiary is orange in some themes, like the bookmarks
        _ => Palette.Brush("Accent"),
    };

    private Pen? Edge(TimelineEntry entry) => entry == _hovered ? Palette.Pen("Text", 1.5) : null;

    private FormattedText Label(string text, Brush brush, double dpi) => new(
        text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
        new Typeface(TextElement.GetFontFamily(this), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
        11, brush, dpi);

    /// <summary>The mark under the pointer: points first (they're small and sit on top), then the shortest span.</summary>
    private TimelineEntry? EntryAt(Point at)
    {
        if (Length <= 0 || at.Y < LaneTop - HitSlop || at.Y > LaneTop + LaneHeight + HitSlop)
            return null;
        var point = Entries
            .Where(e => e.Kind is TimelineKind.Bookmark or TimelineKind.Screenshot)
            .Select(e => (Entry: e, Distance: Math.Abs(X(e.Start) - at.X)))
            .Where(p => p.Distance <= HitSlop)
            .OrderBy(p => p.Distance)
            .Select(p => p.Entry)
            .FirstOrDefault();
        return point ?? Entries
            .Where(e => e.Kind is TimelineKind.Clip or TimelineKind.LoudMoment && X(e.Start) - 2 <= at.X && at.X <= Math.Max(X(e.End), X(e.Start) + 3) + 2)
            .OrderBy(e => e.End - e.Start)
            .FirstOrDefault();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var entry = EntryAt(e.GetPosition(this));
        if (entry == _hovered)
            return;
        _hovered = entry;
        Cursor = entry is null ? null : Cursors.Hand;
        ToolTip = entry is null ? null : Describe(entry);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hovered = null;
        ToolTip = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (EntryAt(e.GetPosition(this)) is { } entry)
        {
            EntryClicked?.Invoke(entry);
            e.Handled = true;
        }
    }

    private static string Describe(TimelineEntry entry)
    {
        var at = Formatting.Duration(Math.Max(1, entry.Start));
        return entry.Kind switch
        {
            TimelineKind.Clip => $"{at}  Clip saved: {entry.Label}. Click to play it.",
            TimelineKind.Screenshot => $"{at}  Screenshot: {entry.Label}",
            TimelineKind.LoudMoment => $"{at}  Loud moment. Click to watch it.",
            _ => $"{at}  {entry.Label}. Click to watch it.",
        };
    }
}
