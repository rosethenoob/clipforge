using System.Text.RegularExpressions;

namespace ClipForge.Core.Engine;

/// <summary>
/// Recognises engine log lines that are expected and harmless on a normal PC,
/// so Diagnostics can hide them by default instead of alarming people.
/// </summary>
/// <remarks>
/// Examples: the NVIDIA encoder module failing to load on an AMD or Intel
/// machine, or OBS's note that hardware GPU scheduling is on. These lines
/// stay in the log file on disk; only the on-screen list filters them.
/// Keep each pattern narrow: hiding a real problem is worse than showing noise.
///
/// Two come from OBS with the word "error". The CoInitializeEx code means COM was already set up, which main.cpp does on
/// purpose before OBS starts. The UI task is OBS restarting audio monitoring (hearing a source in your headphones) after
/// the default device changed. ClipForge doesn't use monitoring, and its sources follow the new device on their own.
/// </remarks>
public static partial class EngineLogFilter
{
    [GeneratedRegex(
        @"Failed to initialize module 'obs-(nvenc|qsv11)\.dll'" +
        @"|Hardware-Accelerated GPU Scheduling enabled on adapter" +
        @"|nvEncodeAPI(64)?\.dll|NVENC.*not (found|supported)" +
        @"|\[obs-qsv11\].*(not available|no device)" +
        @"|Failed to load '[a-z]{2}-[A-Z]{2}' text for module" +
        @"|WASAPI: Default (output|input) device changed" +
        @"|CoInitializeEx failed: 0x80010106" +
        @"|UI task could not be queued, there's no UI task handler",
        RegexOptions.CultureInvariant)]
    private static partial Regex ExpectedPattern();

    public static bool IsExpected(string line) => ExpectedPattern().IsMatch(line);
}
