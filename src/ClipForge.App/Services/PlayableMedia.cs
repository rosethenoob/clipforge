using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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
/// </remarks>
public sealed class PlayableMedia(string cacheDirectory, MediaTools? media)
{
    private const long MaxCacheBytes = 3L * 1024 * 1024 * 1024;
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(3);

    private readonly ConcurrentDictionary<string, Task<string>> _jobs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised (on a worker thread) with the original path when its playable copy is ready.</summary>
    public event Action<string>? Ready;

    public static bool NeedsCopy(int audioTracks) => audioTracks > 1;

    /// <summary>The playable copy if it's already made, else null (and starts making it).</summary>
    public string? TryGet(string path, int audioTracks)
    {
        if (!NeedsCopy(audioTracks) || media is null)
            return path;
        var task = Start(path);
        return task.IsCompletedSuccessfully ? task.Result : null;
    }

    /// <summary>The file to play: the copy for multi-track clips (made if needed), else the original.</summary>
    public async Task<string> GetAsync(string path, int audioTracks)
    {
        if (!NeedsCopy(audioTracks) || media is null)
            return path;
        try
        {
            return await Start(path).ConfigureAwait(false);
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
        if (media is null)
            return null;
        var id = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{path}|{track}");
        var task = Job(id, () => MakeTrackAsync(path, track));
        return task.IsCompletedSuccessfully ? task.Result : null;
    }

    private async Task<string> MakeTrackAsync(string path, int track)
    {
        Directory.CreateDirectory(cacheDirectory);
        var target = Path.Combine(cacheDirectory, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{KeyFor(path)}_t{track}.mp4"));
        if (!File.Exists(target))
        {
            var temp = target + ".partial.mp4";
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

    private Task<string> Start(string path) => Job(path, () => MakeAsync(path, KeyFor(path), [], notify: true));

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
        var key = $"{KeyFor(path)}-{start:0.0}-{length:0.0}".Replace('.', '_');
        string[] window =
        [
            "-ss", start.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            "-t", length.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
        ];
        return Job(key, () => MakeAsync(path, key, window, notify: false));
    }

    /// <param name="inputOptions">ffmpeg options placed before -i (an excerpt's -ss and -t).</param>
    /// <param name="notify">Raise <see cref="Ready"/>; only for whole-file copies, which the Library waits on.</param>
    private async Task<string> MakeAsync(string path, string key, string[] inputOptions, bool notify)
    {
        Directory.CreateDirectory(cacheDirectory);
        var target = Path.Combine(cacheDirectory, key + ".mp4");
        if (!File.Exists(target))
        {
            var temp = target + ".partial.mp4";
            // "0:a:0?": a recording without sound still gives a (silent) preview instead of failing.
            string[] arguments =
            [
                "-hide_banner", "-loglevel", "error", "-y", .. inputOptions, "-i", path,
                "-map", "0:v:0", "-map", "0:a:0?", "-c", "copy", "-avoid_negative_ts", "make_zero", "-movflags", "+faststart", temp,
            ];
            var (exitCode, errors) = await media!.RunFfmpegAsync(arguments, CancellationToken.None).ConfigureAwait(false);
            if (exitCode != 0 || !File.Exists(temp))
            {
                _jobs.TryRemove(notify ? path : key, out _); // allow a retry later
                throw new InvalidOperationException("Couldn't make a playable copy: " + errors);
            }
            File.Move(temp, target, overwrite: true);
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

    private static string KeyFor(string path)
    {
        var file = new FileInfo(path);
        var key = $"{file.FullName.ToUpperInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..20];
    }
}
