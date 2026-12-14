using ClipForge.Core.Library;

namespace ClipForge.Data;

/// <summary>
/// Full-session recordings and their bookmarks. A session row is written
/// BEFORE recording starts (status "recording"), so if the app or PC crashes
/// mid-session the bookmarks and the partial MKV are still associated and the
/// startup recovery scan can offer them back.
/// </summary>
public sealed class SessionRepository(Database database) : ISessionIndex
{
    internal const string Columns = "id, file_path, game, started_utc, ended_utc, status";

    public void Start(SessionRecord session)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO sessions (id, file_path, game, started_utc, ended_utc, status)
            VALUES ($id, $path, $game, $start, NULL, $status)
            """;
        command.Parameters.AddWithValue("$id", session.Id);
        command.Parameters.AddWithValue("$path", session.FilePath);
        command.Parameters.AddWithValue("$game", session.Game);
        command.Parameters.AddWithValue("$start", ClipRepository.FormatDate(session.StartedUtc));
        command.Parameters.AddWithValue("$status", session.Status.ToString());
        command.ExecuteNonQuery();
    }

    public void Finish(string sessionId, DateTime endedUtc, SessionStatus status)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sessions SET ended_utc = $end, status = $status WHERE id = $id";
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$end", ClipRepository.FormatDate(endedUtc));
        command.Parameters.AddWithValue("$status", status.ToString());
        command.ExecuteNonQuery();
    }

    public void AddBookmark(BookmarkRecord bookmark)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO bookmarks (id, session_id, offset_s, wall_utc, label, note)
            VALUES ($id, $session, $offset, $wall, $label, $note)
            """;
        command.Parameters.AddWithValue("$id", bookmark.Id);
        command.Parameters.AddWithValue("$session", bookmark.SessionId);
        command.Parameters.AddWithValue("$offset", bookmark.OffsetSeconds);
        command.Parameters.AddWithValue("$wall", ClipRepository.FormatDate(bookmark.WallClockUtc));
        command.Parameters.AddWithValue("$label", bookmark.Label);
        command.Parameters.AddWithValue("$note", bookmark.Note);
        command.ExecuteNonQuery();
    }

    public void UpdateBookmark(string bookmarkId, string label, string note)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE bookmarks SET label = $label, note = $note WHERE id = $id";
        command.Parameters.AddWithValue("$id", bookmarkId);
        command.Parameters.AddWithValue("$label", label);
        command.Parameters.AddWithValue("$note", note);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<SessionRecord> List(int limit = 200)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM sessions ORDER BY started_utc DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", limit);
        return ReadAll(command);
    }

    internal static IReadOnlyList<SessionRecord> ReadAll(Microsoft.Data.Sqlite.SqliteCommand command)
    {
        var list = new List<SessionRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new SessionRecord(
                reader.GetString(0), reader.GetString(1), reader.GetString(2),
                ClipRepository.ParseDate(reader.GetString(3)),
                reader.IsDBNull(4) ? null : ClipRepository.ParseDate(reader.GetString(4)),
                Enum.TryParse<SessionStatus>(reader.GetString(5), out var status) ? status : SessionStatus.Interrupted));
        }
        return list;
    }

    /// <summary>How many bookmarks each session has. Sessions without any are left out.</summary>
    public IReadOnlyDictionary<string, int> BookmarkCounts()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT session_id, COUNT(*) FROM bookmarks GROUP BY session_id";
        var counts = new Dictionary<string, int>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            counts[reader.GetString(0)] = reader.GetInt32(1);
        return counts;
    }

    public IReadOnlyList<BookmarkRecord> Bookmarks(string sessionId)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, session_id, offset_s, wall_utc, label, note FROM bookmarks WHERE session_id = $id ORDER BY offset_s";
        command.Parameters.AddWithValue("$id", sessionId);
        var list = new List<BookmarkRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new BookmarkRecord(reader.GetString(0), reader.GetString(1), reader.GetDouble(2),
                ClipRepository.ParseDate(reader.GetString(3)), reader.GetString(4), reader.GetString(5)));
        }
        return list;
    }

    /// <summary>
    /// Removes a session row and its bookmarks (the foreign key cascades; the
    /// connection turns foreign keys on). The recording file is the caller's
    /// business: this never touches the disk.
    /// </summary>
    public void Delete(string sessionId)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM sessions WHERE id = $id";
        command.Parameters.AddWithValue("$id", sessionId);
        command.ExecuteNonQuery();
    }

    /// <summary>Sessions left in "Recording" state: the app died while recording.</summary>
    public IReadOnlyList<SessionRecord> Unfinished() =>
        List(10_000).Where(s => s.Status == SessionStatus.Recording).ToList();
}
