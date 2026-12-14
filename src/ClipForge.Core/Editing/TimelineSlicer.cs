namespace ClipForge.Core.Editing;

/// <summary>Cuts a window out of a timeline as its own timeline (the quick preview of a range).</summary>
public static class TimelineSlicer
{
    /// <summary>
    /// The part of <paramref name="timeline"/> between <paramref name="from"/> and
    /// <paramref name="to"/>, shifted to start at 0: main-track clips, transitions
    /// with both sides inside, lane audio and overlays cropped to the window.
    /// </summary>
    /// <remarks>
    /// The main track goes through the normal DeleteRange edit, so linked
    /// detached audio and transitions are fixed up by the same rules as any
    /// edit. Free-placed items are then cropped here.
    /// </remarks>
    public static Timeline Slice(Timeline timeline, long from, long to)
    {
        from = Math.Max(0, from);
        to = Math.Min(Math.Max(from, to), timeline.Duration);
        var sliced = TimelineEdits.DeleteRange(timeline, to, timeline.Duration).Timeline;
        sliced = TimelineEdits.DeleteRange(sliced, 0, from).Timeline;
        var length = to - from;

        var lanes = sliced.AudioLanes.Select(lane => lane with
        {
            Clips = lane.Clips
                .Select(c => c.LinkedClipId is not null ? c : Crop(c, from, length))
                .OfType<AudioClip>()
                .ToList(),
        }).ToList();
        var overlays = sliced.Overlays.Select(o => Crop(o, from, length)).OfType<OverlayClip>().ToList();
        var texts = sliced.Texts.Select(t => Window(t.Start, t.Duration, from, length) is var (s, d) ? t with { Start = s, Duration = d } : null).OfType<TextClip>().ToList();
        var captions = sliced.Captions.Select(c => Window(c.Start, c.Duration, from, length) is var (s, d) ? c with { Start = s, Duration = d } : null).OfType<CaptionCue>().ToList();
        return sliced with { AudioLanes = lanes, Overlays = overlays, Texts = texts, Captions = captions };
    }

    /// <summary>Start and duration of an item inside the window, or null if it's outside.</summary>
    private static (long Start, long Duration)? Window(long start, long duration, long from, long length)
    {
        var s = start - from;
        var e = s + duration;
        if (e <= 0 || s >= length)
            return null;
        return (Math.Max(0, s), Math.Min(e, length) - Math.Max(0, s));
    }

    private static AudioClip? Crop(AudioClip clip, long from, long length)
    {
        var start = clip.Start - from;
        var end = clip.End - from;
        if (end <= 0 || start >= length)
            return null;
        var cutHead = Math.Max(0, -start);
        var cutTail = Math.Max(0, end - length);
        var duration = clip.Duration - cutHead - cutTail;
        return clip with
        {
            Start = Math.Max(0, start),
            SourceIn = clip.SourceIn + cutHead,
            Duration = duration,
            FadeIn = Math.Clamp(clip.FadeIn - cutHead, 0, duration),
            FadeOut = Math.Clamp(clip.FadeOut - cutTail, 0, duration),
        };
    }

    private static OverlayClip? Crop(OverlayClip overlay, long from, long length)
    {
        var start = overlay.Start - from;
        var end = overlay.End - from;
        if (end <= 0 || start >= length)
            return null;
        var cutHead = Math.Max(0, -start);
        return overlay with
        {
            Start = Math.Max(0, start),
            SourceIn = overlay.SourceIn + cutHead,
            Duration = overlay.Duration - cutHead - Math.Max(0, end - length),
        };
    }
}
