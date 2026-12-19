using ClipForge.Core.Hotkeys;

namespace ClipForge.Core.Settings;

// GAME PROFILES
//
// A profile is a SPARSE set of overrides on top of the normal settings (the
// "default profile"), picked when one of its executables is the game being
// played. Every override is nullable: null means "same as default", so a
// profile only ever changes what the user explicitly set in it, and changing
// a default later still reaches every profile that didn't override it.
//
// Effective settings = ProfileResolver.Apply(global, profile). The global
// settings file never contains profile values; profiles live one per file in
// <data>\profiles (see ProfileStore).

/// <summary>Output size override; a pair so width and height can't be overridden separately.</summary>
public readonly record struct VideoSize(int Width, int Height);

/// <summary>The settings a game profile can change. Null = use the default.</summary>
public sealed record ProfileOverrides
{
    public int? ClipSeconds { get; init; }
    public VideoSize? Resolution { get; init; }
    public int? Fps { get; init; }
    /// <summary>A named quality preset; encoder values are derived for the profile's resolution.</summary>
    public QualityPreset? Quality { get; init; }
    public string? SaveHotkey { get; init; }
    public bool? MicrophoneEnabled { get; init; }
    public string? MicrophoneDevice { get; init; }
    public double? MicrophoneVolume { get; init; }
    public double? GameVolume { get; init; }
    /// <summary>Window specs of apps that get their own track (replaces the default list, it doesn't add to it).</summary>
    public IReadOnlyList<string>? AppTracks { get; init; }
    public string? LibraryRoot { get; init; }
    public string? FolderPattern { get; init; }
    public bool? OverlayEnabled { get; init; }
    public OverlayCorner? OverlayCorner { get; init; }
    /// <summary>A spot of the profile's own, 0 to 1 across the screen; set with <see cref="OverlayPositionY"/>, in place of a corner.</summary>
    public double? OverlayPositionX { get; init; }
    public double? OverlayPositionY { get; init; }
    /// <summary>The status overlay's size, as <see cref="OverlaySettings.Scale"/>.</summary>
    public double? OverlayScale { get; init; }
    /// <summary>How solid its background is, 0.3 to 1.</summary>
    public double? OverlayOpacity { get; init; }
    /// <summary>"#RRGGBB", or "" for the theme's color.</summary>
    public string? OverlayBackgroundColor { get; init; }
    /// <summary>"#RRGGBB", or "" for the theme's color.</summary>
    public string? OverlayTextColor { get; init; }
    public ScreenshotFormat? ScreenshotFormat { get; init; }
    /// <summary>The profile's own input overlays. They're only used if <see cref="ProfileOverlayChoice.Of"/> says so.</summary>
    public IReadOnlyList<InputOverlaySettings>? InputOverlays { get; init; }
    /// <summary>
    /// Separate from the list, so switching to the default ones or to none keeps what was set up here. Null in
    /// profiles made before this choice existed: there, having a list means using it.
    /// </summary>
    public ProfileOverlays? OverlayChoice { get; init; }

    public bool IsEmpty => this == new ProfileOverrides();

    // Records compare lists by reference; profile comparisons (dirty checks,
    // "did a quick edit change the profile") need the contents compared.
    public bool Equals(ProfileOverrides? other) =>
        other is not null && ClipSeconds == other.ClipSeconds && Resolution == other.Resolution && Fps == other.Fps &&
        Quality == other.Quality && SaveHotkey == other.SaveHotkey && MicrophoneEnabled == other.MicrophoneEnabled &&
        MicrophoneDevice == other.MicrophoneDevice && MicrophoneVolume == other.MicrophoneVolume && GameVolume == other.GameVolume &&
        SameList(AppTracks, other.AppTracks) && SameList(InputOverlays, other.InputOverlays) && OverlayChoice == other.OverlayChoice &&
        LibraryRoot == other.LibraryRoot && FolderPattern == other.FolderPattern && OverlayEnabled == other.OverlayEnabled &&
        OverlayCorner == other.OverlayCorner && OverlayPositionX == other.OverlayPositionX && OverlayPositionY == other.OverlayPositionY &&
        ScreenshotFormat == other.ScreenshotFormat && OverlayScale == other.OverlayScale &&
        OverlayOpacity == other.OverlayOpacity && OverlayBackgroundColor == other.OverlayBackgroundColor && OverlayTextColor == other.OverlayTextColor;

    private static bool SameList<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b) =>
        a is null ? b is null : b is not null && a.SequenceEqual(b);

    public override int GetHashCode() => HashCode.Combine(ClipSeconds, Resolution, Fps, Quality, SaveHotkey, MicrophoneEnabled, AppTracks?.Count);
}

/// <summary>Which input overlays a profile shows.</summary>
public enum ProfileOverlays { Default, Own, None }

public static class ProfileOverlayChoice
{
    public static ProfileOverlays Of(ProfileOverrides overrides) =>
        overrides.OverlayChoice ?? (overrides.InputOverlays is null ? ProfileOverlays.Default : ProfileOverlays.Own);

    /// <summary>Changes the choice and keeps the profile's own overlays, whatever it is.</summary>
    /// <param name="defaults">What "its own" starts from when the profile never had any.</param>
    public static ProfileOverrides With(ProfileOverrides overrides, ProfileOverlays choice, IReadOnlyList<InputOverlaySettings> defaults)
    {
        if (choice == Of(overrides))
            return overrides; // a profile that never made the choice stays equal to itself
        return overrides with
        {
            OverlayChoice = choice == ProfileOverlays.Default && overrides.InputOverlays is null ? null : choice,
            InputOverlays = choice == ProfileOverlays.Own ? overrides.InputOverlays ?? defaults : overrides.InputOverlays,
        };
    }
}

/// <param name="Id">Stable id, also the file name in the profiles folder.</param>
/// <param name="Executables">File names such as "VALORANT-Win64-Shipping.exe", matched case-insensitively.</param>
public sealed record GameProfile(string Id, string Name, IReadOnlyList<string> Executables, ProfileOverrides Overrides)
{
    public const int MaxExecutables = 20;

    public static GameProfile Create(string name, IEnumerable<string> executables) =>
        new(Guid.NewGuid().ToString("N")[..12], name, executables.ToList(), new ProfileOverrides());

    public bool Equals(GameProfile? other) =>
        other is not null && Id == other.Id && Name == other.Name && Overrides == other.Overrides &&
        Executables.SequenceEqual(other.Executables, StringComparer.OrdinalIgnoreCase);

    public override int GetHashCode() => HashCode.Combine(Id, Name, Executables.Count, Overrides);
}

/// <summary>
/// One overridable setting: how to copy it from a profile into settings
/// (<see cref="Apply"/>), read it back from settings (<see cref="Capture"/>)
/// and copy the plain settings value between two settings (<see cref="Restore"/>).
/// </summary>
/// <remarks>
/// WHY A TABLE: apply, split, sanitise and "which settings does this profile
/// change" are all the same loop over the same fields. Listing each field
/// once here keeps those operations from drifting apart when a field is added.
/// </remarks>
public sealed record ProfileField(
    string Key,
    Func<ProfileOverrides, bool> IsSet,
    Func<AppSettings, ProfileOverrides, AppSettings> Apply,
    Func<ProfileOverrides, AppSettings, ProfileOverrides> Capture,
    Func<AppSettings, AppSettings, AppSettings> Restore);

public static class ProfileResolver
{
    public static IReadOnlyList<ProfileField> Fields { get; } =
    [
        new("ClipSeconds", o => o.ClipSeconds is not null,
            (s, o) => s with { Replay = s.Replay with { ClipSeconds = o.ClipSeconds!.Value, ExtensionWindowSeconds = Math.Max(s.Replay.ExtensionWindowSeconds, o.ClipSeconds.Value) } },
            (o, s) => o with { ClipSeconds = s.Replay.ClipSeconds },
            (t, f) => t with { Replay = t.Replay with { ClipSeconds = f.Replay.ClipSeconds, ExtensionWindowSeconds = f.Replay.ExtensionWindowSeconds } }),
        new("Resolution", o => o.Resolution is not null,
            (s, o) => s with { Video = s.Video with { OutputWidth = o.Resolution!.Value.Width, OutputHeight = o.Resolution.Value.Height } },
            (o, s) => o with { Resolution = new VideoSize(s.Video.OutputWidth, s.Video.OutputHeight) },
            (t, f) => t with { Video = t.Video with { OutputWidth = f.Video.OutputWidth, OutputHeight = f.Video.OutputHeight } }),
        new("Fps", o => o.Fps is not null,
            (s, o) => s with { Video = s.Video with { Fps = o.Fps!.Value } },
            (o, s) => o with { Fps = s.Video.Fps },
            (t, f) => t with { Video = t.Video with { Fps = f.Video.Fps } }),
        // Quality is applied by ApplyEncoder (it depends on the final size), so Apply is a no-op here.
        new("Quality", o => o.Quality is not null,
            (s, _) => s,
            (o, s) => o with { Quality = QualityPresets.Detect(s.Encoder, s.Video.OutputWidth, s.Video.OutputHeight, s.Video.Fps) is var p && p != QualityPreset.Custom ? p : o.Quality },
            (t, f) => t with { Encoder = f.Encoder }),
        new("SaveHotkey", o => o.SaveHotkey is not null,
            (s, o) => s with { Hotkeys = s.Hotkeys with { SaveReplay = o.SaveHotkey! } },
            (o, s) => o with { SaveHotkey = s.Hotkeys.SaveReplay },
            (t, f) => t with { Hotkeys = t.Hotkeys with { SaveReplay = f.Hotkeys.SaveReplay } }),
        new("MicrophoneEnabled", o => o.MicrophoneEnabled is not null,
            (s, o) => s with { Audio = s.Audio with { Microphone = s.Audio.Microphone with { Enabled = o.MicrophoneEnabled!.Value } } },
            (o, s) => o with { MicrophoneEnabled = s.Audio.Microphone.Enabled },
            (t, f) => t with { Audio = t.Audio with { Microphone = t.Audio.Microphone with { Enabled = f.Audio.Microphone.Enabled } } }),
        new("MicrophoneDevice", o => o.MicrophoneDevice is not null,
            (s, o) => s with { Audio = s.Audio with { Microphone = s.Audio.Microphone with { DeviceId = o.MicrophoneDevice! } } },
            (o, s) => o with { MicrophoneDevice = s.Audio.Microphone.DeviceId },
            (t, f) => t with { Audio = t.Audio with { Microphone = t.Audio.Microphone with { DeviceId = f.Audio.Microphone.DeviceId } } }),
        new("MicrophoneVolume", o => o.MicrophoneVolume is not null,
            (s, o) => s with { Audio = s.Audio with { Microphone = s.Audio.Microphone with { Volume = o.MicrophoneVolume!.Value } } },
            (o, s) => o with { MicrophoneVolume = s.Audio.Microphone.Volume },
            (t, f) => t with { Audio = t.Audio with { Microphone = t.Audio.Microphone with { Volume = f.Audio.Microphone.Volume } } }),
        new("GameVolume", o => o.GameVolume is not null,
            (s, o) => s with { Audio = s.Audio with { Desktop = s.Audio.Desktop with { Volume = o.GameVolume!.Value } } },
            (o, s) => o with { GameVolume = s.Audio.Desktop.Volume },
            (t, f) => t with { Audio = t.Audio with { Desktop = t.Audio.Desktop with { Volume = f.Audio.Desktop.Volume } } }),
        new("AppTracks", o => o.AppTracks is not null,
            (s, o) => s with { Audio = s.Audio with { ApplicationWindowSpecs = o.AppTracks! } },
            (o, s) => o with { AppTracks = s.Audio.ApplicationWindowSpecs },
            (t, f) => t with { Audio = t.Audio with { ApplicationWindowSpecs = f.Audio.ApplicationWindowSpecs } }),
        new("LibraryRoot", o => o.LibraryRoot is not null,
            (s, o) => s with { Storage = s.Storage with { LibraryRoot = o.LibraryRoot! } },
            (o, s) => o with { LibraryRoot = s.Storage.LibraryRoot },
            (t, f) => t with { Storage = t.Storage with { LibraryRoot = f.Storage.LibraryRoot } }),
        new("FolderPattern", o => o.FolderPattern is not null,
            (s, o) => s with { Storage = s.Storage with { FolderPattern = o.FolderPattern! } },
            (o, s) => o with { FolderPattern = s.Storage.FolderPattern },
            (t, f) => t with { Storage = t.Storage with { FolderPattern = f.Storage.FolderPattern } }),
        new("OverlayEnabled", o => o.OverlayEnabled is not null,
            (s, o) => s with { Overlay = s.Overlay with { Enabled = o.OverlayEnabled!.Value } },
            (o, s) => o with { OverlayEnabled = s.Overlay.Enabled },
            (t, f) => t with { Overlay = t.Overlay with { Enabled = f.Overlay.Enabled } }),
        // The overlay's place: a corner or a spot of the profile's own. Either one replaces a dragged position in Settings.
        new("OverlayCorner", o => o.OverlayCorner is not null || o.OverlayPositionX is not null,
            (s, o) => s with { Overlay = OverlayLayout.Valid(s.Overlay with
            {
                Corner = o.OverlayCorner ?? s.Overlay.Corner,
                PositionX = o.OverlayPositionX,
                PositionY = o.OverlayPositionX is null ? null : o.OverlayPositionY ?? 0.5,
            }) },
            (o, s) => s.Overlay.PositionX is { } x
                ? o with { OverlayCorner = null, OverlayPositionX = x, OverlayPositionY = s.Overlay.PositionY ?? 0.5 }
                : o with { OverlayCorner = s.Overlay.Corner, OverlayPositionX = null, OverlayPositionY = null },
            (t, f) => t with { Overlay = t.Overlay with { Corner = f.Overlay.Corner, PositionX = f.Overlay.PositionX, PositionY = f.Overlay.PositionY } }),
        new("OverlayScale", o => o.OverlayScale is not null,
            (s, o) => s with { Overlay = OverlayLayout.Valid(s.Overlay with { Scale = o.OverlayScale }) },
            (o, s) => o with { OverlayScale = OverlayLayout.ScaleOf(s.Overlay) },
            (t, f) => t with { Overlay = t.Overlay with { Scale = f.Overlay.Scale, Size = f.Overlay.Size } }),
        new("OverlayOpacity", o => o.OverlayOpacity is not null,
            (s, o) => s with { Overlay = OverlayLayout.Valid(s.Overlay with { Opacity = o.OverlayOpacity!.Value }) },
            (o, s) => o with { OverlayOpacity = s.Overlay.Opacity },
            (t, f) => t with { Overlay = t.Overlay with { Opacity = f.Overlay.Opacity } }),
        new("OverlayBackgroundColor", o => o.OverlayBackgroundColor is not null,
            (s, o) => s with { Overlay = OverlayLayout.Valid(s.Overlay with { BackgroundColor = o.OverlayBackgroundColor! }) },
            (o, s) => o with { OverlayBackgroundColor = s.Overlay.BackgroundColor },
            (t, f) => t with { Overlay = t.Overlay with { BackgroundColor = f.Overlay.BackgroundColor } }),
        new("OverlayTextColor", o => o.OverlayTextColor is not null,
            (s, o) => s with { Overlay = OverlayLayout.Valid(s.Overlay with { TextColor = o.OverlayTextColor! }) },
            (o, s) => o with { OverlayTextColor = s.Overlay.TextColor },
            (t, f) => t with { Overlay = t.Overlay with { TextColor = f.Overlay.TextColor } }),
        new("ScreenshotFormat", o => o.ScreenshotFormat is not null,
            (s, o) => s with { Screenshots = s.Screenshots with { Format = o.ScreenshotFormat!.Value } },
            (o, s) => o with { ScreenshotFormat = s.Screenshots.Format },
            (t, f) => t with { Screenshots = t.Screenshots with { Format = f.Screenshots.Format } }),
        new("InputOverlays", o => ProfileOverlayChoice.Of(o) != ProfileOverlays.Default,
            (s, o) => s with { Plugins = s.Plugins with { InputOverlays = ProfileOverlayChoice.Of(o) == ProfileOverlays.Own ? o.InputOverlays ?? [] : [] } },
            // With None, the settings in use hold an empty list. Copying that back would delete the profile's own ones.
            (o, s) => ProfileOverlayChoice.Of(o) != ProfileOverlays.Own ? o : o with { InputOverlays = s.Plugins.InputOverlays },
            (t, f) => t with { Plugins = t.Plugins with { InputOverlays = f.Plugins.InputOverlays } }),
    ];

    /// <summary>The settings in use while <paramref name="profile"/> is active (null = the defaults).</summary>
    public static AppSettings Apply(AppSettings global, GameProfile? profile)
    {
        if (profile is null || profile.Overrides.IsEmpty)
            return global;
        var o = profile.Overrides;
        var result = global;
        foreach (var field in Fields)
        {
            if (field.IsSet(o))
                result = field.Apply(result, o);
        }
        return ApplyEncoder(result, global, o);
    }

    /// <summary>
    /// Splits an edit of the EFFECTIVE settings (e.g. the clip length picked on
    /// Home while a profile is active) into the new global settings and the
    /// new overrides: a value the profile overrides changes the profile, every
    /// other value changes the defaults.
    /// </summary>
    public static (AppSettings Global, ProfileOverrides Overrides) Split(AppSettings edited, AppSettings global, ProfileOverrides overrides)
    {
        var nextGlobal = edited;
        var nextOverrides = overrides;
        foreach (var field in Fields)
        {
            if (!field.IsSet(overrides))
                continue;
            nextGlobal = field.Restore(nextGlobal, global);
            nextOverrides = field.Capture(nextOverrides, edited);
        }
        // The effective encoder is DERIVED when the profile changes the size,
        // frame rate or quality, so it must never leak into the defaults.
        if (overrides.Resolution is not null || overrides.Fps is not null || overrides.Quality is not null)
            nextGlobal = nextGlobal with { Encoder = global.Encoder };
        return (nextGlobal, nextOverrides);
    }

    /// <summary>The profile for <paramref name="executable"/> (a file name, ".exe" optional), or null.</summary>
    public static GameProfile? Match(IEnumerable<GameProfile> profiles, string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable))
            return null;
        var wanted = NormalizeExecutable(executable);
        return profiles.FirstOrDefault(p => p.Executables.Any(e => string.Equals(NormalizeExecutable(e), wanted, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>"C:\Games\x\Game.EXE" and "game" both become "Game.EXE"/"game.exe" for comparison.</summary>
    public static string NormalizeExecutable(string executable)
    {
        var name = Path.GetFileName(executable.Trim().Trim('"'));
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
    }

    /// <summary>
    /// Makes a profile safe to use, whatever wrote it (an old version, a hand
    /// edit, an imported file): a name, plain executable names, and override
    /// values clamped by the same rules as the normal settings. Never throws.
    /// </summary>
    public static (GameProfile Profile, IReadOnlyList<string> Notes) Sanitize(GameProfile profile)
    {
        var notes = new List<string>();
        var executables = (profile.Executables ?? [])
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(NormalizeExecutable)
            .Where(e => e.Length > 4 && e.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(GameProfile.MaxExecutables)
            .ToList();
        var name = (profile.Name ?? "").Trim();
        if (name.Length == 0)
            name = executables.Count > 0 ? Path.GetFileNameWithoutExtension(executables[0]) : "Game profile";
        if (name.Length > 60)
            name = name[..60];
        var id = string.IsNullOrWhiteSpace(profile.Id) || profile.Id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || profile.Id.Contains('.')
            ? Guid.NewGuid().ToString("N")[..12]
            : profile.Id;

        var overrides = profile.Overrides ?? new ProfileOverrides();
        if (overrides.SaveHotkey is { } hotkey && !HotkeyGesture.TryParse(hotkey, out _, out _))
        {
            notes.Add($"{name}: the save shortcut \"{hotkey}\" isn't valid, so the default is used.");
            overrides = overrides with { SaveHotkey = null };
        }
        if (overrides.LibraryRoot is { } root && (root.Length == 0 || !Path.IsPathFullyQualified(root)))
        {
            notes.Add($"{name}: the clip folder \"{root}\" isn't a full path, so the default folder is used.");
            overrides = overrides with { LibraryRoot = null };
        }
        if (overrides.Quality == QualityPreset.Custom)
            overrides = overrides with { Quality = null };

        // Clamp values by running them through the normal settings validator
        // and reading the set fields back. Corrections name the profile so the
        // user knows which one was fixed.
        // The profile's own overlays are checked even while they aren't used, since they can be picked again.
        var withOverlays = overrides with { OverlayChoice = overrides.InputOverlays is null ? null : ProfileOverlays.Own };
        var (validated, corrections) = SettingsValidator.Validate(ApplyRaw(new AppSettings(), withOverlays));
        notes.AddRange(corrections.Select(c => $"{name}: {c}"));
        var clamped = withOverlays;
        foreach (var field in Fields)
        {
            if (field.IsSet(withOverlays) && field.Key != "Quality")
                clamped = field.Capture(clamped, validated);
        }
        return (new GameProfile(id, name, executables, clamped with { OverlayChoice = overrides.OverlayChoice is { } c && Enum.IsDefined(c) ? c : null }), notes);
    }

    // Apply without the encoder derivation: Sanitize only needs the raw values.
    private static AppSettings ApplyRaw(AppSettings settings, ProfileOverrides overrides) =>
        Fields.Where(f => f.IsSet(overrides)).Aggregate(settings, (s, f) => f.Apply(s, overrides));

    // Encoder values follow the same rules as the Settings page: a named
    // preset is recomputed for the effective size, a Custom default is kept.
    private static AppSettings ApplyEncoder(AppSettings effective, AppSettings global, ProfileOverrides o)
    {
        var video = effective.Video;
        if (o.Quality is { } quality)
            return effective with { Encoder = QualityPresets.Apply(global.Encoder, quality, video.OutputWidth, video.OutputHeight, video.Fps) };
        if ((o.Resolution is not null || o.Fps is not null) && global.Encoder.QualityPreset != QualityPreset.Custom)
            return effective with { Encoder = QualityPresets.Apply(global.Encoder, global.Encoder.QualityPreset, video.OutputWidth, video.OutputHeight, video.Fps) };
        return effective;
    }
}
