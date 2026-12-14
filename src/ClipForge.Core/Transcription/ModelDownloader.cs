namespace ClipForge.Core.Transcription;

/// <summary>
/// Downloads one model from Hugging Face. Only ever called after the user
/// clicks Download and confirms (the source, size and folder are shown);
/// this is the app's only network use for transcription.
///
/// Writes to <c>&lt;file&gt;.part</c> and resumes an existing part with a
/// Range request, since the larger models are gigabytes and connections
/// drop. The finished file is hash-checked before it's moved into place: a
/// truncated, corrupted or swapped file is deleted, never used.
/// </summary>
public sealed class ModelDownloader(HttpClient http, ModelStore store)
{
    public async Task DownloadAsync(WhisperModel model, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(store.Directory);
        var partial = store.PartialPathFor(model);
        try
        {
            await FileTransfer.FetchAsync(http, model.DownloadUri, partial, model.SizeBytes, progress, cancellationToken).ConfigureAwait(false);

            var length = new FileInfo(partial).Length;
            if (length != model.SizeBytes)
                throw new ModelException("The download ended early. Try again; it picks up where it stopped.");
            var hash = await FileTransfer.HashAsync(partial, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(hash, model.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(partial);
                throw new ModelException("The downloaded file didn't check out, so it was deleted. Try downloading it again.");
            }
            store.Install(model, partial);
            progress?.Report(1.0);
        }
        catch (HttpRequestException ex)
        {
            throw new ModelException(ex.StatusCode is { } code
                ? $"Hugging Face answered with an error ({(int)code}). Try again later, or use Open download page."
                : "Couldn't reach Hugging Face. Check your internet connection and try again.", ex);
        }
        catch (IOException ex) when (ex is not FileNotFoundException)
        {
            throw new ModelException(FileTransfer.IsDiskFull(ex)
                ? "The drive is full. Free some space and try again."
                : "Couldn't save the model: " + ex.Message, ex);
        }
    }
}
