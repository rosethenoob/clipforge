namespace ClipForge.Core.Engine;

/// <summary>
/// Notices when an enabled audio source has been silent for a while, so the
/// user learns about a wrong device BEFORE they save a clip with no sound.
/// </summary>
/// <remarks>
/// Fed once per second with the engine's peak levels. A source counts as
/// silent below <see cref="ThresholdDb"/>; −45 dBFS sits above the noise an
/// idle output device produces (about −55, as measured on a silent HDMI
/// endpoint) and far below any real game sound or speech.
/// Quiet stretches in a game are normal, so the warning needs a full minute
/// of silence and clears on the first real sound.
/// </remarks>
public sealed class SilenceMonitor
{
    public const double ThresholdDb = -45;
    public static readonly TimeSpan WarnAfter = TimeSpan.FromSeconds(60);

    private DateTime? _gameSilentSince;
    private DateTime? _micSilentSince;

    public bool GameSilent { get; private set; }
    public bool MicSilent { get; private set; }

    /// <summary>Updates the state; returns true when <see cref="GameSilent"/> or <see cref="MicSilent"/> changed.</summary>
    public bool Update(AudioLevels levels, bool gameEnabled, bool micEnabled, DateTime nowUtc)
    {
        var before = (GameSilent, MicSilent);
        GameSilent = Track(ref _gameSilentSince, gameEnabled, levels.GameDb, nowUtc);
        MicSilent = Track(ref _micSilentSince, micEnabled, levels.MicDb, nowUtc);
        return before != (GameSilent, MicSilent);
    }

    public void Reset()
    {
        _gameSilentSince = _micSilentSince = null;
        GameSilent = MicSilent = false;
    }

    private static bool Track(ref DateTime? silentSince, bool enabled, double peakDb, DateTime nowUtc)
    {
        if (!enabled || peakDb >= ThresholdDb)
        {
            silentSince = null;
            return false;
        }
        silentSince ??= nowUtc;
        return nowUtc - silentSince.Value >= WarnAfter;
    }
}
