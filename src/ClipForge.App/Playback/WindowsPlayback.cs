using System;
using System.Windows;
using System.Windows.Controls;

namespace ClipForge.App.Playback;

/// <summary>
/// Plays with WPF's MediaElement, the old Windows Media Player engine. It refuses AV1 and is silent for files with several
/// sound tracks, so it needs the copies that <see cref="Services.PlayableMedia"/> makes.
/// </summary>
public sealed class WindowsPlayback : IVideoPlayback
{
    // Manual: it keeps playing while the player moves into the full-screen window and back.
    private readonly MediaElement _media = new()
    {
        LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Manual, ScrubbingEnabled = true, Stretch = System.Windows.Media.Stretch.Uniform,
    };

    public WindowsPlayback()
    {
        _media.MediaOpened += (_, _) => Opened?.Invoke();
        _media.MediaFailed += (_, e) => Failed?.Invoke($"0x{e.ErrorException?.HResult:X8} {e.ErrorException?.Message}");
        _media.MediaEnded += (_, _) => Ended?.Invoke();
    }

    public event Action? Opened;
    public event Action<string>? Failed;
    public event Action? Ended;
    public event Action<int>? Clicked { add { } remove { } }

    public FrameworkElement View => _media;
    public double Position => _media.Position.TotalSeconds;
    public double Length => _media.NaturalDuration.HasTimeSpan ? _media.NaturalDuration.TimeSpan.TotalSeconds : 0;
    public double Volume { set => _media.Volume = value; }
    public double Speed { set => _media.SpeedRatio = value; }

    public void Open(string path)
    {
        _media.Source = new Uri(path);
        // Play then Pause opens the file and shows its first frame without sound.
        _media.Play();
        _media.Pause();
    }

    public void Close()
    {
        _media.Stop();
        _media.Source = null;
    }

    public void Play() => _media.Play();
    public void Pause() => _media.Pause();
    public void Seek(double seconds) => _media.Position = TimeSpan.FromSeconds(seconds);
    public bool StepFrame(int direction) => false;
    public void Dispose() => _media.Close();
}
