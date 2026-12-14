namespace ClipForge.Core.Editing;

/// <summary>Keyframe edits on any animated item (main clip, overlay, text, lane sound).</summary>
/// <remarks>
/// Times passed in and out are ITEM-relative (0 = the item's first frame; a
/// blur's are media time, see <see cref="BlurRegion"/>) and are snapped to the canvas frame grid, so a key always lands on a frame the
/// export renders. Two keys closer than half a frame count as the same key.
/// </remarks>
public static partial class TimelineEdits
{
    /// <summary>The item's own time at timeline <paramref name="time"/>, or null when the item isn't there.</summary>
    public static long? ItemTimeAt(Timeline timeline, string id, long time)
    {
        if (Blurs.Find(timeline, id) is var (clipIndex, blur))
        {
            var clip = timeline.Clips[clipIndex];
            var clipStart = TimelineLayout.StartOf(timeline, clipIndex);
            if (time < clipStart || time > clipStart + clip.Duration)
                return null;
            var source = Blurs.ToSource(clip, clipStart, time);
            return source >= blur.From && source <= blur.Duration ? source : null;
        }
        if (FindAnimated(timeline, id) is not var (item, start))
            return null;
        var local = time - start;
        return local >= 0 && local <= item.Duration ? local : null;
    }

    /// <summary>Where an item's own time falls on the timeline (may be outside the item's visible part).</summary>
    public static long TimelineTimeOf(Timeline timeline, string id, long itemTime) =>
        Blurs.Find(timeline, id) is var (clipIndex, _)
            ? Blurs.ToTimeline(timeline.Clips[clipIndex], TimelineLayout.StartOf(timeline, clipIndex), itemTime)
            : (FindAnimated(timeline, id)?.Start ?? 0) + itemTime;

    /// <summary>Finds any keyframe-able item by id, with its start on the timeline (a blur: its clip's start).</summary>
    public static (IAnimatedItem Item, long Start)? FindAnimated(Timeline timeline, string id)
    {
        var index = TimelineLayout.IndexOf(timeline, id);
        if (index >= 0)
            return (timeline.Clips[index], TimelineLayout.StartOf(timeline, index));
        if (timeline.Overlays.FirstOrDefault(o => o.Id == id) is { } overlay)
            return (overlay, overlay.Start);
        if (timeline.Texts.FirstOrDefault(t => t.Id == id) is { } text)
            return (text, text.Start);
        if (FindAudio(timeline, id) is var (_, audio))
            return (audio, audio.Start);
        if (Blurs.Find(timeline, id) is var (clipIndex, blur))
            return (blur, TimelineLayout.StartOf(timeline, clipIndex));
        return null;
    }

    /// <summary>
    /// Sets the value of <paramref name="property"/> at <paramref name="time"/>,
    /// adding a keyframe or replacing the one already there. Refused outside the
    /// item, for properties the item doesn't have, and on locked tracks.
    /// </summary>
    public static EditResult SetKeyframe(Timeline timeline, string id, AnimatedProperty property, long time, double value, KeyEasing? easing = null)
    {
        if (FindAnimated(timeline, id) is not var (item, _) || !item.Supports(property) || IsLocked(timeline, id))
            return new EditResult(timeline);
        time = Ticks.SnapToFrame(time, timeline.Canvas.Fps);
        if (time < 0 || time > item.Duration)
            return new EditResult(timeline);
        var keys = Keyframes.With(item.Keyframes, property, time, AnimatedItems.Clamp(property, value), easing, HalfFrame(timeline));
        return ReplaceKeyframes(timeline, id, keys);
    }

    /// <summary>Removes the key of <paramref name="property"/> (or of every property when null) at <paramref name="time"/>.</summary>
    public static EditResult RemoveKeyframe(Timeline timeline, string id, AnimatedProperty? property, long time)
    {
        if (FindAnimated(timeline, id) is not var (item, _) || IsLocked(timeline, id))
            return new EditResult(timeline);
        return ReplaceKeyframes(timeline, id, Keyframes.Without(item.Keyframes, property, time, HalfFrame(timeline)));
    }

    /// <summary>
    /// Stops animating <paramref name="property"/>: its keys go and the item
    /// keeps <paramref name="keepValue"/> as its fixed value (typically the value
    /// at the playhead, so nothing jumps).
    /// </summary>
    public static EditResult ClearKeyframes(Timeline timeline, string id, AnimatedProperty property, double keepValue)
    {
        if (FindAnimated(timeline, id) is not var (item, _) || !item.IsAnimated(property) || IsLocked(timeline, id))
            return new EditResult(timeline);
        var cleared = ReplaceKeyframes(timeline, id, Keyframes.Cleared(item.Keyframes, property)).Timeline;
        return SetBaseValue(cleared, id, property, keepValue);
    }

    /// <summary>Moves every key at <paramref name="from"/> to <paramref name="to"/> (clamped to the item).</summary>
    public static EditResult MoveKeyframes(Timeline timeline, string id, long from, long to)
    {
        if (FindAnimated(timeline, id) is not var (item, _) || IsLocked(timeline, id))
            return new EditResult(timeline);
        to = Math.Clamp(Ticks.SnapToFrame(to, timeline.Canvas.Fps), 0, item.Duration);
        var result = ReplaceKeyframes(timeline, id, Keyframes.Moved(item.Keyframes, from, to, HalfFrame(timeline)));
        return result with { Applied = to - from };
    }

    public static EditResult SetKeyframeEasing(Timeline timeline, string id, long time, KeyEasing easing)
    {
        if (FindAnimated(timeline, id) is not var (item, _) || IsLocked(timeline, id))
            return new EditResult(timeline);
        return ReplaceKeyframes(timeline, id, Keyframes.WithEasing(item.Keyframes, time, easing, HalfFrame(timeline)));
    }

    /// <summary>Key times inside the item (the ones the timeline draws and the arrows step through).</summary>
    /// <remarks>A blur's keys can also lie in a part of the file its clip has trimmed off; those don't count.</remarks>
    public static IReadOnlyList<long> VisibleKeyTimes(Timeline timeline, IAnimatedItem item)
    {
        if (item is not BlurRegion blur)
            return VisibleKeyTimes(item);
        if (Blurs.Find(timeline, blur.Id) is not var (index, _) || timeline.Clips[index].Hold)
            return [];
        var clip = timeline.Clips[index];
        return blur.Keyframes?.Times()
            .Where(t => t >= Math.Max(blur.From, clip.SourceIn) && t <= Math.Min(blur.Duration, clip.SourceOut)).ToList() ?? [];
    }

    private static IReadOnlyList<long> VisibleKeyTimes(IAnimatedItem item) =>
        item.Keyframes?.Times().Where(t => t >= 0 && t <= item.Duration).ToList() ?? [];

    private static long HalfFrame(Timeline timeline) => Ticks.Frame(timeline.Canvas.Fps) / 2;

    private static bool IsLocked(Timeline timeline, string id)
    {
        if (TimelineLayout.IndexOf(timeline, id) >= 0 || Blurs.Find(timeline, id) is not null)
            return timeline.VideoLocked;
        if (timeline.Overlays.Any(o => o.Id == id))
            return timeline.OverlaysLocked;
        if (timeline.Texts.Any(t => t.Id == id))
            return timeline.TextsLocked;
        return FindAudio(timeline, id) is var (lane, _) && lane.Locked;
    }

    private static EditResult ReplaceKeyframes(Timeline timeline, string id, Keyframes? keys)
    {
        var result = TimelineLayout.IndexOf(timeline, id) >= 0 ? Update(timeline, id, c => c with { Keyframes = keys })
            : timeline.Overlays.Any(o => o.Id == id) ? UpdateOverlay(timeline, id, o => o with { Keyframes = keys })
            : timeline.Texts.Any(t => t.Id == id) ? UpdateText(timeline, id, t => t with { Keyframes = keys })
            : Blurs.Find(timeline, id) is not null ? UpdateBlur(timeline, id, b => b with { Keyframes = keys })
            : UpdateAudioClip(timeline, id, a => a with { Keyframes = keys });
        return result with { ClipId = id };
    }

    /// <summary>Writes the fixed (un-animated) value of a property back into the item's own field.</summary>
    private static EditResult SetBaseValue(Timeline timeline, string id, AnimatedProperty property, double value)
    {
        value = AnimatedItems.Clamp(property, value);
        if (TimelineLayout.IndexOf(timeline, id) >= 0)
        {
            return Update(timeline, id, c => property switch
            {
                AnimatedProperty.Zoom => c with { Motion = c.Motion with { Zoom = value } },
                AnimatedProperty.PanX => c with { Motion = c.Motion with { PanX = value } },
                AnimatedProperty.PanY => c with { Motion = c.Motion with { PanY = value } },
                AnimatedProperty.Volume => c with { Volume = Math.Min(value, 2) },
                _ => c,
            });
        }
        if (timeline.Overlays.Any(o => o.Id == id))
        {
            return UpdateOverlay(timeline, id, o => property switch
            {
                AnimatedProperty.X => o with { Rect = o.Rect with { X = value } },
                AnimatedProperty.Y => o with { Rect = o.Rect with { Y = value } },
                // A fixed size lives in the rectangle: grow it around its centre.
                AnimatedProperty.Scale => o with { Rect = ScaledRect(o.Rect, value) },
                AnimatedProperty.Rotation => o with { Rotation = value },
                AnimatedProperty.Opacity => o with { Opacity = value },
                _ => o,
            });
        }
        if (timeline.Texts.Any(t => t.Id == id))
        {
            return UpdateText(timeline, id, t => property switch
            {
                AnimatedProperty.X => t with { X = value },
                AnimatedProperty.Y => t with { Y = value },
                AnimatedProperty.Scale => t with { Style = t.Style with { Size = t.Style.Size * value } },
                AnimatedProperty.Rotation => t with { Rotation = value },
                AnimatedProperty.Opacity => t with { Opacity = value },
                _ => t,
            });
        }
        if (Blurs.Find(timeline, id) is not null)
        {
            return UpdateBlur(timeline, id, b => property switch
            {
                AnimatedProperty.X => b with { Rect = b.Rect with { X = value } },
                AnimatedProperty.Y => b with { Rect = b.Rect with { Y = value } },
                AnimatedProperty.Scale => b with { Rect = ScaledRect(b.Rect, value) },
                _ => b,
            });
        }
        return property == AnimatedProperty.Volume ? UpdateAudioClip(timeline, id, a => a with { Volume = value }) : new EditResult(timeline);
    }

    /// <summary>The rectangle grown or shrunk by <paramref name="scale"/> around its centre.</summary>
    public static OverlayRect ScaledRect(OverlayRect r, double scale)
    {
        var w = r.Width * scale;
        var h = r.Height * scale;
        return new OverlayRect(r.X + (r.Width - w) / 2, r.Y + (r.Height - h) / 2, w, h);
    }
}
