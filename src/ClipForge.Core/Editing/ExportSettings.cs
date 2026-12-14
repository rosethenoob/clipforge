using ClipForge.Core.Media;

namespace ClipForge.Core.Editing;

public enum VideoCodec { H264, Hevc }

/// <summary>Which encoder renders the export.</summary>
public enum EncoderChoice
{
    /// <summary>Graphics card if it has a working encoder, else the CPU.</summary>
    Auto,
    Hardware,
    Cpu,
}

/// <summary>Scaling filter: sharper costs more time. Lanczos also gives the cleanest edges (least aliasing) when shrinking.</summary>
public enum ScalingQuality { Sharpest, Balanced, Fastest }

/// <summary>Export choices. Zero width/height/fps means "same as the timeline".</summary>
public sealed record ExportSettings
{
    public string PresetId { get; init; } = ExportPresets.MatchId;
    public int Width { get; init; }
    public int Height { get; init; }
    public double Fps { get; init; }
    public VideoCodec Codec { get; init; } = VideoCodec.H264;
    public EncoderChoice Encoder { get; init; } = EncoderChoice.Auto;
    public ExportQuality Quality { get; init; } = ExportQuality.Original;
    public ScalingQuality Scaling { get; init; } = ScalingQuality.Sharpest;
    /// <summary>Evens out loudness to about -14 LUFS, what TikTok, Reels and Shorts play at.</summary>
    public bool NormalizeLoudness { get; init; }
    /// <summary>The mix first, then every sound on its own track, for other video editors. Off: only the mix.</summary>
    public bool SeparateSound { get; init; }
}

public enum CanvasShape { Widescreen, Vertical, Square, Portrait }

/// <summary>A named export target.</summary>
public sealed record ExportPreset(string Id, string Name, CanvasShape? Shape, int Width, int Height, double Fps, bool NormalizeLoudness, ExportQuality Quality);

public static class ExportPresets
{
    public const string MatchId = "match";
    public const string CustomId = "custom";

    public static IReadOnlyList<ExportPreset> All { get; } =
    [
        new(MatchId, "Same as timeline", null, 0, 0, 0, false, ExportQuality.Original),
        new("youtube-1080", "YouTube 1080p", CanvasShape.Widescreen, 1920, 1080, 0, false, ExportQuality.High),
        new("youtube-4k", "YouTube 4K", CanvasShape.Widescreen, 3840, 2160, 0, false, ExportQuality.High),
        new("tiktok", "TikTok", CanvasShape.Vertical, 1080, 1920, 60, true, ExportQuality.Medium),
        new("reels", "Instagram Reels", CanvasShape.Vertical, 1080, 1920, 30, true, ExportQuality.Medium),
        new("shorts", "YouTube Shorts", CanvasShape.Vertical, 1080, 1920, 60, true, ExportQuality.High),
        new("square", "Square post", CanvasShape.Square, 1080, 1080, 30, true, ExportQuality.Medium),
        new("discord", "Small file (Discord)", null, 1280, 720, 30, false, ExportQuality.Small),
        new(CustomId, "Custom", null, 0, 0, 0, false, ExportQuality.Original),
    ];

    public static ExportPreset Find(string id) => All.FirstOrDefault(p => p.Id == id) ?? All[0];

    /// <summary>
    /// Canvas size for a shape, based on the source's resolution so a 1440p
    /// clip keeps its detail in 16:9 while vertical/social shapes use the
    /// sizes those apps expect.
    /// </summary>
    public static CanvasSettings CanvasFor(CanvasShape shape, int sourceWidth, int sourceHeight, double fps)
    {
        var (width, height) = shape switch
        {
            CanvasShape.Vertical => (1080, 1920),
            CanvasShape.Square => (1080, 1080),
            CanvasShape.Portrait => (1080, 1350),
            _ => sourceWidth > 0 && sourceHeight > 0 && Math.Abs(sourceWidth / (double)sourceHeight - 16.0 / 9) < 0.02
                ? (Even(sourceWidth), Even(sourceHeight))
                : (1920, 1080),
        };
        return new CanvasSettings { Width = width, Height = height, Fps = fps > 0 ? fps : 60 };
    }

    public static CanvasShape ShapeOf(CanvasSettings canvas)
    {
        var ratio = canvas.Width / (double)canvas.Height;
        if (Math.Abs(ratio - 9.0 / 16) < 0.02)
            return CanvasShape.Vertical;
        if (Math.Abs(ratio - 1) < 0.02)
            return CanvasShape.Square;
        if (Math.Abs(ratio - 0.8) < 0.02)
            return CanvasShape.Portrait;
        return CanvasShape.Widescreen;
    }

    public static int Even(int value) => Math.Max(2, value / 2 * 2);
}

/// <summary>Areas social apps cover with their own buttons and captions, as fractions of a 9:16 frame.</summary>
public sealed record SafeZone(string Id, string Name, double Top, double Bottom, double Left, double Right);

public static class SafeZones
{
    // Approximate, from each app's published creator guidance for 1080×1920:
    // top bar, bottom caption/description area, right-hand action buttons.
    public static IReadOnlyList<SafeZone> All { get; } =
    [
        new("tiktok", "TikTok", 0.07, 0.20, 0.06, 0.15),
        new("reels", "Instagram Reels", 0.07, 0.18, 0.06, 0.12),
        new("shorts", "YouTube Shorts", 0.08, 0.20, 0.05, 0.14),
    ];
}
