namespace ClipForge.Core.Editing;

/// <summary>
/// Timeline time as whole microseconds.
/// </summary>
/// <remarks>
/// WHY integers: edit math (split, trim, ripple) repeated thousands of times
/// with doubles drifts, and two clips that "touch" stop comparing equal.
/// Microseconds are exact enough for 240 fps (4166 µs per frame) and are
/// what ffmpeg accepts directly. Frame snapping rounds to the canvas rate.
/// </remarks>
public static class Ticks
{
    public const long PerSecond = 1_000_000;

    public static long FromSeconds(double seconds) => (long)Math.Round(seconds * PerSecond);

    public static double ToSeconds(long ticks) => ticks / (double)PerSecond;

    /// <summary>Length of one frame at <paramref name="fps"/>, at least 1 µs.</summary>
    public static long Frame(double fps) => Math.Max(1, (long)Math.Round(PerSecond / Math.Max(1, fps)));

    /// <summary>Rounds to the nearest frame boundary.</summary>
    public static long SnapToFrame(long ticks, double fps)
    {
        var frame = PerSecond / Math.Max(1, fps);
        return (long)Math.Round(Math.Round(ticks / frame) * frame);
    }

    /// <summary>HH:MM:SS:FF timecode, the format the timeline toolbar shows.</summary>
    public static string Timecode(long ticks, double fps)
    {
        if (ticks < 0)
            ticks = 0;
        var rate = Math.Max(1, (int)Math.Round(fps));
        var totalFrames = (long)Math.Floor(ToSeconds(ticks) * rate + 1e-6);
        var frames = totalFrames % rate;
        var totalSeconds = totalFrames / rate;
        return $"{totalSeconds / 3600:00}:{totalSeconds / 60 % 60:00}:{totalSeconds % 60:00}:{frames:00}";
    }
}
