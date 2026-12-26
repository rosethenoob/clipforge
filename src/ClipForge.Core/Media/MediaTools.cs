using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using ClipForge.Core.Editing;

namespace ClipForge.Core.Media;

public sealed record MediaInfo(
    double DurationSeconds,
    int Width,
    int Height,
    double Fps,
    string VideoCodec,
    int AudioStreamCount,
    long SizeBytes)
{
    /// <summary>Name of each sound track, "" where the file has none. ClipForge names the tracks it records.</summary>
    public IReadOnlyList<string> AudioTitles { get; init; } = [];

    /// <summary>Format of the first sound track, "" without sound.</summary>
    public string AudioCodec { get; init; } = "";
}

public class MediaToolException(string message, string? details = null) : Exception(message)
{
    public string? Details { get; } = details;
}

/// <summary>The tool hung and was ended. Says nothing about the file, so it's worth trying again.</summary>
public sealed class MediaToolStuckException()
    : MediaToolException("The video tool stopped responding, so ClipForge closed it. Try again.");

/// <summary>
/// Thin, typed wrapper over ffmpeg/ffprobe for everything after capture:
/// probing, lossless trimming, thumbnails, and re-encoded exports.
/// </summary>
/// <remarks>
/// Every output is written to "&lt;name&gt;.partial&lt;ext&gt;" first, probed, and only
/// then renamed into place, so a crash or cancel never leaves a half-written
/// file under a real clip name (the startup recovery scan deletes stale
/// ".partial" files it finds in the library).
/// </remarks>
public sealed class MediaTools(string ffmpegPath, string ffprobePath)
{
    public const string PartialMarker = ".partial";

    public string FfmpegPath { get; } = ffmpegPath;
    public string FfprobePath { get; } = ffprobePath;

    /// <summary>How long reading a file's details or making a thumbnail may take. Normally well under a second.</summary>
    public TimeSpan ShortJobLimit { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Copying without encoding is as fast as the drive. 10 MB/s is slower than any drive that can hold a recording.</summary>
    private TimeSpan CopyLimit(long sourceBytes) => ShortJobLimit + TimeSpan.FromSeconds(sourceBytes / 10_000_000.0);

    /// <summary>
    /// Finds bundled tools (&lt;app&gt;\tools) first, then PATH. Bundled wins so the
    /// app never depends on whatever ffmpeg build a user happens to have.
    /// </summary>
    /// <param name="bundledOnly">
    /// Skip PATH. For running as administrator: folders on PATH can be ones any program may write to, and a replaced
    /// ffmpeg.exe would then run with administrator rights.
    /// </param>
    public static MediaTools? Locate(string applicationDirectory, bool bundledOnly = false)
    {
        string? Find(string exe)
        {
            var bundled = Path.Combine(applicationDirectory, "tools", exe);
            if (File.Exists(bundled))
                return bundled;
            if (bundledOnly)
                return null;
            foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(directory))
                    continue;
                try
                {
                    var candidate = Path.Combine(directory.Trim(), exe);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch (ArgumentException)
                {
                    // Malformed PATH entry; skip it.
                }
            }
            return null;
        }

        var ffmpeg = Find("ffmpeg.exe");
        var ffprobe = Find("ffprobe.exe");
        return ffmpeg is null || ffprobe is null ? null : new MediaTools(ffmpeg, ffprobe);
    }

    /// <summary>Reads a video's format; throws when the file has no picture (clips must have one).</summary>
    public Task<MediaInfo> ProbeAsync(string path, CancellationToken cancellationToken = default) =>
        ProbeAsync(path, requireVideo: true, cancellationToken);

    /// <summary>
    /// Like <see cref="ProbeAsync(string, CancellationToken)"/> but also accepts
    /// sound-only files (music, effects, voiceovers for the editor). Width and
    /// height are 0 for those.
    /// </summary>
    public Task<MediaInfo> ProbeAnyAsync(string path, CancellationToken cancellationToken = default) =>
        ProbeAsync(path, requireVideo: false, cancellationToken);

    private async Task<MediaInfo> ProbeAsync(string path, bool requireVideo, CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunAsync(FfprobePath,
        [
            "-v", "error", "-print_format", "json", "-show_format", "-show_streams", path,
        ], cancellationToken: cancellationToken, limit: ShortJobLimit).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new MediaToolException("This file couldn't be read as a video.", result.StandardError);

        var root = JsonNode.Parse(result.StandardOutput)?.AsObject()
                   ?? throw new MediaToolException("This file couldn't be read as a video.");
        var streams = root["streams"]?.AsArray() ?? [];
        var video = streams.FirstOrDefault(s => s?["codec_type"]?.GetValue<string>() == "video");
        var audio = streams.Where(s => s?["codec_type"]?.GetValue<string>() == "audio").ToList();
        var audioCount = audio.Count;
        var titles = audio.Select(s => TitleOf(s?["tags"])).ToList();
        var duration = ParseDouble(root["format"]?["duration"]?.GetValue<string>());
        if (video is null && (requireVideo || audioCount == 0))
            throw new MediaToolException(requireVideo ? "This file has no video track." : "This file has no picture or sound.");
        if (video is null)
            return new MediaInfo(duration, 0, 0, 0, "", audioCount, new FileInfo(path).Length) { AudioTitles = titles };

        return new MediaInfo(
            DurationSeconds: duration,
            Width: video["width"]?.GetValue<int>() ?? 0,
            Height: video["height"]?.GetValue<int>() ?? 0,
            Fps: ParseRate(video["avg_frame_rate"]?.GetValue<string>() ?? video["r_frame_rate"]?.GetValue<string>()),
            VideoCodec: video["codec_name"]?.GetValue<string>() ?? "",
            AudioStreamCount: audioCount,
            SizeBytes: new FileInfo(path).Length)
        {
            AudioTitles = titles,
            AudioCodec = audio.FirstOrDefault()?["codec_name"]?.GetValue<string>() ?? "",
        };
    }

    /// <summary>A track's name. MKV keeps it as title; MP4 only has room for it in the handler name, which says "SoundHandler" when unused.</summary>
    private static string TitleOf(JsonNode? tags)
    {
        var name = tags?["title"]?.GetValue<string>() ?? tags?["handler_name"]?.GetValue<string>() ?? "";
        // "ClipForge Audio 2" is what session recordings from older versions say. It's a number, not a name.
        return name.EndsWith("Handler", StringComparison.OrdinalIgnoreCase) || name.StartsWith("ClipForge Audio", StringComparison.Ordinal) ? "" : name;
    }

    /// <summary>
    /// Cuts [start, start+duration) out of <paramref name="source"/> WITHOUT
    /// re-encoding (stream copy), keeping every audio track, and writes an MP4
    /// with the index at the front (fast to open/stream).
    /// </summary>
    /// <remarks>
    /// "-ss" before "-i" seeks to the keyframe at or before the start, so the
    /// clip may begin up to one GOP (1 s, see engine encoders.hpp) early. That
    /// is the price of lossless, near-instant saves.
    /// </remarks>
    /// <param name="mixOnly">Keep only the first sound track (the full mix), for files meant to be shared.</param>
    /// <param name="titles">Names for the sound tracks. Null keeps the names the source has.</param>
    public async Task<MediaInfo> CutLosslessAsync(string source, string destination, double startSeconds, double durationSeconds,
        bool mixOnly = false, IReadOnlyList<string>? titles = null, CancellationToken cancellationToken = default)
    {
        var sourceInfo = await ProbeAsync(source, cancellationToken).ConfigureAwait(false);
        var arguments = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-ss", Seconds(startSeconds), "-i", source,
            "-t", Seconds(durationSeconds),
        };
        arguments.AddRange(mixOnly ? ["-map", "0:v:0", "-map", "0:a:0?"] : ["-map", "0"]);
        arguments.AddRange(["-c", "copy", "-avoid_negative_ts", "make_zero", "-movflags", "+faststart"]);
        if (!mixOnly)
            AddTrackTitles(arguments, titles ?? sourceInfo.AudioTitles, sourceInfo.AudioStreamCount);
        return await WriteViaPartialAsync(destination, arguments, cancellationToken, limit: CopyLimit(sourceInfo.SizeBytes)).ConfigureAwait(false);
    }

    public async Task CreateThumbnailAsync(string source, string destination, double atSeconds, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var result = await ProcessRunner.RunAsync(FfmpegPath,
        [
            "-hide_banner", "-loglevel", "error", "-y",
            "-ss", Seconds(Math.Max(0, atSeconds)), "-i", source,
            "-frames:v", "1", "-vf", "scale=480:-2", "-q:v", "4", destination,
        ], cancellationToken: cancellationToken, limit: ShortJobLimit).ConfigureAwait(false);
        if (result.ExitCode != 0 || !File.Exists(destination))
            throw new MediaToolException("Couldn't create a thumbnail.", result.StandardError);
    }

    /// <summary>
    /// Re-encoded export (trim/crop/scale/volume/captions). Reports progress
    /// 0..1 and honours cancellation by killing ffmpeg and deleting the partial.
    /// </summary>
    public async Task<MediaInfo> ExportAsync(ExportRequest request, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var arguments = ExportCommandBuilder.Build(request);
        var total = Math.Max(0.1, request.EndSeconds - request.StartSeconds);
        void OnLine(string line)
        {
            // "-progress pipe:1" emits key=value lines; out_time_us is the
            // encoded position in microseconds.
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros))
                progress?.Report(Math.Clamp(micros / 1_000_000.0 / total, 0, 1));
        }
        var info = await WriteViaPartialAsync(request.Destination, arguments, cancellationToken, OnLine).ConfigureAwait(false);
        progress?.Report(1.0);
        return info;
    }

    /// <summary>
    /// Runs an arbitrary ffmpeg render (built by the timeline renderer) into
    /// <paramref name="destination"/> via a .partial file, reporting progress
    /// 0..1 against <paramref name="totalSeconds"/> of output.
    /// </summary>
    public async Task<MediaInfo> RenderAsync(IReadOnlyList<string> arguments, double totalSeconds, string destination,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var total = Math.Max(0.1, totalSeconds);
        void OnLine(string line)
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros))
                progress?.Report(Math.Clamp(micros / 1_000_000.0 / total, 0, 1));
        }
        var info = await WriteViaPartialAsync(destination, arguments.ToList(), cancellationToken, OnLine).ConfigureAwait(false);
        progress?.Report(1.0);
        return info;
    }

    /// <summary>
    /// Makes an H.264 copy the in-app player can show (see <see cref="PlaybackConversion"/>). Below normal priority, so
    /// a running game comes first. Canceling ends ffmpeg and deletes the unfinished file.
    /// </summary>
    /// <exception cref="MediaToolException">It failed, or the copy came out shorter than it should be.</exception>
    public async Task<MediaInfo> ConvertForPlaybackAsync(string source, MediaInfo info, string destination, string encoder,
        double? start, double? length, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var expected = info.DurationSeconds;
        if (start is { } from && length is { } most)
            expected = expected > 0 ? Math.Min(most, expected - from) : most;
        var total = Math.Max(0.1, expected);
        void OnLine(string line)
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros))
                progress?.Report(Math.Clamp(micros / 1_000_000.0 / total, 0, 1));
        }
        var made = await WriteViaPartialAsync(destination, PlaybackConversion.Arguments(source, info, encoder, start, length), cancellationToken,
            OnLine, ProcessPriorityClass.BelowNormal).ConfigureAwait(false);
        // ffmpeg can stop early at a damaged spot and still report success.
        if (made.DurationSeconds < expected - Math.Max(1, expected * 0.02))
        {
            TryDelete(destination);
            throw new MediaToolException("The converted copy came out too short.");
        }
        return made;
    }

    /// <summary>
    /// Renders an edit whose sounds go on separate tracks: the picture with the full mix first, then each of <paramref name="sounds"/>.
    /// </summary>
    /// <remarks>
    /// One render for the picture and a short one per sound, joined without encoding again. A single ffmpeg run could do
    /// it too, but its filter graph would need every clip, cut and transition once per sound.
    /// </remarks>
    public async Task<MediaInfo> RenderSeparateAsync(RenderPlan main, IReadOnlyList<(string Name, RenderPlan Plan)> sounds, string destination,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        const double pictureShare = 0.9;
        // The marker in the names lets the startup scan clean up after a crash.
        var stem = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetFileNameWithoutExtension(destination));
        var files = new List<string> { $"{stem} picture{PartialMarker}.mp4" };
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await RenderPartAsync(main, files[0], progress, 0, pictureShare, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < sounds.Count; i++)
            {
                files.Add($"{stem} sound {i + 1}{PartialMarker}.mp4");
                var share = (1 - pictureShare) / sounds.Count;
                await RenderPartAsync(sounds[i].Plan, files[^1], progress, pictureShare + i * share, share, cancellationToken).ConfigureAwait(false);
            }
            var arguments = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
            arguments.AddRange(files.SelectMany(f => new[] { "-i", f }));
            arguments.AddRange(["-map", "0"]);
            arguments.AddRange(Enumerable.Range(1, sounds.Count).SelectMany(i => new[] { "-map", $"{i}:a:0" }));
            arguments.AddRange(["-c", "copy", "-movflags", "+faststart"]);
            AddTrackTitles(arguments, [SoundTracks.MixTitle, .. sounds.Select(s => s.Name)], sounds.Count + 1);
            var info = await WriteViaPartialAsync(destination, arguments, cancellationToken).ConfigureAwait(false);
            progress?.Report(1.0);
            return info;
        }
        finally
        {
            files.ForEach(TryDelete);
        }
    }

    /// <summary>One render into <paramref name="file"/>, reported as <paramref name="share"/> of the whole job.</summary>
    private async Task RenderPartAsync(RenderPlan plan, string file, IProgress<double>? progress, double from, double share, CancellationToken cancellationToken)
    {
        var total = Math.Max(0.1, plan.DurationSeconds);
        var result = await ProcessRunner.RunAsync(FfmpegPath, [.. plan.Arguments, file], line =>
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros))
                progress?.Report(from + share * Math.Clamp(micros / 1_000_000.0 / total, 0, 1));
        }, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0 || !File.Exists(file))
            throw new MediaToolException(DescribeFfmpegFailure(result.StandardError), result.StandardError);
    }

    /// <summary>
    /// Makes a copy of <paramref name="source"/> that is at most <paramref name="plan"/>'s limit in size.
    /// </summary>
    /// <remarks>
    /// Two passes, because one can't aim at a file size: the first measures where the detail is, the second
    /// spends the bits there. x264 on the CPU on purpose: hardware encoders overshoot low targets, and the one
    /// in the graphics card may be busy with the replay. Below normal priority, so a running game comes first.
    /// A difficult clip can still come out too big. The finished file is measured before it gets its real
    /// name; one over the limit is thrown away and made again (<see cref="SizeTarget.AfterMiss"/>).
    /// </remarks>
    /// <exception cref="MediaToolException">It couldn't be read, or stayed over the limit after every attempt.</exception>
    public async Task<MediaInfo> CompressToSizeAsync(string source, string destination, SizePlan plan, double durationSeconds,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        // x264 writes its first-pass notes as files next to this name.
        var passDirectory = Path.Combine(Path.GetTempPath(), "ClipForge", "pass-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(passDirectory);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await CompressOnceAsync(source, destination, plan, durationSeconds,
                        Path.Combine(passDirectory, "x264"), progress, cancellationToken).ConfigureAwait(false);
                }
                catch (OverSizeLimitException ex) when (attempt < CompressAttempts)
                {
                    plan = SizeTarget.AfterMiss(plan, ex.ActualBytes);
                }
                catch (OverSizeLimitException)
                {
                    throw new MediaToolException("It stayed over the size limit. Try a bigger size, or trim the clip first.");
                }
            }
        }
        finally
        {
            try
            {
                Directory.Delete(passDirectory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A few KB in the temp folder.
            }
        }
    }

    /// <summary>
    /// Makes an animated GIF of the clip, or of its last <see cref="GifSize.MaxSeconds"/> if it's longer (replay clips
    /// end on the moment that mattered). One ffmpeg run: palettegen picks 256 colors for this clip and paletteuse
    /// maps to them, which looks far better than GIF's default palette. No sound: GIFs have none.
    /// </summary>
    public async Task<MediaInfo> MakeGifAsync(string source, string destination, GifSize size, double durationSeconds,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var seconds = Math.Min(durationSeconds, GifSize.MaxSeconds);
        var total = Math.Max(0.1, seconds);
        // Never upscaled: min() keeps a small clip at its own height.
        var filter = string.Create(CultureInfo.InvariantCulture,
            $"[0:v:0]fps={size.Fps},scale=-2:'min(ih,{size.Height})':flags=lanczos,split[a][b];[a]palettegen=stats_mode=diff[p];[b][p]paletteuse=dither=bayer:bayer_scale=4:diff_mode=rectangle");
        var arguments = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-progress", "pipe:1", "-nostats" };
        if (durationSeconds > GifSize.MaxSeconds)
            arguments.AddRange(["-sseof", Seconds(-GifSize.MaxSeconds)]);
        arguments.AddRange(["-i", source, "-filter_complex", filter, "-loop", "0", "-f", "gif"]);
        var info = await WriteViaPartialAsync(destination, arguments, cancellationToken, line =>
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros))
                progress?.Report(Math.Clamp(micros / 1_000_000.0 / total, 0, 1));
        }, ProcessPriorityClass.BelowNormal).ConfigureAwait(false);
        progress?.Report(1.0);
        return info;
    }

    /// <summary>
    /// Joins <paramref name="parts"/> of a recording into one MP4 (see <see cref="HighlightReel"/>). Below normal
    /// priority, like the other long encodes, so a game being played comes first.
    /// </summary>
    public async Task<MediaInfo> MakeHighlightReelAsync(string recording, string destination, IReadOnlyList<ReelPart> parts,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var sourceInfo = await ProbeAsync(recording, cancellationToken).ConfigureAwait(false);
        var total = Math.Max(0.1, parts.Sum(p => p.Length));
        var arguments = HighlightReel.Arguments(recording, parts, sourceInfo.AudioStreamCount > 0).ToList();
        var info = await WriteViaPartialAsync(destination, arguments, cancellationToken, line =>
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros))
                progress?.Report(Math.Clamp(micros / 1_000_000.0 / total, 0, 1));
        }, ProcessPriorityClass.BelowNormal).ConfigureAwait(false);
        progress?.Report(1.0);
        return info;
    }

    private const int CompressAttempts = 3;

    private sealed class OverSizeLimitException(long actualBytes) : Exception
    {
        public long ActualBytes { get; } = actualBytes;
    }

    private async Task<MediaInfo> CompressOnceAsync(string source, string destination, SizePlan plan, double durationSeconds,
        string passLog, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        const double firstPassShare = 0.4; // it skips most of the encoding work
        var total = Math.Max(0.1, durationSeconds);
        Action<string> Report(double from, double share) => line =>
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros))
                progress?.Report(from + share * Math.Clamp(micros / 1_000_000.0 / total, 0, 1));
        };

        var video = SizeTarget.VideoArguments(source, plan, passLog);
        var first = await ProcessRunner.RunAsync(FfmpegPath, [.. video, "-pass", "1", "-an", "-f", "null", "-"],
            Report(0, firstPassShare), cancellationToken, priority: ProcessPriorityClass.BelowNormal).ConfigureAwait(false);
        if (first.ExitCode != 0)
            throw new MediaToolException(DescribeFfmpegFailure(first.StandardError), first.StandardError);

        var info = await WriteViaPartialAsync(destination,
            [.. video, "-pass", "2", .. SizeTarget.AudioArguments(plan), "-movflags", "+faststart"],
            cancellationToken, Report(firstPassShare, 1 - firstPassShare), ProcessPriorityClass.BelowNormal, plan.LimitBytes).ConfigureAwait(false);
        progress?.Report(1.0);
        return info;
    }

    /// <summary>
    /// Measures momentary loudness (10 readings a second) of the first audio
    /// track, which in engine recordings is the full mix. Only audio is
    /// decoded, but ffmpeg still reads the whole file to reach it, so on a
    /// long session this is disk-bound and can take a minute or more;
    /// <paramref name="progress"/> reports 0..1 against <paramref name="totalSeconds"/>.
    /// The readings come back on stdout (ametadata file=-) because the stderr
    /// buffer only keeps a tail.
    /// </summary>
    public async Task<IReadOnlyList<LoudnessSample>> MeasureLoudnessAsync(string path, double totalSeconds,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var parser = new LoudMoments.Parser();
        var total = Math.Max(0.1, totalSeconds);
        var lastReported = -1.0;
        void OnLine(string line)
        {
            parser.Add(line);
            var fraction = Math.Clamp(parser.LastSeconds / total, 0, 1);
            if (fraction - lastReported >= 0.01)
            {
                lastReported = fraction;
                progress?.Report(fraction);
            }
        }
        var result = await ProcessRunner.RunAsync(FfmpegPath,
        [
            "-hide_banner", "-nostats", "-v", "error", "-i", path,
            "-map", "0:a:0", "-vn", "-sn", "-dn",
            "-af", "ebur128=metadata=1,ametadata=mode=print:key=lavfi.r128.M:file=-",
            "-f", "null", "-",
        ], OnLine, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new MediaToolException(
                result.StandardError.Contains("matches no streams", StringComparison.OrdinalIgnoreCase)
                    ? "This recording has no sound to listen to."
                    : "Couldn't read the recording's sound.",
                result.StandardError);
        progress?.Report(1.0);
        return parser.Samples;
    }

    /// <summary>Runs ffmpeg with <paramref name="arguments"/> and returns the exit code and stderr tail (probes, tests).</summary>
    public async Task<(int ExitCode, string Errors)> RunFfmpegAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunAsync(FfmpegPath, arguments.ToList(), null, cancellationToken).ConfigureAwait(false);
        return (result.ExitCode, result.StandardError);
    }

    private async Task<MediaInfo> WriteViaPartialAsync(string destination, List<string> arguments, CancellationToken cancellationToken,
        Action<string>? onLine = null, ProcessPriorityClass? priority = null, long? maxBytes = null, TimeSpan? limit = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var partial = PartialPathFor(destination);
        arguments.Add(partial);
        try
        {
            var result = await ProcessRunner.RunAsync(FfmpegPath, arguments, onLine, cancellationToken, priority: priority, limit: limit).ConfigureAwait(false);
            if (result.ExitCode != 0 || !File.Exists(partial))
                throw new MediaToolException(DescribeFfmpegFailure(result.StandardError), result.StandardError);

            var info = await ProbeAsync(partial, cancellationToken).ConfigureAwait(false);
            if (info.DurationSeconds <= 0.1)
                throw new MediaToolException("The saved video came out empty.");
            if (maxBytes is { } most && info.SizeBytes > most)
                throw new OverSizeLimitException(info.SizeBytes);
            File.Move(partial, destination, overwrite: false);
            return info with { SizeBytes = new FileInfo(destination).Length };
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
    }

    public static string PartialPathFor(string destination) =>
        Path.Combine(Path.GetDirectoryName(destination)!,
            Path.GetFileNameWithoutExtension(destination) + PartialMarker + Path.GetExtension(destination));

    /// <remarks>Only tracks that exist get a name: ffmpeg refuses to run when asked to name a missing one.</remarks>
    private static void AddTrackTitles(List<string> arguments, IReadOnlyList<string> titles, int audioTracks)
    {
        for (var track = 0; track < Math.Min(titles.Count, audioTracks); track++)
        {
            if (titles[track].Length == 0)
                continue;
            // Both, because MP4 drops the title; see TitleOf.
            arguments.AddRange([$"-metadata:s:a:{track}", $"title={titles[track]}", $"-metadata:s:a:{track}", $"handler_name={titles[track]}"]);
        }
    }

    private static string DescribeFfmpegFailure(string stderr)
    {
        if (stderr.Contains("No space left", StringComparison.OrdinalIgnoreCase))
            return "The drive is full.";
        if (stderr.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
            return "ClipForge isn't allowed to write to that folder.";
        if (stderr.Contains("Unknown encoder", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("not supported", StringComparison.OrdinalIgnoreCase))
            return "That export format isn't supported on this PC.";
        return "Saving the video failed.";
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Left for the startup recovery scan.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    internal static string Seconds(double value) => value.ToString("0.000", CultureInfo.InvariantCulture);

    private static double ParseDouble(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static double ParseRate(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        var parts = text.Split('/');
        if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator) && denominator > 0)
            return Math.Round(numerator / denominator, 2);
        return ParseDouble(text);
    }
}
