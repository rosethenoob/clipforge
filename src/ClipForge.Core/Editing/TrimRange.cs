namespace ClipForge.Core.Editing;

/// <summary>
/// The part of a clip Quick Trim keeps. Start always stays before End by at least <see cref="MinimumSeconds"/>, and
/// both stay inside the clip, however the user sets them.
/// </summary>
public readonly record struct TrimRange(double Start, double End)
{
    /// <summary>A trimmed copy shorter than this isn't worth a file, and a lossless cut can't be that exact anyway.</summary>
    public const double MinimumSeconds = 1;

    // Players stop a few frames short of the end; within this much counts as the very start or end.
    private const double Slack = 0.05;

    public double Length => End - Start;

    public static TrimRange Whole(double durationSeconds) => new(0, Math.Max(0, durationSeconds));

    /// <summary>A new start; pushed back if it would leave less than the minimum before the end.</summary>
    public TrimRange WithStart(double seconds) =>
        this with { Start = Math.Clamp(seconds, 0, Math.Max(0, End - MinimumSeconds)) };

    /// <summary>A new end; pushed forward if it would leave less than the minimum after the start.</summary>
    public TrimRange WithEnd(double seconds, double durationSeconds) =>
        this with { End = Math.Clamp(seconds, Math.Min(Start + MinimumSeconds, durationSeconds), durationSeconds) };

    /// <summary>True when nothing would be cut off, so there's nothing to save.</summary>
    public bool KeepsAll(double durationSeconds) => Start <= Slack && End >= durationSeconds - Slack;
}
