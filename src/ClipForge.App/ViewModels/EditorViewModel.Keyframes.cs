using System;
using System.Collections.Generic;
using System.Linq;
using ClipForge.Core.Editing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>An easing for the picker under the keyframe arrows.</summary>
public sealed record EasingChoice(KeyEasing Value, string Label, string Hint)
{
    public static IReadOnlyList<EasingChoice> All { get; } =
    [
        new(KeyEasing.Smooth, "Smooth", "Starts and stops gently"),
        new(KeyEasing.Linear, "Linear", "Moves at a steady speed"),
        new(KeyEasing.Hold, "Hold", "Stays put, then jumps at the next keyframe"),
    ];

    public static EasingChoice For(KeyEasing easing) => All.FirstOrDefault(c => c.Value == easing) ?? All[0];
}

/// <summary>
/// The diamond next to a slider: shows whether that value is animated and
/// whether there's a keyframe at the playhead, and adds or removes one.
/// </summary>
public sealed partial class KeyframeToggle : ObservableObject
{
    public KeyframeToggle(AnimatedProperty property, Action<AnimatedProperty> toggle)
    {
        Property = property;
        ToggleCommand = new RelayCommand(() => toggle(property));
    }

    public AnimatedProperty Property { get; }
    public IRelayCommand ToggleCommand { get; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ToolTip))] private bool _isAnimated;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ToolTip))] private bool _isOnKey;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ToolTip))] private bool _canKey;

    public string ToolTip => !CanKey ? "Move the playhead over this item to add keyframes"
        : IsOnKey ? "Remove this keyframe"
        : IsAnimated ? "Add a keyframe here"
        : "Animate this: add a keyframe here, then move the playhead and change the value";

    internal void Show(bool animated, bool onKey, bool canKey)
    {
        IsAnimated = animated;
        IsOnKey = onKey;
        CanKey = canKey;
    }
}

/// <summary>
/// Keyframes in the inspector: a diamond beside every value that can change
/// over time, arrows to step between keyframes, and the easing of the one at
/// the playhead.
/// </summary>
/// <remarks>
/// THE RULE (as in most editors): once a value has a keyframe, changing it
/// (slider, viewer drag) sets a keyframe at the playhead instead of the fixed
/// value; without keyframes it changes the fixed value as before. Sliders of
/// animated values follow the playhead, synced in <see cref="SyncKeyframes"/>
/// under <c>_syncingInspector</c> so the sync doesn't write keys back.
/// </remarks>
public sealed partial class EditorViewModel
{
    private KeyframeToggle? _keyX, _keyY, _keySize, _keyRotation, _keyOpacity, _keyZoom, _keyPanX, _keyPanY, _keyVolume;

    public KeyframeToggle KeyX => _keyX ??= new(AnimatedProperty.X, ToggleKeyframe);
    public KeyframeToggle KeyY => _keyY ??= new(AnimatedProperty.Y, ToggleKeyframe);
    public KeyframeToggle KeySize => _keySize ??= new(AnimatedProperty.Scale, ToggleKeyframe);
    public KeyframeToggle KeyRotation => _keyRotation ??= new(AnimatedProperty.Rotation, ToggleKeyframe);
    public KeyframeToggle KeyOpacity => _keyOpacity ??= new(AnimatedProperty.Opacity, ToggleKeyframe);
    public KeyframeToggle KeyZoom => _keyZoom ??= new(AnimatedProperty.Zoom, ToggleKeyframe);
    public KeyframeToggle KeyPanX => _keyPanX ??= new(AnimatedProperty.PanX, ToggleKeyframe);
    public KeyframeToggle KeyPanY => _keyPanY ??= new(AnimatedProperty.PanY, ToggleKeyframe);
    public KeyframeToggle KeyVolume => _keyVolume ??= new(AnimatedProperty.Volume, ToggleKeyframe);

    private IEnumerable<KeyframeToggle> KeyToggles => [KeyX, KeyY, KeySize, KeyRotation, KeyOpacity, KeyZoom, KeyPanX, KeyPanY, KeyVolume];

    public static IReadOnlyList<EasingChoice> EasingChoices => EasingChoice.All;

    /// <summary>Easing of the keyframe(s) at the playhead; null when the playhead isn't on one.</summary>
    [ObservableProperty] private EasingChoice? _keyEasing;

    /// <summary>The item the inspector shows (and whose keyframes it edits).</summary>
    public IAnimatedItem? KeyTarget => SelectedOverlay ?? SelectedText ?? (IAnimatedItem?)SelectedAudio?.Clip ?? SelectedBlur ?? (IAnimatedItem?)SelectedClip;

    public bool HasKeyTarget => KeyTarget is not null;

    public bool TargetIsAnimated => KeyTarget?.Keyframes is not null;

    public bool KeyAtPlayhead => KeyTarget is { } item && KeyTimeIn(item) is { } time && KeyTimesNear(item, time).Any();

    public string KeyframeSummary => KeyTarget is { } item && TimelineEdits.VisibleKeyTimes(Timeline, item).Count is var count and > 0
        ? count == 1 ? "1 keyframe" : $"{count} keyframes"
        : "";

    /// <summary>The playhead's time inside <paramref name="item"/>, or null when it's outside.</summary>
    private long? KeyTimeIn(IAnimatedItem item) => TimelineEdits.ItemTimeAt(Timeline, item.Id, Playhead);

    /// <summary>Like <see cref="KeyTimeIn"/>, but outside the item it's the item's nearest moment, so there's always a value to show.</summary>
    private long ShownKeyTime(IAnimatedItem item)
    {
        if (KeyTimeIn(item) is { } time)
            return time;
        if (Blurs.Find(Timeline, item.Id) is var (index, blur))
        {
            var clipStart = TimelineLayout.StartOf(Timeline, index);
            var clip = Timeline.Clips[index];
            var nearest = Blurs.ToSource(clip, clipStart, Math.Clamp(Playhead, clipStart, clipStart + clip.Duration));
            return Math.Clamp(nearest, blur.From, blur.Duration);
        }
        return Math.Clamp(Playhead - (TimelineEdits.FindAnimated(Timeline, item.Id)?.Start ?? 0), 0, item.Duration);
    }

    private IEnumerable<long> KeyTimesNear(IAnimatedItem item, long time)
    {
        var tolerance = Ticks.Frame(Timeline.Canvas.Fps) / 2;
        return TimelineEdits.VisibleKeyTimes(Timeline, item).Where(t => Math.Abs(t - time) <= tolerance);
    }

    /// <summary>
    /// Inspector edit of a value: when it's animated, sets the keyframe at the
    /// playhead and returns true; otherwise returns false so the caller changes
    /// the fixed value.
    /// </summary>
    private bool TryKey(AnimatedProperty property, double value, string what)
    {
        if (_syncingInspector || KeyTarget is not { } item || !item.IsAnimated(property))
            return false;
        if (KeyTimeIn(item) is not { } time)
        {
            Message = "Move the playhead over the selected item to change its keyframes.";
            SyncKeyframes();
            return true;
        }
        // Merge key per value, item and time: one slider drag on one keyframe is one undo step.
        ApplyTimeline($"change {what}", TimelineEdits.SetKeyframe(Timeline, item.Id, property, time, value), $"key-{what}-{item.Id}-{time}");
        return true;
    }

    /// <summary>The diamond: adds a keyframe with the current value, or removes the one at the playhead.</summary>
    private void ToggleKeyframe(AnimatedProperty property)
    {
        if (KeyTarget is not { } item || !item.Supports(property))
            return;
        if (KeyTimeIn(item) is not { } time)
        {
            Message = "Move the playhead over the selected item to add a keyframe.";
            return;
        }
        var tolerance = Ticks.Frame(Timeline.Canvas.Fps) / 2;
        var keys = item.Keyframes?.Track(property)?.Keys ?? [];
        var onKey = keys.Any(k => Math.Abs(k.Time - time) <= tolerance);
        if (onKey && keys.Count == 1)
        {
            // The last keyframe: stop animating, keeping the value it had.
            ApplyTimeline("stop animating", TimelineEdits.ClearKeyframes(Timeline, item.Id, property, item.ValueAt(property, time)));
        }
        else if (onKey)
        {
            ApplyTimeline("remove keyframe", TimelineEdits.RemoveKeyframe(Timeline, item.Id, property, time));
        }
        else
        {
            var first = !item.IsAnimated(property);
            ApplyTimeline("add keyframe", TimelineEdits.SetKeyframe(Timeline, item.Id, property, time, item.ValueAt(property, time)));
            if (first)
                Message = "Keyframe added. Move the playhead and change the value to animate it.";
        }
        SyncInspector();
    }

    [RelayCommand]
    private void PreviousKeyframe() => StepKeyframe(-1);

    [RelayCommand]
    private void NextKeyframe() => StepKeyframe(1);

    /// <summary>Moves the playhead to the selected item's previous or next keyframe.</summary>
    public void StepKeyframe(int direction)
    {
        if (KeyTarget is not { } item)
            return;
        var times = TimelineEdits.VisibleKeyTimes(Timeline, item).Select(t => TimelineEdits.TimelineTimeOf(Timeline, item.Id, t)).Order().ToList();
        var half = Ticks.Frame(Timeline.Canvas.Fps) / 2;
        long? target = direction < 0
            ? times.Where(t => t < Playhead - half).Select(t => (long?)t).LastOrDefault()
            : times.Where(t => t > Playhead + half).Select(t => (long?)t).FirstOrDefault();
        if (target is { } t)
        {
            IsPlaying = false;
            Seek(t);
        }
    }

    partial void OnKeyEasingChanged(EasingChoice? value)
    {
        if (_syncingInspector || value is null || KeyTarget is not { } item || KeyTimeIn(item) is not { } time || !KeyTimesNear(item, time).Any())
            return;
        ApplyTimeline("change easing", TimelineEdits.SetKeyframeEasing(Timeline, item.Id, KeyTimesNear(item, time).First(), value.Value));
    }

    /// <summary>Removes every keyframe of the selected item; each value keeps what it shows at the playhead.</summary>
    [RelayCommand]
    private void RemoveAllKeyframes()
    {
        if (KeyTarget is not { Keyframes: { } keys } item)
            return;
        var time = ShownKeyTime(item);
        var timeline = Timeline;
        foreach (var track in keys.Tracks)
            timeline = TimelineEdits.ClearKeyframes(timeline, item.Id, track.Property, item.ValueAt(track.Property, time)).Timeline;
        ApplyTimeline("remove keyframes", new EditResult(timeline, 0, item.Id));
        SyncInspector();
    }

    /// <summary>
    /// Timeline diamond drag: moves an item's keys at <paramref name="from"/>
    /// (item time) and returns where they landed (snapped to a frame, kept inside the item).
    /// </summary>
    public long MoveKeyframes(string itemId, long from, long to, string mergeKey)
    {
        if (Blurs.Find(Timeline, itemId) is var (clipIndex, blur) && Blurs.Window(Timeline, clipIndex, blur, null) is var (start, _))
        {
            // The timeline counts from the blur's visible start; its keys are in media time.
            var clipStart = TimelineLayout.StartOf(Timeline, clipIndex);
            var clip = Timeline.Clips[clipIndex];
            var grabbed = Blurs.ToSource(clip, clipStart, start + from);
            var key = TimelineEdits.VisibleKeyTimes(Timeline, blur).OrderBy(t => Math.Abs(t - grabbed)).FirstOrDefault(grabbed);
            var target = Blurs.ToSource(clip, clipStart, Math.Clamp(start + to, clipStart, clipStart + clip.Duration));
            var moved = TimelineEdits.MoveKeyframes(Timeline, itemId, key, Math.Clamp(target, blur.From, blur.Duration));
            ApplyTimeline("move keyframe", moved, mergeKey);
            return TimelineEdits.TimelineTimeOf(Timeline, itemId, key + moved.Applied) - start;
        }
        var result = TimelineEdits.MoveKeyframes(Timeline, itemId, from, to);
        if (result.Timeline == Timeline)
            return from;
        ApplyTimeline("move keyframe", result, mergeKey);
        return from + result.Applied;
    }

    /// <summary>
    /// Refreshes the diamonds, the easing picker and the sliders of animated
    /// values for the playhead. Cheap; runs on every playhead move while an item is selected.
    /// </summary>
    private void SyncKeyframes()
    {
        var item = KeyTarget;
        var time = item is null ? null : KeyTimeIn(item);
        var tolerance = Ticks.Frame(Timeline.Canvas.Fps) / 2;
        foreach (var toggle in KeyToggles)
        {
            var supported = item?.Supports(toggle.Property) == true;
            var animated = supported && item!.IsAnimated(toggle.Property);
            var onKey = animated && time is { } t && item!.Keyframes!.Track(toggle.Property)!.Keys.Any(k => Math.Abs(k.Time - t) <= tolerance);
            toggle.Show(animated, onKey, supported && time is not null);
        }

        var wasSyncing = _syncingInspector;
        _syncingInspector = true;
        try
        {
            if (item?.Keyframes is not null)
                ShowAnimatedValues(item, ShownKeyTime(item));
            var keyHere = item is not null && time is { } at ? item.Keyframes?.Tracks.SelectMany(t => t.Keys).FirstOrDefault(k => Math.Abs(k.Time - at) <= tolerance) : null;
            KeyEasing = keyHere is null ? null : EasingChoice.For(keyHere.Easing);
        }
        finally
        {
            _syncingInspector = wasSyncing;
        }
        OnPropertyChanged(nameof(KeyTarget));
        OnPropertyChanged(nameof(HasKeyTarget));
        OnPropertyChanged(nameof(TargetIsAnimated));
        OnPropertyChanged(nameof(KeyAtPlayhead));
        OnPropertyChanged(nameof(KeyframeSummary));
    }

    /// <summary>Writes the values of animated properties at <paramref name="time"/> into their sliders.</summary>
    private void ShowAnimatedValues(IAnimatedItem item, long time)
    {
        double V(AnimatedProperty p) => item.ValueAt(p, time);
        bool A(AnimatedProperty p) => item.IsAnimated(p);
        switch (item)
        {
            case TimelineClip:
                if (A(AnimatedProperty.Zoom)) ClipZoom = V(AnimatedProperty.Zoom) * 100;
                if (A(AnimatedProperty.PanX)) ClipPanX = V(AnimatedProperty.PanX) * 100;
                if (A(AnimatedProperty.PanY)) ClipPanY = V(AnimatedProperty.PanY) * 100;
                if (A(AnimatedProperty.Volume)) ClipVolume = V(AnimatedProperty.Volume) * 100;
                break;
            case AudioClip:
                if (A(AnimatedProperty.Volume)) AudioVolume = V(AnimatedProperty.Volume) * 100;
                break;
            case BlurRegion blur:
                if (A(AnimatedProperty.X)) BlurX = Math.Round(V(AnimatedProperty.X) * 100, 1);
                if (A(AnimatedProperty.Y)) BlurY = Math.Round(V(AnimatedProperty.Y) * 100, 1);
                if (A(AnimatedProperty.Scale)) BlurSize = Math.Round(blur.Rect.Width * V(AnimatedProperty.Scale) * 100, 1);
                break;
            case OverlayClip overlay:
                if (A(AnimatedProperty.X)) OverlayX = Math.Round(V(AnimatedProperty.X) * 100, 1);
                if (A(AnimatedProperty.Y)) OverlayY = Math.Round(V(AnimatedProperty.Y) * 100, 1);
                if (A(AnimatedProperty.Scale)) OverlaySize = Math.Round(overlay.Rect.Width * V(AnimatedProperty.Scale) * 100, 1);
                if (A(AnimatedProperty.Rotation)) OverlayRotation = Math.Round(V(AnimatedProperty.Rotation));
                if (A(AnimatedProperty.Opacity)) OverlayOpacity = Math.Round(V(AnimatedProperty.Opacity) * 100);
                break;
            case TextClip text:
                if (A(AnimatedProperty.X)) TextX = Math.Round(V(AnimatedProperty.X) * 100, 1);
                if (A(AnimatedProperty.Y)) TextY = Math.Round(V(AnimatedProperty.Y) * 100, 1);
                if (A(AnimatedProperty.Scale)) TextSize = Math.Round(text.Style.Size * V(AnimatedProperty.Scale) * 100, 1);
                if (A(AnimatedProperty.Rotation)) TextRotation = Math.Round(V(AnimatedProperty.Rotation));
                if (A(AnimatedProperty.Opacity)) TextOpacity = Math.Round(V(AnimatedProperty.Opacity) * 100);
                break;
        }
    }
}
