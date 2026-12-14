using System.Globalization;
using System.Text;

namespace ClipForge.Core.Editing;

/// <summary>Values that can change over an item's length with keyframes.</summary>
/// <remarks>
/// Units match the item's own fields: X/Y are fractions of the frame (a text's
/// centre, an overlay's top-left corner), Scale multiplies the item's size,
/// Rotation is degrees clockwise, Opacity and Volume are gains (1 = as is),
/// Zoom/PanX/PanY are <see cref="Motion"/> values.
/// </remarks>
public enum AnimatedProperty { X, Y, Scale, Rotation, Opacity, Zoom, PanX, PanY, Volume }

/// <summary>How a value travels from one keyframe to the next.</summary>
public enum KeyEasing
{
    /// <summary>Starts and ends gently (smoothstep). The default: camera moves look natural.</summary>
    Smooth,
    /// <summary>Constant speed.</summary>
    Linear,
    /// <summary>Stays at this value, then jumps at the next keyframe.</summary>
    Hold,
}

/// <summary>
/// One keyframe. <see cref="Time"/> is relative to the item's start, so moving
/// the item moves its animation; <see cref="Easing"/> shapes the way to the NEXT keyframe.
/// </summary>
public sealed record Keyframe(long Time, double Value, KeyEasing Easing = KeyEasing.Smooth);

/// <summary>The keyframes of one property, sorted by time.</summary>
public sealed record KeyframeTrack
{
    public required AnimatedProperty Property { get; init; }
    public IReadOnlyList<Keyframe> Keys { get; init; } = [];

    // Records compare lists by reference; compare the keys themselves so a
    // reloaded project equals the saved one and no-op edits are recognised.
    public bool Equals(KeyframeTrack? other) => other is not null && Property == other.Property && Keys.SequenceEqual(other.Keys);

    public override int GetHashCode() => HashCode.Combine(Property, Keys.Count);

    /// <summary>
    /// Value at <paramref name="time"/> (item-relative). Before the first key the
    /// first value holds, after the last one the last value holds.
    /// </summary>
    public double ValueAt(long time)
    {
        var keys = Keys;
        if (keys.Count == 0)
            return 0;
        if (time <= keys[0].Time)
            return keys[0].Value;
        for (var i = 0; i < keys.Count - 1; i++)
        {
            var a = keys[i];
            var b = keys[i + 1];
            if (time >= b.Time)
                continue;
            var p = b.Time > a.Time ? (time - a.Time) / (double)(b.Time - a.Time) : 1;
            return a.Value + (b.Value - a.Value) * Keyframes.Ease(a.Easing, p);
        }
        return keys[^1].Value;
    }
}

/// <summary>
/// All keyframes of one item (a clip, overlay, text or sound). Immutable; every
/// change returns a new instance, or null once nothing is animated, so an item
/// without animation stores nothing.
/// </summary>
/// <remarks>
/// Keyframes may sit outside the item's current length: trimming or splitting
/// keeps the keys just beyond the edge so the visible part of the move doesn't
/// change shape. Only keys inside the item are drawn and edited.
/// </remarks>
public sealed record Keyframes
{
    /// <summary>Upper bound on keys per property; keeps the export's filter expressions a sane size.</summary>
    public const int MaxKeysPerProperty = 60;

    public IReadOnlyList<KeyframeTrack> Tracks { get; init; } = [];

    public bool Equals(Keyframes? other) => other is not null && Tracks.SequenceEqual(other.Tracks);

    public override int GetHashCode() => Tracks.Count;

    public KeyframeTrack? Track(AnimatedProperty property) => Tracks.FirstOrDefault(t => t.Property == property);

    public bool Has(AnimatedProperty property) => Track(property) is { Keys.Count: > 0 };

    /// <summary>Times of every keyframe of any property, sorted, without duplicates.</summary>
    public IReadOnlyList<long> Times() => Tracks.SelectMany(t => t.Keys).Select(k => k.Time).Distinct().Order().ToList();

    public static double Ease(KeyEasing easing, double p)
    {
        p = Math.Clamp(p, 0, 1);
        return easing switch
        {
            KeyEasing.Linear => p,
            KeyEasing.Hold => 0,
            _ => p * p * (3 - 2 * p),
        };
    }

    /// <summary>Sets (or replaces, within <paramref name="tolerance"/>) one keyframe.</summary>
    public static Keyframes? With(Keyframes? set, AnimatedProperty property, long time, double value, KeyEasing? easing = null, long tolerance = 0)
    {
        var track = set?.Track(property);
        var keys = track?.Keys.ToList() ?? [];
        var existing = keys.FindIndex(k => Math.Abs(k.Time - time) <= tolerance);
        if (existing >= 0)
            keys[existing] = keys[existing] with { Value = value, Easing = easing ?? keys[existing].Easing };
        else if (keys.Count < MaxKeysPerProperty)
            // A new key takes the easing of the one before it, so a curve keeps its feel.
            keys.Add(new Keyframe(time, value, easing ?? keys.LastOrDefault(k => k.Time < time)?.Easing ?? KeyEasing.Smooth));
        return Replace(set, property, keys);
    }

    /// <summary>Removes the keyframe of <paramref name="property"/> at <paramref name="time"/> (all properties when null).</summary>
    public static Keyframes? Without(Keyframes? set, AnimatedProperty? property, long time, long tolerance = 0)
    {
        if (set is null)
            return null;
        var tracks = set.Tracks.Select(t => property is null || t.Property == property
            ? t with { Keys = t.Keys.Where(k => Math.Abs(k.Time - time) > tolerance).ToList() }
            : t);
        return Build(tracks);
    }

    /// <summary>Just the keys of <paramref name="property"/>.</summary>
    public static Keyframes? Only(Keyframes? set, AnimatedProperty property) =>
        set is null ? null : Build(set.Tracks.Where(t => t.Property == property));

    /// <summary>Every volume key multiplied by <paramref name="gain"/>, kept within what the volume slider allows.</summary>
    public static Keyframes? ScaledVolume(Keyframes? set, double gain) =>
        set is null ? null : Build(set.Tracks.Select(t => t.Property != AnimatedProperty.Volume ? t
            : t with { Keys = t.Keys.Select(k => k with { Value = Math.Clamp(k.Value * gain, 0, 4) }).ToList() }));

    public static Keyframes? Cleared(Keyframes? set, AnimatedProperty property) =>
        set is null ? null : Build(set.Tracks.Where(t => t.Property != property));

    /// <summary>Changes the easing of every key at <paramref name="time"/>.</summary>
    public static Keyframes? WithEasing(Keyframes? set, long time, KeyEasing easing, long tolerance = 0) =>
        set is null ? null : Build(set.Tracks.Select(t => t with
        {
            Keys = t.Keys.Select(k => Math.Abs(k.Time - time) <= tolerance ? k with { Easing = easing } : k).ToList(),
        }));

    /// <summary>
    /// Moves every key at <paramref name="from"/> to <paramref name="to"/>. A key
    /// already at the destination is replaced (dropping a key on another merges them).
    /// </summary>
    public static Keyframes? Moved(Keyframes? set, long from, long to, long tolerance = 0)
    {
        if (set is null)
            return null;
        return Build(set.Tracks.Select(t =>
        {
            var moving = t.Keys.Where(k => Math.Abs(k.Time - from) <= tolerance).ToList();
            if (moving.Count == 0)
                return t;
            var rest = t.Keys.Where(k => Math.Abs(k.Time - from) > tolerance && Math.Abs(k.Time - to) > tolerance);
            return t with { Keys = rest.Append(moving[0] with { Time = to }).ToList() };
        }));
    }

    /// <summary>Shifts every key by <paramref name="delta"/> (an item's start edge moved by −delta).</summary>
    public static Keyframes? Shifted(Keyframes? set, long delta) =>
        set is null || delta == 0 ? set : Build(set.Tracks.Select(t => t with { Keys = t.Keys.Select(k => k with { Time = k.Time + delta }).ToList() }));

    /// <summary>Stretches key times by <paramref name="factor"/> (a clip's speed changed, so its content takes longer or shorter).</summary>
    public static Keyframes? Scaled(Keyframes? set, double factor) =>
        set is null || Math.Abs(factor - 1) < 1e-12 ? set
            : Build(set.Tracks.Select(t => t with { Keys = t.Keys.Select(k => k with { Time = (long)Math.Round(k.Time * factor) }).ToList() }));

    /// <summary>
    /// Splits at <paramref name="offset"/>: the left part keeps keys up to the
    /// cut (plus the first one after it), the right part keeps keys from the cut
    /// (plus the last one before it), shifted so the cut is its time 0. Keeping
    /// those neighbours means both halves play exactly the original curve.
    /// </summary>
    public static (Keyframes? Left, Keyframes? Right) Split(Keyframes? set, long offset)
    {
        if (set is null)
            return (null, null);
        var left = new List<KeyframeTrack>();
        var right = new List<KeyframeTrack>();
        foreach (var track in set.Tracks)
        {
            var keys = track.Keys;
            var firstAfter = keys.ToList().FindIndex(k => k.Time > offset);
            var lastBefore = keys.ToList().FindLastIndex(k => k.Time < offset);
            left.Add(track with { Keys = keys.Where((k, i) => k.Time <= offset || i == firstAfter).ToList() });
            right.Add(track with { Keys = keys.Where((k, i) => k.Time >= offset || i == lastBefore).Select(k => k with { Time = k.Time - offset }).ToList() });
        }
        return (Build(left), Build(right));
    }

    private static Keyframes? Replace(Keyframes? set, AnimatedProperty property, List<Keyframe> keys)
    {
        var others = set?.Tracks.Where(t => t.Property != property) ?? [];
        return Build(others.Append(new KeyframeTrack { Property = property, Keys = keys }));
    }

    /// <summary>Sorts keys and tracks and drops empty tracks; null when nothing is left.</summary>
    private static Keyframes? Build(IEnumerable<KeyframeTrack> tracks)
    {
        var cleaned = tracks
            .Select(t => t with { Keys = t.Keys.OrderBy(k => k.Time).ToList() })
            .Where(t => t.Keys.Count > 0)
            .OrderBy(t => t.Property)
            .ToList();
        return cleaned.Count == 0 ? null : new Keyframes { Tracks = cleaned };
    }

    /// <summary>
    /// The track as an ffmpeg expression of <paramref name="time"/> (an expression
    /// giving item-relative seconds), mirroring <see cref="KeyframeTrack.ValueAt"/>.
    /// </summary>
    /// <remarks>
    /// Nested <c>if(lt(time,tₖ₊₁), segmentₖ, …)</c>; each segment is
    /// vₖ + Δv·ease(p). The result uses plain commas, so callers must put it
    /// inside single quotes in the filter graph.
    /// </remarks>
    public static string Expression(KeyframeTrack track, string time, Func<double, double>? map = null)
    {
        map ??= v => v;
        var keys = track.Keys;
        if (keys.Count == 0)
            return "0";
        if (keys.Count == 1)
            return F(map(keys[0].Value));
        var expression = new StringBuilder();
        var open = 0;
        expression.Append(CultureInfo.InvariantCulture, $"if(lt({time},{S(keys[0].Time)}),{F(map(keys[0].Value))},");
        open++;
        for (var i = 0; i < keys.Count - 1; i++)
        {
            var a = keys[i];
            var b = keys[i + 1];
            var from = map(a.Value);
            var delta = map(b.Value) - from;
            var span = Math.Max(1, b.Time - a.Time);
            var p = $"(({time}-{S(a.Time)})/{S(span)})";
            var eased = a.Easing switch
            {
                KeyEasing.Linear => p,
                KeyEasing.Hold => "0",
                _ => $"({p}*{p}*(3-2*{p}))",
            };
            expression.Append(CultureInfo.InvariantCulture, $"if(lt({time},{S(b.Time)}),{F(from)}+{F(delta)}*{eased},");
            open++;
        }
        expression.Append(F(map(keys[^1].Value)));
        expression.Append(')', open);
        return expression.ToString();
    }

    private static string S(long ticks) => F(Ticks.ToSeconds(ticks));

    private static string F(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}

/// <summary>An item whose values can be keyframed.</summary>
public interface IAnimatedItem
{
    string Id { get; }
    long Duration { get; }
    Keyframes? Keyframes { get; }

    /// <summary>The value when the property isn't animated (the item's own field).</summary>
    double BaseValue(AnimatedProperty property);

    bool Supports(AnimatedProperty property);
}

public static class AnimatedItems
{
    /// <summary>Value of <paramref name="property"/> at item-relative <paramref name="time"/>.</summary>
    public static double ValueAt(this IAnimatedItem item, AnimatedProperty property, long time) =>
        item.Keyframes?.Track(property) is { Keys.Count: > 0 } track ? track.ValueAt(time) : item.BaseValue(property);

    public static bool IsAnimated(this IAnimatedItem item, AnimatedProperty property) => item.Keyframes?.Has(property) == true;

    /// <summary>Keeps a value inside what the property allows.</summary>
    public static double Clamp(AnimatedProperty property, double value) => property switch
    {
        AnimatedProperty.X or AnimatedProperty.Y => Math.Clamp(value, -1, 2),
        AnimatedProperty.Scale => Math.Clamp(value, 0.05, 8),
        AnimatedProperty.Rotation => Math.Clamp(value, -720, 720),
        AnimatedProperty.Opacity => Math.Clamp(value, 0, 1),
        AnimatedProperty.Zoom => Math.Clamp(value, 1, 8),
        AnimatedProperty.PanX or AnimatedProperty.PanY => Math.Clamp(value, -1, 1),
        AnimatedProperty.Volume => Math.Clamp(value, 0, 4),
        _ => value,
    };

    /// <summary>Zoom and pan of a main-track clip at clip-relative <paramref name="time"/>.</summary>
    public static Motion MotionAt(this TimelineClip clip, long time) => clip.Keyframes is null
        ? clip.Motion
        : new Motion
        {
            Zoom = clip.ValueAt(AnimatedProperty.Zoom, time),
            PanX = clip.ValueAt(AnimatedProperty.PanX, time),
            PanY = clip.ValueAt(AnimatedProperty.PanY, time),
        };

    public static bool HasAnimatedMotion(this TimelineClip clip) =>
        clip.IsAnimated(AnimatedProperty.Zoom) || clip.IsAnimated(AnimatedProperty.PanX) || clip.IsAnimated(AnimatedProperty.PanY);

    /// <summary>
    /// Converts a schema-3 clip's start/end framing (<see cref="TimelineClip.MotionEnd"/>)
    /// to the two keyframes it meant: linear from the first frame to the last.
    /// </summary>
    public static TimelineClip WithLegacyMotionAsKeyframes(this TimelineClip clip)
    {
        if (clip.MotionEnd is not { } end)
            return clip;
        var keys = clip.Keyframes;
        var last = Math.Max(0, clip.Duration);
        foreach (var (property, from, to) in new[]
                 {
                     (AnimatedProperty.Zoom, clip.Motion.Zoom, end.Zoom),
                     (AnimatedProperty.PanX, clip.Motion.PanX, end.PanX),
                     (AnimatedProperty.PanY, clip.Motion.PanY, end.PanY),
                 })
        {
            if (Math.Abs(from - to) < 1e-9)
                continue;
            keys = Keyframes.With(keys, property, 0, from, KeyEasing.Linear);
            keys = Keyframes.With(keys, property, last, to, KeyEasing.Linear);
        }
        return clip with { MotionEnd = null, Keyframes = keys };
    }
}
