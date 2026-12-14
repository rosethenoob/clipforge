namespace ClipForge.Core.Library;

public enum SessionStatus { Recording, Completed, Interrupted }

public sealed record SessionRecord(
    string Id,
    string FilePath,
    string Game,
    DateTime StartedUtc,
    DateTime? EndedUtc,
    SessionStatus Status);

/// <summary>A moment marked during a session recording.</summary>
/// <param name="OffsetSeconds">Position in the recording file (time since recording start).</param>
/// <param name="WallClockUtc">Real time the hotkey was pressed.</param>
public sealed record BookmarkRecord(
    string Id,
    string SessionId,
    double OffsetSeconds,
    DateTime WallClockUtc,
    string Label,
    string Note)
{
    /// <summary>
    /// Computes a bookmark's offset from wall-clock times. Clamped at 0 because
    /// the hotkey can arrive a few ms before the engine reports recording start.
    /// </summary>
    public static double OffsetFor(DateTime recordingStartedUtc, DateTime pressedUtc) =>
        Math.Max(0, (pressedUtc - recordingStartedUtc).TotalSeconds);

    /// <summary>Clip window around a bookmark: mostly before it (the action leading up).</summary>
    public (double Start, double End) ClipWindow(double before = 20, double after = 10, double? recordingLength = null)
    {
        var start = Math.Max(0, OffsetSeconds - before);
        var end = OffsetSeconds + after;
        if (recordingLength is { } length)
            end = Math.Min(end, length);
        return (start, Math.Max(start, end));
    }
}
