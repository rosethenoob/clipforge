using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClipForge.App.Editor;
using ClipForge.Core.Editing;
using ClipForge.Core.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>
/// Editor stage 2, quick preview: renders part of the edit at low resolution
/// with the export graph, for what the live preview can't show.
/// </summary>
public sealed partial class EditorViewModel
{
    /// <summary>Without marks, the preview covers this much either side of the playhead.</summary>
    private static readonly long PreviewHalfWindow = 3 * Ticks.PerSecond;

    private PreviewRenderCache? _previewCache;
    private CancellationTokenSource? _previewCancel;
    private readonly List<(long From, long To, string Key)> _previewRenders = [];
    private Timeline? _renderedFor;
    private IReadOnlyList<(long From, long To)> _renderedRanges = [];

    private PreviewRenderCache PreviewCache =>
        _previewCache ??= new PreviewRenderCache(Path.Combine(_services.Paths.DataRoot, "cache", "preview"));

    [ObservableProperty] private bool _isRenderingPreview;
    [ObservableProperty] private double _previewProgress;
    /// <summary>The rendered preview being watched, or null for the normal live preview.</summary>
    [ObservableProperty] private string? _previewVideo;
    /// <summary>Timeline time where <see cref="PreviewVideo"/> starts.</summary>
    [ObservableProperty] private long _previewStart;

    public bool IsWatchingPreview => PreviewVideo is not null;

    partial void OnPreviewVideoChanged(string? value) => OnPropertyChanged(nameof(IsWatchingPreview));

    /// <summary>
    /// Ranges whose rendered preview matches the edit as it is now (green on the
    /// render bar). Re-checked only when the timeline changes, not every repaint.
    /// </summary>
    public IReadOnlyList<(long From, long To)> RenderedRanges
    {
        get
        {
            if (Project is not { } project || _previewRenders.Count == 0)
                return [];
            if (ReferenceEquals(project.Timeline, _renderedFor))
                return _renderedRanges;
            _renderedFor = project.Timeline;
            _renderedRanges = _previewRenders
                .Where(r => r.To <= project.Timeline.Duration && PreviewRenderCache.Prepare(project, r.From, r.To).Key == r.Key)
                .Select(r => (r.From, r.To))
                .ToList();
            return _renderedRanges;
        }
    }

    /// <summary>Shift+Space: renders the in–out range (or a few seconds around the playhead) and plays it.</summary>
    [RelayCommand]
    private async Task RenderPreview()
    {
        if (Project is not { } project || IsRenderingPreview)
            return;
        if (_services.Media is null)
        {
            Message = "Previews need ffmpeg, which is missing from the ClipForge folder.";
            return;
        }
        var (from, to) = MarkIn is { } a && MarkOut is { } b && b > a
            ? (a, b)
            : (Math.Max(0, Playhead - PreviewHalfWindow), Math.Min(project.Timeline.Duration, Playhead + PreviewHalfWindow));
        if (to - from < Ticks.Frame(project.Timeline.Canvas.Fps) * 2)
            return;

        var (slice, key) = PreviewRenderCache.Prepare(project, from, to);
        var path = PreviewCache.PathFor(key);
        IsPlaying = false;
        if (!PreviewCache.Has(key))
        {
            if (MissingFiles(slice) is { Length: > 0 } missing)
            {
                Message = $"Can't preview: {missing} is missing.";
                return;
            }
            IsRenderingPreview = true;
            PreviewProgress = 0;
            _previewCancel = new CancellationTokenSource();
            try
            {
                // The GPU encoder (if one works) keeps the preview quick; the renderer
                // falls back to x264 for previews when the export uses something else.
                _hardwareEncoders ??= await EncoderProbe.WorkingHardwareEncodersAsync(_services.Media);
                var encoder = EncoderProbe.Pick(EncoderChoice.Hardware, VideoCodec.H264, _hardwareEncoders);
                var plan = TimelineRenderer.Build(slice, new RenderOptions { VideoEncoder = encoder, Preview = true, TextImages = PrepareTextImages(slice.Timeline) });
                var progress = new Progress<double>(value => PreviewProgress = value * 100);
                await _services.Media.RenderAsync(plan.Arguments, plan.DurationSeconds, path, progress, _previewCancel.Token);
                PreviewCache.Remember(key);
                PreviewCache.Prune();
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is MediaToolException or InvalidOperationException or IOException)
            {
                Message = "The preview couldn't be made: " + ex.Message;
                return;
            }
            finally
            {
                IsRenderingPreview = false;
                _previewCancel?.Dispose();
                _previewCancel = null;
            }
        }
        _previewRenders.RemoveAll(r => r.From == from && r.To == to);
        _previewRenders.Add((from, to, key));
        _renderedFor = null;
        OnPropertyChanged(nameof(RenderedRanges));
        PreviewStart = from;
        PreviewVideo = path;
    }

    /// <summary>Draws text and captions to PNGs for the renderer (UI thread; cached by content).</summary>
    private IReadOnlyDictionary<string, TextImage> PrepareTextImages(Timeline timeline) =>
        TextPictures.Prepare(timeline, Path.Combine(_services.Paths.DataRoot, "cache", "text"));

    [RelayCommand]
    private void CancelPreview() => _previewCancel?.Cancel();

    /// <summary>Esc: back to the live preview at the same point.</summary>
    [RelayCommand]
    public void ClosePreview()
    {
        if (PreviewVideo is null)
            return;
        PreviewVideo = null;
        IsPlaying = false;
    }
}
