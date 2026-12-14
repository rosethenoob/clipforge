using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using ClipForge.Core.Editing;
using ClipForge.Core.Media;

namespace ClipForge.App.Editor;

/// <summary>Thumbnail frames for one media file, one every <see cref="StepSeconds"/>.</summary>
public sealed class ThumbnailStrip(double stepSeconds, IReadOnlyList<string> files)
{
    private readonly ConcurrentDictionary<int, BitmapSource?> _loaded = new();

    public double StepSeconds { get; } = stepSeconds;
    public int Count => files.Count;

    /// <summary>Frame nearest to <paramref name="seconds"/>, decoded on first use and kept (small: 72 px high JPEGs).</summary>
    public BitmapSource? At(double seconds)
    {
        if (files.Count == 0)
            return null;
        var index = Math.Clamp((int)Math.Round(seconds / StepSeconds), 0, files.Count - 1);
        return _loaded.GetOrAdd(index, i => Load(files[i]));
    }

    private static BitmapSource? Load(string path)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad; // read now, don't keep the file open
            image.UriSource = new Uri(path);
            image.DecodePixelHeight = 72;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>Audio peaks for one media file: one value (0..1) per 10 ms.</summary>
public sealed record Waveform(float[] Peaks)
{
    public const double SecondsPerPeak = 0.01;

    /// <summary>-60 dB: below anything a person or a game makes, above the noise of an empty track.</summary>
    private const float SilenceLevel = 0.001f;

    public bool IsSilent { get; } = Peaks.All(p => p < SilenceLevel);
}

/// <summary>
/// Makes timeline thumbnails and waveforms in the background with ffmpeg and
/// caches them on disk, keyed by file path, size and modified time.
/// </summary>
/// <remarks>
/// WHY ffmpeg up front instead of decoding while drawing: the timeline repaints
/// on every mouse move; it must only ever read finished, small images and a
/// float array. One extraction pass per file (fps filter + scale to 72 px) is
/// cheap, and the result survives restarts. Long recordings get a wider step
/// so a file never produces more than ~400 frames.
/// </remarks>
public sealed class MediaPreviewCache(string cacheRoot, MediaTools? media)
{
    private const int MaxFrames = 400;
    private const int WaveRate = 4000;            // Hz: plenty for a drawing, tiny to read
    private const int SamplesPerPeak = WaveRate / 100;

    private readonly ConcurrentDictionary<string, ThumbnailStrip> _strips = new();
    private readonly ConcurrentDictionary<string, IReadOnlyList<Waveform>> _waves = new(); // by sound track
    private readonly ConcurrentDictionary<string, Task> _pending = new();
    private readonly SemaphoreSlim _gate = new(2); // at most two ffmpeg jobs at once

    /// <summary>Raised (on a worker thread) when new thumbnails or a waveform are ready.</summary>
    public event Action? Updated;

    public ThumbnailStrip? Thumbnails(MediaRef item)
    {
        if (_strips.TryGetValue(item.Path, out var strip))
            return strip;
        Request(item);
        return null;
    }

    /// <param name="track">Sound track of the file; 0 is the mix.</param>
    public Waveform? WaveformFor(MediaRef item, int track = 0)
    {
        if (_waves.TryGetValue(item.Path, out var waves))
            return track < waves.Count ? waves[track] : null;
        Request(item);
        return null;
    }

    /// <summary>True once the file's sound has been measured. The first call starts that.</summary>
    public bool HasSound(MediaRef item)
    {
        if (_waves.ContainsKey(item.Path))
            return true;
        Request(item);
        return false;
    }

    /// <summary>
    /// True when a track holds nothing but silence from start to end: no microphone, or an app that wasn't running.
    /// A track that hasn't been measured counts as having sound.
    /// </summary>
    public bool IsSilent(MediaRef item, int track) =>
        _waves.TryGetValue(item.Path, out var waves) && track < waves.Count && waves[track].IsSilent;

    private void Request(MediaRef item)
    {
        if (media is null || !File.Exists(item.Path))
            return;
        _pending.GetOrAdd(item.Path, _ => Task.Run(() => BuildAsync(item)));
    }

    private async Task BuildAsync(MediaRef item)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var folder = Path.Combine(cacheRoot, KeyFor(item.Path));
            Directory.CreateDirectory(folder);
            if (item.HasVideo)
                _strips[item.Path] = await BuildThumbnailsAsync(item, folder).ConfigureAwait(false);
            if (item.AudioTracks > 0 || item.Kind == MediaKind.Audio)
                _waves[item.Path] = await BuildWaveformsAsync(item, folder).ConfigureAwait(false);
            Updated?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Previews are decoration: a failure just leaves the clip plain.
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ThumbnailStrip> BuildThumbnailsAsync(MediaRef item, string folder)
    {
        var seconds = Ticks.ToSeconds(item.Duration);
        var step = item.Kind == MediaKind.Image || seconds <= 0 ? 1 : Math.Max(1.0, Math.Ceiling(seconds / MaxFrames));
        var existing = Directory.GetFiles(folder, "f_*.jpg").OrderBy(f => f, StringComparer.Ordinal).ToList();
        if (existing.Count == 0)
        {
            var filter = item.Kind == MediaKind.Image ? "scale=-2:72" : $"fps=1/{step.ToString(CultureInfo.InvariantCulture)},scale=-2:72";
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-i", item.Path, "-vf", filter, "-q:v", "6" };
            if (item.Kind != MediaKind.Video)
                args.AddRange(["-frames:v", "1"]);
            args.Add(Path.Combine(folder, "f_%05d.jpg"));
            await media!.RunFfmpegAsync(args, CancellationToken.None).ConfigureAwait(false);
            existing = Directory.GetFiles(folder, "f_*.jpg").OrderBy(f => f, StringComparer.Ordinal).ToList();
        }
        return new ThumbnailStrip(step, existing);
    }

    /// <summary>
    /// Peaks of every sound track. ffmpeg writes them all as raw 16-bit mono at 4 kHz in one pass, because reading a long
    /// session from disk once per track would take minutes.
    /// </summary>
    private async Task<IReadOnlyList<Waveform>> BuildWaveformsAsync(MediaRef item, string folder)
    {
        var tracks = Math.Max(1, item.AudioTracks);
        var cached = Enumerable.Range(0, tracks)
            .Select(t => Path.Combine(folder, t == 0 ? "wave.bin" : string.Create(CultureInfo.InvariantCulture, $"wave{t}.bin"))).ToList();
        if (cached.TrueForAll(File.Exists))
            return cached.Select(f => new Waveform(ReadFloats(f))).ToList();

        var raw = cached.Select(f => f + ".raw").ToList();
        try
        {
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-i", item.Path };
            for (var track = 0; track < tracks; track++)
            {
                args.AddRange(["-map", string.Create(CultureInfo.InvariantCulture, $"0:a:{track}"), "-ac", "1",
                    "-ar", WaveRate.ToString(CultureInfo.InvariantCulture), "-f", "s16le", raw[track]]);
            }
            var (exitCode, errors) = await media!.RunFfmpegAsync(args, CancellationToken.None).ConfigureAwait(false);
            if (exitCode != 0)
                throw new InvalidOperationException("Couldn't read the sound: " + errors);
            var waves = new List<Waveform>();
            for (var track = 0; track < tracks; track++)
            {
                var peaks = await ReadPeaksAsync(raw[track]).ConfigureAwait(false);
                WriteFloats(cached[track], peaks);
                waves.Add(new Waveform(peaks));
            }
            return waves;
        }
        finally
        {
            foreach (var file in raw)
                File.Delete(file);
        }
    }

    /// <summary>The loudest sample of every 10 ms.</summary>
    private static async Task<float[]> ReadPeaksAsync(string rawFile)
    {
        var stream = File.OpenRead(rawFile);
        await using var _ = stream.ConfigureAwait(false);
        var peaks = new List<float>((int)(stream.Length / (SamplesPerPeak * 2)) + 1);
        var buffer = new byte[SamplesPerPeak * 2];
        int read;
        while ((read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false).ConfigureAwait(false)) >= 2)
        {
            var peak = 0;
            for (var i = 0; i + 1 < read; i += 2)
                peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(buffer, i)));
            peaks.Add(peak / 32768f);
        }
        return [.. peaks];
    }

    private static string KeyFor(string path)
    {
        var file = new FileInfo(path);
        var key = $"{file.FullName.ToUpperInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];
    }

    private static float[] ReadFloats(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var values = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, values, 0, values.Length * 4);
        return values;
    }

    private static void WriteFloats(string path, float[] values)
    {
        var bytes = new byte[values.Length * 4];
        Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
        File.WriteAllBytes(path, bytes);
    }
}
