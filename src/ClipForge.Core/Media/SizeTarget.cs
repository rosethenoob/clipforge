using System.Globalization;

namespace ClipForge.Core.Media;

/// <summary>How to encode a copy that has to stay under <paramref name="LimitBytes"/>.</summary>
/// <param name="Fps">Frame rate to convert to, or null to keep the source's.</param>
/// <param name="AudioKbps">0 = the clip has no sound.</param>
public sealed record SizePlan(long LimitBytes, int VideoKbps, int AudioKbps, int Width, int Height, double? Fps);

/// <summary>
/// Works out the bitrate, picture size and frame rate that make a clip fit a file size, for sites that limit uploads.
/// Pure, so it's tested without ffmpeg; <see cref="MediaTools.CompressToSizeAsync"/> runs the result.
/// </summary>
/// <remarks>
/// The length and the limit fix how many bits each second gets, so the choice is what to spend them on. A big
/// picture with too few bits turns to blocks, so each step of <see cref="Steps"/> needs a minimum bitrate, and the
/// best step the clip can afford is used.
/// Limits are decimal megabytes: 10 MB is 10,000,000 bytes. Some sites count 1,048,576 bytes to the megabyte,
/// and a decimal limit is under both.
/// </remarks>
public static class SizeTarget
{
    /// <summary>Below this even the smallest picture falls apart, so the clip counts as too long.</summary>
    public const int MinVideoKbps = 250;

    /// <summary>The limits offered in the Library, in megabytes.</summary>
    public static IReadOnlyList<int> Limits { get; } = [10, 25, 50, 100, 250, 500];

    /// <summary>The rest is kept back for the MP4 index and for the encoder missing its target a little.</summary>
    private const double UsableShare = 0.95;

    private const int LowAudioKbps = 64;

    // Best first. A clip above 31 fps never reaches the 30 fps steps of 1440p and 4K: at any bitrate they'd take, the
    // 1080p60 step comes first, because in games smooth motion is worth more than the extra pixels.
    // The short side rather than the height, so vertical clips get the same treatment.
    private static readonly (int ShortSide, int Fps, int MinKbps)[] Steps =
    [
        (2160, 60, 30_000),
        (1440, 60, 12_000),
        (1080, 60, 6000),
        (2160, 30, 20_000),
        (1440, 30, 8000),
        (1080, 30, 4000),
        (720, 60, 3000),
        (720, 30, 1500),
        (480, 30, MinVideoKbps),
    ];

    /// <summary>More than this adds size but nothing you can see, so a short clip stays well under the limit.</summary>
    private static int MostUsefulKbps(int shortSide) => shortSide switch { > 1440 => 60_000, > 1080 => 30_000, _ => 16_000 };

    public static long Bytes(int megabytes) => megabytes * 1_000_000L;

    /// <summary>The longest clip that still fits, in whole seconds.</summary>
    public static int LongestSeconds(long limitBytes, bool hasAudio) =>
        (int)(limitBytes * 8 * UsableShare / 1000 / (MinVideoKbps + (hasAudio ? LowAudioKbps : 0)));

    /// <summary>The plan for this clip, or null when it's too long for the limit (see <see cref="LongestSeconds"/>).</summary>
    public static SizePlan? Plan(MediaInfo source, long limitBytes)
    {
        if (source.DurationSeconds <= 0 || source.Width <= 0 || source.Height <= 0)
            return null;
        var totalKbps = limitBytes * 8 * UsableShare / 1000 / source.DurationSeconds;
        var audioKbps = source.AudioStreamCount == 0 ? 0 : totalKbps switch { >= 2000 => 128, >= 800 => 96, _ => LowAudioKbps };
        var videoKbps = (int)Math.Min(int.MaxValue, totalKbps - audioKbps);
        if (videoKbps < MinVideoKbps)
            return null;

        var shortSide = Math.Min(source.Width, source.Height);
        var isFast = source.Fps > 31;
        var step = Steps.First(s => videoKbps >= s.MinKbps && (isFast || s.Fps == 30) && IsUseful(s.ShortSide, shortSide));
        var scale = Math.Min(1.0, (double)step.ShortSide / shortSide);
        videoKbps = Math.Min(videoKbps, MostUsefulKbps((int)(shortSide * scale)));
        // The margin of one keeps 59.94 and 29.97 fps clips as they are.
        return new SizePlan(limitBytes, videoKbps, audioKbps, Even(source.Width * scale), Even(source.Height * scale),
            source.Fps > step.Fps + 1 ? step.Fps : null);
    }

    /// <summary>The next try after a copy came out at <paramref name="actualBytes"/>, over the limit.</summary>
    /// <remarks>
    /// A small miss is bad aim, and a lower bitrate fixes it. A big one means the picture can't be squeezed that far at
    /// this size (film grain, heavy rain, confetti), and asking for fewer bits again changes nothing. Then it gets
    /// smaller by as much as it missed.
    /// </remarks>
    public static SizePlan AfterMiss(SizePlan plan, long actualBytes)
    {
        var fits = (double)plan.LimitBytes / actualBytes;
        if (fits > 0.8)
            return plan with { VideoKbps = Math.Max(1, (int)(plan.VideoKbps * 0.95 * fits)) };
        var scale = Math.Max(0.5, Math.Sqrt(fits));
        return plan with
        {
            VideoKbps = Math.Max(1, (int)(plan.VideoKbps * 0.9)), Width = Even(plan.Width * scale), Height = Even(plan.Height * scale),
        };
    }

    /// <summary>False for a step that's bigger than the source when a smaller step already covers it: scaling up adds nothing.</summary>
    private static bool IsUseful(int stepSide, int sourceSide) => !Steps.Any(s => s.ShortSide < stepSide && s.ShortSide >= sourceSide);

    // H.264 with 4:2:0 color needs even dimensions.
    private static int Even(double value) => Math.Max(2, (int)Math.Round(value / 2) * 2);

    /// <summary>ffmpeg arguments up to and including the video encoder, the same for both passes.</summary>
    internal static List<string> VideoArguments(string source, SizePlan plan, string passLog)
    {
        var filter = string.Create(CultureInfo.InvariantCulture, $"scale={plan.Width}:{plan.Height}:flags=lanczos,setsar=1");
        if (plan.Fps is { } fps)
            filter = string.Create(CultureInfo.InvariantCulture, $"fps={fps},") + filter;
        return
        [
            "-hide_banner", "-loglevel", "error", "-y", "-i", source, "-map", "0:v:0", "-progress", "pipe:1",
            "-vf", filter, "-c:v", "libx264", "-preset", "fast", "-pix_fmt", "yuv420p",
            "-b:v", string.Create(CultureInfo.InvariantCulture, $"{plan.VideoKbps}k"), "-passlogfile", passLog,
        ];
    }

    /// <summary>Only the first track: in ClipForge recordings that's the full mix, and it's the one every player plays.</summary>
    internal static IReadOnlyList<string> AudioArguments(SizePlan plan) => plan.AudioKbps == 0
        ? ["-an"]
        : ["-map", "0:a:0", "-c:a", "aac", "-ac", "2", "-b:a", string.Create(CultureInfo.InvariantCulture, $"{plan.AudioKbps}k")];
}
