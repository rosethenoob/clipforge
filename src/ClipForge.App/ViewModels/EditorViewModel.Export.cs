using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClipForge.App.Services;
using ClipForge.Core.Editing;
using ClipForge.Core.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>The editor's Export panel: its settings, what they lead to, and the export itself.</summary>
public sealed partial class EditorViewModel
{
    private CancellationTokenSource? _exportCancel;
    private bool _loadingExport;

    [ObservableProperty] private ExportPreset _exportPreset = ExportPresets.All[0];
    [ObservableProperty] private int _exportWidth;
    [ObservableProperty] private int _exportHeight;
    [ObservableProperty] private double _exportFps;
    [ObservableProperty] private VideoCodec _exportCodec;
    [ObservableProperty] private EncoderChoice _exportEncoder;
    [ObservableProperty] private ExportQuality _exportQuality;
    [ObservableProperty] private ScalingQuality _exportScaling;
    [ObservableProperty] private bool _normalizeLoudness;
    [ObservableProperty] private string _encoderText = "";
    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _isExporting;
    /// <summary>0 = one mixed track, 1 = the mix, then every sound on a track of its own.</summary>
    [ObservableProperty] private int _exportSound;
    /// <summary>The presets are made for sites that play one track; the choice is for the others.</summary>
    public bool CanSeparateSound => ExportPreset.Id is ExportPresets.MatchId or ExportPresets.CustomId;

    public IReadOnlyList<ExportPreset> Presets { get; } = ExportPresets.All;
    public IReadOnlyList<VideoCodec> Codecs { get; } = Enum.GetValues<VideoCodec>();
    public IReadOnlyList<EncoderChoice> EncoderChoices { get; } = Enum.GetValues<EncoderChoice>();
    public IReadOnlyList<ExportQuality> Qualities { get; } = Enum.GetValues<ExportQuality>();
    public IReadOnlyList<ScalingQuality> ScalingQualities { get; } = Enum.GetValues<ScalingQuality>();
    public IReadOnlyList<double> FpsOptions { get; } = [0, 24, 30, 60, 120];

    public bool IsCustomExport => ExportPreset.Id == ExportPresets.CustomId;

    public string ExportSizeText
    {
        get
        {
            if (Project is not { } project)
                return "";
            var (w, h, fps) = TimelineRenderer.OutputFormat(project, new RenderOptions());
            return $"{w} × {h}, {fps:0.##} fps, {Formatting.Duration(Ticks.ToSeconds(project.Timeline.Duration))}";
        }
    }

    private void LoadExportSettings(ExportSettings export)
    {
        _loadingExport = true;
        ExportPreset = ExportPresets.Find(export.PresetId);
        ExportWidth = export.Width;
        ExportHeight = export.Height;
        ExportFps = export.Fps;
        ExportCodec = export.Codec;
        ExportEncoder = export.Encoder;
        ExportQuality = export.Quality;
        ExportScaling = export.Scaling;
        NormalizeLoudness = export.NormalizeLoudness;
        ExportSound = export.SeparateSound ? 1 : 0;
        _loadingExport = false;
        _ = UpdateEncoderTextAsync();
    }

    partial void OnExportPresetChanged(ExportPreset value)
    {
        OnPropertyChanged(nameof(IsCustomExport));
        OnPropertyChanged(nameof(CanSeparateSound));
        if (_loadingExport || Project is null)
            return;
        _loadingExport = true;
        if (value.Id != ExportPresets.CustomId)
        {
            ExportWidth = value.Width;
            ExportHeight = value.Height;
            ExportFps = value.Fps;
            ExportQuality = value.Quality;
            NormalizeLoudness = value.NormalizeLoudness;
        }
        _loadingExport = false;
        // A social preset also reshapes the frame, so what you see is what you export.
        if (value.Shape is { } shape && shape != Shape)
            SetShape(shape);
        SaveExportSettings();
    }

    partial void OnExportWidthChanged(int value) => SaveExportSettings();
    partial void OnExportHeightChanged(int value) => SaveExportSettings();
    partial void OnExportFpsChanged(double value) => SaveExportSettings();
    partial void OnExportCodecChanged(VideoCodec value) { SaveExportSettings(); _ = UpdateEncoderTextAsync(); }
    partial void OnExportEncoderChanged(EncoderChoice value) { SaveExportSettings(); _ = UpdateEncoderTextAsync(); }
    partial void OnExportQualityChanged(ExportQuality value) => SaveExportSettings();
    partial void OnExportScalingChanged(ScalingQuality value) => SaveExportSettings();
    partial void OnNormalizeLoudnessChanged(bool value) => SaveExportSettings();
    partial void OnExportSoundChanged(int value) => SaveExportSettings();

    private void SaveExportSettings()
    {
        if (_loadingExport || Project is not { } project)
            return;
        var export = new ExportSettings
        {
            PresetId = ExportPreset.Id,
            Width = ExportWidth > 0 ? ExportPresets.Even(Math.Clamp(ExportWidth, 16, 7680)) : 0,
            Height = ExportHeight > 0 ? ExportPresets.Even(Math.Clamp(ExportHeight, 16, 4320)) : 0,
            Fps = Math.Clamp(ExportFps, 0, 240),
            Codec = ExportCodec,
            Encoder = ExportEncoder,
            Quality = ExportQuality,
            Scaling = ExportScaling,
            SeparateSound = CanSeparateSound && ExportSound == 1,
            NormalizeLoudness = NormalizeLoudness,
        };
        if (export != project.Export)
            Apply("change export settings", project with { Export = export }, "export-settings");
        NotifyExportTexts();
    }

    private void NotifyExportTexts()
    {
        OnPropertyChanged(nameof(ExportSizeText));
        OnPropertyChanged(nameof(ExportMethodText));
    }

    /// <summary>Says which of the two very different exports the current choices lead to.</summary>
    public string ExportMethodText
    {
        get
        {
            if (Project is not { } project)
                return "";
            if (StreamCopy.IsPossible(project))
            {
                // A copy can only start where the recording has a keyframe. Someone cutting something private off the
                // start has to know that, so it's said before they export.
                return project.Timeline.Clips[0].SourceIn == 0
                    ? "Copies your clip as it is. This is instant and loses no quality."
                    : "Copies your clip as it is. This is instant and loses no quality, but the video can start up to a second before your cut. Pick High to cut on the exact frame.";
            }
            return ExportQuality switch
            {
                ExportQuality.Original => "Renders your edit at the best quality. The file can be bigger than the original.",
                ExportQuality.High => "Renders at high quality. Good for uploading.",
                ExportQuality.Medium => "Renders a smaller file. Fast scenes may look a little softer.",
                _ => "Renders the smallest file. Fast scenes will look softer.",
            };
        }
    }

    private async Task<string> PickEncoderAsync()
    {
        _hardwareEncoders ??= _services.Media is null ? [] : await EncoderProbe.WorkingHardwareEncodersAsync(_services.Media);
        return EncoderProbe.Pick(ExportEncoder, ExportCodec, _hardwareEncoders);
    }

    private async Task UpdateEncoderTextAsync()
    {
        if (_services.Media is null)
        {
            EncoderText = "Exporting needs ffmpeg, which is missing from the ClipForge folder.";
            return;
        }
        if (_hardwareEncoders is null)
            EncoderText = "Checking your graphics card…";
        var encoder = await PickEncoderAsync();
        var gpuMissing = ExportEncoder != EncoderChoice.Cpu && encoder.StartsWith("lib", StringComparison.Ordinal);
        EncoderText = gpuMissing && ExportEncoder == EncoderChoice.Hardware
            ? "Your graphics card can't encode this format here, so your processor will do it."
            : $"Renders on: {EncoderProbe.Describe(encoder)}";
    }

    /// <summary>Media referenced anywhere on the timeline: main track, overlays and lanes.</summary>
    internal static HashSet<string> UsedMediaIds(Timeline timeline) =>
        timeline.Clips.Select(c => c.MediaId)
            .Concat(timeline.Overlays.Select(o => o.MediaId))
            .Concat(timeline.AudioLanes.SelectMany(l => l.Clips).Select(a => a.MediaId))
            .ToHashSet();

    /// <summary>Files the timeline uses that are gone, by name. Empty when everything is there.</summary>
    private static string MissingFiles(EditProject project)
    {
        var used = UsedMediaIds(project.Timeline);
        return string.Join(", ", project.Media.Where(m => used.Contains(m.Id) && !File.Exists(m.Path)).Select(m => m.Name));
    }

    [RelayCommand]
    private async Task Export()
    {
        if (Project is not { } project || IsExporting)
            return;
        if (_services.Media is not { } media)
        {
            Message = "Exporting needs ffmpeg, which is missing from the ClipForge folder.";
            return;
        }
        if (MissingFiles(project) is { Length: > 0 } missing)
        {
            Message = $"Can't export: {missing} is missing.";
            return;
        }
        IsPlaying = false;
        SaveNow();
        IsExporting = true;
        Progress = 0;
        Message = "Exporting…";
        _exportCancel = new CancellationTokenSource();
        try
        {
            var export = await new EditExporter(media, _services.Library, _services.Clips).ExportAsync(project, _services.LibraryRoot,
                async () => new RenderSetup(await PickEncoderAsync(), PrepareTextImages(project.Timeline)),
                Previews.IsSilent, new Progress<double>(value => Progress = value * 100), _exportCancel.Token);
            _services.NotifyLibraryChanged();
            Progress = 100;
            ExportedFile = export.Path;
            _exportedTracks = export.Info.AudioStreamCount;
            Message = $"Exported to {export.Path}. {SizeComparison(project, export.Info.SizeBytes)}";
        }
        catch (OperationCanceledException)
        {
            Message = "Export cancelled. Nothing was saved.";
        }
        catch (Exception ex)
        {
            Message = "Export failed: " + _services.Describe(ex);
        }
        finally
        {
            IsExporting = false;
            _exportCancel.Dispose();
            _exportCancel = null;
        }
    }

    /// <summary>The new file's size, next to the original's when the edit came from a single file.</summary>
    private static string SizeComparison(EditProject project, long bytes)
    {
        var sources = project.Timeline.Clips.Select(c => c.MediaId).Distinct().ToList();
        return sources.Count == 1 && new FileInfo(project.MediaById[sources[0]].Path) is { Exists: true } original
            ? $"It's {Formatting.Size(bytes)} (the original is {Formatting.Size(original.Length)})."
            : $"It's {Formatting.Size(bytes)}.";
    }

    /// <summary>The last export of this session, for Copy file. Null before the first one.</summary>
    [ObservableProperty] private string? _exportedFile;
    private int _exportedTracks;

    [RelayCommand]
    private async Task CopyExport()
    {
        if (ExportedFile is not { } path)
            return;
        var copied = ClipboardFiles.Copy([await _services.ShareCopies.GetAsync(path, _exportedTracks)]);
        Message = copied > 0 ? "Copied. Paste it wherever you want to share it." : "Couldn't copy the file. Try again in a moment.";
    }

    [RelayCommand]
    private void CancelExport() => _exportCancel?.Cancel();

    [RelayCommand]
    private void RevealExport()
    {
        var directory = Path.Combine(_services.LibraryRoot, "Exports");
        Directory.CreateDirectory(directory);
        ClipActions.RevealInExplorer(Path.Combine(directory, "."));
    }
}
