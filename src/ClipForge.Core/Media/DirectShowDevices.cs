using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ClipForge.Core.Media;

/// <summary>Reading ffmpeg's DirectShow device list and choosing a microphone from it.</summary>
public static partial class DirectShowDevices
{
    /// <summary>Audio device names from ffmpeg's "-list_devices" output (lines like <c>"Mic In (Wave:3)" (audio)</c>).</summary>
    public static IReadOnlyList<string> ParseAudioDevices(string listing) =>
        DeviceLine().Matches(listing).Select(m => m.Groups[1].Value).Distinct().ToList();

    /// <summary>
    /// Device name → its "Alternative name" (moniker) from the same listing. ffmpeg's
    /// dshow input splits on ':' (it separates video from audio), so a name such as
    /// "Mic In (Elgato Wave:3)" fails with "Malformed dshow input string"; the moniker
    /// has no colon and always works.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ParseMonikers(string listing)
    {
        var monikers = new Dictionary<string, string>(StringComparer.Ordinal);
        string? audioName = null;
        foreach (var line in listing.Split('\n'))
        {
            if (DeviceLine().Match(line) is { Success: true } device)
            {
                audioName = device.Groups[1].Value;
                continue;
            }
            if (audioName is not null && MonikerLine().Match(line) is { Success: true } moniker)
                monikers.TryAdd(audioName, moniker.Groups[1].Value);
            audioName = null;
        }
        return monikers;
    }

    /// <summary>The value for ffmpeg's <c>-i</c> with <c>-f dshow</c>: the moniker when known, else the name.</summary>
    public static string InputFor(string name, IReadOnlyDictionary<string, string> monikers) =>
        "audio=" + (monikers.TryGetValue(name, out var moniker) ? moniker : name);

    /// <summary>
    /// Picks the DirectShow device for a Windows device name: an exact match, then
    /// one name containing the other (DirectShow sometimes shortens names), else
    /// the first microphone. Null when there are none.
    /// </summary>
    public static string? PickDevice(IReadOnlyList<string> devices, string? preferred)
    {
        if (devices.Count == 0)
            return null;
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            var exact = devices.FirstOrDefault(d => string.Equals(d, preferred, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return exact;
            var close = devices.FirstOrDefault(d => preferred.Contains(d, StringComparison.OrdinalIgnoreCase) || d.Contains(preferred, StringComparison.OrdinalIgnoreCase));
            if (close is not null)
                return close;
        }
        return devices[0];
    }

    [GeneratedRegex(@"""([^""]+)"" \(audio\)")]
    private static partial Regex DeviceLine();

    [GeneratedRegex(@"Alternative name ""([^""]+)""")]
    private static partial Regex MonikerLine();
}
