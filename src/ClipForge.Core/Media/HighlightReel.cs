using System.Globalization;

namespace ClipForge.Core.Media;

/// <summary>One stretch of a recording that goes into a highlight reel, in seconds.</summary>
public readonly record struct ReelPart(double Start, double End)
{
    public double Length => End - Start;
}

/// <summary>
/// A session's bookmarks joined into one video: each bookmark's moment (the same stretch Make a clip saves), one after
/// the other. Moments that overlap or nearly touch become one part, so nothing plays twice.
/// </summary>
public static class HighlightReel
{
    /// <summary>Parts closer than this are joined: a jump of a second or two looks like a glitch, not a cut.</summary>
    public const double JoinGapSeconds = 2;

    public static IReadOnlyList<ReelPart> Parts(IEnumerable<double> bookmarkOffsets, double beforeSeconds, double afterSeconds, double recordingLength)
    {
        var parts = new List<ReelPart>();
        foreach (var at in bookmarkOffsets.Order())
        {
            var start = Math.Max(0, at - beforeSeconds);
            var end = Math.Min(recordingLength, at + afterSeconds);
            if (end - start < 0.5)
                continue; // a bookmark past the end of a recording that stopped early
            if (parts.Count > 0 && start <= parts[^1].End + JoinGapSeconds)
                parts[^1] = parts[^1] with { End = Math.Max(parts[^1].End, end) };
            else
                parts.Add(new ReelPart(start, end));
        }
        return parts;
    }

    /// <summary>
    /// The ffmpeg arguments, without the output name. The recording is opened once per part with a fast seek, and
    /// the parts are joined with the concat filter, so the cuts land on the exact frame: unlike a lossless cut, a
    /// re-encode doesn't have to start on a keyframe. Only the first sound track (the full mix) is kept.
    /// </summary>
    public static IReadOnlyList<string> Arguments(string recording, IReadOnlyList<ReelPart> parts, bool hasSound)
    {
        if (parts.Count == 0)
            throw new ArgumentException("A reel needs at least one part.", nameof(parts));
        var arguments = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-progress", "pipe:1", "-nostats" };
        foreach (var part in parts)
            arguments.AddRange(["-ss", Seconds(part.Start), "-t", Seconds(part.Length), "-i", recording]);

        var inputs = string.Concat(Enumerable.Range(0, parts.Count).Select(i => hasSound ? $"[{i}:v:0][{i}:a:0]" : $"[{i}:v:0]"));
        var filter = $"{inputs}concat=n={parts.Count}:v=1:a={(hasSound ? 1 : 0)}[v]{(hasSound ? "[a]" : "")}";
        arguments.AddRange(["-filter_complex", filter, "-map", "[v]"]);
        if (hasSound)
            arguments.AddRange(["-map", "[a]", "-c:a", "aac", "-b:a", "192k"]);
        // veryfast with a quality target: close to the recording's look, and quick enough for a few minutes of video.
        arguments.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p", "-movflags", "+faststart"]);
        return arguments;
    }

    private static string Seconds(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
