using ClipForge.Core.Media;

namespace ClipForge.Core.Library;

public sealed record ScanResult(int Added, int MarkedMissing, int Restored);

public sealed partial class ClipLibrary
{
    private static readonly string[] VideoExtensions = [".mp4", ".mkv", ".mov"];
    /// <summary>Every file under a folder, hidden ones too. A folder that can't be opened is skipped instead of ending the search.</summary>
    internal static readonly EnumerationOptions AllFiles = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };

    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg"];

    /// <summary>
    /// Compares the Library with what's on disk. This is what makes the
    /// database disposable: a new one (or one rebuilt after damage) is filled
    /// again from the clip folders, and files moved or deleted outside
    /// ClipForge are flagged as Missing instead of failing to play.
    /// </summary>
    /// <remarks>
    /// Never deletes or moves anything. Unknown files are read before they're
    /// added, so other files with a video extension are skipped. Files found
    /// here are marked <see cref="ClipOrigin.Unknown"/>: after a rebuild nobody
    /// knows which were protected, and the folder may hold the user's own videos.
    /// </remarks>
    public async Task<ScanResult> ScanAsync(string libraryRoot, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var rows = index.All();
        var known = rows.Select(r => Path.GetFullPath(r.FilePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        known.UnionWith(index.ExcludedPaths()); // removed from the Library by the user
        var (_, missing, restored) = ClipPresence.Reconcile(index, rows);
        var added = 0;

        if (!Directory.Exists(libraryRoot))
            return new ScanResult(added, missing, restored);

        foreach (var path in Directory.EnumerateFiles(libraryRoot, "*", AllFiles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var extension = Path.GetExtension(path).ToLowerInvariant();
            var isVideo = VideoExtensions.Contains(extension);
            if ((!isVideo && !ImageExtensions.Contains(extension)) || path.Contains(MediaTools.PartialMarker, StringComparison.OrdinalIgnoreCase))
                continue;
            if (known.Contains(Path.GetFullPath(path)))
                continue;
            var session = isVideo ? index.GetSessionByPath(path) : null;
            if (session is { Status: SessionStatus.Recording })
                continue; // still being written; it's added when the recording ends

            progress?.Report(Path.GetFileName(path));
            if (await AddFoundAsync(path, libraryRoot, isVideo, session, cancellationToken).ConfigureAwait(false))
                added++;
        }
        if (added + missing + restored > 0)
            index.LogActivity("rescan", $"Library rescan: {added} added, {missing} missing, {restored} found again.");
        return new ScanResult(added, missing, restored);
    }

    private async Task<bool> AddFoundAsync(string path, string root, bool isVideo, SessionRecord? session, CancellationToken cancellationToken)
    {
        var kind = !isVideo ? ClipKind.Screenshot
            : session is not null || IsInFolder(root, "Sessions", path) ? ClipKind.Recording
            : ClipKind.Clip;
        ClipRecord draft;
        try
        {
            draft = await DescribeAsync(new FinishedFile(path, kind)
            {
                Game = GuessGame(root, path),
                CreatedUtc = File.GetCreationTimeUtc(path),
                SessionId = session?.Id ?? "",
            }, session is null ? ClipOrigin.Unknown : ClipOrigin.ClipForge, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MediaToolException or FileNotFoundException)
        {
            return false;
        }
        lock (_addLock)
        {
            // Reading the file took a while. If a save or a recording listed it meanwhile, that entry knows more.
            if (index.GetByPath(path) is not null)
                return false;
            index.Upsert(draft);
            return true;
        }
    }

    /// <summary>
    /// First folder under the root (or under Screenshots/Sessions) is the
    /// game, matching the default "{game}\{date}" layout.
    /// </summary>
    private static string GuessGame(string root, string file)
    {
        var relative = Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar);
        var level = relative.Length > 1 && relative[0] is "Screenshots" or "Sessions" ? 1 : 0;
        return relative.Length > level + 1 ? relative[level] : ClipPathBuilder.UnknownGame;
    }

    private static bool IsInFolder(string root, string folder, string file) =>
        Path.GetRelativePath(root, file).StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
