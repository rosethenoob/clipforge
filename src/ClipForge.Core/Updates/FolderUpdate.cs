using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace ClipForge.Core.Updates;

/// <summary>
/// Updates a ClipForge folder, installed or portable, by replacing the files that changed.
/// </summary>
/// <remarks>
/// All work happens in <see cref="WorkFolder"/> inside the folder itself. That keeps everything on one drive, where
/// putting a file in place is a rename: quick, and possible to undo.
///  1. While ClipForge runs, <see cref="Unpack"/> opens the whole zip there, or <see cref="UpdateClient.PrepareChangesAsync"/>
///     fetches the files that are different.
///  2. The unpacked ClipForge starts, waits for the old one to quit, and calls <see cref="Apply"/>.
///  3. The updated ClipForge calls <see cref="CleanUp"/> later on.
///
/// Setup isn't used for this, also not for an installed copy: if it fails halfway it can't put back what it replaced, and leaves a
/// ClipForge that doesn't record.
///
/// Only files that are in the new version are replaced, plus leftovers in the folders that are entirely ClipForge's.
/// Anything else in the folder may be the user's.
/// </remarks>
public static class FolderUpdate
{
    public const string WorkFolder = ".update";
    /// <summary>The folder inside the portable zip.</summary>
    private const string ZipFolder = "ClipForge";
    /// <summary>Written last, with the version. Without it, the folder isn't used.</summary>
    private const string CompleteMarker = "complete.txt";
    /// <summary>The version that's being fetched, so a later try can use what's there already.</summary>
    private const string StartedMarker = "started.txt";
    /// <summary>Every file of the new version with its hash, also those that aren't in <see cref="UnpackedFolder"/> because they didn't change.</summary>
    private const string ListFile = "files.json";
    /// <summary>In the folder of an installed copy: files that updates added. The uninstaller only knows the ones Setup put there (installer\ClipForge.iss).</summary>
    private const string AddedFile = "added-files.txt";

    private sealed record NewFile(string Path, string Sha256);

    /// <summary>The same four folders the installer clears (installer\ClipForge.iss).</summary>
    private static readonly string[] OwnFolders = ["engine", "plugins", "tools", "licenses"];

    /// <summary>A virus scanner can hold a new file for a few seconds.</summary>
    private static readonly TimeSpan BusyFileWait = TimeSpan.FromSeconds(15);

    private static string Work(string application, string part) => Path.Combine(application, WorkFolder, part);

    /// <summary>The unpacked new version.</summary>
    public static string UnpackedFolder(string application) => Path.Combine(Work(application, "new"), ZipFolder);

    /// <summary>Unpacks the new version next to the running one, which doesn't notice.</summary>
    public static void Unpack(string zip, string application, string version)
    {
        CleanUp(application);
        using (var archive = ZipFile.OpenRead(zip))
        {
            // Unpacked once here, and copied once more by Apply.
            UpdateClient.RequireSpace(application, 2 * archive.Entries.Sum(e => e.Length));
            archive.ExtractToDirectory(Work(application, "new"));
        }
        if (!File.Exists(Path.Combine(UnpackedFolder(application), "ClipForge.exe")))
            throw new UpdateException("The update doesn't have ClipForge in it. Get it from the download page instead.");
        var unpacked = UnpackedFolder(application);
        Complete(application, version, Directory.EnumerateFiles(unpacked, "*", SearchOption.AllDirectories)
            .Select(f => new NewFile(Path.GetRelativePath(unpacked, f), Hash(f))));
    }

    private static void Complete(string application, string version, IEnumerable<NewFile> files)
    {
        File.WriteAllText(Work(application, ListFile), JsonSerializer.Serialize(files.ToList()));
        File.WriteAllText(Work(application, CompleteMarker), version);
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    // ---- Only what changed -------------------------------------------------

    /// <param name="ToFetch">Files that are new or different.</param>
    /// <param name="ToCopy">Files that are the same, but that the unpacked ClipForge needs next to it to run.</param>
    internal sealed record Plan(IReadOnlyList<PackedFile> ToFetch, IReadOnlyList<PackedFile> ToCopy);

    /// <summary>Compares a new version with the folder. Reads every file in it, which takes a second or two.</summary>
    internal static async Task<Plan> PlanAsync(string application, PackedFiles list, CancellationToken cancellationToken)
    {
        var (fetch, copy) = (new List<PackedFile>(), new List<PackedFile>());
        foreach (var file in list.Files.Where(f => IsReplaceable(application, Native(f.Path))))
        {
            if (!await HasAsync(application, file, cancellationToken).ConfigureAwait(false))
                fetch.Add(file);
            else if (!OwnFolders.Contains(file.Path.Split('/')[0], StringComparer.OrdinalIgnoreCase))
                copy.Add(file); // replacing files takes neither the engine nor the tools
        }
        return new Plan(fetch, copy);
    }

    /// <summary>Whether the folder has exactly this file.</summary>
    internal static async Task<bool> HasAsync(string folder, PackedFile file, CancellationToken cancellationToken)
    {
        var path = Path.Combine(folder, Native(file.Path));
        return File.Exists(path) && new FileInfo(path).Length == file.Size
            && await FileTransfer.HashAsync(path, cancellationToken).ConfigureAwait(false) == file.Sha256;
    }

    /// <summary>Gets the work folder ready, keeping what an earlier try for the same version fetched.</summary>
    internal static void Begin(string application, string version)
    {
        var started = Work(application, StartedMarker);
        if (!File.Exists(started) || File.ReadAllText(started) != version)
            CleanUp(application);
        Directory.CreateDirectory(UnpackedFolder(application));
        File.Delete(Work(application, CompleteMarker));
        File.WriteAllText(started, version);
    }

    /// <summary>Unpacks one fetched file.</summary>
    /// <exception cref="InvalidDataException">It isn't the file the list describes.</exception>
    internal static async Task AddAsync(string application, PackedFile file, Stream packed, CancellationToken cancellationToken)
    {
        var target = Path.Combine(UnpackedFolder(application), Native(file.Path));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await using var unpacked = file.IsCompressed ? new DeflateStream(packed, CompressionMode.Decompress, leaveOpen: true) : packed;
            // One byte too many is enough to know it's wrong, however much more there would be.
            await using var limited = new LimitedStream(unpacked, file.Size + 1);
            await limited.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        }
        if (!await HasAsync(UnpackedFolder(application), file, cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException($"{file.Path} arrived damaged.");
    }

    /// <summary>Adds what the unpacked ClipForge needs to run, and marks the update as ready.</summary>
    internal static async Task FinishAsync(string application, string version, PackedFiles list, Plan plan, CancellationToken cancellationToken)
    {
        var unpacked = UnpackedFolder(application);
        foreach (var file in plan.ToCopy)
        {
            var copy = Path.Combine(unpacked, Native(file.Path));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(Path.Combine(application, Native(file.Path)), copy, overwrite: true);
            if (!await HasAsync(unpacked, file, cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException($"{file.Path} changed while it was copied.");
        }
        Complete(application, version, list.Files.Select(f => new NewFile(Native(f.Path), f.Sha256)));
    }

    private static string Native(string path) => path.Replace('/', Path.DirectorySeparatorChar);

    // ---- Installing --------------------------------------------------------

    public static bool IsUnpacked(string application, string version)
    {
        var marker = Work(application, CompleteMarker);
        return File.Exists(marker) && File.ReadAllText(marker) == version;
    }

    /// <summary>
    /// Whether the unpacked ClipForge can be started: all the files it needs are there and undamaged. Without them it would quit
    /// before it could open the old version again. The rest is checked by <see cref="Apply"/>, which can still go back.
    /// </summary>
    public static bool CanStart(string application, string version)
    {
        if (!IsUnpacked(application, version) || !File.Exists(Work(application, ListFile)))
            return false;
        var unpacked = UnpackedFolder(application);
        return JsonSerializer.Deserialize<List<NewFile>>(File.ReadAllText(Work(application, ListFile)))!
            .Where(f => IsReplaceable(application, f.Path) && !OwnFolders.Contains(f.Path.Split(Path.DirectorySeparatorChar)[0], StringComparer.OrdinalIgnoreCase))
            .All(f => File.Exists(Path.Combine(unpacked, f.Path)) && Hash(Path.Combine(unpacked, f.Path)) == f.Sha256);
    }

    /// <summary>
    /// Puts the unpacked version in place. ClipForge must not be running from <paramref name="application"/>. If anything
    /// goes wrong, every file that was moved goes back first.
    /// </summary>
    /// <exception cref="IOException">A file is in use or the drive is full. The old version is as it was.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder can't be changed. The old version is as it was.</exception>
    public static void Apply(string application, TimeSpan? busyFileWait = null)
    {
        var wait = busyFileWait ?? BusyFileWait;
        var source = UnpackedFolder(application);
        var ready = Work(application, "ready");
        var old = Work(application, "old");
        DeleteFolder(ready);
        DeleteFolder(old);

        var all = JsonSerializer.Deserialize<List<NewFile>>(File.ReadAllText(Work(application, ListFile)))!
            .Where(f => IsReplaceable(application, f.Path)).ToList();
        // Compared again, because somebody may have changed a file since the update was prepared.
        var changed = all.Where(f => !File.Exists(Path.Combine(application, f.Path)) || Hash(Path.Combine(application, f.Path)) != f.Sha256).ToList();
        foreach (var file in changed)
        {
            // Copied, not moved: the ClipForge that's doing this runs from the unpacked folder and has its files open.
            var copy = Path.Combine(ready, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(Path.Combine(source, file.Path), copy);
            if (Hash(copy) != file.Sha256)
                throw new IOException($"{file.Path} in the update is damaged.");
        }
        var files = changed.Select(f => f.Path).ToList();

        var added = files.Where(f => !File.Exists(Path.Combine(application, f))).ToList();

        var undo = new Stack<(string From, string To)>();
        void Move(string from, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            MoveWhenFree(from, to, wait);
            undo.Push((from, to));
        }
        try
        {
            var isNew = all.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var leftovers = OwnFolders.Select(f => Path.Combine(application, f)).Where(Directory.Exists)
                .SelectMany(f => Directory.EnumerateFiles(f, "*", SearchOption.AllDirectories))
                .Select(f => Path.GetRelativePath(application, f)).Where(f => !isNew.Contains(f)).ToList();
            foreach (var file in files.Where(f => File.Exists(Path.Combine(application, f))).Concat(leftovers))
                Move(Path.Combine(application, file), Path.Combine(old, file));
            foreach (var file in files)
                Move(Path.Combine(ready, file), Path.Combine(application, file));
            if (added.Count > 0 && IsInstalled(application))
                File.AppendAllLines(Path.Combine(application, AddedFile), added);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            while (undo.TryPop(out var move))
            {
                try
                {
                    MoveWhenFree(move.To, move.From, wait);
                }
                catch (Exception stuck) when (stuck is IOException or UnauthorizedAccessException)
                {
                    // One file that can't go back mustn't keep the rest from going back. It's still in the work folder.
                }
            }
            throw;
        }
    }

    /// <summary>
    /// Leaves out the user's data, the file that makes a folder portable, which a folder without one must not get, and in an
    /// installed copy the README for people who unzip ClipForge.
    /// </summary>
    private static bool IsReplaceable(string application, string file) =>
        !file.Equals("portable.txt", StringComparison.OrdinalIgnoreCase)
        && !file.StartsWith("data" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        && !file.StartsWith(WorkFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        && !(file.Equals("README.txt", StringComparison.OrdinalIgnoreCase) && IsInstalled(application));

    private static bool IsInstalled(string application) => File.Exists(Path.Combine(application, "unins000.exe"));

    private static void MoveWhenFree(string from, string to, TimeSpan wait)
    {
        var giveUp = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                File.Move(from, to);
                return;
            }
            // Windows reports a running program as access denied, and a file another program holds as in use.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && DateTime.UtcNow < giveUp)
            {
                Thread.Sleep(200);
            }
        }
    }

    /// <summary>Deletes the work folder. Throws if a file in it is still in use; the next try gets the rest.</summary>
    public static void CleanUp(string application)
    {
        if (!Directory.Exists(Path.Combine(application, WorkFolder)))
            return;
        // First, so whatever is left after a failure isn't taken for a finished unpack.
        File.Delete(Work(application, CompleteMarker));
        DeleteFolder(Path.Combine(application, WorkFolder));
    }

    private static void DeleteFolder(string folder)
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }
}
