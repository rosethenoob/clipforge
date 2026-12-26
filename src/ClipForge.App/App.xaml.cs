using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ClipForge.App.Services;
using ClipForge.App.Themes;
using ClipForge.App.ViewModels;
using ClipForge.Core.Engine;
using ClipForge.Core.Library;

namespace ClipForge.App;

/// <summary>
/// Startup/shutdown orchestration.
/// </summary>
/// <remarks>
/// ORDER MATTERS:
///  1. single-instance guard (two instances would fight over hotkeys, the
///     GPU capture hook and the database);
///  2. services + database (fast, synchronous);
///  3. window shown immediately, engine started in the background so the UI
///     never waits on GPU/driver initialisation;
///  4. at the same time, crash recovery of interrupted saves/sessions and the
///     Library scan, which can take minutes and mustn't hold up replay. Only
///     what's older than this start counts as interrupted;
///  5. dump-cache pruning, once recovery is done with the dumps.
/// Shutdown stops any session recording cleanly first, then the engine
/// (which finalises outputs), then disposes hotkeys and the tray icon.
/// </remarks>
public partial class App : Application
{
    private SingleInstance? _singleInstance;
    private AppServices? _services;
    private ClipActions? _actions;
    private TrayIcon? _tray;
    private OverlayWindow? _overlay;
    private MainWindow? _window;
    private DispatcherTimer? _maintenance;
    private ProfileSwitcher? _profiles;
    private SessionAutoRecorder? _autoRecorder;
    private MainViewModel? _mainViewModel;
    private bool _exiting;
    private Task _exit = Task.CompletedTask;
    private bool _askingToQuit;
    /// <summary>What starts after everything is closed, if ClipForge quits to install an update.</summary>
    private Action? _afterExit;
    private readonly DateTime _startedUtc = DateTime.UtcNow;

    /// <summary>Services for the few views that need them directly (null before startup finishes).</summary>
    public AppServices? Services => _services;
    public ClipActions? Actions => _actions;

    private bool ApplyTheme() => ThemeManager.Apply(_services!.GlobalSettings.General.SimpleLayout, _services.GlobalSettings.Appearance.Current);

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (AdministratorSetup.RunHelper(e.Args) is { } helperResult)
        {
            Shutdown(helperResult);
            return;
        }
        if (UpdateInstaller.IsHelper(e.Args))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown; // its window closes before it's done
            await UpdateInstaller.RunHelperAsync(e.Args);
            Shutdown();
            return;
        }
        if (AdministratorSetup.IsUninstalling(e.Args))
        {
            await AdministratorSetup.CleanUpForUninstallAsync();
            Shutdown();
            return;
        }
        // Before any window exists, dialogs included. The saved choice follows once settings can be read.
        ThemeManager.Apply(simple: false, Core.Appearance.Themes.Dark);
#if UI_CHECKS
        // The pictures of a UI check run are looked at by others, so the PC's own screen must never be in them.
        EngineCommands.UseTestPicture = UiSnapshots.ParseDirectory(e.Args) is not null;
#endif
        var startHidden = e.Args.Contains(StartupRegistration.HiddenSwitch, StringComparer.OrdinalIgnoreCase);
        AdministratorSetup.WaitForPrevious(e.Args);
        // Before administrator mode: that may go on with another copy, and this is the one that gets updated.
#if DEBUG
        // A build being tried out has to be the one that runs. Administrator mode would silently go on with the copy in
        // Program Files, which is an older version.
        const bool isTestBuild = true;
#else
        const bool isTestBuild = false;
#endif
        if (UpdateInstaller.IsInTheWay(e.Args) || (!isTestBuild && !EngineCommands.UseTestPicture && UpdateInstaller.InstallWaiting(startHidden)))
        {
            Shutdown();
            return;
        }
        var administratorProblem = "";
        if (!isTestBuild && !EngineCommands.UseTestPicture && AdministratorSetup.HandOver(startHidden, out administratorProblem))
        {
            Shutdown();
            return;
        }
        _singleInstance = SingleInstance.TryStart();
        if (_singleInstance is null)
        {
            // Started hidden means nobody is waiting for a window.
            if (!startHidden && !SingleInstance.AskRunningCopyToShow())
                Dialogs.Tell("ClipForge is already running", "Look for its icon in the notification area.");
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log("Unobserved task exception: " + args.Exception);
            args.SetObserved();
        };

        try
        {
            _services = new AppServices();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            // Windows' own message box, here and in OnUnhandledException: it still works if our styles are what failed.
            MessageBox.Show($"ClipForge couldn't open its data folder.\n\n{ex.Message}", "ClipForge", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }

        ApplyTheme();

        _actions = new ClipActions(_services);
        _services.ApplyHotkeys();
        _services.Hotkeys.Pressed += OnHotkey;
        _services.Controller.SavePressed += () => Formatting.OnUi(() => OnHotkey(HotkeyAction.SaveReplay));
        _services.Engine.EventReceived += engineEvent =>
        {
            if (engineEvent.Name == "captureHook")
                _actions.OnCaptureHook(engineEvent.Payload);
        };

        _overlay = new OverlayWindow();
        _overlay.ApplySettings(_services.Settings.Overlay);
        _services.OverlayPreviewChanged += preview => _overlay.ApplySettings(preview ?? _services.Settings.Overlay);
        _actions.Feedback += feedback => Formatting.OnUi(() =>
            _overlay.ShowToast(feedback.Message, feedback.Kind, TimeSpan.FromSeconds(_services.Settings.Overlay.ToastSeconds)));
        _profiles = new ProfileSwitcher(_services, () => _actions.IsSaving || _actions.IsRecording);
        _profiles.Switched += message =>
            _overlay.ShowToast(message, ToastKind.Info, TimeSpan.FromSeconds(_services.Settings.Overlay.ToastSeconds));
        _autoRecorder = new SessionAutoRecorder(_services, _actions);
        _services.CaptureWatcher = new CaptureWatcher(_services);
        _services.CaptureWatcher.NoticeChanged += notice =>
        {
            if (notice is not null)
                _overlay.ShowToast(notice.Message, ToastKind.Warning, TimeSpan.FromSeconds(Math.Max(8, _services.Settings.Overlay.ToastSeconds)));
        };
        _services.Engine.StateChanged += () => Formatting.OnUi(() =>
        {
            _actions.CheckRecording();
            UpdateIndicators();
        });
        _services.Engine.ReplayInterrupted += resumed => _ = _actions.ReportReplayInterruptedAsync(resumed);
        _services.Engine.GpuReset += () => Formatting.OnUi(_actions.ReportGpuReset);
        _services.Engine.StatsReceived += _ => Formatting.OnUi(UpdateIndicators);
        _services.SettingsChanged += () =>
        {
            if (ApplyTheme())
            {
                _overlay.ApplyPalette();
                _window?.RebuildShell();
            }
            _overlay.ApplySettings(_services.Settings.Overlay);
            UpdateIndicators();
        };

        _tray = new TrayIcon();
        _tray.OpenRequested += ShowMainWindow;
        _tray.SaveRequested += () => _ = _actions.SaveClipAsync();
        _tray.ToggleReplayRequested += () => _ = _actions.ToggleReplayAsync();
        _tray.ExitRequested += () => _ = QuitAsync();

        var mainViewModel = _mainViewModel = new MainViewModel(_services, _actions);
        mainViewModel.Settings.RestartRequested += () =>
        {
            if (AdministratorSetup.StartAgain())
                _ = QuitAsync();
            else
                Dialogs.Tell("ClipForge couldn't restart itself", "Quit it from the icon in the notification area, then open it again.");
        };
        mainViewModel.Settings.Updates.RestartRequested += () => _ = RestartToUpdateAsync();
        _window = new MainWindow(mainViewModel);
        _window.Closing += (_, args) =>
        {
            if (_exiting || !_services.Settings.General.MinimizeToTray)
            {
                if (!_exiting)
                {
                    args.Cancel = true;
                    _ = QuitAsync();
                }
                return;
            }
            // Closing the window keeps capture running in the tray: closing
            // mid-game shouldn't silently stop instant replay.
            args.Cancel = true;
            _window.Hide();
            if (_services.GlobalSettings.General.TrayNoticeShown)
                return; // once is enough to know where it went
            _tray.ShowBalloon("ClipForge is still running", $"Instant replay keeps going. Press {_services.Settings.Hotkeys.SaveReplay} to save a clip.");
            MarkTrayNoticeShown();
        };
        StartupRegistration.RepairPath();
        // Setup needs the window, so a fresh install opens it whatever the switch says.
        if (!startHidden || _services.NeedsFirstRun)
            _window.Show();
        _singleInstance.OnShowRequested(() => Formatting.OnUi(ShowMainWindow));
        if (administratorProblem.Length > 0)
            _overlay.ShowToast(administratorProblem, ToastKind.Info, TimeSpan.FromSeconds(8));
        else if (_services.Updates.JustUpdatedTo is { } version && !startHidden)
            _overlay.ShowToast($"ClipForge was updated to {version}. What's new in the menu has the changes.", ToastKind.Success, TimeSpan.FromSeconds(_services.Settings.Overlay.ToastSeconds));

        var capture = StartEngineAsync();
        var recovery = RecoverAsync();
        await capture;
        // Fresh install: open setup once the engine is up, so its device and
        // encoder lists are real.
        if (_services!.NeedsFirstRun)
            mainViewModel.CurrentPage = Page.Setup;
        await recovery;

#if UI_CHECKS
        if (UiSnapshots.ParseDirectory(e.Args) is { } snapshotDirectory)
        {
            // Test mode: give the engine a moment so Home shows live status, render every page, quit.
            await Task.Delay(TimeSpan.FromSeconds(8));
            await UiSnapshots.CaptureAsync(_window, mainViewModel, snapshotDirectory);
            await ExitAsync();
            return;
        }
#endif

        _maintenance = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _maintenance.Tick += (_, _) => RunMaintenance();
        _maintenance.Start();
        // Not while the first clip length is still filling up: starting capture is what matters right after a start.
        await Task.Delay(TimeSpan.FromSeconds(30));
        if (!_exiting)
            await _services.Updates.TickAsync();
    }

    private void MarkTrayNoticeShown()
    {
        try
        {
            _services!.MarkTrayNoticeShown();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log("Couldn't save the settings: " + ex.Message);
        }
    }

    private async Task StartEngineAsync()
    {
        try
        {
            await _services!.Engine.StartAsync(_services.Settings, _services.Settings.Replay.StartReplayOnLaunch);
        }
        catch (Exception ex) when (ex is EngineCommandException or TimeoutException or FileNotFoundException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            // State is Faulted; Home shows the message and a Restart button.
            Log("Engine start failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Resolves what a previous crash left behind: half-finished saves and
    /// session recordings that never got their "stopped" event.
    /// </summary>
    /// <remarks>Runs while capture already works, so each step only touches what an earlier run left behind.</remarks>
    private async Task RecoverAsync()
    {
        var services = _services!;
        await TryRecoverAsync(async () =>
        {
            if (services.Pipeline is not null && await Task.Run(() => services.Pipeline.RecoverInterrupted(services.LibraryRoot, _startedUtc)) > 0)
                services.NotifyLibraryChanged();
        });
        await TryRecoverAsync(async () =>
        {
            foreach (var session in services.Sessions.Unfinished().Where(s => s.StartedUtc < _startedUtc))
            {
                services.Sessions.Finish(session.Id, File.Exists(session.FilePath) ? File.GetLastWriteTimeUtc(session.FilePath) : DateTime.UtcNow,
                    SessionStatus.Interrupted);
                if (!await services.Recorder.AddToLibraryAsync(session.Id, session.FilePath, ClipStatus.Recovered))
                    continue;
                services.NotifyLibraryChanged();
                services.Clips.LogActivity("recovery", $"Recovered a session recording that was interrupted: {session.FilePath}");
            }
        });
        await TryRecoverAsync(async () =>
        {
            if (!services.LibraryNeedsScan || services.Media is null)
                return;
            await Task.Run(() => services.Library.ScanAsync(services.LibraryRoot));
            if (services.DatabaseWasRebuilt)
                services.Clips.LogActivity("recovery", services.Database.RestoredFromUtc is { } backup
                    ? $"The library database was damaged, so ClipForge went back to its copy from {backup.ToLocalTime():g} and looked through your clip folders for newer clips."
                    : "The library database was damaged, so it was rebuilt from your clip folders.");
            services.NotifyLibraryChanged();
        });
    }

    /// <summary>One step failing mustn't keep the next one from running, whatever the reason.</summary>
    private async Task TryRecoverAsync(Func<Task> step)
    {
        try
        {
            await step();
        }
        catch (Exception ex)
        {
            Log("Recovery failed: " + ex);
        }
    }

    private void RunMaintenance()
    {
        var services = _services!;
        var keep = TimeSpan.FromMinutes(Math.Max(1, services.Settings.Replay.KeepDumpMinutes));
        _ = Task.Run(() => ClipSavePipeline.PruneDumpCache(services.Paths.ReplayCacheDirectory, keep, DateTime.UtcNow));
        _ = Task.Run(BackUpLibrary);
        _ = StorageGuard.RunAsync(services, _actions!);
        _ = services.Updates.TickAsync();
    }

    private void BackUpLibrary()
    {
        try
        {
            if (!_services!.Database.BackUpIfDue(TimeSpan.FromDays(1), DateTime.UtcNow))
                Log("The library database is damaged. ClipForge goes back to the last good copy at the next start.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log("Couldn't back up the library database: " + ex.Message);
        }
    }

    private void OnHotkey(HotkeyAction action)
    {
        var actions = _actions!;
        switch (action)
        {
            case HotkeyAction.SaveReplay: _ = actions.SaveClipAsync(); break;
            case HotkeyAction.SaveReplaySecond: _ = actions.SaveSecondClipAsync(); break;
            case HotkeyAction.ToggleReplay: _ = actions.ToggleReplayAsync(); break;
            case HotkeyAction.ExtendReplay: _ = actions.ExtendLastClipAsync(); break;
            case HotkeyAction.Screenshot: _ = actions.TakeScreenshotAsync(); break;
            case HotkeyAction.Bookmark: actions.AddBookmark(); break;
            case HotkeyAction.ToggleRecording: _ = actions.ToggleRecordingAsync(); break;
            case HotkeyAction.ToggleMic: _ = actions.ToggleMicAsync(); break;
            case HotkeyAction.ShareLastClip: _ = actions.ShareLastClipAsync(); break;
            case HotkeyAction.ToggleOverlay:
                // In-use change: a profile that sets the overlay keeps the toggle to itself.
                _ = _services!.ChangeSettingsInUseAsync(s => s with { Overlay = s.Overlay with { Enabled = !s.Overlay.Enabled } });
                break;
        }
    }

    private void UpdateIndicators()
    {
        var services = _services!;
        var engine = services.Engine;
        var stats = engine.LastStats;
        var settings = services.Settings;
        var overlay = settings.Overlay;
        var mic = settings.Audio.Microphone;
        var micText = !mic.Enabled ? "mic off" : engine.MicMuted ? "mic muted" : "mic on";
        var parts = new System.Collections.Generic.List<string>
        {
            engine.State switch
            {
                EngineState.Faulted => "Capture stopped",
                EngineState.Starting => "Starting…",
                _ when _actions!.IsRecording => "Recording",
                _ when engine.ReplayActive => $"Replay {HomeViewModel.LengthLabel(settings.Replay.ClipSeconds)}",
                _ => "Replay off",
            },
        };
        if (overlay.ShowMic)
            parts.Add(micText);
        var warnings = new System.Collections.Generic.List<string>();
        if (engine.CaptureTarget is { IsFallback: true })
            warnings.Add("recording monitor");
        if (services.Silence.GameSilent)
            // In device mode the track is everything on the desktop, so
            // "game" would be misleading.
            warnings.Add(settings.Audio.GameAudioMode != Core.Settings.GameAudioMode.Device && services.GameAudio.TargetName.Length > 0
                ? "no game sound" : "no audio");
        if (stats is { RenderTotal: > 600 } && stats.RenderLagged * 100 > stats.RenderTotal * 2)
            warnings.Add("frames dropping");
        if (overlay.ShowWarnings)
            parts.AddRange(warnings);
        if (overlay.ShowFps && stats is not null)
            parts.Add($"{stats.Fps:0} fps");

        var text = string.Join("  ·  ", parts);
        // With the status line off, problems still show: a silent clip is
        // worth a small interruption.
        var overlayText = overlay.ShowStatus ? text
            : overlay.ShowWarnings && warnings.Count > 0 ? string.Join("  ·  ", warnings) : "";
        _overlay?.SetStatus(overlayText, engine.ReplayActive || _actions!.IsRecording);
        _tray?.SetReplayState(engine.ReplayActive, "ClipForge: " + text);
    }

    private void ShowMainWindow()
    {
        if (_window is null || _exiting)
            return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    /// <summary>Quitting by hand: asks about unsaved changes first. Windows shutting down doesn't wait for that.</summary>
    private async Task QuitAsync()
    {
        if (_askingToQuit)
            return;
        _askingToQuit = true;
        try
        {
            if (_mainViewModel is not null && !await _mainViewModel.MayQuitAsync())
            {
                ShowMainWindow();
                return;
            }
        }
        finally
        {
            _askingToQuit = false;
        }
        await ExitAsync();
    }

    private async Task RestartToUpdateAsync()
    {
        if (_actions!.IsRecording && !Dialogs.Confirm("Stop recording and restart?", "ClipForge saves the session recording first, then closes, updates and opens again.",
                "Stop and restart", cancel: "Keep recording"))
            return;
        var updates = _services!.Updates;
        _afterExit = () =>
        {
            // Without an update to install, it's only a restart: the newer copy is there already, or the download was lost.
            if (updates.Stage != Core.Updates.UpdateStage.Ready || !updates.Install())
                AdministratorSetup.StartAgain();
        };
        await QuitAsync();
        if (!_exiting)
            _afterExit = null; // stayed open after all; quitting later is only quitting
    }

    /// <summary>Closes everything in order. Later calls get the exit that's already running.</summary>
    private Task ExitAsync()
    {
        if (!_exiting)
        {
            _exiting = true; // before the first await: closing the window looks at it
            _exit = ShutDownAsync();
        }
        return _exit;
    }

    private async Task ShutDownAsync()
    {
        _maintenance?.Stop();
        _profiles?.Dispose();
        _autoRecorder?.Dispose();
        _services?.CaptureWatcher?.Dispose();
        try
        {
            if (_mainViewModel is not null)
                await _mainViewModel.Editor.ShutDownAsync();
            if (_services is not null)
                await _services.Playable.StopConversionsAsync();
            if (_actions is not null)
            {
                _services?.SuspendHotkeys(); // no new saves while the last ones finish
                await _actions.FinishSavesAsync();
                await _actions.StopRecordingIfActiveAsync();
            }
            if (_services is not null)
                await _services.DisposeAsync();
        }
        finally
        {
            _tray?.Dispose();
            _overlay?.Close();
            _window?.Close();
            _singleInstance?.Dispose();
            StartAfterExit();
            Shutdown();
        }
    }

    private void StartAfterExit()
    {
        try
        {
            _afterExit?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log("The update didn't start: " + ex);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        var exit = ExitAsync();
        if (exit.IsCompleted)
            return;
        // Windows ends the process soon after this returns, so wait here for clips, a recording and the open edit.
        // The nested loop keeps the UI thread working, which those need. Every step has its own time limit, and
        // Windows lets the user shut down anyway.
        if (_window is not null)
            NativeMethods.ShutdownBlockReasonCreate(new System.Windows.Interop.WindowInteropHelper(_window).Handle, "Saving your clips and recordings");
        var wait = new DispatcherFrame();
        _ = exit.ContinueWith(_ => wait.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(wait);
    }

    // Set while the message box is open. The box runs its own message loop, so a page that fails while laying out fails
    // again inside it, and without this every failure would open another box until the stack ran out.
    private bool _reportingException;

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log("Unhandled UI exception: " + e.Exception);
        e.Handled = true;
        if (_reportingException)
            return;
        _reportingException = true;
        try
        {
            MessageBox.Show($"Something went wrong, but ClipForge kept running.\n\n{e.Exception.Message}\n\nDetails were written to the log in Diagnostics.",
                "ClipForge", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _reportingException = false;
        }
    }

    private void Log(string message) =>
        AppServices.Log(_services?.Paths.LogDirectory ?? Path.Combine(Path.GetTempPath(), "ClipForge"), message);
}
