using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace ClipForge.Core;

/// <summary>The parts of getting a large file that every download shares: fetching, resuming and hashing.</summary>
internal static class FileTransfer
{
    private const int BufferSize = 1 << 20;

    /// <summary>A connection can stay open without sending anything, after a PC wakes up for example. HttpClient's own timeout doesn't cover the contents.</summary>
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Downloads into <paramref name="partial"/>, going on from what an earlier try left there. The caller checks the
    /// size and hash afterward: nothing here says whether the file is the right one.
    /// </summary>
    /// <exception cref="HttpRequestException">The server can't be reached or answered with an error.</exception>
    public static async Task FetchAsync(HttpClient http, Uri address, string partial, long size, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var existing = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        if (existing > size)
        {
            File.Delete(partial); // not a prefix of this file; start over
            existing = 0;
        }
        if (existing == size)
            return;

        using var request = new HttpRequestMessage(HttpMethod.Get, address);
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
        await using var output = new FileStream(partial, resuming ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        await CopyWithProgressAsync(input, output, size, resuming ? existing : 0, progress, cancellationToken, SilenceLimit).ConfigureAwait(false);
    }

    /// <returns>The SHA-256 in lowercase hex.</returns>
    public static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    /// <param name="silenceLimit">Give up with an <see cref="HttpRequestException"/> when the input sends nothing for this long.</param>
    public static async Task CopyWithProgressAsync(Stream input, Stream output, long total, long alreadyDone,
        IProgress<double>? progress, CancellationToken cancellationToken, TimeSpan? silenceLimit = null)
    {
        var buffer = new byte[BufferSize];
        var done = alreadyDone;
        var lastReported = -1.0;
        int read;
        while ((read = await ReadAsync(input, buffer, silenceLimit, cancellationToken).ConfigureAwait(false)) > 0)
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

    /// <param name="silenceLimit">See <see cref="CopyWithProgressAsync"/>.</param>
    public static async ValueTask<int> ReadAsync(Stream input, Memory<byte> buffer, TimeSpan? silenceLimit, CancellationToken cancellationToken)
    {
        if (silenceLimit is not { } limit)
            return await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        silence.CancelAfter(limit);
        try
        {
            return await input.ReadAsync(buffer, silence.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("The server stopped sending.", ex);
        }
    }

    /// <summary>The drive ran out of room (ERROR_DISK_FULL or ERROR_HANDLE_DISK_FULL).</summary>
    public static bool IsDiskFull(IOException error) => error.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027);
}
