using System.Diagnostics;
using System.Text;

namespace ClipForge.Core.Media;

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

/// <summary>
/// Runs a console tool (ffmpeg/ffprobe) without a window, with cancellation
/// and time limits that actually kill the process tree. Arguments go through ArgumentList so
/// file names with spaces/quotes can't break or inject arguments.
/// </summary>
internal static class ProcessRunner
{
    /// <summary>How long a killed tool gets to disappear, so its half-written file can be deleted.</summary>
    private static readonly TimeSpan KillGrace = TimeSpan.FromSeconds(5);

    /// <param name="limit">
    /// For short jobs nobody can cancel, like the steps of a save: they run one after another, so a tool that hangs
    /// would hold up every later save. Null for renders, which can take hours and have a Cancel button.
    /// </param>
    /// <exception cref="MediaToolStuckException">The tool was still running after <paramref name="limit"/>.</exception>
    public static async Task<ProcessResult> RunAsync(
        string executable,
        IEnumerable<string> arguments,
        Action<string>? onStdoutLine = null,
        CancellationToken cancellationToken = default,
        Action<string>? onStderrLine = null,
        ProcessPriorityClass? priority = null,
        TimeSpan? limit = null)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            stdout.AppendLine(e.Data);
            onStdoutLine?.Invoke(e.Data);
        };
        // ffmpeg logs everything to stderr; keep only the tail so a long
        // export can't grow this buffer without bound.
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            onStderrLine?.Invoke(e.Data);
            lock (stderr)
            {
                if (stderr.Length > 64_000)
                    stderr.Remove(0, 32_000);
                stderr.AppendLine(e.Data);
            }
        };

        process.Start();
        if (priority is { } level)
        {
            try
            {
                // Background work (transcription) yields to the game in the foreground.
                process.PriorityClass = level;
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (limit is { } most)
            stop.CancelAfter(most);
        try
        {
            await process.WaitForExitAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Exited between the cancel and the kill.
            }
            using (var gone = new CancellationTokenSource(KillGrace))
            {
                try
                {
                    await process.WaitForExitAsync(gone.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Stuck in a driver. The startup scan deletes what it leaves behind.
                }
            }
            if (!cancellationToken.IsCancellationRequested)
                throw new MediaToolStuckException();
            throw;
        }
        return new ProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString());
    }
}
