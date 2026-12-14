using System.Text.Json;
using ClipForge.Core.Settings;

namespace ClipForge.Core.Updates;

/// <summary>What ClipForge remembers about updates between starts.</summary>
public sealed record UpdateState
{
    /// <summary>The last check that got an answer.</summary>
    public DateTime? LastCheckUtc { get; init; }
    /// <summary>The newest release's signed file as it came from GitHub, so an update is still known while offline. Its signature is checked again every time it's read.</summary>
    public string Release { get; init; } = "";
    /// <summary>The version that's downloaded, checked and ready to install, or "".</summary>
    public string ReadyVersion { get; init; } = "";
    /// <summary>The user pressed Update now for <see cref="ReadyVersion"/>, so it installs whatever the setting says.</summary>
    public bool AskedFor { get; init; }
    /// <summary>
    /// The version whose installation was started last. Written before it starts. If ClipForge opens and is still older
    /// than this, the installation failed, and it isn't tried again until the user says so.
    /// </summary>
    public string AttemptedVersion { get; init; } = "";
    /// <summary>A version that failed to install. The next try downloads all of it instead of only what changed, in case that was the trouble.</summary>
    public string FailedVersion { get; init; } = "";
}

/// <summary>
/// Keeps <see cref="UpdateState"/> in a file of its own. It describes this PC, so it doesn't belong in settings.json,
/// which people back up and take to another one.
/// </summary>
public sealed class UpdateStateStore(string directory)
{
    public string Path { get; } = System.IO.Path.Combine(directory, "state.json");

    /// <summary>An unreadable file counts as none. All it costs is another check.</summary>
    public UpdateState Load()
    {
        try
        {
            return File.Exists(Path) ? JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(Path), SettingsStore.JsonOptions) ?? new UpdateState() : new UpdateState();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new UpdateState();
        }
    }

    /// <exception cref="IOException">The drive is full or the file is in use. The old state is still there.</exception>
    public void Save(UpdateState state)
    {
        Directory.CreateDirectory(directory);
        var temporary = Path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, state, SettingsStore.JsonOptions);
            stream.Flush(flushToDisk: true); // the record of an attempt has to survive whatever that attempt does
        }
        File.Move(temporary, Path, overwrite: true);
    }
}
