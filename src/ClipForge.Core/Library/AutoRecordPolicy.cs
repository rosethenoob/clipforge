namespace ClipForge.Core.Library;

public enum AutoRecordAction
{
    None,
    Start,
    Stop,
    /// <summary>It would start, but the drive is too full. Returned once per game.</summary>
    SkippedForSpace,
}

/// <summary>What <see cref="AutoRecordPolicy"/> looks at each time.</summary>
/// <param name="Game">Executable the capture hook is attached to, or null. Never the monitor fallback.</param>
/// <param name="IsRecording">A session recording is running, whoever started it.</param>
/// <param name="ProfileSettled">No profile switch is pending. A running recording would hold back a switch that restarts capture.</param>
public sealed record AutoRecordState(DateTime NowUtc, bool Enabled, string? Game, bool IsRecording, bool ProfileSettled, bool HasSpace);

/// <summary>
/// Decides when "record a session automatically" starts and stops a recording. It has no timer and calls nothing,
/// so every rule can be tested; SessionAutoRecorder in the app feeds it and acts on the answer.
/// </summary>
/// <remarks>
/// It only stops recordings it started, and the user's choice sticks: once someone else stopped a recording of a
/// game, or the user was already recording it, that game is left alone until it closes.
/// </remarks>
public sealed class AutoRecordPolicy
{
    /// <summary>Wait after a game appears, so launchers and splash screens don't get a recording and its profile can switch first.</summary>
    public static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(6);
    /// <summary>Wait after it's gone: some games restart themselves when a graphics setting changes.</summary>
    public static readonly TimeSpan StopDelay = TimeSpan.FromSeconds(10);

    private string? _recordedGame;
    private string? _leftAlone;
    private (string Game, DateTime SinceUtc)? _seen;
    private DateTime? _goneSinceUtc;

    /// <param name="isRunning">Whether an executable still runs.</param>
    public AutoRecordAction Next(AutoRecordState state, Func<string, bool> isRunning)
    {
        if (_recordedGame is { } recorded)
            return WhileRecording(state, recorded, isRunning);

        if (_leftAlone is { } left && !Same(left, state.Game) && !isRunning(left))
            _leftAlone = null;

        if (state.Game is not { } game)
        {
            _seen = null;
            return AutoRecordAction.None;
        }
        if (_seen is not { } seen || !Same(seen.Game, game))
            _seen = seen = (game, state.NowUtc);
        if (state.IsRecording)
        {
            _leftAlone = game; // started by hand, so stopping it by hand has to stick
            return AutoRecordAction.None;
        }
        if (!state.Enabled || !state.ProfileSettled || Same(_leftAlone, game) || state.NowUtc - seen.SinceUtc < StartDelay)
            return AutoRecordAction.None;
        if (!state.HasSpace)
        {
            _leftAlone = game;
            return AutoRecordAction.SkippedForSpace;
        }
        _recordedGame = game;
        _goneSinceUtc = null;
        return AutoRecordAction.Start;
    }

    private AutoRecordAction WhileRecording(AutoRecordState state, string recorded, Func<string, bool> isRunning)
    {
        if (!state.IsRecording)
        {
            // Stopped by the user or the storage guard, or it never started.
            _leftAlone = recorded;
            _recordedGame = null;
            return AutoRecordAction.None;
        }
        if (isRunning(recorded))
        {
            _goneSinceUtc = null;
            return AutoRecordAction.None;
        }
        _goneSinceUtc ??= state.NowUtc;
        if (state.NowUtc - _goneSinceUtc < StopDelay)
            return AutoRecordAction.None;
        _recordedGame = null;
        _seen = null;
        return AutoRecordAction.Stop;
    }

    /// <summary>The capture engine restarted and cut the recording short. Nobody chose that, so the same game may be recorded again.</summary>
    public void RecordingInterrupted()
    {
        _recordedGame = null;
        _seen = null;
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
