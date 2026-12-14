using System.Net;

namespace ClipForge.Core.Updates;

/// <summary>Asks GitHub for the newest release and downloads its files.</summary>
/// <param name="directory">Where downloads go. Made on the first one.</param>
public sealed class UpdateClient(HttpClient http, UpdateFeed feed, string publicKey, string directory)
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Space to leave free on the drive. Clips are being saved to it at the same time.</summary>
    private const long SpareBytes = 500L * 1024 * 1024;

    public string PathFor(UpdateFile file) => Path.Combine(directory, file.Name);

    /// <summary>Gets the newest release's signed file.</summary>
    /// <returns>The file as text, or "" if the newest release doesn't have one.</returns>
    /// <exception cref="UpdateException">GitHub can't be reached, or the file isn't ClipForge's.</exception>
    public async Task<string> CheckAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CheckTimeout);
        try
        {
            using var response = await http.GetAsync(feed.Manifest, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return "";
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(UpdateManifest.MaxBytes, timeout.Token).ConfigureAwait(false);
            var envelope = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            UpdateManifest.Read(envelope, publicKey);
            return envelope;
        }
        catch (HttpRequestException ex)
        {
            throw Unreachable(ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw Unreachable(new HttpRequestException("No answer in time.", ex));
        }
    }

    /// <summary>Downloads a file of the update, or goes on with one that was stopped, and checks it.</summary>
    /// <returns>The path of the finished file.</returns>
    /// <exception cref="UpdateException">It didn't work. What has arrived stays for the next try, unless it's wrong.</exception>
    public async Task<string> DownloadAsync(UpdateManifest update, UpdateFile file, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var target = PathFor(file);
        var partial = target + ".part";
        try
        {
            if (await IsIntactAsync(target, file, cancellationToken).ConfigureAwait(false))
                return target;
            Directory.CreateDirectory(directory);
            RequireSpace(directory, file.Size - (File.Exists(partial) ? new FileInfo(partial).Length : 0));
            await FileTransfer.FetchAsync(http, feed.Download(update, file), partial, file.Size, progress, cancellationToken).ConfigureAwait(false);
            if (new FileInfo(partial).Length < file.Size)
                throw new UpdateException("The download ended early. Try again; it picks up where it stopped.");
            if (!await IsIntactAsync(partial, file, cancellationToken).ConfigureAwait(false))
            {
                File.Delete(partial);
                throw new UpdateException("The download was damaged, so it was deleted. Try again, or get it from the download page.");
            }
            File.Move(partial, target, overwrite: true);
            return target;
        }
        catch (HttpRequestException ex)
        {
            throw Unreachable(ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException(ex is IOException io && FileTransfer.IsDiskFull(io)
                ? "The drive is full. Free some space and try again."
                : "Couldn't save the update: " + ex.Message, ex);
        }
    }

    // ---- Only what changed -------------------------------------------------

    /// <summary>Bytes between two files that are quicker to read past than to ask GitHub again for.</summary>
    private const long SmallGap = 256 * 1024;
    /// <summary>With more than this much of it to fetch, the whole package is simpler.</summary>
    private const double MostOfThePackage = 0.6;

    /// <summary>
    /// Puts the new version next to the running one like <see cref="FolderUpdate.Unpack"/>, but downloads only the files that
    /// are different.
    /// </summary>
    /// <returns>False if the whole package has to be used.</returns>
    /// <exception cref="UpdateException">GitHub can't be reached. Anything else that goes wrong is a reason to use the whole package.</exception>
    public async Task<bool> PrepareChangesAsync(UpdateManifest update, string application, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (update.Files is not { } listFile || listFile.Size > PackedFiles.MaxBytes)
            return false;
        try
        {
            var path = await DownloadAsync(update, listFile, null, cancellationToken).ConfigureAwait(false);
            var list = PackedFiles.Read(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
            var plan = await FolderUpdate.PlanAsync(application, list, cancellationToken).ConfigureAwait(false);
            var total = plan.ToFetch.Sum(f => f.PackedSize);
            if (total > MostOfThePackage * update.Portable.Size)
                return false;
            // Twice what's new: FolderUpdate.Apply makes a copy.
            RequireSpace(application, 2 * plan.ToFetch.Sum(f => f.Size) + plan.ToCopy.Sum(f => f.Size));
            FolderUpdate.Begin(application, update.VersionText);
            await FetchFilesAsync(feed.Download(update, update.Portable), plan.ToFetch, application, total, progress, cancellationToken).ConfigureAwait(false);
            await FolderUpdate.FinishAsync(application, update.VersionText, list, plan, cancellationToken).ConfigureAwait(false);
            File.Delete(path);
            return true;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is null)
        {
            throw Unreachable(ex);
        }
        catch (IOException ex) when (ex is HttpIOException || ex.InnerException is System.Net.Sockets.SocketException)
        {
            throw Unreachable(new HttpRequestException("The connection broke off.", ex));
        }
        catch (UpdateException ex) when (ex.InnerException is HttpRequestException { StatusCode: null })
        {
            throw; // from the download of the list
        }
        catch (Exception ex) when (ex is HttpRequestException or UpdateException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    private async Task FetchFilesAsync(Uri zip, IReadOnlyList<PackedFile> files, string application, long total, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        long done = 0;
        var waiting = new Queue<PackedFile>();
        foreach (var file in files.OrderBy(f => f.Offset))
        {
            // Stopped and started again: what arrived is still there.
            if (await FolderUpdate.HasAsync(FolderUpdate.UnpackedFolder(application), file, cancellationToken).ConfigureAwait(false))
                done += file.PackedSize;
            else
                waiting.Enqueue(file);
        }
        while (waiting.Count > 0)
        {
            var run = new List<PackedFile> { waiting.Dequeue() };
            while (waiting.TryPeek(out var next) && next.Offset - (run[^1].Offset + run[^1].PackedSize) <= SmallGap)
                run.Add(waiting.Dequeue());

            using var request = new HttpRequestMessage(HttpMethod.Get, zip);
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(run[0].Offset, Math.Max(run[0].Offset, run[^1].Offset + run[^1].PackedSize - 1));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.PartialContent)
                throw new InvalidDataException("The server sent the whole package instead of a part.");
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var at = run[0].Offset;
            foreach (var file in run)
            {
                await using (var gap = new LimitedStream(input, file.Offset - at, silenceLimit: FileTransfer.SilenceLimit))
                    await gap.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
                await using var packed = new LimitedStream(input, file.PackedSize, read => progress?.Report((double)(done += read) / total), FileTransfer.SilenceLimit);
                await FolderUpdate.AddAsync(application, file, packed, cancellationToken).ConfigureAwait(false);
                await packed.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false); // unpacking can end a few bytes early
                at = file.Offset + file.PackedSize;
            }
        }
    }

    /// <summary>Whether the file is exactly the one the release describes.</summary>
    public static async Task<bool> IsIntactAsync(string path, UpdateFile file, CancellationToken cancellationToken = default) =>
        File.Exists(path) && new FileInfo(path).Length == file.Size
        && await FileTransfer.HashAsync(path, cancellationToken).ConfigureAwait(false) == file.Sha256;

    /// <exception cref="UpdateException">There's less than that on the folder's drive, plus some to spare.</exception>
    public static void RequireSpace(string folder, long bytes)
    {
        var needed = bytes + SpareBytes;
        if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace < needed)
            throw new UpdateException($"The update needs {needed / (1024.0 * 1024 * 1024):0.0} GB free on drive {Path.GetPathRoot(Path.GetFullPath(folder))}. Free some space and try again.");
    }

    private static UpdateException Unreachable(HttpRequestException ex) => new(ex.StatusCode is { } code
        ? $"GitHub answered with an error ({(int)code}). Try again later."
        : "Couldn't reach GitHub. Check your internet connection and try again.", ex);
}
