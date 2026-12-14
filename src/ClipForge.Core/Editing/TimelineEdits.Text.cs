namespace ClipForge.Core.Editing;

/// <summary>
/// Editor stage 3 edits: clip color, text items (T tracks) and timed captions.
/// Text and captions are free-placed like overlays: moving or trimming the
/// main track never moves them, and items on one track never overlap.
/// </summary>
public static partial class TimelineEdits
{
    public static readonly long DefaultTextDuration = 3 * Ticks.PerSecond;
    public static readonly long DefaultCaptionDuration = Ticks.PerSecond * 5 / 2;

    /// <summary>Most text tracks the editor will create (keeps the timeline readable).</summary>
    public const int MaxTextTracks = 4;

    // ---- Color ----

    /// <summary>Sets a clip's color look; a neutral look clears it.</summary>
    public static EditResult SetColor(Timeline timeline, string clipId, ColorAdjust? look)
    {
        var index = TimelineLayout.IndexOf(timeline, clipId);
        if (index < 0)
            return new EditResult(timeline);
        var clamped = look?.Clamped();
        var value = clamped is null || clamped.IsNeutral ? null : clamped;
        var clip = timeline.Clips[index];
        if (clip.Color == value)
            return new EditResult(timeline);
        var clips = timeline.Clips.ToList();
        clips[index] = clip with { Color = value };
        return new EditResult(timeline with { Clips = clips }, 0, clipId);
    }

    // ---- Text ----

    /// <summary>Adds a text item at <paramref name="start"/> on the first track with room (a new track if needed, up to <see cref="MaxTextTracks"/>).</summary>
    public static EditResult AddText(Timeline timeline, long start, string text = "Your text", TextStyle? style = null)
    {
        start = Ticks.SnapToFrame(Math.Max(0, start), timeline.Canvas.Fps);
        var duration = DefaultTextDuration;
        for (var track = 0; track < MaxTextTracks; track++)
        {
            var busy = timeline.Texts.Where(t => t.Track == track).ToList();
            if (busy.Any(t => t.Start < start + duration && start < t.End))
                continue;
            var clip = new TextClip { Id = NewId(), Start = start, Duration = duration, Track = track, Text = text, Style = style ?? TextStyle.Title };
            return new EditResult(timeline with { Texts = SortTexts(timeline.Texts.Append(clip)) }, 0, clip.Id);
        }
        // Every track busy at this spot: the first track's nearest free spot instead.
        var placed = FreeStart(timeline.Texts.Where(t => t.Track == 0).Select(t => (t.Start, t.End)), start, duration);
        var fallback = new TextClip { Id = NewId(), Start = placed, Duration = duration, Text = text, Style = style ?? TextStyle.Title };
        return new EditResult(timeline with { Texts = SortTexts(timeline.Texts.Append(fallback)) }, 0, fallback.Id);
    }

    public static EditResult UpdateText(Timeline timeline, string textId, Func<TextClip, TextClip> change)
    {
        var text = timeline.Texts.FirstOrDefault(t => t.Id == textId);
        if (text is null)
            return new EditResult(timeline);
        var updated = change(text) with { Id = text.Id, Start = text.Start, Duration = text.Duration, Track = text.Track };
        updated = updated with
        {
            X = Math.Clamp(updated.X, 0, 1),
            Y = Math.Clamp(updated.Y, 0, 1),
            Opacity = Math.Clamp(updated.Opacity, 0, 1),
            Rotation = AnimatedItems.Clamp(AnimatedProperty.Rotation, updated.Rotation),
            Style = updated.Style with { Size = Math.Clamp(updated.Style.Size, 0.02, 0.3), Outline = Math.Clamp(updated.Style.Outline, 0, 0.3) },
        };
        return updated == text ? new EditResult(timeline) : ReplaceText(timeline, updated, 0);
    }

    /// <summary>Moves a text item in time and, optionally, to another text track (nearest free spot there).</summary>
    public static EditResult MoveText(Timeline timeline, string textId, long start, int? track = null)
    {
        var text = timeline.Texts.FirstOrDefault(t => t.Id == textId);
        if (text is null || timeline.TextsLocked)
            return new EditResult(timeline);
        var targetTrack = Math.Clamp(track ?? text.Track, 0, MaxTextTracks - 1);
        start = Ticks.SnapToFrame(Math.Max(0, start), timeline.Canvas.Fps);
        var placed = FreeStart(timeline.Texts.Where(t => t.Id != textId && t.Track == targetTrack).Select(t => (t.Start, t.End)), start, text.Duration);
        if (placed == text.Start && targetTrack == text.Track)
            return new EditResult(timeline);
        return ReplaceText(timeline, text with { Start = placed, Track = targetTrack }, placed - text.Start);
    }

    public static EditResult TrimText(Timeline timeline, string textId, TrimEdge edge, long delta)
    {
        var text = timeline.Texts.FirstOrDefault(t => t.Id == textId);
        if (text is null || timeline.TextsLocked)
            return new EditResult(timeline);
        var others = timeline.Texts.Where(t => t.Id != textId && t.Track == text.Track).ToList();
        var (start, _, duration, applied) = TrimRange(
            text.Start, 0, text.Duration, edge, delta, timeline.Canvas.Fps, long.MaxValue / 4,
            others.Where(t => t.End <= text.Start).Select(t => t.End).DefaultIfEmpty(0).Max(),
            others.Where(t => t.Start >= text.End).Select(t => t.Start).DefaultIfEmpty(long.MaxValue / 4).Min(),
            sourceless: true);
        return applied == 0
            ? new EditResult(timeline)
            : ReplaceText(timeline, text with { Start = start, Duration = duration, Keyframes = Keyframes.Shifted(text.Keyframes, text.Start - start) }, applied);
    }

    private static EditResult ReplaceText(Timeline timeline, TextClip text, long applied) =>
        new(timeline with { Texts = SortTexts(timeline.Texts.Select(t => t.Id == text.Id ? text : t)) }, applied, text.Id);

    private static List<TextClip> SortTexts(IEnumerable<TextClip> texts) => texts.OrderBy(t => t.Track).ThenBy(t => t.Start).ToList();

    // ---- Captions ----

    /// <summary>Adds a caption at the nearest free spot to <paramref name="start"/>.</summary>
    public static EditResult AddCaption(Timeline timeline, long start, string text = "", long? duration = null)
    {
        var length = Math.Max(Ticks.Frame(timeline.Canvas.Fps), duration ?? DefaultCaptionDuration);
        start = Ticks.SnapToFrame(Math.Max(0, start), timeline.Canvas.Fps);
        var placed = FreeStart(timeline.Captions.Select(c => (c.Start, c.End)), start, length);
        var cue = new CaptionCue { Id = NewId(), Start = placed, Duration = length, Text = text };
        return new EditResult(timeline with { Captions = timeline.Captions.Append(cue).OrderBy(c => c.Start).ToList() }, 0, cue.Id);
    }

    public static EditResult UpdateCaption(Timeline timeline, string cueId, string text)
    {
        var cue = timeline.Captions.FirstOrDefault(c => c.Id == cueId);
        if (cue is null || cue.Text == text)
            return new EditResult(timeline);
        return ReplaceCaption(timeline, cue with { Text = text }, 0);
    }

    public static EditResult MoveCaption(Timeline timeline, string cueId, long start)
    {
        var cue = timeline.Captions.FirstOrDefault(c => c.Id == cueId);
        if (cue is null || timeline.CaptionsLocked)
            return new EditResult(timeline);
        start = Ticks.SnapToFrame(Math.Max(0, start), timeline.Canvas.Fps);
        var placed = FreeStart(timeline.Captions.Where(c => c.Id != cueId).Select(c => (c.Start, c.End)), start, cue.Duration);
        return placed == cue.Start ? new EditResult(timeline) : ReplaceCaption(timeline, cue with { Start = placed }, placed - cue.Start);
    }

    public static EditResult TrimCaption(Timeline timeline, string cueId, TrimEdge edge, long delta)
    {
        var cue = timeline.Captions.FirstOrDefault(c => c.Id == cueId);
        if (cue is null || timeline.CaptionsLocked)
            return new EditResult(timeline);
        var others = timeline.Captions.Where(c => c.Id != cueId).ToList();
        var (start, _, duration, applied) = TrimRange(
            cue.Start, 0, cue.Duration, edge, delta, timeline.Canvas.Fps, long.MaxValue / 4,
            others.Where(c => c.End <= cue.Start).Select(c => c.End).DefaultIfEmpty(0).Max(),
            others.Where(c => c.Start >= cue.End).Select(c => c.Start).DefaultIfEmpty(long.MaxValue / 4).Min(),
            sourceless: true);
        return applied == 0 ? new EditResult(timeline) : ReplaceCaption(timeline, cue with { Start = start, Duration = duration }, applied);
    }

    /// <summary>
    /// Replaces all captions with imported cues (SRT). Overlapping cues are
    /// trimmed to end where the next starts, since the caption track shows one
    /// cue at a time; cues under one frame long are dropped.
    /// </summary>
    public static EditResult ReplaceCaptions(Timeline timeline, IEnumerable<(long Start, long End, string Text)> cues)
    {
        var frame = Ticks.Frame(timeline.Canvas.Fps);
        var sorted = cues
            .Select(c => (Start: Ticks.SnapToFrame(Math.Max(0, c.Start), timeline.Canvas.Fps), End: Ticks.SnapToFrame(c.End, timeline.Canvas.Fps), c.Text))
            .Where(c => c.End - c.Start >= frame)
            .OrderBy(c => c.Start)
            .ToList();
        var result = new List<CaptionCue>();
        for (var i = 0; i < sorted.Count; i++)
        {
            var end = i + 1 < sorted.Count ? Math.Min(sorted[i].End, sorted[i + 1].Start) : sorted[i].End;
            if (end - sorted[i].Start >= frame)
                result.Add(new CaptionCue { Id = NewId(), Start = sorted[i].Start, Duration = end - sorted[i].Start, Text = sorted[i].Text });
        }
        return new EditResult(timeline with { Captions = result }, 0, result.FirstOrDefault()?.Id);
    }

    private static EditResult ReplaceCaption(Timeline timeline, CaptionCue cue, long applied) =>
        new(timeline with { Captions = timeline.Captions.Select(c => c.Id == cue.Id ? cue : c).OrderBy(c => c.Start).ToList() }, applied, cue.Id);

    // ---- Shared with stage 2 (delete, split, validate) ----

    /// <summary>Removes text items and captions among <paramref name="ids"/>; returns how many went.</summary>
    private static (Timeline Timeline, int Removed) DeleteTextItems(Timeline timeline, IReadOnlyCollection<string> ids)
    {
        var texts = timeline.Texts.Where(t => !ids.Contains(t.Id)).ToList();
        var captions = timeline.Captions.Where(c => !ids.Contains(c.Id)).ToList();
        var removed = timeline.Texts.Count - texts.Count + timeline.Captions.Count - captions.Count;
        return removed == 0 ? (timeline, 0) : (timeline with { Texts = texts, Captions = captions }, removed);
    }

    /// <summary>Splits a text item or caption at <paramref name="time"/>; null if <paramref name="id"/> is neither.</summary>
    private static EditResult? SplitTextItem(Timeline timeline, string id, long time, long minimum)
    {
        if (timeline.Texts.FirstOrDefault(t => t.Id == id) is { } text)
        {
            var offset = time - text.Start;
            if (offset < minimum || text.Duration - offset < minimum)
                return new EditResult(timeline);
            var (leftKeys, rightKeys) = Keyframes.Split(text.Keyframes, offset);
            var left = text with { Duration = offset, AnimateOut = ItemAnimation.None, Keyframes = leftKeys };
            var right = text with { Id = NewId(), Start = time, Duration = text.Duration - offset, AnimateIn = ItemAnimation.None, Keyframes = rightKeys };
            return new EditResult(timeline with { Texts = SortTexts(timeline.Texts.Where(t => t.Id != id).Append(left).Append(right)) }, offset, right.Id);
        }
        if (timeline.Captions.FirstOrDefault(c => c.Id == id) is { } cue)
        {
            var offset = time - cue.Start;
            if (offset < minimum || cue.Duration - offset < minimum)
                return new EditResult(timeline);
            var left = cue with { Duration = offset };
            var right = cue with { Id = NewId(), Start = time, Duration = cue.Duration - offset };
            return new EditResult(timeline with { Captions = timeline.Captions.Where(c => c.Id != id).Append(left).Append(right).OrderBy(c => c.Start).ToList() }, offset, right.Id);
        }
        return null;
    }

    private static string? ValidateStage3(Timeline timeline, HashSet<string> ids)
    {
        foreach (var group in timeline.Texts.GroupBy(t => t.Track))
        {
            long previousEnd = long.MinValue;
            foreach (var text in group.OrderBy(t => t.Start))
            {
                if (!ids.Add(text.Id))
                    return $"Duplicate id {text.Id}";
                if (text.Duration <= 0 || text.Start < 0 || text.Track < 0)
                    return $"Text {text.Id} has a bad range";
                if (text.Start < previousEnd)
                    return $"Texts overlap on track T{group.Key + 1}";
                previousEnd = text.End;
            }
        }
        long captionEnd = long.MinValue;
        foreach (var cue in timeline.Captions.OrderBy(c => c.Start))
        {
            if (!ids.Add(cue.Id))
                return $"Duplicate id {cue.Id}";
            if (cue.Duration <= 0 || cue.Start < 0)
                return $"Caption {cue.Id} has a bad range";
            if (cue.Start < captionEnd)
                return "Captions overlap";
            captionEnd = cue.End;
        }
        return null;
    }
}
