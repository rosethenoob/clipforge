namespace ClipForge.Core;

/// <summary>
/// Every on-disk location ClipForge uses. Runtime data (database, logs, replay
/// cache) is kept apart from the user's clip library so that wiping app data
/// can never touch recordings.
/// </summary>
/// <remarks>
/// PORTABLE MODE: if a file named "portable.txt" sits next to ClipForge.exe,
/// app data goes to ".\data" beside the exe instead of %LOCALAPPDATA%.
/// </remarks>
public sealed record AppPaths(string DataRoot, string DefaultLibraryRoot, bool IsPortable)
{
    public string SettingsFile => Path.Combine(DataRoot, "settings.json");
    public string DatabaseFile => Path.Combine(DataRoot, "library.db");
    public string LogDirectory => Path.Combine(DataRoot, "logs");
    public string ReplayCacheDirectory => Path.Combine(DataRoot, "replay-cache");
    public string ThumbnailDirectory => Path.Combine(DataRoot, "thumbnails");
    public string ProfilesDirectory => Path.Combine(DataRoot, "profiles");
    /// <summary>Setups that were in use before a restore. Created by the first one.</summary>
    public string BackupDirectory => Path.Combine(DataRoot, "backups");
    /// <summary>What the last update check found, and a downloaded update until it's installed.</summary>
    public string UpdateDirectory => Path.Combine(DataRoot, "updates");
    /// <summary>Input Overlay presets the user added. Created when the first one is.</summary>
    public string InputOverlayPresetDirectory => Path.Combine(DataRoot, "plugins", "input-overlay", "presets");
    /// <summary>Opt-in Whisper models. Created only when the user gets one, so an unused feature leaves no folder.</summary>
    public string WhisperModelsDirectory => Path.Combine(DataRoot, "models", "whisper");

    public static AppPaths Resolve(string applicationDirectory)
    {
        var portableMarker = Path.Combine(applicationDirectory, "portable.txt");
        var isPortable = File.Exists(portableMarker);
        var dataRoot = isPortable
            ? Path.Combine(applicationDirectory, "data")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClipForge");
        var libraryRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "ClipForge");
        return new AppPaths(dataRoot, libraryRoot, isPortable);
    }

    public void EnsureCreated()
    {
        foreach (var directory in new[] { DataRoot, LogDirectory, ReplayCacheDirectory, ThumbnailDirectory, ProfilesDirectory })
            Directory.CreateDirectory(directory);
    }
}
