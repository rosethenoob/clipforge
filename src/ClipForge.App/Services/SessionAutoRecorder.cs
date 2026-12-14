using System;
using System.Threading.Tasks;
using System.Windows.Threading;
using ClipForge.Core.Engine;
using ClipForge.Core.Library;
using ClipForge.Core.Settings;

namespace ClipForge.App.Services;

/// <summary>
/// Records a session by itself while a game runs, if the user turned that on. The rules are in
/// <see cref="AutoRecordPolicy"/>; this class gathers what they need every two seconds and does what they say.
/// </summary>
/// <remarks>
/// Only a game the capture hook attached to counts. While ClipForge records the monitor because it found no game,
/// recording for hours unasked would put the whole desktop in the file.
/// </remarks>
public sealed class SessionAutoRecorder : IDisposable
{
    private readonly AppServices _services;
    private readonly ClipActions _actions;
    private readonly AutoRecordPolicy _policy = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _busy;

    public SessionAutoRecorder(AppServices services, ClipActions actions)
    {
        _services = services;
        _actions = actions;
        actions.RecordingInterrupted += _policy.RecordingInterrupted;
        _timer.Tick += (_, _) => _ = TickAsync();
        _timer.Start();
    }

    private async Task TickAsync()
    {
        if (_busy || _services.Engine.State != EngineState.Ready)
            return;
        _busy = true;
        try
        {
            var enabled = _services.Settings.Sessions.AutoRecord;
            var game = HookedGame();
            // Off the UI thread: asking a sleeping or unplugged drive can take seconds.
            var hasSpace = !enabled || game is null || _actions.IsRecording || await Task.Run(HasSpace);
            var state = new AutoRecordState(DateTime.UtcNow, enabled, game, _actions.IsRecording, ProfileSettled(game), hasSpace);
            switch (_policy.Next(state, ProfileSwitcher.IsRunning))
            {
                case AutoRecordAction.Start:
                    await _actions.StartRecordingAsync("Recording this session. It stops when you close the game.");
                    break;
                case AutoRecordAction.Stop:
                    await _actions.StopRecordingAsync();
                    break;
                case AutoRecordAction.SkippedForSpace:
                    _actions.Report("This session isn't being recorded: the clips drive is low on space.", ToastKind.Warning);
                    break;
            }
        }
        finally
        {
            _busy = false;
        }
    }

    private string? HookedGame() =>
        _services.Engine.CaptureTarget is { Kind: "game", IsFallback: false, Executable.Length: > 0 } target && ProfileSwitcher.IsRunning(target.Executable)
            ? target.Executable
            : null;

    private bool HasSpace() =>
        StorageGuard.FreeBytes(_services.LibraryRoot) is { } free && free > _services.Settings.Storage.MinFreeSpaceGigabytes * 1024L * 1024 * 1024;

    /// <summary>False while ProfileSwitcher still has to switch to this game's profile, or is holding the switch back.</summary>
    private bool ProfileSettled(string? game)
    {
        if (game is null || _services.GlobalSettings.General.ProfileChoice != GeneralSettings.AutomaticProfile)
            return true;
        var wanted = ProfileResolver.Match(_services.Profiles, game);
        return wanted?.Id == _services.ActiveProfile?.Id || !_services.ProfileSwitchRestartsCapture(wanted);
    }

    public void Dispose()
    {
        _timer.Stop();
        _actions.RecordingInterrupted -= _policy.RecordingInterrupted;
    }
}
