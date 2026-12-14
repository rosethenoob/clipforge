namespace ClipForge.Core.Editing;

/// <summary>Which edge of a free-placed item (lane audio, overlay) a trim moves.</summary>
public enum TrimEdge { Start, End }

public static partial class TimelineEdits
{
    /// <summary>Every edit that changes the main track ends here, so the derived rules hold after any of them.</summary>
    private static EditResult Done(Timeline timeline, long applied, string? clipId) =>
        new(Normalize(timeline), applied, clipId);

    /// <summary>
    /// Re-establishes the rules that depend on the main track's layout.
    /// </summary>
    /// <remarks>
    /// WHY one pass instead of fixing each edit: ripple edits shift every later
    /// clip, so transitions and linked audio would need patching in a dozen
    /// places. Deriving them here from the clips is simpler and can't be forgotten.
    /// <list type="bullet">
    /// <item>A transition needs a clip after it, and fits within both clips (and 3 s).</item>
    /// <item>Detached audio linked to a clip mirrors that clip's position and source range,
    /// so it stays in sync through trims, moves and ripples. If the clip is gone, so is its audio.</item>
    /// <item>An automatically made "Detached audio" lane disappears when it's empty.</item>
    /// </list>
    /// </remarks>
    public static Timeline Normalize(Timeline timeline)
    {
        var clips = timeline.Clips;
        var indexById = new Dictionary<string, int>(clips.Count);
        var starts = new long[clips.Count];
        long position = 0;
        for (var i = 0; i < clips.Count; i++)
        {
            indexById[clips[i].Id] = i;
            starts[i] = position;
            position += clips[i].Duration;
        }

        var minimum = 2 * Ticks.Frame(timeline.Canvas.Fps);
        var transitions = new List<Transition>();
        var seen = new HashSet<string>();
        foreach (var transition in timeline.Transitions)
        {
            if (!indexById.TryGetValue(transition.AfterClipId, out var index) || index + 1 >= clips.Count || !seen.Add(transition.AfterClipId))
                continue;
            var limit = Math.Min(Transitions.MaxDuration, Math.Min(clips[index].Duration, clips[index + 1].Duration));
            var duration = Math.Min(transition.Duration, limit);
            if (duration >= minimum)
                transitions.Add(transition with { Duration = duration });
        }

        var lanes = new List<AudioLane>(timeline.AudioLanes.Count);
        foreach (var lane in timeline.AudioLanes)
        {
            var laneClips = new List<AudioClip>(lane.Clips.Count);
            foreach (var audio in lane.Clips)
            {
                if (audio.LinkedClipId is null)
                {
                    laneClips.Add(audio);
                    continue;
                }
                if (!indexById.TryGetValue(audio.LinkedClipId, out var index) || !clips[index].AudioDetached)
                    continue;
                var clip = clips[index];
                laneClips.Add(audio with { Start = starts[index], SourceIn = clip.SourceIn, Duration = clip.Duration, MediaId = clip.MediaId });
            }
            if (lane.Kind == AudioLaneKind.Detached && laneClips.Count == 0)
                continue;
            lanes.Add(lane with { Clips = laneClips.OrderBy(c => c.Start).ToList() });
        }

        return timeline with { Transitions = transitions, AudioLanes = lanes };
    }

    private static string? ValidateStage2(Timeline timeline, HashSet<string> ids)
    {
        foreach (var lane in timeline.AudioLanes)
        {
            if (!ids.Add(lane.Id))
                return $"Duplicate id {lane.Id}";
            long previousEnd = long.MinValue;
            foreach (var audio in lane.Clips.OrderBy(c => c.Start))
            {
                if (!ids.Add(audio.Id))
                    return $"Duplicate id {audio.Id}";
                if (audio.Duration <= 0 || audio.Start < 0 || audio.SourceIn < 0)
                    return $"Audio clip {audio.Id} has a bad range";
                if (audio.Start < previousEnd)
                    return $"Audio clips overlap on lane {lane.Name}";
                previousEnd = audio.End;
            }
        }
        long overlayEnd = long.MinValue;
        foreach (var overlay in timeline.Overlays.OrderBy(o => o.Start))
        {
            if (!ids.Add(overlay.Id))
                return $"Duplicate id {overlay.Id}";
            if (overlay.Start < overlayEnd)
                return "Overlays overlap";
            var r = overlay.Rect;
            if (r.Width <= 0 || r.Height <= 0 || r.X < -1e-9 || r.Y < -1e-9 || r.X + r.Width > 1 + 1e-9 || r.Y + r.Height > 1 + 1e-9)
                return $"Overlay {overlay.Id} is outside the frame";
            overlayEnd = overlay.End;
        }
        var clipIndex = timeline.Clips.Select((c, i) => (c.Id, i)).ToDictionary(x => x.Id, x => x.i);
        foreach (var transition in timeline.Transitions)
        {
            if (!clipIndex.TryGetValue(transition.AfterClipId, out var i) || i + 1 >= timeline.Clips.Count)
                return "Transition without a clip after it";
            if (transition.Duration > Math.Min(timeline.Clips[i].Duration, timeline.Clips[i + 1].Duration) || transition.Duration > Transitions.MaxDuration)
                return "Transition longer than its clips";
        }
        return null;
    }

    /// <summary>When a clip with detached audio is split, its audio is split the same way (Normalize then aligns both halves).</summary>
    private static List<AudioLane> SplitLinkedAudio(IReadOnlyList<AudioLane> lanes, string clipId, string rightClipId) =>
        lanes.Select(lane =>
        {
            var linked = lane.Clips.FirstOrDefault(c => c.LinkedClipId == clipId);
            if (linked is null)
                return lane;
            var list = lane.Clips.Where(c => c != linked).ToList();
            list.Add(linked with { FadeOut = 0 });
            list.Add(linked with { Id = NewId(), LinkedClipId = rightClipId, FadeIn = 0 });
            return lane with { Clips = list };
        }).ToList();

    /// <summary>
    /// The start nearest to <paramref name="wanted"/> where an item of
    /// <paramref name="duration"/> fits between the others without overlapping.
    /// </summary>
    /// <remarks>Candidates are the wanted spot and every gap edge; past the last item always fits, so there's always an answer.</remarks>
    internal static long FreeStart(IEnumerable<(long Start, long End)> others, long wanted, long duration)
    {
        var occupied = others.OrderBy(o => o.Start).ToList();
        bool Fits(long start) => start >= 0 && occupied.All(o => start + duration <= o.Start || start >= o.End);
        if (Fits(wanted))
            return wanted;
        var candidates = occupied.SelectMany(o => new[] { o.End, o.Start - duration }).Where(Fits).ToList();
        return candidates.Count == 0
            ? occupied.Max(o => o.End)
            : candidates.MinBy(c => Math.Abs(c - wanted));
    }
}
