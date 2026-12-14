using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace ClipForge.App.ViewModels;

/// <summary>
/// Decodes library thumbnails off the UI thread and keeps the most recently
/// used ones, shared by every list that shows clip cards (Library, the Editor
/// and Mark up start screens).
/// </summary>
/// <remarks>
/// WHY: thumbnails used to be decoded on the UI thread the first time a card
/// was bound, so opening a big library or scrolling fast stuttered. Now a
/// card shows blank for a moment and its picture arrives when decoded.
///
/// Memory: a 320-px-wide thumbnail is roughly 0.2 MB decoded. The cache keeps
/// <see cref="Capacity"/> of them (about 80 MB at most); cards don't hold
/// their own copy, so scrolling through thousands of clips doesn't keep
/// thousands of pictures alive. Images on screen stay alive through their
/// Image controls even after the cache lets go of them.
///
/// Threading: called from the UI thread only. Decoding runs on the pool;
/// BitmapImage is frozen there, so it can be used from any thread.
/// </remarks>
public static class ThumbnailCache
{
    private const int Capacity = 400;

    private static readonly Dictionary<string, LinkedListNode<(string Path, BitmapImage Image)>> Entries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<(string Path, BitmapImage Image)> Recent = new();
    private static readonly Dictionary<string, Task<BitmapImage?>> Loading = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The decoded thumbnail if it's cached (and marks it recently used), else null.</summary>
    public static BitmapImage? TryGet(string path)
    {
        if (!Entries.TryGetValue(path, out var node))
            return null;
        Recent.Remove(node);
        Recent.AddFirst(node);
        return node.Value.Image;
    }

    /// <summary>Decodes on the pool (once per path at a time) and caches the result. Null if it can't be read.</summary>
    public static Task<BitmapImage?> LoadAsync(string path)
    {
        if (TryGet(path) is { } cached)
            return Task.FromResult<BitmapImage?>(cached);
        if (Loading.TryGetValue(path, out var pending))
            return pending;
        var task = DecodeAsync(path);
        Loading[path] = task;
        return task;
    }

    private static async Task<BitmapImage?> DecodeAsync(string path)
    {
        try
        {
            var image = await Task.Run(() => Formatting.Thumbnail(path));
            if (image is not null)
                Add(path, image);
            return image;
        }
        finally
        {
            Loading.Remove(path); // back on the UI thread: the await resumes on the caller's context
        }
    }

    private static void Add(string path, BitmapImage image)
    {
        if (Entries.TryGetValue(path, out var existing))
            Recent.Remove(existing);
        var node = Recent.AddFirst((path, image));
        Entries[path] = node;
        while (Recent.Count > Capacity && Recent.Last is { } oldest)
        {
            Recent.RemoveLast();
            Entries.Remove(oldest.Value.Path);
        }
    }
}
