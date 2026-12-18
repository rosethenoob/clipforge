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

    /// <summary>The names clips and screenshots have always had: "Game 2026-12-10 21-04-33".</summary>
    public const string DefaultFileNamePattern = "{game} {date} {time}";

    /// <summary>Clips made from a session's bookmarks: "Game 2026-12-10 21-04-33 bookmark" (or "highlight").</summary>
    public const string DefaultBookmarkNamePattern = "{game} {date} {time} {kind}";

    private static readonly string[] FileNameTokens = ["{game}", "{date}", "{time}", "{length}", "{kind}"];

    /// <summary>
    /// Names a file from the user's pattern. {length} is the length in whole seconds ("30s"), or nothing when it isn't
    /// known (screenshots). {kind} is <paramref name="kind"/> ("bookmark", "highlight"), or nothing. Without a usable
    /// pattern the usual names are used, with the kind at the end.
    /// </summary>
    public static string BuildFileName(string? game, DateTime localTime, string extension, string? kind = null,
        string? pattern = null, double? lengthSeconds = null)
    {
        if (string.IsNullOrWhiteSpace(pattern) || CheckFileNamePattern(pattern) is not null)
            pattern = string.IsNullOrEmpty(kind) ? DefaultFileNamePattern : DefaultBookmarkNamePattern;
        var filled = pattern
            .Replace("{game}", SanitizeSegment(game))
            .Replace("{date}", localTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .Replace("{time}", localTime.ToString("HH-mm-ss", CultureInfo.InvariantCulture))
            .Replace("{length}", lengthSeconds is { } seconds ? $"{Math.Round(seconds).ToString(CultureInfo.InvariantCulture)}s" : "")
            .Replace("{kind}", SanitizeSegment(kind, ""));
        // A token left empty must not leave double spaces or a dangling separator behind.
        filled = System.Text.RegularExpressions.Regex.Replace(filled, @"\s{2,}", " ").Trim(' ', '-', '_');
        // The parts are clean already; only the user's own text between tokens needs it. Not SanitizeSegment: its
        // 80-character cap would cut the time off a long game name.
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(filled.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        if (name.Length == 0) // "{length}" alone, for a screenshot
            return BuildFileName(game, localTime, extension, kind);
        if (ReservedNames.Contains(name.Split('.')[0], StringComparer.OrdinalIgnoreCase))
            name = "_" + name;
        return name + NormalizeExtension(extension);
    }
    /// <summary>Why a file name pattern can't be used, or null if it's fine.</summary>
    public static string? CheckFileNamePattern(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return "Type a name pattern, for example {game} {date} {time}.";
        var unknown = System.Text.RegularExpressions.Regex.Matches(pattern, @"\{[^}]*\}")
            .Select(m => m.Value)
            .FirstOrDefault(token => !FileNameTokens.Contains(token, StringComparer.Ordinal));
        if (unknown is not null)
            return $"ClipForge doesn't know {unknown}. Use {{game}}, {{date}}, {{time}}, {{length}} or {{kind}}.";
        if (pattern.IndexOfAny(['\\', '/']) >= 0)
            return "A name can't have \\ or /. The folder layout sets the folders.";
        return null;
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
