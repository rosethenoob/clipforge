using System.Diagnostics;
using System.Globalization;
using ClipForge.Core.Media;

namespace ClipForge.Core.Transcription;

/// <summary>
/// Runs whisper.cpp's <c>whisper-cli.exe</c> on one file, entirely locally.
///
/// Steps: ffmpeg pulls the chosen sound track out as 16 kHz mono 16-bit WAV
/// (the only input whisper-cli takes without its own decoders), then
/// whisper-cli writes JSON next to it. Both go in a private temp folder that
/// is always removed. whisper-cli runs at BelowNormal priority with half the
/// logical cores, so a game in the foreground keeps the CPU it needs.
/// </summary>
public sealed class WhisperRunner(string cliPath, MediaTools media)
{
    public string CliPath { get; } = cliPath;

    /// <summary>
    /// The bundled exe (<c>tools\whisper\whisper-cli.exe</c>), or, in a
    /// development build, <c>third_party\whisper-bin</c> found by walking up
    /// from the app folder. Null when transcription isn't available.
    /// </summary>
    public static string? Locate(string applicationDirectory)
    {
        var bundled = Path.Combine(applicationDirectory, "tools", "whisper", "whisper-cli.exe");
        if (File.Exists(bundled))
            return bundled;
        var directory = new DirectoryInfo(applicationDirectory);
        for (var depth = 0; directory is not null && depth < 8; depth++, directory = directory.Parent)
        {
            var development = Path.Combine(directory.FullName, "third_party", "whisper-bin", "whisper-cli.exe");
            if (File.Exists(development))
                return development;
        }
        return null;
    }

    /// <summary>
    /// Which audio stream to transcribe. Engine recordings with 3+ tracks
    /// have the mic alone on track 2 (see <see cref="Editing.SoundTracks"/>);
    /// it gives the cleanest speech. Anything else uses the first track (the mix).
    /// </summary>
    public static int TrackFor(TranscriptionSource source, int audioTracks) =>
        source == TranscriptionSource.Microphone && audioTracks >= 3 ? 2 : 0;

    public async Task<(string Language, IReadOnlyList<TranscriptSegment> Segments)> TranscribeAsync(
        string mediaPath, int audioTrack, string modelPath, string language,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var work = Directory.CreateTempSubdirectory("clipforge-transcribe-").FullName;
        try
        {
            var wav = Path.Combine(work, "speech.wav");
            var (exitCode, errors) = await media.RunFfmpegAsync(
            [
                "-hide_banner", "-loglevel", "error", "-y", "-i", mediaPath,
                "-map", $"0:a:{audioTrack}", "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", wav,
            ], cancellationToken).ConfigureAwait(false);
            if (exitCode != 0 || !File.Exists(wav))
                throw new ModelException(errors.Contains("matches no streams", StringComparison.OrdinalIgnoreCase)
                    ? "This clip has no sound to transcribe."
                    : "Couldn't read this clip's sound.");
            progress?.Report(0.05);

            var output = Path.Combine(work, "speech");
            void OnStderr(string line)
            {
                // "whisper_print_progress_callback: progress =  37%"
                var at = line.IndexOf("progress =", StringComparison.Ordinal);
                if (at >= 0 && int.TryParse(line.AsSpan(at + 10).Trim().TrimEnd('%'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent))
                    progress?.Report(0.05 + 0.95 * Math.Clamp(percent, 0, 100) / 100.0);
            }
            var threads = Math.Max(1, Environment.ProcessorCount / 2);
            var result = await ProcessRunner.RunAsync(CliPath,
            [
                "-m", modelPath, "-f", wav, "-l", string.IsNullOrWhiteSpace(language) ? "auto" : language,
                "-oj", "-of", output, "-t", threads.ToString(CultureInfo.InvariantCulture), "-pp", "-np",
            ], null, cancellationToken, OnStderr, ProcessPriorityClass.BelowNormal).ConfigureAwait(false);
            var json = output + ".json";
            if (result.ExitCode != 0 || !File.Exists(json))
                throw new ModelException(result.StandardError.Contains("failed to load model", StringComparison.OrdinalIgnoreCase)
                    ? "The model file couldn't be loaded. Delete it in Settings and get it again."
                    : "Transcription failed. Details are in the log.", new InvalidOperationException(result.StandardError));
            var parsed = WhisperOutput.Parse(await File.ReadAllTextAsync(json, cancellationToken).ConfigureAwait(false));
            progress?.Report(1.0);
            return parsed;
        }
        finally
        {
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (IOException)
            {
                // A killed whisper-cli can hold the WAV for a moment; temp cleanup will get it.
            }
        }
    }
}
