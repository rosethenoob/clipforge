using System.Text.Json;
using System.Text.Json.Serialization;
using ClipForge.Core.Media;

namespace ClipForge.Core.Editing;

/// <summary>An edit: the media it uses, the timeline, and how to export it. Saved as JSON.</summary>
public sealed record EditProject
{
    // 2: transitions, audio lanes, overlays, reverse/hold/animated motion. A v1
    // file is a valid v2 file with none of those, so loading needs no migration.
    // 3: color, text, captions. 4: keyframes; a clip's schema-3 start/end
    // framing (MotionEnd) is converted to keyframes on load.
    // 5: blurs, sound rows with fades, and an "Original" export quality. Before 5,
    // High on an unchanged export meant a plain copy; loading turns that into Original.
    public const int CurrentSchemaVersion = 5;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public required string Id { get; init; }
    public string Name { get; init; } = "Untitled edit";
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public DateTime ModifiedUtc { get; init; } = DateTime.UtcNow;
    /// <summary>Library clip this edit started from, for the export's "parent" link.</summary>
    public string? SourceClipId { get; init; }
    public IReadOnlyList<MediaRef> Media { get; init; } = [];
    public Timeline Timeline { get; init; } = new();
    public ExportSettings Export { get; init; } = new();

    /// <summary>
    /// A clip that was only opened in the Editor: nothing has been changed yet,
    /// so the edit isn't a reason to keep that clip from automatic cleanup.
    /// </summary>
    /// <remarks>
    /// Stored as the exception, so an edit saved before this existed, or by an
    /// older ClipForge that drops it, counts as changed and its clips are kept.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsUntouched { get; init; }

    public bool Uses(string path) => Media.Any(m => SamePath(m.Path, path));

    /// <summary>The same edit after one of its files was renamed.</summary>
    public EditProject WithMovedFile(string from, string to) =>
        Uses(from) ? this with { Media = Media.Select(m => SamePath(m.Path, from) ? m with { Path = to } : m).ToList() } : this;

    private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public IReadOnlyDictionary<string, MediaRef> MediaById => Media.ToDictionary(m => m.Id);

    /// <summary>Builds a media entry from a probe result.</summary>
    public static MediaRef MediaFromProbe(string path, MediaInfo info, string? name = null)
    {
        var extension = System.IO.Path.GetExtension(path).ToLowerInvariant();
        var kind = extension switch
        {
            ".gif" => MediaKind.Gif,
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" => MediaKind.Image,
            ".mp3" or ".wav" or ".m4a" or ".aac" or ".ogg" or ".flac" or ".wma" => MediaKind.Audio,
            _ => MediaKind.Video,
        };
        return new MediaRef
        {
            Id = TimelineEdits.NewId(),
            Path = path,
            Kind = kind,
            Name = name ?? System.IO.Path.GetFileNameWithoutExtension(path),
            Duration = kind == MediaKind.Image ? 0 : Ticks.FromSeconds(info.DurationSeconds),
            Width = info.Width,
            Height = info.Height,
            Fps = info.Fps,
            AudioTracks = info.AudioStreamCount,
            VideoCodec = info.VideoCodec,
            TrackTitles = info.AudioTitles,
        };
    }
}

/// <summary>
/// Saves and loads projects in one folder. Writes go to a temp file and are
/// renamed into place, so a crash mid-save leaves the previous version intact.
/// </summary>
public sealed class EditProjectStore(string directory)
{
    public const string Extension = ".cfedit";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string Directory { get; } = directory;

    public string PathFor(string projectId) => System.IO.Path.Combine(Directory, projectId + Extension);

    // What All read last time, per file. Cleanup asks again before each deletion, and the files rarely change.
    private readonly Dictionary<string, (DateTime Written, long Length, EditProject? Project)> _read = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _readLock = new();

    public void Save(EditProject project)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var path = PathFor(project.Id);
        var temp = path + ".tmp";
        File.WriteAllText(temp, Serialize(project));
        File.Move(temp, path, overwrite: true);
        lock (_readLock)
            _read.Remove(path); // date and length alone could miss a change made within the clock's precision
    }

    /// <summary>Saves a change the user didn't make themselves, without moving the edit to the top of the recent list.</summary>
    public void SaveInPlace(EditProject project)
    {
        var path = PathFor(project.Id);
        var written = File.GetLastWriteTimeUtc(path);
        Save(project);
        File.SetLastWriteTimeUtc(path, written);
    }

    /// <summary>
    /// Every saved edit. One that isn't a valid edit is skipped, because it
    /// can't be opened either.
    /// </summary>
    /// <exception cref="IOException">
    /// An edit couldn't be read right now. That isn't hidden: callers decide from this which files are still needed.
    /// </exception>
    public IReadOnlyList<EditProject> All()
    {
        if (!System.IO.Directory.Exists(Directory))
            return [];
        var projects = new List<EditProject>();
        lock (_readLock)
        {
            foreach (var file in new DirectoryInfo(Directory).GetFiles("*" + Extension))
            {
                if (!_read.TryGetValue(file.FullName, out var known) || known.Written != file.LastWriteTimeUtc || known.Length != file.Length)
                {
                    known = (file.LastWriteTimeUtc, file.Length, Parse(File.ReadAllText(file.FullName)));
                    _read[file.FullName] = known;
                }
                if (known.Project is { } project)
                    projects.Add(project);
            }
        }
        return projects;

        static EditProject? Parse(string json)
        {
            try
            {
                return Deserialize(json);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                return null;
            }
        }
    }

    /// <summary>Loads a project, or null if the file is missing or unreadable (a bad file never crashes the editor).</summary>
    public EditProject? Load(string projectId) => LoadFile(PathFor(projectId));

    public static EditProject? LoadFile(string path)
    {
        try
        {
            return File.Exists(path) ? Deserialize(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Most recently changed projects first.</summary>
    public IReadOnlyList<EditProject> Recent(int limit = 8)
    {
        if (!System.IO.Directory.Exists(Directory))
            return [];
        return new DirectoryInfo(Directory).GetFiles("*" + Extension)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Take(limit)
            .Select(f => LoadFile(f.FullName))
            .OfType<EditProject>()
            .ToList();
    }

    public void Delete(string projectId)
    {
        var path = PathFor(projectId);
        if (File.Exists(path))
            File.Delete(path);
    }

    public static string Serialize(EditProject project) => JsonSerializer.Serialize(project, Json);

    public static EditProject? Deserialize(string json) =>
        JsonSerializer.Deserialize<EditProject>(json, Json) is { } project
            ? Upgrade(project) with { SchemaVersion = EditProject.CurrentSchemaVersion }
            : null;

    /// <summary>Brings an older project's data to the current model (idempotent, so it's safe on new files too).</summary>
    private static EditProject Upgrade(EditProject project)
    {
        if (project.SchemaVersion < 5 && project.Export is { PresetId: ExportPresets.MatchId, Quality: ExportQuality.High, Codec: VideoCodec.H264, Encoder: EncoderChoice.Auto })
            project = project with { Export = project.Export with { Quality = ExportQuality.Original } };
        return project.Timeline.Clips.Any(c => c.MotionEnd is not null)
            ? project with { Timeline = project.Timeline with { Clips = project.Timeline.Clips.Select(c => c.WithLegacyMotionAsKeyframes()).ToList() } }
            : project;
    }
}
