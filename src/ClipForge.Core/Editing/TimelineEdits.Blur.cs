namespace ClipForge.Core.Editing;

/// <summary>Edits on blurs. They sit on the clip they hide part of (see <see cref="BlurRegion"/>), and may overlap.</summary>
public static partial class TimelineEdits
{
    /// <summary>Smallest blur, as a fraction of the picture.</summary>
    public const double MinBlurSize = 0.01;

    /// <summary>Adds a blur to a clip. It covers the whole clip until it's trimmed, so nothing shows by accident.</summary>
    public static EditResult AddBlur(Timeline timeline, string clipId, OverlayRect rect, BlurRegion? look = null)
    {
        var index = TimelineLayout.IndexOf(timeline, clipId);
        if (index < 0)
            return new EditResult(timeline);
        var blur = (look ?? new BlurRegion { Id = "" }) with { Id = NewId(), From = 0, To = null, Keyframes = null, Rect = InsidePicture(rect) };
        return WithBlurs(timeline, index, [.. timeline.Clips[index].Blurs, blur], 0, blur.Id);
    }

    /// <summary>Changes a blur's look, area or keyframes. When it starts and ends is <see cref="TrimBlur"/>'s business.</summary>
    public static EditResult UpdateBlur(Timeline timeline, string blurId, Func<BlurRegion, BlurRegion> change)
    {
        if (Blurs.Find(timeline, blurId) is not var (_, blur))
            return new EditResult(timeline);
        var updated = change(blur) with { Id = blur.Id, From = blur.From, To = blur.To };
        updated = updated with { Rect = InsidePicture(updated.Rect), Strength = Math.Clamp(updated.Strength, 0, 1) };
        return updated == blur ? new EditResult(timeline) : ReplaceBlur(timeline, updated, 0);
    }

    /// <summary>
    /// Moves one end of a blur by <paramref name="delta"/> of timeline time, within its clip.
    /// </summary>
    /// <remarks>
    /// An end dragged to the clip's own edge becomes open again (<see cref="BlurRegion.From"/> 0 or
    /// <see cref="BlurRegion.To"/> null). Otherwise making the clip longer later, or a transition there, would
    /// show the covered area for a few frames.
    /// </remarks>
    public static EditResult TrimBlur(Timeline timeline, string blurId, TrimEdge edge, long delta, IReadOnlyDictionary<string, MediaRef> media)
    {
        if (Place(timeline, blurId, media) is not { } at)
            return new EditResult(timeline);
        var minimum = Ticks.Frame(timeline.Canvas.Fps);
        var old = edge == TrimEdge.Start ? at.Start : at.End;
        var wanted = Ticks.SnapToFrame(old + delta, timeline.Canvas.Fps);
        var (start, end) = edge == TrimEdge.Start
            ? (Math.Clamp(wanted, at.ClipStart, Math.Max(at.ClipStart, at.End - minimum)), at.End)
            : (at.Start, Math.Clamp(wanted, Math.Min(at.ClipEnd, at.Start + minimum), at.ClipEnd));
        var applied = (edge == TrimEdge.Start ? start : end) - old;
        return applied == 0 ? new EditResult(timeline) : ReplaceBlur(timeline, WithWindow(at, start, end, edge), applied);
    }

    /// <summary>Slides a trimmed blur along its clip, its movement included. One that covers the whole clip has nowhere to go.</summary>
    public static EditResult MoveBlur(Timeline timeline, string blurId, long start, IReadOnlyDictionary<string, MediaRef> media)
    {
        if (Place(timeline, blurId, media) is not { } at)
            return new EditResult(timeline);
        var length = at.End - at.Start;
        start = Math.Clamp(Ticks.SnapToFrame(start, timeline.Canvas.Fps), at.ClipStart, at.ClipEnd - length);
        var applied = start - at.Start;
        if (applied == 0)
            return new EditResult(timeline);
        var moved = WithWindow(at, start, start + length, null);
        var shift = (long)Math.Round(applied * at.Clip.Speed) * (at.Clip.Reverse ? -1 : 1);
        return ReplaceBlur(timeline, moved with { Keyframes = Keyframes.Shifted(at.Blur.Keyframes, shift) }, applied);
    }

    /// <summary>Copies a blur a little to the side, on the same clip.</summary>
    public static EditResult DuplicateBlur(Timeline timeline, string blurId)
    {
        if (Blurs.Find(timeline, blurId) is not var (index, blur))
            return new EditResult(timeline);
        const double offset = 0.03;
        var copy = blur with { Id = NewId(), Rect = InsidePicture(blur.Rect with { X = blur.Rect.X + offset, Y = blur.Rect.Y + offset }) };
        return WithBlurs(timeline, index, [.. timeline.Clips[index].Blurs, copy], 0, copy.Id);
    }

    /// <summary>Cuts a blur in two at <paramref name="time"/>. Both halves keep the whole animation, so the cover doesn't jump.</summary>
    private static EditResult? SplitBlur(Timeline timeline, string id, long time, long minimum)
    {
        if (Blurs.Find(timeline, id) is not var (index, blur))
            return null;
        var clip = timeline.Clips[index];
        if (clip.Hold || Blurs.Window(timeline, index, blur, null) is not var (start, end) || time - start < minimum || end - time < minimum)
            return new EditResult(timeline);
        var cut = Blurs.ToSource(clip, TimelineLayout.StartOf(timeline, index), time);
        var first = blur with { To = cut };
        var second = blur with { Id = NewId(), From = cut };
        var blurs = clip.Blurs.SelectMany(b => b.Id == id ? [first, second] : new[] { b }).ToList();
        // Select the piece right of the cut on the timeline; backward that's the earlier part of the file.
        return WithBlurs(timeline, index, blurs, time - start, clip.Reverse ? first.Id : second.Id);
    }

    private static (Timeline Timeline, int Removed) DeleteBlurs(Timeline timeline, IReadOnlyCollection<string> ids)
    {
        var removed = timeline.Clips.Sum(c => c.Blurs.Count(b => ids.Contains(b.Id)));
        if (removed == 0)
            return (timeline, 0);
        var clips = timeline.Clips.Select(c => c.Blurs.Any(b => ids.Contains(b.Id))
            ? c with { Blurs = c.Blurs.Where(b => !ids.Contains(b.Id)).ToList() }
            : c).ToList();
        return (timeline with { Clips = clips }, removed);
    }

    private readonly record struct BlurPlace(TimelineClip Clip, BlurRegion Blur, long ClipStart, long Start, long End)
    {
        public long ClipEnd => ClipStart + Clip.Duration;
    }

    private static BlurPlace? Place(Timeline timeline, string blurId, IReadOnlyDictionary<string, MediaRef> media)
    {
        if (Blurs.Find(timeline, blurId) is not var (index, blur))
            return null;
        var clip = timeline.Clips[index];
        if (Blurs.IsStill(clip, media.GetValueOrDefault(clip.MediaId)) || Blurs.Window(timeline, index, blur, null) is not var (start, end))
            return null;
        return new BlurPlace(clip, blur, TimelineLayout.StartOf(timeline, index), start, end);
    }

    /// <summary>The blur over [start, end) of the timeline. With <paramref name="only"/>, just that end changes.</summary>
    private static BlurRegion WithWindow(BlurPlace at, long start, long end, TrimEdge? only)
    {
        var startSource = Blurs.ToSource(at.Clip, at.ClipStart, start);
        var endSource = Blurs.ToSource(at.Clip, at.ClipStart, end);
        var startOpen = start <= at.ClipStart;
        var endOpen = end >= at.ClipEnd;
        // Backward, the start on the timeline is the END of the covered media range.
        var fromEdge = at.Clip.Reverse ? TrimEdge.End : TrimEdge.Start;
        var toEdge = at.Clip.Reverse ? TrimEdge.Start : TrimEdge.End;
        long from = at.Clip.Reverse ? (endOpen ? 0 : endSource) : (startOpen ? 0 : startSource);
        long? to = at.Clip.Reverse ? (startOpen ? null : startSource) : (endOpen ? null : endSource);
        return at.Blur with
        {
            From = only is null || only == fromEdge ? from : at.Blur.From,
            To = only is null || only == toEdge ? to : at.Blur.To,
        };
    }

    private static EditResult ReplaceBlur(Timeline timeline, BlurRegion blur, long applied)
    {
        var index = Blurs.Find(timeline, blur.Id)!.Value.ClipIndex;
        return WithBlurs(timeline, index, timeline.Clips[index].Blurs.Select(b => b.Id == blur.Id ? blur : b).ToList(), applied, blur.Id);
    }

    private static EditResult WithBlurs(Timeline timeline, int clipIndex, IReadOnlyList<BlurRegion> blurs, long applied, string blurId)
    {
        var clips = timeline.Clips.ToList();
        clips[clipIndex] = clips[clipIndex] with { Blurs = blurs };
        return new EditResult(timeline with { Clips = clips }, applied, blurId);
    }

    private static OverlayRect InsidePicture(OverlayRect r)
    {
        var w = Math.Clamp(r.Width, MinBlurSize, 1);
        var h = Math.Clamp(r.Height, MinBlurSize, 1);
        return new OverlayRect(Math.Clamp(r.X, 0, 1 - w), Math.Clamp(r.Y, 0, 1 - h), w, h);
    }
}
