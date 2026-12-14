using System;
using System.Linq;
using ClipForge.Core.Editing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>
/// Blurs: drawing them in the preview, their panel on the Clip tab, and the
/// conversions their keyframes need (a blur's times are media times, see <see cref="BlurRegion"/>).
/// </summary>
public sealed partial class EditorViewModel
{
    /// <summary>The look of the last blur. Someone hiding three things usually wants them to match.</summary>
    private static BlurRegion s_blurLook = new() { Id = "" };

    /// <summary>The Blur tool is on: the next drag in the preview draws a blur.</summary>
    [ObservableProperty] private bool _isDrawingBlur;

    [ObservableProperty] private BlurStyle _blurStyle;
    [ObservableProperty] private BlurShape _blurShape;
    [ObservableProperty] private double _blurStrength = 50;
    [ObservableProperty] private string _blurColor = "000000";
    [ObservableProperty] private double _blurX;
    [ObservableProperty] private double _blurY;
    [ObservableProperty] private double _blurSize = 30;

    public BlurRegion? SelectedBlur => SelectedIds.Select(id => Blurs.Find(Timeline, id)?.Blur).FirstOrDefault(b => b is not null);

    public bool HasSelectedBlur => SelectedBlur is not null;
    public bool SelectedBlurIsSolid => SelectedBlur?.Style == BlurStyle.Solid;

    /// <summary>Pictures and freeze frames show one moment, so a blur on them has no start or end to set.</summary>
    public bool CanTrimBlur => SelectedBlur is { } blur && Blurs.Find(Timeline, blur.Id) is var (index, _)
        && !Blurs.IsStill(Timeline.Clips[index], MediaFor(Timeline.Clips[index]));

    public bool BlurIsTrimmed => CanTrimBlur && SelectedBlur is { } blur && (blur.From > 0 || blur.To is not null);

    public string BlurTimeText
    {
        get
        {
            if (SelectedBlurWindow is not var (start, end))
                return "The part this blur covers is trimmed off.";
            return BlurIsTrimmed
                ? $"Covers {Ticks.Timecode(start, Timeline.Canvas.Fps)} to {Ticks.Timecode(end, Timeline.Canvas.Fps)}."
                : "Covers the whole clip.";
        }
    }

    private (long Start, long End)? SelectedBlurWindow =>
        SelectedBlur is { } blur && Blurs.Find(Timeline, blur.Id) is var (index, _)
            ? Blurs.Window(Timeline, index, blur, MediaFor(Timeline.Clips[index]))
            : null;

    private bool BlurLocked()
    {
        if (!Timeline.VideoLocked)
            return false;
        Message = "The video track is locked. Unlock it in the timeline header to change its blurs.";
        return true;
    }

    /// <summary>B: turns the Blur tool on or off.</summary>
    [RelayCommand]
    private void ToggleBlurTool()
    {
        if (IsDrawingBlur)
        {
            IsDrawingBlur = false;
            Message = "";
            return;
        }
        if (Project is null || Timeline.Clips.Count == 0 || BlurLocked())
            return;
        ClosePreview();
        IsPlaying = false;
        IsDrawingBlur = true;
        Message = "Drag over what you want to hide. Press Esc to cancel.";
    }

    public void CancelBlurTool()
    {
        if (!IsDrawingBlur)
            return;
        IsDrawingBlur = false;
        Message = "";
    }

    /// <summary>Adds a blur over <paramref name="area"/> of the picture shown at the playhead.</summary>
    public void AddBlurAt(OverlayRect area)
    {
        IsDrawingBlur = false;
        if (Project is null || Timeline.Clips.Count == 0 || BlurLocked())
            return;
        var index = TimelineLayout.IndexAt(Timeline, Playhead);
        var clip = Timeline.Clips[index < 0 ? Timeline.Clips.Count - 1 : index];
        var result = TimelineEdits.AddBlur(Timeline, clip.Id, area, s_blurLook);
        ApplyTimeline("add blur", result);
        if (result.ClipId is null)
            return;
        SelectedIds = [result.ClipId];
        InspectorTab = InspectorTab.Clip;
        Message = "";
    }

    // ---- Panel ------------------------------------------------------------------

    partial void OnBlurStyleChanged(BlurStyle value) => UpdateBlurLook("style", b => b with { Style = value });
    partial void OnBlurShapeChanged(BlurShape value) => UpdateBlurLook("shape", b => b with { Shape = value });
    partial void OnBlurStrengthChanged(double value) => UpdateBlurLook("strength", b => b with { Strength = value / 100 });

    partial void OnBlurColorChanged(string value)
    {
        var hex = new string(value.Where(Uri.IsHexDigit).ToArray());
        if (hex.Length == 6)
            UpdateBlurLook("color", b => b with { Color = hex.ToUpperInvariant() });
    }

    [RelayCommand]
    private void SetBlurColor(string color) => BlurColor = color;

    partial void OnBlurXChanged(double value)
    {
        if (!TryKey(AnimatedProperty.X, value / 100, "position"))
            UpdateBlur("position", b => b with { Rect = b.Rect with { X = value / 100 } });
    }

    partial void OnBlurYChanged(double value)
    {
        if (!TryKey(AnimatedProperty.Y, value / 100, "position"))
            UpdateBlur("position", b => b with { Rect = b.Rect with { Y = value / 100 } });
    }

    partial void OnBlurSizeChanged(double value)
    {
        if (SelectedBlur is { } blur && TryKey(AnimatedProperty.Scale, value / 100 / Math.Max(TimelineEdits.MinBlurSize, blur.Rect.Width), "size"))
            return;
        UpdateBlur("size", b => b with { Rect = ResizeAroundCentre(value)(b.Rect) });
    }

    private void UpdateBlurLook(string what, Func<BlurRegion, BlurRegion> change)
    {
        if (UpdateBlur(what, change) && SelectedBlur is { } blur)
            s_blurLook = blur with { Id = "" };
    }

    private bool UpdateBlur(string what, Func<BlurRegion, BlurRegion> change)
    {
        if (_syncingInspector || SelectedBlur is not { } blur || BlurLocked())
            return false;
        ApplyTimeline($"change blur {what}", TimelineEdits.UpdateBlur(Timeline, blur.Id, change), $"blur-{what}-{blur.Id}");
        return true;
    }

    [RelayCommand]
    private void BlurStartHere() => TrimBlurToPlayhead(TrimEdge.Start);

    [RelayCommand]
    private void BlurEndHere() => TrimBlurToPlayhead(TrimEdge.End);

    private void TrimBlurToPlayhead(TrimEdge edge)
    {
        if (Project is not { } project || SelectedBlur is not { } blur || SelectedBlurWindow is not var (start, end) || BlurLocked())
            return;
        // Past its other end the blur would vanish; nothing sensible to do with that.
        if (edge == TrimEdge.Start ? Playhead >= end : Playhead <= start)
        {
            Message = edge == TrimEdge.Start ? "The blur ends before this point. Move the playhead back first." : "The blur starts after this point. Move the playhead forward first.";
            return;
        }
        var delta = Playhead - (edge == TrimEdge.Start ? start : end);
        ApplyTimeline(edge == TrimEdge.Start ? "start blur here" : "end blur here",
            TimelineEdits.TrimBlur(project.Timeline, blur.Id, edge, delta, project.MediaById));
    }

    [RelayCommand]
    private void BlurWholeClip()
    {
        if (Project is not { } project || SelectedBlur is not { } blur || BlurLocked())
            return;
        // Further than any clip is long; TrimBlur stops at the clip's edges and leaves the blur open there.
        var far = project.Timeline.Duration + Ticks.PerSecond;
        var opened = TimelineEdits.TrimBlur(project.Timeline, blur.Id, TrimEdge.Start, -far, project.MediaById).Timeline;
        ApplyTimeline("blur the whole clip", TimelineEdits.TrimBlur(opened, blur.Id, TrimEdge.End, far, project.MediaById));
    }

    // ---- Preview drags ------------------------------------------------------------

    /// <summary>Moves the selected blur's corner (fractions of the picture). Animated, that's a keyframe at the playhead.</summary>
    public void MoveBlurTo(double x, double y, string mergeKey)
    {
        if (SelectedBlur is not { } blur || Timeline.VideoLocked)
            return;
        var result = blur.IsAnimated(AnimatedProperty.X) || blur.IsAnimated(AnimatedProperty.Y)
            ? KeyBoth(blur, x, y)
            : TimelineEdits.UpdateBlur(Timeline, blur.Id, b => b with { Rect = b.Rect with { X = x, Y = y } });
        ApplyTimeline("move blur", result, mergeKey);
        SyncItemPanels();
    }

    /// <summary>Gives the selected blur the area dragged in the preview.</summary>
    public void ResizeBlurTo(OverlayRect area, string mergeKey)
    {
        if (SelectedBlur is not { } blur || Timeline.VideoLocked)
            return;
        EditResult result;
        if (blur.IsAnimated(AnimatedProperty.Scale))
        {
            if (KeyTimeIn(blur) is not { } time)
                return;
            result = TimelineEdits.SetKeyframe(Timeline, blur.Id, AnimatedProperty.Scale, time, area.Width / Math.Max(TimelineEdits.MinBlurSize, blur.Rect.Width));
        }
        else
        {
            result = TimelineEdits.UpdateBlur(Timeline, blur.Id, b => b with { Rect = area });
            // With an animated position, the corner lives in the keyframes.
            foreach (var (property, value) in new[] { (AnimatedProperty.X, area.X), (AnimatedProperty.Y, area.Y) })
            {
                if (blur.IsAnimated(property) && KeyTimeIn(blur) is { } time)
                    result = TimelineEdits.SetKeyframe(result.Timeline, blur.Id, property, time, value);
            }
        }
        ApplyTimeline("resize blur", result, mergeKey);
        SyncItemPanels();
    }

    private void SyncBlurPanel()
    {
        if (SelectedBlur is { } blur)
        {
            var wasSyncing = _syncingInspector;
            _syncingInspector = true;
            BlurStyle = blur.Style;
            BlurShape = blur.Shape;
            BlurStrength = Math.Round(blur.Strength * 100);
            BlurColor = blur.Color;
            BlurX = Math.Round(blur.Rect.X * 100, 1);
            BlurY = Math.Round(blur.Rect.Y * 100, 1);
            BlurSize = Math.Round(blur.Rect.Width * 100, 1);
            _syncingInspector = wasSyncing;
        }
        foreach (var name in BlurPanelProperties)
            OnPropertyChanged(name);
    }

    private static readonly string[] BlurPanelProperties =
    [
        nameof(SelectedBlur), nameof(HasSelectedBlur), nameof(SelectedBlurIsSolid), nameof(CanTrimBlur), nameof(BlurIsTrimmed), nameof(BlurTimeText),
    ];
}
