using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipForge.Core.Settings;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as JSON with crash-safe writes.
/// </summary>
/// <remarks>
/// WRITE PROTOCOL: serialise to "settings.json.tmp", flush to disk, then
/// File.Replace over "settings.json" keeping "settings.json.bak". A crash at
/// any point leaves either the old or the new file intact, never a torn one.
/// LOAD: a corrupt file is renamed to "settings.corrupt-&lt;timestamp&gt;.json"
/// (kept for the user, never deleted). The .bak takes its place, so only the
/// last change is lost; without one, defaults are used. A file that another
/// program holds open isn't damaged: it gets a moment, and is never moved.
/// </remarks>
public sealed class SettingsStore(string settingsPath)
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public string SettingsPath { get; } = settingsPath;

    /// <param name="WasMigrated">The file was written by an older version and upgraded in memory; save it to persist the upgrade.</param>
    public sealed record LoadResult(AppSettings Settings, IReadOnlyList<string> Notes, bool WasMigrated = false);

    public LoadResult Load()
    {
        var notes = new List<string>();
        AppSettings? loaded = null;

        if (File.Exists(SettingsPath))
        {
            try
            {
                loaded = Read(SettingsPath);
            }
            catch (IOException)
            {
                loaded = ReadBackup();
                notes.Add("Another program was using your settings file, so " + (loaded is null ? "defaults are in use." : "ClipForge uses the copy from before your last change."));
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                var quarantine = Path.Combine(
                    Path.GetDirectoryName(SettingsPath)!,
                    $"settings.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                TryMove(SettingsPath, quarantine);
                loaded = ReadBackup();
                notes.Add($"Your settings file couldn't be read, so {(loaded is null ? "defaults are in use" : "ClipForge uses the copy from before your last change")}. The old file was kept as {Path.GetFileName(quarantine)}.");
            }
        }

        var (validated, corrections) = SettingsValidator.Validate(loaded ?? new AppSettings());
        notes.AddRange(corrections);
        return new LoadResult(validated, notes, loaded is not null && loaded.SchemaVersion < SettingsMigration.CurrentVersion);
    }

    /// <summary>Reads a settings file. A virus scanner or a backup program may hold it for a moment, so that isn't final.</summary>
    private static AppSettings? Read(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions);
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(100); // at startup, before any window
            }
        }
    }

    private AppSettings? ReadBackup()
    {
        try
        {
            return File.Exists(SettingsPath + ".bak") ? Read(SettingsPath + ".bak") : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Save(AppSettings settings)
    {
        var directory = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(directory);
        var tempPath = SettingsPath + ".tmp";

        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, settings, JsonOptions);
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(SettingsPath))
            File.Replace(tempPath, SettingsPath, SettingsPath + ".bak", ignoreMetadataErrors: true);
        else
            File.Move(tempPath, SettingsPath);
    }

    private static void TryMove(string from, string to)
    {
        try
        {
            File.Move(from, to, overwrite: false);
        }
        catch (IOException)
        {
            // Leaving the corrupt file in place is acceptable: the next save
            // replaces it, and .bak still holds the previous good copy.
        }
    }
}
