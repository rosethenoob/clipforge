using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ClipForge.App.ViewModels;
using ClipForge.Core.Library;
using ClipForge.Core.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.Services;

/// <summary>
/// Makes copies of clips that fit under an upload limit. Runs on this PC; nothing is uploaded, the user pastes or
/// drags the result wherever it should go.
/// </summary>
/// <remarks>
/// One copy at a time: each uses a lot of processor, and a game may be running. The state here feeds the strip at the
/// bottom of the Library, and lives outside the page so it survives changing pages or layouts.
/// THREADING: call it from the UI thread; its properties change there.
/// </remarks>
public sealed partial class ShareService(AppServices services) : ObservableObject
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private CancellationTokenSource? _cancel;
    private Task _current = Task.CompletedTask;
    private int _resultTracks;

    [ObservableProperty] private bool _isRunning;
    /// <summary>0 to 1.</summary>
    [ObservableProperty] private double _progress;
    /// <summary>What's happening or how it ended. "" hides the strip.</summary>
    [ObservableProperty] private string _message = "";
    /// <summary>The file Copy file and Show in folder act on, once there is one.</summary>
    [ObservableProperty] private string? _resultPath;

    public Task MakeSmallerCopyAsync(ClipRecord clip, int megabytes) =>
        IsRunning ? Task.CompletedTask : _current = MakeAsync(clip, megabytes);

    private async Task MakeAsync(ClipRecord clip, int megabytes)
    {
        ResultPath = null;
        if (services.Media is not { } media)
        {
            Message = "Making a smaller copy needs ffmpeg, which is missing from the ClipForge folder.";
            return;
        }
        using var cancel = _cancel = new CancellationTokenSource();
        IsRunning = true;
        Progress = 0;
        Message = $"Making a copy under {megabytes} MB…";
        try
        {
            // Read the file rather than trust the library row, which can be out of date.
            var source = await media.ProbeAsync(clip.FilePath, cancel.Token);
            var limit = SizeTarget.Bytes(megabytes);
            if (source.SizeBytes <= limit)
            {
                Message = $"This clip is already under {megabytes} MB, so it doesn't need a smaller copy.";
                ResultPath = clip.FilePath;
                _resultTracks = source.AudioStreamCount;
                return;
            }
            if (SizeTarget.Plan(source, limit) is not { } plan)
            {
                var longest = Formatting.Duration(SizeTarget.LongestSeconds(limit, source.AudioStreamCount > 0));
                Message = $"This clip is too long to fit under {megabytes} MB. The longest that fits is {longest}. Trim it in the Editor or pick a bigger size.";
                return;
            }

            var name = $"{Path.GetFileNameWithoutExtension(clip.FilePath)} under {megabytes} MB.mp4";
            var destination = ClipPathBuilder.MakeUnique(Path.Combine(services.LibraryRoot, "Exports", name));
            var progress = new Progress<double>(value =>
            {
                if (IsRunning)
                    Progress = value;
            });
            var info = await media.CompressToSizeAsync(clip.FilePath, destination, plan, source.DurationSeconds, progress, cancel.Token);
            await services.Library.AddAsync(new FinishedFile(destination, ClipKind.Export) { Info = info, Game = clip.Game, ParentId = clip.Id });
            services.NotifyLibraryChanged();
            ResultPath = destination;
            _resultTracks = info.AudioStreamCount;
            // Decimal, to match the limit it was made for.
            Message = $"Ready: {info.SizeBytes / 1_000_000.0:0.0} MB, {Formatting.Resolution(info.Width, info.Height, info.Fps)}. It's in your Library as an export.";
        }
        catch (OperationCanceledException)
        {
            Message = "";
        }
        catch (Exception ex)
        {
            Message = "Couldn't make the smaller copy. " + services.Describe(ex);
        }
        finally
        {
            IsRunning = false;
            _cancel = null;
        }
    }

    public Task MakeGifAsync(ClipRecord clip, GifSize size) =>
        IsRunning ? Task.CompletedTask : _current = MakeGifCoreAsync(clip, size);

    private async Task MakeGifCoreAsync(ClipRecord clip, GifSize size)
    {
        ResultPath = null;
        if (services.Media is not { } media)
        {
            Message = "Making a GIF needs ffmpeg, which is missing from the ClipForge folder.";
            return;
        }
        using var cancel = _cancel = new CancellationTokenSource();
        IsRunning = true;
        Progress = 0;
        Message = "Making a GIF…";
        try
        {
            var source = await media.ProbeAsync(clip.FilePath, cancel.Token);
            var destination = ClipPathBuilder.MakeUnique(Path.Combine(services.LibraryRoot, "Exports",
                $"{Path.GetFileNameWithoutExtension(clip.FilePath)} {size.Height}p.gif"));
            var progress = new Progress<double>(value =>
            {
                if (IsRunning)
                    Progress = value;
            });
            var info = await media.MakeGifAsync(clip.FilePath, destination, size, source.DurationSeconds, progress, cancel.Token);
            await services.Library.AddAsync(new FinishedFile(destination, ClipKind.Export) { Info = info, Game = clip.Game, ParentId = clip.Id });
            services.NotifyLibraryChanged();
            ResultPath = destination;
            _resultTracks = 0;
            var cut = source.DurationSeconds > GifSize.MaxSeconds ? $" It's the last {GifSize.MaxSeconds} seconds of the clip." : "";
            Message = $"Ready: {info.SizeBytes / 1_000_000.0:0.0} MB.{cut} It's in your Library as an export.";
        }
        catch (OperationCanceledException)
        {
            Message = "";
        }
        catch (Exception ex)
        {
            Message = "Couldn't make the GIF. " + services.Describe(ex);
        }
        finally
        {
            IsRunning = false;
            _cancel = null;
        }
    }

    /// <summary>Stops the copy being made. Its unfinished file is deleted.</summary>
    [RelayCommand]
    private void Stop() => _cancel?.Cancel();

    /// <summary>The clipboard is only ever filled by this button: the user may have copied something else meanwhile.</summary>
    [RelayCommand]
    private async Task CopyResult()
    {
        if (ResultPath is not { } path)
            return;
        Message = ClipboardFiles.Copy([await services.ShareCopies.GetAsync(path, _resultTracks)]) > 0 ? "Copied. Paste it wherever you want to share it." : "Couldn't copy the file. Try again in a moment.";
    }

    [RelayCommand]
    private void RevealResult() => ClipActions.RevealInExplorer(ResultPath ?? "");

    [RelayCommand]
    private void Dismiss()
    {
        Message = "";
        ResultPath = null;
    }

    /// <summary>Cancels and waits until ffmpeg is gone and its unfinished file is deleted (app exit).</summary>
    public async Task ShutDownAsync()
    {
        _cancel?.Cancel();
        await Task.WhenAny(_current, Task.Delay(StopTimeout));
    }
}
