namespace ClipForge.Core.Library;

public enum ClipKind { Clip, Screenshot, Recording, Export }

/// <summary>
/// Lifecycle of a library entry. Only <see cref="Ready"/> files are shown as
/// normal clips; the others drive progress UI and crash recovery.
/// </summary>
public enum ClipStatus
{
    /// <summary>Engine dump received; trim/move/probe in progress.</summary>
    Processing,
    Ready,
    /// <summary>File was moved/deleted outside ClipForge; offer relink/remove.</summary>
    Missing,
    /// <summary>Recovered after a crash; validated but kept distinguishable.</summary>
    Recovered,
    Failed,
}

/// <summary>
/// Whose file this is. Automatic cleanup deletes for good, so it only takes
/// files known to be ClipForge's own or ones the user handed over.
/// </summary>
public enum ClipOrigin
{
    /// <summary>
    /// Found by a scan, or added before ClipForge kept track. It may be the
    /// user's own video, so cleanup leaves it alone and it doesn't count
    /// toward the library size limit.
    /// </summary>
    Unknown,
    ClipForge,
    /// <summary>Was <see cref="Unknown"/> until the user chose "Let cleanup remove this".</summary>
    Released,
}

/// <summary>Immutable library row. Mutations go through the repository and return a new record.</summary>
public sealed record ClipRecord
{
    public required string Id { get; init; }
    public required string FilePath { get; init; }
    public ClipKind Kind { get; init; } = ClipKind.Clip;
    public ClipStatus Status { get; init; } = ClipStatus.Ready;
    public string Title { get; init; } = "";
    public string Game { get; init; } = "";
    public DateTime CreatedUtc { get; init; }
    public double DurationSeconds { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double Fps { get; init; }
    public long SizeBytes { get; init; }
    public string VideoCodec { get; init; } = "";
    public int AudioTracks { get; init; }
    public bool IsFavorite { get; init; }
    /// <summary>Protected clips are never removed by automatic cleanup.</summary>
    public bool IsProtected { get; init; }
    public ClipOrigin Origin { get; init; }
    public string Notes { get; init; } = "";
    public string ThumbnailPath { get; init; } = "";
    /// <summary>Untrimmed engine dump kept for "extend"; empty once expired.</summary>
    public string SourceDumpPath { get; init; } = "";
    /// <summary>Seconds of the dump that precede this clip (for extension math).</summary>
    public double DumpDurationSeconds { get; init; }
    /// <summary>For exports/extensions: the clip they were made from.</summary>
    public string ParentId { get; init; } = "";
    public string SessionId { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = [];
}

public enum ClipSort { Newest, Oldest, Game, Longest, Shortest, Largest, Favorites }

/// <summary>Library query. All filters are optional and combine with AND.</summary>
public sealed record ClipQuery
{
    public string Search { get; init; } = "";
    public string? Game { get; init; }
    public string? Tag { get; init; }
    public bool FavoritesOnly { get; init; }
    public DateTime? FromUtc { get; init; }
    public DateTime? ToUtc { get; init; }
    public double? MinDurationSeconds { get; init; }
    public double? MaxDurationSeconds { get; init; }
    public int? MinHeight { get; init; }
    public IReadOnlyList<ClipKind> Kinds { get; init; } = [ClipKind.Clip, ClipKind.Export, ClipKind.Recording];
    /// <summary>Also match what was said (local transcripts), not just titles, notes and tags.</summary>
    public bool SearchTranscripts { get; init; } = true;
    public ClipSort Sort { get; init; } = ClipSort.Newest;
    public int Limit { get; init; } = 500;
}
