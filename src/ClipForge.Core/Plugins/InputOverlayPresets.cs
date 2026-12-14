using System.Buffers.Binary;

namespace ClipForge.Core.Plugins;

public sealed record OverlayImage(string FileName, string Path, int Width, int Height)
{
    public string Name => System.IO.Path.GetFileNameWithoutExtension(FileName);
}

/// <summary>A layout plus the images that fit it.</summary>
/// <param name="Id">"bundled/wasd/wasd-full.json" or "mine/...". Stored in the settings.</param>
/// <param name="Images">Best match first; never empty.</param>
public sealed record InputOverlayPreset(string Id, string Name, bool IsMine, string LayoutPath, InputOverlayLayout Layout, IReadOnlyList<OverlayImage> Images)
{
    /// <summary>The image with this file name, or the best match if it's missing (renamed, or never chosen).</summary>
    public OverlayImage ImageFor(string fileName) =>
        Images.FirstOrDefault(i => string.Equals(i.FileName, fileName, StringComparison.OrdinalIgnoreCase)) ?? Images[0];
}

/// <summary>
/// Finds Input Overlay presets: the ones that ship with ClipForge and the ones the user added.
/// </summary>
/// <remarks>
/// SAFETY: settings only hold a preset id and an image file name, and both are
/// looked up in this list. A hand-edited settings file therefore can't make the
/// app or the engine open a file outside the two preset folders.
/// </remarks>
public sealed class InputOverlayPresets(string bundledDirectory, string userDirectory)
{
    private const string BundledPrefix = "bundled/";
    private const string UserPrefix = "mine/";
    private const long MaxLayoutBytes = 4 * 1024 * 1024;
    private const int MinimumSharedPrefix = 3;

    public string UserDirectory { get; } = userDirectory;
    public IReadOnlyList<InputOverlayPreset> All { get; private set; } = [];

    public InputOverlayPreset? Find(string id) => All.FirstOrDefault(p => p.Id == id);

    /// <summary>Reads both folders again. Files that aren't usable presets are skipped.</summary>
    public void Refresh()
    {
        var found = Scan(bundledDirectory, BundledPrefix).Concat(Scan(UserDirectory, UserPrefix)).ToList();
        // Several presets come as the same file name in different folders ("overlay.json"); the folder then tells them apart.
        All = found
            .GroupBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .SelectMany(group => group.Count() == 1 ? group : group.Select(p => p with { Name = $"{p.Name} ({FolderName(p)})" }))
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>Copies a layout and its image into the user's preset folder and returns the new preset.</summary>
    /// <exception cref="FormatException">The files don't make a usable preset. The message can be shown.</exception>
    public InputOverlayPreset Add(string layoutPath, string imagePath)
    {
        var layout = ReadLayout(layoutPath);
        if (ReadPngSize(imagePath) is not var (width, height))
            throw new FormatException("The image has to be a PNG file.");
        var required = layout.RequiredImageSize;
        if (width < required.Width || height < required.Height)
            throw new FormatException($"This image is too small for the layout. It needs at least {required.Width} × {required.Height} pixels, and this one is {width} × {height}.");

        var name = Path.GetFileNameWithoutExtension(layoutPath);
        var folder = Path.Combine(UserDirectory, name);
        for (var i = 2; Directory.Exists(folder); i++)
            folder = Path.Combine(UserDirectory, $"{name} {i}");
        Directory.CreateDirectory(folder);
        var layoutCopy = Path.Combine(folder, name + ".json");
        File.Copy(layoutPath, layoutCopy);
        // Same name as the layout, so the pair is found again whatever the image was called.
        File.Copy(imagePath, Path.Combine(folder, name + ".png"));
        Refresh();
        return Find(IdOf(UserDirectory, UserPrefix, layoutCopy)) ?? throw new FormatException("The preset couldn't be read after copying it.");
    }

    private static IEnumerable<InputOverlayPreset> Scan(string directory, string prefix)
    {
        if (!Directory.Exists(directory))
            yield break;
        foreach (var folder in Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories).Prepend(directory))
        {
            var layouts = Directory.GetFiles(folder, "*.json");
            if (layouts.Length == 0)
                continue;
            var images = Directory.GetFiles(folder, "*.png")
                .Where(path => !Path.GetFileNameWithoutExtension(path).EndsWith("preview", StringComparison.OrdinalIgnoreCase))
                .Select(path => ReadPngSize(path) is var (width, height) ? new OverlayImage(Path.GetFileName(path), path, width, height) : null)
                .OfType<OverlayImage>()
                .ToList();
            foreach (var path in layouts)
            {
                if (TryReadPreset(path, IdOf(directory, prefix, path), prefix == UserPrefix, images) is { } preset)
                    yield return preset;
            }
        }
    }

    private static InputOverlayPreset? TryReadPreset(string path, string id, bool isMine, List<OverlayImage> images)
    {
        try
        {
            var layout = ReadLayout(path);
            var matches = MatchImages(Path.GetFileNameWithoutExtension(path), layout, images);
            return matches.Count == 0 ? null : new InputOverlayPreset(id, DisplayName(path), isMine, path, layout, matches);
        }
        catch (FormatException)
        {
            return null; // some other JSON file
        }
    }

    private static InputOverlayLayout ReadLayout(string path)
    {
        try
        {
            if (new FileInfo(path).Length > MaxLayoutBytes)
                throw new FormatException("This file is too large to be a layout.");
            return InputOverlayLayout.Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new FormatException("The layout file couldn't be read.", ex);
        }
    }

    /// <summary>
    /// Layout files don't say which image they belong to, so this goes by size
    /// and name: the image has to contain every element, and when some images
    /// are named like the layout, only those count. The rest of a folder is
    /// usually for its other layouts.
    /// </summary>
    private static List<OverlayImage> MatchImages(string layoutName, InputOverlayLayout layout, IEnumerable<OverlayImage> images)
    {
        var (width, height) = layout.RequiredImageSize;
        var candidates = images
            .Where(i => i.Width >= width && i.Height >= height)
            .Select(i => (Image: i, Name: Path.GetFileNameWithoutExtension(i.FileName)))
            .Select(i => (i.Image, i.Name, Prefix: SharedPrefix(layoutName, i.Name), Words: Words(layoutName).Intersect(Words(i.Name)).Count()))
            .ToList();
        if (candidates.Any(c => c.Prefix >= MinimumSharedPrefix))
            candidates.RemoveAll(c => c.Prefix < MinimumSharedPrefix);
        return candidates
            .OrderByDescending(c => c.Prefix + c.Words * MinimumSharedPrefix)
            .ThenBy(c => c.Name.Length)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => c.Image)
            .ToList();
    }

    private static int SharedPrefix(string a, string b)
    {
        var first = string.Concat(a.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        var second = string.Concat(b.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        return first.Zip(second).TakeWhile(pair => pair.First == pair.Second).Count();
    }

    private static IEnumerable<string> Words(string name) =>
        name.ToLowerInvariant().Split(['-', '_', ' ', '.'], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>"wasd/wasd-full.json" → "Wasd full"; "nes-pixel/overlay-analog.json" → "Nes pixel analog".</summary>
    private static string DisplayName(string path)
    {
        var words = Words(Path.GetFileNameWithoutExtension(path)).ToList();
        if (words.Count > 0 && words[0] == "overlay")
            words = [.. Words(Path.GetFileName(Path.GetDirectoryName(path)) ?? ""), .. words.Skip(1)];
        var name = string.Join(' ', words.Select(w => Acronyms.GetValueOrDefault(w, w)));
        return name.Length == 0 ? "Preset" : char.ToUpperInvariant(name[0]) + name[1..];
    }

    private static readonly Dictionary<string, string> Acronyms = new()
    {
        ["wasd"] = "WASD", ["zqsd"] = "ZQSD", ["qwerty"] = "QWERTY", ["qwertz"] = "QWERTZ", ["tfgh"] = "TFGH", ["yghj"] = "YGHJ",
        ["xbox"] = "Xbox", ["nes"] = "NES", ["snes"] = "SNES", ["ds3"] = "DS3", ["dualsense"] = "DualSense", ["gid"] = "GID", ["kba"] = "KBA",
        ["fat9l"] = "FAT9L", ["kb"] = "keyboard", ["in10"] = "IN10", ["sc6"] = "SC6", ["g502x"] = "G502 X", ["g602"] = "G602", ["f710"] = "F710", ["n64"] = "N64",
    };

    private static string FolderName(InputOverlayPreset preset) => Path.GetFileName(Path.GetDirectoryName(preset.LayoutPath)) ?? "";

    private static string IdOf(string root, string prefix, string path) => prefix + Path.GetRelativePath(root, path).Replace('\\', '/');

    /// <summary>Width and height from the PNG header, without decoding the picture. Null if it isn't a PNG.</summary>
    private static (int Width, int Height)? ReadPngSize(string path)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Span<byte> header = stackalloc byte[24];
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length || !header.StartsWith(signature))
                return null;
            return (BinaryPrimitives.ReadInt32BigEndian(header[16..]), BinaryPrimitives.ReadInt32BigEndian(header[20..]));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
