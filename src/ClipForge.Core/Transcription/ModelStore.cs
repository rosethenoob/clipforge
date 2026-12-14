using System.Security.Cryptography;

namespace ClipForge.Core.Transcription;

/// <summary>Thrown with a message that can be shown to the user as-is.</summary>
public sealed class ModelException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The local folder of Whisper models: what's installed, adding a file the
/// user downloaded themselves, deleting. Nothing here touches the network.
///
/// "Installed" means the file exists at the exact pinned size AND a
/// <c>.verified</c> marker records that its SHA-256 was checked. Hashing a
/// 3 GB file takes seconds, so it's done once (on download or import), not
/// every time Settings opens. A file of the right size without a marker
/// (copied in by hand) is verified on first use via <see cref="VerifyAsync"/>.
/// </summary>
public sealed class ModelStore(string directory)
{
    public string Directory { get; } = directory;

    public string PathFor(WhisperModel model) => Path.Combine(Directory, model.FileName);
    private string MarkerFor(WhisperModel model) => PathFor(model) + ".verified";
    public string PartialPathFor(WhisperModel model) => PathFor(model) + ".part";

    public bool IsInstalled(WhisperModel model)
    {
        var file = new FileInfo(PathFor(model));
        return file.Exists && file.Length == model.SizeBytes && File.Exists(MarkerFor(model));
    }

    /// <summary>Right size but never hash-checked (dropped into the folder by hand).</summary>
    public bool IsUnverified(WhisperModel model)
    {
        var file = new FileInfo(PathFor(model));
        return file.Exists && file.Length == model.SizeBytes && !File.Exists(MarkerFor(model));
    }

    public long BytesUsed() =>
        WhisperModels.All.Select(m => new FileInfo(PathFor(m))).Where(f => f.Exists).Sum(f => f.Length);

    /// <summary>Hashes a file in place and writes the marker if it matches.</summary>
    public async Task<bool> VerifyAsync(WhisperModel model, CancellationToken cancellationToken = default)
    {
        var path = PathFor(model);
        if (!File.Exists(path) || new FileInfo(path).Length != model.SizeBytes)
            return false;
        if (!string.Equals(await HashAsync(path, cancellationToken).ConfigureAwait(false), model.Sha256, StringComparison.OrdinalIgnoreCase))
            return false;
        await File.WriteAllTextAsync(MarkerFor(model), model.Sha256, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// "Add a file I downloaded": recognises one of the six models by size,
    /// then hash, and copies it in (temp name, then move, so a cancelled or
    /// failed copy never looks installed). The user's file is left where it was.
    /// </summary>
    public async Task<WhisperModel> ImportAsync(string sourcePath, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var length = new FileInfo(sourcePath).Length;
        var model = WhisperModels.All.FirstOrDefault(m => m.SizeBytes == length)
            ?? throw new ModelException("That file isn't one of the Whisper models ClipForge supports. Pick a ggml-…bin file from the whisper.cpp page.");
        var hash = await HashAsync(sourcePath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(hash, model.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new ModelException($"That file is the size of the {model.Name} model but its contents don't match. It may be damaged or a different version. Try downloading it again.");

        System.IO.Directory.CreateDirectory(Directory);
        var destination = PathFor(model);
        if (string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
        {
            await File.WriteAllTextAsync(MarkerFor(model), model.Sha256, cancellationToken).ConfigureAwait(false);
            return model;
        }
        var temporary = destination + ".import";
        try
        {
            await using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
            await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
                await CopyWithProgressAsync(input, output, length, 0, progress, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, destination, overwrite: true);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
        await File.WriteAllTextAsync(MarkerFor(model), model.Sha256, cancellationToken).ConfigureAwait(false);
        return model;
    }

    /// <summary>Called by the downloader once a .part is complete and its hash matched.</summary>
    internal void Install(WhisperModel model, string completedPartial)
    {
        File.Move(completedPartial, PathFor(model), overwrite: true);
        File.WriteAllText(MarkerFor(model), model.Sha256);
    }

    public void Delete(WhisperModel model)
    {
        TryDelete(MarkerFor(model)); // marker first: a half-deleted model never looks installed
        TryDelete(PathFor(model));
        TryDelete(PartialPathFor(model));
    }

    internal static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    internal static async Task CopyWithProgressAsync(Stream input, Stream output, long total, long alreadyDone,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var buffer = new byte[1 << 20];
        var done = alreadyDone;
        var lastReported = -1.0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            done += read;
            var fraction = total > 0 ? Math.Clamp((double)done / total, 0, 1) : 0;
            if (fraction - lastReported >= 0.005)
            {
                lastReported = fraction;
                progress?.Report(fraction);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // In use or already gone; a later delete or download replaces it.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
