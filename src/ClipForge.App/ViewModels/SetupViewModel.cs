using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using ClipForge.App.Services;
using ClipForge.Core.Engine;
using ClipForge.Core.Hotkeys;
using ClipForge.Core.Library;
using ClipForge.Core.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

public enum SetupStep { Welcome, Capture, Quality, Audio, Shortcut, Test, Done }

/// <summary>One clip-length chip in the setup wizard.</summary>
public sealed partial class LengthChip(int seconds) : ObservableObject
{
    public int Seconds { get; } = seconds;
    public string Label { get; } = HomeViewModel.LengthLabel(seconds);
    [ObservableProperty] private bool _isChecked;
}

/// <summary>
/// First-run setup: what to record, quality, audio, the save shortcut and a
/// short test capture. Opens by itself on a fresh install; Settings can open
/// it again.
/// </summary>
/// <remarks>
/// The choices are a DRAFT on top of the current defaults. They're applied
/// (UpdateSettingsAsync) right before the test, so the test records with them,
/// and again on Finish. Skipping changes nothing except marking setup done.
/// The test clip goes through the normal save pipeline into the library under
/// the game name "ClipForge test", so it proves the whole save path; the user
/// can keep it or move it to the Recycle Bin.
/// </remarks>
public sealed partial class SetupViewModel : ObservableObject
{
    private const string TestGameName = "ClipForge test";
    private const double TestSeconds = 5;
    private static readonly TimeSpan BufferWait = TimeSpan.FromSeconds(15);

    private readonly AppServices _services;
    private IReadOnlyList<QualityChoice> _qualityChoices = [];
    private bool _hasHardwareEncoder = true;
    private double _peakGameDb = double.NegativeInfinity;
    private double _peakMicDb = double.NegativeInfinity;
    private ClipRecord? _testClip;

    [ObservableProperty] private SetupStep _step;
    // Capture
    [ObservableProperty] private bool _captureGame = true;
    [ObservableProperty] private Option? _monitor;
    // Quality
    [ObservableProperty] private int _qualityIndex = SetupRecommendation.RecommendedIndex;
    [ObservableProperty] private int _clipSeconds = 30;
    // Audio
    [ObservableProperty] private bool _gameSound = true;
    [ObservableProperty] private bool _micEnabled = true;
    [ObservableProperty] private Option? _micDevice;
    /// <summary>"process" = just the game's own sound; otherwise an output device id ("default" included).</summary>
    [ObservableProperty] private Option? _gameSoundSource;
    [ObservableProperty] private double _gameLevel;
    [ObservableProperty] private double _micLevel;
    // Shortcut
    [ObservableProperty] private string _saveHotkey = "";
    [ObservableProperty] private string _shortcutMessage = "";
    // Test
    [ObservableProperty] private bool _isTesting;
    [ObservableProperty] private string _testStatus = "";
    [ObservableProperty] private bool _hasTestResult;
    [ObservableProperty] private bool _testFailed;
    [ObservableProperty] private string _testSummary = "";
    [ObservableProperty] private string _testSound = "";
    [ObservableProperty] private string _testMic = "";
    [ObservableProperty] private string _testSmoothness = "";
    [ObservableProperty] private BitmapImage? _testThumbnail;

    public ObservableCollection<Option> Monitors { get; } = [];
    public ObservableCollection<Option> MicDevices { get; } = [];
    public ObservableCollection<Option> GameSoundSources { get; } = [];
    private const string ProcessSource = "process";
    private const string SplitSource = "split";
    public ObservableCollection<QualityChoice> QualityChoices { get; } = [];
    public IReadOnlyList<LengthChip> ClipLengths { get; } = [.. HomeViewModel.Presets.Select(s => new LengthChip(s))];

    partial void OnClipSecondsChanged(int value)
    {
        foreach (var chip in ClipLengths)
            chip.IsChecked = chip.Seconds == value;
        OnPropertyChanged(nameof(DoneText));
    }

    /// <summary>Raised when the wizard is finished or skipped; the shell goes to Home.</summary>
    public event Action? Closed;

    /// <summary>Only its check box is used here. It's saved when it's clicked, whether setup is finished or skipped.</summary>
    public UpdatesViewModel Updates { get; }

    public SetupViewModel(AppServices services, UpdatesViewModel updates)
    {
        _services = services;
        Updates = updates;
        services.Engine.LevelsReceived += levels => Formatting.OnUi(() => OnLevels(levels));
    }

    public int StepNumber => (int)Step;
    public static int StepCount => (int)SetupStep.Done;
    /// <summary>Full length of the progress bar: the Done page isn't counted as a step.</summary>
    public double LastStepNumber { get; } = StepCount - 1;
    public bool CanGoBack => Step is > SetupStep.Welcome and < SetupStep.Done && !IsTesting;
    public bool ShowsNext => Step is > SetupStep.Welcome and < SetupStep.Test;
    public string StepTitle => Step switch
    {
        SetupStep.Capture => "What should ClipForge record?",
        SetupStep.Quality => "How sharp should clips be?",
        SetupStep.Audio => "Sound",
        SetupStep.Shortcut => "Your save shortcut",
        SetupStep.Test => "Try it out",
        SetupStep.Done => "You're all set",
        _ => "Welcome to ClipForge",
    };
    public string ProgressText => Step is > SetupStep.Welcome and < SetupStep.Done ? $"Step {StepNumber} of {StepCount - 1}" : "";
    public string DoneText => $"Play as usual. When something good happens, press {Shown(SaveHotkey)} and the last {HomeViewModel.LengthLabel(ClipSeconds)} is saved to your Library. You can change any of this in Settings.";

    partial void OnStepChanged(SetupStep value)
    {
        OnPropertyChanged(nameof(StepNumber));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(ShowsNext));
        OnPropertyChanged(nameof(StepTitle));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(DoneText));
    }

    partial void OnIsTestingChanged(bool value) => OnPropertyChanged(nameof(CanGoBack));

    /// <summary>Starts the wizard from the current defaults and fetches device lists.</summary>
    public async Task OpenAsync()
    {
        var s = _services.GlobalSettings;
        Step = SetupStep.Welcome;
        CaptureGame = s.Capture.Source == CaptureSource.Game;
        ClipSeconds = s.Replay.ClipSeconds;
        OnClipSecondsChanged(ClipSeconds); // light the chip even when the value didn't change
        GameSound = s.Audio.Desktop.Enabled;
        MicEnabled = s.Audio.Microphone.Enabled;
        SaveHotkey = s.Hotkeys.SaveReplay;
        ShortcutMessage = "";
        ResetTest();
        await LoadListsAsync(s);
    }

    private async Task LoadListsAsync(AppSettings s)
    {
        _hasHardwareEncoder = true;
        Monitors.Clear();
        MicDevices.Clear();
        MicDevices.Add(new Option("Windows default", "default"));
        GameSoundSources.Clear();
        // Process capture needs Windows 10 2004 or later; the engine says whether it's there.
        if (_services.Engine.ProcessAudioAvailable)
        {
            GameSoundSources.Add(new Option("Just the game's own sound (recommended)", ProcessSource));
            GameSoundSources.Add(new Option("The game, and everything else on its own track", SplitSource));
        }
        GameSoundSources.Add(new Option("Everything on your default speakers or headset", "default"));
        if (_services.Engine.State == EngineState.Ready)
        {
            try
            {
                foreach (var option in await ListAsync("monitor_capture", "monitor_id"))
                    Monitors.Add(option);
                foreach (var option in await ListAsync("wasapi_input_capture", "device_id"))
                    MicDevices.Add(option);
                foreach (var option in await ListAsync("wasapi_output_capture", "device_id"))
                    GameSoundSources.Add(new Option($"Everything on {option.Label}", option.Value));
                var encoders = await _services.Engine.SendAsync("listEncoders");
                _hasHardwareEncoder = (encoders["items"]?.AsArray() ?? []).Any(i => i?["hardware"]?.GetValue<bool>() == true);
            }
            catch (EngineCommandException)
            {
                // Lists stay short; the wizard still works with the defaults.
            }
        }
        Monitor = Monitors.FirstOrDefault(m => m.Value == s.Capture.MonitorId) ?? Monitors.FirstOrDefault();
        MicDevice = MicDevices.FirstOrDefault(d => d.Value == s.Audio.Microphone.DeviceId) ?? MicDevices[0];
        var source = !_services.Engine.ProcessAudioAvailable ? s.Audio.Desktop.DeviceId : s.Audio.GameAudioMode switch
        {
            GameAudioMode.Process => ProcessSource,
            GameAudioMode.Split => SplitSource,
            _ => s.Audio.Desktop.DeviceId,
        };
        GameSoundSource = GameSoundSources.FirstOrDefault(o => o.Value == source) ?? GameSoundSources[0];

        RebuildQualityChoices();
        // A fresh install starts on the recommendation; re-running setup shows what's set now.
        QualityIndex = _services.GlobalSettings.General.FirstRunCompleted
            ? SetupRecommendation.IndexOf(_qualityChoices, s)
            : SetupRecommendation.RecommendedIndex;
    }

    // "Sharper" depends on the monitor's size, so the list follows the monitor pick.
    partial void OnMonitorChanged(Option? value)
    {
        var index = QualityIndex;
        RebuildQualityChoices();
        QualityIndex = Math.Clamp(index, 0, Math.Max(0, QualityChoices.Count - 1));
    }

    private void RebuildQualityChoices()
    {
        var (width, height) = SetupRecommendation.SizeFromMonitorLabel(Monitor?.Label ?? "");
        _qualityChoices = SetupRecommendation.Choices(_hasHardwareEncoder, width, height);
        QualityChoices.Clear();
        foreach (var choice in _qualityChoices)
            QualityChoices.Add(choice);
    }

    // ---- Navigation -------------------------------------------------------

    [RelayCommand]
    private void Start() => Step = SetupStep.Capture;

    [RelayCommand]
    private void Back()
    {
        if (CanGoBack)
            Step -= 1;
    }

    [RelayCommand]
    private void Next()
    {
        if (Step == SetupStep.Shortcut && !CheckShortcut())
            return;
        if (Step < SetupStep.Done)
            Step += 1;
    }

    [RelayCommand]
    private async Task Skip()
    {
        await CompleteAsync(apply: false);
    }

    [RelayCommand]
    private async Task Finish()
    {
        await CompleteAsync(apply: true);
    }

    [RelayCommand]
    private void SkipTest() => Step = SetupStep.Done;

    [RelayCommand]
    private void SetClipLength(object? value)
    {
        if (int.TryParse(value?.ToString(), out var seconds))
            ClipSeconds = seconds;
    }

    private async Task CompleteAsync(bool apply)
    {
        try
        {
            if (apply)
                await ApplyDraftAsync();
            await _services.CompleteFirstRunAsync();
        }
        catch (EngineCommandException)
        {
            // Saved; the engine picks the settings up when it's ready again.
        }
        Closed?.Invoke();
    }

    // ---- Shortcut ---------------------------------------------------------

    private bool CheckShortcut()
    {
        var gesture = SaveHotkey.Trim();
        if (gesture.Length == 0)
        {
            ShortcutMessage = "Pick a shortcut. Without one, you can only save from the ClipForge window.";
            return false;
        }
        if (!HotkeyGesture.TryParse(gesture, out var parsed, out var error))
        {
            ShortcutMessage = error ?? "That shortcut isn't valid.";
            return false;
        }
        ShortcutMessage = parsed!.Warning ?? ""; // a heads-up only; the key is still allowed
        return true;
    }

    // ---- Test -------------------------------------------------------------

    [RelayCommand]
    private async Task RunTest()
    {
        if (IsTesting)
            return;
        ResetTest();
        IsTesting = true;
        try
        {
            if (_services.Replay is null)
            {
                Fail("ClipForge can't save clips because ffmpeg is missing from its folder.");
                return;
            }
            TestStatus = "Applying your choices…";
            await ApplyDraftAsync();
            if (HotkeyProblem() is { } problem)
                ShortcutMessage = problem;
            if (_services.Engine.State != EngineState.Ready)
            {
                Fail("The capture engine isn't running. Check Diagnostics for what went wrong.");
                return;
            }
            if (!_services.Engine.ReplayActive)
                await _services.Engine.SetReplayAsync(true);

            // Measure from here: levels, dropped frames, buffered time.
            _peakGameDb = _peakMicDb = double.NegativeInfinity;
            var statsBefore = _services.Engine.LastStats;
            var started = DateTime.UtcNow;
            while (true)
            {
                var buffered = _services.Engine.LastStats?.BufferedSeconds ?? 0;
                var waited = DateTime.UtcNow - started;
                if (buffered >= TestSeconds + 0.5 && waited >= TimeSpan.FromSeconds(TestSeconds))
                    break;
                if (waited > BufferWait)
                {
                    Fail("Instant replay didn't fill up. Check Diagnostics, then try again.");
                    return;
                }
                TestStatus = $"Recording a {TestSeconds:0}-second test… Play some sound and say something. ({Math.Max(0, TestSeconds - waited.TotalSeconds):0})";
                await Task.Delay(250);
            }

            TestStatus = "Saving the test clip…";
            var statsAfter = _services.Engine.LastStats;
            var outcome = await _services.Replay.SaveAsync((int)TestSeconds, dump => new SaveRequest(
                dump, TestSeconds, TestGameName, DateTime.Now, _services.LibraryRoot, _services.Settings.Storage.FolderPattern,
                TrackTitles: _services.Engine.TrackTitles));
            _services.NotifyLibraryChanged();
            ShowResult(outcome.Clip, statsBefore, statsAfter);
        }
        catch (Exception ex) when (ex is EngineCommandException or IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
        {
            Fail("The test didn't work: " + ex.Message);
        }
        finally
        {
            IsTesting = false;
        }
    }

    [RelayCommand]
    private void PlayTest()
    {
        if (_testClip is not null && File.Exists(_testClip.FilePath))
            ShellOpen.Open(_testClip.FilePath);
    }

    [RelayCommand]
    private async Task DeleteTest()
    {
        if (_testClip is not { } clip)
            return;
        await Task.Run(() =>
        {
            try
            {
                _services.Library.Delete(clip);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                // Stays in the library; it can be deleted there.
            }
        });
        _services.NotifyLibraryChanged();
        _testClip = null;
        TestThumbnail = null;
        TestSummary = "Test clip moved to the Recycle Bin.";
    }

    private void ShowResult(ClipRecord clip, EngineStats? before, EngineStats? after)
    {
        _testClip = clip;
        HasTestResult = true;
        TestThumbnail = Formatting.Thumbnail(clip.ThumbnailPath);
        var what = _services.Engine.CaptureTarget switch
        {
            { Kind: "game", IsFallback: false } target => GameDetector.NameFromExecutable(target.Executable),
            { IsFallback: true } => "your monitor (no game was running)",
            { Kind: "monitor" } => "your monitor",
            { Kind: "window" } => "the window you picked",
            _ => "the screen",
        };
        TestSummary = $"Saved {clip.DurationSeconds:0.#} seconds of {what} at {clip.Width} × {clip.Height}, {clip.Fps:0} fps.";
        TestSound = !GameSound ? "Output device is off."
            : _peakGameDb >= SilenceMonitor.ThresholdDb ? "Output device: heard it."
            : "Output device: nothing was playing. That's fine if your PC was quiet; otherwise check Settings > Audio.";
        TestMic = !MicEnabled ? "Microphone is off."
            : _services.Engine.MicMuted ? "Microphone is muted. Press the mute shortcut or the Mic button on Home to unmute."
            : _peakMicDb >= SilenceMonitor.ThresholdDb ? "Microphone: heard you."
            : "Microphone: nothing heard. Say something and run the test again, or pick another mic.";
        TestSmoothness = Smoothness(before, after);
        TestStatus = "";
    }

    private static string Smoothness(EngineStats? before, EngineStats? after)
    {
        if (before is null || after is null)
            return "";
        var frames = Math.Max(1, after.RenderTotal - before.RenderTotal + after.EncoderTotal - before.EncoderTotal);
        var dropped = after.RenderLagged - before.RenderLagged + after.EncoderSkipped - before.EncoderSkipped + after.OutputDropped - before.OutputDropped;
        var share = (double)dropped / frames;
        return share < 0.01 ? "Smoothness: no dropped frames."
            : $"Smoothness: {share:P0} of frames were dropped. If that's noticeable, go back and pick Lighter.";
    }

    private void Fail(string message)
    {
        TestFailed = true;
        TestStatus = message;
    }

    private void ResetTest()
    {
        HasTestResult = false;
        TestFailed = false;
        TestStatus = "";
        TestSummary = TestSound = TestMic = TestSmoothness = "";
        TestThumbnail = null;
        _testClip = null;
    }

    private void OnLevels(AudioLevels levels)
    {
        _peakGameDb = Math.Max(_peakGameDb, levels.GameDb);
        _peakMicDb = Math.Max(_peakMicDb, levels.MicDb);
        GameLevel = Math.Clamp((levels.GameDb + 60) / 60, 0, 1);
        MicLevel = Math.Clamp((levels.MicDb + 60) / 60, 0, 1);
    }

    // ---- Applying ---------------------------------------------------------

    private async Task ApplyDraftAsync()
    {
        var s = _services.GlobalSettings;
        var next = s with
        {
            Capture = s.Capture with
            {
                Source = CaptureGame ? CaptureSource.Game : CaptureSource.Monitor,
                MonitorId = Monitor?.Value ?? s.Capture.MonitorId,
            },
            Replay = s.Replay with { ClipSeconds = ClipSeconds, ExtensionWindowSeconds = Math.Max(s.Replay.ExtensionWindowSeconds, ClipSeconds) },
            Audio = s.Audio with
            {
                Desktop = s.Audio.Desktop with
                {
                    Enabled = GameSound,
                    // When the game is recorded by itself the device stays as it was: it's only the fallback while no game runs.
                    DeviceId = GameSoundSource is { Value: var id and not (ProcessSource or SplitSource) } ? id : s.Audio.Desktop.DeviceId,
                },
                GameAudioMode = GameSoundSource?.Value switch
                {
                    ProcessSource => GameAudioMode.Process,
                    SplitSource => GameAudioMode.Split,
                    _ => GameAudioMode.Device,
                },
                Microphone = s.Audio.Microphone with { Enabled = MicEnabled, DeviceId = MicDevice?.Value ?? "default" },
            },
            Hotkeys = s.Hotkeys with { SaveReplay = SaveHotkey.Trim() },
        };
        if (QualityIndex >= 0 && QualityIndex < _qualityChoices.Count)
            next = _qualityChoices[QualityIndex].ApplyTo(next);
        if (next != s)
            await _services.UpdateSettingsAsync(next);
    }

    private string? HotkeyProblem() =>
        _services.HotkeyProblems.FirstOrDefault(p => p.Action == HotkeyAction.SaveReplay) is { } problem
            ? $"{problem.Gesture} couldn't be set up: {problem.Message} Go back and pick another shortcut."
            : null;

    private async Task<IReadOnlyList<Option>> ListAsync(string sourceType, string property)
    {
        var result = await _services.Engine.SendAsync("listOptions", new JsonObject { ["sourceType"] = sourceType, ["property"] = property });
        return (result["items"]?.AsArray() ?? [])
            .Select(item => (Name: item?["name"]?.GetValue<string>() ?? "", Value: item?["value"]?.GetValue<string>() ?? ""))
            .Where(i => i.Value.Length > 0 && i.Value != "default")
            .Select(i => new Option(i.Name.Length > 0 ? i.Name : i.Value, i.Value))
            .ToList();
    }

    private static string Shown(string hotkey) => hotkey.Trim().Length > 0 ? hotkey.Trim() : "your save shortcut";
}
