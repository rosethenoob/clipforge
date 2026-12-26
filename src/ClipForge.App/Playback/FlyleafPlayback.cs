using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using FlyleafLib;
using FlyleafLib.Controls.WPF;
using FlyleafLib.MediaPlayer;

namespace ClipForge.App.Playback;

/// <summary>Plays with Flyleaf (FFmpeg and Direct3D): every format ClipForge records, decoded on the graphics card if it can.</summary>
/// <remarks>
/// The picture is a window of its own that Flyleaf keeps on top of <see cref="View"/>. Page elements can't be drawn over
/// it, and mouse input there goes to that window, so it's passed on.
/// </remarks>
public sealed class FlyleafPlayback : IVideoPlayback
{
    private const double TicksPerSecond = TimeSpan.TicksPerSecond;
    private static readonly TimeSpan FirstPictureTimeout = TimeSpan.FromSeconds(3);

    private readonly Player _player;
    private readonly FlyleafHost _host;
    /// <summary>One file opens or closes at a time, off the UI thread.</summary>
    private readonly SemaphoreSlim _turn = new(1);
    /// <summary>Goes up with every Open and Close, so an older one that finishes late is dropped.</summary>
    private int _request;
    private FileStream? _file; // changed only by whoever has the turn
    private bool _disposed;

    public FlyleafPlayback()
    {
        var config = new Config();
        config.Playback.AutoPlay = false;
        config.Audio.VolumeMax = 100; // the default can be louder than the recording
        config.Subtitles.SearchLocal = false;
        config.Subtitles.SearchOnline = false;
        if (Application.Current.TryFindResource("ViewerColor") is System.Windows.Media.Color background)
            config.Video.BackColor = background; // the bars beside the picture
        _player = new Player(config);
        _player.Subtitles.Enabled = false;
        _player.PropertyChanged += OnPlayerChanged;
        _host = new FlyleafHost
        {
            Visibility = Visibility.Hidden,
            Player = _player,
            KeyBindings = AvailableWindows.None, MouseBindings = AvailableWindows.None,
            AttachedDragMove = AttachedDragMoveOptions.None, AttachedResize = AvailableWindows.None,
            OpenOnDrop = AvailableWindows.None, SwapOnDrop = AvailableWindows.None,
            ToggleFullScreenOnDoubleClick = AvailableWindows.None, PanMoveOnCtrl = AvailableWindows.None, PanZoomOnCtrlWheel = AvailableWindows.None,
        };
        if (_host.Surface is not null)
            PassInputOn();
        else
            _host.SurfaceCreated += (_, _) => PassInputOn();
    }

    public event Action? Opened;
    public event Action<string>? Failed;
    public event Action? Ended;
    public event Action<int>? Clicked;

    public FrameworkElement View => _host;
    public double Position => _player.CurTime / TicksPerSecond;
    public double Length => _player.Duration / TicksPerSecond;
    public double Volume { set => _player.Audio.Volume = (int)Math.Round(Math.Clamp(value, 0, 1) * 100); }
    public double Speed { set => _player.Speed = value; }

    public async void Open(string path)
    {
        var request = ++_request;
        _host.Visibility = Visibility.Hidden;
        string? error;
        await _turn.WaitAsync();
        try
        {
            if (request != _request)
                return;
            error = await Task.Run(() => OpenFile(path));
        }
        finally
        {
            _turn.Release();
        }
        if (request != _request)
            return; // the one that came after it opens or closes next
        if (error is not null)
        {
            Close();
            Failed?.Invoke(error);
            return;
        }
        // Flyleaf draws nothing until it plays or seeks.
        await ShowFirstPictureAsync();
        if (request != _request)
            return;
        _host.Visibility = Visibility.Visible;
        Opened?.Invoke();
    }

    /// <returns>What went wrong, or null.</returns>
    private string? OpenFile(string path)
    {
        try
        {
            CloseFile();
            // Shared for deleting too: a clip can be renamed, moved or deleted while it's shown. Flyleaf's own way of opening files blocks that.
            _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            var result = _player.Open(_file);
            return !result.Success ? result.Error : !_player.Video.IsOpened ? "There's no video in it." : null;
        }
        catch (Exception ex) // from FFmpeg, Direct3D or the drive. Windows' player gets a try whatever it was.
        {
            return ex.Message;
        }
    }

    private void CloseFile()
    {
        _player.Stop();
        _file?.Dispose();
        _file = null;
    }

    private async Task ShowFirstPictureAsync()
    {
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Landed(object? sender, FlyleafSeekResult result) => shown.TrySetResult();
        _player.SeekResultCompleted += Landed;
        _player.SeekAccurate(0);
        await Task.WhenAny(shown.Task, Task.Delay(FirstPictureTimeout));
        _player.SeekResultCompleted -= Landed;
    }

    public async void Close()
    {
        var request = ++_request;
        _host.Visibility = Visibility.Hidden;
        await _turn.WaitAsync();
        try
        {
            if (request == _request && !_disposed)
                await Task.Run(CloseFile);
        }
        finally
        {
            _turn.Release();
        }
    }

    public void Play() => _player.Play();
    public void Pause() => _player.Pause();
    public void Seek(double seconds) => _player.SeekAccurate((int)Math.Round(seconds * 1000));

    public bool StepFrame(int direction)
    {
        if (direction > 0)
            _player.ShowFrameNext();
        else
            _player.ShowFramePrev();
        return true;
    }

    public async void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _request++;
        _player.PropertyChanged -= OnPlayerChanged;
        await _turn.WaitAsync(); // a file may still be opening. The turn is never given back: nothing may use the player anymore.
        _player.Dispose();
        _host.Dispose();
        _file?.Dispose();
    }

    private void OnPlayerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Player.Status) && _player.Status == Status.Ended && _host.Visibility == Visibility.Visible)
            Ended?.Invoke();
    }

    /// <summary>The wheel over the picture scrolls the page, as it does next to it.</summary>
    private void PassInputOn()
    {
        var surface = _host.Surface;
        surface.Cursor = Cursors.Hand;
        // Before Flyleaf's own handler, which would move the keyboard focus away from the page.
        surface.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            Clicked?.Invoke(e.ClickCount);
        };
        surface.PreviewMouseWheel += (_, e) =>
        {
            e.Handled = true;
            _host.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent, Source = _host });
        };
    }
}
