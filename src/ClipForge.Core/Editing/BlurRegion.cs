using System.Text.Json.Serialization;

namespace ClipForge.Core.Editing;

/// <summary>How a blur hides what's under it.</summary>
public enum BlurStyle
{
    /// <summary>Big blocks, like the blur in Mark up.</summary>
    Pixelate,
    /// <summary>Soft, out-of-focus look.</summary>
    Blur,
    /// <summary>A filled shape. The only style that leaves nothing of the picture to recognize.</summary>
    Solid,
}

public enum BlurShape { Rectangle, Oval }

/// <summary>
/// An area of a main-track clip's picture that's hidden in the export.
/// </summary>
/// <remarks>
/// WHY it belongs to the clip, in the video file's own time and picture, instead of lying on a track like an
/// overlay: what it hides is part of the video. Stored this way, no edit can slide it off its target. Trimming,
/// splitting, moving or speeding up the clip changes nothing here, and zoom, crop and reframing happen after it.
///
/// <see cref="From"/> 0 and <see cref="To"/> null mean "from the very start" and "to the very end" of the file,
/// including parts that are trimmed off now. So a blur over the whole clip still covers footage revealed later,
/// and the few extra frames a transition borrows.
/// </remarks>
public sealed record BlurRegion : IAnimatedItem
{
    public required string Id { get; init; }
    /// <summary>First moment covered, in media time.</summary>
    public long From { get; init; }
    /// <summary>End of the covered part, in media time; null = to the end.</summary>
    public long? To { get; init; }
    public BlurStyle Style { get; init; } = BlurStyle.Pixelate;
    public BlurShape Shape { get; init; } = BlurShape.Rectangle;
    /// <summary>0..1: how coarse the blocks or how soft the blur. Solid ignores it.</summary>
    public double Strength { get; init; } = 0.5;
    /// <summary>Fill of the Solid style as RRGGBB.</summary>
    public string Color { get; init; } = "000000";
    /// <summary>Area as fractions of the video's own picture (not of the edit's frame).</summary>
    public OverlayRect Rect { get; init; } = new(0.35, 0.35, 0.3, 0.3);
    /// <summary>Animated position (the area's top-left corner) and size (a multiplier around its center). Times are media time.</summary>
    public Keyframes? Keyframes { get; init; }

    /// <summary><see cref="Color"/> as six safe hex digits; black when a saved edit holds something else.</summary>
    [JsonIgnore]
    public string FillHex => Color is { Length: 6 } hex && hex.All(Uri.IsHexDigit) ? hex.ToUpperInvariant() : "000000";

    /// <summary>Upper limit for keyframe times. The clip decides what's really visible.</summary>
    [JsonIgnore]
    public long Duration => To ?? long.MaxValue / 4;

    public double BaseValue(AnimatedProperty property) => property switch
    {
        AnimatedProperty.X => Rect.X,
        AnimatedProperty.Y => Rect.Y,
        AnimatedProperty.Scale => 1,
        _ => 0,
    };

    public bool Supports(AnimatedProperty property) => property is AnimatedProperty.X or AnimatedProperty.Y or AnimatedProperty.Scale;

    public bool Covers(long sourceTime) => sourceTime >= From && (To is not { } to || sourceTime < to);

    /// <summary>The area at a moment of the media, with keyframes applied.</summary>
    public OverlayRect RectAt(long sourceTime)
    {
        var scale = this.ValueAt(AnimatedProperty.Scale, sourceTime);
        var moved = Rect with { X = this.ValueAt(AnimatedProperty.X, sourceTime), Y = this.ValueAt(AnimatedProperty.Y, sourceTime) };
        return TimelineEdits.ScaledRect(moved, scale);
    }

    /// <summary>Size of the pixelate blocks for a picture whose shorter side is <paramref name="shortSide"/>.</summary>
    public int BlockFor(int shortSide) => Math.Max(8, (int)Math.Round(shortSide * (0.015 + 0.085 * Math.Clamp(Strength, 0, 1))));

    /// <summary>Gaussian radius (sigma) of the Blur style.</summary>
    public double SigmaFor(int shortSide) => Math.Max(6, shortSide * (0.012 + 0.06 * Math.Clamp(Strength, 0, 1)));
}

/// <summary>Where a blur shows on the timeline, and conversions between its media time and timeline time.</summary>
public static class Blurs
{
    /// <summary>Freeze frames and pictures show one moment, so their blurs cover the whole clip and don't move.</summary>
    public static bool IsStill(TimelineClip clip, MediaRef? media) => clip.Hold || media is { Kind: not MediaKind.Video };

    /// <summary>Whether the blur hides something at <paramref name="sourceTime"/> of this clip.</summary>
    public static bool IsActive(this BlurRegion blur, TimelineClip clip, MediaRef? media, long sourceTime) =>
        IsStill(clip, media) || blur.Covers(sourceTime);

    public static (int ClipIndex, BlurRegion Blur)? Find(Timeline timeline, string blurId)
    {
        for (var i = 0; i < timeline.Clips.Count; i++)
        {
            if (timeline.Clips[i].Blurs.FirstOrDefault(b => b.Id == blurId) is { } blur)
                return (i, blur);
        }
        return null;
    }

    /// <summary>The part of the timeline the blur covers, or null when that part of the clip is trimmed off.</summary>
    public static (long Start, long End)? Window(Timeline timeline, int clipIndex, BlurRegion blur, MediaRef? media)
    {
        var clip = timeline.Clips[clipIndex];
        var clipStart = TimelineLayout.StartOf(timeline, clipIndex);
        if (IsStill(clip, media))
            return (clipStart, clipStart + clip.Duration);
        var from = Math.Max(blur.From, clip.SourceIn);
        var to = Math.Min(blur.To ?? long.MaxValue, clip.SourceOut);
        if (to <= from)
            return null;
        // Both ends are converted, then ordered: a backward clip swaps them.
        var a = ToTimeline(clip, clipStart, from);
        var b = ToTimeline(clip, clipStart, to);
        return a <= b ? (a, b) : (b, a);
    }

    /// <summary>Timeline time at which <paramref name="clip"/> shows <paramref name="sourceTime"/>.</summary>
    public static long ToTimeline(TimelineClip clip, long clipStart, long sourceTime) =>
        clip.Hold ? clipStart : clipStart + (long)Math.Round((clip.Reverse ? clip.SourceOut - sourceTime : sourceTime - clip.SourceIn) / clip.Speed);

    /// <summary>Media time shown at <paramref name="time"/>, without clamping to the clip.</summary>
    public static long ToSource(TimelineClip clip, long clipStart, long time)
    {
        if (clip.Hold)
            return clip.SourceIn;
        var played = (long)Math.Round((time - clipStart) * clip.Speed);
        return Math.Max(0, clip.Reverse ? clip.SourceOut - played : clip.SourceIn + played);
    }

    /// <summary>The same blurs under new ids, for a copy of the clip (ids are unique across the edit).</summary>
    internal static IReadOnlyList<BlurRegion> Copies(IReadOnlyList<BlurRegion> blurs) =>
        blurs.Count == 0 ? blurs : blurs.Select(b => b with { Id = TimelineEdits.NewId() }).ToList();

    /// <summary>Equal apart from their ids.</summary>
    internal static bool SameLook(IReadOnlyList<BlurRegion> a, IReadOnlyList<BlurRegion> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First with { Id = "" } == p.Second with { Id = "" });
}
