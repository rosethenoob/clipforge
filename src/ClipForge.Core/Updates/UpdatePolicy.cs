using ClipForge.Core.Settings;

namespace ClipForge.Core.Updates;

public enum UpdateStage
{
    /// <summary>This is the newest version, as far as ClipForge knows.</summary>
    None,
    Available,
    Downloading,
    /// <summary>Downloaded and checked. It installs at the next start.</summary>
    Ready,
    /// <summary>The newer version is on the PC already, and only a restart is missing.</summary>
    RestartOnly,
    /// <summary>The download or the installation didn't work.</summary>
    Failed,
}

/// <summary>Every decision about updates, without files, windows or a network, so each can be tested.</summary>
public static class UpdatePolicy
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromDays(1);
    /// <summary>After a check or download that didn't get through, usually because the PC is offline.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    public static bool IsCheckDue(UpdateMode mode, DateTime? lastCheckUtc, DateTime? lastFailureUtc, DateTime nowUtc)
    {
        if (mode == UpdateMode.Off)
            return false;
        return HasPassed(lastCheckUtc, CheckEvery, nowUtc) && HasPassed(lastFailureUtc, RetryAfter, nowUtc);
    }

    /// <summary>A time in the future means the clock was set back. Waiting for it could take years.</summary>
    private static bool HasPassed(DateTime? sinceUtc, TimeSpan wait, DateTime nowUtc) =>
        sinceUtc is not { } since || since > nowUtc || nowUtc - since >= wait;

    public static bool MayDownloadByItself(UpdateMode mode, UpdateStage stage, bool isBusy, DateTime? lastFailureUtc, DateTime nowUtc) =>
        mode == UpdateMode.Automatic && stage == UpdateStage.Available && !isBusy && HasPassed(lastFailureUtc, RetryAfter, nowUtc);

    /// <summary>
    /// Whether the downloaded update may be installed. One that ClipForge downloaded by itself needs the automatic
    /// setting to still be on: turning that off has to mean nothing installs by itself anymore.
    /// </summary>
    public static bool MayInstall(UpdateMode mode, UpdateState state, Version update) =>
        state.ReadyVersion == update.ToString(3) && !HasFailed(state, update) && (state.AskedFor || mode == UpdateMode.Automatic);

    /// <summary>The installation of exactly this version was started before, and ClipForge is still older.</summary>
    public static bool HasFailed(UpdateState state, Version update) => state.AttemptedVersion == update.ToString(3);

    /// <summary>
    /// Whether the bar at the top shows. With automatic updates it only appears when there's something to do, and with
    /// checks turned off only for an update the user started.
    /// </summary>
    /// <param name="canInstall">ClipForge can install it. If not, the user has to, also with automatic updates.</param>
    /// <param name="closedVersion">The version it was closed for since ClipForge started, or null.</param>
    public static bool ShowBanner(UpdateSettings settings, UpdateStage stage, bool canInstall, Version? update, Version? closedVersion)
    {
        if (!settings.ShowBanner || stage == UpdateStage.None || update is null || update.Equals(closedVersion))
            return false;
        return stage switch
        {
            UpdateStage.Available => settings.Mode == UpdateMode.Notify || (settings.Mode == UpdateMode.Automatic && !canInstall),
            UpdateStage.Downloading => settings.Mode != UpdateMode.Automatic,
            _ => true,
        };
    }
}
