using System.Text.Json;

namespace ClipForge.Core.Settings;

/// <summary>
/// Game profiles on disk: one JSON file per profile in <c>&lt;data&gt;\profiles</c>,
/// named by the profile id, plus import and export of single profiles.
/// </summary>
/// <remarks>
/// ONE FILE PER PROFILE so a damaged file costs one profile, not all of them,
/// and so profiles can be copied between PCs by hand.
/// WRITES go to "&lt;id&gt;.json.tmp" first and are moved over the old file, so
/// a crash leaves the old or the new profile, never half of one.
/// A file that can't be read is renamed "&lt;name&gt;.invalid-&lt;timestamp&gt;" (kept,
/// never deleted) and reported, and the remaining profiles still load.
/// </remarks>
public sealed class ProfileStore(string directory)
{
    /// <summary>Marks an exported file so a random JSON file isn't mistaken for a profile.</summary>
    private const string ExportKind = "clipforge-game-profile";
    private const int ExportVersion = 1;

    private sealed record ExportFile(string Kind, int Version, GameProfile Profile);

    public string Directory { get; } = directory;

    public sealed record LoadResult(IReadOnlyList<GameProfile> Profiles, IReadOnlyList<string> Notes);

    public LoadResult LoadAll()
    {
        var profiles = new List<GameProfile>();
        var notes = new List<string>();
        if (!System.IO.Directory.Exists(Directory))
            return new LoadResult(profiles, notes);
        foreach (var path in System.IO.Directory.EnumerateFiles(Directory, "*.json").Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var raw = JsonSerializer.Deserialize<GameProfile>(File.ReadAllText(path), SettingsStore.JsonOptions)
                          ?? throw new JsonException("empty file");
                var (profile, fixes) = ProfileResolver.Sanitize(raw);
                notes.AddRange(fixes);
                if (profiles.Any(p => p.Id == profile.Id))
                    profile = profile with { Id = Guid.NewGuid().ToString("N")[..12] };
                profiles.Add(profile);
                // Persist corrections and id changes so the note shows once, not every launch.
                if (fixes.Count > 0 || !string.Equals(Path.GetFileNameWithoutExtension(path), profile.Id, StringComparison.OrdinalIgnoreCase))
                {
                    Save(profile);
                    if (!string.Equals(PathFor(profile.Id), path, StringComparison.OrdinalIgnoreCase))
                        File.Delete(path); // the same profile, just rewritten under its id
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException or UnauthorizedAccessException)
            {
                var kept = Quarantine(path);
                notes.Add($"The game profile file {Path.GetFileName(path)} couldn't be read, so it was set aside as {Path.GetFileName(kept)}.");
            }
        }
        return new LoadResult(profiles.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList(), notes);
    }

    public void Save(GameProfile profile)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var path = PathFor(profile.Id);
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, profile, SettingsStore.JsonOptions);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Removes a profile's file. Only ever touches "&lt;id&gt;.json" inside the profiles folder.</summary>
    public void Delete(string profileId)
    {
        var path = PathFor(profileId);
        if (File.Exists(path))
            File.Delete(path);
    }

    public static void Export(GameProfile profile, string path)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new ExportFile(ExportKind, ExportVersion, profile), SettingsStore.JsonOptions));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>
    /// Reads an exported profile. It gets a new id (importing the same file
    /// twice makes two profiles rather than silently replacing one) and is
    /// sanitised like any other profile.
    /// </summary>
    /// <exception cref="InvalidDataException">The file isn't a ClipForge game profile.</exception>
    public static (GameProfile Profile, IReadOnlyList<string> Notes) Import(string path)
    {
        ExportFile? file;
        try
        {
            file = JsonSerializer.Deserialize<ExportFile>(File.ReadAllText(path), SettingsStore.JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("This file isn't a ClipForge game profile.", ex);
        }
        if (file is null || file.Kind != ExportKind || file.Profile is null)
            throw new InvalidDataException("This file isn't a ClipForge game profile.");
        if (file.Version > ExportVersion)
            throw new InvalidDataException("This profile was made by a newer version of ClipForge.");
        return ProfileResolver.Sanitize(file.Profile with { Id = Guid.NewGuid().ToString("N")[..12] });
    }

    private string PathFor(string profileId)
    {
        // Ids come from Sanitize (no separators, no dots), but check anyway:
        // this path is used for deletes.
        if (profileId.Length == 0 || profileId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || profileId.Contains('.'))
            throw new ArgumentException("Invalid profile id.", nameof(profileId));
        return Path.Combine(Directory, profileId + ".json");
    }

    private static string Quarantine(string path)
    {
        var target = $"{path[..^".json".Length]}.invalid-{DateTime.Now:yyyyMMdd-HHmmss}";
        try
        {
            File.Move(path, target, overwrite: false);
            return target;
        }
        catch (IOException)
        {
            return path; // couldn't rename; it stays, and is reported again next launch
        }
    }
}
