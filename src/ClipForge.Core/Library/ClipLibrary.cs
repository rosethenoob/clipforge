using ClipForge.Core.Editing;
using ClipForge.Core.Media;
using ClipForge.Core.Settings;
using ClipForge.Core.Storage;

namespace ClipForge.Core.Library;

/// <summary>A file that is complete and belongs in the Library.</summary>
public sealed record FinishedFile(string Path, ClipKind Kind)
{
    public string Game { get; init; } = "";
    /// <summary>Null keeps the date of an entry that's already there, or means now for a new one.</summary>
    public DateTime? CreatedUtc { get; init; }
    /// <summary>What the file contains, if the caller already checked it. Otherwise a video is read here.</summary>
    public MediaInfo? Info { get; init; }
    /// <summary>For pictures, which aren't read here.</summary>
    public int Width { get; init; }
    public int Height { get; init; }
    public string ParentId { get; init; } = "";
    public string SessionId { get; init; } = "";
    public ClipStatus Status { get; init; } = ClipStatus.Ready;
}

/// <summary>The edit that's open in the Editor right now. Its newest changes may not be saved yet.</summary>
public interface IOpenEdit
{
    EditProject? Project { get; }
    void FileMoved(string from, string to);
}

/// <summary>The file kept its old name. The message is meant for the user.</summary>
public sealed class RenameFailedException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// The Library: which files are in it, what's known about them, and which of
/// them automatic cleanup may delete. Everything that adds, renames, marks or
/// removes a file goes through here.
/// </summary>
/// <remarks>
/// WHY ONE PLACE: a file can be mentioned by its Library entry, a session with
/// bookmarks, saved edits and the edit that's open. When each page kept those
/// in step by itself, they disagreed: a renamed recording was missing from
/// Sessions, and cleanup deleted clips that an edit still needed.
///
/// ONE ENTRY PER FILE: entries are matched by path, so adding a file twice
/// (a rescan while a recording ends) updates the entry and keeps its marks.
///
/// THREADING: safe to call from any thread, except <see cref="Rename"/>, which
/// changes the open edit and has to run on the thread that owns it.
/// </remarks>
/// <param name="media">Null without ffmpeg: there are no thumbnails then, and videos need <see cref="FinishedFile.Info"/>.</param>
/// <param name="recycle">Moves a file to the Recycle Bin. Passed in because that needs Windows, and so tests don't fill the real one.</param>
public sealed partial class ClipLibrary(IClipIndex index, EditProjectStore edits, string thumbnailDirectory, MediaTools? media, Action<string> recycle)
{
    // Held while looking an entry up by path and writing it, so two threads can't both add the same file.
    private readonly object _addLock = new();

    /// <summary>Set by the Editor. Null in tests and until the Editor exists.</summary>
    public IOpenEdit? OpenEdit { get; set; }

    // ---- Adding ---------------------------------------------------------------

    /// <summary>Adds a file ClipForge made, or updates its entry if it's already listed. What the user set on it stays.</summary>
    /// <exception cref="MediaToolException">The video can't be read.</exception>
    public async Task<ClipRecord> AddAsync(FinishedFile file, CancellationToken cancellationToken = default)
    {
        var draft = await DescribeAsync(file, ClipOrigin.ClipForge, cancellationToken).ConfigureAwait(false);
        lock (_addLock)
        {
            var record = index.GetByPath(file.Path) is { } existing ? Merge(existing, draft, file) : draft;
            index.Upsert(record);
            return record;
        }
    }

    /// <summary>
    /// Lists a file that's about to be written, so a crash from here on leaves
    /// a trace. <see cref="AddAsync"/> completes the entry; <see cref="Discard"/> drops it.
    /// </summary>
    internal void Reserve(ClipRecord processing) => index.Upsert(processing with { Status = ClipStatus.Processing, Origin = ClipOrigin.ClipForge });

    internal void Discard(ClipRecord processing) => index.Delete(processing.Id);

    private static ClipRecord Merge(ClipRecord existing, ClipRecord draft, FinishedFile file) => existing with
    {
        Kind = draft.Kind,
        Status = draft.Status,
        Origin = draft.Origin,
        Game = draft.Game.Length > 0 ? draft.Game : existing.Game,
        CreatedUtc = file.CreatedUtc ?? existing.CreatedUtc,
        DurationSeconds = draft.DurationSeconds,
        Width = draft.Width,
        Height = draft.Height,
        Fps = draft.Fps,
        SizeBytes = draft.SizeBytes,
        VideoCodec = draft.VideoCodec,
        AudioTracks = draft.AudioTracks,
        ThumbnailPath = draft.ThumbnailPath.Length > 0 ? draft.ThumbnailPath : existing.ThumbnailPath,
        ParentId = draft.ParentId.Length > 0 ? draft.ParentId : existing.ParentId,
        SessionId = draft.SessionId.Length > 0 ? draft.SessionId : existing.SessionId,
    };

    private async Task<ClipRecord> DescribeAsync(FinishedFile file, ClipOrigin origin, CancellationToken cancellationToken)
    {
        var isPicture = file.Kind == ClipKind.Screenshot;
        var info = file.Info;
        if (info is null && !isPicture)
        {
            info = media is null
                ? throw new MediaToolException("ffmpeg is missing from the ClipForge folder, so the video can't be read.")
                : await media.ProbeAsync(file.Path, cancellationToken).ConfigureAwait(false);
        }
        // Thumbnails are named after the entry, so an existing one is replaced rather than left behind.
        var id = index.GetByPath(file.Path)?.Id ?? Guid.NewGuid().ToString("N");
        var thumbnail = isPicture ? file.Path : await TryThumbnailAsync(id, file, info!.DurationSeconds, cancellationToken).ConfigureAwait(false);
        return new ClipRecord
        {
            Id = id,
            FilePath = file.Path,
            Kind = file.Kind,
            Status = file.Status,
            Origin = origin,
            Title = Path.GetFileNameWithoutExtension(file.Path),
            Game = file.Game,
            CreatedUtc = file.CreatedUtc ?? DateTime.UtcNow,
            DurationSeconds = info?.DurationSeconds ?? 0,
            Width = info?.Width ?? file.Width,
            Height = info?.Height ?? file.Height,
            Fps = info?.Fps ?? 0,
            SizeBytes = info?.SizeBytes ?? new FileInfo(file.Path).Length,
            VideoCodec = info?.VideoCodec ?? "",
            AudioTracks = info?.AudioStreamCount ?? 0,
            ThumbnailPath = thumbnail ?? "",
            ParentId = file.ParentId,
            SessionId = file.SessionId,
        };
    }

    private async Task<string?> TryThumbnailAsync(string id, FinishedFile file, double durationSeconds, CancellationToken cancellationToken)
    {
        if (media is null)
            return null;
        var thumbnail = Path.Combine(thumbnailDirectory, id + ".jpg");
        // A frame about a third in usually says more than the first one. Recordings can be hours
        // long, so they use one from near the start.
        var length = file.Kind == ClipKind.Recording ? Math.Min(durationSeconds, 30) : durationSeconds;
        try
        {
            await media.CreateThumbnailAsync(file.Path, thumbnail, length / 3, cancellationToken).ConfigureAwait(false);
            return thumbnail;
        }
        catch (MediaToolException)
        {
            return null; // a clip without a picture is still a clip
        }
    }

    // ---- What the user sets ---------------------------------------------------

    /// <summary>Changes only the given marks and returns the entry as it is now, or null if it's gone.</summary>
    public ClipRecord? SetMarks(string id, ClipMarks marks)
    {
        index.SetMarks(id, marks);
        return index.Get(id);
    }

    /// <summary>
    /// Renames the file and everything that points at it: its entry, its
    /// session, saved edits and the open edit. If one of them can't follow,
    /// the file gets its old name back.
    /// </summary>
    /// <returns>The entry as it is now. Unchanged if there was nothing to rename.</returns>
    public ClipRecord Rename(ClipRecord clip, string newTitle)
    {
        if (newTitle.Length == 0 || newTitle == clip.Title || !File.Exists(clip.FilePath))
            return clip;
        var from = clip.FilePath;
        var to = ClipPathBuilder.MakeUnique(Path.Combine(Path.GetDirectoryName(from)!,
            ClipPathBuilder.SanitizeSegment(newTitle, clip.Title) + Path.GetExtension(from)));

        IReadOnlyList<EditProject> affected;
        try
        {
            affected = edits.All().Where(e => e.Uses(from)).ToList();
            File.Move(from, to);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RenameFailedException("It's in use. Close it in the Editor or any other app, then try again.", ex);
        }

        var moved = new List<EditProject>();
        try
        {
            foreach (var edit in affected)
            {
                edits.SaveInPlace(edit.WithMovedFile(from, to));
                moved.Add(edit);
            }
            // Last, because it's the one step that undoes itself when it fails.
            index.MoveFile(clip, to, Path.GetFileNameWithoutExtension(to));
        }
        catch (Exception ex)
        {
            UndoRename(from, to, moved);
            throw new RenameFailedException("ClipForge couldn't update everything that uses this file, so it kept its old name. " + ex.Message, ex);
        }
        OpenEdit?.FileMoved(from, to);
        return index.Get(clip.Id) ?? clip;
    }

    private void UndoRename(string from, string to, IReadOnlyList<EditProject> moved)
    {
        try
        {
            File.Move(to, from);
            foreach (var edit in moved)
                edits.SaveInPlace(edit);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing more to try. Say where the file is, because its entry now points at the old name.
            index.LogActivity("rename", $"Couldn't undo a failed rename. The file is at {to}: {ex.Message}");
        }
    }

    // ---- Removing -------------------------------------------------------------

    /// <summary>
    /// Moves a file to the Recycle Bin and takes it out of the Library. A
    /// recording takes its session and bookmarks with it; clips made from them
    /// are files of their own and stay.
    /// </summary>
    /// <exception cref="IOException">The file couldn't be moved. Nothing was removed.</exception>
    public void Delete(ClipRecord clip)
    {
        if (File.Exists(clip.FilePath))
            recycle(clip.FilePath);
        Forget(clip);
    }

    /// <summary>
    /// Like <see cref="Delete(ClipRecord)"/>, but the file is deleted for good instead of going to the Recycle Bin.
    /// The user asked for this explicitly, after a warning that it can't be undone.
    /// </summary>
    /// <exception cref="IOException">The file couldn't be deleted (in use). Nothing was removed.</exception>
    public void DeletePermanently(ClipRecord clip)
    {
        // File.Delete is a no-op for a file that's already gone, so a missing clip just leaves the Library.
        File.Delete(clip.FilePath);
        Forget(clip);
    }

    /// <summary>The same for a session, whether or not its recording is in the Library.</summary>
    public void Delete(SessionRecord session)
    {
        if (File.Exists(session.FilePath))
            recycle(session.FilePath);
        var entry = index.GetByPath(session.FilePath);
        index.DeleteRecording(session.FilePath, session.Id);
        DeleteThumbnail(entry);
    }

    /// <summary>Takes a file out of the Library without touching the file, for entries whose file is already gone.</summary>
    public void Forget(ClipRecord clip)
    {
        if (clip.Kind == ClipKind.Recording)
            index.DeleteRecording(clip.FilePath, clip.SessionId);
        else
            index.Delete(clip.Id);
        DeleteThumbnail(clip);
    }

    /// <summary>
    /// The user's "Remove from Library": the entry goes, the file stays where it is, and rescans leave it out.
    /// Kept out also when the file is missing, because a file moved back later would otherwise reappear.
    /// </summary>
    public void RemoveFromLibrary(ClipRecord clip)
    {
        Forget(clip);
        index.Exclude(clip.FilePath);
    }

    private void DeleteThumbnail(ClipRecord? clip)
    {
        // A screenshot's "thumbnail" is the screenshot itself.
        if (clip is null || clip.ThumbnailPath.Length == 0 || !ClipPathBuilder.IsUnderRoot(thumbnailDirectory, clip.ThumbnailPath))
            return;
        try
        {
            File.Delete(clip.ThumbnailPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a cached picture; the clip itself is already gone.
        }
    }

    /// <summary>How many changed edits need at least one of these files, for the warning before deleting them.</summary>
    public int CountEditsUsing(IReadOnlyCollection<string> paths) =>
        ChangedEdits().Count(e => paths.Any(e.Uses));

    /// <summary>Saved and open edits the user worked on. The open one replaces its saved copy, which may be older.</summary>
    private IEnumerable<EditProject> ChangedEdits()
    {
        var open = OpenEdit?.Project;
        var all = edits.All().Where(e => e.Id != open?.Id);
        return (open is null ? all : all.Append(open)).Where(e => !e.IsUntouched);
    }

    // ---- Automatic cleanup ----------------------------------------------------

    /// <summary>What cleanup would delete. Changes nothing, so it's also the preview in Settings.</summary>
    /// <exception cref="IOException">A saved edit can't be read right now, so it isn't known which clips it needs.</exception>
    public StoragePlan PlanCleanup(string libraryRoot, StorageSettings settings, long freeBytes, DateTime nowUtc)
    {
        var needed = FilesNeeded();
        var archive = settings.ArchiveRoot;
        var candidates = index.All()
            .Where(c => c.Status is ClipStatus.Ready or ClipStatus.Recovered && File.Exists(c.FilePath))
            // Clips already moved to the second drive aren't on this one: they don't count and can't be moved again.
            .Where(c => archive.Length == 0 || !ClipPathBuilder.IsUnderRoot(archive, c.FilePath))
            .Select(c => Candidate(c, libraryRoot, needed));
        return StoragePolicy.Plan(candidates, settings, freeBytes, nowUtc);
    }

    /// <summary>
    /// Carries out a plan and returns how many files were deleted. They're
    /// deleted for good: in the Recycle Bin they'd still take up the space
    /// cleanup is there to free, so it would go on deleting.
    /// </summary>
    /// <remarks>
    /// A plan can be minutes old by the time its last file is up. Each one is
    /// looked up again first, so a clip protected, favorited or opened in the
    /// Editor meanwhile is kept.
    /// </remarks>
    /// <param name="archiveRoot">
    /// Where to move the files instead (same folders below it as in the clips folder), or "" to delete them. If it
    /// can't be reached (an unplugged drive), nothing is touched: deleting clips the user wanted kept would be worse
    /// than going over a limit for a while.
    /// </param>
    public int CleanUp(StoragePlan plan, string libraryRoot, string archiveRoot = "")
    {
        if (archiveRoot.Length > 0 && !ArchiveReachable(archiveRoot))
        {
            index.LogActivity("cleanup", $"Didn't move old clips: {archiveRoot} can't be reached.");
            return 0;
        }
        var removed = 0;
        foreach (var (candidate, reason) in plan.Deletions)
        {
            if (index.Get(candidate.Id) is not { } clip || !StoragePolicy.MayDelete(Candidate(clip, libraryRoot, FilesNeeded())))
                continue;
            var name = Path.GetFileName(clip.FilePath);
            try
            {
                if (archiveRoot.Length > 0)
                {
                    var to = ArchivePath(clip.FilePath, libraryRoot, archiveRoot);
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Move(clip.FilePath, to); // across drives: copied, then removed only once the copy is whole
                    index.MoveFile(clip, to, clip.Title);
                    index.LogActivity("cleanup", $"Moved {name} to {Path.GetDirectoryName(to)}: {reason}.");
                }
                else
                {
                    File.Delete(clip.FilePath);
                    Forget(clip);
                    index.LogActivity("cleanup", $"Deleted {name}: {reason}.");
                }
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                index.LogActivity("cleanup", $"Couldn't delete {name}: {ex.Message}");
            }
        }
        return removed;
    }

    /// <summary>The same place below the archive folder as below the clips folder, never over an existing file.</summary>
    public static string ArchivePath(string filePath, string libraryRoot, string archiveRoot)
    {
        var relative = Path.GetRelativePath(libraryRoot, filePath);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            relative = Path.GetFileName(filePath);
        return ClipPathBuilder.MakeUnique(Path.Combine(archiveRoot, relative));
    }

    private static bool ArchiveReachable(string archiveRoot)
    {
        try
        {
            Directory.CreateDirectory(archiveRoot);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private sealed record NeededFiles(HashSet<string> ByEdits, HashSet<string> Bookmarked, HashSet<string> BookmarkedSessions);

    private NeededFiles FilesNeeded()
    {
        var paths = ChangedEdits().SelectMany(e => e.Media).Select(m => m.Path);
        // The open edit counts even if nothing was changed in it yet.
        if (OpenEdit?.Project is { } open)
            paths = paths.Concat(open.Media.Select(m => m.Path));
        var sessions = index.SessionsWithBookmarks();
        return new NeededFiles(
            paths.ToHashSet(StringComparer.OrdinalIgnoreCase),
            sessions.Select(s => s.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase),
            sessions.Select(s => s.Id).ToHashSet());
    }

    private static StorageCandidate Candidate(ClipRecord clip, string libraryRoot, NeededFiles needed)
    {
        var hasBookmarks = clip.Kind == ClipKind.Recording
            && (needed.Bookmarked.Contains(clip.FilePath) || needed.BookmarkedSessions.Contains(clip.SessionId));
        // Outside the clips folder: a damaged entry must not be able to point cleanup at any file on the PC.
        var isBusy = clip.Status == ClipStatus.Processing || hasBookmarks
            || needed.ByEdits.Contains(clip.FilePath) || !ClipPathBuilder.IsUnderRoot(libraryRoot, clip.FilePath);
        return new StorageCandidate(clip.Id, clip.FilePath, clip.SizeBytes, clip.CreatedUtc, clip.IsProtected, clip.IsFavorite,
            isBusy, IsLeftAlone: clip.Origin == ClipOrigin.Unknown);
    }
}
