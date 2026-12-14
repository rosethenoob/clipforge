using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Threading;
using ClipForge.Core.Engine;
using ClipForge.Core.Settings;

namespace ClipForge.App.Services;

/// <summary>
/// Decides which process the game sound track listens to, in
/// <see cref="GameAudioMode.Process"/> and <see cref="GameAudioMode.Split"/> mode, and tells the engine.
/// </summary>
/// <remarks>
/// WHY: recording an output device ("default") misses the game entirely when
/// audio is routed through tools like Elgato Wave Link, VB-Cable or Voicemod,
/// because the game plays to a virtual device that isn't the Windows default.
/// Capturing the game's own process avoids the question of devices.
///
/// TARGET RULES, in order:
///  1. the "specific window" from capture settings, if the user set one;
///  2. the game the capture hook attached to;
///  3. a foreground app that fills (almost) the whole monitor, unless it's a
///     known non-game (browser, chat, launcher);
///  4. otherwise keep the previous target while that process is still alive.
///     Alt-tabbing to Discord mustn't move the game track to Discord.
/// With no target the engine records the output device instead, and the UI
/// says so.
/// Runs on a 2-second dispatcher timer: detection is a handful of Win32 calls.
/// </remarks>
public sealed class GameAudioTracker : IDisposable
{
    private readonly AppServices _services;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private int _processId;

    /// <summary>Friendly name of the game whose sound is recorded, or "" when the device is used.</summary>
    public string TargetName { get; private set; } = "";

    public event Action? TargetChanged;

    public GameAudioTracker(AppServices services)
    {
        _services = services;
        _timer.Tick += (_, _) => _ = UpdateAsync();
        _timer.Start();
    }

    private async System.Threading.Tasks.Task UpdateAsync()
    {
        var settings = _services.Settings;
        var engine = _services.Engine;
        if (engine.State != EngineState.Ready)
            return;

        var (spec, name) = settings.Audio.GameAudioMode != GameAudioMode.Device && settings.Audio.Desktop.Enabled
            ? ChooseTarget(settings, engine.CaptureTarget)
            : ("", "");
        if (spec == engine.GameAudioTarget && name == TargetName)
            return;
        try
        {
            await engine.SetGameAudioTargetAsync(spec);
            TargetName = name;
            TargetChanged?.Invoke();
        }
        catch (EngineCommandException)
        {
            // Engine restarting; the next tick tries again.
        }
    }

    private (string Spec, string Name) ChooseTarget(AppSettings settings, CaptureTarget? hook)
    {
        if (!string.IsNullOrWhiteSpace(settings.Capture.WindowSpec))
        {
            var exe = settings.Capture.WindowSpec.Split(':')[^1].Replace("#3A", ":").Replace("#22", "#");
            _processId = 0;
            return (settings.Capture.WindowSpec, GameDetector.NameFromExecutable(exe));
        }
        if (hook is { Kind: "game", Executable.Length: > 0 })
        {
            _processId = 0;
            return (EngineCommands.WindowSpecForExecutable(hook.Executable), GameDetector.NameFromExecutable(hook.Executable));
        }
        var foreground = GameDetector.DetectForeground();
        if (foreground is { IsLarge: true } && !GameDetector.IsKnownNonGame(foreground.Executable))
        {
            _processId = foreground.ProcessId;
            return (EngineCommands.WindowSpecForExecutable(foreground.Executable), foreground.Name);
        }
        if (_processId != 0 && IsAlive(_processId))
            return (_services.Engine.GameAudioTarget, TargetName);
        _processId = 0;
        return ("", "");
    }

    private static bool IsAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public void Dispose() => _timer.Stop();
}
