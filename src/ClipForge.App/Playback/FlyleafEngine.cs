using System;
using System.Diagnostics;
using System.IO;
using FlyleafLib;

namespace ClipForge.App.Playback;

/// <summary>Starts Flyleaf the first time a video is shown, so ClipForge itself doesn't start any slower.</summary>
public static class FlyleafEngine
{
    private static bool? s_started;

    /// <summary>False turns Flyleaf off, for checks of the fallback.</summary>
    internal static bool IsAllowed { get; set; } = true;

    public static Action<string>? Log { get; set; }

    /// <summary>Flyleaf's own FFmpeg. The engine's can't be used: it's a different version.</summary>
    private static string Folder => Path.Combine(AppContext.BaseDirectory, "flyleaf");

    /// <summary>Whether Flyleaf can be used. Starts it if needed. UI thread only.</summary>
    public static bool IsAvailable() => IsAllowed && (s_started ??= Start());

    private static bool Start()
    {
        try
        {
            if (!Directory.Exists(Folder))
                throw new DirectoryNotFoundException($"{Folder} is missing.");
            var watch = Stopwatch.StartNew();
            Engine.Start(new EngineConfig
            {
                FFmpegPath = Folder,
                PluginsPath = "", // none, or it would load any DLL from a "Plugins" folder
                UIRefresh = true,
                LogLevel = LogLevel.Quiet,
            });
            Log?.Invoke($"Flyleaf started in {watch.ElapsedMilliseconds} ms.");
            return Engine.IsLoaded;
        }
        catch (Exception ex) // anything: a missing or damaged DLL shows up in many ways, and Windows' player still works
        {
            Log?.Invoke($"Flyleaf didn't start, so videos play with Windows' player: {ex.Message}");
            return false;
        }
    }
}
