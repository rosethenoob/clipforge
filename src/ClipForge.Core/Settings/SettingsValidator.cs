using ClipForge.Core.Appearance;

namespace ClipForge.Core.Settings;

/// <summary>
/// Clamps a possibly hand-edited or corrupted settings file into a safe range.
/// Never throws: an invalid value is replaced with the nearest valid one and a
/// human-readable note is returned so the UI can tell the user what changed.
/// </summary>
public static class SettingsValidator
{
    public static readonly IReadOnlyList<int> SupportedFps = [30, 60, 120];

    public static (AppSettings Settings, IReadOnlyList<string> Corrections) Validate(AppSettings input)
    {
        input = SettingsMigration.Migrate(input);
        var corrections = new List<string>();

        int Clamp(int value, int min, int max, string what)
        {
            if (value >= min && value <= max)
                return value;
            var fixedValue = Math.Clamp(value, min, max);
            corrections.Add($"{what} was {value}; using {fixedValue}.");
            return fixedValue;
        }

        var replay = input.Replay with
        {
            ClipSeconds = Clamp(input.Replay.ClipSeconds, 5, 1200, "Clip length"),
            SecondClipSeconds = Clamp(input.Replay.SecondClipSeconds, 5, 1200, "Second clip length"),
            ExtensionWindowSeconds = Clamp(input.Replay.ExtensionWindowSeconds, 0, 1800, "Extension window"),
            MaxBufferMegabytes = Clamp(input.Replay.MaxBufferMegabytes, 128, 16384, "Replay memory limit"),
            KeepDumpMinutes = Clamp(input.Replay.KeepDumpMinutes, 0, 240, "Extension cache time"),
        };

        var fps = SupportedFps.Contains(input.Video.Fps) ? input.Video.Fps : 60;
        if (fps != input.Video.Fps)
            corrections.Add($"Frame rate {input.Video.Fps} isn't supported; using 60.");

        var video = input.Video with
        {
            Fps = fps,
            OutputWidth = EvenDimension(Clamp(input.Video.OutputWidth, 640, 7680, "Output width")),
            OutputHeight = EvenDimension(Clamp(input.Video.OutputHeight, 360, 4320, "Output height")),
            BaseWidth = input.Video.BaseWidth == 0 ? 0 : EvenDimension(Clamp(input.Video.BaseWidth, 640, 7680, "Canvas width")),
            BaseHeight = input.Video.BaseHeight == 0 ? 0 : EvenDimension(Clamp(input.Video.BaseHeight, 360, 4320, "Canvas height")),
            AdapterIndex = Clamp(input.Video.AdapterIndex, 0, 15, "Graphics adapter"),
        };

        var encoder = input.Encoder with
        {
            BitrateKbps = Clamp(input.Encoder.BitrateKbps, 1000, 200_000, "Video bitrate"),
            Cqp = Clamp(input.Encoder.Cqp, 1, 51, "Quality level"),
            AudioBitrateKbps = Clamp(input.Encoder.AudioBitrateKbps, 64, 320, "Audio bitrate"),
            Preset = input.Encoder.Preset is "quality" or "balanced" or "speed" ? input.Encoder.Preset : "balanced",
        };

        var audio = input.Audio with
        {
            Desktop = ClampVolume(input.Audio.Desktop),
            Microphone = ClampVolume(input.Audio.Microphone),
            ApplicationWindowSpecs = input.Audio.ApplicationWindowSpecs
                .Where(spec => !string.IsNullOrWhiteSpace(spec))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(AudioSettings.MaxApplications)
                .ToList(),
            ApplicationVolumes = input.Audio.ApplicationVolumes
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Key))
                .ToDictionary(pair => pair.Key, pair => double.IsFinite(pair.Value) ? Math.Clamp(pair.Value, 0.0, 2.0) : 1.0),
        };

        var seenOverlays = new HashSet<string>();
        var plugins = input.Plugins with
        {
            InputOverlays = input.Plugins.InputOverlays
                .Where(o => o is not null && !string.IsNullOrWhiteSpace(o.Preset))
                .Take(PluginSettings.MaxInputOverlays)
                // The id ties the editor and engine errors to an overlay, so it has to exist and be unique.
                .Select(o => ValidOverlay(o) with { Id = !string.IsNullOrWhiteSpace(o.Id) && seenOverlays.Add(o.Id) ? o.Id : Guid.NewGuid().ToString("N") })
                .ToList(),
        };

        var capture = input.Capture with { Method = Clamp(input.Capture.Method, 0, 2, "Capture method") };

        var libraryRoot = input.Storage.LibraryRoot?.Trim() ?? "";
        if (libraryRoot.Length > 0 && !Path.IsPathFullyQualified(libraryRoot))
        {
            corrections.Add($"The clips folder \"{libraryRoot}\" isn't a full path, like D:\\Clips, so the default folder is used.");
            libraryRoot = "";
        }

        var archiveRoot = input.Storage.ArchiveRoot?.Trim() ?? "";
        if (archiveRoot.Length > 0 && !Path.IsPathFullyQualified(archiveRoot))
        {
            corrections.Add($"The folder for old clips \"{archiveRoot}\" isn't a full path, like E:\\Old clips, so cleanup deletes instead.");
            archiveRoot = "";
        }
        else if (archiveRoot.Length > 0 && libraryRoot.Length > 0 && (Library.ClipPathBuilder.IsUnderRoot(libraryRoot, archiveRoot) || Library.ClipPathBuilder.IsUnderRoot(archiveRoot, libraryRoot)))
        {
            // Inside the clips folder, moved clips would still count toward its limits and be moved again forever.
            corrections.Add("The folder for old clips can't be inside the clips folder, or the other way round, so cleanup deletes instead.");
            archiveRoot = "";
        }

        var storage = input.Storage with
        {
            LibraryRoot = libraryRoot,
            ArchiveRoot = archiveRoot,
            MinFreeSpaceGigabytes = Clamp(input.Storage.MinFreeSpaceGigabytes, 1, 1000, "Minimum free space"),
            RetentionDays = Clamp(input.Storage.RetentionDays, 0, 3650, "Retention period"),
            MaxLibraryGigabytes = Math.Clamp(input.Storage.MaxLibraryGigabytes, 0, 100_000),
            FolderPattern = string.IsNullOrWhiteSpace(input.Storage.FolderPattern) ? "{game}\\{date}" : input.Storage.FolderPattern,
            ClipNamePattern = UsablePattern(input.Storage.ClipNamePattern, Library.ClipPathBuilder.DefaultFileNamePattern),
            ScreenshotNamePattern = UsablePattern(input.Storage.ScreenshotNamePattern, Library.ClipPathBuilder.DefaultFileNamePattern),
            BookmarkNamePattern = UsablePattern(input.Storage.BookmarkNamePattern, Library.ClipPathBuilder.DefaultBookmarkNamePattern),
        };

        var sessions = input.Sessions with
        {
            // At least a second before, so a bookmark never makes an empty clip.
            BookmarkBeforeSeconds = Clamp(input.Sessions.BookmarkBeforeSeconds, 1, 600, "Time before a bookmark"),
            BookmarkAfterSeconds = Clamp(input.Sessions.BookmarkAfterSeconds, 0, 600, "Time after a bookmark"),
        };

        var general = input.General with
        {
            Sounds = ValidateSounds(input.General.Sounds),
            SoundVolume = Clamp(input.General.SoundVolume, 0, 100, "Sound volume"),
            ProfileExitGraceSeconds = Clamp(input.General.ProfileExitGraceSeconds, 0, 600, "Wait after a game closes"),
            LoudMomentThresholdDb = Clamp(input.General.LoudMomentThresholdDb, 3, 30, "Loud moments sensitivity"),
        };

        var screenshots = input.Screenshots with
        {
            JpegQuality = Clamp(input.Screenshots.JpegQuality, 10, 100, "JPEG quality"),
        };

        // An unknown model id (renamed upstream, hand-edited file) means "none
        // chosen", and an unknown language falls back to detection.
        var transcription = input.Transcription with
        {
            ModelId = Transcription.WhisperModels.Find(input.Transcription.ModelId)?.Id ?? "",
            Language = TranscriptionSettings.Languages.Any(l => l.Code == input.Transcription.Language) ? input.Transcription.Language : "auto",
            Source = Enum.IsDefined(input.Transcription.Source) ? input.Transcription.Source : Transcription.TranscriptionSource.Microphone,
        };

        var validated = input with
        {
            Transcription = transcription,
            Replay = replay,
            Video = video,
            Encoder = encoder,
            Audio = audio,
            Capture = capture,
            Storage = storage,
            Screenshots = screenshots,
            General = general,
            Preview = input.Preview with { Mode = Enum.IsDefined(input.Preview.Mode) ? input.Preview.Mode : PreviewMode.Half },
            Plugins = plugins,
            Sessions = sessions,
            Appearance = ValidAppearance(input.Appearance),
            // A value from a newer version or a hand edit must not turn into "download by itself".
            Updates = input.Updates with { Mode = Enum.IsDefined(input.Updates.Mode) ? input.Updates.Mode : UpdateMode.Notify },
            Overlay = OverlayLayout.Valid(input.Overlay ?? new OverlaySettings()),
            // A controller shortcut that can't be read is dropped rather than half-used.
            Hotkeys = input.Hotkeys.ControllerSave.Length == 0 || ClipForge.Core.Hotkeys.ControllerGesture.TryParse(input.Hotkeys.ControllerSave, out _)
                ? input.Hotkeys
                : input.Hotkeys with { ControllerSave = "" },
        };
        return (validated, corrections);
    }

    /// <summary>A custom theme with a color that isn't one falls back to Dark Mode's color for that part, so the rest of it survives.</summary>
    private static AppearanceSettings ValidAppearance(AppearanceSettings appearance)
    {
        static string Color(string? value, string fallback) => ThemeColor.TryParse(value, out var color) ? color.ToHex() : fallback;
        var taken = Themes.All.Select(t => t.Id).ToHashSet();
        var dark = Themes.Dark;
        var custom = appearance.CustomThemes.Where(t => t is not null).Take(AppearanceSettings.MaxCustomThemes)
            .Select(t => new Theme(
                !string.IsNullOrWhiteSpace(t.Id) && taken.Add(t.Id) ? t.Id : Guid.NewGuid().ToString("N"),
                string.IsNullOrWhiteSpace(t.Name) ? "My theme" : t.Name.Trim() is { Length: > AppearanceSettings.MaxNameLength } name ? name[..AppearanceSettings.MaxNameLength] : t.Name.Trim(),
                Color(t.Background, dark.Background), Color(t.Primary, dark.Primary), Color(t.Secondary, dark.Secondary), Color(t.Tertiary, dark.Tertiary),
                Enum.IsDefined(t.Corners) ? t.Corners : ThemeCorners.Rounded))
            .ToList();
        var validated = appearance with { CustomThemes = custom };
        return validated with { ThemeId = validated.Current.Id };
    }

    // The preset and image names aren't checked here: they're only ever looked
    // up in the list of installed presets, see InputOverlayPresets.
    private static InputOverlaySettings ValidOverlay(InputOverlaySettings overlay)
    {
        static double Fraction(double value, double min, double fallback) => double.IsFinite(value) ? Math.Clamp(value, min, 1.0) : fallback;
        var defaults = new InputOverlaySettings();
        return overlay with
        {
            Image = overlay.Image ?? "",
            Controller = overlay.Controller ?? "",
            ControllerMode = Enum.IsDefined(overlay.ControllerMode) ? overlay.ControllerMode : ControllerInputMode.Automatic,
            CenterX = Fraction(overlay.CenterX, 0, defaults.CenterX),
            CenterY = Fraction(overlay.CenterY, 0, defaults.CenterY),
            Height = Fraction(overlay.Height, Plugins.OverlayPlacement.MinHeight, defaults.Height),
            Opacity = Fraction(overlay.Opacity, 0.1, defaults.Opacity),
            Show = Enum.IsDefined(overlay.Show) ? overlay.Show : InputOverlayShow.InGames,
            MouseSensitivity = Math.Clamp(overlay.MouseSensitivity, 1, 10),
        };
    }

    // A custom sound must be a file with a supported extension; anything else
    // (hand-edited junk, a folder) quietly becomes the built-in sound. A file
    // that's missing at play time is handled by the player, not here, so an
    // unplugged drive doesn't erase the user's choice.
    private static SoundSettings ValidateSounds(SoundSettings sounds)
    {
        static string Check(string? value) =>
            value is null or SoundSettings.BuiltIn or SoundSettings.Silent ? value ?? SoundSettings.BuiltIn
            : SoundSettings.AllowedExtensions.Contains(Path.GetExtension(value).ToLowerInvariant()) && Path.IsPathFullyQualified(value)
                ? value
                : SoundSettings.BuiltIn;
        return new SoundSettings
        {
            ClipSaved = Check(sounds.ClipSaved),
            SaveFailed = Check(sounds.SaveFailed),
            MicMuted = Check(sounds.MicMuted),
            MicUnmuted = Check(sounds.MicUnmuted),
        };
    }

    private static int EvenDimension(int value) => value & ~1;

    private static string UsablePattern(string? pattern, string fallback) =>
        pattern is not null && Library.ClipPathBuilder.CheckFileNamePattern(pattern) is null ? pattern : fallback;

    private static AudioDeviceSettings ClampVolume(AudioDeviceSettings device) =>
        device with
        {
            Volume = double.IsFinite(device.Volume) ? Math.Clamp(device.Volume, 0.0, 2.0) : 1.0,
            DeviceId = string.IsNullOrWhiteSpace(device.DeviceId) ? "default" : device.DeviceId,
        };
}
