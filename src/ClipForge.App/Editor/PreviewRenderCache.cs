using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using ClipForge.Core.Editing;

namespace ClipForge.App.Editor;

/// <summary>
/// Quick low-resolution renders of part of an edit, so effects the live
/// preview can't show (transitions, reverse, green screen, video overlays)
/// can be watched before exporting.
/// </summary>
/// <remarks>
/// KEY: a hash of the sliced project's JSON. Any edit inside the range gives
/// a new key, so a stale render is never shown; undoing back to an earlier
/// state finds its render again. Files live under the app's cache folder,
/// capped at <see cref="MaxCacheBytes"/>, least recently used deleted first.
/// User media is never stored here.
/// </remarks>
public sealed class PreviewRenderCache(string directory)
{
    public const long MaxCacheBytes = 500L * 1024 * 1024;

    private readonly ConcurrentDictionary<string, bool> _known = new();

    public string Directory { get; } = directory;

    /// <summary>The project as it will be rendered for <paramref name="from"/>..<paramref name="to"/>, and its cache key.</summary>
    public static (EditProject Slice, string Key) Prepare(EditProject project, long from, long to)
    {
        var slice = project with
        {
            Timeline = TimelineSlicer.Slice(project.Timeline, from, to),
            // Name, dates and export choices don't change the preview picture.
            Name = "",
            ModifiedUtc = default,
            CreatedUtc = default,
            Export = new ExportSettings(),
        };
        var json = EditProjectStore.Serialize(slice with { Id = "preview" });
        // Slicing cuts clips, and every cut makes new random ids. Numbering them keeps the key the same for the
        // same picture, so a finished preview is found again.
        var ids = slice.Timeline.Clips.SelectMany(c => c.Blurs.Select(b => b.Id).Prepend(c.Id))
            .Concat(slice.Timeline.AudioLanes.SelectMany(l => l.Clips).Select(a => a.Id));
        var number = 0;
        foreach (var id in ids)
            json = json.Replace(id, $"#{number++}", StringComparison.Ordinal);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..24].ToLowerInvariant();
        return (slice, hash);
    }

    public string PathFor(string key) => Path.Combine(Directory, key + ".mp4");

    public bool Has(string key)
    {
        if (_known.TryGetValue(key, out var exists) && exists)
            return true;
        var found = File.Exists(PathFor(key));
        if (found)
            _known[key] = true;
        return found;
    }

    public void Remember(string key) => _known[key] = true;

    /// <summary>Deletes the oldest renders past the size cap (best effort; files in use are skipped).</summary>
    public void Prune()
    {
        try
        {
            if (!System.IO.Directory.Exists(Directory))
                return;
            long total = 0;
            foreach (var file in new DirectoryInfo(Directory).GetFiles("*.mp4").OrderByDescending(f => f.LastWriteTimeUtc))
            {
                total += file.Length;
                if (total <= MaxCacheBytes)
                    continue;
                try
                {
                    file.Delete();
                    _known.TryRemove(Path.GetFileNameWithoutExtension(file.Name), out _);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use by the preview player; it goes next time.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cache housekeeping is best effort.
        }
    }
}
