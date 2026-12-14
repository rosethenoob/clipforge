namespace ClipForge.Core.Editing;

/// <summary>Edits for transitions, audio lanes and overlays.</summary>
/// <remarks>
/// Lane audio and overlays are free-placed (they keep their own start time)
/// and never overlap on one row; a move that would overlap lands at the
/// nearest free spot instead (<see cref="FreeStart"/>), which is how a drag
/// "slides" into a gap rather than being refused.
/// </remarks>
public static partial class TimelineEdits
{
    public static readonly long DefaultStillOverlay = 3 * Ticks.PerSecond;

    // ---- Transitions ----

    /// <summary>Adds (or replaces) the transition on the cut after <paramref name="afterClipId"/>.</summary>
    public static EditResult SetTransition(Timeline timeline, string afterClipId, TransitionKind kind, long duration)
    {
        var index = TimelineLayout.IndexOf(timeline, afterClipId);
        if (index < 0 || index + 1 >= timeline.Clips.Count)
            return new EditResult(timeline);
        var list = timeline.Transitions.Where(t => t.AfterClipId != afterClipId).ToList();
        list.Add(new Transition(afterClipId, kind, Ticks.SnapToFrame(duration, timeline.Canvas.Fps)));
        var result = Done(timeline with { Transitions = list }, 0, afterClipId);
        // Normalize drops it when the clips are too short for even two frames.
        return result.Timeline.Transitions.Any(t => t.AfterClipId == afterClipId) ? result : new EditResult(timeline);
    }

    public static EditResult RemoveTransition(Timeline timeline, string afterClipId)
    {
        if (timeline.Transitions.All(t => t.AfterClipId != afterClipId))
            return new EditResult(timeline);
        return Done(timeline with { Transitions = timeline.Transitions.Where(t => t.AfterClipId != afterClipId).ToList() }, 0, afterClipId);
    }

    /// <summary>Puts the same transition on every cut (replacing existing ones).</summary>
    public static EditResult SetTransitionOnAllCuts(Timeline timeline, TransitionKind kind, long duration)
    {
        if (timeline.Clips.Count < 2)
            return new EditResult(timeline);
        var d = Ticks.SnapToFrame(duration, timeline.Canvas.Fps);
        var list = timeline.Clips.Take(timeline.Clips.Count - 1).Select(c => new Transition(c.Id, kind, d)).ToList();
        return Done(timeline with { Transitions = list }, 0, null);
    }

    /// <summary>Id of the clip before the cut nearest <paramref name="time"/> (inner cuts only), or null with fewer than two clips.</summary>
    public static string? CutNearest(Timeline timeline, long time)
    {
        if (timeline.Clips.Count < 2)
            return null;
        long position = 0;
        string? best = null;
        var bestDistance = long.MaxValue;
        for (var i = 0; i < timeline.Clips.Count - 1; i++)
        {
            position += timeline.Clips[i].Duration;
            var distance = Math.Abs(position - time);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = timeline.Clips[i].Id;
            }
        }
        return best;
    }

    // ---- Audio lanes ----

    public static EditResult AddLane(Timeline timeline, AudioLaneKind kind, string? name = null)
    {
        var baseName = name ?? kind switch
        {
            AudioLaneKind.Effects => "Effects",
            AudioLaneKind.Voiceover => "Voiceover",
            AudioLaneKind.Detached => "Detached audio",
            _ => "Music",
        };
        var lane = new AudioLane { Id = NewId(), Kind = kind, Name = NextLaneName(timeline.AudioLanes, baseName) };
        return new EditResult(timeline with { AudioLanes = [.. timeline.AudioLanes, lane] }, 0, lane.Id);
    }

    /// <summary>Removes a lane; only empty ones, so a click can't throw away music.</summary>
    public static EditResult RemoveLane(Timeline timeline, string laneId)
    {
        var lane = timeline.AudioLanes.FirstOrDefault(l => l.Id == laneId);
        if (lane is null || lane.Clips.Count > 0)
            return new EditResult(timeline);
        return new EditResult(timeline with { AudioLanes = timeline.AudioLanes.Where(l => l.Id != laneId).ToList() }, 0, laneId);
    }

    public static EditResult UpdateLane(Timeline timeline, string laneId, Func<AudioLane, AudioLane> change)
    {
        var lanes = timeline.AudioLanes.ToList();
        var index = lanes.FindIndex(l => l.Id == laneId);
        if (index < 0)
            return new EditResult(timeline);
        // Kind and clips aren't the inspector's business; keep them.
        var updated = change(lanes[index]) with { Id = laneId, Clips = lanes[index].Clips, Kind = lanes[index].Kind };
        if (updated == lanes[index])
            return new EditResult(timeline);
        lanes[index] = updated;
        return new EditResult(timeline with { AudioLanes = lanes }, 0, laneId);
    }

    /// <summary>
    /// Places the sound of <paramref name="media"/> on a lane at <paramref name="start"/>
    /// (nearest free spot). With no lane given it uses a Music lane, making one if needed.
    /// </summary>
    public static EditResult AddAudioClip(Timeline timeline, MediaRef media, long start, string? laneId = null)
    {
        if (media.Duration <= 0 || (media.Kind != MediaKind.Audio && media.AudioTracks == 0))
            return new EditResult(timeline);
        var t = timeline;
        if (laneId is null)
        {
            laneId = t.AudioLanes.FirstOrDefault(l => l.Kind == AudioLaneKind.Music && !l.Locked)?.Id;
            if (laneId is null)
            {
                var added = AddLane(t, AudioLaneKind.Music);
                t = added.Timeline;
                laneId = added.ClipId!;
            }
        }
        var lanes = t.AudioLanes.ToList();
        var index = lanes.FindIndex(l => l.Id == laneId);
        if (index < 0 || lanes[index].Kind == AudioLaneKind.Detached || lanes[index].Locked)
            return new EditResult(timeline);
        start = Ticks.SnapToFrame(Math.Max(0, start), t.Canvas.Fps);
        var placed = FreeStart(lanes[index].Clips.Select(c => (c.Start, c.End)), start, media.Duration);
        var audio = new AudioClip { Id = NewId(), MediaId = media.Id, Start = placed, Duration = media.Duration };
        lanes[index] = lanes[index] with { Clips = lanes[index].Clips.Append(audio).OrderBy(c => c.Start).ToList() };
        return new EditResult(t with { AudioLanes = lanes }, 0, audio.Id);
    }

    /// <summary>Finds a lane audio clip by id.</summary>
    public static (AudioLane Lane, AudioClip Clip)? FindAudio(Timeline timeline, string audioId)
    {
        foreach (var lane in timeline.AudioLanes)
        {
            foreach (var clip in lane.Clips)
            {
                if (clip.Id == audioId)
                    return (lane, clip);
            }
        }
        return null;
    }

    /// <summary>
    /// Moves lane audio in time and optionally to another lane. Linked detached
    /// audio can't move by itself (it follows its clip) and the Detached lane
    /// only takes linked audio.
    /// </summary>
    public static EditResult MoveAudioClip(Timeline timeline, string audioId, long start, string? toLaneId = null)
    {
        if (FindAudio(timeline, audioId) is not var (fromLane, audio) || audio.LinkedClipId is not null || fromLane.Locked)
            return new EditResult(timeline);
        var lanes = timeline.AudioLanes.ToList();
        var target = lanes.FirstOrDefault(l => l.Id == (toLaneId ?? fromLane.Id));
        if (target is null || target.Kind == AudioLaneKind.Detached || target.Locked)
            return new EditResult(timeline);
        start = Ticks.SnapToFrame(Math.Max(0, start), timeline.Canvas.Fps);
        var placed = FreeStart(target.Clips.Where(c => c.Id != audioId).Select(c => (c.Start, c.End)), start, audio.Duration);
        if (placed == audio.Start && target.Id == fromLane.Id)
            return new EditResult(timeline);
        var moved = audio with { Start = placed };
        for (var i = 0; i < lanes.Count; i++)
        {
            var clips = lanes[i].Clips.Where(c => c.Id != audioId);
            if (lanes[i].Id == target.Id)
                clips = clips.Append(moved);
            lanes[i] = lanes[i] with { Clips = clips.OrderBy(c => c.Start).ToList() };
        }
        return new EditResult(timeline with { AudioLanes = lanes }, placed - audio.Start, audioId);
    }

    /// <summary>Trims lane audio; can't reveal sound outside the file or overlap a neighbour.</summary>
    public static EditResult TrimAudioClip(Timeline timeline, string audioId, TrimEdge edge, long delta, IReadOnlyDictionary<string, MediaRef> media)
    {
        if (FindAudio(timeline, audioId) is not var (lane, audio) || audio.LinkedClipId is not null || lane.Locked)
            return new EditResult(timeline);
        var length = media.TryGetValue(audio.MediaId, out var m) && m.Duration > 0 ? m.Duration : long.MaxValue / 4;
        var others = lane.Clips.Where(c => c.Id != audioId).ToList();
        var (start, sourceIn, duration, applied) = TrimRange(
            audio.Start, audio.SourceIn, audio.Duration, edge, delta, timeline.Canvas.Fps, length,
            others.Where(c => c.End <= audio.Start).Select(c => c.End).DefaultIfEmpty(0).Max(),
            others.Where(c => c.Start >= audio.End).Select(c => c.Start).DefaultIfEmpty(long.MaxValue / 4).Min());
        if (applied == 0)
            return new EditResult(timeline);
        var trimmed = audio with
        {
            Start = start, SourceIn = sourceIn, Duration = duration,
            Keyframes = Keyframes.Shifted(audio.Keyframes, audio.Start - start),
            FadeIn = Math.Min(audio.FadeIn, duration), FadeOut = Math.Min(audio.FadeOut, duration),
        };
        return ReplaceAudio(timeline, trimmed, applied);
    }

    public static EditResult UpdateAudioClip(Timeline timeline, string audioId, Func<AudioClip, AudioClip> change)
    {
        if (FindAudio(timeline, audioId) is not var (_, audio))
            return new EditResult(timeline);
        // Position is the timeline's business; the inspector only changes level and fades.
        var updated = change(audio) with { Id = audio.Id, Start = audio.Start, SourceIn = audio.SourceIn, Duration = audio.Duration, LinkedClipId = audio.LinkedClipId };
        updated = updated with
        {
            Volume = Math.Clamp(updated.Volume, 0, 4),
            FadeIn = Math.Clamp(updated.FadeIn, 0, updated.Duration),
            FadeOut = Math.Clamp(updated.FadeOut, 0, updated.Duration),
        };
        return updated == audio ? new EditResult(timeline) : ReplaceAudio(timeline, updated, 0);
    }

    private static EditResult ReplaceAudio(Timeline timeline, AudioClip audio, long applied)
    {
        var lanes = timeline.AudioLanes
            .Select(l => l.Clips.Any(c => c.Id == audio.Id)
                ? l with { Clips = l.Clips.Select(c => c.Id == audio.Id ? audio : c).ToList() }
                : l).ToList();
        return new EditResult(timeline with { AudioLanes = lanes }, applied, audio.Id);
    }

    // ---- Overlays (V2) ----

    /// <summary>Puts a picture over the main track at <paramref name="start"/> (nearest free spot on V2).</summary>
    public static EditResult AddOverlay(Timeline timeline, MediaRef media, long start, OverlayRect? rect = null)
    {
        if (!media.HasVideo)
            return new EditResult(timeline);
        var duration = media.Kind == MediaKind.Video && media.Duration > 0 ? media.Duration : DefaultStillOverlay;
        start = Ticks.SnapToFrame(Math.Max(0, start), timeline.Canvas.Fps);
        var placed = FreeStart(timeline.Overlays.Select(o => (o.Start, o.End)), start, duration);
        var overlay = new OverlayClip
        {
            Id = NewId(),
            MediaId = media.Id,
            Start = placed,
            Duration = duration,
            Rect = rect ?? DefaultOverlayRect(timeline.Canvas, media),
        };
        return new EditResult(timeline with { Overlays = timeline.Overlays.Append(overlay).OrderBy(o => o.Start).ToList() }, 0, overlay.Id);
    }

    /// <summary>40% of the canvas width in the top-right corner, keeping the picture's shape.</summary>
    public static OverlayRect DefaultOverlayRect(CanvasSettings canvas, MediaRef media)
    {
        const double width = 0.4, margin = 0.03;
        var aspect = media.Width > 0 && media.Height > 0 ? media.Width / (double)media.Height : 16.0 / 9;
        var height = width * canvas.Width / aspect / canvas.Height;
        var w = width;
        if (height > 1 - 2 * margin)
        {
            // Tall picture on a wide canvas (or a vertical canvas): limit by height instead.
            height = 1 - 2 * margin;
            w = height * canvas.Height * aspect / canvas.Width;
        }
        return new OverlayRect(1 - margin - w, margin * canvas.Width / canvas.Height, w, height)
            .ClampedToFrame();
    }

    public static EditResult MoveOverlay(Timeline timeline, string overlayId, long start)
    {
        var overlay = timeline.Overlays.FirstOrDefault(o => o.Id == overlayId);
        if (overlay is null || timeline.OverlaysLocked)
            return new EditResult(timeline);
        start = Ticks.SnapToFrame(Math.Max(0, start), timeline.Canvas.Fps);
        var placed = FreeStart(timeline.Overlays.Where(o => o.Id != overlayId).Select(o => (o.Start, o.End)), start, overlay.Duration);
        if (placed == overlay.Start)
            return new EditResult(timeline);
        return ReplaceOverlay(timeline, overlay with { Start = placed }, placed - overlay.Start);
    }

    public static EditResult TrimOverlay(Timeline timeline, string overlayId, TrimEdge edge, long delta, IReadOnlyDictionary<string, MediaRef> media)
    {
        var overlay = timeline.Overlays.FirstOrDefault(o => o.Id == overlayId);
        if (overlay is null || timeline.OverlaysLocked)
            return new EditResult(timeline);
        var isVideo = media.TryGetValue(overlay.MediaId, out var m) && m.Kind == MediaKind.Video && m.Duration > 0;
        var others = timeline.Overlays.Where(o => o.Id != overlayId).ToList();
        var (start, sourceIn, duration, applied) = TrimRange(
            overlay.Start, overlay.SourceIn, overlay.Duration, edge, delta, timeline.Canvas.Fps,
            isVideo ? m!.Duration : long.MaxValue / 4,
            others.Where(o => o.End <= overlay.Start).Select(o => o.End).DefaultIfEmpty(0).Max(),
            others.Where(o => o.Start >= overlay.End).Select(o => o.Start).DefaultIfEmpty(long.MaxValue / 4).Min(),
            sourceless: !isVideo);
        return applied == 0
            ? new EditResult(timeline)
            : ReplaceOverlay(timeline, overlay with { Start = start, SourceIn = sourceIn, Duration = duration, Keyframes = Keyframes.Shifted(overlay.Keyframes, overlay.Start - start) }, applied);
    }

    public static EditResult UpdateOverlay(Timeline timeline, string overlayId, Func<OverlayClip, OverlayClip> change)
    {
        var overlay = timeline.Overlays.FirstOrDefault(o => o.Id == overlayId);
        if (overlay is null)
            return new EditResult(timeline);
        var updated = change(overlay) with { Id = overlay.Id, Start = overlay.Start, SourceIn = overlay.SourceIn, Duration = overlay.Duration };
        updated = updated with
        {
            Rect = updated.Rect.ClampedToFrame(),
            Opacity = Math.Clamp(updated.Opacity, 0, 1),
            Rotation = AnimatedItems.Clamp(AnimatedProperty.Rotation, updated.Rotation),
        };
        return updated == overlay ? new EditResult(timeline) : ReplaceOverlay(timeline, updated, 0);
    }

    private static EditResult ReplaceOverlay(Timeline timeline, OverlayClip overlay, long applied) =>
        new(timeline with { Overlays = timeline.Overlays.Select(o => o.Id == overlay.Id ? overlay : o).OrderBy(o => o.Start).ToList() }, applied, overlay.Id);

    // ---- Shared ----

    /// <summary>
    /// Deletes any mix of items by id: main-track clips (ripple), lane audio
    /// and overlays (leave a gap; they're free-placed). Deleting linked
    /// detached audio removes that sound; the clip stays silent.
    /// </summary>
    public static EditResult DeleteItems(Timeline timeline, IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0)
            return new EditResult(timeline);
        var lanes = timeline.AudioLanes.Select(l => l.Clips.Any(c => ids.Contains(c.Id))
            ? l with { Clips = l.Clips.Where(c => !ids.Contains(c.Id)).ToList() }
            : l).ToList();
        var overlays = timeline.Overlays.Where(o => !ids.Contains(o.Id)).ToList();
        var removedOthers = timeline.AudioLanes.Sum(l => l.Clips.Count) - lanes.Sum(l => l.Clips.Count) + timeline.Overlays.Count - overlays.Count;
        var (t, removedText) = DeleteTextItems(timeline with { AudioLanes = lanes, Overlays = overlays }, ids);
        (t, var removedBlurs) = DeleteBlurs(t, ids);
        removedOthers += removedText + removedBlurs;
        var result = Delete(t, ids);
        if (result.Applied == 0 && removedOthers == 0)
            return new EditResult(timeline);
        return result.Applied == 0 ? Done(t, 0, null) : result;
    }

    /// <summary>Cuts a lane audio clip, overlay, blur, text item or caption in two at <paramref name="time"/>.</summary>
    public static EditResult SplitItem(Timeline timeline, string id, long time)
    {
        time = Ticks.SnapToFrame(time, timeline.Canvas.Fps);
        var minimum = Ticks.Frame(timeline.Canvas.Fps);
        if (SplitTextItem(timeline, id, time, minimum) is { } textSplit)
            return textSplit;
        if (SplitBlur(timeline, id, time, minimum) is { } blurSplit)
            return blurSplit;
        if (FindAudio(timeline, id) is var (_, audio) && audio.LinkedClipId is null)
        {
            var offset = time - audio.Start;
            if (offset < minimum || audio.Duration - offset < minimum)
                return new EditResult(timeline);
            var (leftKeys, rightKeys) = Keyframes.Split(audio.Keyframes, offset);
            var left = audio with { Duration = offset, FadeOut = 0, FadeIn = Math.Min(audio.FadeIn, offset), Keyframes = leftKeys };
            var right = audio with { Id = NewId(), Start = time, SourceIn = audio.SourceIn + offset, Duration = audio.Duration - offset, FadeIn = 0, FadeOut = Math.Min(audio.FadeOut, audio.Duration - offset), Keyframes = rightKeys };
            var lanes = timeline.AudioLanes.Select(l => l.Clips.Any(c => c.Id == id)
                ? l with { Clips = l.Clips.Where(c => c.Id != id).Append(left).Append(right).OrderBy(c => c.Start).ToList() }
                : l).ToList();
            return new EditResult(timeline with { AudioLanes = lanes }, offset, right.Id);
        }
        var overlay = timeline.Overlays.FirstOrDefault(o => o.Id == id);
        if (overlay is not null)
        {
            var offset = time - overlay.Start;
            if (offset < minimum || overlay.Duration - offset < minimum)
                return new EditResult(timeline);
            var (leftKeys, rightKeys) = Keyframes.Split(overlay.Keyframes, offset);
            var left = overlay with { Duration = offset, Keyframes = leftKeys };
            var right = overlay with { Id = NewId(), Start = time, SourceIn = overlay.SourceIn + offset, Duration = overlay.Duration - offset, Keyframes = rightKeys };
            var overlays = timeline.Overlays.Where(o => o.Id != id).Append(left).Append(right).OrderBy(o => o.Start).ToList();
            return new EditResult(timeline with { Overlays = overlays }, offset, right.Id);
        }
        return new EditResult(timeline);
    }

    /// <summary>
    /// Shared trim math for free-placed items: the start edge moves start and
    /// source in together; limits are the file's ends (unless
    /// <paramref name="sourceless"/>), the neighbours and one frame minimum.
    /// </summary>
    private static (long Start, long SourceIn, long Duration, long Applied) TrimRange(
        long start, long sourceIn, long duration, TrimEdge edge, long delta, double fps, long mediaLength,
        long previousEnd, long nextStart, bool sourceless = false)
    {
        var minimum = Ticks.Frame(fps);
        delta = Ticks.SnapToFrame(delta, fps);
        if (edge == TrimEdge.Start)
        {
            var lowest = Math.Max(previousEnd - start, sourceless ? -start : -Math.Min(sourceIn, start));
            delta = Math.Clamp(delta, Math.Min(0, lowest), duration - minimum);
            return (start + delta, sourceless ? sourceIn : sourceIn + delta, duration - delta, delta);
        }
        var highest = Math.Min(nextStart - (start + duration), sourceless ? long.MaxValue / 4 : mediaLength - (sourceIn + duration));
        delta = Math.Clamp(delta, minimum - duration, Math.Max(0, highest));
        return (start, sourceIn, duration + delta, delta);
    }
}

public static class OverlayRectExtensions
{
    /// <summary>Keeps the rectangle inside the frame, shrinking it only if it's larger than the frame.</summary>
    public static OverlayRect ClampedToFrame(this OverlayRect r)
    {
        var w = Math.Clamp(r.Width, 0.02, 1);
        var h = Math.Clamp(r.Height, 0.02, 1);
        return new OverlayRect(Math.Clamp(r.X, 0, 1 - w), Math.Clamp(r.Y, 0, 1 - h), w, h);
    }
}
