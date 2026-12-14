using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipForge.App.Services;
using ClipForge.Core.Engine;
using ClipForge.Core.Settings;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClipForge.App.ViewModels;

/// <summary>
/// Preview page: shows the exact picture going into clips (the engine's
/// composited output), like the preview in OBS Studio.
/// </summary>
/// <remarks>
/// COST: the engine only streams while this page is open and the window is on
/// screen (<see cref="UpdateStreamingAsync"/>), so it costs nothing during play.
///
/// FALLBACK: if this PC can't share the picture between the two processes, the
/// page asks for a small JPEG a few times a second instead and says so.
///
/// LIFECYCLE: the stream ends by itself when the engine restarts or the video
/// settings change. <see cref="_streamVersion"/> goes up with every start and
/// stop, so a reply that arrives late can't bring back a stream that's no
/// longer wanted.
/// </remarks>
public sealed partial class PreviewViewModel : ObservableObject
{
    private const int StillWidth = 960;
    private static readonly TimeSpan StillInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan RateInterval = TimeSpan.FromSeconds(1);

    private readonly AppServices _services;
    private readonly DispatcherTimer _stillTimer = new() { Interval = StillInterval };
    private readonly DispatcherTimer _rateTimer = new() { Interval = RateInterval };
    private readonly Stopwatch _rateClock = new();
    private readonly string _stillPath;
    private LivePreviewSurface? _surface;
    private long _framesAtLastRate;
    private bool _stillBusy;
    private bool _pageOpen;
    private bool _windowShown = true;
    private bool _streamWanted;
    /// <summary>What the engine was last told, or null if it has to be told again.</summary>
    private bool? _recordedOverlaysShown;
    private int _streamVersion;

    [ObservableProperty] private ImageSource? _frame;
    [ObservableProperty] private string _targetText = "";
    [ObservableProperty] private string _formatText = "";
    [ObservableProperty] private string _rateText = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private PreviewMode _mode;
    [ObservableProperty] private bool _showPlugins;

    public PreviewViewModel(AppServices services)
    {
        _services = services;
        _mode = services.GlobalSettings.Preview.Mode;
        _showPlugins = services.GlobalSettings.Preview.ShowPlugins;
        Overlays = new InputOverlaysViewModel(services);
        Overlays.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(InputOverlaysViewModel.ShowsRecordedOverlays) && _streamWanted)
                _ = ShowRecordedOverlaysAsync();
        };
        _stillPath = Path.Combine(services.Paths.DataRoot, "cache", "preview.jpg");
        _stillTimer.Tick += (_, _) => _ = RefreshStillAsync();
        _rateTimer.Tick += (_, _) => UpdateRate();
        services.Engine.StateChanged += () => Formatting.OnUi(OnEngineStateChanged);
        services.Engine.EventReceived += engineEvent =>
        {
            if (engineEvent.Name == "previewReset")
                Formatting.OnUi(() => _ = RestartStreamAsync());
        };
    }

    /// <summary>The Input Overlay plugin, in the panel next to the picture.</summary>
    public InputOverlaysViewModel Overlays { get; }

    /// <summary>The live surface, for the UI checks. Null while stills are shown.</summary>
    internal LivePreviewSurface? Surface => _surface;

    /// <summary>Called when the page is opened or left.</summary>
    public void SetActive(bool active)
    {
        _pageOpen = active;
        if (active)
        {
            UpdateText();
            Overlays.ShowInUse();
        }
        else
        {
            Overlays.Flush();
        }
        _ = UpdateStreamingAsync();
    }

    /// <summary>Called by the view: a minimized window or one in the tray needs no preview.</summary>
    public void SetWindowShown(bool shown)
    {
        if (_windowShown == shown)
            return;
        _windowShown = shown;
        _ = UpdateStreamingAsync();
    }

    partial void OnModeChanged(PreviewMode value)
    {
        _ = RestartStreamAsync();
        SavePreviewSettings();
    }

    partial void OnShowPluginsChanged(bool value) => SavePreviewSettings();

    private void SavePreviewSettings()
    {
        var settings = _services.GlobalSettings;
        var preview = settings.Preview with { Mode = Mode, ShowPlugins = ShowPlugins };
        if (settings.Preview != preview)
            _ = _services.UpdateSettingsAsync(settings with { Preview = preview });
    }

    private void OnEngineStateChanged()
    {
        UpdateText();
        _ = UpdateStreamingAsync();
    }

    private async Task UpdateStreamingAsync()
    {
        var ready = _services.Engine.State == EngineState.Ready;
        if (_pageOpen && !ready)
            Message = "The preview appears once capture has started.";
        var wanted = _pageOpen && _windowShown && ready;
        if (wanted == _streamWanted)
            return;
        _streamWanted = wanted;
        if (wanted)
        {
            _recordedOverlaysShown = null; // the engine may have restarted, and then it shows them
            await ShowRecordedOverlaysAsync();
            await StartStreamAsync();
        }
        else
            await StopStreamAsync(tellEngine: ready);
    }

    /// <summary>Leaves the overlays in use out of the preview while another set is being edited.</summary>
    private async Task ShowRecordedOverlaysAsync()
    {
        var shown = Overlays.ShowsRecordedOverlays;
        if (shown == _recordedOverlaysShown)
            return;
        _recordedOverlaysShown = shown;
        try
        {
            await _services.Engine.SendAsync("setPreviewOverlays", new JsonObject { ["shown"] = shown });
        }
        catch (Exception ex) when (ex is EngineCommandException or TimeoutException)
        {
            _recordedOverlaysShown = null; // sent again when the engine is back
        }
    }

    private async Task RestartStreamAsync()
    {
        // "startPreview" replaces a running stream, so there's no need to stop it first.
        if (_streamWanted)
            await StartStreamAsync();
    }

    private async Task StartStreamAsync()
    {
        var version = ++_streamVersion;
        PreviewStreamInfo? info = null;
        try
        {
            info = PreviewStreamInfo.From(await _services.Engine.SendAsync("startPreview", PreviewStreamInfo.Request(Mode)));
        }
        catch (EngineCommandException)
        {
            // An engine restart ends up here too. It also changes the engine state, which starts the stream again.
        }
        if (version != _streamVersion)
            return;

        CloseSurface();
        var window = Application.Current?.MainWindow;
        _surface = info is null || window is null ? null : LivePreviewSurface.TryOpen(info, new WindowInteropHelper(window).Handle);
        if (_surface is null)
        {
            StartStills();
            return;
        }
        _surface.Lost += () => Formatting.OnUi(() => _ = RestartStreamAsync());
        _stillTimer.Stop();
        Frame = _surface.Image;
        Message = "";
        RateText = _surface.Info.Describe();
        _framesAtLastRate = 0;
        _rateClock.Restart();
        _rateTimer.Start();
    }

    private async Task StopStreamAsync(bool tellEngine)
    {
        _streamVersion++;
        _stillTimer.Stop();
        CloseSurface();
        if (!tellEngine)
            return;
        try
        {
            await _services.Engine.SendAsync("stopPreview");
        }
        catch (EngineCommandException)
        {
            // The engine is gone, and its stream with it.
        }
    }

    private void CloseSurface()
    {
        _rateTimer.Stop();
        if (_surface is null)
            return;
        Frame = null;
        _surface.Dispose();
        _surface = null;
    }

    private void UpdateRate()
    {
        if (_surface is not { } surface)
            return;
        var shown = (surface.FramesShown - _framesAtLastRate) / _rateClock.Elapsed.TotalSeconds;
        _framesAtLastRate = surface.FramesShown;
        _rateClock.Restart();
        RateText = string.Create(CultureInfo.CurrentCulture, $"{surface.Info.Width} × {surface.Info.Height}, {shown:0} fps");
    }

    private void UpdateText()
    {
        var engine = _services.Engine;
        var video = _services.Settings.Video;
        FormatText = $"Clips are recorded at {video.OutputWidth} × {video.OutputHeight}, {video.Fps} fps.";
        TargetText = engine.CaptureTarget switch
        {
            { Kind: "game" } target => $"Recording {GameDetector.NameFromExecutable(target.Executable)}",
            { IsFallback: true } => "No game found, so your monitor is recorded",
            { Kind: "monitor" } => "Recording your monitor",
            { Kind: "window" } => "Recording a window",
            { Kind: "none" } => "Waiting for a game",
            _ => "",
        };
    }

    private void StartStills()
    {
        RateText = "a few still pictures a second, because live video isn't available with this graphics setup.";
        _stillTimer.Start();
        _ = RefreshStillAsync();
    }

    private async Task RefreshStillAsync()
    {
        if (_stillBusy || _services.Engine.State != EngineState.Ready)
            return;
        _stillBusy = true;
        var version = _streamVersion;
        try
        {
            await _services.Engine.SendAsync("previewFrame", new JsonObject { ["path"] = _stillPath, ["width"] = StillWidth });
            // Read the bytes ourselves so the file is never held open while
            // the engine writes the next frame over it.
            var bytes = await File.ReadAllBytesAsync(_stillPath);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            if (version != _streamVersion)
                return;
            Frame = image;
            Message = "";
        }
        catch (Exception ex) when (ex is EngineCommandException or IOException or NotSupportedException or TimeoutException)
        {
            if (version == _streamVersion)
                Message = "Couldn't get a preview frame right now.";
        }
        finally
        {
            _stillBusy = false;
        }
    }
}
