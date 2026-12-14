using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace ClipForge.App.Services;

/// <summary>What's being played right now, as far as local information can tell.</summary>
/// <param name="IsFullscreen">Covers the whole monitor (exclusive or borderless fullscreen).</param>
/// <param name="IsLarge">Covers at least 90% of the monitor, e.g. a maximised game window.</param>
public sealed record DetectedGame(string Name, string Executable, bool IsFullscreen, bool IsLarge, int ProcessId);

/// <summary>
/// Names the game a clip belongs to, using only local information (no online
/// lookups): the foreground window's process, its version-info product name,
/// and whether it covers the whole monitor.
/// </summary>
/// <remarks>
/// The game-capture hook reports the executable it attached to; when present
/// that's preferred over the foreground window, which can briefly be an alt-tab
/// target. Shell/desktop processes and ClipForge itself map to "Desktop".
/// </remarks>
public static class GameDetector
{
    private static readonly HashSet<string> NonGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "ClipForge", "clipforge-engine", "ShellExperienceHost", "StartMenuExperienceHost",
        "SearchHost", "LockApp", "ApplicationFrameHost", "TextInputHost", "dwm", "Taskmgr",
    };

    // Apps that often run maximised but are never the game: a large
    // foreground window from one of these mustn't count as "playing".
    private static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe", "msedge.exe", "firefox.exe", "opera.exe", "opera_gx.exe", "brave.exe", "vivaldi.exe",
        "Discord.exe", "Spotify.exe", "steam.exe", "steamwebhelper.exe", "EpicGamesLauncher.exe", "Battle.net.exe",
        "EADesktop.exe", "Code.exe", "devenv.exe", "obs64.exe", "WaveLink.exe", "vlc.exe", "mpc-hc64.exe",
        "Teams.exe", "ms-teams.exe", "slack.exe", "Zoom.exe", "WINWORD.EXE", "EXCEL.EXE", "POWERPNT.EXE",
        "RobloxStudioBeta.exe", "notepad.exe", "WindowsTerminal.exe",
    };

    /// <summary>Browsers, chat apps, launchers and tools that fill the screen but aren't games.</summary>
    public static bool IsKnownNonGame(string executable) => NotGames.Contains(executable);

    public static DetectedGame? DetectForeground()
    {
        var window = NativeMethods.GetForegroundWindow();
        if (window == IntPtr.Zero || window == NativeMethods.GetShellWindow())
            return null;
        NativeMethods.GetWindowThreadProcessId(window, out var processId);
        if (processId == 0)
            return null;
        try
        {
            using var process = Process.GetProcessById((int)processId);
            if (NonGames.Contains(process.ProcessName))
                return null;
            var (fullscreen, large) = MeasureWindow(window);
            return new DetectedGame(FriendlyName(process, window), process.ProcessName + ".exe", fullscreen, large, (int)processId);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null; // process exited or is protected
        }
    }

    /// <summary>Name for an executable reported by the capture hook, e.g. "VALORANT-Win64-Shipping.exe".</summary>
    public static string NameFromExecutable(string executable)
    {
        var stem = Path.GetFileNameWithoutExtension(executable);
        foreach (var suffix in new[] { "-Win64-Shipping", "-WinGDK-Shipping", "_x64", "64", "-Shipping", "_dx12", "_dx11" })
        {
            if (stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && stem.Length > suffix.Length)
                stem = stem[..^suffix.Length];
        }
        return stem;
    }

    private static string FriendlyName(Process process, IntPtr window)
    {
        try
        {
            var path = process.MainModule?.FileName;
            if (path is not null)
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                var product = info.ProductName?.Trim();
                // Engines often stamp generic product names; skip those.
                if (!string.IsNullOrEmpty(product) && !IsGenericProduct(product))
                    return product;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Access denied for elevated/anti-cheat-protected processes.
        }
        var title = NativeMethods.WindowTitle(window).Trim();
        return title.Length is > 0 and <= 60 ? title : NameFromExecutable(process.ProcessName);
    }

    private static bool IsGenericProduct(string product) =>
        product.Contains("Unreal Engine", StringComparison.OrdinalIgnoreCase) ||
        product.Contains("Unity", StringComparison.OrdinalIgnoreCase) ||
        product.Equals("BootstrapPackagedGame", StringComparison.OrdinalIgnoreCase) ||
        product.Contains("Microsoft® Windows® Operating System", StringComparison.OrdinalIgnoreCase);

    private static (bool Fullscreen, bool Large) MeasureWindow(IntPtr window)
    {
        if (!NativeMethods.GetWindowRect(window, out var rect))
            return (false, false);
        var monitor = NativeMethods.MonitorFromWindow(window, 2 /*MONITOR_DEFAULTTONEAREST*/);
        var info = new NativeMethods.MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MonitorInfo>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
            return (false, false);
        var fullscreen = rect.Left <= info.Monitor.Left && rect.Top <= info.Monitor.Top &&
                         rect.Right >= info.Monitor.Right && rect.Bottom >= info.Monitor.Bottom;
        var monitorArea = (double)(info.Monitor.Right - info.Monitor.Left) * (info.Monitor.Bottom - info.Monitor.Top);
        var width = Math.Min(rect.Right, info.Monitor.Right) - Math.Max(rect.Left, info.Monitor.Left);
        var height = Math.Min(rect.Bottom, info.Monitor.Bottom) - Math.Max(rect.Top, info.Monitor.Top);
        var large = monitorArea > 0 && width > 0 && height > 0 && width * (double)height >= monitorArea * 0.9;
        return (fullscreen, large || fullscreen);
    }
}
