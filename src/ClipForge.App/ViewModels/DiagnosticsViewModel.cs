using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using ClipForge.App.Services;
using ClipForge.Core.Engine;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>
/// Diagnostics screen: live engine health plus the recent activity log.
/// Everything shown is local; the "copy report" button only puts text on the
/// clipboard for the user to share if they choose.
/// </summary>
public sealed partial class DiagnosticsViewModel : ObservableObject
{
    private readonly AppServices _services;

    [ObservableProperty] private string _engineState = "";
    [ObservableProperty] private string _encoder = "";
    [ObservableProperty] private string _fps = "";
    [ObservableProperty] private string _dropped = "";
    [ObservableProperty] private string _resources = "";
    [ObservableProperty] private string _picture = "";
    [ObservableProperty] private string _storage = "";
    [ObservableProperty] private string _versions = "";

    public ObservableCollection<string> Activity { get; } = [];
    /// <summary>Engine messages as shown: routine ones hidden unless <see cref="ShowAllMessages"/>.</summary>
    public ObservableCollection<string> EngineLog { get; } = [];
    // Every line, newest first, so the filter can be toggled without losing history.
    private readonly List<(string Text, bool Expected)> _allEngineLines = [];

    [ObservableProperty] private bool _showAllMessages;
    [ObservableProperty] private string _hiddenMessagesText = "";

    partial void OnShowAllMessagesChanged(bool value) => RebuildEngineLog();

    private void RebuildEngineLog()
    {
        EngineLog.Clear();
        foreach (var (text, expected) in _allEngineLines)
        {
            if (ShowAllMessages || !expected)
                EngineLog.Add(text);
        }
        var hidden = _allEngineLines.Count(l => l.Expected);
        HiddenMessagesText = hidden == 0 || ShowAllMessages ? ""
            : hidden == 1 ? "1 routine message hidden." : $"{hidden} routine messages hidden.";
    }

    public DiagnosticsViewModel(AppServices services)
    {
        _services = services;
        services.Engine.StatsReceived += stats => Formatting.OnUi(() => OnStats(stats));
        services.Engine.StateChanged += () => Formatting.OnUi(RefreshState);
        services.Engine.LogLine += line => Formatting.OnUi(() =>
        {
            _allEngineLines.Insert(0, ($"{DateTime.Now:HH:mm:ss}  {line}", EngineLogFilter.IsExpected(line)));
            if (_allEngineLines.Count > 200)
                _allEngineLines.RemoveAt(_allEngineLines.Count - 1);
            RebuildEngineLog();
        });
        Refresh();
    }

    [RelayCommand]
    public void Refresh()
    {
        RefreshState();
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(_services.LibraryRoot)!);
            Storage = $"{_services.LibraryRoot}\n{Formatting.Size(drive.AvailableFreeSpace)} free of {Formatting.Size(drive.TotalSize)}";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Storage = $"{_services.LibraryRoot}\nThe drive couldn't be read.";
        }
        Activity.Clear();
        foreach (var (timestamp, kind, message) in _services.Clips.RecentActivity(100))
            Activity.Add($"{timestamp.ToLocalTime():MMM d HH:mm}  [{kind}]  {message}");
    }

    private void RefreshState()
    {
        var engine = _services.Engine;
        EngineState = engine.State switch
        {
            Core.Engine.EngineState.Ready => engine.ReplayActive ? "Running, instant replay on" : "Running, instant replay off",
            Core.Engine.EngineState.Faulted => "Stopped: " + engine.FaultMessage,
            Core.Engine.EngineState.Starting => "Starting",
            _ => "Off",
        } + (engine.RestartCount > 0 ? $" (restarted {engine.RestartCount}×)" : "");
        Encoder = string.IsNullOrEmpty(engine.VideoEncoder) ? "Not configured yet" : DescribeEncoder(engine.VideoEncoder);
        var missing = engine.MissingModules.Count > 0 ? $"\nOptional parts not loaded: {string.Join(", ", engine.MissingModules)}" : "";
        Versions = $"ClipForge {typeof(DiagnosticsViewModel).Assembly.GetName().Version}  ·  OBS {engine.ObsVersion}{missing}\nEngine: {_services.EnginePath}\nffmpeg: {_services.Media?.FfmpegPath ?? "not found"}\nData: {_services.Paths.DataRoot}";
    }

    private void OnStats(EngineStats stats)
    {
        Fps = $"{stats.Fps:0.0} of {stats.TargetFps} fps";
        var lagPercent = stats.RenderTotal > 0 ? 100.0 * stats.RenderLagged / stats.RenderTotal : 0;
        var skipPercent = stats.EncoderTotal > 0 ? 100.0 * stats.EncoderSkipped / stats.EncoderTotal : 0;
        Dropped = $"Render lag: {stats.RenderLagged} frames ({lagPercent:0.##}%)  ·  Encoder skipped: {stats.EncoderSkipped} ({skipPercent:0.##}%)  ·  Output dropped: {stats.OutputDropped}";
        Resources = $"Engine CPU {stats.CpuPercent:0.0}%  ·  RAM {stats.MemoryMb} MB  ·  Replay buffer {stats.BufferedSeconds:0} s";
        Picture = stats.HasNoPicture
            ? $"No picture from {stats.CaptureMode} capture yet. If a game is running, try One window or Whole monitor in Settings > What to capture."
            : $"{stats.CaptureMode} capture, {stats.ContentWidth}×{stats.ContentHeight}";
    }

    [RelayCommand]
    private void OpenLogs()
    {
        Directory.CreateDirectory(_services.Paths.LogDirectory);
        ShellOpen.Open(_services.Paths.LogDirectory);
    }

    /// <summary>Copies a plain-text report (no file names from the library, no personal data beyond paths shown above).</summary>
    [RelayCommand]
    private void CopyReport()
    {
        var report = new StringBuilder()
            .AppendLine("ClipForge diagnostics")
            .AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Engine: {EngineState}")
            .AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Encoder: {Encoder}")
            .AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"FPS: {Fps}")
            .AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Frames: {Dropped}")
            .AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Resources: {Resources}")
            .AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Picture: {Picture}")
            .AppendLine(Versions)
            .AppendLine("Recent engine messages:");
        foreach (var line in EngineLog.Take(30))
            report.AppendLine(line);
        System.Windows.Clipboard.SetText(report.ToString());
    }

    public static string DescribeEncoder(string id) => id switch
    {
        _ when id.Contains("nvenc", StringComparison.OrdinalIgnoreCase) => $"NVIDIA NVENC ({id})",
        _ when id.Contains("amf", StringComparison.OrdinalIgnoreCase) => $"AMD hardware encoder ({id})",
        _ when id.Contains("qsv", StringComparison.OrdinalIgnoreCase) => $"Intel Quick Sync ({id})",
        _ when id.Contains("x264", StringComparison.OrdinalIgnoreCase) => $"Software x264, uses your CPU ({id})",
        _ => id,
    };
}
