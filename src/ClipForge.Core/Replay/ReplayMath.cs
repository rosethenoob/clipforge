using ClipForge.Core.Settings;

namespace ClipForge.Core.Replay;

/// <summary>
/// Pure calculations behind the replay buffer: how much history to keep in
/// RAM, how much memory that costs, and where to cut a clip out of a dump.
/// </summary>
/// <remarks>
/// MODEL: the engine's buffer always holds the last N seconds where
/// N = max(clip length, second clip length if its shortcut is set, extension window). A save dumps all N seconds; the UI
/// keeps the last part of it as the clip, and keeps the full dump for a
/// while so the clip can be "extended" backwards without re-encoding.
/// </remarks>
public static class ReplayMath
{
    /// <summary>Container + muxing overhead on top of raw bitrates.</summary>
    private const double OverheadFactor = 1.10;

    /// <summary>Audio tracks with no extra app tracks (see engine capture_graph.hpp).</summary>
    public const int DefaultAudioTrackCount = 4;

    /// <summary>Tracks the engine records: mix, game, mic, then one per app (at least one, keeping the 4-track layout).</summary>
    public static int AudioTrackCount(AudioSettings audio) =>
        3 + Math.Max(1, Math.Min(audio.ApplicationWindowSpecs.Count, AudioSettings.MaxApplications));

    /// <param name="usesSecondClip">The second save shortcut is set. Without it, its length mustn't cost any memory.</param>
    public static int BufferSeconds(ReplaySettings replay, bool usesSecondClip = false) =>
        Math.Max(Math.Max(replay.ClipSeconds, replay.ExtensionWindowSeconds), usesSecondClip ? replay.SecondClipSeconds : 0);

    public static int BufferSeconds(AppSettings settings) => BufferSeconds(settings.Replay, UsesSecondClip(settings.Hotkeys));

    public static bool UsesSecondClip(HotkeySettings hotkeys) => !string.IsNullOrWhiteSpace(hotkeys.SaveReplaySecond);

    /// <summary>
    /// Seconds "extend" adds: enough to reach back over the whole extension window, whatever length was saved.
    /// Never less than 15, so it does something even when the clip already fills the window.
    /// </summary>
    public static double ExtensionSeconds(double savedClipSeconds, int extensionWindowSeconds) =>
        Math.Max(15, extensionWindowSeconds - savedClipSeconds);

    /// <summary>
    /// Estimated RAM for <paramref name="seconds"/> of encoded history. For
    /// constant-quality (CQP) we can't know the bitrate up front, so assume the
    /// configured bitrate as a typical upper bound.
    /// </summary>
    public static double EstimateMegabytes(int seconds, EncoderSettings encoder, int audioTracks = DefaultAudioTrackCount)
    {
        var totalKbps = encoder.BitrateKbps + encoder.AudioBitrateKbps * audioTracks;
        return seconds * totalKbps / 8.0 / 1024.0 * OverheadFactor;
    }

    /// <summary>
    /// Buffer length the memory cap actually allows. If the cap is smaller than
    /// the configured history, OBS drops old packets early — the UI must warn
    /// that long clips/extensions will come out shorter.
    /// </summary>
    public static int AchievableBufferSeconds(ReplaySettings replay, EncoderSettings encoder, bool usesSecondClip = false)
    {
        var wanted = BufferSeconds(replay, usesSecondClip);
        var perSecond = EstimateMegabytes(1, encoder);
        if (perSecond <= 0)
            return wanted;
        return (int)Math.Min(wanted, Math.Floor(replay.MaxBufferMegabytes / perSecond));
    }

    /// <summary>
    /// Start offset (seconds into the dump) for keeping the last
    /// <paramref name="requestedSeconds"/>. Returns 0 when the dump is shorter
    /// than requested — we save everything we have and report the shortfall
    /// instead of pretending.
    /// </summary>
    public static double TrimStart(double dumpDurationSeconds, double requestedSeconds)
    {
        if (dumpDurationSeconds <= 0 || requestedSeconds <= 0)
            return 0;
        return Math.Max(0, dumpDurationSeconds - requestedSeconds);
    }

    public static ExtensionPlan PlanExtension(double dumpDurationSeconds, double originalClipSeconds, double extraSeconds)
    {
        var wanted = originalClipSeconds + extraSeconds;
        var available = Math.Max(0, dumpDurationSeconds);
        var granted = Math.Min(wanted, available);
        return new ExtensionPlan(
            StartOffsetSeconds: TrimStart(available, granted),
            DurationSeconds: granted,
            IsShorterThanRequested: granted + 0.5 < wanted);
    }
}

public sealed record ExtensionPlan(double StartOffsetSeconds, double DurationSeconds, bool IsShorterThanRequested);
