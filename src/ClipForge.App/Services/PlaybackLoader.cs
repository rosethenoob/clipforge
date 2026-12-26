using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ClipForge.Core.Media;

namespace ClipForge.App.Services;

/// <summary>What a player is asked to show: a whole file, or with <see cref="Start"/> and <see cref="Length"/> a part of it.</summary>
/// <param name="Codec">Video format as ffmpeg names it, "" if unknown.</param>
/// <param name="Seconds">Length of the whole file, 0 if unknown.</param>
public sealed record PlaybackRequest(string Path, string Codec, int AudioTracks, double Seconds)
{
    public double? Start { get; init; }
    public double? Length { get; init; }

    /// <summary>Shown while a copy that only takes a moment is made. Empty = nothing.</summary>
    public string PreparingText { get; init; } = "";

    public string FailedText { get; init; } = "Windows can't play this video here. Use Open with… to play it in another app.";

    /// <summary>How long the part to play is.</summary>
    public double PlayedSeconds => Length ?? Seconds;
}

public enum PlaybackStep { Idle, Preparing, Asking, Converting, Ready, Failed }

/// <summary>
/// Gets one video ready for an in-app player and keeps the page informed: a quick copy, a question before a long
/// conversion, progress, a way to stop, and one attempt at converting a file Windows turned out not to play.
/// With Flyleaf none of that is needed: it plays the original, and the rest is only for files it refuses.
/// </summary>
/// <remarks>
/// Never touches the UI, so it can be tested. <see cref="Changed"/> comes on the thread that called
/// (<see cref="LoadAsync"/> captures its synchronization context), so call it from the UI thread.
/// </remarks>
/// <param name="hasFlyleaf">Whether Flyleaf can play for this page. Null = never, for the Editor: its effects don't work on Flyleaf's picture.</param>
public sealed class PlaybackLoader(PlayableMedia playable, Action<string>? log = null, Func<bool>? hasFlyleaf = null)
{
    private CancellationTokenSource? _work;
    private PlaybackRequest? _request;

    public event Action? Changed;

    public PlaybackStep Step { get; private set; }

    /// <summary>The file to open, once <see cref="Step"/> is Ready.</summary>
    public string? File { get; private set; }

    /// <summary>True if <see cref="File"/> is for Flyleaf: the original, or a part of it with its own streams.</summary>
    public bool PlaysOriginal { get; private set; }

    /// <summary>What to tell the user meanwhile, "" for nothing.</summary>
    public string Message { get; private set; } = "";

    /// <summary>0..1 while converting. 0 until the first frames are done.</summary>
    public double Progress { get; private set; }

    /// <summary>Label of the button that <see cref="ActAsync"/> belongs to, "" for none.</summary>
    public string ActionText => Step switch
    {
        PlaybackStep.Asking => "Convert",
        PlaybackStep.Converting => "Stop converting",
        _ => "",
    };

    /// <summary>Forgets the video. A conversion nobody else waits for is stopped and cleaned up.</summary>
    public void Clear()
    {
        Stop();
        _request = null;
        Show(PlaybackStep.Idle);
    }

    public Task LoadAsync(PlaybackRequest request) => hasFlyleaf?.Invoke() == true ? LoadOriginalAsync(request) : LoadAsync(request, confirmed: false);

    /// <summary>The button: starts the conversion that was asked about, or stops the one that's running.</summary>
    public Task ActAsync()
    {
        if (_request is not { } request)
            return Task.CompletedTask;
        if (Step == PlaybackStep.Asking)
            return LoadAsync(request, confirmed: true);
        if (Step == PlaybackStep.Converting)
        {
            Stop();
            Show(PlaybackStep.Asking, "Stopped. This video has to be converted before it can play here.");
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// The player couldn't open <paramref name="file"/>. After Flyleaf comes Windows' player. There, an original gets one conversion, whatever its format. A
    /// converted copy that doesn't open is thrown away, so it isn't offered again.
    /// </summary>
    public Task PlaybackFailedAsync(string file, string error)
    {
        if (_request is not { } request || !string.Equals(file, File, StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask; // about a video that isn't shown anymore
        log?.Invoke($"The player couldn't open a {(request.Codec.Length > 0 ? request.Codec : "video")} file: {error}");
        if (PlaysOriginal)
            return LoadAsync(request, confirmed: false);
        if (System.IO.File.Exists(request.Path) && !playable.NeedsConversion(request.Path, request.Codec))
        {
            playable.MarkUnplayable(request.Path);
            return LoadAsync(request, confirmed: false);
        }
        Show(PlaybackStep.Failed, request.FailedText); // the player lets go of the file here
        playable.DiscardConverted(file);
        return Task.CompletedTask;
    }

    /// <summary>For Flyleaf: the file as it is. Only a part of a long recording is cut out first, without converting anything.</summary>
    private async Task LoadOriginalAsync(PlaybackRequest request)
    {
        Stop();
        _request = request;
        PlaysOriginal = true;
        if (request is not { Start: { } start, Length: { } length })
        {
            Show(PlaybackStep.Ready, file: request.Path);
            return;
        }
        var work = _work = new CancellationTokenSource();
        Show(PlaybackStep.Preparing, request.PreparingText);
        try
        {
            var part = await playable.GetExcerptAsync(request.Path, start, length);
            if (!work.IsCancellationRequested)
                Show(PlaybackStep.Ready, file: part);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or MediaToolException or System.ComponentModel.Win32Exception)
        {
            log?.Invoke($"Cutting out a part to play failed: {ex.Message}");
            if (!work.IsCancellationRequested)
                Show(PlaybackStep.Failed, request.FailedText);
        }
    }

    /// <summary>For Windows' player: a copy or a conversion if it needs one.</summary>
    private async Task LoadAsync(PlaybackRequest request, bool confirmed)
    {
        Stop();
        _request = request;
        PlaysOriginal = false;
        var work = _work = new CancellationTokenSource();
        var converting = false;
        try
        {
            if (playable.NeedsConversion(request.Path, request.Codec))
            {
                converting = true;
                if (playable.TryGetConverted(request.Path, request.Start, request.Length) is { } made)
                {
                    Show(PlaybackStep.Ready, file: made);
                    return;
                }
                if (!confirmed && PlaybackConversion.AsksFirst(request.PlayedSeconds))
                {
                    Show(PlaybackStep.Asking, $"This video has to be converted before it can play here.{HowLong(request.PlayedSeconds)} Your original file stays as it is.");
                    return;
                }
                Show(PlaybackStep.Converting, ConvertingText(0));
                var progress = new Progress<double>(share =>
                {
                    if (work.IsCancellationRequested || Step != PlaybackStep.Converting)
                        return; // a late report
                    Progress = share;
                    Message = ConvertingText(share);
                    Changed?.Invoke();
                });
                var converted = await playable.ConvertAsync(request.Path, request.Start, request.Length, progress, work.Token);
                if (!work.IsCancellationRequested)
                    Show(PlaybackStep.Ready, file: converted);
                return;
            }
            Show(PlaybackStep.Preparing, request.PreparingText);
            var file = request is { Start: { } start, Length: { } length }
                ? await playable.GetExcerptAsync(request.Path, start, length)
                : await playable.GetAsync(request.Path, request.AudioTracks);
            if (!work.IsCancellationRequested)
                Show(PlaybackStep.Ready, file: file);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            // Another video, or the Stop button. Whoever canceled shows what's next.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException
            or MediaToolException or System.ComponentModel.Win32Exception)
        {
            log?.Invoke($"Getting a video ready to play failed: {ex.Message} {(ex as MediaToolException)?.Details}");
            if (!work.IsCancellationRequested)
                Show(PlaybackStep.Failed, converting ? $"Couldn't convert this video. {Reason(ex)}{request.FailedText}" : request.FailedText);
        }
    }

    private void Stop()
    {
        _work?.Cancel();
        _work = null;
    }

    private void Show(PlaybackStep step, string message = "", string? file = null)
    {
        (Step, Message, File, Progress) = (step, message, file, 0);
        Changed?.Invoke();
    }

    private static string ConvertingText(double share) =>
        share > 0 ? $"Converting so this video can play here… {Math.Floor(share * 100):0}%" : "Converting so this video can play here…";

    private static string HowLong(double seconds) =>
        seconds >= 90 ? $" It's about {Math.Round(seconds / 60):0} minutes long, so that can take a while." : "";

    private static string Reason(Exception ex) => ex is MediaToolException { Message: "The drive is full." } ? "The drive is full. " : "";
}
