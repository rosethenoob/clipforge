using System.Net;
using System.Net.Http.Headers;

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
        var existing = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        if (existing > model.SizeBytes)
        {
            File.Delete(partial); // not a prefix of this file; start over
            existing = 0;
        }

        try
        {
            if (existing < model.SizeBytes)
                await FetchAsync(model, partial, existing, progress, cancellationToken).ConfigureAwait(false);

            var length = new FileInfo(partial).Length;
            if (length != model.SizeBytes)
                throw new ModelException("The download ended early. Try again; it picks up where it stopped.");
            var hash = await ModelStore.HashAsync(partial, cancellationToken).ConfigureAwait(false);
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
            throw new ModelException(ex.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027)
                ? "The drive is full. Free some space and try again."
                : "Couldn't save the model: " + ex.Message, ex);
        }
    }

    private async Task FetchAsync(WhisperModel model, string partial, long existing, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, model.DownloadUri);
        if (existing > 0)
            request.Headers.Range = new RangeHeaderValue(existing, null);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        // 206: the server resumed. 200 after asking for a range: it sent the
        // whole file, so the part must be overwritten rather than appended to.
        var resuming = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            return; // the part is already complete; the size/hash check decides
        response.EnsureSuccessStatusCode();

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(partial, resuming ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
        await ModelStore.CopyWithProgressAsync(input, output, model.SizeBytes, resuming ? existing : 0, progress, cancellationToken).ConfigureAwait(false);
    }
}
