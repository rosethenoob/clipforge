using System.Text.Json.Serialization;
using ClipForge.Core.Appearance;

namespace ClipForge.Core.Settings;

// All user-configurable settings, as immutable records. Defaults live HERE and
// nowhere else ("centralise configuration defaults"): a missing JSON property
// deserialises to the record default, and SettingsValidator clamps the rest.
//
// Changing a setting = `settings with { Replay = settings.Replay with { ... } }`.

public sealed record AppSettings
{
    /// <summary>Bumped when defaults change meaning; see <see cref="SettingsMigration"/>.</summary>
    public int SchemaVersion { get; init; } = SettingsMigration.CurrentVersion;
    public CaptureSettings Capture { get; init; } = new();
    public VideoSettings Video { get; init; } = new();
    public EncoderSettings Encoder { get; init; } = new();
    public AudioSettings Audio { get; init; } = new();
    public ReplaySettings Replay { get; init; } = new();
    public HotkeySettings Hotkeys { get; init; } = new();
    public StorageSettings Storage { get; init; } = new();
    public ScreenshotSettings Screenshots { get; init; } = new();
    public OverlaySettings Overlay { get; init; } = new();
    public GeneralSettings General { get; init; } = new();
    public TranscriptionSettings Transcription { get; init; } = new();
    public PreviewSettings Preview { get; init; } = new();
    public PluginSettings Plugins { get; init; } = new();
    public SessionSettings Sessions { get; init; } = new();
    public AppearanceSettings Appearance { get; init; } = new();
    public UpdateSettings Updates { get; init; } = new();
}

public enum UpdateMode
{
    /// <summary>Check once a day and say so. Nothing is downloaded until the user asks for it.</summary>
    Notify,
    /// <summary>Also download it, and install it the next time ClipForge starts.</summary>
    Automatic,
    /// <summary>Never go online for this, except when the user presses Check now.</summary>
    Off,
}

public sealed record UpdateSettings
{
    public UpdateMode Mode { get; init; } = UpdateMode.Notify;
    /// <summary>The bar at the top of the window. Settings shows the same thing whatever this says.</summary>
    public bool ShowBanner { get; init; } = true;
}

/// <summary>Colors of the full layout. The simple layout keeps its own.</summary>
public sealed record AppearanceSettings
{
    public const int MaxCustomThemes = 20;
    public const int MaxNameLength = 40;

    /// <summary>The id of a theme in <see cref="Themes.All"/> or <see cref="CustomThemes"/>.</summary>
    public string ThemeId { get; init; } = Theme.DarkId;

    /// <summary>The user's own, in the order they were made.</summary>
    public IReadOnlyList<Theme> CustomThemes { get; init; } = [];

    public Theme Current => Find(ThemeId) ?? Themes.Dark;

    public Theme? Find(string id) => CustomThemes.Concat(Themes.All).FirstOrDefault(t => t.Id == id);

    // Same reason as AudioSettings: records compare lists by reference.
    public bool Equals(AppearanceSettings? other) => other is not null && ThemeId == other.ThemeId && CustomThemes.SequenceEqual(other.CustomThemes);

    public override int GetHashCode() => HashCode.Combine(ThemeId, CustomThemes.Count);
}

public sealed record PluginSettings
{
    public const int MaxInputOverlays = 4;

    /// <summary>Keyboard, mouse and controller overlays drawn into the recording, bottom one first.</summary>
    public IReadOnlyList<InputOverlaySettings> InputOverlays { get; init; } = [];

    // Same reason as AudioSettings: records compare lists by reference.
    public bool Equals(PluginSettings? other) => other is not null && InputOverlays.SequenceEqual(other.InputOverlays);

    public override int GetHashCode() => InputOverlays.Count;
}

public enum InputOverlayShow
{
    /// <summary>Only while a game is recorded, and only reacting while it has the focus.</summary>
    InGames,
    /// <summary>Also on the desktop, so everything typed is visible in clips.</summary>
    Always,
}

public sealed record InputOverlaySettings
{
    public string Id { get; init; } = "";
    public bool Enabled { get; init; } = true;
    /// <summary>See InputOverlayPreset.Id.</summary>
    public string Preset { get; init; } = "";
    /// <summary>File name of the preset's image, for presets that come in several colors. "" = the first one.</summary>
    public string Image { get; init; } = "";
    /// <summary>Position and size as fractions of the picture, see OverlayPlacement.</summary>
    public double CenterX { get; init; } = 0.12;
    public double CenterY { get; init; } = 0.85;
    public double Height { get; init; } = 0.22;
    public double Opacity { get; init; } = 1.0;
    public InputOverlayShow Show { get; init; } = InputOverlayShow.InGames;
    /// <summary>Controller name; "" = whichever was used last.</summary>
    public string Controller { get; init; } = "";
    /// <summary>How that controller is read. The names in <see cref="Controller"/> differ between modes.</summary>
    public ControllerInputMode ControllerMode { get; init; } = ControllerInputMode.Automatic;
    /// <summary>1 to 10: how far the mouse dot swings for the same movement.</summary>
    public int MouseSensitivity { get; init; } = 5;
    /// <summary>Can't be moved or resized on the Preview page. Only the editor looks at it, never the engine.</summary>
    public bool Locked { get; init; }
}

/// <summary>The Windows interface an overlay reads controllers through.</summary>
public enum ControllerInputMode
{
    /// <summary>SDL picks the best way for each controller.</summary>
    Automatic,
    XInput,
    DirectInput,
}

/// <summary>How much of the recording's resolution and frame rate the Preview page shows.</summary>
public enum PreviewMode { Full, Half, Quarter }

public sealed record PreviewSettings
{
    /// <summary>Half by default: plenty to check the picture, and easier on the graphics card while a game runs.</summary>
    public PreviewMode Mode { get; init; } = PreviewMode.Half;
    /// <summary>The Plugins panel next to the picture is open.</summary>
    public bool ShowPlugins { get; init; } = true;
}

public enum CaptureSource
{
    /// <summary>Hook the fullscreen game (or a chosen game). Safest default for privacy: only the game is recorded.</summary>
    Game,
    /// <summary>Capture one application window.</summary>
    Window,
    /// <summary>Capture a whole monitor, including notifications and other windows.</summary>
    Monitor,
}

public sealed record CaptureSettings
{
    public CaptureSource Source { get; init; } = CaptureSource.Game;
    /// <summary>
    /// Game capture only: record the monitor while no game is hooked, so the
    /// buffer is never empty. The UI always shows which of the two is live.
    /// </summary>
    public bool FallbackToMonitor { get; init; } = true;
    public string MonitorId { get; init; } = "";
    /// <summary>win-capture window spec "title:class:exe"; empty = any fullscreen game.</summary>
    public string WindowSpec { get; init; } = "";
    /// <summary>0 automatic, 1 DXGI/BitBlt, 2 Windows Graphics Capture.</summary>
    public int Method { get; init; }
    public bool CaptureCursor { get; init; } = true;
    public bool AntiCheatCompatibleHook { get; init; } = true;
}

public sealed record VideoSettings
{
    /// <summary>Canvas size. 0 = use the captured monitor's native size.</summary>
    public int BaseWidth { get; init; }
    public int BaseHeight { get; init; }
    public int OutputWidth { get; init; } = 1920;
    public int OutputHeight { get; init; } = 1080;
    public int Fps { get; init; } = 60;
    public int AdapterIndex { get; init; }
}

public enum RateControlMode { Cbr, Vbr, Cqp }

/// <summary>Named quality levels; Custom means the encoder values were edited by hand.</summary>
public enum QualityPreset { Low, Medium, High, Max, Custom }

public sealed record EncoderSettings
{
    /// <summary>Empty = pick the best hardware encoder automatically.</summary>
    public string EncoderId { get; init; } = "";
    public QualityPreset QualityPreset { get; init; } = QualityPreset.High;
    public RateControlMode RateControl { get; init; } = RateControlMode.Cbr;
    public int BitrateKbps { get; init; } = 30_000;
    public int Cqp { get; init; } = 20;
    public string Preset { get; init; } = "balanced";
    public int AudioBitrateKbps { get; init; } = 192;
}

public sealed record AudioDeviceSettings
{
    public bool Enabled { get; init; } = true;
    public string DeviceId { get; init; } = "default";
    public double Volume { get; init; } = 1.0;
    public bool Muted { get; init; }
    /// <summary>Microphone only: takes out steady background noise (fans, hum, keyboard) with RNNoise.</summary>
    public bool NoiseSuppression { get; init; }
    /// <summary>Microphone only: silent until you speak, so breathing and room sound between words stay out.</summary>
    public bool NoiseGate { get; init; }
}

/// <summary>Where game sound comes from.</summary>
public enum GameAudioMode
{
    /// <summary>Only the game's own sound, captured from its process (Windows 10 2004+). Works whatever device it plays to.</summary>
    Process,
    /// <summary>Everything playing on an output device (Desktop.DeviceId).</summary>
    Device,
    /// <summary>The game like <see cref="Process"/>, and everything else playing on the PC on a track of its own.</summary>
    Split,
}

public sealed record AudioSettings
{
    public const int MaxApplications = 3;

    /// <summary>Game sound settings. DeviceId is used in Device mode and as the fallback while no game is known.</summary>
    public AudioDeviceSettings Desktop { get; init; } = new();
    public AudioDeviceSettings Microphone { get; init; } = new();
    public GameAudioMode GameAudioMode { get; init; } = GameAudioMode.Process;
    /// <summary>Window specs of apps that each get their own track (e.g. Discord), at most <see cref="MaxApplications"/>.</summary>
    public IReadOnlyList<string> ApplicationWindowSpecs { get; init; } = [];
    /// <summary>
    /// Recording volume per app track (1.0 = as played), keyed by window spec.
    /// Keyed rather than parallel to <see cref="ApplicationWindowSpecs"/> so a
    /// game profile that picks its own app list still finds each app's level.
    /// Missing apps record at 1.0.
    /// </summary>
    public IReadOnlyDictionary<string, double> ApplicationVolumes { get; init; } = new Dictionary<string, double>();

    public double VolumeFor(string windowSpec) => ApplicationVolumes.TryGetValue(windowSpec, out var volume) ? volume : 1.0;

    /// <summary>Schema 1 only (single app track). Read by <see cref="SettingsMigration"/>, never written back.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CaptureApplication { get; init; }
    /// <summary>Schema 1 only. See <see cref="CaptureApplication"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? ApplicationWindowSpec { get; init; }

    // Records compare lists by reference; settings comparisons (restart
    // decisions, dirty checks) need the contents compared.
    public bool Equals(AudioSettings? other) =>
        other is not null && Desktop == other.Desktop && Microphone == other.Microphone &&
        GameAudioMode == other.GameAudioMode && ApplicationWindowSpecs.SequenceEqual(other.ApplicationWindowSpecs) &&
        ApplicationVolumes.Count == other.ApplicationVolumes.Count &&
        ApplicationVolumes.All(pair => other.ApplicationVolumes.TryGetValue(pair.Key, out var v) && v == pair.Value) &&
        CaptureApplication == other.CaptureApplication && ApplicationWindowSpec == other.ApplicationWindowSpec;

    public override int GetHashCode() => HashCode.Combine(Desktop, Microphone, GameAudioMode, ApplicationWindowSpecs.Count);
}

public sealed record ReplaySettings
{
    /// <summary>Length of a normal save, in seconds.</summary>
    public int ClipSeconds { get; init; } = 30;
    /// <summary>Length saved by the second save shortcut. Only counts while <see cref="HotkeySettings.SaveReplaySecond"/> is set.</summary>
    public int SecondClipSeconds { get; init; } = 15;
    /// <summary>How far back "extend" may reach. The RAM buffer is sized by ReplayMath.BufferSeconds.</summary>
    public int ExtensionWindowSeconds { get; init; } = 120;
    /// <summary>Hard cap on replay buffer memory.</summary>
    public int MaxBufferMegabytes { get; init; } = 2048;
    /// <summary>How long the untrimmed dump is kept so a clip can be extended later.</summary>
    public int KeepDumpMinutes { get; init; } = 15;
    public bool StartReplayOnLaunch { get; init; } = true;
}

public sealed record HotkeySettings
{
    public string SaveReplay { get; init; } = "Alt+F10";
    /// <summary>Saves <see cref="ReplaySettings.SecondClipSeconds"/> instead of the normal length. Empty = not used.</summary>
    public string SaveReplaySecond { get; init; } = "";
    public string ToggleReplay { get; init; } = "Ctrl+Alt+F10";
    public string ExtendReplay { get; init; } = "Alt+F11";
    public string Screenshot { get; init; } = "Alt+F12";
    public string Bookmark { get; init; } = "Alt+F9";
    public string ToggleRecording { get; init; } = "Ctrl+Alt+F9";
    public string ToggleOverlay { get; init; } = "Ctrl+Alt+O";
    public string ToggleMic { get; init; } = "Ctrl+Alt+M";
    /// <summary>Puts the newest clip on the clipboard, ready to paste into a chat. Empty = not used.</summary>
    public string ShareLastClip { get; init; } = "";
    /// <summary>Saves a clip from a controller: one button or several held together, like "View+RB". Empty = not used.</summary>
    public string ControllerSave { get; init; } = "";
}

/// <summary>Session recordings (a whole play session in one file) and what's made from their bookmarks.</summary>
public sealed record SessionSettings
{
    /// <summary>How much a bookmark's preview and clip include before the moment it marks.</summary>
    public int BookmarkBeforeSeconds { get; init; } = 20;
    public int BookmarkAfterSeconds { get; init; } = 10;
    /// <summary>Start a session recording when a game is captured and stop it when the game closes. See AutoRecordPolicy.</summary>
    public bool AutoRecord { get; init; }
}

public sealed record StorageSettings
{
    /// <summary>Empty = %USERPROFILE%\Videos\ClipForge.</summary>
    public string LibraryRoot { get; init; } = "";
    /// <summary>0 = unlimited.</summary>
    public long MaxLibraryGigabytes { get; init; }
    public int MinFreeSpaceGigabytes { get; init; } = 5;
    /// <summary>0 = keep forever.</summary>
    public int RetentionDays { get; init; }
    public bool AutoCleanupEnabled { get; init; }
    /// <summary>
    /// A folder, usually on a second drive, that cleanup moves old clips to instead of deleting them. Empty = delete.
    /// Clips there stay in the Library and don't count toward the limits.
    /// </summary>
    public string ArchiveRoot { get; init; } = "";
    /// <summary>Folder layout under the library root. Tokens: {game} {date}.</summary>
    public string FolderPattern { get; init; } = "{game}\\{date}";
    /// <summary>How saved clips are named. Tokens: {game} {date} {time} {length}.</summary>
    public string ClipNamePattern { get; init; } = Library.ClipPathBuilder.DefaultFileNamePattern;
    /// <summary>How screenshots are named. Same tokens; {length} is left out.</summary>
    public string ScreenshotNamePattern { get; init; } = Library.ClipPathBuilder.DefaultFileNamePattern;
    /// <summary>How clips made from a session's bookmarks are named. {kind} is "bookmark" or "highlight".</summary>
    public string BookmarkNamePattern { get; init; } = Library.ClipPathBuilder.DefaultBookmarkNamePattern;
}

public enum ScreenshotFormat { Png, Jpg }

public sealed record ScreenshotSettings
{
    public ScreenshotFormat Format { get; init; } = ScreenshotFormat.Png;
    public int JpegQuality { get; init; } = 92;
    public bool CopyToClipboard { get; init; } = true;
}

public enum OverlayCorner { TopLeft, TopRight, BottomLeft, BottomRight }

public enum OverlaySize { Small, Medium, Large }

/// <summary>
/// Optional local speech-to-text (whisper.cpp). Off until the user turns it
/// on, and useless until they also get a model (see Core/Transcription).
/// </summary>
public sealed record TranscriptionSettings
{
    public bool Enabled { get; init; }
    /// <summary>A <see cref="Transcription.WhisperModels"/> id, or "" for none chosen yet.</summary>
    public string ModelId { get; init; } = "";
    /// <summary>"auto" to detect, or a two-letter code from <see cref="Languages"/>.</summary>
    public string Language { get; init; } = "auto";
    public Transcription.TranscriptionSource Source { get; init; } = Transcription.TranscriptionSource.Microphone;

    /// <summary>The choices offered in Settings (code, name). Whisper knows many more; these cover most players.</summary>
    public static IReadOnlyList<(string Code, string Name)> Languages { get; } =
    [
        ("auto", "Detect automatically"), ("en", "English"), ("es", "Spanish"), ("pt", "Portuguese"), ("fr", "French"),
        ("de", "German"), ("it", "Italian"), ("nl", "Dutch"), ("pl", "Polish"), ("ru", "Russian"), ("tr", "Turkish"),
        ("ar", "Arabic"), ("hi", "Hindi"), ("ja", "Japanese"), ("ko", "Korean"), ("zh", "Chinese"),
    ];
}

public sealed record OverlaySettings
{
    public bool Enabled { get; init; } = true;
    public OverlayCorner Corner { get; init; } = OverlayCorner.TopRight;
    /// <summary>The size before it could be set freely. Still read when <see cref="Scale"/> isn't set.</summary>
    public OverlaySize Size { get; init; } = OverlaySize.Medium;
    /// <summary>How big the overlay is, 1 = its smallest preset. Null = from <see cref="Size"/>.</summary>
    public double? Scale { get; init; }
    /// <summary>
    /// Where the overlay sits when it was dragged there: 0 = left or top edge, 1 = right or bottom edge. Null = in
    /// <see cref="Corner"/>. Picking a corner (or a profile with its own corner) clears these.
    /// </summary>
    public double? PositionX { get; init; }
    public double? PositionY { get; init; }
    /// <summary>How solid the background is, 0.3 to 1. The text always stays fully visible.</summary>
    public double Opacity { get; init; } = 1;
    /// <summary>"#RRGGBB", or empty for the theme's colors.</summary>
    public string BackgroundColor { get; init; } = "";
    public string TextColor { get; init; } = "";
    /// <summary>Keep the status line (replay, mic) on screen. Off = only short messages after an action.</summary>
    public bool ShowStatus { get; init; } = true;
    public bool ShowMic { get; init; } = true;
    /// <summary>Problems such as "no audio" or "recording monitor".</summary>
    public bool ShowWarnings { get; init; } = true;
    /// <summary>Short messages after saving, muting and so on.</summary>
    public bool ShowToasts { get; init; } = true;
    public bool ShowFps { get; init; }
    public int ToastSeconds { get; init; } = 3;
}

public sealed record GeneralSettings
{
    public bool FirstRunCompleted { get; init; }
    public bool MinimizeToTray { get; init; } = true;
    /// <summary>The "still running" notice was shown once, so closing the window stays quiet from now on.</summary>
    public bool TrayNoticeShown { get; init; }
    /// <summary>Plainer look with a shorter Home page. Changes only how the app looks; every feature works the same.</summary>
    public bool SimpleLayout { get; init; }
    /// <summary>Feedback sounds on save, failure and mic mute. They matter most in exclusive fullscreen, where the overlay can't show.</summary>
    public bool PlaySaveSound { get; init; } = true;
    public SoundSettings Sounds { get; init; } = new();
    /// <summary>Feedback sound volume, 0-100. Quiet by default: the sounds play over game audio.</summary>
    public int SoundVolume { get; init; } = 35;
    /// <summary>
    /// Which game profile is used: <see cref="AutomaticProfile"/> picks it from the
    /// game being played, <see cref="NoProfile"/> always uses the defaults,
    /// anything else is the id of one profile chosen by hand.
    /// </summary>
    public string ProfileChoice { get; init; } = AutomaticProfile;
    /// <summary>
    /// After a profile's game closes, how long to keep the profile when going
    /// back to the defaults would restart replay (and empty its buffer), so the
    /// game's last moments can still be saved. 0 = go back at once.
    /// </summary>
    public int ProfileExitGraceSeconds { get; init; } = 60;
    /// <summary>
    /// Sessions "Find loud moments": how many dB above the recording's usual
    /// level a moment must be to be suggested. Lower finds more (and more
    /// noise). Picked on the Sessions page; see LoudMoments.
    /// </summary>
    public int LoudMomentThresholdDb { get; init; } = DefaultLoudMomentThresholdDb;

    public const int DefaultLoudMomentThresholdDb = 10;

    public const string AutomaticProfile = "";
    public const string NoProfile = "none";
}

/// <summary>
/// Per-event sound choice: "" = built-in sound, "none" = silent, otherwise the
/// path of a .wav/.mp3/.wma file the user picked.
/// </summary>
public sealed record SoundSettings
{
    public const string BuiltIn = "";
    public const string Silent = "none";
    public static readonly IReadOnlyList<string> AllowedExtensions = [".wav", ".mp3", ".wma"];

    public string ClipSaved { get; init; } = BuiltIn;
    public string SaveFailed { get; init; } = BuiltIn;
    public string MicMuted { get; init; } = BuiltIn;
    public string MicUnmuted { get; init; } = BuiltIn;
}
