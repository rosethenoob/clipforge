using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ClipForge.Core.Editing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>Inspector tabs; kept in the view model so commands (T, double-click a transition, Add files) can open the right one.</summary>
public enum InspectorTab { Clip, Text, Transition, Media, Frame, Export }

/// <summary>A transition style for the picker.</summary>
public sealed record TransitionChoice(TransitionKind Kind)
{
    public string Label => Transitions.Label(Kind);
}

/// <summary>
/// Editor stage 2, inspector: speed, reverse, freeze frames, detached sound,
/// animated zoom/pan, transitions, lane audio levels and fades, and overlay
/// position and green screen.
/// </summary>
/// <remarks>
/// Sliders write through <see cref="UpdateSelected"/>-style helpers with one
/// merge key per property and item, so a whole slider drag is one undo step.
/// <c>_syncingInspector</c> stops the values written by a sync from being
/// treated as user edits.
/// </remarks>
public sealed partial class EditorViewModel
{
    [ObservableProperty] private InspectorTab _inspectorTab = InspectorTab.Clip;

    public static IReadOnlyList<double> SpeedPresets { get; } = [0.25, 0.5, 1, 1.5, 2, 4];
    public IReadOnlyList<TransitionChoice> TransitionChoices { get; } = Enum.GetValues<TransitionKind>().Select(k => new TransitionChoice(k)).ToList();

    // ---- Clip: speed, reverse, freeze, sound ------------------------------------

    [ObservableProperty] private double _clipSpeed = 1;
    [ObservableProperty] private bool _clipReverse;

    public bool SelectedIsHold => SelectedClip?.Hold == true;
    public bool SelectedAudioDetached => SelectedClip?.AudioDetached == true;
    public string? DetachProblem => SelectedClip is { } clip ? TimelineEdits.WhyCantDetach(clip, MediaFor(clip)) : null;
    public bool CanDetach => SelectedClip is not null && DetachProblem is null;
    public bool ShowLongReverseWarning => SelectedClip is { Reverse: true } clip && clip.SourceDuration > 30 * Ticks.PerSecond;

    partial void OnClipSpeedChanged(double value)
    {
        if (_syncingInspector || Project is null || SelectedClip is not { } clip || Locked())
            return;
        if (clip.AudioDetached)
        {
            Message = "Put the sound back on this clip before changing its speed.";
            SyncInspector();
            return;
        }
        ApplyTimeline("change speed", TimelineEdits.SetSpeed(Timeline, clip.Id, value), $"speed-{clip.Id}");
    }

    [RelayCommand]
    private void SetSpeed(double speed) => ClipSpeed = speed;

    partial void OnClipReverseChanged(bool value)
    {
        if (_syncingInspector || Project is null || SelectedClip is not { } clip || Locked())
            return;
        if (clip.AudioDetached)
        {
            Message = "Put the sound back on this clip before playing it backward.";
            SyncInspector();
            return;
        }
        ApplyTimeline(value ? "play backward" : "play forward", TimelineEdits.SetReverse(Timeline, clip.Id, value));
    }

    /// <summary>F: freezes the frame under the playhead for two seconds.</summary>
    [RelayCommand]
    private void FreezeFrame()
    {
        if (Project is not { } project || Locked())
            return;
        var result = TimelineEdits.InsertFreeze(project.Timeline, Playhead, project.MediaById);
        if (result.ClipId is null)
        {
            Message = "Freeze frames work on video clips. Move the playhead over one first.";
            return;
        }
        ApplyTimeline("freeze frame", result);
        SelectedIds = [result.ClipId];
    }

    [RelayCommand]
    private void DetachAudio()
    {
        if (Project is not { } project || SelectedClip is not { } clip || Locked())
            return;
        if (DetachProblem is { } problem)
        {
            Message = problem;
            return;
        }
        var result = TimelineEdits.DetachAudio(project.Timeline, clip.Id, project.MediaById, Previews.IsSilent);
        ApplyTimeline("move sound to its own track", result);
        if (result.ClipId is not null)
            SelectedIds = [result.ClipId];
    }

    [RelayCommand]
    private void ReattachAudio()
    {
        var id = SelectedClip?.Id ?? SelectedAudio?.Clip.Id;
        if (id is null || Locked())
            return;
        var result = TimelineEdits.ReattachAudio(Timeline, id);
        ApplyTimeline("put sound back", result);
        if (result.ClipId is not null)
            SelectedIds = [result.ClipId];
    }

    /// <summary>Frees detached sound from its clip so it can be moved anywhere.</summary>
    [RelayCommand]
    private void UnlinkAudio()
    {
        if (SelectedAudio is not { } selected || selected.Clip.LinkedClipId is null)
            return;
        ApplyTimeline("unlink sound", TimelineEdits.UnlinkAudio(Timeline, selected.Clip.Id));
    }


    // ---- Transitions ------------------------------------------------------------

    [ObservableProperty] private TransitionChoice? _transitionChoice;
    [ObservableProperty] private double _transitionSeconds = 0.5;
    [ObservableProperty] private bool _hasTransitionAtCut;

    /// <summary>The cut the Transition tab is about: the selected transition, else the cut nearest the playhead.</summary>
    private string? TransitionCut => SelectedTransitionId ?? TimelineEdits.CutNearest(Timeline, Playhead);

    public string CutTransitionText
    {
        get
        {
            if (TransitionCut is not { } id)
                return "Transitions go between clips. Split a clip or add another one first.";
            var index = TimelineLayout.IndexOf(Timeline, id);
            var cut = TimelineLayout.StartOf(Timeline, index) + Timeline.Clips[index].Duration;
            return $"Cut at {Ticks.Timecode(cut, Timeline.Canvas.Fps)}, between clips {index + 1} and {index + 2}";
        }
    }

    private void SyncTransitionPanel()
    {
        _syncingInspector = true;
        try
        {
            var transition = TransitionCut is { } id ? Timeline.Transitions.FirstOrDefault(t => t.AfterClipId == id) : null;
            HasTransitionAtCut = transition is not null;
            TransitionChoice = transition is null ? null : TransitionChoices.First(c => c.Kind == transition.Kind);
            TransitionSeconds = Math.Round(Ticks.ToSeconds(transition?.Duration ?? Transitions.DefaultDuration), 2);
        }
        finally
        {
            _syncingInspector = false;
        }
        OnPropertyChanged(nameof(CutTransitionText));
    }

    partial void OnTransitionChoiceChanged(TransitionChoice? value)
    {
        if (_syncingInspector || value is null || TransitionCut is not { } id || Locked())
            return;
        ApplyTimeline("change transition", TimelineEdits.SetTransition(Timeline, id, value.Kind, Ticks.FromSeconds(TransitionSeconds)));
        SyncTransitionPanel();
    }

    partial void OnTransitionSecondsChanged(double value)
    {
        if (_syncingInspector || TransitionCut is not { } id || Timeline.Transitions.FirstOrDefault(t => t.AfterClipId == id) is not { } transition || Locked())
            return;
        ApplyTimeline("change transition length", TimelineEdits.SetTransition(Timeline, id, transition.Kind, Ticks.FromSeconds(value)), $"transition-{id}");
    }

    /// <summary>T: a crossfade on the cut nearest the playhead.</summary>
    [RelayCommand]
    private void AddTransition()
    {
        if (TimelineEdits.CutNearest(Timeline, Playhead) is not { } id || Locked())
        {
            if (Timeline.Clips.Count < 2)
                Message = "Transitions go between clips. Split a clip (S) or add another one first.";
            return;
        }
        var kind = Timeline.Transitions.FirstOrDefault(t => t.AfterClipId == id)?.Kind ?? TransitionKind.Fade;
        var result = TimelineEdits.SetTransition(Timeline, id, kind, Transitions.DefaultDuration);
        if (ReferenceEquals(result.Timeline, Timeline) && Timeline.Transitions.All(t => t.AfterClipId != id))
        {
            Message = "Those clips are too short for a transition.";
            return;
        }
        ApplyTimeline("add transition", result);
        SelectTransition(id, inspect: true);
    }

    [RelayCommand]
    private void RemoveTransition(string? afterClipId)
    {
        if ((afterClipId ?? TransitionCut) is not { } id || Locked())
            return;
        ApplyTimeline("remove transition", TimelineEdits.RemoveTransition(Timeline, id));
        SyncTransitionPanel();
    }

    [RelayCommand]
    private void TransitionOnAllCuts()
    {
        if (Locked())
            return;
        var kind = TransitionChoice?.Kind ?? TransitionKind.Fade;
        ApplyTimeline("transition on every cut", TimelineEdits.SetTransitionOnAllCuts(Timeline, kind, Ticks.FromSeconds(TransitionSeconds)));
        SyncTransitionPanel();
    }

    // ---- Lane audio ----------------------------------------------------------------

    [ObservableProperty] private double _audioVolume = 100;
    [ObservableProperty] private double _audioFadeIn;
    [ObservableProperty] private double _audioFadeOut;
    [ObservableProperty] private double _laneGain = 100;
    [ObservableProperty] private string _laneName = "";

    public string SelectedAudioText => SelectedAudio is { } a
        ? $"{(a.Clip.LinkedClipId is not null ? "Clip sound" : Project?.MediaById.GetValueOrDefault(a.Clip.MediaId)?.Name ?? "Missing file")} · {a.Lane.Name}"
        : "";

    public bool SelectedAudioLinked => SelectedAudio?.Clip.LinkedClipId is not null;

    /// <summary>Longest fade the selected sound allows, for the slider maximum.</summary>
    public double AudioFadeMax => SelectedAudio is { } a ? Math.Max(0.1, Math.Min(10, Ticks.ToSeconds(a.Clip.Duration))) : 10;

    partial void OnAudioVolumeChanged(double value)
    {
        if (!TryKey(AnimatedProperty.Volume, value / 100, "volume"))
            UpdateAudio("volume", a => a with { Volume = value / 100 });
    }
    partial void OnAudioFadeInChanged(double value) => UpdateAudio("fade in", a => a with { FadeIn = Ticks.FromSeconds(value) });
    partial void OnAudioFadeOutChanged(double value) => UpdateAudio("fade out", a => a with { FadeOut = Ticks.FromSeconds(value) });

    partial void OnLaneGainChanged(double value) => UpdateLane("track volume", l => l with { Gain = Math.Clamp(value / 100, 0, 4) });
    partial void OnLaneNameChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            UpdateLane("rename track", l => l with { Name = value.Trim() });
    }

    private void UpdateAudio(string what, Func<AudioClip, AudioClip> change)
    {
        if (_syncingInspector || SelectedAudio is not { } a)
            return;
        if (a.Lane.Locked)
        {
            LockedLane();
            return;
        }
        ApplyTimeline($"change {what}", TimelineEdits.UpdateAudioClip(Timeline, a.Clip.Id, change), $"audio-{what}-{a.Clip.Id}");
    }

    private void UpdateLane(string what, Func<AudioLane, AudioLane> change)
    {
        if (_syncingInspector || SelectedAudio is not { } a)
            return;
        ApplyTimeline(what, TimelineEdits.UpdateLane(Timeline, a.Lane.Id, change), $"lane-{what}-{a.Lane.Id}");
    }

    // ---- Overlays ------------------------------------------------------------------

    [ObservableProperty] private double _overlayX;
    [ObservableProperty] private double _overlayY;
    [ObservableProperty] private double _overlaySize = 40;
    [ObservableProperty] private bool _chromaEnabled;
    [ObservableProperty] private string _chromaColor = "00FF00";
    [ObservableProperty] private double _chromaSimilarity = 15;
    [ObservableProperty] private double _chromaBlend = 5;

    public string SelectedOverlayText => SelectedOverlay is { } o ? Project?.MediaById.GetValueOrDefault(o.MediaId)?.Name ?? "Missing file" : "";

    public bool SelectedOverlayIsVideo => SelectedOverlay is { } o && Project?.MediaById.GetValueOrDefault(o.MediaId)?.Kind == MediaKind.Video;

    partial void OnOverlayXChanged(double value)
    {
        if (!TryKey(AnimatedProperty.X, value / 100, "position"))
            UpdateOverlayRect("position", r => r with { X = value / 100 });
    }

    partial void OnOverlayYChanged(double value)
    {
        if (!TryKey(AnimatedProperty.Y, value / 100, "position"))
            UpdateOverlayRect("position", r => r with { Y = value / 100 });
    }

    /// <summary>
    /// Size is the width in % of the frame; height follows so the picture keeps
    /// its shape. Animated, it's a keyframe of the size multiplier (shown size ÷ box width).
    /// </summary>
    partial void OnOverlaySizeChanged(double value)
    {
        if (SelectedOverlay is { } overlay && TryKey(AnimatedProperty.Scale, value / 100 / Math.Max(0.01, overlay.Rect.Width), "size"))
            return;
        UpdateOverlayRect("size", ResizeAroundCentre(value));
    }

    private static Func<OverlayRect, OverlayRect> ResizeAroundCentre(double value) => r =>
    {
        var width = Math.Clamp(value / 100, 0.02, 1);
        var height = r.Width > 0 ? r.Height * width / r.Width : width;
        // Grow around the centre, so the picture doesn't run away to the right.
        return new OverlayRect(r.X + (r.Width - width) / 2, r.Y + (r.Height - height) / 2, width, Math.Min(1, height));
    };

    partial void OnChromaEnabledChanged(bool value) => UpdateOverlay("green screen", o => o with { ChromaKey = value ? CurrentKey() : null });
    partial void OnChromaColorChanged(string value) => UpdateOverlay("key color", o => o.ChromaKey is null ? o : o with { ChromaKey = CurrentKey() });
    partial void OnChromaSimilarityChanged(double value) => UpdateOverlay("key strength", o => o.ChromaKey is null ? o : o with { ChromaKey = CurrentKey() });
    partial void OnChromaBlendChanged(double value) => UpdateOverlay("key softness", o => o.ChromaKey is null ? o : o with { ChromaKey = CurrentKey() });

    private ChromaKey CurrentKey() => new()
    {
        Color = ChromaColor,
        Similarity = Math.Clamp(ChromaSimilarity / 100, 0.01, 1),
        Blend = Math.Clamp(ChromaBlend / 100, 0, 1),
    };

    /// <summary>Colour picked from the preview with the eyedropper (RRGGBB).</summary>
    public void PickChromaColor(byte r, byte g, byte b)
    {
        ChromaColor = string.Create(CultureInfo.InvariantCulture, $"{r:X2}{g:X2}{b:X2}");
        if (!ChromaEnabled)
            ChromaEnabled = true;
    }

    /// <summary>
    /// Viewer drag of the selected overlay to a new top-left corner, one undo
    /// step per drag. With position keyframes, it sets the keyframe at the playhead.
    /// </summary>
    public void MoveOverlayTo(double x, double y, string mergeKey)
    {
        if (SelectedOverlay is not { } overlay || Timeline.OverlaysLocked)
            return;
        var result = overlay.IsAnimated(AnimatedProperty.X) || overlay.IsAnimated(AnimatedProperty.Y)
            ? KeyBoth(overlay, x, y)
            : TimelineEdits.UpdateOverlay(Timeline, overlay.Id, o => o with { Rect = (o.Rect with { X = x, Y = y }).ClampedToFrame() });
        ApplyTimeline("move overlay", result, mergeKey);
        SyncItemPanels();
    }

    /// <summary>Viewer resize of the selected overlay to <paramref name="width"/> (as shown, fraction of the frame).</summary>
    public void ResizeOverlayTo(double width, string mergeKey)
    {
        if (SelectedOverlay is not { } overlay || Timeline.OverlaysLocked)
            return;
        EditResult result;
        if (overlay.IsAnimated(AnimatedProperty.Scale) && KeyTimeIn(overlay) is { } time)
        {
            result = TimelineEdits.SetKeyframe(Timeline, overlay.Id, AnimatedProperty.Scale, time, width / Math.Max(0.01, overlay.Rect.Width));
        }
        else
        {
            // Keep the box's shape and top-left corner, so the picture doesn't jump inside it.
            var w = Math.Clamp(width, 0.02, 1);
            result = TimelineEdits.UpdateOverlay(Timeline, overlay.Id, o => o with
            {
                Rect = (o.Rect with { Width = w, Height = o.Rect.Width > 0 ? o.Rect.Height * w / o.Rect.Width : w }).ClampedToFrame(),
            });
        }
        ApplyTimeline("resize overlay", result, mergeKey);
        SyncItemPanels();
    }

    /// <summary>Sets X and Y keys at the playhead (a drag moves both, even if only one was animated).</summary>
    private EditResult KeyBoth(IAnimatedItem item, double x, double y)
    {
        if (KeyTimeIn(item) is not { } time)
            return new EditResult(Timeline);
        var t = TimelineEdits.SetKeyframe(Timeline, item.Id, AnimatedProperty.X, time, x).Timeline;
        return TimelineEdits.SetKeyframe(t, item.Id, AnimatedProperty.Y, time, y);
    }

    private void UpdateOverlayRect(string what, Func<OverlayRect, OverlayRect> change) =>
        UpdateOverlay(what, o => o with { Rect = change(o.Rect) });

    private void UpdateOverlay(string what, Func<OverlayClip, OverlayClip> change)
    {
        if (_syncingInspector || SelectedOverlay is not { } overlay)
            return;
        if (Timeline.OverlaysLocked)
        {
            LockedLane();
            return;
        }
        ApplyTimeline($"change {what}", TimelineEdits.UpdateOverlay(Timeline, overlay.Id, change), $"overlay-{what}-{overlay.Id}");
    }

    // ---- Sync ----------------------------------------------------------------

    /// <summary>Copies the selected clip's stage-2 settings, lane audio and overlay into the inspector fields.</summary>
    private void SyncItemPanels()
    {
        _syncingInspector = true;
        try
        {
            if (SelectedClip is { } clip)
            {
                ClipSpeed = clip.Speed;
                ClipReverse = clip.Reverse;
                ClipZoom = clip.Motion.Zoom * 100;
                ClipPanX = clip.Motion.PanX * 100;
                ClipPanY = clip.Motion.PanY * 100;
            }
            if (SelectedAudio is { } a)
            {
                AudioVolume = a.Clip.Volume * 100;
                AudioFadeIn = Math.Round(Ticks.ToSeconds(a.Clip.FadeIn), 2);
                AudioFadeOut = Math.Round(Ticks.ToSeconds(a.Clip.FadeOut), 2);
                LaneGain = a.Lane.Gain * 100;
                LaneName = a.Lane.Name;
            }
            if (SelectedOverlay is { } o)
            {
                OverlayX = Math.Round(o.Rect.X * 100, 1);
                OverlayY = Math.Round(o.Rect.Y * 100, 1);
                OverlaySize = Math.Round(o.Rect.Width * 100, 1);
                ChromaEnabled = o.ChromaKey is not null;
                var key = o.ChromaKey ?? new ChromaKey();
                ChromaColor = key.Color;
                ChromaSimilarity = key.Similarity * 100;
                ChromaBlend = key.Blend * 100;
            }
        }
        finally
        {
            _syncingInspector = false;
        }
        foreach (var name in ItemPanelProperties)
            OnPropertyChanged(name);
        SyncTextPanels();
        SyncBlurPanel();
        SyncKeyframes();
        SyncTransitionPanel();
    }

    /// <summary>Heading of the Clip tab: whatever is selected.</summary>
    public string InspectorTitle => SelectedOverlay is not null ? SelectedOverlayText
        : SelectedText is not null ? "Text"
        : SelectedCaption is not null ? "Caption"
        : HasSelectedBlur ? "Blur"
        : SelectedAudio is not null ? SelectedAudioText
        : SelectedClipText;

    /// <summary>The video clip controls show unless a lane sound or an overlay is what's selected.</summary>
    public bool ShowClipControls => SelectedOverlay is null && SelectedAudio is null && SelectedText is null && SelectedCaption is null && !HasSelectedBlur;

    private static readonly string[] ItemPanelProperties =
    [
        nameof(InspectorTitle), nameof(ShowClipControls),
        nameof(SelectedIsHold), nameof(SelectedAudioDetached), nameof(DetachProblem), nameof(CanDetach), nameof(ShowLongReverseWarning),
        nameof(SelectedAudio), nameof(SelectedOverlay), nameof(HasSelectedAudio), nameof(HasSelectedOverlay),
        nameof(SelectedAudioText), nameof(SelectedAudioLinked), nameof(AudioFadeMax), nameof(SelectedOverlayText), nameof(SelectedOverlayIsVideo),
    ];
}
