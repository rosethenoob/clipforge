namespace ClipForge.Core.Library;

/// <summary>
/// What the Library needs from its database. Implemented by
/// ClipForge.Data.ClipRepository; an interface so Core stays free of SQLite.
/// </summary>
/// <remarks>
/// Changing one thing about a clip goes through a method that writes only that
/// (<see cref="SetMarks"/>, <see cref="SetStatus"/>, <see cref="MoveFile"/>).
/// Reading a row, changing it and calling <see cref="Upsert"/> would undo
/// whatever another thread wrote in between.
/// </remarks>
public interface IClipIndex
{
    void Upsert(ClipRecord clip);
    ClipRecord? Get(string id);
    ClipRecord? GetByPath(string filePath);
    IReadOnlyList<ClipRecord> All();
    void Delete(string id);

    void SetStatus(string id, ClipStatus status);
    void SetMarks(string id, ClipMarks marks);

    /// <summary>
    /// Points a clip at its file's new path, and its session too when it's a
    /// recording. All or nothing, so the two can't end up disagreeing.
    /// </summary>
    void MoveFile(ClipRecord clip, string newPath, string newTitle);

    /// <summary>Removes a session recording: its Library entry, its session and the session's bookmarks, all or nothing.</summary>
    void DeleteRecording(string filePath, string sessionId);

    /// <summary>
    /// Keeps a file out of the Library after the user removed it, so a rescan doesn't bring it back. Adding the file
    /// again with <see cref="Upsert"/> lifts this.
    /// </summary>
    void Exclude(string filePath);

    /// <summary>Full paths kept out by <see cref="Exclude"/>, compared without case like Windows does.</summary>
    IReadOnlySet<string> ExcludedPaths();

    SessionRecord? GetSessionByPath(string filePath);
    IReadOnlyList<SessionRecord> SessionsWithBookmarks();

    void LogActivity(string kind, string message);
}

/// <summary>The things a user sets on a clip. Null leaves that one as it is.</summary>
public sealed record ClipMarks
{
    public bool? IsFavorite { get; init; }
    public bool? IsProtected { get; init; }
    public string? Notes { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
    public ClipOrigin? Origin { get; init; }
}
