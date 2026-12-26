using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ClipForge.App.Playback;
using ClipForge.App.Services;
using ClipForge.App.ViewModels;

namespace ClipForge.App.Views;

/// <summary>A moment marked above the player's time bar.</summary>
public sealed record PlayerMark(double Seconds, string Text);

/// <summary>
/// The in-app video player used by Library and Sessions: seek bar and time,
/// frame steps, play/pause, volume and mute, speed, and full screen. Styled
/// like the Editor's transport so the app has one look for playback.
/// </summary>
/// <remarks>
/// The Editor's own player isn't reused because it's driven by the edit's
/// timeline (it composes clips, text and sounds); this one plays one file.
///
/// The caller decides WHAT to play (<see cref="Source"/>). Its loader also says
/// with what: Flyleaf for the original file, or Windows' player for the copies
/// that needs (see PlaybackLoader and <see cref="IVideoPlayback"/>).
///
/// Full screen moves <c>PlayerRoot</c> (video and controls) into a borderless
/// maximised window and back. Both players keep playing across the move; the
/// control closes the file itself when it is unloaded for real.
///
/// Volume and mute are shared by every player in the app for the session, so
/// turning the sound down in Library is still down in Sessions.
/// </remarks>
public partial class ClipPlayer : UserControl
{
    private static readonly double[] Speeds = [0.25, 0.5, 1, 1.5, 2];
    private const double DefaultVolume = 0.5;
    private static double s_volume = DefaultVolume;
    /// <summary>Level to go back to on unmute. Mute is just volume 0, so the slider always shows what you hear.</summary>
    private static double s_volumeBeforeMute = DefaultVolume;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private IVideoPlayback? _playback;
    private bool _isPlaying;
    private bool _isOpen;
    private bool _updatingSeek;
    private Window? _fullScreen;
    private int _speedIndex = Array.IndexOf(Speeds, 1.0);

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(string), typeof(ClipPlayer), new PropertyMetadata(null, (d, _) => ((ClipPlayer)d).Load()));

    public static readonly DependencyProperty StillProperty = DependencyProperty.Register(
        nameof(Still), typeof(ImageSource), typeof(ClipPlayer));

    public static readonly DependencyProperty AutoPlayProperty = DependencyProperty.Register(
        nameof(AutoPlay), typeof(bool), typeof(ClipPlayer), new PropertyMetadata(false));

    public static readonly DependencyProperty FrameRateProperty = DependencyProperty.Register(
        nameof(FrameRate), typeof(double), typeof(ClipPlayer), new PropertyMetadata(30.0));

    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(
        nameof(Status), typeof(string), typeof(ClipPlayer), new PropertyMetadata("", (d, _) => ((ClipPlayer)d).ShowStatus()));

    public static readonly DependencyProperty VideoHeightProperty = DependencyProperty.Register(
        nameof(VideoHeight), typeof(double), typeof(ClipPlayer), new PropertyMetadata(220.0, (d, _) => ((ClipPlayer)d).ApplyVideoHeight()));

    public static readonly DependencyProperty MarksProperty = DependencyProperty.Register(
        nameof(Marks), typeof(IReadOnlyList<PlayerMark>), typeof(ClipPlayer), new PropertyMetadata(null, (d, _) => ((ClipPlayer)d).ShowMarks()));

    public static readonly DependencyProperty LoaderProperty = DependencyProperty.Register(
        nameof(Loader), typeof(PlaybackLoader), typeof(ClipPlayer), new PropertyMetadata(null, (d, e) => ((ClipPlayer)d).Follow(e.OldValue as PlaybackLoader)));

    /// <summary>
    /// Whatever finds the file for this player. The page still sets <see cref="Source"/> and <see cref="Status"/>;
    /// the player shows the loader's progress and button, and tells it when a file can't be opened.
    /// </summary>
    public PlaybackLoader? Loader { get => (PlaybackLoader?)GetValue(LoaderProperty); set => SetValue(LoaderProperty, value); }

    /// <summary>Moments to mark above the time bar. Clicking one goes there.</summary>
    public IReadOnlyList<PlayerMark>? Marks { get => (IReadOnlyList<PlayerMark>?)GetValue(MarksProperty); set => SetValue(MarksProperty, value); }

    /// <summary>File to play, or null for nothing. Opens paused on the first frame unless <see cref="AutoPlay"/>.</summary>
    public string? Source { get => (string?)GetValue(SourceProperty); set => SetValue(SourceProperty, value); }

    /// <summary>Picture shown until the video opens (the clip's thumbnail, or a screenshot).</summary>
    public ImageSource? Still { get => (ImageSource?)GetValue(StillProperty); set => SetValue(StillProperty, value); }

    public bool AutoPlay { get => (bool)GetValue(AutoPlayProperty); set => SetValue(AutoPlayProperty, value); }

    /// <summary>For the frame-step buttons. Unknown (0) falls back to 30.</summary>
    public double FrameRate { get => (double)GetValue(FrameRateProperty); set => SetValue(FrameRateProperty, value); }

    /// <summary>Text over the video while there's nothing to play yet ("Getting the preview ready…", "File not found").</summary>
    public string Status { get => (string)GetValue(StatusProperty); set => SetValue(StatusProperty, value); }

    public double VideoHeight { get => (double)GetValue(VideoHeightProperty); set => SetValue(VideoHeightProperty, value); }

    /// <summary>Where playback is, in seconds.</summary>
    public double CurrentSeconds => _playback?.Position ?? 0;

    /// <summary>What plays the video at the moment, for checks.</summary>
    internal IVideoPlayback? Playback => _playback;

    public ClipPlayer()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => UpdatePosition();
        ShowSpeed();
        VolumeSlider.Value = s_volume;
        ApplySound();
        PreviewKeyDown += (_, e) => e.Handled = HandleKey(e.Key);
        Loaded += (_, _) =>
        {
            // Another player may have changed the shared volume while this one was off screen.
            VolumeSlider.Value = s_volume;
            ApplySound();
            Follow(Loader);
        };
        Unloaded += (_, _) =>
        {
            if (_fullScreen is not null)
                return; // just the move into the full-screen window
            LetGo();
            // The loader can outlive this control.
            if (Loader is { } loader)
                loader.Changed -= ShowLoader;
        };
        SetTransportEnabled(false);
    }

    // ---- Public controls (keyboard shortcuts of the page around the player) ----

    public void TogglePlay()
    {
        if (!_isOpen)
            return;
        if (_isPlaying)
            Pause();
        else
            Play();
    }

    /// <summary>Jumps to <paramref name="seconds"/> (clamped to the clip), optionally playing from there.</summary>
    public void SeekTo(double seconds, bool play = false)
    {
        if (!_isOpen)
            return;
        _playback!.Seek(Math.Clamp(seconds, 0, Math.Max(0, Seek.Maximum)));
        UpdatePosition();
        if (play)
            Play();
    }

    public void Play()
    {
        if (!_isOpen)
            return;
        _playback!.Play();
        _isPlaying = true;
        PlayButton.Content = "\uE769";
        _timer.Start();
    }

    public void Pause()
    {
        _playback?.Pause();
        _isPlaying = false;
        PlayButton.Content = "\uE768";
        _timer.Stop();
        UpdatePosition();
    }

    /// <summary>The player's own keys. Returns true if the key was used.</summary>
    public bool HandleKey(Key key)
    {
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        switch (key)
        {
            case Key.Space when _isOpen:
                TogglePlay();
                return true;
            case Key.Left when _isOpen:
                if (shift)
                    Jump(-5);
                else
                    StepFrame(-1);
                return true;
            case Key.Right when _isOpen:
                if (shift)
                    Jump(5);
                else
                    StepFrame(1);
                return true;
            case Key.M:
                OnMute(this, new RoutedEventArgs());
                return true;
            case Key.F when Keyboard.Modifiers == ModifierKeys.None:
                ToggleFullScreen();
                return true;
            case Key.Escape when _fullScreen is not null:
                ToggleFullScreen();
                return true;
            default:
                return false;
        }
    }

    // ---- Loading ----------------------------------------------------------------

    private void Load()
    {
        _timer.Stop();
        _isPlaying = false;
        _isOpen = false;
        PlayButton.Content = "\uE768";
        _playback?.Close();
        StillImage.Visibility = Visibility.Visible;
        SetTransportEnabled(false);
        _updatingSeek = true;
        Seek.Value = 0;
        Seek.Maximum = 1; // with an empty range the slider draws its knob at the end
        _updatingSeek = false;
        TimeText.Text = "0:00";
        LengthText.Text = " / 0:00";
        ShowMarks();
        ShowStatus();
        if (string.IsNullOrEmpty(Source))
            return;
        var direct = Loader?.PlaysOriginal == true;
        try
        {
            if (_playback is null || _playback is FlyleafPlayback != direct)
                Use(direct ? new FlyleafPlayback() : new WindowsPlayback());
        }
        catch (Exception ex) when (direct) // no usable graphics device, for example. It can fail in many ways, and the loader has another one.
        {
            OnFailed(ex.Message);
            return;
        }
        _playback!.Open(Source);
    }

    /// <summary>Puts another player in, in place of the current one.</summary>
    private void Use(IVideoPlayback playback)
    {
        LetGo();
        playback.Opened += OnOpened;
        playback.Failed += OnFailed;
        playback.Ended += OnEnded;
        playback.Clicked += OnPictureClicked;
        _playback = playback;
        Picture.Child = playback.View;
    }

    private void LetGo()
    {
        _timer.Stop();
        _isOpen = false;
        Picture.Child = null;
        if (_playback is not { } old)
            return;
        _playback = null;
        old.Opened -= OnOpened;
        old.Failed -= OnFailed;
        old.Ended -= OnEnded;
        old.Clicked -= OnPictureClicked;
        old.Dispose();
    }

    private void ShowStatus() => MessageText.Text = Status ?? "";

    private void Follow(PlaybackLoader? old)
    {
        if (old is not null)
            old.Changed -= ShowLoader;
        if (Loader is { } loader)
            loader.Changed += ShowLoader;
        ShowLoader();
    }

    /// <summary>The bar and button of a conversion. Text over the still picture gets a plate, so it can be read.</summary>
    private void ShowLoader()
    {
        var step = Loader?.Step ?? PlaybackStep.Idle;
        var busy = step == PlaybackStep.Converting;
        ConvertBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ConvertBar.IsIndeterminate = busy && Loader!.Progress <= 0; // it moves even before the first percent
        ConvertBar.Value = Loader?.Progress ?? 0;
        ConvertButton.Content = Loader?.ActionText;
        ConvertButton.Visibility = string.IsNullOrEmpty(Loader?.ActionText) ? Visibility.Collapsed : Visibility.Visible;
        if (step is PlaybackStep.Converting or PlaybackStep.Asking or PlaybackStep.Failed)
        {
            MessagePlate.SetResourceReference(Border.BackgroundProperty, "OverlayPlateBrush");
            MessageText.SetResourceReference(TextBlock.ForegroundProperty, "ViewerTextBrush");
        }
        else
        {
            MessagePlate.Background = null;
            MessageText.SetResourceReference(TextBlock.ForegroundProperty, "ViewerTextMutedBrush");
        }
    }

    private void OnConvertClick(object sender, RoutedEventArgs e) => _ = Loader?.ActAsync();

    private void OnOpened()
    {
        _isOpen = true;
        StillImage.Visibility = Visibility.Collapsed;
        SetTransportEnabled(true);
        Seek.Maximum = _playback!.Length;
        LengthText.Text = " / " + Clock(Seek.Maximum);
        ShowMarks();
        _playback.Speed = Speeds[_speedIndex];
        ApplySound();
        UpdatePosition();
        if (AutoPlay)
            Play();
    }

    private void OnFailed(string error)
    {
        // Often a format this player doesn't know (Windows' one never plays AV1). The file itself is fine.
        _isOpen = false;
        SetTransportEnabled(false);
        if (Loader is { } loader && Source is { } source)
        {
            // Later: changing the source from inside its own failure event leaves the MediaElement stuck.
            Dispatcher.BeginInvoke(() => loader.PlaybackFailedAsync(source, error));
            return;
        }
        MessageText.Text = "Windows can't play this video here. Use Open with… to play it in another app.";
    }

    private void OnEnded()
    {
        Pause();
        _playback!.Seek(0);
        UpdatePosition();
    }

    private void SetTransportEnabled(bool enabled)
    {
        Transport.IsEnabled = enabled;
        Seek.IsEnabled = enabled;
    }

    // ---- Marks --------------------------------------------------------------------

    /// <summary>Puts a button above the time bar for every mark. Nothing is shown before the length is known.</summary>
    private void ShowMarks()
    {
        MarkBar.Children.Clear();
        var marks = _isOpen && Seek.Maximum > 0 ? Marks ?? [] : [];
        MarkBar.Visibility = marks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var mark in marks)
        {
            var button = new Button { Style = (Style)Resources["MarkButton"], ToolTip = mark.Text, Tag = mark };
            System.Windows.Automation.AutomationProperties.SetName(button, mark.Text);
            button.Click += (_, _) => SeekTo(mark.Seconds);
            MarkBar.Children.Add(button);
        }
        PlaceMarks();
    }

    private void OnMarkBarSizeChanged(object sender, SizeChangedEventArgs e) => PlaceMarks();

    private void PlaceMarks()
    {
        const double knob = 14; // the slider's knob: its middle only reaches half of this from either end
        foreach (Button button in MarkBar.Children)
        {
            var share = Math.Clamp(((PlayerMark)button.Tag).Seconds / Seek.Maximum, 0, 1);
            Canvas.SetLeft(button, knob / 2 + (MarkBar.ActualWidth - knob) * share - button.Width / 2);
        }
    }

    // ---- Transport ----------------------------------------------------------------

    private double FrameSeconds => 1 / (FrameRate > 1 ? FrameRate : 30);

    private void Jump(double seconds)
    {
        _playback!.Seek(Math.Clamp(CurrentSeconds + seconds, 0, Math.Max(0, Seek.Maximum)));
        UpdatePosition();
    }

    /// <param name="direction">1 for the next frame, -1 for the one before.</param>
    private void StepFrame(int direction)
    {
        if (_isPlaying)
            Pause(); // a step only makes sense on a still picture
        if (_playback!.StepFrame(direction))
            UpdatePosition();
        else
            Jump(direction * FrameSeconds);
    }

    private void OnPlayPause(object sender, RoutedEventArgs e) => TogglePlay();
    private void OnFrameBack(object sender, RoutedEventArgs e) => StepFrame(-1);
    private void OnFrameForward(object sender, RoutedEventArgs e) => StepFrame(1);

    private void OnVideoClick(object sender, MouseButtonEventArgs e)
    {
        OnPictureClicked(e.ClickCount);
        e.Handled = true;
    }

    private void OnPictureClicked(int clicks)
    {
        if (clicks == 2)
            ToggleFullScreen();
        else
            TogglePlay();
    }

    private void OnSeek(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSeek || !_isOpen)
            return;
        _playback!.Seek(e.NewValue);
        UpdatePosition();
    }

    private void UpdatePosition()
    {
        var seconds = CurrentSeconds;
        _updatingSeek = true;
        Seek.Value = Math.Min(seconds, Seek.Maximum);
        _updatingSeek = false;
        TimeText.Text = Clock(seconds);
    }

    /// <summary>"0:00" at the start (Formatting.Duration leaves zero blank, which suits lists, not a clock).</summary>
    private static string Clock(double seconds) => seconds < 0.5 ? "0:00" : Formatting.Duration(seconds);

    // Click steps up through the speeds and wraps (2× back to 0.25×); right-click steps down.
    private void OnSpeed(object sender, RoutedEventArgs e) => SetSpeed(_speedIndex + 1);

    private void OnSpeedBack(object sender, MouseButtonEventArgs e)
    {
        SetSpeed(_speedIndex - 1);
        e.Handled = true;
    }

    private void SetSpeed(int index)
    {
        _speedIndex = (index % Speeds.Length + Speeds.Length) % Speeds.Length;
        ShowSpeed();
        if (_isOpen)
            _playback!.Speed = Speeds[_speedIndex];
    }

    private void ShowSpeed() => SpeedButton.Content = Speeds[_speedIndex].ToString("0.##", CultureInfo.CurrentCulture) + "×";

    private void OnVolume(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        s_volume = e.NewValue;
        ApplySound();
    }

    /// <summary>Mute drops the slider to 0; unmute puts it back where it was.</summary>
    private void OnMute(object sender, RoutedEventArgs e)
    {
        if (s_volume > 0)
        {
            s_volumeBeforeMute = s_volume;
            VolumeSlider.Value = 0;
        }
        else
            VolumeSlider.Value = s_volumeBeforeMute > 0 ? s_volumeBeforeMute : DefaultVolume;
    }

    private void ApplySound()
    {
        if (_playback is not null)
            _playback.Volume = s_volume;
        var muted = s_volume <= 0;
        MuteButton.Content = muted ? "\uE74F" : "\uE767";
        MuteButton.ToolTip = muted ? "Unmute (M)" : "Mute (M)";
    }

    // ---- Full screen ----------------------------------------------------------------

    private void OnFullScreen(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void ToggleFullScreen()
    {
        if (_fullScreen is not null)
            ExitFullScreen(closeWindow: true);
        else
            EnterFullScreen();
    }

    private void EnterFullScreen()
    {
        Host.Child = null;
        VideoRow.Height = new GridLength(1, GridUnitType.Star);
        FullScreenButton.Content = "\uE73F";
        var owner = Window.GetWindow(this);
        var window = new Window
        {
            Content = PlayerRoot,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Background = Brushes.Black,
            ShowInTaskbar = false,
            Owner = owner,
            Title = "ClipForge player",
            WindowStartupLocation = WindowStartupLocation.Manual,
        };
        // Positioned on the app's monitor BEFORE it's shown maximised: WPF maximises a window on the
        // monitor its normal bounds are on (the primary one if they're left unset). One step, so the
        // video surface is created at full size once; maximising after Show resized it while playing,
        // which left smeared frames (see 03d in the snapshot run).
        PlaceOnMonitorOf(owner, window);
        window.WindowState = WindowState.Maximized;
        window.PreviewKeyDown += (_, e) => e.Handled = HandleKey(e.Key);
        // Closed some other way (Alt+F4): still put the player back on the page. While it's closing, because Flyleaf's
        // picture is a child window and would be destroyed with this one.
        window.Closing += (_, _) =>
        {
            if (ReferenceEquals(_fullScreen, window))
                ExitFullScreen(closeWindow: false);
        };
        _fullScreen = window;
        window.Show();
        window.Activate();
    }


    /// <summary>
    /// Puts <paramref name="window"/> over the whole monitor the app's main
    /// window is on (the one holding most of it), so full screen happens on
    /// that screen rather than the primary one.
    /// </summary>
    /// <remarks>
    /// Monitor bounds come in device pixels; WPF positions in device-independent
    /// units, so they're converted with the app window's DPI (the full-screen
    /// window lands on that same monitor, so its DPI applies).
    /// </remarks>
    private static void PlaceOnMonitorOf(Window? owner, Window window)
    {
        if (owner is null || PresentationSource.FromVisual(owner)?.CompositionTarget is not { } target)
            return;
        const uint MonitorDefaultToNearest = 2;
        var handle = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
        var monitor = Services.NativeMethods.MonitorFromWindow(handle, MonitorDefaultToNearest);
        var info = new Services.NativeMethods.MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<Services.NativeMethods.MonitorInfo>() };
        if (monitor == IntPtr.Zero || !Services.NativeMethods.GetMonitorInfo(monitor, ref info))
            return;
        var fromDevice = target.TransformFromDevice;
        var topLeft = fromDevice.Transform(new Point(info.Monitor.Left, info.Monitor.Top));
        var bottomRight = fromDevice.Transform(new Point(info.Monitor.Right, info.Monitor.Bottom));
        window.Left = topLeft.X;
        window.Top = topLeft.Y;
        window.Width = bottomRight.X - topLeft.X;
        window.Height = bottomRight.Y - topLeft.Y;
    }

    private void ExitFullScreen(bool closeWindow)
    {
        var window = _fullScreen!;
        _fullScreen = null;
        window.Content = null;
        Host.Child = PlayerRoot;
        ApplyVideoHeight();
        FullScreenButton.Content = "\uE740";
        if (closeWindow)
            window.Close(); // after the move, see EnterFullScreen
        if (!IsLoaded)
        {
            // The page went away while full screen (Unloaded skipped the clean-up then).
            LetGo();
        }
    }

    /// <summary>
    /// Below this width, centring play/pause would leave the volume slider
    /// tiny (the Library pane), so the right-hand controls take only the room
    /// they need and the slider gets the rest.
    /// </summary>
    private const double NarrowTransportWidth = 520;

    private void OnTransportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < NarrowTransportWidth;
        var wanted = narrow ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        if (RightColumn.Width != wanted)
            RightColumn.Width = wanted;
    }

    private void ApplyVideoHeight()
    {
        if (_fullScreen is null)
            VideoRow.Height = new GridLength(VideoHeight);
    }
}
