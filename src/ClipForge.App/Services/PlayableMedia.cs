using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClipForge.Core.Editing;
using ClipForge.Core.Media;

namespace ClipForge.App.Services;

/// <summary>
/// Gives the in-app players a file Windows can play with sound.
/// </summary>
/// <remarks>
/// WHY: ClipForge saves clips with several audio tracks (mix, game, mic,
/// apps). WPF's MediaElement (Windows Media Foundation) plays such MP4s
/// silently; it plays the same file with one audio track fine (measured with
/// the Windows session peak meter: 0 vs 0.41). So for multi-track clips the
/// players use a copy holding the video and the mix track only, made with
/// stream copy (no re-encode, a second or two) and cached.
///
/// The copy is as big as the video, so the cache is capped: oldest-used
/// copies go first once it passes <see cref="MaxCacheBytes"/>, and copies not
/// used for a few days are removed at startup. Originals are never touched.
///
/// AV1 doesn't play at all, so those clips get a converted H.264 copy in the same cache (<see cref="ConvertAsync"/>,
/// rules in <see cref="PlaybackConversion"/>). Sharing uses <see cref="GetAsync"/>, which only ever copies the
/// original's own streams, so a converted picture never leaves the app.
///
/// Every cached file and every job is named after the original's path, size and time. A changed original therefore
/// gets a new copy, and the old one is cleaned up with the rest.
/// </remarks>
public sealed class PlayableMedia(string cacheDirectory, MediaTools? media)
{
    private const long MaxCacheBytes = 3L * 1024 * 1024 * 1024;
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(3);

    private readonly ConcurrentDictionary<string, Task<string>> _jobs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How the name of a file that isn't finished ends. Such a file is never played.</summary>
    private const string Unfinished = ".partial.mp4";

    /// <summary>Two, so a long conversion for the editor doesn't keep a short Library clip waiting.</summary>
    private const int MaxConversions = 2;

    private static readonly DateTime StartedUtc = DateTime.UtcNow;

    private readonly SemaphoreSlim _conversionSlots = new(MaxConversions);
    private readonly Dictionary<string, Conversion> _conversions = []; // also the lock for everything in it
    private readonly ConcurrentDictionary<string, bool> _unplayable = new();
    private bool _isShuttingDown;

    /// <summary>One running conversion and how many players wait for it. It's stopped when the last one leaves.</summary>
    private sealed class Conversion
    {
        public required Task<string> Task { get; init; }
        public required CancellationTokenSource Stop { get; init; }
        public int Waiting { get; set; }
        public event Action<double>? Reported;
        public void Report(double share) => Reported?.Invoke(share);
    }

    private sealed class Reporter(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    /// <summary>Raised (on a worker thread) with the original path when its playable copy is ready.</summary>
    public event Action<string>? Ready;

    public static bool NeedsCopy(int audioTracks) => audioTracks > 1;

    /// <summary>The playable copy if it's already made, else null (and starts making it).</summary>
    public string? TryGet(string path, int audioTracks)
    {
        if (!NeedsCopy(audioTracks) || media is null)
            return path;
        if (TryKeyFor(path) is not { } key)
            return null;
        var task = Start(path, key);
        return task.IsCompletedSuccessfully ? task.Result : null;
    }

    /// <summary>The file to play: the copy for multi-track clips (made if needed), else the original.</summary>
    public async Task<string> GetAsync(string path, int audioTracks)
    {
        if (!NeedsCopy(audioTracks) || media is null)
            return path;
        try
        {
            return await Start(path, KeyFor(path)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return path; // picture still plays, just without sound
        }
    }

    /// <summary>One sound track as a small file of its own, if it's already made, else null (and starts making it).</summary>
    /// <remarks>Windows only ever plays a file's first track, so hearing game and mic at different levels takes one player and one file each.</remarks>
    public string? TryGetTrack(string path, int track)
    {
        if (media is null || TryKeyFor(path) is not { } key)
            return null;
        var id = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{key}_t{track}");
        var task = Job(id, () => MakeTrackAsync(path, id, track));
        return task.IsCompletedSuccessfully ? task.Result : null;
    }

    private async Task<string> MakeTrackAsync(string path, string key, int track)
    {
        Directory.CreateDirectory(cacheDirectory);
        var target = Path.Combine(cacheDirectory, key + ".mp4");
        if (!File.Exists(target))
        {
            var temp = target + Unfinished;
            string[] arguments =
            [
                "-hide_banner", "-loglevel", "error", "-y", "-i", path,
                "-map", string.Create(System.Globalization.CultureInfo.InvariantCulture, $"0:a:{track}"), "-vn", "-c", "copy", "-movflags", "+faststart", temp,
            ];
            // A failure stays in _jobs: the editor keeps playing the mix instead of trying again on every tick.
            var (exitCode, errors) = await media!.RunFfmpegAsync(arguments, CancellationToken.None).ConfigureAwait(false);
            if (exitCode != 0 || !File.Exists(temp))
                throw new InvalidOperationException("Couldn't take out one sound track: " + errors);
            File.Move(temp, target, overwrite: true);
        }
        File.SetLastAccessTimeUtc(target, DateTime.UtcNow);
        return target;
    }

    private Task<string> Start(string path, string key) => Job(key, () => MakeAsync(path, key, key, [], notify: true));

    /// <summary>The running or finished job with this id, or a new one.</summary>
    private Task<string> Job(string id, Func<Task<string>> make)
    {
        // A file made earlier in this run may have been pruned since, to make room for others.
        if (_jobs.TryGetValue(id, out var made) && made.IsCompletedSuccessfully && !File.Exists(made.Result))
            _jobs.TryRemove(new(id, made));
        return _jobs.GetOrAdd(id, _ => Task.Run(make));
    }

    /// <summary>
    /// A short playable excerpt of a long recording, e.g. around a session
    /// bookmark: video plus the first audio track, stream-copied (no
    /// re-encode), so it takes a moment even for an hour-long session. The
    /// start snaps back to the keyframe before <paramref name="start"/>, as
    /// with any lossless cut. Cached and pruned like the playable copies.
    /// </summary>
    public Task<string> GetExcerptAsync(string path, double start, double length)
    {
        if (media is null)
            return Task.FromException<string>(new InvalidOperationException("The media tools aren't available."));
        var sourceKey = KeyFor(path);
        var key = sourceKey + PartName(start, length);
        string[] window =
        [
            "-ss", start.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            "-t", length.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
        ];
        return Job(key, () => MakeAsync(path, key, sourceKey, window, notify: false));
    }

    // ---- Converted copies ---------------------------------------------------

    /// <summary>
    /// True when the players need a converted copy: the format never plays here, or Windows has already refused this file.
    /// </summary>
    public bool NeedsConversion(string path, string videoCodec) =>
        PlaybackConversion.IsNeededFor(videoCodec) || (!_unplayable.IsEmpty && TryKeyFor(path) is { } key && _unplayable.ContainsKey(key));

    /// <summary>Remembers, until ClipForge closes or the file changes, that Windows couldn't open this original.</summary>
    public void MarkUnplayable(string path)
    {
        if (TryKeyFor(path) is { } key)
            _unplayable[key] = true;
    }

    /// <summary>The converted copy of the file as it is now, or null if there's none yet. Doesn't start anything.</summary>
    public string? TryGetConverted(string path, double? start = null, double? length = null)
    {
        if (TryKeyFor(path) is not { } key)
            return null;
        var file = ConvertedFile(key, start, length);
        return File.Exists(file) ? Touch(file) : null;
    }

    /// <summary>
    /// Makes the H.264 copy, or joins the conversion that's already making it. Stopped, with nothing left behind, once
    /// everyone who asked for it has canceled.
    /// </summary>
    /// <param name="start">With <paramref name="length"/>: only this part.</param>
    public async Task<string> ConvertAsync(string path, double? start, double? length, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (media is null)
            throw new InvalidOperationException("The media tools aren't available.");
        var sourceKey = KeyFor(path);
        var target = ConvertedFile(sourceKey, start, length);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Conversion? job;
            Task? ending = null;
            lock (_conversions)
            {
                if (_isShuttingDown)
                    throw new OperationCanceledException("ClipForge is closing.");
                if (_conversions.TryGetValue(target, out job) && job.Stop.IsCancellationRequested)
                    ending = job.Task; // still cleaning up after its last player left
                else
                {
                    if (job is null)
                    {
                        if (File.Exists(target))
                            return Touch(target);
                        var stop = new CancellationTokenSource();
                        // The task can't look itself up before this lock is released, so it always finds the entry below.
                        job = new Conversion { Stop = stop, Task = Task.Run(() => RunConversionAsync(path, sourceKey, target, start, length, stop.Token)) };
                        _conversions[target] = job;
                    }
                    job.Waiting++;
                    if (progress is not null)
                        job.Reported += progress.Report;
                }
            }
            if (ending is not null)
            {
                await Task.WhenAny(ending).WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }
            try
            {
                return await job!.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (_conversions)
                {
                    if (progress is not null)
                        job!.Reported -= progress.Report;
                    if (--job!.Waiting == 0)
                        job.Stop.Cancel(); // does nothing when it's done
                }
            }
        }
    }

    /// <summary>Deletes a converted copy that turned out not to play. Any other file is left alone.</summary>
    public void DiscardConverted(string file)
    {
        if (string.Equals(Path.GetDirectoryName(file), Path.GetFullPath(cacheDirectory), StringComparison.OrdinalIgnoreCase)
            && file.EndsWith(ConvertedEnd, StringComparison.OrdinalIgnoreCase))
            TryDelete(new FileInfo(file));
    }

    /// <summary>ClipForge is closing: ends every conversion and waits until their unfinished files are gone.</summary>
    public async Task StopConversionsAsync()
    {
        List<Task> running;
        lock (_conversions)
        {
            _isShuttingDown = true;
            foreach (var job in _conversions.Values)
                job.Stop.Cancel();
            running = _conversions.Values.Select(j => (Task)j.Task).ToList();
        }
        await Task.WhenAll(running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private const string ConvertedEnd = "_h264.mp4";

    private string ConvertedFile(string sourceKey, double? start, double? length) =>
        Path.Combine(Path.GetFullPath(cacheDirectory), sourceKey + (start is { } from && length is { } most ? PartName(from, most) : "") + ConvertedEnd);

    private async Task<string> RunConversionAsync(string path, string sourceKey, string target, double? start, double? length, CancellationToken stop)
    {
        // Gets its real name only when it's finished, checked, and still matches the original.
        var unfinished = target + Unfinished;
        var hasSlot = false;
        try
        {
            await _conversionSlots.WaitAsync(stop).ConfigureAwait(false);
            hasSlot = true;
            Directory.CreateDirectory(cacheDirectory);
            TryDelete(new FileInfo(unfinished)); // from a crash
            var info = await media!.ProbeAsync(path, stop).ConfigureAwait(false);
            var encoder = EncoderProbe.Pick(EncoderChoice.Hardware, VideoCodec.H264, await EncoderProbe.WorkingHardwareEncodersAsync(media).WaitAsync(stop).ConfigureAwait(false));
            var progress = new Reporter(share => ReportTo(target, share));
            try
            {
                await media.ConvertForPlaybackAsync(path, info, unfinished, encoder, start, length, progress, stop).ConfigureAwait(false);
            }
            catch (MediaToolException) when (encoder != SoftwareEncoder)
            {
                // The graphics card can be out of encoder sessions or refuse the size. The processor takes anything.
                await media.ConvertForPlaybackAsync(path, info, unfinished, SoftwareEncoder, start, length, progress, stop).ConfigureAwait(false);
            }
            stop.ThrowIfCancellationRequested();
            ThrowIfChanged(path, sourceKey);
            File.Move(unfinished, target, overwrite: true);
            Touch(target);
            Prune(keep: target);
            return target;
        }
        finally
        {
            TryDelete(new FileInfo(unfinished));
            if (hasSlot)
                _conversionSlots.Release();
            lock (_conversions)
                _conversions.Remove(target);
        }
    }

    private const string SoftwareEncoder = "libx264";

    private void ReportTo(string target, double share)
    {
        Conversion? job;
        lock (_conversions)
            _conversions.TryGetValue(target, out job);
        job?.Report(share);
    }

    /// <summary>A copy of a file that was replaced or still being written meanwhile could show the wrong video.</summary>
    private static void ThrowIfChanged(string path, string sourceKey)
    {
        if (TryKeyFor(path) != sourceKey)
            throw new InvalidOperationException("The original changed while its copy was being made.");
    }

    // ---- Making and cleaning up ---------------------------------------------

    /// <param name="sourceKey">The original as it was when this was asked for (<see cref="KeyFor"/>).</param>
    /// <param name="inputOptions">ffmpeg options placed before -i (an excerpt's -ss and -t).</param>
    /// <param name="notify">Raise <see cref="Ready"/>; only for whole-file copies, which the Library waits on.</param>
    private async Task<string> MakeAsync(string path, string key, string sourceKey, string[] inputOptions, bool notify)
    {
        Directory.CreateDirectory(cacheDirectory);
        var target = Path.Combine(cacheDirectory, key + ".mp4");
        if (!File.Exists(target))
        {
            var temp = target + Unfinished;
            // "0:a:0?": a recording without sound still gives a (silent) preview instead of failing.
            string[] arguments =
            [
                "-hide_banner", "-loglevel", "error", "-y", .. inputOptions, "-i", path,
                "-map", "0:v:0", "-map", "0:a:0?", "-c", "copy", "-avoid_negative_ts", "make_zero", "-movflags", "+faststart", temp,
            ];
            try
            {
                var (exitCode, errors) = await media!.RunFfmpegAsync(arguments, CancellationToken.None).ConfigureAwait(false);
                if (exitCode != 0 || !File.Exists(temp))
                    throw new InvalidOperationException("Couldn't make a playable copy: " + errors);
                ThrowIfChanged(path, sourceKey);
                File.Move(temp, target, overwrite: true);
            }
            catch
            {
                _jobs.TryRemove(key, out _); // allow a retry later
                TryDelete(new FileInfo(temp));
                throw;
            }
            Prune(keep: target);
        }
        File.SetLastAccessTimeUtc(target, DateTime.UtcNow);
        if (notify)
            Ready?.Invoke(path);
        return target;
    }

    /// <summary>Removes old copies: unused for a few days, or oldest-used beyond the size cap.</summary>
    public void Prune(string? keep = null)
    {
        try
        {
            if (!Directory.Exists(cacheDirectory))
                return;
            var files = new DirectoryInfo(cacheDirectory).GetFiles("*.mp4")
                .OrderByDescending(f => f.LastAccessTimeUtc).ToList();
            long total = 0;
            foreach (var file in files)
            {
                if (file.Name.EndsWith(Unfinished, StringComparison.OrdinalIgnoreCase))
                {
                    // Being written right now, or left from a run that crashed.
                    if (file.LastWriteTimeUtc < StartedUtc)
                        TryDelete(file);
                    continue;
                }
                total += file.Length;
                var expired = DateTime.UtcNow - file.LastAccessTimeUtc > MaxAge || total > MaxCacheBytes;
                if (expired && !string.Equals(file.FullName, keep, StringComparison.OrdinalIgnoreCase))
                    TryDelete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cache housekeeping is best effort.
        }
    }

    private static void TryDelete(FileInfo file)
    {
        try
        {
            file.Delete(); // fails harmlessly if a player still has it open
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string Touch(string file)
    {
        try
        {
            File.SetLastAccessTimeUtc(file, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only decides when it's cleaned up.
        }
        return file;
    }

    private static string PartName(double start, double length) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"-{start:0.0}-{length:0.0}").Replace('.', '_');

    private static string? TryKeyFor(string path)
    {
        try
        {
            return KeyFor(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // the original is gone
        }
    }

    private static string KeyFor(string path)
    {
        var file = new FileInfo(path);
        var key = $"{file.FullName.ToUpperInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..20];
    }
}
