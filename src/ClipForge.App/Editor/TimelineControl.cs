using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using ClipForge.App.Themes;
using ClipForge.App.ViewModels;
using ClipForge.Core.Editing;

namespace ClipForge.App.Editor;

/// <summary>
/// The editor timeline: ruler, render bar, V2 overlays, V1 video, A1 clip
/// audio and any number of audio lanes, drawn directly with <see cref="DrawingContext"/>.
/// </summary>
/// <remarks>
/// WHY a drawn control instead of an ItemsControl of clip elements: a montage
/// can have hundreds of pieces, each with thumbnails and a waveform, and the
/// whole thing repaints on every playhead tick and mouse move. One OnRender
/// pass over plain records is cheap; hundreds of templated elements with
/// layout passes are not.
///
/// The layout follows the FilmCraft timeline the user asked for (label-colored
/// clips with a name band, thumbnails, rectified waveforms, a pentagon
/// playhead, hatched transitions) but is our own WPF drawing code.
///
/// Rows come from <see cref="TrackLayout"/>, the same list the XAML track
/// headers use, so headers and rows always line up.
///
/// ITEMS: main-track clips are magnetic (moving one picks an insertion slot);
/// overlays and lane audio are free-placed (moving one picks a time, and lane
/// audio can hop lanes). Transitions are blocks over cuts on V1; dragging
/// their edges changes their length.
/// All edits go through <see cref="ITimelineHost"/>; this control never
/// changes the timeline itself.
/// </remarks>
public sealed class TimelineControl : FrameworkElement
{
    private const double RulerHeight = TrackLayout.RulerHeight;

    private const double BandHeight = 15;
    private const double TrimZone = 7;
    private const double DragThreshold = 6;
    private const double SnapPixels = 8;

    // Colors, from the design tokens. Instance fields, not static: switching layouts loads
    // other tokens and builds a new timeline, which must not keep the old ones.
    private readonly Brush _panelBrush = Palette.Brush("TimelinePanel");
    private readonly Brush _rulerBrush = Palette.Brush("TimelineRuler");
    private readonly Brush _dividerBrush = Palette.Brush("Background");
    private readonly Pen _tickPen = Palette.Pen("TimelineTick", 1);
    private readonly Brush _labelBrush = Palette.Brush("TextMuted");
    private readonly Brush _clipTextBrush = Palette.Brush("ViewerText");
    private readonly Brush _clipMutedBrush = Palette.Brush("ViewerTextMuted");
    private readonly Brush _waveBrush = Palette.Brush("TimelineWave");
    private readonly Brush _waveMutedBrush = Palette.Brush("TimelineWaveMuted");
    private readonly Brush _markBrush = Palette.Brush("TimelineMark");
    private readonly Brush _badgeBrush = Palette.Brush("Scrim");
    private readonly Brush _emptyBrush = Palette.Brush("TimelineEmpty");
    private readonly Brush _rangeBrush = Palette.Brush("TimelineRange");
    private readonly Pen _rowLinePen = Palette.Pen("TimelineLine", 1);
    private readonly Pen _selectedPen = Palette.Pen("TimelineSelection", 2);
    private readonly Pen _snapPen = Palette.Pen("TimelineMark", 1);
    private readonly Pen _insertPen = Palette.Pen("TimelineMark", 2);
    private readonly Pen _marqueePen = Palette.Pen("Text", 1, DashStyles.Dash);
    private readonly Pen _transitionPen = Palette.Pen("TextMuted", 1);
    private readonly Brush _transitionBrush = CreateHatch();
    private readonly Brush _needsRenderBrush = Palette.Brush("Warning");
    private readonly Brush _renderedBrush = Palette.Brush("Success");
    private readonly Brush _laneBrush = Palette.Brush("TimelineLane");
    // The page color, so the lane fades into it. A fixed black turned into a dark block in light themes.
    private readonly Brush _pastEndShade = Frozen(Palette.Color("Background") with { A = 0xA0 });
    private readonly Pen _keyPen = Palette.Pen("Background", 1);
    private readonly Brush _playheadBrush = Palette.Brush("Accent");
    private readonly Pen _playheadPen = Palette.Pen("Accent", 1);
    // See-through overlays on top of clips: plain black and white, the same in every layout.
    private static readonly Brush EndMarkBrush = Brushes.White;
    private static readonly Brush MarqueeFill = Frozen(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
    private static readonly Pen ClipEdgePen = FrozenPen(Color.FromArgb(0x90, 0x00, 0x00, 0x00), 1);
    private static readonly Pen FadePen = FrozenPen(Color.FromArgb(0xD0, 0xFF, 0xFF, 0xFF), 1);
    private const double KeySize = 9;

    private static readonly Typeface UiFace = new("Segoe UI");
    private static readonly Typeface MonoFace = new(new FontFamily("Cascadia Mono, Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private EditorViewModel? _vm;

    // Gesture state.
    private enum Gesture { None, Pending, Scrub, Trim, Move, Marquee, PendingItem, MoveItem, TrimItem, ResizeTransition, PendingKey, MoveKey }

    private enum ItemKind { Main, Overlay, Audio, Transition, Text, Caption, Blur }

    /// <summary>Something drawn on a row that can be clicked.</summary>
    private readonly record struct Item(ItemKind Kind, string Id, TrackRow Row, long Start, long Duration, Rect Rect, bool Linked = false);

    private Gesture _gesture;
    private Point _downPoint;
    private string? _downClipId;
    private bool _trimStartEdge;
    private long _snapTime = -1;
    private int _insertSlot = -1;
    private Rect _marquee;
    /// <summary>Timeline end of the clip being trimmed, as it was at mouse-down.</summary>
    private long _trimOriginalEnd;
    private Item? _downItem;
    private TrimEdge _itemEdge;
    private IReadOnlyList<TrackRow> _rows = [];
    // Keyframe diamond drag: the item, its start, and where its keys are now (item time).
    private string? _keyItemId;
    private long _keyItemStart;
    private long _keyTime;
    private int _keyDragCount;
    /// <summary>Where a drag from the media bin or Explorer would land (null when nothing is being dragged).</summary>
    private (TrackRow Row, long Time, int Slot)? _dropHint;

    public TimelineControl()
    {
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        AllowDrop = true;
        Height = TrackLayout.TotalHeight(TrackLayout.Rows(new Timeline()));
        DataContextChanged += (_, e) => Attach(e.NewValue as EditorViewModel);
        SizeChanged += (_, _) =>
        {
            if (_vm is not null)
                _vm.TimelineViewWidth = ActualWidth;
        };
    }

    /// <summary>Clip label colors (FilmCraft's names and shades).</summary>
    public static Color LabelColor(ClipLabel label) => label switch
    {
        ClipLabel.Caribbean => Color.FromRgb(0x35, 0x54, 0x18),
        ClipLabel.Lavender => Color.FromRgb(0x6B, 0x1C, 0x82),
        ClipLabel.Mango => Color.FromRgb(0x80, 0x3F, 0x17),
        ClipLabel.Violet => Color.FromRgb(0x38, 0x0E, 0xA7),
        ClipLabel.Rose => Color.FromRgb(0x80, 0x18, 0x36),
        ClipLabel.Cerulean => Color.FromRgb(0x23, 0x53, 0x5A),
        ClipLabel.Forest => Color.FromRgb(0x40, 0x4A, 0x11),
        _ => Color.FromRgb(0x1D, 0x4A, 0x64),
    };

    private void Attach(EditorViewModel? vm)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelChanged;
            _vm.TimelineChanged -= OnTimelineChanged;
            _vm.Previews.Updated -= OnPreviewsUpdated;
        }
        _vm = vm;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnViewModelChanged;
            _vm.TimelineChanged += OnTimelineChanged;
            _vm.Previews.Updated += OnPreviewsUpdated;
            if (ActualWidth > 0)
                _vm.TimelineViewWidth = ActualWidth;
        }
        OnTimelineChanged();
    }

    /// <summary>Rows change with lanes; the control's height follows so the track area can scroll.</summary>
    private void OnTimelineChanged()
    {
        _rows = _vm?.TrackRows ?? TrackLayout.Rows(new Timeline());
        Height = TrackLayout.TotalHeight(_rows);
        InvalidateVisual();
    }

    // Thumbnails and waveforms finish on worker threads. A waveform can bring rows for the clip's separate sounds;
    // the view model subscribed first, so it already has them here.
    private void OnPreviewsUpdated() => Dispatcher.BeginInvoke(OnTimelineChanged);

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(EditorViewModel.Playhead):
                FollowPlayhead();
                InvalidateVisual();
                break;
            case nameof(EditorViewModel.SelectedIds):
            case nameof(EditorViewModel.PixelsPerSecond):
            case nameof(EditorViewModel.ScrollSeconds):
            case nameof(EditorViewModel.MarkIn):
            case nameof(EditorViewModel.MarkOut):
            case nameof(EditorViewModel.ShowWaveforms):
            case nameof(EditorViewModel.ThumbnailMode):
            case nameof(EditorViewModel.SelectedTransitionId):
            case nameof(EditorViewModel.RenderedRanges):
                InvalidateVisual();
                break;
        }
    }

    /// <summary>While playing, page the view forward when the playhead runs off the right edge.</summary>
    private void FollowPlayhead()
    {
        if (_vm is not { IsPlaying: true } vm || _gesture != Gesture.None)
            return;
        var x = XOf(vm.Playhead);
        if (x > ActualWidth - 20 || x < 0)
            vm.ScrollSeconds = Math.Max(0, Ticks.ToSeconds(vm.Playhead) - 20 / vm.PixelsPerSecond);
    }

    // ---- Geometry ------------------------------------------------------------

    private double Pps => _vm?.PixelsPerSecond ?? 40;

    private double XOf(long time) => (Ticks.ToSeconds(time) - (_vm?.ScrollSeconds ?? 0)) * Pps;

    private long TimeAt(double x) => Ticks.FromSeconds(Math.Max(0, x / Pps + (_vm?.ScrollSeconds ?? 0)));

    private TrackRow Row(string key) => _rows.First(r => r.Key == key);
    private TrackRow? RowOrNull(string key) => _rows.FirstOrDefault(r => r.Key == key);

    private double TotalHeight => TrackLayout.TotalHeight(_rows);

    private double WidthOf(long duration) => duration / (double)Ticks.PerSecond * Pps;

    private IEnumerable<(TimelineClip Clip, int Index, long Start, double X, double W)> VisibleClips()
    {
        if (_vm?.Project is null)
            yield break;
        long start = 0;
        var clips = _vm.Timeline.Clips;
        for (var i = 0; i < clips.Count; i++)
        {
            var clip = clips[i];
            var x = XOf(start);
            var w = WidthOf(clip.Duration);
            if (x + w >= 0 && x <= ActualWidth)
                yield return (clip, i, start, x, w);
            start += clip.Duration;
        }
    }

    /// <summary>Every clickable thing in view, topmost last within a row (transitions after the clips they sit on).</summary>
    private List<Item> VisibleItems()
    {
        var items = new List<Item>();
        if (_vm?.Project is not { } project || _rows.Count == 0)
            return items;
        var timeline = project.Timeline;
        var v1 = Row("V1");
        var sounds = _rows.Where(r => r.Kind == TrackKind.Audio).ToList();
        var v2 = Row("V2");
        foreach (var c in VisibleClips())
        {
            items.Add(new Item(ItemKind.Main, c.Clip.Id, v1, c.Start, c.Clip.Duration, new Rect(c.X, v1.Top, Math.Max(1, c.W), v1.Height)));
            foreach (var row in sounds)
                items.Add(new Item(ItemKind.Main, c.Clip.Id, row, c.Start, c.Clip.Duration, new Rect(c.X, row.Top, Math.Max(1, c.W), row.Height)));
        }
        foreach (var overlay in timeline.Overlays)
        {
            var x = XOf(overlay.Start);
            var w = WidthOf(overlay.Duration);
            if (x + w >= 0 && x <= ActualWidth)
                items.Add(new Item(ItemKind.Overlay, overlay.Id, v2, overlay.Start, overlay.Duration, new Rect(x, v2.Top, Math.Max(1, w), v2.Height)));
        }
        foreach (var row in _rows)
        {
            foreach (var bar in row.Blurs)
            {
                var x = XOf(bar.Start);
                var w = WidthOf(bar.End - bar.Start);
                if (x + w >= 0 && x <= ActualWidth)
                    items.Add(new Item(ItemKind.Blur, bar.Id, row, bar.Start, bar.End - bar.Start, new Rect(x, row.Top, Math.Max(1, w), row.Height)));
            }
        }
        foreach (var text in timeline.Texts)
        {
            var x = XOf(text.Start);
            var w = WidthOf(text.Duration);
            if (x + w >= 0 && x <= ActualWidth && RowOrNull($"T{text.Track + 1}") is { } row)
                items.Add(new Item(ItemKind.Text, text.Id, row, text.Start, text.Duration, new Rect(x, row.Top, Math.Max(1, w), row.Height)));
        }
        if (RowOrNull("CC") is { } cc)
        {
            foreach (var cue in timeline.Captions)
            {
                var x = XOf(cue.Start);
                var w = WidthOf(cue.Duration);
                if (x + w >= 0 && x <= ActualWidth)
                    items.Add(new Item(ItemKind.Caption, cue.Id, cc, cue.Start, cue.Duration, new Rect(x, cc.Top, Math.Max(1, w), cc.Height)));
            }
        }
        foreach (var row in _rows.Where(r => r.Lane is not null))
        {
            foreach (var audio in row.Lane!.Clips)
            {
                var x = XOf(audio.Start);
                var w = WidthOf(audio.Duration);
                if (x + w >= 0 && x <= ActualWidth)
                    items.Add(new Item(ItemKind.Audio, audio.Id, row, audio.Start, audio.Duration, new Rect(x, row.Top, Math.Max(1, w), row.Height), audio.LinkedClipId is not null));
            }
        }
        foreach (var (transition, cut) in TransitionsWithCuts(timeline))
        {
            var x = XOf(cut - transition.Duration / 2);
            var w = Math.Max(8, WidthOf(transition.Duration));
            if (x + w >= 0 && x <= ActualWidth)
                items.Add(new Item(ItemKind.Transition, transition.AfterClipId, v1, cut - transition.Duration / 2, transition.Duration,
                    TransitionRect(v1, x, w)));
        }
        return items;
    }

    /// <summary>Transition blocks sit in the lower part of V1, below the name band, so clip edges stay grabbable above them.</summary>
    private static Rect TransitionRect(TrackRow v1, double x, double w) =>
        new(x, v1.Top + BandHeight + 6, w, v1.Height - BandHeight - 12);

    private static IEnumerable<(Transition Transition, long Cut)> TransitionsWithCuts(Timeline timeline)
    {
        var cuts = new Dictionary<string, long>();
        long position = 0;
        foreach (var clip in timeline.Clips)
        {
            position += clip.Duration;
            cuts[clip.Id] = position;
        }
        foreach (var transition in timeline.Transitions)
        {
            if (cuts.TryGetValue(transition.AfterClipId, out var cut))
                yield return (transition, cut);
        }
    }

    private Item? ItemAt(Point p)
    {
        if (p.Y < TrackLayout.HeaderHeight || p.Y > TotalHeight)
            return null;
        // Last match wins: transitions are added after the clips beneath them.
        Item? hit = null;
        foreach (var item in VisibleItems())
        {
            if (item.Rect.Contains(p))
                hit = item;
        }
        return hit;
    }

    // ---- Drawing ---------------------------------------------------------------

    protected override void OnRender(DrawingContext drawingContext)
    {
        var dc = drawingContext;
        var width = ActualWidth;
        var total = TotalHeight;
        dc.DrawRectangle(_panelBrush, null, new Rect(0, 0, width, total));
        dc.DrawRectangle(_rulerBrush, null, new Rect(0, 0, width, TrackLayout.HeaderHeight));
        foreach (var row in _rows)
        {
            if (row.IsDivider)
                dc.DrawRectangle(_dividerBrush, null, new Rect(0, row.Top, width, row.Height));
            else if (row.IsFree)
                dc.DrawRectangle(_laneBrush, null, new Rect(0, row.Top, width, row.Height));
            dc.DrawLine(_rowLinePen, new Point(0, row.Bottom - 0.5), new Point(width, row.Bottom - 0.5));
        }
        dc.DrawLine(_rowLinePen, new Point(0, TrackLayout.HeaderHeight + 0.5), new Point(width, TrackLayout.HeaderHeight + 0.5));
        if (_vm?.Project is null)
            return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        DrawRuler(dc, width, dpi);
        DrawRenderBar(dc);

        dc.PushClip(new RectangleGeometry(new Rect(0, TrackLayout.HeaderHeight, width, total - TrackLayout.HeaderHeight)));
        var v1 = Row("V1");
        var sounds = _rows.Where(r => r.Kind == TrackKind.Audio).ToList();
        foreach (var c in VisibleClips())
        {
            DrawVideoClip(dc, c.Clip, v1, c.X, c.W, dpi);
            foreach (var row in sounds)
                DrawAudioClip(dc, c.Clip, row, c.X, c.W, dpi);
        }
        foreach (var item in VisibleItems())
        {
            switch (item.Kind)
            {
                case ItemKind.Overlay:
                    DrawOverlay(dc, item, dpi);
                    break;
                case ItemKind.Audio:
                    DrawLaneAudio(dc, item, dpi);
                    break;
                case ItemKind.Transition:
                    DrawTransition(dc, item, dpi);
                    break;
                case ItemKind.Text:
                case ItemKind.Caption:
                    DrawTextItem(dc, item, dpi);
                    break;
                case ItemKind.Blur:
                    DrawBlur(dc, item, dpi);
                    break;
            }
        }
        foreach (var item in VisibleItems())
            DrawKeyframes(dc, item);
        // Free-placed items past the end aren't in the export; shade that area.
        var endX = XOf(_vm.Timeline.Duration);
        if (endX < width)
        {
            foreach (var row in _rows.Where(r => r.IsFree))
                dc.DrawRectangle(_pastEndShade, null, new Rect(Math.Max(0, endX), row.Top, width - Math.Max(0, endX), row.Height - 1));
        }
        dc.Pop();

        if (_snapTime >= 0)
            dc.DrawLine(_snapPen, new Point(Snap(XOf(_snapTime)), TrackLayout.HeaderHeight), new Point(Snap(XOf(_snapTime)), total));
        if (_gesture == Gesture.Move && _insertSlot >= 0)
        {
            var x = Snap(XOf(TimelineLayout.StartOf(_vm.Timeline, Math.Min(_insertSlot, _vm.Timeline.Clips.Count))));
            dc.DrawLine(_insertPen, new Point(x, v1.Top), new Point(x, sounds[^1].Bottom));
        }
        if (_dropHint is { } hint)
        {
            var x = hint.Row.Kind is TrackKind.Video or TrackKind.Audio
                ? Snap(XOf(TimelineLayout.StartOf(_vm.Timeline, Math.Min(hint.Slot, _vm.Timeline.Clips.Count))))
                : Snap(XOf(hint.Time));
            dc.DrawRectangle(MarqueeFill, null, new Rect(0, hint.Row.Top, width, hint.Row.Height));
            dc.DrawLine(_insertPen, new Point(x, hint.Row.Top), new Point(x, hint.Row.Bottom));
        }
        if (_gesture == Gesture.Marquee)
            dc.DrawRectangle(MarqueeFill, _marqueePen, _marquee);

        DrawPlayhead(dc);
    }

    /// <summary>
    /// Thin strip under the ruler: yellow where the live preview can't show
    /// the result (transitions, reverse, green screen, video overlays), green
    /// where a rendered preview of the current edit is ready.
    /// </summary>
    private void DrawRenderBar(DrawingContext dc)
    {
        var vm = _vm!;
        var top = RulerHeight;
        foreach (var (from, to) in vm.RenderNeededRanges)
            dc.DrawRectangle(_needsRenderBrush, null, BarRect(from, to, top));
        foreach (var (from, to) in vm.RenderedRanges)
            dc.DrawRectangle(_renderedBrush, null, BarRect(from, to, top));
    }

    private Rect BarRect(long from, long to, double top)
    {
        var x0 = Math.Max(-1, XOf(from));
        var x1 = Math.Min(ActualWidth + 1, XOf(to));
        return new Rect(x0, top + 1, Math.Max(1, x1 - x0), TrackLayout.RenderBarHeight - 1);
    }

    private void DrawRuler(DrawingContext dc, double width, double dpi)
    {
        var vm = _vm!;
        var fps = vm.Timeline.Canvas.Fps;
        var (major, minorCount) = TickSpacing(Pps, fps);
        var first = Math.Floor(vm.ScrollSeconds / major) * major;
        var end = vm.ScrollSeconds + width / Pps;
        for (var t = first; t <= end + major; t += major)
        {
            var x = Snap((t - vm.ScrollSeconds) * Pps);
            dc.DrawLine(_tickPen, new Point(x, RulerHeight - 14), new Point(x, RulerHeight));
            var label = Text(Ticks.Timecode(Ticks.FromSeconds(t), fps), MonoFace, 10, _labelBrush, dpi);
            dc.DrawText(label, new Point(x + 4, 4));
            for (var m = 1; m < minorCount; m++)
            {
                var mx = Snap(x + m * major / minorCount * Pps);
                dc.DrawLine(_tickPen, new Point(mx, RulerHeight - 5), new Point(mx, RulerHeight));
            }
        }

        // In/out range.
        if (vm.MarkIn is { } inPoint)
        {
            var outPoint = vm.MarkOut is { } o && o > inPoint ? o : vm.Timeline.Duration;
            dc.DrawRectangle(_rangeBrush, null, new Rect(new Point(XOf(inPoint), RulerHeight - 6), new Point(XOf(outPoint), RulerHeight)));
        }

        // Markers: small flags.
        foreach (var marker in vm.Timeline.Markers)
        {
            var x = Snap(XOf(marker.Time));
            if (x < -10 || x > width + 10)
                continue;
            var flag = new StreamGeometry();
            using (var g = flag.Open())
            {
                g.BeginFigure(new Point(x - 5, 18), true, true);
                g.LineTo(new Point(x + 5, 18), false, false);
                g.LineTo(new Point(x + 5, 25), false, false);
                g.LineTo(new Point(x, 30), false, false);
                g.LineTo(new Point(x - 5, 25), false, false);
            }
            flag.Freeze();
            dc.DrawGeometry(_markBrush, null, flag);
        }
    }

    /// <summary>
    /// Major tick step so labels stay at least ~90 px apart, from frames up to
    /// ten minutes, and how many minor ticks sit between majors.
    /// </summary>
    public static (double Major, int MinorCount) TickSpacing(double pps, double fps)
    {
        var frame = 1 / Math.Max(1, fps);
        double[] steps = [frame, 2 * frame, 5 * frame, 10 * frame, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600];
        foreach (var step in steps)
        {
            if (step * pps >= 90)
            {
                var minor = step <= 10 * frame ? (int)Math.Round(step / frame) : step < 1 ? 5 : step <= 2 ? 4 : step <= 5 ? 5 : 10;
                return (step, Math.Clamp(minor, 1, 10));
            }
        }
        return (steps[^1], 10);
    }

    private void DrawVideoClip(DrawingContext dc, TimelineClip clip, TrackRow row, double x, double w, double dpi)
    {
        var vm = _vm!;
        var rect = new Rect(x + 0.5, row.Top + 1, Math.Max(1, w - 1), row.Height - 2);
        var media = vm.MediaFor(clip);
        var color = LabelColor(clip.Label);
        if (vm.VideoHidden)
            color = Color.Multiply(color, 0.55f);
        dc.DrawRectangle(new SolidColorBrush(color), ClipEdgePen, rect);
        dc.PushClip(new RectangleGeometry(rect));

        // Thumbnails under the name band.
        if (media is not null && w > 20 && media.HasVideo)
        {
            var strip = vm.Previews.Thumbnails(media);
            var tileTop = rect.Top + BandHeight;
            var tileHeight = rect.Height - BandHeight;
            if (strip is not null && tileHeight > 4)
            {
                var aspect = media.Width > 0 && media.Height > 0 ? media.Width / (double)media.Height : 16.0 / 9;
                var tileWidth = tileHeight * aspect;
                void Tile(double left, long timelineOffset)
                {
                    // Backward clips show the source from the end; freeze frames show one frame.
                    var offset = clip.Hold ? 0 : (long)(timelineOffset * clip.Speed);
                    var sourceSeconds = Ticks.ToSeconds(clip.Reverse ? clip.SourceOut - offset : clip.SourceIn + offset);
                    if (strip.At(sourceSeconds) is { } image)
                        dc.DrawImage(image, new Rect(left, tileTop, tileWidth, tileHeight));
                }
                switch (vm.ThumbnailMode)
                {
                    case ThumbnailMode.Head:
                        Tile(rect.Left, 0);
                        break;
                    case ThumbnailMode.HeadAndTail:
                        Tile(rect.Left, 0);
                        if (w > tileWidth * 2)
                            Tile(rect.Right - tileWidth, clip.Duration - 1);
                        break;
                    default:
                        // Tiles start at the visible left edge so wide clips don't draw thousands off-screen.
                        var firstTile = Math.Max(0, Math.Floor(-rect.Left / tileWidth));
                        for (var left = rect.Left + firstTile * tileWidth; left < Math.Min(rect.Right, ActualWidth); left += tileWidth)
                            Tile(left, (long)((left - rect.Left) / Pps * Ticks.PerSecond));
                        break;
                }
            }
        }

        // Name band.
        dc.DrawRectangle(new SolidColorBrush(Color.Multiply(color, 0.72f)), null, new Rect(rect.Left, rect.Top, rect.Width, BandHeight));
        var textLeft = Math.Max(rect.Left, 0) + 4;
        var badgeRight = rect.Right - 3;
        // Animated clips show their keyframes as diamonds instead (DrawKeyframes).
        if (w > 40 && clip.Motion != Motion.Default && !clip.HasAnimatedMotion())
            badgeRight = DrawBadge(dc, "fx", _markBrush, Brushes.Black, badgeRight, rect.Top + 1, dpi);
        if (w > 40 && Math.Abs(clip.Speed - 1) > 1e-9)
            badgeRight = DrawBadge(dc, $"{clip.Speed * 100:0}%", _badgeBrush, _clipTextBrush, badgeRight, rect.Top + 1, dpi);
        if (w > 40 && clip.Reverse)
            badgeRight = DrawBadge(dc, "◀◀", _badgeBrush, _clipTextBrush, badgeRight, rect.Top + 1, dpi);
        if (w > 40 && clip.Hold)
            badgeRight = DrawBadge(dc, "❚❚ freeze", _badgeBrush, _clipTextBrush, badgeRight, rect.Top + 1, dpi);
        if (badgeRight - textLeft > 12)
        {
            var name = Text(media?.Name ?? "Missing file", UiFace, 11, _clipTextBrush, dpi);
            name.MaxTextWidth = badgeRight - textLeft - 2;
            name.MaxLineCount = 1;
            name.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(name, new Point(textLeft, rect.Top + 0.5));
        }

        // Corner marks: this edge is the very first/last frame of the media.
        if (media is not null && media.Kind == Core.Editing.MediaKind.Video && !clip.Hold && !clip.Reverse)
        {
            var frame = Ticks.Frame(media.Fps > 0 ? media.Fps : vm.Timeline.Canvas.Fps);
            if (clip.SourceIn < frame)
                DrawCorner(dc, rect.Left, rect.Top, 1);
            if (media.Duration > 0 && clip.SourceOut > media.Duration - frame)
                DrawCorner(dc, rect.Right, rect.Top, -1);
        }
        dc.Pop();

        if (vm.SelectedIds.Contains(clip.Id))
            dc.DrawRectangle(null, _selectedPen, new Rect(rect.Left + 1, rect.Top + 1, Math.Max(0, rect.Width - 2), rect.Height - 2));
    }

    private void DrawAudioClip(DrawingContext dc, TimelineClip clip, TrackRow row, double x, double w, double dpi)
    {
        var vm = _vm!;
        var rect = new Rect(x + 0.5, row.Top + 1, Math.Max(1, w - 1), row.Height - 2);
        var media = vm.MediaFor(clip);
        // On a row for one sound, only clips that have that sound show it.
        var track = row.SoundRole is null || media is null ? null : SoundTracks.Of(media).FirstOrDefault(t => t.Role == row.SoundRole);
        var index = track?.Index ?? 0;
        // Freeze frames are silent; detached sound is drawn on its lane instead.
        var hasAudio = media is { AudioTracks: > 0 } && !clip.Hold && !clip.AudioDetached &&
                       (row.SoundRole is null || (track is not null && !vm.Previews.IsSilent(media, index)));
        if (clip.AudioDetached && w > 70)
        {
            dc.DrawRectangle(_emptyBrush, ClipEdgePen, rect);
            dc.PushClip(new RectangleGeometry(rect));
            dc.DrawText(Text("Sound on its own track", UiFace, 10, _labelBrush, dpi), new Point(Math.Max(rect.Left, 0) + 6, rect.Top + 4));
            dc.Pop();
            return;
        }
        var level = clip.Volume * (row.SoundRole is null ? 1 : SoundTracks.GainOf(clip, index));
        var fade = SoundTracks.FadeOf(clip, index);
        var muted = clip.Muted || row.Muted || level <= 0;
        var color = hasAudio ? LabelColor(ClipLabel.Iris) : Palette.Color("TimelineEmpty");
        dc.DrawRectangle(new SolidColorBrush(Color.Multiply(color, 0.8f)), ClipEdgePen, rect);
        if (!hasAudio)
            return;
        dc.PushClip(new RectangleGeometry(rect));

        // Rectified waveform: one bar per pixel column, scaled by the clip volume.
        if (vm.ShowWaveforms && media is not null && vm.Previews.WaveformFor(media, index) is { } wave && wave.Peaks.Length > 0)
        {
            var brush = muted ? _waveMutedBrush : _waveBrush;
            var baseY = rect.Bottom - 2;
            var maxHeight = rect.Height - 16;
            var left = Math.Max(rect.Left, 0);
            var right = Math.Min(rect.Right, ActualWidth);
            DrawWave(dc, wave, brush, left, right, baseY, maxHeight, Math.Min(2, level),
                px =>
                {
                    var offset = (px - rect.Left) / Pps * clip.Speed;
                    return clip.Reverse ? Ticks.ToSeconds(clip.SourceOut) - offset : Ticks.ToSeconds(clip.SourceIn) + offset;
                },
                fade == default ? null : px => fade.GainAt((long)((px - rect.Left) / Pps * Ticks.PerSecond), clip.Duration));
        }
        if (fade.In > 0)
            dc.DrawLine(FadePen, new Point(rect.Left, rect.Bottom), new Point(rect.Left + WidthOf(fade.In), rect.Top));
        if (fade.Out > 0)
            dc.DrawLine(FadePen, new Point(rect.Right - WidthOf(fade.Out), rect.Top), new Point(rect.Right, rect.Bottom));

        // Channel badge, like FilmCraft's "1".
        if (w > 24 && row.SoundRole is null)
            DrawBadge(dc, "1", _badgeBrush, _clipMutedBrush, Math.Max(rect.Left, 0) + 18, rect.Top + 2, dpi);
        if (muted && w > 60)
            dc.DrawText(Text("Muted", UiFace, 10, _clipMutedBrush, dpi), new Point(Math.Max(rect.Left, 0) + (row.SoundRole is null ? 22 : 6), rect.Top + 2));
        dc.Pop();

        if (vm.SelectedIds.Contains(clip.Id))
            dc.DrawRectangle(null, _selectedPen, new Rect(rect.Left + 1, rect.Top + 1, Math.Max(0, rect.Width - 2), rect.Height - 2));
    }

    /// <summary>
    /// Rectified waveform, one bar per pixel column. <paramref name="sourceAt"/>
    /// maps a pixel column to the source second it shows; <paramref name="span"/>
    /// is source seconds per timeline second (the clip speed).
    /// </summary>
    private static void DrawWave(DrawingContext dc, Waveform wave, Brush brush, double left, double right, double baseY,
        double maxHeight, double gain, Func<double, double> sourceAt, Func<double, double>? envelope = null)
    {
        for (var px = Math.Floor(left); px < right; px++)
        {
            var t0 = sourceAt(px);
            var t1 = sourceAt(px + 1);
            if (t1 < t0)
                (t0, t1) = (t1, t0);
            var i0 = Math.Clamp((int)(t0 / Waveform.SecondsPerPeak), 0, wave.Peaks.Length - 1);
            var i1 = Math.Clamp((int)Math.Ceiling(t1 / Waveform.SecondsPerPeak), i0 + 1, wave.Peaks.Length);
            var peak = 0f;
            for (var i = i0; i < i1; i++)
                peak = Math.Max(peak, wave.Peaks[i]);
            var level = gain * (envelope?.Invoke(px) ?? 1);
            var h = Math.Min(maxHeight, Math.Sqrt(peak) * level * maxHeight); // sqrt: quiet audio stays visible
            if (h >= 0.5)
                dc.DrawRectangle(brush, null, new Rect(px, baseY - h, 1, h));
        }
    }

    private void DrawOverlay(DrawingContext dc, Item item, double dpi)
    {
        var vm = _vm!;
        var overlay = vm.Timeline.Overlays.FirstOrDefault(o => o.Id == item.Id);
        if (overlay is null)
            return;
        var media = vm.Project!.MediaById.GetValueOrDefault(overlay.MediaId);
        var rect = new Rect(item.Rect.X + 0.5, item.Rect.Top + 1, Math.Max(1, item.Rect.Width - 1), item.Rect.Height - 2);
        var color = LabelColor(media?.Kind == Core.Editing.MediaKind.Video ? ClipLabel.Iris : ClipLabel.Lavender);
        if (vm.Timeline.OverlaysHidden)
            color = Color.Multiply(color, 0.55f);
        dc.DrawRectangle(new SolidColorBrush(color), ClipEdgePen, rect);
        dc.PushClip(new RectangleGeometry(rect));
        var tileHeight = rect.Height - BandHeight;
        if (media is not null && vm.Previews.Thumbnails(media) is { } strip && tileHeight > 4 && strip.At(Ticks.ToSeconds(overlay.SourceIn)) is { } image)
        {
            var aspect = media.Width > 0 && media.Height > 0 ? media.Width / (double)media.Height : 16.0 / 9;
            dc.DrawImage(image, new Rect(rect.Left, rect.Top + BandHeight, tileHeight * aspect, tileHeight));
        }
        dc.DrawRectangle(new SolidColorBrush(Color.Multiply(color, 0.72f)), null, new Rect(rect.Left, rect.Top, rect.Width, BandHeight));
        var right = rect.Right - 3;
        if (overlay.ChromaKey is not null && rect.Width > 50)
            right = DrawBadge(dc, "key", _markBrush, Brushes.Black, right, rect.Top + 1, dpi);
        DrawName(dc, media?.Name ?? "Missing file", rect, right, dpi);
        dc.Pop();
        if (vm.SelectedIds.Contains(overlay.Id))
            dc.DrawRectangle(null, _selectedPen, Inset(rect));
    }

    /// <summary>Text items (Mango) and captions (Cerulean): a block showing the words.</summary>
    private void DrawTextItem(DrawingContext dc, Item item, double dpi)
    {
        var vm = _vm!;
        var isCaption = item.Kind == ItemKind.Caption;
        var words = isCaption
            ? vm.Timeline.Captions.FirstOrDefault(c => c.Id == item.Id)?.Text
            : vm.Timeline.Texts.FirstOrDefault(t => t.Id == item.Id)?.Text;
        if (words is null)
            return;
        var rect = new Rect(item.Rect.X + 0.5, item.Rect.Top + 1, Math.Max(1, item.Rect.Width - 1), item.Rect.Height - 2);
        var color = LabelColor(isCaption ? ClipLabel.Cerulean : ClipLabel.Mango);
        if (isCaption ? vm.Timeline.CaptionsHidden : vm.Timeline.TextsHidden)
            color = Color.Multiply(color, 0.55f);
        dc.DrawRectangle(new SolidColorBrush(color), ClipEdgePen, rect);
        dc.PushClip(new RectangleGeometry(rect));
        var label = string.IsNullOrWhiteSpace(words) ? (isCaption ? "Empty caption" : "Empty text") : words.Replace('\n', ' ');
        var text = new FormattedText(label, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            UiFace, 11, _clipTextBrush, dpi);
        dc.DrawText(text, new Point(rect.Left + 5, rect.Top + (rect.Height - text.Height) / 2));
        dc.Pop();
        if (vm.SelectedIds.Contains(item.Id))
            dc.DrawRectangle(null, _selectedPen, Inset(rect));
    }

    /// <summary>A bar over the part of the clip a blur covers.</summary>
    private void DrawBlur(DrawingContext dc, Item item, double dpi)
    {
        var vm = _vm!;
        if (Blurs.Find(vm.Timeline, item.Id) is not var (_, blur))
            return;
        var rect = new Rect(item.Rect.X + 0.5, item.Rect.Top + 1, Math.Max(1, item.Rect.Width - 1), item.Rect.Height - 2);
        dc.DrawRectangle(new SolidColorBrush(LabelColor(ClipLabel.Violet)), ClipEdgePen, rect);
        dc.PushClip(new RectangleGeometry(rect));
        DrawName(dc, blur.Style switch { BlurStyle.Pixelate => "Pixelate", BlurStyle.Solid => "Solid color", _ => "Blur" }, rect, rect.Right - 3, dpi);
        dc.Pop();
        if (vm.SelectedIds.Contains(item.Id))
            dc.DrawRectangle(null, _selectedPen, Inset(rect));
    }

    private void DrawLaneAudio(DrawingContext dc, Item item, double dpi)
    {
        var vm = _vm!;
        var lane = item.Row.Lane!;
        var audio = lane.Clips.FirstOrDefault(c => c.Id == item.Id);
        if (audio is null)
            return;
        var media = vm.Project!.MediaById.GetValueOrDefault(audio.MediaId);
        var rect = new Rect(item.Rect.X + 0.5, item.Rect.Top + 1, Math.Max(1, item.Rect.Width - 1), item.Rect.Height - 2);
        var color = LabelColor(lane.Kind == AudioLaneKind.Detached ? ClipLabel.Iris : lane.Kind == AudioLaneKind.Voiceover ? ClipLabel.Rose : ClipLabel.Caribbean);
        var muted = lane.Muted || audio.Volume <= 0;
        if (muted)
            color = Color.Multiply(color, 0.6f);
        dc.DrawRectangle(new SolidColorBrush(color), ClipEdgePen, rect);
        dc.PushClip(new RectangleGeometry(rect));

        if (vm.ShowWaveforms && media is not null && vm.Previews.WaveformFor(media, audio.SourceTrack) is { } wave && wave.Peaks.Length > 0)
        {
            var fadeIn = WidthOf(audio.FadeIn);
            var fadeOut = WidthOf(audio.FadeOut);
            DrawWave(dc, wave, muted ? _waveMutedBrush : _waveBrush, Math.Max(rect.Left, 0), Math.Min(rect.Right, ActualWidth),
                rect.Bottom - 2, rect.Height - BandHeight - 2, Math.Min(2, audio.Volume * lane.Gain),
                px => Ticks.ToSeconds(audio.SourceIn) + (px - rect.Left) / Pps,
                px => Math.Min(fadeIn > 0 ? Math.Clamp((px - rect.Left) / fadeIn, 0, 1) : 1,
                               fadeOut > 0 ? Math.Clamp((rect.Right - px) / fadeOut, 0, 1) : 1));
        }
        dc.DrawRectangle(new SolidColorBrush(Color.Multiply(color, 0.72f)), null, new Rect(rect.Left, rect.Top, rect.Width, BandHeight));
        var name = audio.LinkedClipId is not null ? "Clip sound" : media?.Name ?? "Missing file";
        DrawName(dc, name, rect, rect.Right - 3, dpi);

        // Fade ramps: a line from silence at the corner to full level.
        if (audio.FadeIn > 0)
            dc.DrawLine(FadePen, new Point(rect.Left, rect.Bottom), new Point(rect.Left + WidthOf(audio.FadeIn), rect.Top + BandHeight));
        if (audio.FadeOut > 0)
            dc.DrawLine(FadePen, new Point(rect.Right - WidthOf(audio.FadeOut), rect.Top + BandHeight), new Point(rect.Right, rect.Bottom));
        dc.Pop();
        if (vm.SelectedIds.Contains(audio.Id))
            dc.DrawRectangle(null, _selectedPen, Inset(rect));
    }

    private void DrawTransition(DrawingContext dc, Item item, double dpi)
    {
        var vm = _vm!;
        var transition = vm.Timeline.Transitions.FirstOrDefault(t => t.AfterClipId == item.Id);
        if (transition is null)
            return;
        var rect = item.Rect;
        dc.DrawRoundedRectangle(_transitionBrush, _transitionPen, rect, 3, 3);
        var label = Text(Transitions.Label(transition.Kind), UiFace, 9.5, _clipTextBrush, dpi);
        if (label.Width + 8 < rect.Width)
        {
            var back = new Rect(rect.Left + (rect.Width - label.Width) / 2 - 3, rect.Top + (rect.Height - label.Height) / 2, label.Width + 6, label.Height);
            dc.DrawRoundedRectangle(_badgeBrush, null, back, 2, 2);
            dc.DrawText(label, new Point(back.Left + 3, back.Top));
        }
        if (vm.SelectedTransitionId == transition.AfterClipId)
            dc.DrawRoundedRectangle(null, _selectedPen, rect, 3, 3);
    }

    /// <summary>
    /// Keyframe times (item time) shown on one row of an item. A main clip's V1
    /// row shows its zoom/pan keys and its A1 row its volume keys.
    /// </summary>
    private IReadOnlyList<long> KeyTimes(Item item)
    {
        if (_vm is null || item.Kind is ItemKind.Transition or ItemKind.Caption
            || TimelineEdits.FindAnimated(_vm.Timeline, item.Id) is not var (animated, _) || animated.Keyframes is not { } keys)
            return [];
        // A blur's keys are in media time; on the timeline they also follow the clip's speed and direction.
        if (item.Kind == ItemKind.Blur)
            return TimelineEdits.VisibleKeyTimes(_vm.Timeline, animated).Select(t => TimelineEdits.TimelineTimeOf(_vm.Timeline, item.Id, t) - item.Start).ToList();
        IEnumerable<KeyframeTrack> tracks = keys.Tracks;
        if (item.Kind == ItemKind.Main)
            tracks = tracks.Where(t => (t.Property == AnimatedProperty.Volume) == (item.Row.Kind == TrackKind.Audio));
        return tracks.SelectMany(t => t.Keys).Select(k => k.Time).Where(t => t >= 0 && t <= item.Duration).Distinct().ToList();
    }

    private static Point KeyCentre(Item item, double x) => new(x, item.Rect.Bottom - KeySize / 2 - 3);

    private void DrawKeyframes(DrawingContext dc, Item item)
    {
        var times = KeyTimes(item);
        if (times.Count == 0)
            return;
        var playhead = _vm!.Playhead;
        var half = Ticks.Frame(_vm.Timeline.Canvas.Fps) / 2;
        foreach (var time in times)
        {
            var x = Snap(XOf(item.Start + time));
            if (x < item.Rect.Left - KeySize || x > item.Rect.Right + KeySize)
                continue;
            var c = KeyCentre(item, x);
            var diamond = new StreamGeometry();
            using (var g = diamond.Open())
            {
                g.BeginFigure(new Point(c.X, c.Y - KeySize / 2), true, true);
                g.LineTo(new Point(c.X + KeySize / 2, c.Y), true, false);
                g.LineTo(new Point(c.X, c.Y + KeySize / 2), true, false);
                g.LineTo(new Point(c.X - KeySize / 2, c.Y), true, false);
            }
            diamond.Freeze();
            // The key under the playhead is white: that's the one the inspector edits.
            var here = Math.Abs(item.Start + time - playhead) <= half;
            dc.DrawGeometry(here ? EndMarkBrush : _markBrush, _keyPen, diamond);
        }
    }

    /// <summary>The keyframe diamond under <paramref name="p"/>, if any (item and item time).</summary>
    private (Item Item, long Time)? KeyAt(Point p)
    {
        foreach (var item in VisibleItems())
        {
            foreach (var time in KeyTimes(item))
            {
                var c = KeyCentre(item, XOf(item.Start + time));
                if (Math.Abs(p.X - c.X) <= KeySize / 2 + 2 && Math.Abs(p.Y - c.Y) <= KeySize / 2 + 2)
                    return (item, time);
            }
        }
        return null;
    }

    private void DrawName(DrawingContext dc, string text, Rect rect, double right, double dpi)
    {
        var left = Math.Max(rect.Left, 0) + 4;
        if (right - left <= 12)
            return;
        var name = Text(text, UiFace, 11, _clipTextBrush, dpi);
        name.MaxTextWidth = right - left - 2;
        name.MaxLineCount = 1;
        name.Trimming = TextTrimming.CharacterEllipsis;
        dc.DrawText(name, new Point(left, rect.Top + 0.5));
    }

    private static Rect Inset(Rect rect) => new(rect.Left + 1, rect.Top + 1, Math.Max(0, rect.Width - 2), Math.Max(0, rect.Height - 2));

    /// <summary>Draws a small pill ending at <paramref name="right"/>; returns its left edge.</summary>
    private static double DrawBadge(DrawingContext dc, string text, Brush background, Brush foreground, double right, double top, double dpi)
    {
        var label = Text(text, UiFace, 9.5, foreground, dpi);
        var width = label.Width + 8;
        var rect = new Rect(right - width, top + 1, width, BandHeight - 3);
        dc.DrawRoundedRectangle(background, null, rect, 3, 3);
        dc.DrawText(label, new Point(rect.Left + 4, rect.Top + (rect.Height - label.Height) / 2));
        return rect.Left - 3;
    }

    private static void DrawCorner(DrawingContext dc, double x, double y, int direction)
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(x, y), true, true);
            c.LineTo(new Point(x + direction * 7, y), false, false);
            c.LineTo(new Point(x, y + 7), false, false);
        }
        g.Freeze();
        dc.DrawGeometry(EndMarkBrush, null, g);
    }

    private void DrawPlayhead(DrawingContext dc)
    {
        var x = Snap(XOf(_vm!.Playhead));
        if (x < -8 || x > ActualWidth + 8)
            return;
        dc.DrawLine(_playheadPen, new Point(x, RulerHeight - 10), new Point(x, TotalHeight));
        // Pentagon head over the ruler ticks.
        var head = new StreamGeometry();
        using (var g = head.Open())
        {
            g.BeginFigure(new Point(x - 6, RulerHeight - 18), true, true);
            g.LineTo(new Point(x + 6, RulerHeight - 18), false, false);
            g.LineTo(new Point(x + 6, RulerHeight - 9), false, false);
            g.LineTo(new Point(x, RulerHeight - 3), false, false);
            g.LineTo(new Point(x - 6, RulerHeight - 9), false, false);
        }
        head.Freeze();
        dc.DrawGeometry(_playheadBrush, null, head);
    }

    // ---- Mouse ------------------------------------------------------------

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_vm?.Project is null)
            return;
        Focus();
        var p = e.GetPosition(this);
        _downPoint = p;
        CaptureMouse();
        e.Handled = true;

        if (p.Y < TrackLayout.HeaderHeight)
        {
            _gesture = Gesture.Scrub;
            _vm.IsPlaying = false;
            _vm.Seek(SnapScrub(TimeAt(p.X)));
            InvalidateVisual();
            return;
        }

        // A diamond: select its item and go to that keyframe; dragging moves it.
        if (KeyAt(p) is var (keyItem, keyTime))
        {
            _vm.IsPlaying = false;
            _vm.SelectClip(keyItem.Id, false);
            _vm.Seek(keyItem.Start + keyTime);
            _keyItemId = keyItem.Id;
            _keyItemStart = keyItem.Start;
            _keyTime = keyTime;
            _keyDragCount++;
            _gesture = Gesture.PendingKey;
            return;
        }

        var hit = ItemAt(p);
        if (hit is null)
        {
            _gesture = Gesture.Marquee;
            _marquee = new Rect(p, p);
            if (!IsAdditive())
                _vm.SelectClip(null, false);
            return;
        }
        var item = hit.Value;
        _downItem = item;

        if (item.Kind == ItemKind.Transition)
        {
            _vm.SelectTransition(item.Id, inspect: e.ClickCount == 2);
            if (e.ClickCount == 2 || item.Rect.Width <= TrimZone * 3)
            {
                _gesture = e.ClickCount == 2 ? Gesture.None : Gesture.PendingItem;
                if (_gesture == Gesture.None)
                    ReleaseMouseCapture();
                return;
            }
            if (p.X - item.Rect.Left <= TrimZone || item.Rect.Right - p.X <= TrimZone)
            {
                _itemEdge = p.X - item.Rect.Left <= TrimZone ? TrimEdge.Start : TrimEdge.End;
                _gesture = Gesture.ResizeTransition;
                _vm.BeginGesture("transition");
                return;
            }
            _gesture = Gesture.PendingItem;
            return;
        }

        if (e.ClickCount == 2)
        {
            _gesture = Gesture.None;
            ReleaseMouseCapture();
            _vm.Inspect(item.Id);
            return;
        }

        if (item.Kind == ItemKind.Main)
        {
            var clipStart = item.Start;
            _downClipId = item.Id;
            // Trim zones only on the video row and only if the clip is wide enough to also be grabbed in the middle.
            var onEdgeRow = item.Row.Kind == TrackKind.Video;
            if (onEdgeRow && item.Rect.Width > TrimZone * 3 && (p.X - item.Rect.Left <= TrimZone || item.Rect.Right - p.X <= TrimZone))
            {
                _trimStartEdge = p.X - item.Rect.Left <= TrimZone;
                _trimOriginalEnd = clipStart + item.Duration;
                _gesture = Gesture.Trim;
                _vm.SelectClip(item.Id, false);
                _vm.BeginGesture("trim");
                return;
            }
            Select(item.Id);
            _gesture = Gesture.Pending;
            return;
        }

        // Lane audio and overlays: edges trim, the middle moves. Linked clip sound follows its clip, so it only selects.
        Select(item.Id);
        if (item.Linked)
        {
            _gesture = Gesture.PendingItem;
            return;
        }
        if (item.Rect.Width > TrimZone * 3 && (p.X - item.Rect.Left <= TrimZone || item.Rect.Right - p.X <= TrimZone))
        {
            _itemEdge = p.X - item.Rect.Left <= TrimZone ? TrimEdge.Start : TrimEdge.End;
            _gesture = Gesture.TrimItem;
            _vm.BeginGesture("trim-item");
            return;
        }
        _gesture = Gesture.PendingItem;
    }

    private void Select(string id)
    {
        if (IsAdditive())
            _vm!.SelectClip(id, true);
        else if (!_vm!.SelectedIds.Contains(id))
            _vm.SelectClip(id, false);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_vm?.Project is null)
            return;
        var p = e.GetPosition(this);
        if (_gesture == Gesture.None)
        {
            UpdateCursor(p);
            return;
        }
        switch (_gesture)
        {
            case Gesture.Scrub:
                _vm.Seek(SnapScrub(TimeAt(p.X)));
                break;
            case Gesture.Pending:
                if (Math.Abs(p.X - _downPoint.X) >= DragThreshold)
                    _gesture = Gesture.Move;
                break;
            case Gesture.PendingItem:
                if (_downItem is { Kind: ItemKind.Audio or ItemKind.Overlay or ItemKind.Text or ItemKind.Caption or ItemKind.Blur, Linked: false } && (Math.Abs(p.X - _downPoint.X) >= DragThreshold || Math.Abs(p.Y - _downPoint.Y) >= DragThreshold))
                {
                    _gesture = Gesture.MoveItem;
                    _vm.BeginGesture("move-item");
                    DragItem(p);
                }
                break;
            case Gesture.Move:
                _insertSlot = SlotAt(p.X);
                InvalidateVisual();
                break;
            case Gesture.PendingKey:
                if (Math.Abs(p.X - _downPoint.X) >= DragThreshold)
                    _gesture = Gesture.MoveKey;
                break;
            case Gesture.MoveKey:
                if (_keyItemId is not null)
                {
                    // One merge key per drag: the whole drag is one undo step.
                    _keyTime = _vm.MoveKeyframes(_keyItemId, _keyTime, TimeAt(p.X) - _keyItemStart, $"key-drag-{_keyDragCount}");
                    _vm.Seek(_keyItemStart + _keyTime);
                }
                break;
            case Gesture.MoveItem:
                DragItem(p);
                break;
            case Gesture.Trim:
                DragTrim(p);
                break;
            case Gesture.TrimItem:
                DragItemEdge(p);
                break;
            case Gesture.ResizeTransition:
                DragTransition(p);
                break;
            case Gesture.Marquee:
                _marquee = new Rect(_downPoint, p);
                SelectInMarquee();
                InvalidateVisual();
                break;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_vm is null)
            return;
        var p = e.GetPosition(this);
        switch (_gesture)
        {
            case Gesture.Pending:
            case Gesture.PendingItem:
                // A click (no drag) on a clip also moves the playhead there, which is what people expect.
                if (!IsAdditive() && _downItem is { } item)
                {
                    if (item.Kind != ItemKind.Transition)
                        _vm.SelectClip(item.Id, false);
                    _vm.Seek(TimeAt(p.X));
                }
                break;
            case Gesture.Move:
                if (_downClipId is not null && _insertSlot >= 0)
                    _vm.MoveClip(_downClipId, _insertSlot, copy: (Keyboard.Modifiers & ModifierKeys.Alt) != 0);
                break;
            case Gesture.Trim:
            case Gesture.TrimItem:
            case Gesture.MoveItem:
            case Gesture.ResizeTransition:
                _vm.EndGesture();
                break;
            case Gesture.Marquee:
                if (_marquee.Width < 3 && _marquee.Height < 3)
                    _vm.Seek(TimeAt(p.X)); // plain click on empty space moves the playhead
                break;
        }
        EndGesture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_gesture is Gesture.Trim or Gesture.TrimItem or Gesture.MoveItem or Gesture.ResizeTransition)
            _vm?.EndGesture();
        if (_gesture != Gesture.None)
            EndGesture();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // Esc cancels a marquee or a move before it lands.
        if (e.Key == Key.Escape && _gesture is Gesture.Marquee or Gesture.Move or Gesture.Pending or Gesture.PendingItem)
        {
            EndGesture();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    private void EndGesture()
    {
        _gesture = Gesture.None;
        _downClipId = null;
        _downItem = null;
        _keyItemId = null;
        _snapTime = -1;
        _insertSlot = -1;
        if (IsMouseCaptured)
            ReleaseMouseCapture();
        InvalidateVisual();
    }

    private void DragTrim(Point p)
    {
        var vm = _vm!;
        if (_downClipId is null)
            return;
        var delta = Ticks.FromSeconds((p.X - _downPoint.X) / Pps);
        var fps = vm.Timeline.Canvas.Fps;
        delta = Ticks.SnapToFrame(delta, fps);
        _snapTime = -1;

        // Snap the moving end edge to the playhead, cuts and markers. (A start
        // trim keeps the clip's left edge in place on the magnetic track and
        // ripples the rest, so there's nothing on screen to snap it to.)
        if (!_trimStartEdge && vm.Snapping && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            // Edits re-apply to the start-of-drag state, so measure from the original end.
            var originalEnd = _trimOriginalEnd;
            var target = originalEnd + delta;
            if (Nearest(SnapCandidates(excludeId: _downClipId), target) is { } candidate)
            {
                delta = candidate - originalEnd;
                _snapTime = candidate;
            }
        }
        vm.TrimClip(_downClipId, _trimStartEdge, delta);
        InvalidateVisual();
    }

    /// <summary>Free move: time from the horizontal drag (either edge snaps), lane from the row under the pointer.</summary>
    private void DragItem(Point p)
    {
        if (_downItem is not { } item)
            return;
        var vm = _vm!;
        var start = item.Start + Ticks.FromSeconds((p.X - _downPoint.X) / Pps);
        _snapTime = -1;
        if (vm.Snapping && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            var candidates = SnapCandidates(excludeId: item.Id).ToList();
            var startSnap = Nearest(candidates, start);
            var endSnap = Nearest(candidates, start + item.Duration);
            if (startSnap is { } s && (endSnap is not { } e0 || Math.Abs(s - start) <= Math.Abs(e0 - start - item.Duration)))
            {
                start = s;
                _snapTime = s;
            }
            else if (endSnap is { } e1)
            {
                start = e1 - item.Duration;
                _snapTime = e1;
            }
        }
        string? lane = null;
        if (item.Kind == ItemKind.Audio && TrackLayout.RowAt(_rows, p.Y) is { Lane: not null } row)
            lane = row.Key;
        else if (item.Kind == ItemKind.Text && TrackLayout.RowAt(_rows, p.Y) is { Kind: TrackKind.Text } textRow)
            lane = textRow.Key;
        vm.MoveItem(item.Id, Math.Max(0, start), lane);
        InvalidateVisual();
    }

    private void DragItemEdge(Point p)
    {
        if (_downItem is not { } item)
            return;
        var vm = _vm!;
        var delta = Ticks.FromSeconds((p.X - _downPoint.X) / Pps);
        _snapTime = -1;
        if (vm.Snapping && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            var edge = _itemEdge == TrimEdge.Start ? item.Start : item.Start + item.Duration;
            if (Nearest(SnapCandidates(excludeId: item.Id), edge + delta) is { } candidate)
            {
                delta = candidate - edge;
                _snapTime = candidate;
            }
        }
        vm.TrimItem(item.Id, _itemEdge, delta);
        InvalidateVisual();
    }

    /// <summary>Transitions stay centred on their cut, so each edge moves by half the change in length.</summary>
    private void DragTransition(Point p)
    {
        if (_downItem is not { } item)
            return;
        var delta = Ticks.FromSeconds((p.X - _downPoint.X) / Pps);
        var duration = item.Duration + 2 * (_itemEdge == TrimEdge.End ? delta : -delta);
        _vm!.ResizeTransition(item.Id, Math.Max(Ticks.Frame(_vm.Timeline.Canvas.Fps) * 2, duration));
        InvalidateVisual();
    }

    /// <summary>Closest snap point within <see cref="SnapPixels"/> of <paramref name="time"/>, if any.</summary>
    private long? Nearest(IEnumerable<long> candidates, long time)
    {
        long? best = null;
        var bestDistance = SnapPixels + 0.01;
        foreach (var c in candidates)
        {
            var distance = Math.Abs(XOf(c) - XOf(time));
            if (distance <= bestDistance)
            {
                bestDistance = distance;
                best = c;
            }
        }
        return best;
    }

    private IEnumerable<long> SnapCandidates(string? excludeId)
    {
        var vm = _vm!;
        yield return 0;
        yield return vm.Playhead;
        foreach (var marker in vm.Timeline.Markers)
            yield return marker.Time;
        long start = 0;
        foreach (var clip in vm.Timeline.Clips)
        {
            start += clip.Duration;
            if (clip.Id != excludeId)
                yield return start;
        }
        foreach (var bar in _rows.SelectMany(r => r.Blurs).Where(b => b.Id != excludeId))
        {
            yield return bar.Start;
            yield return bar.End;
        }
        foreach (var overlay in vm.Timeline.Overlays.Where(o => o.Id != excludeId))
        {
            yield return overlay.Start;
            yield return overlay.End;
        }
        foreach (var audio in vm.Timeline.AudioLanes.SelectMany(l => l.Clips).Where(a => a.Id != excludeId))
        {
            yield return audio.Start;
            yield return audio.End;
        }
    }

    /// <summary>Scrubbing snaps to cuts and markers too (when snapping is on), so landing exactly on a cut is easy.</summary>
    private long SnapScrub(long time)
    {
        _snapTime = -1;
        if (_vm is not { Snapping: true } vm || (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            return time;
        var candidates = TimelineLayout.Cuts(vm.Timeline).Concat(vm.Timeline.Markers.Select(m => m.Time)).Append(0);
        foreach (var c in candidates)
        {
            if (Math.Abs(XOf(c) - XOf(time)) <= SnapPixels)
            {
                _snapTime = c;
                return c;
            }
        }
        return time;
    }

    /// <summary>Gap nearest the pointer: before the clip whose midpoint is to the right of it.</summary>
    private int SlotAt(double x)
    {
        var time = TimeAt(x);
        long start = 0;
        var clips = _vm!.Timeline.Clips;
        for (var i = 0; i < clips.Count; i++)
        {
            if (time < start + clips[i].Duration / 2)
                return i;
            start += clips[i].Duration;
        }
        return clips.Count;
    }

    private void SelectInMarquee()
    {
        var ids = VisibleItems()
            .Where(i => i.Kind != ItemKind.Transition && _marquee.IntersectsWith(i.Rect))
            .Select(i => i.Id)
            .Distinct()
            .ToList();
        _vm!.SelectClips(ids);
    }

    private void UpdateCursor(Point p)
    {
        if (KeyAt(p) is not null)
        {
            Cursor = Cursors.Hand;
            return;
        }
        var hit = ItemAt(p);
        var onEdge = hit is { } c && c.Rect.Width > TrimZone * 3 && (p.X - c.Rect.Left <= TrimZone || c.Rect.Right - p.X <= TrimZone);
        var trimmable = hit is { } h && (h.Kind is ItemKind.Transition or ItemKind.Overlay or ItemKind.Text or ItemKind.Caption or ItemKind.Blur || (h.Kind == ItemKind.Audio && !h.Linked) ||
                                         (h.Kind == ItemKind.Main && h.Row.Kind == TrackKind.Video));
        if (onEdge && trimmable)
            Cursor = Cursors.SizeWE;
        else
            Cursor = p.Y < TrackLayout.HeaderHeight ? Cursors.IBeam : Cursors.Arrow;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_vm?.Project is null)
            return;
        var p = e.GetPosition(this);
        var modifiers = Keyboard.Modifiers;
        if ((modifiers & ModifierKeys.Control) != 0)
        {
            _vm.ZoomTimeline(e.Delta > 0 ? 1.25 : 0.8, p.X / Pps + _vm.ScrollSeconds);
            e.Handled = true;
            return;
        }
        // With more tracks than fit, the wheel scrolls the tracks (the parent
        // ScrollViewer) and Shift+wheel scrolls time, like FilmCraft. With
        // everything in view there's nothing to scroll vertically, so the
        // wheel scrolls time as before.
        if ((modifiers & ModifierKeys.Shift) == 0 && FindScroller() is { ScrollableHeight: > 0 })
            return;
        _vm.ScrollSeconds = Math.Max(0, _vm.ScrollSeconds - e.Delta / 120.0 * 60 / Pps);
        e.Handled = true;
    }

    private System.Windows.Controls.ScrollViewer? FindScroller()
    {
        DependencyObject? node = this;
        while (node is not null and not System.Windows.Controls.ScrollViewer)
            node = VisualTreeHelper.GetParent(node);
        return node as System.Windows.Controls.ScrollViewer;
    }

    // ---- Drag and drop from the media bin and Explorer -------------------------

    /// <summary>Data format the media bin uses for a drag (the media id as a string).</summary>
    public const string MediaDragFormat = "ClipForge.MediaId";

    private (TrackRow Row, long Time, int Slot)? DropTargetAt(Point p)
    {
        // Files and bin items can't go on a blur row.
        if (_vm?.Project is null || TrackLayout.RowAt(_rows, p.Y) is not { Kind: not TrackKind.Blur } row)
            return null;
        return (row, Ticks.SnapToFrame(TimeAt(p.X), _vm.Timeline.Canvas.Fps), SlotAt(p.X));
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        var accepted = e.Data.GetDataPresent(MediaDragFormat) || e.Data.GetDataPresent(DataFormats.FileDrop);
        _dropHint = accepted ? DropTargetAt(e.GetPosition(this)) : null;
        e.Effects = _dropHint is null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnDragLeave(DragEventArgs e)
    {
        base.OnDragLeave(e);
        _dropHint = null;
        InvalidateVisual();
    }

    protected override void OnDrop(DragEventArgs e)
    {
        base.OnDrop(e);
        var target = DropTargetAt(e.GetPosition(this));
        _dropHint = null;
        InvalidateVisual();
        if (target is not { } t || _vm is null)
            return;
        if (e.Data.GetData(MediaDragFormat) is string mediaId)
            _vm.DropMedia(mediaId, t.Row.Key, t.Time, t.Slot);
        else if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            _vm.DropFiles(files, t.Row.Key, t.Time, t.Slot);
        e.Handled = true;
    }

    private static bool IsAdditive() => (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0;

    // ---- Helpers -----------------------------------------------------------------

    private static double Snap(double x) => Math.Round(x) + 0.5;

    private static FormattedText Text(string text, Typeface face, double size, Brush brush, double dpi) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, size, brush, dpi);

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Color color, double thickness)
    {
        var pen = new Pen(new SolidColorBrush(color), thickness);
        pen.Freeze();
        return pen;
    }

    /// <summary>Diagonal grey hatching for transition blocks.</summary>
    private static Brush CreateHatch()
    {
        var lines = new GeometryDrawing(null, new Pen(new SolidColorBrush(Palette.Color("TextMuted")), 1.5),
            new LineGeometry(new Point(0, 8), new Point(8, 0)));
        var back = new GeometryDrawing(new SolidColorBrush(Palette.Color("ControlHover")), null, new RectangleGeometry(new Rect(0, 0, 8, 8)));
        var brush = new DrawingBrush(new DrawingGroup { Children = { back, lines } })
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 8, 8),
            ViewportUnits = BrushMappingMode.Absolute,
        };
        brush.Freeze();
        return brush;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new TimelineAutomationPeer(this);

    /// <summary>Screen readers hear the playhead time and the selected clip.</summary>
    private sealed class TimelineAutomationPeer(TimelineControl owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetNameCore() => "Timeline";

        protected override string GetHelpTextCore()
        {
            if (owner._vm is not { Project: not null } vm)
                return "";
            var selected = vm.SelectedClip is { } clip ? $"Selected: {vm.MediaName(clip)}. " : "";
            return $"{selected}Playhead at {vm.Timecode} of {vm.DurationText}.";
        }

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
    }
}
