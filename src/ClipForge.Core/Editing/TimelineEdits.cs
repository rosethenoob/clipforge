namespace ClipForge.Core.Editing;

/// <summary>Result of an edit: the new timeline and how much of the request was actually applied.</summary>
/// <remarks>
/// Drag gestures ask for a delta and may hit a limit (start of the media, a
/// one-frame minimum). Returning what was applied lets the UI pin the handle
/// to the limit instead of drifting away from the clip edge.
/// </remarks>
public readonly record struct EditResult(Timeline Timeline, long Applied = 0, string? ClipId = null);

/// <summary>
/// Pure edit operations on a <see cref="Timeline"/>. None of them mutate their
/// input; invalid requests (unknown id, cut outside a clip) return the input
/// unchanged so a stray key press is harmless.
/// </summary>
public static partial class TimelineEdits
{
    public static string NewId() => Guid.NewGuid().ToString("N")[..10];

    /// <summary>Adds clips covering the whole of each media file at <paramref name="index"/> (-1 = end).</summary>
    public static EditResult Insert(Timeline timeline, IEnumerable<MediaRef> media, int index = -1, long stillDuration = 3 * Ticks.PerSecond)
    {
        var clips = timeline.Clips.ToList();
        var at = index < 0 || index > clips.Count ? clips.Count : index;
        string? firstId = null;
        foreach (var item in media)
        {
            if (!item.HasVideo)
                continue; // audio-only files go on audio tracks, not V1
            var clip = new TimelineClip
            {
                Id = NewId(),
                MediaId = item.Id,
                Duration = item.Duration > 0 && item.Kind == MediaKind.Video ? item.Duration : stillDuration,
                Label = item.Kind == MediaKind.Video ? ClipLabel.Iris : ClipLabel.Lavender,
            };
            firstId ??= clip.Id;
            clips.Insert(at++, clip);
        }
        return Done(timeline with { Clips = clips }, 0, firstId);
    }

    /// <summary>Cuts the clip under <paramref name="time"/> in two. A cut on an existing edit point does nothing.</summary>
    public static EditResult Split(Timeline timeline, long time)
    {
        time = Ticks.SnapToFrame(time, timeline.Canvas.Fps);
        var index = TimelineLayout.IndexAt(timeline, time);
        if (index < 0)
            return new EditResult(timeline);
        var clip = timeline.Clips[index];
        var offset = time - TimelineLayout.StartOf(timeline, index);
        var minimum = Ticks.Frame(timeline.Canvas.Fps);
        if (offset < minimum || clip.Duration - offset < minimum)
            return new EditResult(timeline);

        var leftSource = clip.Hold ? 0 : (long)Math.Round(offset * clip.Speed);
        var left = clip with { Duration = offset };
        var right = clip with { Id = NewId(), Duration = clip.Duration - offset, Blurs = Blurs.Copies(clip.Blurs) };
        if (clip.Hold)
        {
            // Both halves keep showing the same frozen frame.
        }
        else if (clip.Reverse)
        {
            // Played backward, the first half on the timeline is the END of the source range.
            left = left with { SourceIn = clip.SourceOut - leftSource };
            right = right with { SourceIn = clip.SourceIn };
        }
        else
        {
            right = right with { SourceIn = clip.SourceIn + leftSource };
        }
        // Each half continues the same animation instead of restarting it.
        var (leftKeys, rightKeys) = Keyframes.Split(clip.Keyframes, offset);
        left = left with { Keyframes = leftKeys, TrackFades = clip.TrackFades.Select(f => f with { Out = 0 }).ToList() };
        right = right with { Keyframes = rightKeys, TrackFades = clip.TrackFades.Select(f => f with { In = 0 }).ToList() };
        var clips = timeline.Clips.ToList();
        clips[index] = left;
        clips.Insert(index + 1, right);

        // The transition after the original clip now sits after its right half.
        var transitions = timeline.Transitions
            .Select(t => t.AfterClipId == clip.Id ? t with { AfterClipId = right.Id } : t).ToList();
        var lanes = SplitLinkedAudio(timeline.AudioLanes, clip.Id, right.Id);
        return Done(timeline with { Clips = clips, Transitions = transitions, AudioLanes = lanes }, offset, right.Id);
    }

    /// <summary>Removes clips; later clips move up to close the gap (the main track never has holes).</summary>
    public static EditResult Delete(Timeline timeline, IReadOnlyCollection<string> clipIds)
    {
        var removed = timeline.Clips.Where(c => clipIds.Contains(c.Id)).Sum(c => c.Duration);
        if (removed == 0)
            return new EditResult(timeline);
        // Normalize drops transitions and detached audio that belonged to the removed clips.
        return Done(timeline with { Clips = timeline.Clips.Where(c => !clipIds.Contains(c.Id)).ToList() }, removed, null);
    }

    /// <summary>Removes everything between two timeline times: splits at both ends, then deletes the middle.</summary>
    public static EditResult DeleteRange(Timeline timeline, long from, long to)
    {
        if (to <= from)
            return new EditResult(timeline);
        var afterFirst = Split(timeline, from).Timeline;
        var afterSecond = Split(afterFirst, to).Timeline;
        var inside = new List<string>();
        long start = 0;
        foreach (var clip in afterSecond.Clips)
        {
            var end = start + clip.Duration;
            if (start >= Ticks.SnapToFrame(from, timeline.Canvas.Fps) && end <= Ticks.SnapToFrame(to, timeline.Canvas.Fps))
                inside.Add(clip.Id);
            start = end;
        }
        return Delete(afterSecond, inside);
    }

    /// <summary>
    /// Moves a clip's start edge by <paramref name="delta"/> (positive = later,
    /// so shorter). Clamped to the first frame of the media and to a one-frame
    /// minimum length.
    /// </summary>
    public static EditResult TrimStart(Timeline timeline, string clipId, long delta, IReadOnlyDictionary<string, MediaRef> media)
    {
        var index = TimelineLayout.IndexOf(timeline, clipId);
        if (index < 0)
            return new EditResult(timeline);
        var clip = timeline.Clips[index];
        var minimum = Ticks.Frame(timeline.Canvas.Fps);
        delta = Ticks.SnapToFrame(delta, timeline.Canvas.Fps);
        // Lower bound: can't reveal source before 0 (stills have no source time to run out of).
        media.TryGetValue(clip.MediaId, out var m);
        // Stills and freeze frames have no source time to run out of.
        var stillLike = clip.Hold || (m is not null && m.Kind != MediaKind.Video);
        long lowest;
        if (stillLike)
            lowest = -clip.Duration * 100;
        else if (clip.Reverse)
            // Backward, the start edge shows the END of the source range.
            lowest = m is { Duration: > 0 } ? -(long)Math.Floor((m.Duration - clip.SourceOut) / clip.Speed) : -clip.Duration * 100;
        else
            lowest = -(long)Math.Floor(clip.SourceIn / clip.Speed);
        delta = Math.Clamp(delta, Math.Min(0, lowest), clip.Duration - minimum);
        if (delta == 0)
            return new EditResult(timeline);
        var sourceIn = stillLike || clip.Reverse
            ? (stillLike && !clip.Hold ? 0 : clip.SourceIn)
            : Math.Max(0, clip.SourceIn + (long)Math.Round(delta * clip.Speed));
        // Keyframes stay on the same moments of the picture while the start edge moves.
        var trimmed = clip with { SourceIn = sourceIn, Duration = clip.Duration - delta, Keyframes = Keyframes.Shifted(clip.Keyframes, -delta) };
        return Replace(timeline, index, trimmed, delta);
    }

    /// <summary>
    /// Moves a clip's end edge by <paramref name="delta"/> (positive = longer).
    /// Clamped to the media's last frame and a one-frame minimum.
    /// </summary>
    public static EditResult TrimEnd(Timeline timeline, string clipId, long delta, IReadOnlyDictionary<string, MediaRef> media)
    {
        var index = TimelineLayout.IndexOf(timeline, clipId);
        if (index < 0)
            return new EditResult(timeline);
        var clip = timeline.Clips[index];
        var minimum = Ticks.Frame(timeline.Canvas.Fps);
        delta = Ticks.SnapToFrame(delta, timeline.Canvas.Fps);
        var highest = long.MaxValue / 4;
        var isVideo = media.TryGetValue(clip.MediaId, out var m) && m.Kind == MediaKind.Video && !clip.Hold;
        if (isVideo && clip.Reverse)
            // Backward, the end edge shows the START of the source range.
            highest = Math.Max(0, (long)Math.Floor(clip.SourceIn / clip.Speed));
        else if (isVideo && m!.Duration > 0)
            highest = Math.Max(0, (long)Math.Floor((m.Duration - clip.SourceOut) / clip.Speed));
        delta = Math.Clamp(delta, minimum - clip.Duration, highest);
        if (delta == 0)
            return new EditResult(timeline);
        var extended = clip with { Duration = clip.Duration + delta };
        if (isVideo && clip.Reverse)
            extended = extended with { SourceIn = Math.Max(0, clip.SourceIn - (long)Math.Round(delta * clip.Speed)) };
        return Replace(timeline, index, extended, delta);
    }

    /// <summary>Moves a clip to a new position in the sequence (index counted after removal).</summary>
    public static EditResult Move(Timeline timeline, string clipId, int newIndex)
    {
        var index = TimelineLayout.IndexOf(timeline, clipId);
        if (index < 0)
            return new EditResult(timeline);
        var clips = timeline.Clips.ToList();
        var clip = clips[index];
        clips.RemoveAt(index);
        newIndex = Math.Clamp(newIndex, 0, clips.Count);
        if (newIndex == index)
            return new EditResult(timeline);
        clips.Insert(newIndex, clip);
        return Done(timeline with { Clips = clips }, newIndex - index, clipId);
    }

    /// <summary>Copies a clip and places the copy right after it.</summary>
    public static EditResult Duplicate(Timeline timeline, string clipId)
    {
        var index = TimelineLayout.IndexOf(timeline, clipId);
        if (index < 0)
            return new EditResult(timeline);
        // A copy plays its own sound on the main track; the original keeps its detached audio.
        var copy = timeline.Clips[index] with { Id = NewId(), AudioDetached = false, Blurs = Blurs.Copies(timeline.Clips[index].Blurs) };
        var clips = timeline.Clips.ToList();
        clips.Insert(index + 1, copy);
        return Done(timeline with { Clips = clips }, 0, copy.Id);
    }

    /// <summary>
    /// Joins a clip with the next one when they are consecutive pieces of the
    /// same source (typically the two halves of a split), so the cut disappears.
    /// </summary>
    public static EditResult MergeWithNext(Timeline timeline, string clipId)
    {
        var index = TimelineLayout.IndexOf(timeline, clipId);
        if (index < 0 || index + 1 >= timeline.Clips.Count)
            return new EditResult(timeline);
        var a = timeline.Clips[index];
        var b = timeline.Clips[index + 1];
        if (!CanMerge(a, b))
            return new EditResult(timeline);
        var clips = timeline.Clips.ToList();
        clips[index] = a with
        {
            Duration = a.Duration + b.Duration,
            TrackFades = Enumerable.Range(0, Math.Max(a.TrackFades.Count, b.TrackFades.Count))
                .Select(t => new TrackFade(SoundTracks.FadeOf(a, t).In, SoundTracks.FadeOf(b, t).Out)).ToList(),
        };
        clips.RemoveAt(index + 1);
        // The cut (and any transition on it) disappears; B's outgoing transition becomes A's.
        var transitions = timeline.Transitions
            .Where(t => t.AfterClipId != a.Id)
            .Select(t => t.AfterClipId == b.Id ? t with { AfterClipId = a.Id } : t).ToList();
        return Done(timeline with { Clips = clips, Transitions = transitions }, b.Duration, a.Id);
    }

    /// <summary>Same file, same settings, and B starts exactly where A ends in the source (within a frame).</summary>
    public static bool CanMerge(TimelineClip a, TimelineClip b) =>
        a.MediaId == b.MediaId && Math.Abs(a.Speed - b.Speed) < 1e-9 && a.Motion == b.Motion &&
        Math.Abs(a.Volume - b.Volume) < 1e-9 && a.Muted == b.Muted && a.TrackGains.SequenceEqual(b.TrackGains) &&
        // A fade at the cut itself would be lost.
        a.TrackFades.All(f => f.Out == 0) && b.TrackFades.All(f => f.In == 0) &&
        // Backward, frozen or animated pieces can't simply be joined: the result would play differently.
        !a.Reverse && !b.Reverse && !a.Hold && !b.Hold && a.Keyframes is null && b.Keyframes is null &&
        a.AudioDetached == b.AudioDetached && a.Color == b.Color && Blurs.SameLook(a.Blurs, b.Blurs) &&
        Math.Abs(a.SourceOut - b.SourceIn) <= 1000;

    /// <summary>Applies <paramref name="change"/> to one clip (settings from the inspector).</summary>
    public static EditResult Update(Timeline timeline, string clipId, Func<TimelineClip, TimelineClip> change)
    {
        var index = TimelineLayout.IndexOf(timeline, clipId);
        if (index < 0)
            return new EditResult(timeline);
        var updated = change(timeline.Clips[index]) with { Id = clipId };
        return updated == timeline.Clips[index] ? new EditResult(timeline) : Replace(timeline, index, updated, 0);
    }

    /// <summary>
    /// Checks the rules every edit must keep. Used by tests and in debug
    /// builds after edits; returns the first problem or null.
    /// </summary>
    public static string? Validate(Timeline timeline)
    {
        var ids = new HashSet<string>();
        foreach (var clip in timeline.Clips)
        {
            if (!ids.Add(clip.Id))
                return $"Duplicate clip id {clip.Id}";
            if (clip.Duration <= 0)
                return $"Clip {clip.Id} has no length";
            if (clip.SourceIn < 0)
                return $"Clip {clip.Id} starts before its media";
            if (clip.Speed is < 0.25 - 1e-9 or > 4 + 1e-9)
                return $"Clip {clip.Id} speed {clip.Speed} out of range";
            foreach (var blur in clip.Blurs)
            {
                if (!ids.Add(blur.Id))
                    return $"Duplicate id {blur.Id}";
                if (blur.From < 0 || blur.To <= blur.From || blur.Rect.Width <= 0 || blur.Rect.Height <= 0)
                    return $"Blur {blur.Id} covers nothing";
            }
        }
        if (timeline.Canvas.Width % 2 != 0 || timeline.Canvas.Height % 2 != 0)
            return "Canvas size must be even";
        return ValidateStage2(timeline, ids) ?? ValidateStage3(timeline, ids);
    }

    private static EditResult Replace(Timeline timeline, int index, TimelineClip clip, long applied)
    {
        var clips = timeline.Clips.ToList();
        clips[index] = clip;
        return Done(timeline with { Clips = clips }, applied, clip.Id);
    }
}
