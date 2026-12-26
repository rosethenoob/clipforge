using System;
using System.Windows;

namespace ClipForge.App.Playback;

/// <summary>
/// One way of playing a file inside <see cref="Views.ClipPlayer"/>. Everything is called, and every event comes, on the UI thread.
/// </summary>
/// <remarks>
/// WHY two: Flyleaf plays every format ClipForge records, straight from the original file. MediaElement is part of
/// Windows and stands in when Flyleaf's files are missing or it can't open something.
/// </remarks>
public interface IVideoPlayback : IDisposable
{
    /// <summary>The picture. Only visible while a file is open, so whatever is below it on the page can be seen before that.</summary>
    FrameworkElement View { get; }

    /// <summary>In seconds.</summary>
    double Position { get; }

    /// <summary>In seconds, 0 if it isn't known.</summary>
    double Length { get; }

    /// <summary>0 to 1.</summary>
    double Volume { set; }

    double Speed { set; }

    /// <summary>The first picture is there, paused.</summary>
    event Action? Opened;

    /// <summary>The file can't be played this way. With the reason, for the log.</summary>
    event Action<string>? Failed;

    event Action? Ended;

    /// <summary>The picture was clicked, with how many times in a row. Not raised by a picture that's part of the page: the page sees those clicks itself.</summary>
    event Action<int>? Clicked;

    /// <summary>Opens a file in place of the current one. Ends in <see cref="Opened"/> or <see cref="Failed"/>, unless another file or <see cref="Close"/> comes first.</summary>
    void Open(string path);

    /// <summary>Lets go of the file.</summary>
    void Close();

    void Play();
    void Pause();
    void Seek(double seconds);

    /// <summary>Shows the frame after (1) or before (-1) this one. False if this player can only seek there.</summary>
    bool StepFrame(int direction);
}
