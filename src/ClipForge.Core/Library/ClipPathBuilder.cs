using System.Globalization;
using System.Text;

namespace ClipForge.Core.Library;

/// <summary>
/// Decides where a clip file lives: "&lt;root&gt;\&lt;Game&gt;\&lt;yyyy-MM-dd&gt;\&lt;Game&gt; 2026-12-10 21-04-33.mp4".
/// </summary>
/// <remarks>
/// SECURITY: game names come from window titles and executable metadata, i.e.
/// from other programs. Everything that becomes a path segment is sanitised,
/// and the final path is verified to stay under the library root, so a
/// malicious title like "..\..\Windows" can't place files elsewhere.
/// </remarks>
public static class ClipPathBuilder
{
    public const string UnknownGame = "Desktop";
    private const int MaxSegmentLength = 80;
    private static readonly string[] ReservedNames =
        ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
         "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    public static string SanitizeSegment(string? raw, string fallback = UnknownGame)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(raw.Length);
        foreach (var c in raw.Trim())
            builder.Append(invalid.Contains(c) || char.IsControl(c) ? '_' : c);

        // Windows silently strips trailing dots/spaces, and "." / ".." are
        // traversal; both are rejected by trimming here.
        var cleaned = builder.ToString().Trim().TrimEnd('.', ' ');
        if (cleaned.Length > MaxSegmentLength)
            cleaned = cleaned[..MaxSegmentLength].TrimEnd('.', ' ');
        if (cleaned.Length == 0 || cleaned.All(c => c == '.' || c == '_'))
            return fallback;
        if (ReservedNames.Contains(cleaned.Split('.')[0], StringComparer.OrdinalIgnoreCase))
            cleaned = "_" + cleaned;
        return cleaned;
    }

    /// <summary>Builds the folder for a clip from the user's pattern ({game}, {date}).</summary>
    public static string BuildDirectory(string libraryRoot, string folderPattern, string? game, DateTime localTime)
    {
        var safeGame = SanitizeSegment(game);
        var date = localTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var segments = folderPattern
            .Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Select(segment => SanitizeSegment(segment.Replace("{game}", safeGame).Replace("{date}", date), "Clips"));
        var directory = Path.Combine([libraryRoot, .. segments]);
        EnsureUnderRoot(libraryRoot, directory);
        return directory;
    }

    public static string BuildFileName(string? game, DateTime localTime, string extension, string? suffix = null)
    {
        var name = $"{SanitizeSegment(game)} {localTime.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture)}";
        if (!string.IsNullOrEmpty(suffix))
            name += " " + SanitizeSegment(suffix, "");
        return name + NormalizeExtension(extension);
    }

    /// <summary>Whether a name has the date and time that <see cref="BuildFileName"/> puts in.</summary>
    public static bool HasTimestamp(string fileName) =>
        System.Text.RegularExpressions.Regex.IsMatch(fileName, @" \d{4}-\d{2}-\d{2} \d{2}-\d{2}-\d{2}\b");

    /// <summary>
    /// Appends " (2)", " (3)" … until the path is free. Never overwrites: losing
    /// an existing clip to a name collision is exactly what must not happen.
    /// </summary>
    public static string MakeUnique(string path, Func<string, bool>? exists = null)
    {
        exists ??= p => File.Exists(p) || Directory.Exists(p);
        if (!exists(path))
            return path;
        var directory = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var index = 2; index < 10_000; index++)
        {
            var candidate = Path.Combine(directory, $"{stem} ({index}){extension}");
            if (!exists(candidate))
                return candidate;
        }
        return Path.Combine(directory, $"{stem} {Guid.NewGuid():N}{extension}");
    }

    /// <summary>True if <paramref name="path"/> resolves inside <paramref name="root"/>.</summary>
    public static bool IsUnderRoot(string root, string path)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    public static void EnsureUnderRoot(string root, string path)
    {
        if (!IsUnderRoot(root, path))
            throw new InvalidOperationException($"Refusing to use a path outside the library: {path}");
    }

    private static string NormalizeExtension(string extension) =>
        extension.StartsWith('.') ? extension : "." + extension;
}
