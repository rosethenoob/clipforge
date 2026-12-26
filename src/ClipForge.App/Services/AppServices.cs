using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ClipForge.Core;
using ClipForge.Core.Editing;
using ClipForge.Core.Engine;
using ClipForge.Core.Library;
using ClipForge.Core.Plugins;
using ClipForge.Core.Media;
using ClipForge.Core.Replay;
using ClipForge.Core.Settings;
using ClipForge.Data;

namespace ClipForge.App.Services;

/// <summary>
/// Composition root: creates every long-lived service once and owns their
/// lifetime. Views and view models receive what they need from here instead
/// of reaching for globals.
/// </summary>
public sealed class AppServices : IAsyncDisposable
{
    private readonly SettingsStore _settingsStore;
    private readonly ProfileStore _profileStore;

    public AppPaths Paths { get; }
    /// <summary>
    /// The settings IN USE: the defaults with the active game profile applied.
    /// Everything that records, saves or shows values reads this.
    /// </summary>
    public AppSettings Settings { get; private set; }
    /// <summary>The defaults as saved in settings.json, without any profile. The Settings page edits these.</summary>
    public AppSettings GlobalSettings { get; private set; }
    public IReadOnlyList<GameProfile> Profiles { get; private set; } = [];
    /// <summary>The profile applied to <see cref="Settings"/>, or null for the defaults.</summary>
    public GameProfile? ActiveProfile { get; private set; }
    /// <summary>The game whose executable picked <see cref="ActiveProfile"/> (automatic choice only).</summary>
    public string ActiveProfileReason { get; private set; } = "";
    public IReadOnlyList<string> StartupNotes { get; }
    /// <summary>
    /// True when the index is new or was rebuilt after corruption, so the
    /// library folders must be scanned to (re)discover existing clips, e.g.
    /// after a reinstall or when the data folder was reset.
    /// </summary>
    public bool LibraryNeedsScan { get; }

    /// <summary>
    /// Fresh install: no settings file existed, so the setup wizard opens.
    /// Installs from before the wizard existed are marked as set up instead,
    /// so nobody is walked through setup they've already done by hand.
    /// </summary>
    public bool NeedsFirstRun { get; private set; }

    /// <summary>True when a corrupt index was quarantined and replaced at startup.</summary>
    public bool DatabaseWasRebuilt { get; }
    public Database Database { get; }
    public ClipRepository Clips { get; }
    public SessionRepository Sessions { get; }
    /// <summary>Starts and stops session recordings. Screens go through <see cref="ClipActions"/>, which also tells the user.</summary>
    public SessionRecorder Recorder { get; }
    /// <summary>Saved edits. One instance for everyone, because it remembers what it read.</summary>
    public EditProjectStore Edits { get; }
    /// <summary>Adds, renames, marks and removes files. <see cref="Clips"/> is for looking things up.</summary>
    public ClipLibrary Library { get; }
    public MediaTools? Media { get; }
    /// <summary>Single-audio-track copies so the in-app players have sound.</summary>
    public PlayableMedia Playable { get; }
    public ShareCopies ShareCopies { get; }
    /// <summary>Opt-in local speech-to-text; inert until the user turns it on and gets a model.</summary>
    public TranscriptionService Transcription { get; }
    /// <summary>New versions of ClipForge.</summary>
    public UpdateService Updates { get; }
    /// <summary>Windows' default speakers or mic changed, or a sound device came or went.</summary>
    public AudioDeviceWatcher AudioDevices { get; } = new();
    /// <summary>Copies that fit under an upload limit.</summary>
    public ShareService Share { get; }
    public string EnginePath { get; }
    public EngineSupervisor Engine { get; }
    /// <summary>Input Overlay presets. Read in the background at startup; <see cref="OverlayPresetsLoaded"/> says when that's done.</summary>
    public InputOverlayPresets OverlayPresets { get; }
    public Task OverlayPresetsLoaded { get; }
    public ClipSavePipeline? Pipeline { get; }
    public ReplaySaveCoordinator? Replay { get; }
    public HotkeyManager Hotkeys { get; }
    /// <summary>The controller save shortcut, and what's held right now for recording one in Settings.</summary>
    public ControllerShortcuts Controller { get; }
    public FeedbackSounds Sounds { get; } = new();
    /// <summary>Points the game sound track at the running game (Process mode).</summary>
    public GameAudioTracker GameAudio { get; }
    /// <summary>Watches for an enabled game or mic source that stays silent.</summary>
    public SilenceMonitor Silence { get; } = new();
    /// <summary>Set by the app at startup (it needs the UI thread); null in tests.</summary>
    public CaptureWatcher? CaptureWatcher { get; set; }
    public IReadOnlyList<HotkeyRegistrationProblem> HotkeyProblems { get; private set; } = [];

    /// <summary>Raised on the UI thread after settings were saved and applied.</summary>
    public event Action? SettingsChanged;

    /// <summary>
    /// Settings shows the overlay as it's being changed, before Save. Null puts back the saved look. The overlay
    /// window listens; nothing is written to disk.
    /// </summary>
    public event Action<Core.Settings.OverlaySettings?>? OverlayPreviewChanged;

    public void PreviewOverlay(Core.Settings.OverlaySettings? settings) => OverlayPreviewChanged?.Invoke(settings);

    /// <summary>Raised (any thread) when library rows were added/changed/removed.</summary>
    public event Action? LibraryChanged;

    public AppServices()
    {
        Paths = AppPaths.Resolve(AppContext.BaseDirectory);
        Paths.EnsureCreated();

        _settingsStore = new SettingsStore(Paths.SettingsFile);
        var hadSettings = File.Exists(Paths.SettingsFile);
        var loaded = _settingsStore.Load();
        GlobalSettings = loaded.Settings;
        NeedsFirstRun = !GlobalSettings.General.FirstRunCompleted && !hadSettings;
        if (!GlobalSettings.General.FirstRunCompleted && hadSettings)
        {
            GlobalSettings = GlobalSettings with { General = GlobalSettings.General with { FirstRunCompleted = true } };
            _settingsStore.Save(GlobalSettings);
        }
        _profileStore = new ProfileStore(Paths.ProfilesDirectory);
        var profiles = _profileStore.LoadAll();
        Profiles = profiles.Profiles;
        // A hand-picked profile is used from the start; an automatic one waits
        // for ProfileSwitcher to see the game.
        ActiveProfile = Profiles.FirstOrDefault(p => p.Id == GlobalSettings.General.ProfileChoice);
        Settings = Effective();
        StartupNotes = [.. loaded.Notes, .. profiles.Notes];

        Database = new Database(Paths.DatabaseFile);
        var isNewDatabase = !File.Exists(Paths.DatabaseFile);
        DatabaseWasRebuilt = Database.Initialize();
        LibraryNeedsScan = DatabaseWasRebuilt || isNewDatabase;
        Clips = new ClipRepository(Database);
        Sessions = new SessionRepository(Database);

        Media = MediaTools.Locate(AppContext.BaseDirectory, bundledOnly: AdministratorSetup.IsElevated);
        Edits = new EditProjectStore(Path.Combine(Paths.DataRoot, "edits"));
        Library = new ClipLibrary(Clips, Edits, Paths.ThumbnailDirectory, Media, RecycleBin.Send);
        Playback.FlyleafEngine.Log = Log;
        Playable = new PlayableMedia(Path.Combine(Paths.DataRoot, "cache", "playable"), Media);
        ShareCopies = new ShareCopies(Path.Combine(Paths.DataRoot, "cache", "share"), Playable);
        Transcription = new TranscriptionService(this);
        Share = new ShareService(this);
        Task.Run(() =>
        {
            Playable.Prune();
            ShareCopies.Prune();
        });
        EnginePath = LocateEngine();
        Engine = new EngineSupervisor(EnginePath, Paths.DataRoot, Paths.ReplayCacheDirectory);
        Controller = new ControllerShortcuts(Engine);
        OverlayPresets = new InputOverlayPresets(LocateBundled(@"plugins\input-overlay\presets"), Paths.InputOverlayPresetDirectory);
        OverlayPresetsLoaded = Task.Run(OverlayPresets.Refresh);
        _ = ApplyInputOverlaysAsync();
        if (Media is not null)
        {
            Pipeline = new ClipSavePipeline(Media, Clips, Library);
            Replay = new ReplaySaveCoordinator(Engine, Pipeline);
        }
        Recorder = new SessionRecorder(Engine, Sessions, Clips, Library, Log);
        Hotkeys = new HotkeyManager();
        GameAudio = new GameAudioTracker(this);
        // Levels arrive 10 times a second on the engine reader thread, which is
        // the only writer of Silence; the UI only reads its two flags.
        Engine.LevelsReceived += levels =>
        {
            if (Engine.ReplayActive)
                Silence.Update(levels, Settings.Audio.Desktop.Enabled, Settings.Audio.Microphone.Enabled && !Engine.MicMuted, DateTime.UtcNow);
            else
                Silence.Reset();
        };
        Updates = new UpdateService(this);
        Sounds.CustomSoundFailed += message => Clips.LogActivity("sound", message);

        // Persist migrated settings right away, so the file on disk says what
        // the app actually uses (e.g. after the v2 switch to game capture).
        if (loaded.WasMigrated)
            _settingsStore.Save(GlobalSettings);
    }

    /// <summary>What to tell the user about a failure. An error the text can't explain goes in the log in full.</summary>
    public string Describe(Exception error)
    {
        var text = ErrorText.For(error, out var isExplained);
        if (!isExplained)
            Log(error.ToString());
        return text;
    }

    /// <summary>Adds a line to today's app log, which Diagnostics links to. Never throws.</summary>
    public void Log(string message) => Log(Paths.LogDirectory, message);

    internal static void Log(string directory, string message)
    {
        try
        {
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, $"app-{DateTime.Now:yyyy-MM-dd}.log"), $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public string LibraryRoot =>
        string.IsNullOrWhiteSpace(Settings.Storage.LibraryRoot) ? Paths.DefaultLibraryRoot : Settings.Storage.LibraryRoot;

    /// <summary>The clip folder of the default settings, ignoring any profile.</summary>
    public string LibraryRootDefault =>
        string.IsNullOrWhiteSpace(GlobalSettings.Storage.LibraryRoot) ? Paths.DefaultLibraryRoot : GlobalSettings.Storage.LibraryRoot;

    private bool _hotkeysSuspended;

    /// <summary>Turns every global shortcut off while a shortcut box records keys. See <see cref="Views.HotkeyCapture"/>.</summary>
    public void SuspendHotkeys()
    {
        _hotkeysSuspended = true;
        Hotkeys.Apply(new Dictionary<HotkeyAction, string>());
        Controller.Apply("");
    }

    public void ResumeHotkeys()
    {
        _hotkeysSuspended = false;
        ApplyHotkeys();
    }

    public void ApplyHotkeys()
    {
        if (_hotkeysSuspended)
            return; // a profile switched meanwhile; ResumeHotkeys picks up its shortcuts
        var keys = Settings.Hotkeys;
        HotkeyProblems = Hotkeys.Apply(new Dictionary<HotkeyAction, string>
        {
            [HotkeyAction.SaveReplay] = keys.SaveReplay,
            [HotkeyAction.SaveReplaySecond] = keys.SaveReplaySecond,
            [HotkeyAction.ToggleReplay] = keys.ToggleReplay,
            [HotkeyAction.ExtendReplay] = keys.ExtendReplay,
            [HotkeyAction.Screenshot] = keys.Screenshot,
            [HotkeyAction.Bookmark] = keys.Bookmark,
            [HotkeyAction.ToggleRecording] = keys.ToggleRecording,
            [HotkeyAction.ToggleOverlay] = keys.ToggleOverlay,
            [HotkeyAction.ToggleMic] = keys.ToggleMic,
            [HotkeyAction.ShareLastClip] = keys.ShareLastClip,
        });
        Controller.Apply(keys.ControllerSave);
    }

    /// <summary>
    /// Validates, persists and applies new DEFAULT settings (what the Settings
    /// page edits). Persisted first so a failed engine apply never loses the
    /// user's choices. The active profile still wins where it overrides.
    /// </summary>
    /// <returns>Notes about values that were corrected.</returns>
    public async Task<IReadOnlyList<string>> UpdateSettingsAsync(AppSettings next)
    {
        var (validated, corrections) = SettingsValidator.Validate(next);
        _settingsStore.Save(validated);
        GlobalSettings = validated;
        // A hand-picked profile (or "defaults only") takes effect now. In
        // automatic mode the current profile stays until ProfileSwitcher
        // looks at the game again, at most a couple of seconds later.
        var choice = validated.General.ProfileChoice;
        if (choice != GeneralSettings.AutomaticProfile && ActiveProfile?.Id != choice)
        {
            ActiveProfile = Profiles.FirstOrDefault(p => p.Id == choice);
            ActiveProfileReason = "";
        }
        await ApplyEffectiveAsync();
        return corrections;
    }

    /// <summary>
    /// Changes a value IN USE (e.g. the clip length on Home, the overlay
    /// hotkey). When the active profile overrides that value the profile
    /// changes; otherwise the defaults do. See <see cref="ProfileResolver.Split"/>.
    /// </summary>
    public async Task ChangeSettingsInUseAsync(Func<AppSettings, AppSettings> change)
    {
        var edited = change(Settings);
        if (ActiveProfile is not { } profile)
        {
            await UpdateSettingsAsync(edited);
            return;
        }
        var (global, overrides) = ProfileResolver.Split(edited, GlobalSettings, profile.Overrides);
        if (overrides != profile.Overrides)
            SaveProfileFile(profile with { Overrides = overrides });
        await UpdateSettingsAsync(global);
    }

    /// <summary>
    /// Makes <paramref name="profile"/> (null = defaults) the one in use and
    /// applies it. <paramref name="reason"/> is the game that picked it.
    /// </summary>
    /// <exception cref="EngineCommandException">The engine refused the profile. The one before it is still in use.</exception>
    public async Task ActivateProfileAsync(GameProfile? profile, string reason = "")
    {
        if (ActiveProfile?.Id == profile?.Id && ActiveProfileReason == reason)
            return;
        var previous = (ActiveProfile, ActiveProfileReason);
        ActiveProfile = profile;
        ActiveProfileReason = reason;
        try
        {
            await ApplyEffectiveAsync();
        }
        catch (EngineCommandException) when (ActiveProfile?.Id == profile?.Id) // the user may have picked another one meanwhile
        {
            // The engine went back to what it had. Clips would otherwise be filed and labeled by a profile that isn't in use.
            (ActiveProfile, ActiveProfileReason) = previous;
            Settings = Effective();
            ApplyHotkeys();
            SettingsChanged?.Invoke();
            throw;
        }
    }

    /// <summary>True if switching to <paramref name="profile"/> would restart capture (and drop the replay buffer).</summary>
    public bool ProfileSwitchRestartsCapture(GameProfile? profile) =>
        EngineCommands.NeedsPipelineRestart(Settings, ProfileResolver.Apply(GlobalSettings, profile));

    /// <summary>Adds or replaces a profile (sanitised first) and re-applies it if it's in use.</summary>
    /// <returns>Notes about values that were corrected.</returns>
    public async Task<IReadOnlyList<string>> SaveProfileAsync(GameProfile profile)
    {
        var (clean, notes) = ProfileResolver.Sanitize(profile);
        SaveProfileFile(clean);
        if (ActiveProfile?.Id == clean.Id)
            await ApplyEffectiveAsync();
        else
            SettingsChanged?.Invoke();
        return notes;
    }

    public async Task DeleteProfileAsync(GameProfile profile)
    {
        _profileStore.Delete(profile.Id);
        Profiles = Profiles.Where(p => p.Id != profile.Id).ToList();
        if (GlobalSettings.General.ProfileChoice == profile.Id)
        {
            var global = GlobalSettings with { General = GlobalSettings.General with { ProfileChoice = GeneralSettings.AutomaticProfile } };
            _settingsStore.Save(global);
            GlobalSettings = global;
        }
        if (ActiveProfile?.Id == profile.Id)
            ActiveProfile = null;
        await ApplyEffectiveAsync();
    }

    private void SaveProfileFile(GameProfile profile)
    {
        _profileStore.Save(profile);
        Profiles = Profiles.Where(p => p.Id != profile.Id).Append(profile)
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (ActiveProfile?.Id == profile.Id)
            ActiveProfile = profile;
    }

    private AppSettings Effective()
    {
        // Validate the combination too: a profile value is clamped on its own,
        // but e.g. a profile clip length can still exceed the default buffer cap.
        var (effective, _) = SettingsValidator.Validate(ProfileResolver.Apply(GlobalSettings, ActiveProfile));
        return effective;
    }

    private async Task ApplyEffectiveAsync()
    {
        Settings = Effective();
        ApplyHotkeys();
        try
        {
            await Engine.ApplySettingsAsync(Settings);
            await ApplyInputOverlaysAsync();
        }
        finally
        {
            SettingsChanged?.Invoke();
        }
    }

    /// <summary>
    /// Sends the input overlays to the engine: the saved ones, or <paramref name="unsaved"/> while one is being
    /// dragged, so it moves live without writing the settings file for every step.
    /// </summary>
    /// <returns>Ids of overlays whose image couldn't be loaded.</returns>
    public async Task<IReadOnlyList<string>> ApplyInputOverlaysAsync(PluginSettings? unsaved = null)
    {
        await OverlayPresetsLoaded;
        return await Engine.SetInputOverlaysAsync(EngineCommands.InputOverlays(unsaved ?? Settings.Plugins, OverlayPresets));
    }

    public void NotifyLibraryChanged() => LibraryChanged?.Invoke();

    /// <summary>Records that setup was finished or skipped, so the wizard doesn't open again by itself.</summary>
    public async Task CompleteFirstRunAsync()
    {
        NeedsFirstRun = false;
        if (!GlobalSettings.General.FirstRunCompleted)
            await UpdateSettingsAsync(GlobalSettings with { General = GlobalSettings.General with { FirstRunCompleted = true } });
    }

    /// <summary>Remembers that the "still running" notice was shown. Only a flag, so nothing needs applying.</summary>
    public void MarkTrayNoticeShown()
    {
        GlobalSettings = GlobalSettings with { General = GlobalSettings.General with { TrayNoticeShown = true } };
        Settings = Settings with { General = Settings.General with { TrayNoticeShown = true } };
        _settingsStore.Save(GlobalSettings);
    }

    /// <summary>Saves the theme and puts it on. Goes past <see cref="UpdateSettingsAsync"/>, because the capture engine has nothing to do with it.</summary>
    public void UpdateAppearance(AppearanceSettings appearance)
    {
        var (validated, _) = SettingsValidator.Validate(GlobalSettings with { Appearance = appearance });
        _settingsStore.Save(validated);
        GlobalSettings = validated;
        Settings = Settings with { Appearance = validated.Appearance };
        SettingsChanged?.Invoke();
    }

    /// <summary>Saves the choices about updates. Like the theme, they have nothing to do with capture.</summary>
    /// <exception cref="IOException">The settings file can't be written; the old choice stays.</exception>
    public void ChangeUpdateSettings(UpdateSettings updates)
    {
        var (validated, _) = SettingsValidator.Validate(GlobalSettings with { Updates = updates });
        _settingsStore.Save(validated);
        GlobalSettings = validated;
        Settings = Settings with { Updates = validated.Updates };
        SettingsChanged?.Invoke();
    }

    /// <summary>False while a restore could cut off a save or a recording: it may restart capture.</summary>
    public bool CanRestoreSettings => !Engine.RecordingActive && Replay?.Pending is null or 0;

    /// <summary>
    /// Replaces all settings and game profiles with a backup's. The setup in use is written to
    /// <see cref="AppPaths.BackupDirectory"/> first, so a restore can be undone with another restore.
    /// </summary>
    /// <returns>Notes about values that couldn't be used as they were.</returns>
    public async Task<IReadOnlyList<string>> RestoreSettingsAsync(SettingsBackup.Contents backup)
    {
        Directory.CreateDirectory(Paths.BackupDirectory);
        SettingsBackup.Write(Path.Combine(Paths.BackupDirectory, $"before-restore-{DateTime.Now:yyyyMMdd-HHmmss}.json"),
            GlobalSettings, Profiles, DateTime.UtcNow);

        var notes = new List<string>(backup.Notes);
        // A backup from another PC can name a drive this one doesn't have. Every save would fail.
        bool DriveExists(string folder)
        {
            if (folder.Length == 0 || Directory.Exists(Path.GetPathRoot(folder)))
                return true;
            notes.Add($"The clip folder {folder} is on a drive this PC doesn't have, so it wasn't used.");
            return false;
        }

        // New files first, then the leftovers: a failure in between leaves too many profiles, never too few.
        var profiles = backup.Profiles
            .Select(p => p.Overrides.LibraryRoot is { } root && !DriveExists(root) ? p with { Overrides = p.Overrides with { LibraryRoot = null } } : p)
            .ToList();
        foreach (var profile in profiles)
            _profileStore.Save(profile);
        foreach (var old in Profiles.Where(p => profiles.All(kept => kept.Id != p.Id)))
            _profileStore.Delete(old.Id);
        Profiles = profiles.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        ActiveProfile = Profiles.FirstOrDefault(p => p.Id == ActiveProfile?.Id);

        var settings = backup.Settings;
        if (!DriveExists(settings.Storage.LibraryRoot))
            settings = settings with { Storage = settings.Storage with { LibraryRoot = GlobalSettings.Storage.LibraryRoot } };
        notes.AddRange(await UpdateSettingsAsync(settings with
        {
            // These describe this PC, not a preference.
            General = settings.General with { FirstRunCompleted = true, TrayNoticeShown = GlobalSettings.General.TrayNoticeShown },
        }));
        return notes;
    }

    /// <summary>
    /// Finds the engine: packaged layout first ("engine\bin\64bit" next to the
    /// exe), then the development build in third_party\obs-dist.
    /// </summary>
    private static string LocateEngine()
    {
        const string relative = @"bin\64bit\clipforge-engine.exe";
        var packaged = Path.Combine(AppContext.BaseDirectory, "engine", relative);
        if (File.Exists(packaged))
            return packaged;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "third_party", "obs-dist", relative);
            if (File.Exists(candidate))
                return candidate;
        }
        return packaged; // reported as missing by EngineClient
    }

    /// <summary>A folder that ships next to the exe, or the one in the source tree for development builds.</summary>
    private static string LocateBundled(string relative)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, relative);
            if (Directory.Exists(candidate))
                return candidate;
        }
        return Path.Combine(AppContext.BaseDirectory, relative); // missing: the list of presets is just empty
    }

    public async ValueTask DisposeAsync()
    {
        Transcription.CancelAll();
        await Updates.ShutDownAsync();
        await Share.ShutDownAsync();
        Hotkeys.Dispose();
        Controller.Dispose();
        GameAudio.Dispose();
        AudioDevices.Dispose();
        Replay?.Dispose();
        await Engine.DisposeAsync();
    }
}
