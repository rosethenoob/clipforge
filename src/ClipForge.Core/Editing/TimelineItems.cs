namespace ClipForge.Core.Editing;

/// <summary>Transition styles. Each maps to one ffmpeg xfade transition (see <see cref="Transitions"/>).</summary>
public enum TransitionKind
{
    Fade, FadeBlack, FadeWhite, Dissolve, WipeLeft, WipeRight, WipeUp, WipeDown,
    SlideLeft, SlideRight, CircleOpen, Radial, SmoothLeft, ZoomIn, Pixelize, Blur,
}

/// <summary>
/// A transition at the cut after <see cref="AfterClipId"/> on the main track.
/// </summary>
/// <remarks>
/// It's centred on the cut and doesn't change the edit's length: the outgoing
/// clip runs on for Duration/2 past its out point and the incoming one starts
/// Duration/2 before its in point. Where the file has no frames there (the
/// clip already uses the very start or end), the edge frame is held, which is
/// what other editors do too.
/// </remarks>
public sealed record Transition(string AfterClipId, TransitionKind Kind, long Duration);

public enum AudioLaneKind { Music, Effects, Voiceover, Detached }

/// <summary>A piece of sound placed freely on an audio lane (not magnetic).</summary>
public sealed record AudioClip : IAnimatedItem
{
    public required string Id { get; init; }
    public required string MediaId { get; init; }
    /// <summary>Timeline time where it starts.</summary>
    public long Start { get; init; }
    public long SourceIn { get; init; }
    public required long Duration { get; init; }
    /// <summary>Which sound track of the file plays; 0 is the mix.</summary>
    public int SourceTrack { get; init; }
    public double Volume { get; init; } = 1;
    public long FadeIn { get; init; }
    public long FadeOut { get; init; }
    /// <summary>For detached audio: the main-track clip it came from (moves and deletes with it while linked).</summary>
    public string? LinkedClipId { get; init; }
    /// <summary>Animated volume (null = none).</summary>
    public Keyframes? Keyframes { get; init; }

    public long End => Start + Duration;

    public double BaseValue(AnimatedProperty property) => property == AnimatedProperty.Volume ? Volume : 0;

    public bool Supports(AnimatedProperty property) => property == AnimatedProperty.Volume;

    /// <summary>Fade-in / fade-out multiplier at timeline <paramref name="time"/>, linear like the export's afade.</summary>
    public double FadeGainAt(long time)
    {
        var level = 1.0;
        if (FadeIn > 0)
            level = Math.Min(level, (double)(time - Start) / FadeIn);
        if (FadeOut > 0)
            level = Math.Min(level, (double)(End - time) / FadeOut);
        return Math.Clamp(level, 0, 1);
    }
}

/// <summary>An audio track below the clip audio (A2 and up).</summary>
public sealed record AudioLane
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public AudioLaneKind Kind { get; init; } = AudioLaneKind.Music;
    public double Gain { get; init; } = 1;
    public bool Muted { get; init; }
    public bool Locked { get; init; }
    /// <summary>Preview-only listening aid; the export ignores solo.</summary>
    public bool Solo { get; init; }
    public IReadOnlyList<AudioClip> Clips { get; init; } = [];
}

/// <summary>Removes a colour (green screen) from an overlay.</summary>
public sealed record ChromaKey
{
    /// <summary>Colour to remove as RRGGBB.</summary>
    public string Color { get; init; } = "00FF00";
    /// <summary>0.01..1: how far from the colour still counts as background.</summary>
    public double Similarity { get; init; } = 0.15;
    /// <summary>0..1: softness of the edge.</summary>
    public double Blend { get; init; } = 0.05;
}

/// <summary>Position and size as fractions of the canvas (0..1), top-left origin.</summary>
public sealed record OverlayRect(double X, double Y, double Width, double Height);

/// <summary>A picture (image, GIF or video) over the main track, placed freely in time on V2.</summary>
public sealed record OverlayClip : IAnimatedItem
{
    public required string Id { get; init; }
    public required string MediaId { get; init; }
    public long Start { get; init; }
    public long SourceIn { get; init; }
    public required long Duration { get; init; }
    public OverlayRect Rect { get; init; } = new(0.56, 0.04, 0.4, 0.4);
    public ChromaKey? ChromaKey { get; init; }
    public double Opacity { get; init; } = 1;
    public ItemAnimation AnimateIn { get; init; }
    public ItemAnimation AnimateOut { get; init; }
    public long AnimationLength { get; init; } = ItemMotion.DefaultLength;
    /// <summary>Degrees clockwise, around the picture's centre.</summary>
    public double Rotation { get; init; }
    /// <summary>
    /// Animated position (the rectangle's top-left corner), size (a multiplier
    /// of <see cref="Rect"/>, around its centre), rotation and opacity.
    /// </summary>
    public Keyframes? Keyframes { get; init; }

    public long End => Start + Duration;

    public double BaseValue(AnimatedProperty property) => property switch
    {
        AnimatedProperty.X => Rect.X,
        AnimatedProperty.Y => Rect.Y,
        AnimatedProperty.Scale => 1,
        AnimatedProperty.Rotation => Rotation,
        AnimatedProperty.Opacity => Opacity,
        _ => 0,
    };

    public bool Supports(AnimatedProperty property) => property is AnimatedProperty.X or AnimatedProperty.Y or
        AnimatedProperty.Scale or AnimatedProperty.Rotation or AnimatedProperty.Opacity;
}

/// <summary>Transition names, descriptions and their ffmpeg xfade identifiers.</summary>
public static class Transitions
{
    public static readonly long DefaultDuration = Ticks.PerSecond / 2;
    public static readonly long MaxDuration = 3 * Ticks.PerSecond;

    public static string XfadeName(TransitionKind kind) => kind switch
    {
        TransitionKind.FadeBlack => "fadeblack",
        TransitionKind.FadeWhite => "fadewhite",
        TransitionKind.Dissolve => "dissolve",
        TransitionKind.WipeLeft => "wipeleft",
        TransitionKind.WipeRight => "wiperight",
        TransitionKind.WipeUp => "wipeup",
        TransitionKind.WipeDown => "wipedown",
        TransitionKind.SlideLeft => "slideleft",
        TransitionKind.SlideRight => "slideright",
        TransitionKind.CircleOpen => "circleopen",
        TransitionKind.Radial => "radial",
        TransitionKind.SmoothLeft => "smoothleft",
        TransitionKind.ZoomIn => "zoomin",
        TransitionKind.Pixelize => "pixelize",
        TransitionKind.Blur => "hblur",
        _ => "fade",
    };

    public static string Label(TransitionKind kind) => kind switch
    {
        TransitionKind.Fade => "Crossfade",
        TransitionKind.FadeBlack => "Fade through black",
        TransitionKind.FadeWhite => "Fade through white",
        TransitionKind.Dissolve => "Dissolve",
        TransitionKind.WipeLeft => "Wipe left",
        TransitionKind.WipeRight => "Wipe right",
        TransitionKind.WipeUp => "Wipe up",
        TransitionKind.WipeDown => "Wipe down",
        TransitionKind.SlideLeft => "Slide left",
        TransitionKind.SlideRight => "Slide right",
        TransitionKind.CircleOpen => "Circle open",
        TransitionKind.Radial => "Clock wipe",
        TransitionKind.SmoothLeft => "Smooth slide",
        TransitionKind.ZoomIn => "Zoom in",
        TransitionKind.Pixelize => "Pixelate",
        TransitionKind.Blur => "Blur",
        _ => kind.ToString(),
    };
}
