using System.Text.Json;

namespace ClipForge.Core.Settings;

/// <summary>
/// All settings and game profiles in one JSON file, for moving to another PC or going back to an earlier setup.
/// </summary>
/// <remarks>
/// NOT INCLUDED: clips, the library index, custom sound files, added overlay presets and Whisper models. Settings
/// only point at those.
/// </remarks>
public static class SettingsBackup
{
    /// <summary>Marks the file, so a random JSON file or a single exported profile isn't taken for a backup.</summary>
    private const string BackupKind = "clipforge-settings-backup";
    private const int BackupVersion = 1;
    private const string NotABackup = "This file isn't a ClipForge settings backup, or it's damaged.";

    // Nulls count as damage here. ClipForge never writes them, and they'd only fail later, halfway through a restore.
    private static readonly JsonSerializerOptions ReadOptions = new(SettingsStore.JsonOptions) { RespectNullableAnnotations = true };

    private sealed record BackupFile(string Kind, int Version, DateTime CreatedUtc, AppSettings Settings, IReadOnlyList<GameProfile> Profiles);

    public sealed record Contents(AppSettings Settings, IReadOnlyList<GameProfile> Profiles, DateTime CreatedUtc, IReadOnlyList<string> Notes);

    public static void Write(string path, AppSettings settings, IReadOnlyList<GameProfile> profiles, DateTime nowUtc)
    {
        // As with profiles: a crash while writing leaves the old backup, never half of a new one.
        var temporary = path + ".tmp";
        File.WriteAllText(temporary,
            JsonSerializer.Serialize(new BackupFile(BackupKind, BackupVersion, nowUtc, settings, profiles), SettingsStore.JsonOptions));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Reads and checks a backup without changing anything. Values out of range are corrected and listed in Notes.</summary>
    /// <exception cref="InvalidDataException">Not a backup, damaged, or made by a newer version. The message is meant for the user.</exception>
    public static Contents Read(string path)
    {
        BackupFile? file;
        try
        {
            file = JsonSerializer.Deserialize<BackupFile>(File.ReadAllText(path), ReadOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new InvalidDataException(NotABackup, ex);
        }
        // Missing constructor values arrive as null whatever the annotations say.
        if (file is null || file.Kind != BackupKind || file.Settings is null || file.Profiles is null || file.Profiles.Any(p => p is null))
            throw new InvalidDataException(NotABackup);
        if (file.Version > BackupVersion || file.Settings.SchemaVersion > SettingsMigration.CurrentVersion)
            throw new InvalidDataException("This backup was made by a newer version of ClipForge. Update ClipForge first.");

        var (settings, corrections) = SettingsValidator.Validate(file.Settings);
        var notes = new List<string>(corrections);
        var profiles = new List<GameProfile>();
        foreach (var raw in file.Profiles)
        {
            var (profile, fixes) = ProfileResolver.Sanitize(raw);
            notes.AddRange(fixes);
            // Two profiles with one id would overwrite each other on disk.
            profiles.Add(profiles.Any(p => p.Id == profile.Id) ? profile with { Id = Guid.NewGuid().ToString("N")[..12] } : profile);
        }
        return new Contents(settings, profiles, file.CreatedUtc, notes);
    }
}
