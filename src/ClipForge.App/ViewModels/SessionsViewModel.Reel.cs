using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClipForge.Core.Library;
using ClipForge.Core.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

// One click: every bookmark of the session, one after the other, as a single video in the Library.
public sealed partial class SessionsViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMakeReel))]
    private bool _isMakingReel;

    private CancellationTokenSource? _reel;

    /// <summary>Needs the recording and at least one bookmark; not while it's still recording.</summary>
    public bool CanMakeReel => !IsMakingReel && Bookmarks.Count > 0
        && Selected is { IsMissing: false } item && item.Session.Status != SessionStatus.Recording;

    public string ReelHint
    {
        get
        {
            var (before, after) = (_services.Settings.Sessions.BookmarkBeforeSeconds, _services.Settings.Sessions.BookmarkAfterSeconds);
            return $"Joins every bookmark's moment ({before} s before{(after > 0 ? $" and {after} s after" : "")}) into one video in your Library. Moments that overlap play once.";
        }
    }

    [RelayCommand]
    private async Task MakeReel()
    {
        if (!CanMakeReel || Selected is not { } item || _services.Media is not { } media)
            return;
        var session = item.Session;
        var cancel = _reel = new CancellationTokenSource();
        IsMakingReel = true;
        Message = "Making the highlight reel…";
        try
        {
            var info = await media.ProbeAsync(session.FilePath, cancel.Token);
            var lengths = _services.Settings.Sessions;
            var parts = HighlightReel.Parts(Bookmarks.Select(b => b.Bookmark.OffsetSeconds),
                lengths.BookmarkBeforeSeconds, lengths.BookmarkAfterSeconds, info.DurationSeconds);
            if (parts.Count == 0)
            {
                Message = "The bookmarks are past the end of the recording, so there's nothing to put in a reel.";
                return;
            }
            var startedAt = session.StartedUtc.ToLocalTime();
            var storage = _services.Settings.Storage;
            var directory = ClipPathBuilder.BuildDirectory(_services.LibraryRoot, storage.FolderPattern, session.Game, startedAt);
            var total = parts.Sum(p => p.Length);
            var destination = ClipPathBuilder.MakeUnique(Path.Combine(directory,
                ClipPathBuilder.BuildFileName(session.Game, startedAt, ".mp4", "highlight reel", storage.BookmarkNamePattern, total)));
            var progress = new Progress<double>(fraction =>
            {
                if (_reel == cancel)
                    Message = $"Making the highlight reel… {fraction:0%}";
            });
            var reel = await media.MakeHighlightReelAsync(session.FilePath, destination, parts, progress, cancel.Token);
            // Tied to the session, so the timeline doesn't list it as a clip saved while it recorded.
            await _services.Library.AddAsync(new FinishedFile(destination, ClipKind.Clip) { Info = reel, Game = session.Game, SessionId = session.Id });
            _services.NotifyLibraryChanged();
            var moments = parts.Count == 1 ? "1 moment" : $"{parts.Count} moments";
            Message = $"Highlight reel saved: {moments}, {Formatting.Duration(reel.DurationSeconds)}. It's in your Library.";
        }
        catch (OperationCanceledException)
        {
            Message = "Stopped. No reel was saved.";
        }
        catch (Exception ex) when (ex is MediaToolException or IOException)
        {
            Message = "Couldn't make the highlight reel: " + ex.Message;
        }
        finally
        {
            if (_reel == cancel)
                _reel = null;
            cancel.Dispose();
            IsMakingReel = false;
        }
    }

    [RelayCommand]
    private void StopReel() => _reel?.Cancel();
}
