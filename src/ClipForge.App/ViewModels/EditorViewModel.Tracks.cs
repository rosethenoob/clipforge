using System;
using System.Collections.Generic;
using System.Linq;
using ClipForge.App.Editor;
using ClipForge.Core.Editing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>
/// Editor stage 2, tracks: rows for the timeline and headers, selection of
/// lane audio, overlays and transitions, free-item drags, and the header switches.
/// </summary>
public sealed partial class EditorViewModel
{
    private Timeline? _rowsFor;
    private IReadOnlyList<TrackRow> _rows = [];

    /// <summary>Rows for the timeline and its headers (recomputed only when the timeline changes).</summary>
    public IReadOnlyList<TrackRow> TrackRows
    {
        get
        {
            var timeline = Timeline;
            if (!ReferenceEquals(timeline, _rowsFor))
            {
                _rows = TrackLayout.Rows(timeline, SeparateSounds());
                _rowsFor = timeline;
            }
            return _rows;
        }
    }

    /// <summary>The transition on the cut after this clip is selected (separate from clip selection).</summary>
    [ObservableProperty] private string? _selectedTransitionId;

    public Transition? SelectedTransition =>
        SelectedTransitionId is { } id ? Timeline.Transitions.FirstOrDefault(t => t.AfterClipId == id) : null;

    public (AudioLane Lane, AudioClip Clip)? SelectedAudio =>
        SelectedIds.Select(id => TimelineEdits.FindAudio(Timeline, id)).FirstOrDefault(found => found is not null);

    public OverlayClip? SelectedOverlay => Timeline.Overlays.FirstOrDefault(o => SelectedIds.Contains(o.Id));

    public bool HasSelectedAudio => SelectedAudio is not null;
    public bool HasSelectedOverlay => SelectedOverlay is not null;

    /// <summary>Timeline ranges the live preview can't show faithfully; a quick render shows them.</summary>
    public IReadOnlyList<(long From, long To)> RenderNeededRanges
    {
        get
        {
            var timeline = Timeline;
            var ranges = new List<(long, long)>();
            long start = 0;
            var starts = new Dictionary<string, long>();
            foreach (var clip in timeline.Clips)
            {
                starts[clip.Id] = start;
                if (clip.Reverse)
                    ranges.Add((start, start + clip.Duration));
                start += clip.Duration;
            }
            foreach (var transition in timeline.Transitions)
            {
                if (starts.TryGetValue(transition.AfterClipId, out var s) && timeline.Clips.FirstOrDefault(c => c.Id == transition.AfterClipId) is { } c)
                {
                    var cut = s + c.Duration;
                    ranges.Add((cut - transition.Duration / 2, cut + transition.Duration - transition.Duration / 2));
                }
            }
            var media = Project?.MediaById;
            foreach (var overlay in timeline.Overlays)
            {
                var isVideo = media?.GetValueOrDefault(overlay.MediaId)?.Kind == MediaKind.Video;
                if (overlay.ChromaKey is not null || isVideo)
                    ranges.Add((overlay.Start, Math.Min(overlay.End, timeline.Duration)));
            }
            return ranges;
        }
    }

    partial void OnSelectedTransitionIdChanged(string? value)
    {
        OnPropertyChanged(nameof(SelectedTransition));
        SyncTransitionPanel();
    }

    public void SelectTransition(string afterClipId, bool inspect)
    {
        SelectedIds = Array.Empty<string>();
        SelectedTransitionId = afterClipId;
        if (inspect)
            InspectorTab = InspectorTab.Transition;
    }

    // ---- Free-item gestures (ITimelineHost) --------------------------------------

    public long MoveItem(string itemId, long start, string? laneId)
    {
        if (_gestureBase is not { } baseProject)
            return 0;
        var timeline = baseProject.Timeline;
        EditResult result;
        if (TimelineEdits.FindAudio(timeline, itemId) is { } found)
        {
            if (found.Lane.Locked)
                return LockedLane();
            result = TimelineEdits.MoveAudioClip(timeline, itemId, start, laneId);
            if (ReferenceEquals(result.Timeline, timeline) && laneId is not null && laneId != found.Lane.Id)
                result = TimelineEdits.MoveAudioClip(timeline, itemId, start); // that lane doesn't take it: stay on this one
        }
        else if (timeline.Texts.Any(t => t.Id == itemId))
        {
            if (timeline.TextsLocked)
                return LockedLane();
            int? track = laneId is ['T', ..] && int.TryParse(laneId.AsSpan(1), out var n) ? n - 1 : null;
            result = TimelineEdits.MoveText(timeline, itemId, start, track);
        }
        else if (timeline.Captions.Any(c => c.Id == itemId))
        {
            if (timeline.CaptionsLocked)
                return LockedLane();
            result = TimelineEdits.MoveCaption(timeline, itemId, start);
        }
        else if (Blurs.Find(timeline, itemId) is not null)
        {
            if (timeline.VideoLocked)
                return LockedLane();
            result = TimelineEdits.MoveBlur(timeline, itemId, start, baseProject.MediaById);
        }
        else
        {
            if (timeline.OverlaysLocked)
                return LockedLane();
            result = TimelineEdits.MoveOverlay(timeline, itemId, start);
        }
        Apply("move", baseProject with { Timeline = result.Timeline }, _gestureKey);
        return result.Applied;
    }

    public long TrimItem(string itemId, TrimEdge edge, long delta)
    {
        if (_gestureBase is not { } baseProject)
            return 0;
        var timeline = baseProject.Timeline;
        var media = baseProject.MediaById;
        EditResult result;
        if (TimelineEdits.FindAudio(timeline, itemId) is { } found)
        {
            if (found.Lane.Locked)
                return LockedLane();
            result = TimelineEdits.TrimAudioClip(timeline, itemId, edge, delta, media);
        }
        else if (timeline.Texts.Any(t => t.Id == itemId))
        {
            if (timeline.TextsLocked)
                return LockedLane();
            result = TimelineEdits.TrimText(timeline, itemId, edge, delta);
        }
        else if (timeline.Captions.Any(c => c.Id == itemId))
        {
            if (timeline.CaptionsLocked)
                return LockedLane();
            result = TimelineEdits.TrimCaption(timeline, itemId, edge, delta);
        }
        else if (Blurs.Find(timeline, itemId) is not null)
        {
            if (timeline.VideoLocked)
                return LockedLane();
            result = TimelineEdits.TrimBlur(timeline, itemId, edge, delta, media);
        }
        else
        {
            if (timeline.OverlaysLocked)
                return LockedLane();
            result = TimelineEdits.TrimOverlay(timeline, itemId, edge, delta, media);
        }
        Apply(edge == TrimEdge.Start ? "trim start" : "trim end", baseProject with { Timeline = result.Timeline }, _gestureKey);
        return result.Applied;
    }

    public void ResizeTransition(string afterClipId, long duration)
    {
        if (_gestureBase is not { } baseProject || baseProject.Timeline.Transitions.FirstOrDefault(t => t.AfterClipId == afterClipId) is not { } transition)
            return;
        var result = TimelineEdits.SetTransition(baseProject.Timeline, afterClipId, transition.Kind, Math.Min(duration, Transitions.MaxDuration));
        Apply("change transition length", baseProject with { Timeline = result.Timeline }, _gestureKey);
        SyncTransitionPanel();
    }

    private long LockedLane()
    {
        Message = "This track is locked. Unlock it in the timeline header to edit it.";
        return 0;
    }

    /// <summary>True (with a message) when the selected free items sit on a locked row.</summary>
    private bool ItemsLocked(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            if (TimelineEdits.FindAudio(Timeline, id) is { Lane.Locked: true } || (Timeline.OverlaysLocked && Timeline.Overlays.Any(o => o.Id == id)) ||
                (Timeline.TextsLocked && Timeline.Texts.Any(t => t.Id == id)) || (Timeline.CaptionsLocked && Timeline.Captions.Any(c => c.Id == id)) ||
                (Timeline.VideoLocked && Blurs.Find(Timeline, id) is not null))
            {
                LockedLane();
                return true;
            }
        }
        return false;
    }

    // ---- Header switches -----------------------------------------------------

    [RelayCommand]
    private void ToggleTrackLock(string? key) => ChangeRow(key, "lock",
        t => t with { OverlaysLocked = !t.OverlaysLocked }, t => t with { VideoLocked = !t.VideoLocked },
        t => t with { AudioLocked = !t.AudioLocked }, l => l with { Locked = !l.Locked });

    [RelayCommand]
    private void ToggleTrackHidden(string? key) => ChangeRow(key, "hide",
        t => t with { OverlaysHidden = !t.OverlaysHidden }, t => t with { VideoHidden = !t.VideoHidden }, null, null);

    [RelayCommand]
    private void ToggleTrackMute(string? key) => ChangeRow(key, "mute",
        null, null, t => t with { AudioMuted = !t.AudioMuted }, l => l with { Muted = !l.Muted });

    [RelayCommand]
    private void ToggleTrackSolo(string? key) => ChangeRow(key, "solo",
        null, null, t => t with { AudioSolo = !t.AudioSolo }, l => l with { Solo = !l.Solo });

    private void ChangeRow(string? key, string what, Func<Timeline, Timeline>? overlay, Func<Timeline, Timeline>? video,
        Func<Timeline, Timeline>? audio, Func<AudioLane, AudioLane>? lane)
    {
        if (Project is not { } project || key is null)
            return;
        if (key.StartsWith(SoundKey, StringComparison.Ordinal))
        {
            ToggleSoundRow(key, what);
            return;
        }
        var timeline = project.Timeline;
        Timeline? next = key switch
        {
            "V2" => overlay?.Invoke(timeline),
            // Every T row shares one switch: text tracks lock and hide together.
            ['T', ..] => what switch
            {
                "lock" => timeline with { TextsLocked = !timeline.TextsLocked },
                "hide" => timeline with { TextsHidden = !timeline.TextsHidden },
                _ => null,
            },
            "CC" => what switch
            {
                "lock" => timeline with { CaptionsLocked = !timeline.CaptionsLocked },
                "hide" => timeline with { CaptionsHidden = !timeline.CaptionsHidden },
                _ => null,
            },
            // Blurs are part of the video's clips, so they share its lock.
            "V1" => video?.Invoke(timeline),
            ['B', ..] => what == "lock" ? timeline with { VideoLocked = !timeline.VideoLocked } : null,
            "A1" => audio?.Invoke(timeline),
            _ => lane is null ? null : TimelineEdits.UpdateLane(timeline, key, lane).Timeline,
        };
        if (next is not null && !ReferenceEquals(next, timeline))
            Apply($"{what} track", project with { Timeline = next });
    }

    [RelayCommand]
    private void AddLane(AudioLaneKind kind)
    {
        if (Project is not { } project)
            return;
        Apply("add audio track", project with { Timeline = TimelineEdits.AddLane(project.Timeline, kind).Timeline });
    }

    [RelayCommand]
    private void RemoveLane(string? laneId)
    {
        if (Project is not { } project || laneId is null)
            return;
        var result = TimelineEdits.RemoveLane(project.Timeline, laneId);
        if (ReferenceEquals(result.Timeline, project.Timeline))
            Message = "Only empty audio tracks can be removed. Delete what's on it first.";
        else
            Apply("remove audio track", project with { Timeline = result.Timeline });
    }

    [RelayCommand]
    private void RenameLane((string LaneId, string Name) change)
    {
        if (Project is not { } project || string.IsNullOrWhiteSpace(change.Name))
            return;
        var result = TimelineEdits.UpdateLane(project.Timeline, change.LaneId, l => l with { Name = change.Name.Trim() });
        ApplyTimeline("rename track", result);
    }
}
