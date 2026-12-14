using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace ClipForge.App.Services;

/// <summary>
/// The file to hand over when a clip leaves ClipForge by clipboard or by drag: same picture, same name, one sound track.
/// </summary>
/// <remarks>
/// WHY: ClipForge clips hold the full mix first and then game, mic and apps on tracks of their own. Discord and most
/// other sites play one track only. Some pick a different one or drop the sound, so what's shared has just the mix.
///
/// The players already need exactly that copy (see <see cref="PlayableMedia"/>). Here it only gets the clip's name, as a
/// second name for the same file (hard link), so it costs no disk space and no time.
/// </remarks>
public sealed partial class ShareCopies(string directory, PlayableMedia playable)
{
    /// <summary>Above this the original is used: copying would take long, and no chat accepts a file that big.</summary>
    private const long MaxClipBytes = 1_000_000_000;

    /// <summary>All copies together. They only take space of their own once the players' copy is gone.</summary>
    private const long MaxTotalBytes = 3L * 1024 * 1024 * 1024;

    /// <summary>Long enough to paste something copied yesterday.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(3);

    /// <summary>The one-track copy under the clip's own name, or <paramref name="path"/> itself when none is needed or it can't be made.</summary>
    public async Task<string> GetAsync(string path, int audioTracks)
    {
        if (!PlayableMedia.NeedsCopy(audioTracks) || new FileInfo(path) is not { Exists: true, Length: <= MaxClipBytes })
            return path;
        var copy = await playable.GetAsync(path, audioTracks).ConfigureAwait(false);
        if (string.Equals(copy, path, StringComparison.OrdinalIgnoreCase))
            return path;
        try
        {
            return await Task.Run(() => GiveName(copy, Path.GetFileNameWithoutExtension(path))).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return path;
        }
    }

    private string GiveName(string copy, string name)
    {
        // A folder per clip: two clips can have the same name in different game folders.
        var folder = Path.Combine(directory, Path.GetFileNameWithoutExtension(copy));
        var target = Path.Combine(folder, name + ".mp4");
        Directory.CreateDirectory(folder);
        if (!File.Exists(target) && !CreateHardLink(target, copy, 0))
            File.Copy(copy, target); // drives without hard links, such as exFAT in portable mode
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow); // when it was last used, for Prune
        Prune(folder);
        return target;
    }

    /// <summary>Removes copies nobody used for a few days, and the oldest ones beyond the size limit.</summary>
    public void Prune(string? keep = null)
    {
        try
        {
            if (!Directory.Exists(directory))
                return;
            long total = 0;
            foreach (var folder in new DirectoryInfo(directory).GetDirectories().OrderByDescending(d => d.LastWriteTimeUtc))
            {
                total += folder.GetFiles().Sum(f => f.Length);
                var isOld = DateTime.UtcNow - folder.LastWriteTimeUtc > MaxAge || total > MaxTotalBytes;
                if (isOld && !string.Equals(folder.FullName, keep, StringComparison.OrdinalIgnoreCase))
                    folder.Delete(recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another app still reads one of them. The next run tries again.
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string newName, string existingFile, nint reserved);
}
