using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClipForge.Core.Media;

namespace ClipForge.App.Services;

/// <summary>
/// Records a voiceover from a microphone into a WAV file with the bundled ffmpeg.
/// </summary>
/// <remarks>
/// WHY ffmpeg + DirectShow and not the capture engine: the engine's mic is busy
/// feeding the replay buffer and mixes into its tracks. A separate, short-lived
/// ffmpeg process records only while the user asks, writes plain PCM (nothing to
/// finalize, so a crash still leaves a readable file up to the last flush), and
/// never touches the replay pipeline.
///
/// Stopping: ffmpeg finishes the file cleanly when it reads "q" on stdin. If it
/// hasn't exited after <see cref="StopGrace"/> it is killed; the WAV header may
/// then report a wrong length, which ffprobe and the renderer tolerate.
///
/// Timing: ffmpeg reports progress (out_time) once capture is actually running.
/// <see cref="Started"/> fires on the first report, so the caller can start
/// timeline playback then, and store the remaining offset as the clip's SourceIn.
/// </remarks>
public sealed class VoiceoverRecorder : IAsyncDisposable
{
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(3);

    private readonly string _ffmpegPath;
    private IReadOnlyDictionary<string, string> _monikers = new Dictionary<string, string>();
    private Process? _process;
    private TaskCompletionSource<bool>? _exited;
    // Last reported amount of audio written (µs) and a clock since that report;
    // together they estimate how much audio exists right now. Written on ffmpeg's
    // output thread, read on the UI thread; a torn read only shifts sync by one report.
    private long _reportedMicroseconds;
    private Stopwatch? _sinceReport;

    public VoiceoverRecorder(string ffmpegPath) => _ffmpegPath = ffmpegPath;

    /// <summary>Raised (on a worker thread) when audio starts arriving.</summary>
    public event Action? Started;

    public bool IsRecording => _process is { HasExited: false };

    /// <summary>
    /// How much audio has been recorded so far (zero before the first report). The
    /// first report already covers some audio (DirectShow buffering plus the report
    /// interval), so this, not the wall time since <see cref="Started"/>, is what lines
    /// the voice up with the picture.
    /// </summary>
    public TimeSpan Recorded => _sinceReport is { } clock
        ? TimeSpan.FromTicks(Interlocked.Read(ref _reportedMicroseconds) * 10) + clock.Elapsed
        : TimeSpan.Zero;

    public string? OutputPath { get; private set; }

    /// <summary>Lists DirectShow microphone names (what ffmpeg's dshow input accepts).</summary>
    public async Task<IReadOnlyList<string>> ListMicrophonesAsync(CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo(_ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var argument in new[] { "-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy" })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("ffmpeg didn't start.");
        // The device list goes to stderr; ffmpeg then exits with an error because "dummy" isn't a device.
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        _ = process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var listing = await stderr.ConfigureAwait(false);
        _monikers = DirectShowDevices.ParseMonikers(listing);
        return DirectShowDevices.ParseAudioDevices(listing);
    }

    /// <summary>Starts recording <paramref name="device"/> (a name from <see cref="ListMicrophonesAsync"/>) into <paramref name="outputPath"/> (mono, 48 kHz, 16-bit WAV).</summary>
    public void Start(string device, string outputPath)
    {
        if (IsRecording)
            throw new InvalidOperationException("A voiceover is already being recorded.");
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var info = new ProcessStartInfo(_ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // -n: never overwrite; the caller always picks a fresh name, so an existing file means a bug, not a retake.
        foreach (var argument in new[]
                 {
                     "-hide_banner", "-nostats", "-stats_period", "0.1", "-n", "-f", "dshow", "-audio_buffer_size", "50", "-i", DirectShowDevices.InputFor(device, _monikers),
                     "-ac", "1", "-ar", "48000", "-c:a", "pcm_s16le", "-progress", "pipe:1", outputPath,
                 })
            info.ArgumentList.Add(argument);

        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedOnce = 0;
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not { } line || !line.StartsWith("out_time_us=", StringComparison.Ordinal)
                || !long.TryParse(line.AsSpan("out_time_us=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var written) || written < 0)
                return;
            Interlocked.Exchange(ref _reportedMicroseconds, written);
            if (_sinceReport is { } clock)
                clock.Restart();
            else
                _sinceReport = Stopwatch.StartNew();
            if (Interlocked.Exchange(ref startedOnce, 1) == 0)
                Started?.Invoke();
        };
        process.ErrorDataReceived += (_, _) => { /* drained so ffmpeg never blocks on a full pipe */ };
        process.Exited += (_, _) => exited.TrySetResult(true);
        if (!process.Start())
            throw new IOException("ffmpeg didn't start.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _process = process;
        _exited = exited;
        _sinceReport = null;
        _reportedMicroseconds = 0;
        OutputPath = outputPath;
    }

    /// <summary>Stops recording and waits for the file to be finished. Returns false if nothing usable was written.</summary>
    public async Task<bool> StopAsync()
    {
        if (_process is not { } process || _exited is not { } exited)
            return false;
        try
        {
            if (!process.HasExited)
            {
                try
                {
                    await process.StandardInput.WriteAsync('q').ConfigureAwait(false);
                    await process.StandardInput.FlushAsync().ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // ffmpeg already closed stdin (it's exiting); fall through to the wait.
                }
                if (await Task.WhenAny(exited.Task, Task.Delay(StopGrace)).ConfigureAwait(false) != exited.Task)
                {
                    process.Kill();
                    await exited.Task.ConfigureAwait(false);
                }
            }
        }
        finally
        {
            process.Dispose();
            _process = null;
            _exited = null;
        }
        // A WAV header alone is 44 bytes; anything that small means the mic never delivered audio.
        return OutputPath is { } path && File.Exists(path) && new FileInfo(path).Length > 1024;
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    /// <summary>Next free "voiceover-NNN.wav" in <paramref name="directory"/>.</summary>
    public static string NextFileName(string directory)
    {
        for (var n = 1; ; n++)
        {
            var path = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"voiceover-{n:000}.wav"));
            if (!File.Exists(path))
                return path;
        }
    }
}
