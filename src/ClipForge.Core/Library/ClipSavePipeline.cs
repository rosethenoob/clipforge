using ClipForge.Core.Media;
using ClipForge.Core.Replay;

namespace ClipForge.Core.Library;

/// <summary>Everything needed to turn one engine dump into a library clip.</summary>
public sealed record SaveRequest(
    string DumpPath,
    double RequestedSeconds,
    string? Game,
    DateTime SavedAtLocal,
    string LibraryRoot,
    string FolderPattern,
    string? SessionId = null,
    // Names of the recording's sound tracks, so the editor can tell game from mic. The recording itself can't carry them.
    IReadOnlyList<string>? TrackTitles = null,
    // Storage.ClipNamePattern; null gives the usual names.
    string? NamePattern = null);

public sealed record SaveOutcome(ClipRecord Clip, bool IsShorterThanRequested);

/// <summary>
/// Turns a replay-buffer dump into a finished, indexed clip.
/// </summary>
/// <remarks>
/// PIPELINE (each step must succeed before the next; only then is the save
/// reported as successful to the user):
///   1. probe the dump (proves the engine finished muxing a valid file);
///   2. write a "Processing" row so a crash from here on is detectable;
///   3. stream-copy the last N seconds into "&lt;name&gt;.partial.mp4", probe it,
///      rename to the final name (see MediaTools.WriteViaPartialAsync);
///   4. thumbnail (best effort: a missing thumbnail never fails a save);
///   5. flip the row to "Ready".
/// The dump itself is NOT deleted here: it stays in the replay cache so the
/// clip can be extended, and <see cref="PruneDumpCache"/> expires it later.
///
/// RECOVERY: <see cref="RecoverInterrupted"/> runs at startup and resolves
/// rows left in "Processing" by a crash. Such a row holds the dump's path and
/// the planned length, which is all it takes to make the clip again.
/// </remarks>
public sealed class ClipSavePipeline(MediaTools media, IClipIndex index, ClipLibrary library)
{
    public const string ClipExtension = ".mp4";

    public async Task<SaveOutcome> SaveAsync(SaveRequest request, CancellationToken cancellationToken = default)
    {
        var dump = await media.ProbeAsync(request.DumpPath, cancellationToken).ConfigureAwait(false);
        var start = ReplayMath.TrimStart(dump.DurationSeconds, request.RequestedSeconds);
        var length = Math.Min(request.RequestedSeconds, dump.DurationSeconds);

        var directory = ClipPathBuilder.BuildDirectory(request.LibraryRoot, request.FolderPattern, request.Game, request.SavedAtLocal);
        var destination = ClipPathBuilder.MakeUnique(
            Path.Combine(directory, ClipPathBuilder.BuildFileName(request.Game, request.SavedAtLocal, ClipExtension, pattern: request.NamePattern, lengthSeconds: length)));

        var clip = new ClipRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            FilePath = destination,
            Kind = ClipKind.Clip,
            Status = ClipStatus.Processing,
            Title = Path.GetFileNameWithoutExtension(destination),
            Game = ClipPathBuilder.SanitizeSegment(request.Game),
            CreatedUtc = request.SavedAtLocal.ToUniversalTime(),
            SourceDumpPath = request.DumpPath,
            DumpDurationSeconds = dump.DurationSeconds,
            SessionId = request.SessionId ?? "",
        };
        return await CutAndIndexAsync(clip, start, length, dump.DurationSeconds + 0.5 < request.RequestedSeconds, request.TrackTitles, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Makes a longer copy of <paramref name="original"/> from its retained
    /// dump. The original clip is left untouched.
    /// </summary>
    /// <exception cref="ExtensionUnavailableException">The dump has expired or was deleted.</exception>
    public async Task<SaveOutcome> ExtendAsync(ClipRecord original, double extraSeconds, CancellationToken cancellationToken = default)
    {
        original = index.Get(original.Id) ?? original; // it may have been renamed since it was saved
        if (string.IsNullOrEmpty(original.SourceDumpPath) || !File.Exists(original.SourceDumpPath))
            throw new ExtensionUnavailableException();

        var plan = ReplayMath.PlanExtension(original.DumpDurationSeconds, original.DurationSeconds, extraSeconds);
        var destination = ClipPathBuilder.MakeUnique(Path.Combine(
            Path.GetDirectoryName(original.FilePath)!,
            Path.GetFileNameWithoutExtension(original.FilePath) + $" extended {Math.Round(plan.DurationSeconds)}s" + ClipExtension));

        var clip = original with
        {
            Id = Guid.NewGuid().ToString("N"),
            FilePath = destination,
            Status = ClipStatus.Processing,
            Title = Path.GetFileNameWithoutExtension(destination),
            ParentId = original.Id,
            IsFavorite = false,
            IsProtected = false,
            ThumbnailPath = "",
            CreatedUtc = DateTime.UtcNow,
        };
        // The settings may have changed since; the first clip knows what its tracks were.
        var titles = File.Exists(original.FilePath) ? (await media.ProbeAsync(original.FilePath, cancellationToken).ConfigureAwait(false)).AudioTitles : null;
        return await CutAndIndexAsync(clip, plan.StartOffsetSeconds, plan.DurationSeconds, plan.IsShorterThanRequested, titles, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<SaveOutcome> CutAndIndexAsync(ClipRecord clip, double start, double length, bool isShort, IReadOnlyList<string>? titles, CancellationToken cancellationToken)
    {
        library.Reserve(clip with { DurationSeconds = length }); // the planned length, for recovery
        MediaInfo info;
        try
        {
            info = await media.CutLosslessAsync(clip.SourceDumpPath, clip.FilePath, start, length, titles: titles, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Nothing reached the final path (WriteViaPartial guarantees it),
            // so the row is the only leftover.
            library.Discard(clip);
            throw;
        }
        return new SaveOutcome(await CompleteAsync(clip, info, ClipStatus.Ready, cancellationToken).ConfigureAwait(false), isShort);
    }

    private Task<ClipRecord> CompleteAsync(ClipRecord clip, MediaInfo info, ClipStatus status, CancellationToken cancellationToken) =>
        library.AddAsync(new FinishedFile(clip.FilePath, clip.Kind) { Info = info, Status = status }, cancellationToken);

    /// <summary>
    /// Startup recovery for rows a crash or a forced exit left in
    /// "Processing". In order: keep the clip if its final file is there and
    /// readable; otherwise cut it again from its dump; otherwise drop the row.
    /// ClipForge's own stale ".partial" files in the library are deleted (they
    /// are by definition incomplete copies).
    /// </summary>
    /// <remarks>Has to run before <see cref="PruneDumpCache"/>, which deletes the dumps this needs.</remarks>
    /// <param name="startedUtc">When ClipForge started. Anything newer is a save of this run that's still going.</param>
    public async Task<int> RecoverInterrupted(string libraryRoot, DateTime startedUtc, CancellationToken cancellationToken = default)
    {
        var resolved = 0;
        var interrupted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var clip in index.All().Where(c => c.Status == ClipStatus.Processing && c.CreatedUtc < startedUtc))
        {
            resolved++;
            interrupted.Add(Path.GetFullPath(MediaTools.PartialPathFor(clip.FilePath)));
            try
            {
                var info = File.Exists(clip.FilePath)
                    ? await media.ProbeAsync(clip.FilePath, cancellationToken).ConfigureAwait(false)
                    : await CutAgainAsync(clip, cancellationToken).ConfigureAwait(false);
                if (info is not null)
                {
                    await CompleteAsync(clip, info, ClipStatus.Recovered, cancellationToken).ConfigureAwait(false);
                    index.LogActivity("recovery", $"Recovered an interrupted save: {clip.FilePath}");
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MediaToolStuckException
                                           || (ex is MediaToolException && !File.Exists(clip.FilePath) && File.Exists(clip.SourceDumpPath)))
            {
                // Most likely a full or unplugged drive. The row stays, so the next start tries again while the dump exists.
                index.LogActivity("recovery", $"Couldn't finish an interrupted save yet: {clip.FilePath}. {ex.Message}");
                continue;
            }
            catch (MediaToolException)
            {
                // Unreadable: drop the row. A file at the final path is left
                // on disk for the user (we never delete media we can't
                // positively identify as our own partial output).
            }
            library.Discard(clip);
            index.LogActivity("recovery", $"Discarded an interrupted save that never finished: {clip.FilePath}");
        }

        if (Directory.Exists(libraryRoot))
        {
            foreach (var partial in Directory.EnumerateFiles(libraryRoot, "*" + MediaTools.PartialMarker + ".*", ClipLibrary.AllFiles))
            {
                try
                {
                    if (!interrupted.Contains(Path.GetFullPath(partial)) && !LooksLikeOurs(partial, libraryRoot))
                        continue;
                    if (File.GetCreationTimeUtc(partial) >= startedUtc || File.GetLastWriteTimeUtc(partial) >= startedUtc)
                        continue;
                    File.Delete(partial);
                    index.LogActivity("recovery", $"Removed an unfinished temporary file: {partial}");
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
        return resolved;
    }

    /// <summary>
    /// Whether ClipForge wrote this unfinished file. Other programs use ".partial" too, and the clips folder may hold
    /// the user's own videos. Clips carry the time in their name; exports have their own folder.
    /// </summary>
    private static bool LooksLikeOurs(string partial, string libraryRoot) =>
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(partial)), Path.GetFullPath(Path.Combine(libraryRoot, "Exports")), StringComparison.OrdinalIgnoreCase)
        || ClipPathBuilder.HasTimestamp(Path.GetFileName(partial));

    /// <summary>Makes an interrupted clip from its dump, or returns null if the dump is gone.</summary>
    private async Task<MediaInfo?> CutAgainAsync(ClipRecord clip, CancellationToken cancellationToken)
    {
        // No planned length means the row is from before it was stored, so there's no telling what to cut.
        if (clip.DurationSeconds <= 0 || !File.Exists(clip.SourceDumpPath))
            return null;
        var start = ReplayMath.TrimStart(clip.DumpDurationSeconds, clip.DurationSeconds);
        return await media.CutLosslessAsync(clip.SourceDumpPath, clip.FilePath, start, clip.DurationSeconds, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes replay dumps older than <paramref name="keepFor"/> from the
    /// app-owned cache directory. Only "*.mkv" directly in that directory are
    /// touched, and never one younger than the cutoff (it may still be in use).
    /// </summary>
    public static int PruneDumpCache(string cacheDirectory, TimeSpan keepFor, DateTime nowUtc)
    {
        if (!Directory.Exists(cacheDirectory))
            return 0;
        var removed = 0;
        foreach (var file in new DirectoryInfo(cacheDirectory).EnumerateFiles("*.mkv", SearchOption.TopDirectoryOnly))
        {
            if (nowUtc - file.LastWriteTimeUtc < keepFor)
                continue;
            try
            {
                file.Delete();
                removed++;
            }
            catch (IOException)
            {
                // Still open (engine muxing or user playing it); next pass.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return removed;
    }
}

public sealed class ExtensionUnavailableException()
    : Exception("The extra footage for this clip is no longer available. Extending only works for a while after saving.");
