using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ClipForge.App.Services;
using ClipForge.Core.Elevation;
using ClipForge.Core.Engine;
using ClipForge.Core.Hotkeys;
using ClipForge.Core.Library;
using ClipForge.Core.Replay;
using ClipForge.Core.Media;
using ClipForge.Core.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>One entry in the overlay's Position drop-down; no corner means a dragged spot.</summary>
public sealed record OverlayPositionChoice(string Label, OverlayCorner? Corner);

public sealed record Option(string Label, string Value)
{
    public override string ToString() => Label;
}

/// <summary>One "separate app track" row in Audio > Advanced.</summary>
public sealed partial class AppTrackSlot(int number) : ObservableObject
{
    [ObservableProperty] private Option? _window;
    /// <summary>Recording volume in percent (0-200), like the game and mic sliders.</summary>
    [ObservableProperty] private double _volume = 100;
    public string Label { get; } = $"App track {number}";
}

/// <summary>One row of Sounds in General > Advanced: built-in, none, or a file the user picked.</summary>
public sealed partial class SoundChoice : ObservableObject
{
    private readonly FeedbackSounds _sounds;

    public SoundChoice(SoundEvent soundEvent, string label, string value, FeedbackSounds sounds)
    {
        Event = soundEvent;
        Label = label;
        _sounds = sounds;
        _value = value;
    }

    public SoundEvent Event { get; }
    public string Label { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Description))]
    private string _value;

    public string Description => Value switch
    {
        SoundSettings.BuiltIn => "Built-in",
        SoundSettings.Silent => "No sound",
        _ => Path.GetFileName(Value),
    };

    [RelayCommand]
    private void Browse()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Pick a sound for “{Label}”",
            Filter = "Sounds (*.wav;*.mp3;*.wma)|*.wav;*.mp3;*.wma",
        };
        if (dialog.ShowDialog() == true)
            Value = dialog.FileName;
    }

    [RelayCommand]
    private void UseBuiltIn() => Value = SoundSettings.BuiltIn;

    [RelayCommand]
    private void UseNone() => Value = SoundSettings.Silent;

    [RelayCommand]
    private void Test() => _sounds.Play(Event, Value, Volume());

    /// <summary>Supplies the volume slider's current (unsaved) value for the Play button.</summary>
    public Func<int> Volume { get; init; } = () => 35;
}

/// <summary>
/// Settings screen. Edits a working copy; nothing changes until Save, which
/// validates, persists and applies in one step (AppServices.UpdateSettingsAsync).
/// </summary>
/// <remarks>
/// QUALITY PRESETS: picking Low/High/Max writes encoder values derived by
/// <see cref="QualityPresets"/>; editing any of those values by hand flips the
/// preset to Custom; changing resolution or frame rate under a named preset
/// recomputes its bitrate. <c>_applyingPreset</c> stops these change handlers
/// from triggering each other while values are written programmatically.
/// </remarks>
public sealed partial class SettingsViewModel : ObservableObject, IUnsavedChanges
{
    private readonly AppServices _services;
    private bool _applyingPreset;

    // Capture
    [ObservableProperty] private CaptureSource _captureSource;
    [ObservableProperty] private Option? _monitor;
    [ObservableProperty] private bool _fallbackToMonitor;
    [ObservableProperty] private string _windowSpec = "";
    [ObservableProperty] private int _captureMethod;
    [ObservableProperty] private bool _captureCursor;
    // Quality
    [ObservableProperty] private QualityPreset _qualityPreset;
    [ObservableProperty] private string _qualityEstimate = "";
    [ObservableProperty] private Option? _resolution;
    [ObservableProperty] private int _fps;
    [ObservableProperty] private Option? _encoder;
    [ObservableProperty] private RateControlMode _rateControl;
    [ObservableProperty] private int _bitrateMbps;
    [ObservableProperty] private int _cqp;
    [ObservableProperty] private string _preset = "balanced";
    // Replay
    [ObservableProperty] private int _clipSeconds;
    [ObservableProperty] private int _secondClipSeconds;
    [ObservableProperty] private int _extensionSeconds;
    [ObservableProperty] private int _maxBufferMegabytes;
    [ObservableProperty] private bool _startReplayOnLaunch;
    // Session recording
    [ObservableProperty] private bool _autoRecord;
    [ObservableProperty] private string _sessionEstimate = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BookmarkNamePreview))]
    private int _bookmarkBeforeSeconds;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BookmarkNamePreview))]
    private int _bookmarkAfterSeconds;
    // Audio
    [ObservableProperty] private bool _desktopEnabled;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OutputSoundLabel), nameof(OutputVolumeText))]
    private Option? _gameAudioMode;
    [ObservableProperty] private Option? _desktopDevice;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OutputVolumeText))]
    private double _desktopVolume;
    [ObservableProperty] private bool _micEnabled;
    [ObservableProperty] private bool _micNoiseSuppression;
    [ObservableProperty] private bool _micNoiseGate;
    [ObservableProperty] private bool _micMuted;
    [ObservableProperty] private Option? _micDevice;
    [ObservableProperty] private double _micVolume;
    [ObservableProperty] private double _gameLevel;
    [ObservableProperty] private double _micLevel;
    [ObservableProperty] private string _gameLevelText = "";
    [ObservableProperty] private string _micLevelText = "";
    [ObservableProperty] private string _micDeviceWarning = "";
    private string? _defaultRecordingName;
    // Hotkeys
    [ObservableProperty] private string _hotkeySave = "";
    [ObservableProperty] private string _hotkeySaveSecond = "";
    [ObservableProperty] private string _hotkeyMic = "";
    [ObservableProperty] private string _hotkeyToggleReplay = "";
    [ObservableProperty] private string _hotkeyExtend = "";
    [ObservableProperty] private string _hotkeyScreenshot = "";
    [ObservableProperty] private string _hotkeyBookmark = "";
    [ObservableProperty] private string _hotkeyRecording = "";
    [ObservableProperty] private string _hotkeyOverlay = "";
    [ObservableProperty] private string _hotkeyShare = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ControllerSaveText), nameof(HasControllerSave))]
    private string _controllerSave = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ControllerSaveText))]
    private bool _isRecordingController;

    public string ControllerSaveText => IsRecordingController ? "Press the buttons…" : ControllerSave.Length > 0 ? ControllerSave : "Not set";
    public bool HasControllerSave => ControllerSave.Length > 0;

    /// <summary>How long the controller box waits for buttons before giving up.</summary>
    private static readonly TimeSpan ControllerWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Waits for buttons on a controller, like the keyboard boxes wait for keys: hold one or more, let go, and that's
    /// the shortcut. Shortcuts are off meanwhile, so pressing the current one doesn't save a clip.
    /// </summary>
    [RelayCommand]
    private async Task RecordController()
    {
        if (IsRecordingController)
            return;
        IsRecordingController = true;
        _services.SuspendHotkeys();
        try
        {
            await _services.Controller.ListenAsync(true);
            // A button still held from the click (a controller used as a mouse) mustn't count.
            while (_services.Controller.Held != Core.Hotkeys.ControllerButtons.None)
                await Task.Delay(30);
            var recorder = new Core.Hotkeys.ControllerGestureRecorder();
            var until = DateTime.UtcNow + ControllerWait;
            while (DateTime.UtcNow < until)
            {
                if (recorder.Update(_services.Controller.Held) is { } buttons)
                {
                    ControllerSave = Core.Hotkeys.ControllerGesture.Count(buttons) <= Core.Hotkeys.ControllerGesture.MaxButtons
                        ? Core.Hotkeys.ControllerGesture.Format(buttons, _services.Controller.IsPlayStation)
                        : ControllerSave;
                    break;
                }
                await Task.Delay(30);
            }
        }
        finally
        {
            IsRecordingController = false;
            await _services.Controller.ListenAsync(false);
            _services.ResumeHotkeys();
        }
    }

    [RelayCommand]
    private void ClearController() => ControllerSave = "";
    // Storage / screenshots / overlay / general
    [ObservableProperty] private string _libraryRoot = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ClipNamePreview), nameof(ClipNameProblem))]
    private string _clipNamePattern = ClipPathBuilder.DefaultFileNamePattern;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScreenshotNamePreview), nameof(ScreenshotNameProblem))]
    private string _screenshotNamePattern = ClipPathBuilder.DefaultFileNamePattern;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BookmarkNamePreview), nameof(BookmarkNameProblem))]
    private string _bookmarkNamePattern = ClipPathBuilder.DefaultBookmarkNamePattern;

    // What each pattern makes right now, named after the game of the newest clip so the names look like the
    // user's own. A 30-second clip; a bookmark clip as long as the bookmark settings make it.
    public string ClipNamePreview => "Preview: " + ClipPathBuilder.BuildFileName(PreviewGame, DateTime.Now, ".mp4", pattern: ClipNamePattern, lengthSeconds: 30);
    public string ScreenshotNamePreview => "Preview: " + ClipPathBuilder.BuildFileName(PreviewGame, DateTime.Now, ".png", pattern: ScreenshotNamePattern);
    public string BookmarkNamePreview => "Preview: " + ClipPathBuilder.BuildFileName(PreviewGame, DateTime.Now, ".mp4", "bookmark", BookmarkNamePattern,
        BookmarkBeforeSeconds + BookmarkAfterSeconds);

    // Read once: the previews update with every key typed, and the Library can be large.
    private string? _previewGame;
    private string PreviewGame => _previewGame ??=
        _services.Clips.All().Where(c => c.Kind == Core.Library.ClipKind.Clip && c.Game.Length > 0).MaxBy(c => c.CreatedUtc)?.Game ?? "Valorant";

    // Empty when the pattern can be used. One that can't is saved as the usual names.
    public string ClipNameProblem => NameProblem(ClipNamePattern);
    public string ScreenshotNameProblem => NameProblem(ScreenshotNamePattern);
    public string BookmarkNameProblem => NameProblem(BookmarkNamePattern);

    private static string NameProblem(string pattern) =>
        ClipPathBuilder.CheckFileNamePattern(pattern) is { } problem ? problem + " Until then, the usual names are used." : "";
    [ObservableProperty] private int _minFreeGb;
    [ObservableProperty] private int _maxLibraryGb;
    [ObservableProperty] private int _retentionDays;
    [ObservableProperty] private bool _autoCleanup;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasArchive), nameof(CleanupVerb), nameof(AutoCleanupLabel), nameof(RetentionLabel), nameof(CleanupNote), nameof(PreviewCleanupLabel))]
    private string _archiveRoot = "";

    // Cleanup's words follow what it does: with a folder for old clips it moves them, otherwise it deletes them.
    public bool HasArchive => ArchiveRoot.Trim().Length > 0;
    public string CleanupVerb => HasArchive ? "move" : "delete";
    public string AutoCleanupLabel => $"Let ClipForge {CleanupVerb} old clips to stay within these limits";
    public string RetentionLabel => HasArchive ? "Move clips older than (days, 0 = never)" : "Delete clips older than (days, 0 = keep forever)";
    public string PreviewCleanupLabel => $"Preview what cleanup would {CleanupVerb}";
    public string CleanupNote => HasArchive
        ? "The oldest clips go first. Favorites and protected clips are never moved. Moved clips stay in your Library and don't count toward the limits. Every move is listed in Diagnostics."
        : "The oldest clips go first. Favorites and protected clips are never deleted, and every deletion is listed in Diagnostics. With this off, ClipForge only warns you.";

    [RelayCommand]
    private void BrowseArchive()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose where old clips go", InitialDirectory = ArchiveRoot };
        if (dialog.ShowDialog() == true)
            ArchiveRoot = dialog.FolderName;
    }

    [RelayCommand]
    private void ClearArchive() => ArchiveRoot = "";
    [ObservableProperty] private ScreenshotFormat _screenshotFormat;
    [ObservableProperty] private bool _screenshotToClipboard;
    [ObservableProperty] private bool _overlayEnabled;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayAnchor), nameof(OverlayPosition))]
    private OverlayCorner _overlayCorner;
    [ObservableProperty] private OverlaySize _overlaySize; // kept as it was; the slider sets OverlayScale
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayScaleText), nameof(OverlayLook))]
    private double _overlayScale = 1.35;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayAnchor), nameof(OverlayPosition))]
    private double? _overlayPositionX;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayAnchor), nameof(OverlayPosition))]
    private double? _overlayPositionY;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayOpacityText), nameof(OverlayLook))]
    private double _overlayOpacity = 1;
    /// <summary>"#RRGGBB" as typed or picked; "" is the theme's color.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayLook), nameof(OverlayColorProblem))]
    private string _overlayBackgroundHex = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayLook), nameof(OverlayColorProblem))]
    private string _overlayTextHex = "";
    [ObservableProperty] private bool _overlayShowStatus;
    [ObservableProperty] private bool _overlayShowMic;
    [ObservableProperty] private bool _overlayShowWarnings;
    [ObservableProperty] private bool _overlayShowToasts;
    [ObservableProperty] private bool _overlayShowFps;
    [ObservableProperty] private bool _minimizeToTray;
    // Kept by Windows, not in settings.json (see StartupRegistration).
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private string _startupNote = "";
    // Kept by Windows too (see AdministratorSetup).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AdministratorNote), nameof(AdministratorProblem))]
    private AdministratorMode _administrator;

    public AdministratorMode[] AdministratorModes { get; } = Enum.GetValues<AdministratorMode>();

    /// <summary>Why the selected choice can't work on this PC, or "".</summary>
    public string AdministratorProblem => AdministratorSetup.WhyNot(Administrator);

    public string AdministratorNote => Administrator switch
    {
        AdministratorMode.WithoutAsking =>
            "Windows asks once, when you save. ClipForge then starts from a copy in Program Files (about 540 MB), where other programs can't change it. Choosing Off removes the copy again.",
        AdministratorMode.AskEachTime => "If you say no to Windows, ClipForge starts normally.",
        _ => "Only needed for games that run as administrator themselves: without it, your shortcuts and key overlays don't work there.",
    } + (AdministratorSetup.IsElevated ? " ClipForge is running as administrator now. You can't drag files between it and normal apps, but Copy file works." : "");

    /// <summary>The user wants a change that needs a restart to take effect now.</summary>
    public event Action? RestartRequested;
    [ObservableProperty] private bool _simpleLayout;
    [ObservableProperty] private bool _playSounds;
    [ObservableProperty] private double _soundVolume;

    /// <summary>Plays the clip-saved sound (whichever is picked for it) at the slider's volume, saved or not.</summary>
    [RelayCommand]
    private void TestSound() =>
        _services.Sounds.Play(SoundEvent.ClipSaved, Sounds.FirstOrDefault(s => s.Event == SoundEvent.ClipSaved)?.Value ?? SoundSettings.BuiltIn, (int)SoundVolume);

    [ObservableProperty] private string _message = "";
    [ObservableProperty] private string _memoryEstimate = "";
    [ObservableProperty] private bool _isSaving;

    public ObservableCollection<Option> Monitors { get; } = [];
    public ObservableCollection<Option> Encoders { get; } = [new("Automatic (best available)", "")];
    public ObservableCollection<Option> DesktopDevices { get; } = [new("Default", "default")];
    public ObservableCollection<Option> MicDevices { get; } = [new("Default", "default")];
    public ObservableCollection<Option> AppWindows { get; } = [];
    public ObservableCollection<AppTrackSlot> AppTracks { get; } = [];

    // ---- Unsaved-change tracking ------------------------------------------

    private EngineState _lastEngineState = EngineState.Stopped;
    // > 0 while the view model itself is writing fields (loading saved
    // settings or refilled lists); those writes aren't user edits.
    private int _loadingDepth;

    [ObservableProperty] private bool _hasUnsavedChanges;

    // Transcription (opt-in). The choices are saved with Save like everything
    // else; the model rows' Download/Add/Delete act at once (see WhisperModelRow)
    // and their progress must not count as edits, so rows aren't watched.
    [ObservableProperty] private bool _transcriptionEnabled;
    [ObservableProperty] private string _transcriptionModelId = "";
    [ObservableProperty] private Option? _transcriptionLanguage;
    [ObservableProperty] private Core.Transcription.TranscriptionSource _transcriptionSource;
    [ObservableProperty] private string _modelsDiskUse = "";
    public System.Collections.ObjectModel.ObservableCollection<WhisperModelRow> WhisperModels { get; } = [];
    public IReadOnlyList<Option> TranscriptionLanguages { get; } =
        Core.Settings.TranscriptionSettings.Languages.Select(l => new Option(l.Name, l.Code)).ToList();
    public IReadOnlyList<Core.Transcription.TranscriptionSource> TranscriptionSources { get; } =
        Enum.GetValues<Core.Transcription.TranscriptionSource>();
    public bool TranscriptionAvailable => _services.Transcription.IsAvailable;
    public string ModelsFolder => _services.Transcription.Models.Directory;

    private void BuildModelRows()
    {
        foreach (var model in Core.Transcription.WhisperModels.All)
            WhisperModels.Add(new WhisperModelRow(model, _services.Transcription, row => TranscriptionModelId = row.Model.Id));
        _services.Transcription.Changed += () => Formatting.OnUi(RefreshModelRows);
        RefreshModelRows();
    }

    private void RefreshModelRows()
    {
        foreach (var row in WhisperModels)
            row.Refresh();
        var used = _services.Transcription.Models.BytesUsed();
        ModelsDiskUse = used > 0 ? $"Models use {Formatting.Size(used)} in {ModelsFolder}" : "No models on this PC yet.";
    }

    partial void OnTranscriptionModelIdChanged(string value)
    {
        foreach (var row in WhisperModels)
            row.IsChosen = row.Model.Id == value;
    }

    [RelayCommand]
    private void OpenModelsFolder()
    {
        System.IO.Directory.CreateDirectory(ModelsFolder);
        ShellOpen.Open(ModelsFolder);
    }

    // Properties that change on their own (meters, estimates, status text)
    // and so must not count as edits.
    private static readonly HashSet<string> NotEdits =
    [
        nameof(HasUnsavedChanges), nameof(Message), nameof(IsSaving), nameof(GameLevel), nameof(MicLevel),
        nameof(GameLevelText), nameof(MicLevelText), nameof(MicDeviceWarning), nameof(QualityEstimate),
        nameof(MemoryEstimate), nameof(SessionEstimate), nameof(StartupNote), nameof(AdministratorNote), nameof(AdministratorProblem), nameof(CanAddAppTrack), nameof(ProcessAudioAvailable), nameof(OutputSoundLabel), nameof(OutputVolumeText), nameof(ControllerSaveText), nameof(HasControllerSave), nameof(OverlayScaleText), nameof(OverlayOpacityText), nameof(HasArchive), nameof(CleanupVerb), nameof(AutoCleanupLabel), nameof(RetentionLabel), nameof(PreviewCleanupLabel), nameof(CleanupNote), nameof(OverlayLook), nameof(OverlayAnchor), nameof(IsRecordingController), nameof(ClipNamePreview), nameof(ClipNameProblem), nameof(ScreenshotNamePreview), nameof(ScreenshotNameProblem), nameof(BookmarkNamePreview), nameof(BookmarkNameProblem), nameof(ProfileNote), nameof(ModelsDiskUse), nameof(ShortcutWarnings),
    ];

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is { } name && !NotEdits.Contains(name))
            MarkDirty();
        if (e.PropertyName?.StartsWith("Hotkey", StringComparison.Ordinal) == true)
            OnPropertyChanged(nameof(ShortcutWarnings));
        if (_loadingDepth == 0 && e.PropertyName is { } changed && OverlayLive.Contains(changed))
            _services.PreviewOverlay(OverlayFrom(_services.Settings.Overlay));
        // The meters follow the volume sliders before they're saved.
        if (e.PropertyName is nameof(DesktopVolume) or nameof(MicVolume) && _lastLevels is { } levels)
            OnLevels(levels);
    }

    private void MarkDirty()
    {
        if (_loadingDepth == 0)
            HasUnsavedChanges = true;
    }

    // App-track and sound rows are child objects; their edits count too.
    private void WatchChildren(System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        foreach (var item in e.NewItems ?? Array.Empty<object>())
        {
            if (item is System.ComponentModel.INotifyPropertyChanged child)
                child.PropertyChanged += (_, _) => MarkDirty();
        }
    }
    public ObservableCollection<SoundChoice> Sounds { get; } = [];

    /// <summary>Shown above the settings while a game profile changes some of them.</summary>
    public string ProfileNote => _services.ActiveProfile is { } profile && !profile.Overrides.IsEmpty
        ? $"The {profile.Name} profile is in use. These are your default settings; it changes some of them while it's on. Edit it on the Profiles page."
        : "";

    public IReadOnlyList<Option> Resolutions { get; } =
    [
        new("1280 × 720", "1280x720"), new("1920 × 1080", "1920x1080"), new("2560 × 1440", "2560x1440"), new("3840 × 2160", "3840x2160"),
    ];
    public IReadOnlyList<int> FpsOptions { get; } = SettingsValidator.SupportedFps;
    public IReadOnlyList<CaptureSource> CaptureSources { get; } = Enum.GetValues<CaptureSource>();
    public IReadOnlyList<QualityPreset> QualityPresetOptions { get; } = Enum.GetValues<QualityPreset>();
    public IReadOnlyList<RateControlMode> RateControls { get; } = Enum.GetValues<RateControlMode>();
    public IReadOnlyList<string> Presets { get; } = ["quality", "balanced", "speed"];
    public IReadOnlyList<Option> CaptureMethods { get; } = [new("Automatic", "0"), new("DXGI duplication (fastest)", "1"), new("Windows Graphics Capture (most compatible)", "2")];
    public IReadOnlyList<Option> GameAudioModes { get; } =
    [
        new("The game, and everything else on its own track", nameof(Core.Settings.GameAudioMode.Split)),
        new("Just the game", nameof(Core.Settings.GameAudioMode.Process)),
        new("Everything playing on a device", nameof(Core.Settings.GameAudioMode.Device)),
    ];
    public IReadOnlyList<ScreenshotFormat> ScreenshotFormats { get; } = Enum.GetValues<ScreenshotFormat>();
    public IReadOnlyList<OverlayCorner> OverlayCorners { get; } = Enum.GetValues<OverlayCorner>();

    /// <summary>The Position drop-down: the four corners, then Custom for a dragged spot.</summary>
    public IReadOnlyList<OverlayPositionChoice> OverlayPositions { get; } =
    [
        new("Top left", OverlayCorner.TopLeft), new("Top right", OverlayCorner.TopRight),
        new("Bottom left", OverlayCorner.BottomLeft), new("Bottom right", OverlayCorner.BottomRight),
        new("Custom", null),
    ];

    /// <summary>
    /// A dragged spot shows as Custom. Picking a corner moves the overlay there; picking Custom keeps it where it is
    /// and lets it be dragged.
    /// </summary>
    public OverlayPositionChoice OverlayPosition
    {
        get => OverlayPositionX is null ? OverlayPositions.First(p => p.Corner == OverlayCorner) : OverlayPositions[^1];
        set
        {
            if (value.Corner is { } corner)
            {
                OverlayCorner = corner;
                OverlayPositionX = OverlayPositionY = null; // also when it's the same corner
            }
            else if (OverlayPositionX is null)
            {
                var (x, y) = OverlayAnchor;
                SetOverlayPosition(x, y);
            }
        }
    }
    public IReadOnlyList<OverlaySize> OverlaySizes { get; } = Enum.GetValues<OverlaySize>();
    /// <summary>Quick picks next to the hex box. The theme's color is its own button, so it's left out here.</summary>
    public IReadOnlyList<ColorChoice> OverlayBackgrounds { get; } = [.. ColorChoice.Backgrounds.Where(c => c.Hex.Length > 0)];
    public IReadOnlyList<ColorChoice> OverlayTextColors { get; } = [.. ColorChoice.Texts.Where(c => c.Hex.Length > 0)];

    [RelayCommand]
    private void SetOverlayBackground(string? hex) => OverlayBackgroundHex = hex ?? "";

    [RelayCommand]
    private void SetOverlayText(string? hex) => OverlayTextHex = hex ?? "";

    /// <summary>A color that can't be read is shown as the theme's until it's fixed, and saved that way.</summary>
    public string OverlayColorProblem =>
        Unreadable(OverlayBackgroundHex) || Unreadable(OverlayTextHex)
            ? "Type a color as a hex code, like #1E1F24, or press Theme to use your theme's colors."
            : "";

    private static bool Unreadable(string hex) => hex.Trim().Length > 0 && !OverlayLayout.TryParseColor(hex, out _, out _, out _);

    /// <summary>"#RRGGBB" for a color that can be read, otherwise "" (the theme's).</summary>
    private static string UsableColor(string hex) =>
        OverlayLayout.TryParseColor(hex, out var r, out var g, out var b) ? $"#{r:X2}{g:X2}{b:X2}" : "";
    public string OverlayScaleText => $"Size: {OverlayScale / 1.35:P0}";
    public string OverlayOpacityText => $"Background: {OverlayOpacity:P0} solid";

    /// <summary>The overlay as it's set right now, for the preview. Same code as the real overlay.</summary>
    public OverlaySettings OverlayLook => new()
    {
        Corner = OverlayCorner, Scale = OverlayScale, PositionX = OverlayPositionX, PositionY = OverlayPositionY,
        Opacity = OverlayOpacity, BackgroundColor = UsableColor(OverlayBackgroundHex), TextColor = UsableColor(OverlayTextHex),
    };

    /// <summary>Every overlay setting as it is on this page, saved or not.</summary>
    private OverlaySettings OverlayFrom(OverlaySettings baseline) => baseline with
    {
        Enabled = OverlayEnabled, Corner = OverlayCorner, Size = OverlaySize, ShowStatus = OverlayShowStatus,
        Scale = Math.Round(OverlayScale, 2), PositionX = OverlayPositionX, PositionY = OverlayPositionY, Opacity = Math.Round(OverlayOpacity, 2),
        BackgroundColor = UsableColor(OverlayBackgroundHex), TextColor = UsableColor(OverlayTextHex),
        ShowMic = OverlayShowMic, ShowWarnings = OverlayShowWarnings, ShowToasts = OverlayShowToasts, ShowFps = OverlayShowFps,
    };

    // The real overlay follows this page while it's being changed. Nothing is saved: Save keeps it, Undo changes or
    // leaving without saving loads the saved settings again, which puts the overlay back (see Load).
    private static readonly HashSet<string> OverlayLive =
    [
        nameof(OverlayLook), nameof(OverlayAnchor), nameof(OverlayEnabled), nameof(OverlayShowStatus), nameof(OverlayShowMic),
        nameof(OverlayShowWarnings), nameof(OverlayShowToasts), nameof(OverlayShowFps),
    ];

    public (double X, double Y) OverlayAnchor => OverlayLayout.AnchorOf(OverlayLook);

    /// <summary>Called by the preview while the overlay is dragged.</summary>
    public void SetOverlayPosition(double x, double y)
    {
        OverlayPositionX = Math.Clamp(x, 0, 1);
        OverlayPositionY = Math.Clamp(y, 0, 1);
    }

    // Picking a corner puts it there, so a dragged position is dropped. Not while loading: that sets both.
    partial void OnOverlayCornerChanged(OverlayCorner value)
    {
        if (_loadingDepth == 0)
            OverlayPositionX = OverlayPositionY = null;
    }

    public bool ProcessAudioAvailable => _services.Engine.ProcessAudioAvailable;

    /// <summary>
    /// "Game sound" is only true when ClipForge records the game itself. With "Everything playing on a device", or on a
    /// Windows that can't record one app, the track is the whole output device, and the labels say so.
    /// </summary>
    private bool RecordsWholeDevice => GameAudioMode?.Value == nameof(Core.Settings.GameAudioMode.Device) || !ProcessAudioAvailable;

    public string OutputSoundLabel => RecordsWholeDevice ? "Record your output device" : "Record game sound";

    public string OutputVolumeText => $"{(RecordsWholeDevice ? "Output device volume" : "Game volume")}: {DesktopVolume:0}%";
    public bool CanAddAppTrack => AppTracks.Count < AudioSettings.MaxApplications;

    /// <summary>The title of the section to scroll to the next time the page opens (links in the guide).</summary>
    public string? OpenAt { get; set; }

    /// <summary>The themes. Saved on their own, not with this page's Save button.</summary>
    public AppearanceViewModel Appearance { get; }
    public UpdatesViewModel Updates { get; }

    public SettingsViewModel(AppServices services)
    {
        _services = services;
        Appearance = new AppearanceViewModel(services);
        Updates = new UpdatesViewModel(services);
        // Refill the device lists only when the engine BECOMES ready (first
        // start or a restart). StateChanged also fires for capture-target,
        // mute and replay changes every few seconds; reloading on each of
        // those used to reset unsaved picks (a new mic snapped back to
        // "Default" before the user could press Save).
        services.Engine.StateChanged += () =>
        {
            var state = services.Engine.State;
            var becameReady = state == EngineState.Ready && _lastEngineState != EngineState.Ready;
            _lastEngineState = state;
            if (becameReady)
                Formatting.OnUi(() => _ = LoadOptionsAsync());
        };
        // "Default (name)" has to name the new device after a switch in Windows, and a device plugged in has to show
        // up. LoadOptionsAsync keeps unsaved picks, so a refill can't undo a choice.
        services.AudioDevices.Changed += () => Formatting.OnUi(() =>
        {
            if (services.Engine.State == EngineState.Ready)
                _ = LoadOptionsAsync();
        });
        services.Engine.LevelsReceived += levels => Formatting.OnUi(() => OnLevels(levels));
        AppTracks.CollectionChanged += (_, e) =>
        {
            OnPropertyChanged(nameof(CanAddAppTrack));
            WatchChildren(e);
            MarkDirty();
        };
        Sounds.CollectionChanged += (_, e) => WatchChildren(e);
        services.SettingsChanged += () => Formatting.OnUi(() => OnPropertyChanged(nameof(ProfileNote)));
        BuildModelRows();
        // After the collection hooks, so the first sound rows are watched too.
        Load(services.GlobalSettings);
        // The engine may already be running when this page is created.
        _lastEngineState = services.Engine.State;
        if (_lastEngineState == EngineState.Ready)
            _ = LoadOptionsAsync();
    }

    // ---- Quality preset plumbing ------------------------------------------

    partial void OnQualityPresetChanged(QualityPreset value)
    {
        if (_applyingPreset || value == QualityPreset.Custom)
        {
            UpdateEstimate();
            return;
        }
        ApplyPresetValues(value);
    }

    partial void OnResolutionChanged(Option? value) => ReapplyPresetForCanvas();
    partial void OnFpsChanged(int value) => UpdateEstimate();
    partial void OnEncoderChanged(Option? value) => DetectPreset();
    partial void OnRateControlChanged(RateControlMode value) => DetectPreset();
    partial void OnBitrateMbpsChanged(int value) => DetectPreset();
    partial void OnCqpChanged(int value) => DetectPreset();
    partial void OnPresetChanged(string value) => DetectPreset();
    partial void OnExtensionSecondsChanged(int value) => UpdateEstimate();
    partial void OnClipSecondsChanged(int value) => UpdateEstimate();
    partial void OnSecondClipSecondsChanged(int value) => UpdateEstimate();
    partial void OnHotkeySaveSecondChanged(string value) => UpdateEstimate();
    partial void OnMaxBufferMegabytesChanged(int value) => UpdateEstimate();

    private (int Width, int Height) OutputSize()
    {
        var parts = (Resolution?.Value ?? "1920x1080").Split('x');
        return (int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    private EncoderSettings CurrentEncoder() => _services.GlobalSettings.Encoder with
    {
        QualityPreset = QualityPreset,
        EncoderId = Encoder?.Value ?? "",
        RateControl = RateControl,
        BitrateKbps = Math.Max(1, BitrateMbps) * 1000,
        Cqp = Cqp,
        Preset = Preset,
    };

    private void ApplyPresetValues(QualityPreset preset)
    {
        var (width, height) = OutputSize();
        var values = QualityPresets.Apply(CurrentEncoder(), preset, width, height, Fps);
        _applyingPreset = true;
        try
        {
            Encoder = Encoders.FirstOrDefault(e => e.Value == values.EncoderId) ?? Encoders[0];
            RateControl = values.RateControl;
            BitrateMbps = values.BitrateKbps / 1000;
            Preset = values.Preset;
        }
        finally
        {
            _applyingPreset = false;
        }
        UpdateEstimate();
    }

    private void ReapplyPresetForCanvas()
    {
        if (!_applyingPreset && QualityPreset != QualityPreset.Custom)
            ApplyPresetValues(QualityPreset);
        else
            UpdateEstimate();
    }

    private void DetectPreset()
    {
        if (!_applyingPreset)
        {
            var (width, height) = OutputSize();
            _applyingPreset = true;
            try
            {
                QualityPreset = QualityPresets.Detect(CurrentEncoder(), width, height, Fps);
            }
            finally
            {
                _applyingPreset = false;
            }
        }
        UpdateEstimate();
    }

    private void UpdateEstimate()
    {
        var encoder = CurrentEncoder();
        var tracks = 3 + Math.Max(1, AppTracks.Count(slot => slot.Window is not null));
        var clipMb = ReplayMath.EstimateMegabytes(Math.Max(5, ClipSeconds), encoder, tracks);
        var size = clipMb >= 1024 ? $"{clipMb / 1024:0.0} GB" : $"{clipMb:0} MB";
        QualityEstimate = RateControl == RateControlMode.Cqp
            ? $"A {HomeViewModel.LengthLabel(Math.Max(5, ClipSeconds))} clip is usually under {size}; it depends on what's on screen."
            : $"A {HomeViewModel.LengthLabel(Math.Max(5, ClipSeconds))} clip is about {size}.";

        var hourGb = ReplayMath.EstimateMegabytes(3600, encoder, tracks) / 1024;
        SessionEstimate = RateControl == RateControlMode.Cqp
            ? $"At this quality an hour is usually under {hourGb:0.#} GB; it depends on what's on screen."
            : $"At this quality an hour is about {hourGb:0.#} GB.";

        var replay = new ReplaySettings
        {
            ClipSeconds = Math.Max(5, ClipSeconds), SecondClipSeconds = SecondClipSeconds, ExtensionWindowSeconds = ExtensionSeconds,
            MaxBufferMegabytes = Math.Max(128, MaxBufferMegabytes),
        };
        var usesSecondClip = !string.IsNullOrWhiteSpace(HotkeySaveSecond);
        var seconds = ReplayMath.BufferSeconds(replay, usesSecondClip);
        var megabytes = ReplayMath.EstimateMegabytes(seconds, encoder, tracks);
        var achievable = ReplayMath.AchievableBufferSeconds(replay, encoder, usesSecondClip);
        MemoryEstimate = achievable < seconds
            ? $"Keeping {HomeViewModel.LengthLabel(seconds)} needs about {megabytes:0} MB, over your {MaxBufferMegabytes} MB limit, so only about {HomeViewModel.LengthLabel(achievable)} will be kept."
            : $"Keeps {HomeViewModel.LengthLabel(seconds)} of gameplay in memory, about {megabytes:0} MB.";
    }

    partial void OnMicDeviceChanged(Option? value) => UpdateMicDeviceWarning();

    // Virtual cables and voice changers are often the Windows default
    // recording device while carrying no sound at all, which gives silent
    // mic tracks. Say so when "Default" resolves to one.
    private void UpdateMicDeviceWarning()
    {
        var name = _defaultRecordingName ?? "";
        var isVirtual = name.Contains("CABLE", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Voicemod", StringComparison.OrdinalIgnoreCase);
        MicDeviceWarning = MicDevice?.Value == "default" && isVirtual
            ? $"Your Windows default mic is “{name}”, which is a virtual device and may carry no sound. Pick your real microphone above."
            : "";
    }

    // ---- Live levels ------------------------------------------------------

    // Meters show the devices currently in use (the saved settings), which
    // is what tells the user whether the clip will have sound.
    private AudioLevels? _lastLevels;

    private void OnLevels(AudioLevels? levels)
    {
        if (levels is null)
            return;
        _lastLevels = levels;
        var gameDb = MeterLevel.AtSlider(levels.GameDb, _services.Settings.Audio.Desktop.Volume, DesktopVolume);
        var micDb = MeterLevel.AtSlider(levels.MicDb, _services.Settings.Audio.Microphone.Volume, MicVolume);
        GameLevel = ToMeter(gameDb);
        MicLevel = ToMeter(micDb);
        GameLevelText = gameDb < SilenceMonitor.ThresholdDb ? "No sound right now" : "Sound coming through";
        MicLevelText = micDb < SilenceMonitor.ThresholdDb ? "No sound right now" : "Sound coming through";
    }

    // -60..0 dBFS mapped linearly onto the bar; quieter reads as empty.
    private static double ToMeter(double db) => Math.Clamp((db + 60) / 60, 0, 1);

    // ---- Load / options ---------------------------------------------------

    private void Load(AppSettings s)
    {
        _applyingPreset = true;
        _loadingDepth++;
        try
        {
            CaptureSource = s.Capture.Source;
            FallbackToMonitor = s.Capture.FallbackToMonitor;
            WindowSpec = s.Capture.WindowSpec;
            CaptureMethod = s.Capture.Method;
            CaptureCursor = s.Capture.CaptureCursor;
            Resolution = Resolutions.FirstOrDefault(r => r.Value == $"{s.Video.OutputWidth}x{s.Video.OutputHeight}") ?? Resolutions[1];
            Fps = s.Video.Fps;
            RateControl = s.Encoder.RateControl;
            BitrateMbps = s.Encoder.BitrateKbps / 1000;
            Cqp = s.Encoder.Cqp;
            Preset = s.Encoder.Preset;
            QualityPreset = s.Encoder.QualityPreset;
            ClipSeconds = s.Replay.ClipSeconds;
            SecondClipSeconds = s.Replay.SecondClipSeconds;
            AutoRecord = s.Sessions.AutoRecord;
            BookmarkBeforeSeconds = s.Sessions.BookmarkBeforeSeconds;
            BookmarkAfterSeconds = s.Sessions.BookmarkAfterSeconds;
            ExtensionSeconds = s.Replay.ExtensionWindowSeconds;
            MaxBufferMegabytes = s.Replay.MaxBufferMegabytes;
            StartReplayOnLaunch = s.Replay.StartReplayOnLaunch;
            DesktopEnabled = s.Audio.Desktop.Enabled;
            GameAudioMode = GameAudioModes.First(m => m.Value == s.Audio.GameAudioMode.ToString());
            DesktopVolume = s.Audio.Desktop.Volume * 100;
            MicEnabled = s.Audio.Microphone.Enabled;
            MicNoiseSuppression = s.Audio.Microphone.NoiseSuppression;
            MicNoiseGate = s.Audio.Microphone.NoiseGate;
            MicMuted = s.Audio.Microphone.Muted;
            MicVolume = s.Audio.Microphone.Volume * 100;
            HotkeySave = s.Hotkeys.SaveReplay;
            HotkeySaveSecond = s.Hotkeys.SaveReplaySecond;
            HotkeyMic = s.Hotkeys.ToggleMic;
            HotkeyToggleReplay = s.Hotkeys.ToggleReplay;
            HotkeyExtend = s.Hotkeys.ExtendReplay;
            HotkeyScreenshot = s.Hotkeys.Screenshot;
            HotkeyBookmark = s.Hotkeys.Bookmark;
            HotkeyRecording = s.Hotkeys.ToggleRecording;
            HotkeyOverlay = s.Hotkeys.ToggleOverlay;
            HotkeyShare = s.Hotkeys.ShareLastClip;
            ControllerSave = s.Hotkeys.ControllerSave;
            LibraryRoot = _services.LibraryRoot;
            ClipNamePattern = s.Storage.ClipNamePattern;
            ScreenshotNamePattern = s.Storage.ScreenshotNamePattern;
            BookmarkNamePattern = s.Storage.BookmarkNamePattern;
            MinFreeGb = s.Storage.MinFreeSpaceGigabytes;
            MaxLibraryGb = (int)s.Storage.MaxLibraryGigabytes;
            RetentionDays = s.Storage.RetentionDays;
            AutoCleanup = s.Storage.AutoCleanupEnabled;
            ArchiveRoot = s.Storage.ArchiveRoot;
            ScreenshotFormat = s.Screenshots.Format;
            ScreenshotToClipboard = s.Screenshots.CopyToClipboard;
            OverlayEnabled = s.Overlay.Enabled;
            OverlayCorner = s.Overlay.Corner;
            OverlaySize = s.Overlay.Size;
            OverlayScale = OverlayLayout.ScaleOf(s.Overlay);
            OverlayPositionX = s.Overlay.PositionX;
            OverlayPositionY = s.Overlay.PositionY;
            OverlayOpacity = s.Overlay.Opacity;
            OverlayBackgroundHex = s.Overlay.BackgroundColor;
            OverlayTextHex = s.Overlay.TextColor;
            OverlayShowStatus = s.Overlay.ShowStatus;
            OverlayShowMic = s.Overlay.ShowMic;
            OverlayShowWarnings = s.Overlay.ShowWarnings;
            OverlayShowToasts = s.Overlay.ShowToasts;
            OverlayShowFps = s.Overlay.ShowFps;
            MinimizeToTray = s.General.MinimizeToTray;
            var startup = StartupRegistration.Read();
            StartWithWindows = startup.IsOn;
            StartupNote = startup.Note;
            Administrator = AdministratorSetup.Mode;
            SimpleLayout = s.General.SimpleLayout;
            PlaySounds = s.General.PlaySaveSound;
            SoundVolume = s.General.SoundVolume;

            Sounds.Clear();
            Sounds.Add(new SoundChoice(SoundEvent.ClipSaved, "Clip saved", s.General.Sounds.ClipSaved, _services.Sounds) { Volume = () => (int)SoundVolume });
            Sounds.Add(new SoundChoice(SoundEvent.SaveFailed, "Save failed", s.General.Sounds.SaveFailed, _services.Sounds) { Volume = () => (int)SoundVolume });
            Sounds.Add(new SoundChoice(SoundEvent.MicMuted, "Mic muted", s.General.Sounds.MicMuted, _services.Sounds) { Volume = () => (int)SoundVolume });
            Sounds.Add(new SoundChoice(SoundEvent.MicUnmuted, "Mic on", s.General.Sounds.MicUnmuted, _services.Sounds) { Volume = () => (int)SoundVolume });

            SelectOptions(s, pending: null);

            TranscriptionEnabled = s.Transcription.Enabled;
            TranscriptionModelId = s.Transcription.ModelId;
            TranscriptionLanguage = TranscriptionLanguages.FirstOrDefault(l => l.Value == s.Transcription.Language) ?? TranscriptionLanguages[0];
            TranscriptionSource = s.Transcription.Source;
        }
        finally
        {
            _applyingPreset = false;
            _loadingDepth--;
        }
        UpdateEstimate();
        HasUnsavedChanges = false;
        _services.PreviewOverlay(null); // back to the saved look
    }

    /// <summary>The user's current (possibly unsaved) picks, by value, so refilled lists can restore them.</summary>
    private sealed record SelectionSnapshot(string? Monitor, string? Encoder, string? Desktop, string? Mic, IReadOnlyList<(string Spec, double Volume)> Apps);

    private SelectionSnapshot TakeSelection() => new(
        Monitor?.Value, Encoder?.Value, DesktopDevice?.Value, MicDevice?.Value,
        AppTracks.Where(t => t.Window is not null).Select(t => (t.Window!.Value, t.Volume)).ToList());

    /// <summary>
    /// Points each combo at an item of its (possibly just refilled) list.
    /// Prefers <paramref name="pending"/>, the user's unsaved picks, and falls
    /// back to the saved settings when there's no pick or that device is gone.
    /// </summary>
    private void SelectOptions(AppSettings s, SelectionSnapshot? pending)
    {
        static Option? Find(IEnumerable<Option> list, string? preferred, string saved) =>
            (preferred is null ? null : list.FirstOrDefault(o => o.Value == preferred)) ?? list.FirstOrDefault(o => o.Value == saved);

        Monitor = Find(Monitors, pending?.Monitor, s.Capture.MonitorId) ?? Monitors.FirstOrDefault();
        Encoder = Find(Encoders, pending?.Encoder, s.Encoder.EncoderId) ?? Encoders[0];
        DesktopDevice = Find(DesktopDevices, pending?.Desktop, s.Audio.Desktop.DeviceId) ?? DesktopDevices[0];
        MicDevice = Find(MicDevices, pending?.Mic, s.Audio.Microphone.DeviceId) ?? MicDevices[0];

        AppTracks.Clear();
        var number = 1;
        var apps = pending?.Apps ?? s.Audio.ApplicationWindowSpecs.Select(spec => (spec, s.Audio.VolumeFor(spec) * 100)).ToList();
        foreach (var (spec, volume) in apps)
        {
            // Keep a saved app even if it isn't running right now, so opening
            // Settings never silently drops it.
            var window = AppWindows.FirstOrDefault(w => w.Value == spec);
            if (window is null)
            {
                // Must be in the list too, or the ComboBox shows the slot as blank.
                window = new Option(DescribeSpec(spec), spec);
                AppWindows.Add(window);
            }
            AppTracks.Add(new AppTrackSlot(number++) { Window = window, Volume = volume });
        }
    }

    private static string DescribeSpec(string spec)
    {
        var exe = spec.Split(':')[^1].Replace("#3A", ":").Replace("#22", "#");
        return $"[{exe}] (not running)";
    }

    /// <summary>Asks the engine what this PC actually has: monitors, encoders, audio devices, windows.</summary>
    [RelayCommand]
    public async Task LoadOptionsAsync()
    {
        if (_services.Engine.State != EngineState.Ready)
            return;
        // Before the refills: clearing a list also clears its combo's pick.
        var pending = TakeSelection();
        var wasDirty = HasUnsavedChanges;
        _loadingDepth++;
        try
        {
            var playback = DefaultAudioDevice.PlaybackName();
            var recording = DefaultAudioDevice.RecordingName();
            _defaultRecordingName = recording;
            await Fill(Monitors, "monitor_capture", "monitor_id", null);
            await Fill(DesktopDevices, "wasapi_output_capture", "device_id", new Option(playback is null ? "Default" : $"Default ({playback})", "default"));
            await Fill(MicDevices, "wasapi_input_capture", "device_id", new Option(recording is null ? "Default" : $"Default ({recording})", "default"));
            // ClipForge's app source lists apps in the tray too (playing sound with no window).
            await Fill(AppWindows, "clipforge_app_audio", "window", null);

            var encoders = await _services.Engine.SendAsync("listEncoders");
            var current = Encoders[0];
            Encoders.Clear();
            Encoders.Add(current);
            foreach (var item in encoders["items"]?.AsArray() ?? [])
            {
                var id = item?["id"]?.GetValue<string>() ?? "";
                var hardware = item?["hardware"]?.GetValue<bool>() == true;
                Encoders.Add(new Option($"{item?["name"]?.GetValue<string>()}{(hardware ? "" : " (CPU)")}", id));
            }
            _applyingPreset = true;
            try
            {
                SelectOptions(_services.GlobalSettings, pending);
            }
            finally
            {
                _applyingPreset = false;
            }
            OnPropertyChanged(nameof(ProcessAudioAvailable));
            OnPropertyChanged(nameof(OutputSoundLabel));
            OnPropertyChanged(nameof(OutputVolumeText));
            UpdateMicDeviceWarning();
        }
        catch (EngineCommandException ex)
        {
            Message = "Couldn't read the list of devices: " + ex.Message;
        }
        finally
        {
            _loadingDepth--;
            HasUnsavedChanges = wasDirty;
        }
    }

    private async Task Fill(ObservableCollection<Option> target, string sourceType, string property, Option? keepFirst)
    {
        var result = await _services.Engine.SendAsync("listOptions", new JsonObject { ["sourceType"] = sourceType, ["property"] = property });
        target.Clear();
        if (keepFirst is not null)
            target.Add(keepFirst);
        foreach (var item in result["items"]?.AsArray() ?? [])
        {
            var value = item?["value"]?.GetValue<string>() ?? "";
            if (value.Length == 0 || value == "default")
                continue;
            target.Add(new Option(item?["name"]?.GetValue<string>() ?? value, value));
        }
    }

    // ---- Commands ---------------------------------------------------------

    [RelayCommand]
    private void AddAppTrack()
    {
        if (CanAddAppTrack)
            AppTracks.Add(new AppTrackSlot(AppTracks.Count + 1));
    }

    [RelayCommand]
    private void RemoveAppTrack(AppTrackSlot? slot)
    {
        if (slot is null)
            return;
        var kept = AppTracks.Where(s => s != slot).Select(s => (s.Window, s.Volume)).ToList();
        AppTracks.Clear();
        foreach (var (window, volume) in kept)
            AppTracks.Add(new AppTrackSlot(AppTracks.Count + 1) { Window = window, Volume = volume });
    }

    [RelayCommand]
    private void BrowseLibrary()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose where ClipForge saves clips", InitialDirectory = LibraryRoot };
        if (dialog.ShowDialog() == true)
            LibraryRoot = dialog.FolderName;
    }

    [RelayCommand]
    private void Revert() => Load(_services.GlobalSettings);

    // A theme being edited counts too: it's on this page, and leaving would lose it.
    bool IUnsavedChanges.HasUnsavedChanges => HasUnsavedChanges || Appearance.HasUnsavedChanges;

    string IUnsavedChanges.UnsavedText =>
        !Appearance.HasUnsavedChanges ? "You changed some settings and haven't saved them."
        : !HasUnsavedChanges ? Appearance.UnsavedText
        : "You changed some settings and a theme, and haven't saved them.";

    async Task<bool> IUnsavedChanges.SaveChangesAsync()
    {
        if (Appearance.HasUnsavedChanges && !await Appearance.SaveChangesAsync())
            return false;
        if (HasUnsavedChanges)
            await Save();
        return !HasUnsavedChanges;
    }

    void IUnsavedChanges.DiscardChanges()
    {
        Appearance.DiscardChanges();
        Revert();
    }

    /// <summary>Asks the shell to open the setup wizard.</summary>
    public event Action? SetupRequested;

    [RelayCommand]
    private void RunSetup() => SetupRequested?.Invoke();

    private (string Label, string Value)[] HotkeyFields =>
    [
        ("Save clip", HotkeySave), ("Save clip, second length", HotkeySaveSecond), ("Mute mic", HotkeyMic), ("Instant replay on/off", HotkeyToggleReplay), ("Extend", HotkeyExtend),
        ("Screenshot", HotkeyScreenshot), ("Bookmark", HotkeyBookmark), ("Recording", HotkeyRecording), ("Overlay", HotkeyOverlay), ("Copy last clip", HotkeyShare),
    ];

    /// <summary>Heads-ups for shortcuts without Ctrl/Alt/Shift, shown under the boxes. They don't block saving.</summary>
    public string ShortcutWarnings => string.Join("\n", HotkeyFields
        .Select(f => HotkeyGesture.TryParse(f.Value, out var g, out _) && g!.Warning is { } w ? $"{f.Label}: {w}" : null)
        .OfType<string>());

    /// <returns>What went wrong, or nothing.</returns>
    private string[] SaveStartWithWindows()
    {
        if (StartWithWindows == StartupRegistration.Read().IsOn)
            return [];
        try
        {
            StartupRegistration.Set(StartWithWindows);
            return [];
        }
        catch (IOException ex)
        {
            return [$"Couldn't change Start with Windows. {ex.Message}"];
        }
    }

    /// <returns>What went wrong, or nothing.</returns>
    private async Task<string[]> SaveAdministratorAsync()
    {
        if (Administrator == AdministratorSetup.Mode)
            return [];
        try
        {
            if (Administrator == AdministratorMode.WithoutAsking)
                Message = "Copying ClipForge to Program Files…";
            await AdministratorSetup.ChangeAsync(Administrator);
            return [];
        }
        catch (IOException ex)
        {
            return [$"Run as administrator didn't change. {ex.Message}"];
        }
    }

    // ---- Backup -----------------------------------------------------------

    private const string BackupFilter = "ClipForge settings (*.json)|*.json";

    [RelayCommand]
    private void BackUpSettings()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Back up settings", Filter = BackupFilter, DefaultExt = ".json",
            FileName = $"ClipForge settings {DateTime.Now:yyyy-MM-dd}.json",
        };
        if (dialog.ShowDialog() == true)
            WriteBackup(dialog.FileName);
    }

    internal void WriteBackup(string path)
    {
        try
        {
            SettingsBackup.Write(path, _services.GlobalSettings, _services.Profiles, DateTime.UtcNow);
            Message = $"Backed up to {path}." + (HasUnsavedChanges ? " Your unsaved changes aren't in it." : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "Couldn't write the backup. " + ex.Message;
        }
    }

    [RelayCommand]
    private async Task RestoreSettings()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Restore settings", Filter = BackupFilter };
        if (dialog.ShowDialog() != true)
            return;
        SettingsBackup.Contents backup;
        try
        {
            backup = SettingsBackup.Read(dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Dialogs.Tell("Can't restore this file", ex.Message);
            return;
        }
        var profiles = backup.Profiles.Count switch { 0 => "no game profiles", 1 => "1 game profile", var n => $"{n} game profiles" };
        if (Dialogs.Confirm("Replace your settings with this backup?",
                $"It was made {Formatting.When(backup.CreatedUtc)} and has {profiles}. All your current settings and game profiles are replaced, and instant replay may restart. " +
                $"ClipForge saves your current setup in {_services.Paths.BackupDirectory} first.",
                "Restore"))
            await RestoreAsync(backup);
    }

    internal async Task RestoreAsync(SettingsBackup.Contents backup)
    {
        if (!_services.CanRestoreSettings)
        {
            Message = "Stop the session recording and let any clip finish saving, then restore.";
            return;
        }
        try
        {
            var notes = await _services.RestoreSettingsAsync(backup);
            Message = "Settings restored. If the backup is from another PC, check the monitor and audio devices." +
                (notes.Count > 0 ? "\n" + string.Join("\n", notes) : "");
        }
        catch (EngineCommandException ex)
        {
            Message = "Your settings were restored, but the capture engine couldn't use them yet: " + ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "Couldn't restore everything. " + ex.Message;
        }
        Load(_services.GlobalSettings);
    }

    [RelayCommand]
    private async Task Save()
    {
        var hotkeyErrors = new List<string>();
        foreach (var (label, value) in HotkeyFields)
        {
            if (!string.IsNullOrWhiteSpace(value) && !HotkeyGesture.TryParse(value, out _, out var error))
                hotkeyErrors.Add($"{label}: {error}");
        }
        if (hotkeyErrors.Count > 0)
        {
            Message = string.Join("\n", hotkeyErrors);
            return;
        }

        var s = _services.GlobalSettings;
        var (width, height) = OutputSize();
        var next = s with
        {
            Capture = s.Capture with
            {
                Source = CaptureSource,
                MonitorId = Monitor?.Value ?? "",
                FallbackToMonitor = FallbackToMonitor,
                WindowSpec = WindowSpec.Trim(),
                Method = CaptureMethod,
                CaptureCursor = CaptureCursor,
            },
            Video = s.Video with { OutputWidth = width, OutputHeight = height, Fps = Fps },
            Encoder = CurrentEncoder(),
            Replay = s.Replay with
            {
                ClipSeconds = ClipSeconds,
                SecondClipSeconds = SecondClipSeconds,
                ExtensionWindowSeconds = Math.Max(ExtensionSeconds, ClipSeconds),
                MaxBufferMegabytes = MaxBufferMegabytes,
                StartReplayOnLaunch = StartReplayOnLaunch,
            },
            Audio = s.Audio with
            {
                Desktop = s.Audio.Desktop with { Enabled = DesktopEnabled, DeviceId = DesktopDevice?.Value ?? "default", Volume = DesktopVolume / 100 },
                Microphone = s.Audio.Microphone with { Enabled = MicEnabled, Muted = MicMuted, DeviceId = MicDevice?.Value ?? "default", Volume = MicVolume / 100, NoiseSuppression = MicNoiseSuppression, NoiseGate = MicNoiseGate },
                GameAudioMode = Enum.TryParse<GameAudioMode>(GameAudioMode?.Value, out var mode) ? mode : Core.Settings.GameAudioMode.Process,
                ApplicationWindowSpecs = AppTracks.Where(t => t.Window is not null).Select(t => t.Window!.Value).ToList(),
                // Merge, so volumes for apps a profile uses (but this list doesn't) survive.
                ApplicationVolumes = s.Audio.ApplicationVolumes
                    .Where(pair => AppTracks.All(t => t.Window?.Value != pair.Key))
                    .Concat(AppTracks.Where(t => t.Window is not null).Select(t => KeyValuePair.Create(t.Window!.Value, t.Volume / 100)))
                    .ToDictionary(),
            },
            Hotkeys = new HotkeySettings
            {
                SaveReplay = HotkeySave.Trim(), SaveReplaySecond = HotkeySaveSecond.Trim(), ToggleMic = HotkeyMic.Trim(), ToggleReplay = HotkeyToggleReplay.Trim(), ExtendReplay = HotkeyExtend.Trim(),
                Screenshot = HotkeyScreenshot.Trim(), Bookmark = HotkeyBookmark.Trim(), ToggleRecording = HotkeyRecording.Trim(), ToggleOverlay = HotkeyOverlay.Trim(), ShareLastClip = HotkeyShare.Trim(),
                ControllerSave = ControllerSave,
            },
            Sessions = s.Sessions with { AutoRecord = AutoRecord, BookmarkBeforeSeconds = BookmarkBeforeSeconds, BookmarkAfterSeconds = BookmarkAfterSeconds },
            Storage = s.Storage with
            {
                LibraryRoot = string.Equals(LibraryRoot, _services.Paths.DefaultLibraryRoot, StringComparison.OrdinalIgnoreCase) ? "" : LibraryRoot.Trim(),
                MinFreeSpaceGigabytes = MinFreeGb,
                MaxLibraryGigabytes = MaxLibraryGb,
                RetentionDays = RetentionDays,
                AutoCleanupEnabled = AutoCleanup,
                ArchiveRoot = ArchiveRoot.Trim(),
                ClipNamePattern = ClipNamePattern.Trim(),
                ScreenshotNamePattern = ScreenshotNamePattern.Trim(),
                BookmarkNamePattern = BookmarkNamePattern.Trim(),
            },
            Screenshots = s.Screenshots with { Format = ScreenshotFormat, CopyToClipboard = ScreenshotToClipboard },
            Transcription = s.Transcription with
            {
                Enabled = TranscriptionEnabled,
                ModelId = TranscriptionModelId,
                Language = TranscriptionLanguage?.Value ?? "auto",
                Source = TranscriptionSource,
            },
            Overlay = OverlayFrom(s.Overlay),
            General = s.General with
            {
                MinimizeToTray = MinimizeToTray,
                SimpleLayout = SimpleLayout,
                PlaySaveSound = PlaySounds,
                SoundVolume = (int)Math.Round(SoundVolume),
                Sounds = new SoundSettings
                {
                    ClipSaved = Sounds[0].Value, SaveFailed = Sounds[1].Value, MicMuted = Sounds[2].Value, MicUnmuted = Sounds[3].Value,
                },
            },
        };

        IsSaving = true;
        try
        {
            var administratorBefore = AdministratorSetup.Mode;
            var startupProblem = SaveStartWithWindows().Concat(await SaveAdministratorAsync()).ToArray();
            var corrections = await _services.UpdateSettingsAsync(next);
            var problems = _services.HotkeyProblems.Select(p => $"{HotkeyManager.Describe(p.Action)} ({p.Gesture}): {p.Message}").Concat(startupProblem).ToList();
            Message = corrections.Count + problems.Count == 0
                ? "Saved."
                : "Saved, with a few notes:\n" + string.Join("\n", corrections.Concat(problems));
            Load(_services.GlobalSettings);
            if (AdministratorSetup.Mode != administratorBefore
                && Dialogs.Confirm("Restart ClipForge now?", "The change to Run as administrator works from the next start. Restarting clears what instant replay has in memory.", "Restart", cancel: "Later"))
                RestartRequested?.Invoke();
        }
        catch (EngineCommandException ex)
        {
            Message = "Your settings were saved, but the capture engine couldn't use them yet: " + ex.Message;
            HasUnsavedChanges = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "Couldn't save your settings: " + ex.Message;
        }
        finally
        {
            IsSaving = false;
        }
    }
}
