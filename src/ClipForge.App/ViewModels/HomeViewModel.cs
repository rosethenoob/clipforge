using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using ClipForge.App.Services;
using ClipForge.Core.Engine;
using ClipForge.Core.Library;
using ClipForge.Core.Replay;
using ClipForge.Core.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>Home screen: replay status, the big save button, quick length presets, recent clips.</summary>
public sealed partial class HomeViewModel : ObservableObject
{
    public static readonly int[] Presets = [15, 30, 60, 180];

    private readonly AppServices _services;
    private readonly ClipActions _actions;

    [ObservableProperty] private string _statusTitle = "Starting up…";
    [ObservableProperty] private string _statusDetail = "";
    [ObservableProperty] private bool _isReplayActive;
    [ObservableProperty] private bool _isEngineReady;
    [ObservableProperty] private bool _isFaulted;
    [ObservableProperty] private bool _isSaving;
    [ObservableProperty] private bool _isRecording;
    [ObservableProperty] private string _bufferText = "";
    [ObservableProperty] private string _gameText = "";
    [ObservableProperty] private string _micText = "";
    [ObservableProperty] private string _saveHotkey = "";
    [ObservableProperty] private string _lastFeedback = "";
    [ObservableProperty] private int _clipSeconds;
    [ObservableProperty] private string _customSeconds = "";
    [ObservableProperty] private string _warning = "";
    [ObservableProperty] private string _soundText = "";
    [ObservableProperty] private string _audioWarning = "";
    /// <summary>A capture problem from <see cref="CaptureWatcher"/>, with buttons to act on it.</summary>
    [ObservableProperty] private string _captureWarning = "";
    [ObservableProperty] private bool _isMicMuted;
    [ObservableProperty] private bool _isMicEnabled;
    [ObservableProperty] private Option? _selectedProfileOption;
    [ObservableProperty] private string _profileText = "";
    /// <summary>One or two words for the navigation, where the full title doesn't fit.</summary>
    [ObservableProperty] private string _shortStatus = "";
    /// <summary>What clips are saved as, e.g. "1080p · 60 fps".</summary>
    [ObservableProperty] private string _formatText = "";
    [ObservableProperty] private string _storageText = "";
    private bool _syncingProfiles;

    public ObservableCollection<ClipItemViewModel> RecentClips { get; } = [];
    public ObservableCollection<Option> ProfileOptions { get; } = [];

    /// <summary>Asks the shell to show a clip or screenshot in the Library.</summary>
    public event Action<string>? ShowInLibraryRequested;

    /// <summary>Asks the shell to show the Library as it is.</summary>
    public event Action? LibraryRequested;

    /// <summary>Asks the shell to show the Profiles page.</summary>
    public event Action? ProfilesRequested;

    public HomeViewModel(AppServices services, ClipActions actions)
    {
        _services = services;
        _actions = actions;
        services.Engine.StateChanged += () => Formatting.OnUi(RefreshStatus);
        services.Engine.StatsReceived += stats => Formatting.OnUi(() => OnStats(stats));
        services.SettingsChanged += () => Formatting.OnUi(RefreshSettings);
        services.LibraryChanged += () => Formatting.OnUi(RefreshRecent);
        services.GameAudio.TargetChanged += () => Formatting.OnUi(RefreshCapture);
        actions.SavingChanged += saving => Formatting.OnUi(() => IsSaving = saving);
        actions.Feedback += feedback => Formatting.OnUi(() => LastFeedback = feedback.Message);
        if (services.CaptureWatcher is { } watcher)
        {
            watcher.NoticeChanged += notice => CaptureWarning = notice?.Message ?? "";
            CaptureWarning = watcher.Notice?.Message ?? "";
        }
        RefreshSettings();
        RefreshStatus();
        RefreshRecent();
    }

    [RelayCommand]
    private Task SaveClip() => _actions.SaveClipAsync();

    [RelayCommand]
    private void OpenClip(ClipItemViewModel? item)
    {
        if (item is not null)
            ShowInLibraryRequested?.Invoke(item.Record.FilePath);
    }

    [RelayCommand]
    private void OpenLibrary() => LibraryRequested?.Invoke();

    [RelayCommand]
    private void OpenProfiles() => ProfilesRequested?.Invoke();

    partial void OnSelectedProfileOptionChanged(Option? value)
    {
        if (_syncingProfiles || value is null || value.Value == _services.GlobalSettings.General.ProfileChoice)
            return;
        _ = ChooseProfileAsync(value.Value);
    }

    private async Task ChooseProfileAsync(string choice)
    {
        try
        {
            var global = _services.GlobalSettings;
            await _services.UpdateSettingsAsync(global with { General = global.General with { ProfileChoice = choice } });
        }
        catch (EngineCommandException ex)
        {
            LastFeedback = ex.Message;
        }
    }

    private void RefreshProfiles()
    {
        _syncingProfiles = true;
        try
        {
            ProfileOptions.Clear();
            ProfileOptions.Add(new Option("Automatic (picks by game)", GeneralSettings.AutomaticProfile));
            ProfileOptions.Add(new Option("Default settings only", GeneralSettings.NoProfile));
            foreach (var profile in _services.Profiles)
                ProfileOptions.Add(new Option(profile.Name, profile.Id));
            var choice = _services.GlobalSettings.General.ProfileChoice;
            SelectedProfileOption = ProfileOptions.FirstOrDefault(o => o.Value == choice) ?? ProfileOptions[0];
        }
        finally
        {
            _syncingProfiles = false;
        }
        var active = _services.ActiveProfile;
        ProfileText = active is null
            ? _services.Profiles.Count == 0
                ? "No profiles yet. Make one if a game needs different settings."
                : "Your default settings are in use."
            : $"Using {active.Name}" + (_services.ActiveProfileReason.Length > 0 ? $" for {_services.ActiveProfileReason}" : "") +
              (active.Overrides.ClipSeconds is not null ? ". It sets its own clip length, so changing it above changes the profile." : ".");
    }

    [RelayCommand]
    private async Task RecordWholeMonitor()
    {
        try
        {
            if (_services.CaptureWatcher is { } watcher)
                await watcher.RecordWholeMonitorAsync();
        }
        catch (EngineCommandException ex)
        {
            LastFeedback = ex.Message;
        }
    }

    [RelayCommand]
    private void QuietCaptureWarning() => _services.CaptureWatcher?.Quiet();

    [RelayCommand]
    private Task ToggleReplay() => _actions.ToggleReplayAsync();

    [RelayCommand]
    private Task ToggleMic() => _actions.ToggleMicAsync();

    [RelayCommand]
    private Task ExtendLast() => _actions.ExtendLastClipAsync();

    [RelayCommand]
    private Task Screenshot() => _actions.TakeScreenshotAsync();

    [RelayCommand]
    private async Task ToggleRecording()
    {
        await _actions.ToggleRecordingAsync();
        RefreshStatus();
    }

    [RelayCommand]
    private async Task RestartEngine()
    {
        try
        {
            await _services.Engine.RestartAsync();
        }
        catch (Exception ex) when (ex is EngineCommandException or TimeoutException or System.IO.FileNotFoundException or InvalidOperationException)
        {
            LastFeedback = ex.Message;
        }
    }

    [RelayCommand]
    private Task SetPreset(object? value) =>
        int.TryParse(value?.ToString(), out var seconds) ? ApplyClipSeconds(seconds) : Task.CompletedTask;

    [RelayCommand]
    private Task ApplyCustom() =>
        int.TryParse(CustomSeconds, out var seconds) && seconds > 0 ? ApplyClipSeconds(seconds) : Task.CompletedTask;

    private async Task ApplyClipSeconds(int seconds)
    {
        try
        {
            // Keep the extension window at least as long as the clip so a longer
            // clip length never silently shrinks what "extend" can reach. An
            // in-use change: with a profile that sets the clip length, the
            // profile changes rather than the defaults.
            await _services.ChangeSettingsInUseAsync(s => s with
            {
                Replay = s.Replay with { ClipSeconds = seconds, ExtensionWindowSeconds = Math.Max(s.Replay.ExtensionWindowSeconds, seconds) },
            });
            LastFeedback = $"Clips will now be the last {LengthLabel(seconds)}.";
        }
        catch (EngineCommandException ex)
        {
            LastFeedback = ex.Message;
        }
    }

    public static string LengthLabel(int seconds) =>
        seconds % 60 == 0 && seconds >= 60 ? $"{seconds / 60} min" : $"{seconds} s";

    private void RefreshSettings()
    {
        RefreshProfiles();
        var settings = _services.Settings;
        ClipSeconds = settings.Replay.ClipSeconds;
        SaveHotkey = settings.Hotkeys.SaveReplay;
        FormatText = Formatting.Resolution(settings.Video.OutputWidth, settings.Video.OutputHeight, settings.Video.Fps);
        CustomSeconds = Presets.Contains(ClipSeconds) ? "" : ClipSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var achievable = ReplayMath.AchievableBufferSeconds(settings.Replay, settings.Encoder, ReplayMath.UsesSecondClip(settings.Hotkeys));
        var wanted = ReplayMath.BufferSeconds(settings);
        Warning = achievable < wanted
            ? $"The replay memory limit only fits about {LengthLabel(achievable)} at this bitrate. Raise the limit or lower the bitrate in Settings."
            : "";
        if (_services.Media is null)
            Warning = "ffmpeg wasn't found, so clips can't be saved. Reinstall ClipForge or put ffmpeg.exe and ffprobe.exe in the tools folder.";
        if (_services.HotkeyProblems.Count > 0)
        {
            var problem = _services.HotkeyProblems[0];
            Warning = $"{HotkeyManager.Describe(problem.Action)} shortcut ({problem.Gesture}) isn't working: {problem.Message} Pick another in Settings.";
        }
    }

    // What is being recorded, in words: the picture source and where game
    // sound comes from. Shown on Home so nobody records the wrong thing blind.
    private void RefreshCapture()
    {
        var engine = _services.Engine;
        var settings = _services.Settings;
        GameText = engine.State != EngineState.Ready ? ""
            : engine.CaptureTarget switch
            {
                { Kind: "game" } target => $"Recording {GameDetector.NameFromExecutable(target.Executable)}",
                { IsFallback: true } => "No game found, so your monitor is recorded",
                { Kind: "monitor" } => "Recording your monitor",
                { Kind: "window" } => "Recording a window",
                { Kind: "none" } => "Waiting for a game",
                _ => engine.LastStats is { HasNoPicture: true } ? "Waiting for a picture" : "",
            };

        var audio = settings.Audio;
        // Same wording as the Settings checkbox: "game sound" only when the game itself is what's recorded.
        SoundText = !audio.Desktop.Enabled
                ? audio.GameAudioMode == GameAudioMode.Device || !engine.ProcessAudioAvailable ? "Output device off" : "Game sound off"
            : audio.GameAudioMode == GameAudioMode.Split && !engine.OtherAudioAvailable
                ? "Windows can't record the game separately here, so your output device is recorded"
            : audio.GameAudioMode != GameAudioMode.Device && _services.GameAudio.TargetName.Length > 0
                ? $"Sound from {_services.GameAudio.TargetName}" + (audio.GameAudioMode == GameAudioMode.Split ? " and everything else" : "")
                : "Sound from your output device";

        IsMicEnabled = audio.Microphone.Enabled;
        IsMicMuted = engine.MicMuted;
        MicText = !audio.Microphone.Enabled ? "Mic off" : engine.MicMuted ? "Mic muted" : "Mic on";

        var silence = _services.Silence;
        AudioWarning = (silence.GameSilent, silence.MicSilent) switch
        {
            (true, true) => "No game sound or mic for a minute. Check that the right devices are picked in Settings > Audio.",
            (true, false) => audio.GameAudioMode != GameAudioMode.Device
                ? "No game sound for a minute. If your game makes sound, pick the device it plays on in Settings > Audio."
                : "No game sound for a minute. Pick the device your game plays on in Settings > Audio, or choose \"Just the game\".",
            (false, true) => "Your mic has been silent for a minute. Check that the right one is picked in Settings > Audio.",
            _ => "",
        };
    }

    private void RefreshStatus()
    {
        RefreshCapture();
        var engine = _services.Engine;
        IsEngineReady = engine.State == EngineState.Ready;
        IsFaulted = engine.State == EngineState.Faulted;
        IsReplayActive = engine.ReplayActive;
        IsRecording = _actions.IsRecording;
        (StatusTitle, StatusDetail) = engine.State switch
        {
            EngineState.Starting => ("Starting capture…", "This takes a few seconds."),
            EngineState.Faulted => ("Capture stopped", engine.FaultMessage ?? "The capture engine stopped unexpectedly. Press Restart capture to try again."),
            EngineState.Stopped => ("Capture is off", ""),
            _ when engine.ReplayActive => ("Instant replay is on", $"Press {_services.Settings.Hotkeys.SaveReplay} to save the last {LengthLabel(_services.Settings.Replay.ClipSeconds)}."),
            _ => ("Instant replay is off", "Turn it on to start keeping your recent gameplay."),
        };
        ShortStatus = engine.State switch
        {
            EngineState.Starting => "Starting…",
            EngineState.Faulted => "Capture stopped",
            EngineState.Stopped => "Capture off",
            _ when IsRecording => "Recording",
            _ when engine.ReplayActive => "Replay on",
            _ => "Replay off",
        };
    }

    private void OnStats(EngineStats stats)
    {
        BufferText = stats.ReplayActive ? $"{LengthLabel((int)stats.BufferedSeconds)} buffered" : "";
        RefreshCapture();
        // Recording can also start and stop from a shortcut, which raises no event here.
        if (stats.ReplayActive != IsReplayActive || _actions.IsRecording != IsRecording)
            RefreshStatus();
    }

    private void RefreshRecent()
    {
        var recent = _services.Clips.Query(new ClipQuery { Limit = 4, Kinds = [ClipKind.Clip, ClipKind.Screenshot] });
        RecentClips.Clear();
        foreach (var clip in recent)
            RecentClips.Add(new ClipItemViewModel(clip));
        // Here because a save or a delete is when free space changes; a disk query per stats tick would be waste.
        StorageText = StorageGuard.FreeBytes(_services.LibraryRoot) is { } free ? $"{free / (1024.0 * 1024 * 1024):0} GB free" : "Clips drive not found";
    }
}
