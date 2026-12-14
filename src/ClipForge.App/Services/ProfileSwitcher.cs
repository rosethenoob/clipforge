using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using ClipForge.Core.Engine;
using ClipForge.Core.Settings;

namespace ClipForge.App.Services;

/// <summary>
/// Picks the game profile automatically from the game being played
/// (<see cref="GeneralSettings.AutomaticProfile"/> mode only).
/// </summary>
/// <remarks>
/// WHICH GAME: the executable the capture hook attached to wins; failing
/// that, a foreground window that fills the monitor and isn't a known
/// non-game. Same local-only signals as <see cref="GameAudioTracker"/>.
///
/// WHEN TO SWITCH, and why it's conservative: a switch that changes the
/// resolution, frame rate, encoder, buffer length or number of audio tracks
/// restarts the capture pipeline, which empties the replay buffer. So:
///  - the hook seeing a game switches to its profile, or to the defaults if
///    it has none (a new game is being played; the buffer holds the old one);
///  - a large foreground window only ever switches TO a matching profile,
///    never away from one: alt-tabbing to a maximised app mustn't throw away
///    the game's last minutes;
///  - when every executable of the active profile has exited, the defaults
///    come back: at once if that doesn't restart capture, otherwise after
///    <see cref="GeneralSettings.ProfileExitGraceSeconds"/>, so a clip of the final moments (or of a
///    crash) can still be saved first. The game coming back cancels it;
///  - a switch that would restart capture waits while a clip is being saved
///    or a session is being recorded, and is retried on the next tick;
///  - a switch the engine refuses isn't retried until the game or the settings
///    change. Each try empties the buffer, and this runs every 2 seconds.
/// Runs on a 2-second dispatcher timer, like GameAudioTracker.
/// </remarks>
public sealed class ProfileSwitcher : IDisposable
{
    private readonly AppServices _services;
    private readonly Func<bool> _isSaving;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _busy;
    private bool _waitingNoted;
    private (string? ProfileId, string Reason)? _refused;
    private const string DesktopReason = "the desktop";

    private DateTime? _gameGoneSinceUtc;

    /// <summary>Raised on the UI thread after a switch (or when one is coming), with a message for the overlay.</summary>
    public event Action<string>? Switched;

    public ProfileSwitcher(AppServices services, Func<bool> isSaving)
    {
        _services = services;
        _isSaving = isSaving;
        _timer.Tick += (_, _) => _ = TickAsync();
        _timer.Start();
        services.SettingsChanged += ForgetRefusal;
    }

    private void ForgetRefusal() => _refused = null;

    private async System.Threading.Tasks.Task TickAsync()
    {
        if (_busy || _services.Engine.State != EngineState.Ready ||
            _services.GlobalSettings.General.ProfileChoice != GeneralSettings.AutomaticProfile)
            return;
        var (profile, reason) = Choose();
        _busy = true;
        try
        {
            if (reason is null)
                return; // nothing new to act on
            if (profile?.Id == _services.ActiveProfile?.Id || _refused == (profile?.Id, reason))
                return;
            if (_services.ProfileSwitchRestartsCapture(profile) && (_isSaving() || _services.Engine.RecordingActive || _services.Replay?.Pending > 0))
            {
                if (!_waitingNoted)
                    _services.Clips.LogActivity("profile", $"Waiting to switch to {Describe(profile)} until the save or recording finishes.");
                _waitingNoted = true;
                return;
            }
            _waitingNoted = false;
            var restarts = _services.ProfileSwitchRestartsCapture(profile) && _services.Engine.ReplayActive;
            await _services.ActivateProfileAsync(profile, reason);
            _services.Clips.LogActivity("profile", $"Switched to {Describe(profile)} for {reason}.");
            Switched?.Invoke(profile is null
                ? reason == DesktopReason ? "Back to your default settings" : $"Using your default settings for {reason}"
                : restarts ? $"Using the {profile.Name} profile. Replay restarted with its settings." : $"Using the {profile.Name} profile");
        }
        catch (EngineCommandException ex)
        {
            _refused = (profile?.Id, reason!);
            _services.Clips.LogActivity("profile", $"Couldn't switch to {Describe(profile)} for {reason}: {ex.Message}");
            Switched?.Invoke($"Couldn't switch to {Describe(profile)}, so your previous settings are still in use. {ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>The profile to use and the game that picked it; Reason null = keep what's active.</summary>
    private (GameProfile? Profile, string? Reason) Choose()
    {
        // The hook's target can lag behind a game that just closed, so only
        // trust it while that executable is still running.
        var hook = _services.Engine.CaptureTarget;
        if (hook is { Kind: "game", Executable.Length: > 0 } && IsRunning(hook.Executable))
            return (ProfileResolver.Match(_services.Profiles, hook.Executable), GameDetector.NameFromExecutable(hook.Executable));

        var foreground = GameDetector.DetectForeground();
        if (foreground is { IsLarge: true } && !GameDetector.IsKnownNonGame(foreground.Executable) &&
            ProfileResolver.Match(_services.Profiles, foreground.Executable) is { } match)
            return (match, foreground.Name);

        // A profile picked by hand earlier, then automatic mode turned back
        // on with no game running: go back to the defaults.
        if (_services.ActiveProfile is not null && _services.ActiveProfileReason.Length == 0)
            return (null, DesktopReason);

        // Refused before: without this, the countdown and its message would start over again and again.
        if (_refused == (null, DesktopReason))
            return (null, null);

        // The active profile's game closed: back to the defaults, after the
        // grace period if that restarts capture (see remarks).
        if (_services.ActiveProfile is { } active)
        {
            if (active.Executables.Any(IsRunning))
            {
                _gameGoneSinceUtc = null;
                return (null, null);
            }
            var now = DateTime.UtcNow;
            var grace = TimeSpan.FromSeconds(_services.GlobalSettings.General.ProfileExitGraceSeconds);
            var restarts = _services.ProfileSwitchRestartsCapture(null);
            if (_gameGoneSinceUtc is null && restarts && grace > TimeSpan.Zero)
                Switched?.Invoke($"{_services.ActiveProfileReason} closed. Back to your default settings in {GraceLabel((int)grace.TotalSeconds)}, so you can still save its last moments.");
            _gameGoneSinceUtc ??= now;
            if (!restarts || now - _gameGoneSinceUtc.Value >= grace)
            {
                _gameGoneSinceUtc = null;
                return (null, DesktopReason);
            }
        }
        return (null, null);
    }

    /// <summary>True while a process with this executable name runs (any session the user can see).</summary>
    internal static bool IsRunning(string executable)
    {
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ProfileResolver.NormalizeExecutable(executable)));
        foreach (var process in processes)
            process.Dispose();
        return processes.Length > 0;
    }

    /// <summary>"30 seconds", "1 minute", "2 minutes".</summary>
    public static string GraceLabel(int seconds) => seconds switch
    {
        < 60 => $"{seconds} seconds",
        60 => "1 minute",
        _ when seconds % 60 == 0 => $"{seconds / 60} minutes",
        _ => $"{seconds} seconds",
    };

    private static string Describe(GameProfile? profile) => profile is null ? "the default settings" : $"the {profile.Name} profile";

    public void Dispose()
    {
        _timer.Stop();
        _services.SettingsChanged -= ForgetRefusal;
    }
}
