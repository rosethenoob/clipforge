using System.Globalization;
using ClipForge.Core.Editing;

namespace ClipForge.Core.Media;

/// <summary>
/// The rules for H.264 copies made only so a clip can play inside ClipForge: which clips need one, when to ask first,
/// and how ffmpeg makes it.
/// </summary>
/// <remarks>
/// WHY: WPF's MediaElement plays through the old Windows Media Player engine, which refuses AV1 even with the AV1 Video
/// Extension installed (measured 2026-12-25: H.264 and HEVC open, every AV1 file fails). Such a clip plays from a
/// converted copy in the cache. The recording itself is only ever read.
/// </remarks>
public static class PlaybackConversion
{
    /// <summary>From this length on the user is asked before a conversion starts.</summary>
    public const double AskFromSeconds = 5 * 60;

    /// <summary>
    /// The biggest a copy may get. Under the cache's 3 GB limit, or the next clean-up would throw away a copy that took
    /// half an hour to make.
    /// </summary>
    internal const long MaxCopyBytes = 2_500_000_000;

    /// <summary>Above this a quality setting decides the size, below it the length does.</summary>
    private const double PlentyBitsPerSecond = 40_000_000;

    private const int AudioBitsPerSecond = 192_000;

    /// <summary>Sound formats the player opens in an MP4 (each one tried). They're copied as they are; others become AAC.</summary>
    private static readonly string[] PlayableSound = ["aac", "mp3", "ac3", "eac3", "flac"];

    /// <summary>True for video the in-app player can't open on any PC. Anything else is tried as it is first.</summary>
    public static bool IsNeededFor(string videoCodec) => string.Equals(videoCodec, "av1", StringComparison.OrdinalIgnoreCase);

    /// <summary>Long videos, and ones whose length isn't known, wait for the user's OK.</summary>
    public static bool AsksFirst(double seconds) => !(seconds > 0 && seconds < AskFromSeconds);

    /// <summary>ffmpeg arguments, without the output file.</summary>
    /// <param name="start">With <paramref name="length"/>: only this part, beginning at the keyframe before it like a lossless cut.</param>
    public static List<string> Arguments(string path, MediaInfo source, string encoder, double? start = null, double? length = null)
    {
        var seconds = length ?? source.DurationSeconds;
        var budget = seconds > 0 ? MaxCopyBytes * 8.0 / seconds - AudioBitsPerSecond : PlentyBitsPerSecond;
        var (width, height) = PictureSize(source.Width, source.Height, budget);
        var arguments = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-progress", "pipe:1", "-nostats" };
        if (start is { } from && length is { } most)
            // Without -noaccurate_seek the picture would start at the exact moment and the copied sound at the keyframe.
            arguments.AddRange(["-noaccurate_seek", "-ss", MediaTools.Seconds(from), "-t", MediaTools.Seconds(most)]);
        arguments.AddRange(["-i", path, "-map", "0:v:0", "-map", "0:a:0?"]);
        if ((width, height) != (source.Width, source.Height) && width > 0)
            arguments.AddRange(["-vf", string.Create(CultureInfo.InvariantCulture, $"scale={width}:{height}")]);
        // Every frame keeps its own time: Quick Trim and the bookmarks use the player's position on the original.
        arguments.AddRange(["-fps_mode", "vfr"]);
        arguments.AddRange(EncoderArguments(encoder, source.Fps > 1 ? source.Fps : 30, budget));
        arguments.AddRange(PlayableSound.Contains(source.AudioCodec) ? ["-c:a", "copy"] : ["-c:a", "aac", "-b:a", Whole(AudioBitsPerSecond)]);
        arguments.AddRange(["-avoid_negative_ts", "make_zero", "-movflags", "+faststart"]);
        return arguments;
    }

    /// <summary>
    /// The picture size of a copy: at most 1440p and as wide as graphics card H.264 encoders go, smaller when a long
    /// video has few bits per second. Always even, never bigger than the source.
    /// </summary>
    public static (int Width, int Height) PictureSize(int width, int height, double bitsPerSecond)
    {
        if (width <= 0 || height <= 0)
            return (0, 0);
        var shortSide = bitsPerSecond switch { < 5_000_000 => 720.0, < 20_000_000 => 1080.0, _ => 1440.0 };
        var scale = Math.Min(1, Math.Min(shortSide / Math.Min(width, height), 4096.0 / Math.Max(width, height)));
        return (Even(width * scale), Even(height * scale));

        static int Even(double size) => Math.Max(2, (int)(size / 2 + 1e-6) * 2);
    }

    private static List<string> EncoderArguments(string encoder, double fps, double bitsPerSecond)
    {
        var keyframes = Whole(Math.Max(1, Math.Round(fps))); // one a second, so jumping around stays quick
        if (bitsPerSecond >= PlentyBitsPerSecond)
        {
            return encoder == "libx264"
                ? ["-c:v", encoder, "-g", keyframes, "-pix_fmt", "yuv420p", "-preset", "veryfast", "-crf", "21", .. Ceiling()]
                : [.. TimelineRenderer.VideoEncoderArgs(encoder, ExportQuality.Medium, fps), "-g", keyframes];
        }
        // 5% off: encoders miss their target a little, and the file has an index too.
        var rate = Whole(Math.Max(300_000, bitsPerSecond * 0.95));
        string[] mode = encoder switch
        {
            "libx264" => ["-preset", "veryfast"],
            "h264_nvenc" => ["-preset", "p5", "-rc", "vbr"],
            "h264_amf" => ["-quality", "balanced", "-rc", "vbr_peak"],
            _ => [],
        };
        return ["-c:v", encoder, "-g", keyframes, "-pix_fmt", "yuv420p", .. mode, "-b:v", rate, "-maxrate", rate, "-bufsize", rate];

        static string[] Ceiling() => ["-maxrate", Whole(PlentyBitsPerSecond), "-bufsize", Whole(PlentyBitsPerSecond)];
    }

    private static string Whole(double value) => value.ToString("0", CultureInfo.InvariantCulture);
}
