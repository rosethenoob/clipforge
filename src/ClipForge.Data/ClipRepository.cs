using System.Globalization;
using System.Text;
using ClipForge.Core.Library;
using Microsoft.Data.Sqlite;

namespace ClipForge.Data;

/// <summary>
/// CRUD + search over the clip index. All methods are synchronous and cheap;
/// callers on the UI thread should still wrap them in Task.Run for large
/// libraries. Each call uses its own pooled connection, so the repository is
/// safe to share between threads.
/// </summary>
public sealed class ClipRepository(Database database) : ClipForge.Core.Library.IClipIndex
{
    private const string Columns =
        "id, file_path, kind, status, title, game, created_utc, duration_s, width, height, fps, size_bytes, " +
        "video_codec, audio_tracks, is_favorite, is_protected, notes, thumbnail_path, source_dump_path, " +
        "dump_duration_s, parent_id, session_id, origin";

    public void Upsert(ClipRecord clip)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"""
                INSERT INTO clips ({Columns}) VALUES
                ($id, $path, $kind, $status, $title, $game, $created, $duration, $width, $height, $fps, $size,
                 $codec, $tracks, $fav, $prot, $notes, $thumb, $dump, $dumpDur, $parent, $session, $origin)
                ON CONFLICT(id) DO UPDATE SET
                  file_path = excluded.file_path, kind = excluded.kind, status = excluded.status,
                  title = excluded.title, game = excluded.game, created_utc = excluded.created_utc,
                  duration_s = excluded.duration_s, width = excluded.width, height = excluded.height,
                  fps = excluded.fps, size_bytes = excluded.size_bytes, video_codec = excluded.video_codec,
                  audio_tracks = excluded.audio_tracks, is_favorite = excluded.is_favorite,
                  is_protected = excluded.is_protected, notes = excluded.notes,
                  thumbnail_path = excluded.thumbnail_path, source_dump_path = excluded.source_dump_path,
                  dump_duration_s = excluded.dump_duration_s, parent_id = excluded.parent_id,
                  session_id = excluded.session_id, origin = excluded.origin;
                """;
            Bind(command, clip);
            command.ExecuteNonQuery();
        }
        ReplaceTags(connection, transaction, clip.Id, clip.Tags);
        using (var include = connection.CreateCommand())
        {
            // Listed again, so it's no longer one the user removed.
            include.Transaction = transaction;
            include.CommandText = "DELETE FROM removed_files WHERE file_path = $path";
            include.Parameters.AddWithValue("$path", Path.GetFullPath(clip.FilePath));
            include.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void Exclude(string filePath)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO removed_files (file_path, removed_utc) VALUES ($path, $now)";
        command.Parameters.AddWithValue("$path", Path.GetFullPath(filePath));
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    public IReadOnlySet<string> ExcludedPaths()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT file_path FROM removed_files";
        using var reader = command.ExecuteReader();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
            paths.Add(reader.GetString(0));
        return paths;
    }

    public ClipRecord? Get(string id)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM clips WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        var clip = ReadAll(command).FirstOrDefault();
        return clip is null ? null : WithTags(connection, [clip])[0];
    }

    public ClipRecord? GetByPath(string filePath)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM clips WHERE file_path = $path";
        command.Parameters.AddWithValue("$path", Path.GetFullPath(filePath));
        var clip = ReadAll(command).FirstOrDefault();
        return clip is null ? null : WithTags(connection, [clip])[0];
    }

    public IReadOnlyList<ClipRecord> Query(ClipQuery query)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        var where = new List<string>();

        var kindParams = new List<string>();
        for (var i = 0; i < query.Kinds.Count; i++)
        {
            kindParams.Add($"$kind{i}");
            command.Parameters.AddWithValue($"$kind{i}", query.Kinds[i].ToString());
        }
        if (kindParams.Count > 0)
            where.Add($"kind IN ({string.Join(',', kindParams)})");

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            // Plain LIKE search over the human-meaningful columns + tags.
            // Escape LIKE wildcards so "100%" searches literally.
            where.Add("""
                (title LIKE $search ESCAPE '\' OR game LIKE $search ESCAPE '\' OR notes LIKE $search ESCAPE '\'
                 OR file_path LIKE $search ESCAPE '\'
                 OR id IN (SELECT clip_id FROM clip_tags WHERE tag LIKE $search ESCAPE '\')
                """ + (query.SearchTranscripts
                    ? "\n OR id IN (SELECT clip_id FROM transcripts WHERE text LIKE $search ESCAPE '\\'))"
                    : ")"));
            command.Parameters.AddWithValue("$search", "%" + EscapeLike(query.Search.Trim()) + "%");
        }
        if (!string.IsNullOrEmpty(query.Game))
        {
            where.Add("game = $game COLLATE NOCASE");
            command.Parameters.AddWithValue("$game", query.Game);
        }
        if (!string.IsNullOrEmpty(query.Tag))
        {
            where.Add("id IN (SELECT clip_id FROM clip_tags WHERE tag = $tag)");
            command.Parameters.AddWithValue("$tag", query.Tag);
        }
        if (query.FavoritesOnly)
            where.Add("is_favorite = 1");
        if (query.FromUtc is { } from)
        {
            where.Add("created_utc >= $from");
            command.Parameters.AddWithValue("$from", FormatDate(from));
        }
        if (query.ToUtc is { } to)
        {
            where.Add("created_utc < $to");
            command.Parameters.AddWithValue("$to", FormatDate(to));
        }
        if (query.MinDurationSeconds is { } minDuration)
        {
            where.Add("duration_s >= $minDur");
            command.Parameters.AddWithValue("$minDur", minDuration);
        }
        if (query.MaxDurationSeconds is { } maxDuration)
        {
            where.Add("duration_s <= $maxDur");
            command.Parameters.AddWithValue("$maxDur", maxDuration);
        }
        if (query.MinHeight is { } minHeight)
        {
            where.Add("height >= $minHeight");
            command.Parameters.AddWithValue("$minHeight", minHeight);
        }

        var orderBy = query.Sort switch
        {
            ClipSort.Oldest => "created_utc ASC",
            ClipSort.Game => "game COLLATE NOCASE ASC, created_utc DESC",
            ClipSort.Longest => "duration_s DESC",
            ClipSort.Shortest => "duration_s ASC",
            ClipSort.Largest => "size_bytes DESC",
            ClipSort.Favorites => "is_favorite DESC, created_utc DESC",
            _ => "created_utc DESC",
        };

        var sql = new StringBuilder($"SELECT {Columns} FROM clips");
        if (where.Count > 0)
            sql.Append(" WHERE ").Append(string.Join(" AND ", where));
        sql.Append(" ORDER BY ").Append(orderBy).Append(" LIMIT $limit");
        command.Parameters.AddWithValue("$limit", Math.Clamp(query.Limit, 1, 100_000));
        command.CommandText = sql.ToString();
        return WithTags(connection, ReadAll(command));
    }

    public IReadOnlyList<string> ListGames()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT game FROM clips WHERE game <> '' ORDER BY game COLLATE NOCASE";
        var games = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            games.Add(reader.GetString(0));
        return games;
    }

    public IReadOnlyList<string> ListTags()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT tag FROM clip_tags ORDER BY tag COLLATE NOCASE";
        var tags = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            tags.Add(reader.GetString(0));
        return tags;
    }

    /// <summary>
    /// Adds and removes tags on many clips at once, leaving every other field and tag alone. One transaction,
    /// so a crash can't leave half the selection tagged.
    /// </summary>
    public void ChangeTags(IReadOnlyCollection<string> clipIds, IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        void Run(string sql, IReadOnlyCollection<string> tags)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            var id = command.Parameters.Add("$id", SqliteType.Text);
            var tag = command.Parameters.Add("$tag", SqliteType.Text);
            foreach (var clipId in clipIds)
            {
                foreach (var name in tags.Select(t => t.Trim()).Where(t => t.Length > 0))
                {
                    (id.Value, tag.Value) = (clipId, name);
                    command.ExecuteNonQuery();
                }
            }
        }
        Run("DELETE FROM clip_tags WHERE clip_id = $id AND tag = $tag", remove);
        // From the clips table, so a clip deleted while the dialog was open is skipped.
        Run("INSERT OR IGNORE INTO clip_tags (clip_id, tag) SELECT id, $tag FROM clips WHERE id = $id", add);
        transaction.Commit();
    }

    /// <summary>All rows regardless of kind/status (storage policy, rescans).</summary>
    public IReadOnlyList<ClipRecord> All()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM clips";
        return WithTags(connection, ReadAll(command));
    }

    public void Delete(string id)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM clips WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    public void SetStatus(string id, ClipStatus status)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE clips SET status = $status WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$status", status.ToString());
        command.ExecuteNonQuery();
    }

    public void SetMarks(string id, ClipMarks marks)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            // COALESCE keeps what's stored for every mark that wasn't given.
            command.CommandText = """
                UPDATE clips SET
                  is_favorite = COALESCE($fav, is_favorite), is_protected = COALESCE($prot, is_protected),
                  notes = COALESCE($notes, notes), origin = COALESCE($origin, origin)
                WHERE id = $id
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$fav", marks.IsFavorite is { } favorite ? favorite ? 1 : 0 : DBNull.Value);
            command.Parameters.AddWithValue("$prot", marks.IsProtected is { } isProtected ? isProtected ? 1 : 0 : DBNull.Value);
            command.Parameters.AddWithValue("$notes", (object?)marks.Notes ?? DBNull.Value);
            command.Parameters.AddWithValue("$origin", (object?)marks.Origin?.ToString() ?? DBNull.Value);
            if (command.ExecuteNonQuery() == 0)
                return; // the clip is gone, and tags for it would break the foreign key
        }
        if (marks.Tags is not null)
            ReplaceTags(connection, transaction, id, marks.Tags);
        transaction.Commit();
    }

    public void MoveFile(ClipRecord clip, string newPath, string newTitle)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // A screenshot is its own thumbnail, so that path has to follow too.
        command.CommandText = """
            UPDATE clips SET file_path = $to, title = $title,
              thumbnail_path = CASE WHEN thumbnail_path = $from COLLATE NOCASE THEN $to ELSE thumbnail_path END
            WHERE id = $id;
            """;
        if (clip.Kind == ClipKind.Recording)
        {
            // By id as well: a recording renamed before sessions followed along has an outdated path there.
            command.CommandText += "\nUPDATE sessions SET file_path = $to WHERE id = $session OR file_path = $from COLLATE NOCASE;";
            command.Parameters.AddWithValue("$session", clip.SessionId);
        }
        command.Parameters.AddWithValue("$id", clip.Id);
        command.Parameters.AddWithValue("$from", Path.GetFullPath(clip.FilePath));
        command.Parameters.AddWithValue("$to", Path.GetFullPath(newPath));
        command.Parameters.AddWithValue("$title", newTitle);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void DeleteRecording(string filePath, string sessionId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM clips WHERE file_path = $path;
            DELETE FROM sessions WHERE id = $session OR file_path = $path COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$path", Path.GetFullPath(filePath));
        command.Parameters.AddWithValue("$session", sessionId);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public SessionRecord? GetSessionByPath(string filePath)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SessionRepository.Columns} FROM sessions WHERE file_path = $path COLLATE NOCASE";
        command.Parameters.AddWithValue("$path", Path.GetFullPath(filePath));
        return SessionRepository.ReadAll(command) is [var session, ..] ? session : null;
    }

    public IReadOnlyList<SessionRecord> SessionsWithBookmarks()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SessionRepository.Columns} FROM sessions WHERE id IN (SELECT session_id FROM bookmarks)";
        return SessionRepository.ReadAll(command);
    }

    public void LogActivity(string kind, string message)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO activity_log (ts_utc, kind, message) VALUES ($ts, $kind, $msg)";
        command.Parameters.AddWithValue("$ts", FormatDate(DateTime.UtcNow));
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$msg", message);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<(DateTime TimestampUtc, string Kind, string Message)> RecentActivity(int limit = 200)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ts_utc, kind, message FROM activity_log ORDER BY id DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", limit);
        var rows = new List<(DateTime, string, string)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add((ParseDate(reader.GetString(0)), reader.GetString(1), reader.GetString(2)));
        return rows;
    }

    private static void ReplaceTags(SqliteConnection connection, SqliteTransaction transaction, string clipId, IReadOnlyList<string> tags)
    {
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM clip_tags WHERE clip_id = $id";
            delete.Parameters.AddWithValue("$id", clipId);
            delete.ExecuteNonQuery();
        }
        foreach (var tag in tags.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR IGNORE INTO clip_tags (clip_id, tag) VALUES ($id, $tag)";
            insert.Parameters.AddWithValue("$id", clipId);
            insert.Parameters.AddWithValue("$tag", tag);
            insert.ExecuteNonQuery();
        }
    }

    private static List<ClipRecord> WithTags(SqliteConnection connection, List<ClipRecord> clips)
    {
        if (clips.Count == 0)
            return clips;
        var tagsById = new Dictionary<string, List<string>>();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT clip_id, tag FROM clip_tags";
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var id = reader.GetString(0);
                if (!tagsById.TryGetValue(id, out var list))
                    tagsById[id] = list = [];
                list.Add(reader.GetString(1));
            }
        }
        return clips.Select(c => tagsById.TryGetValue(c.Id, out var tags) ? c with { Tags = tags } : c).ToList();
    }

    private static List<ClipRecord> ReadAll(SqliteCommand command)
    {
        var list = new List<ClipRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ClipRecord
            {
                Id = reader.GetString(0),
                FilePath = reader.GetString(1),
                Kind = Enum.TryParse<ClipKind>(reader.GetString(2), out var kind) ? kind : ClipKind.Clip,
                Status = Enum.TryParse<ClipStatus>(reader.GetString(3), out var status) ? status : ClipStatus.Ready,
                Title = reader.GetString(4),
                Game = reader.GetString(5),
                CreatedUtc = ParseDate(reader.GetString(6)),
                DurationSeconds = reader.GetDouble(7),
                Width = reader.GetInt32(8),
                Height = reader.GetInt32(9),
                Fps = reader.GetDouble(10),
                SizeBytes = reader.GetInt64(11),
                VideoCodec = reader.GetString(12),
                AudioTracks = reader.GetInt32(13),
                IsFavorite = reader.GetInt64(14) != 0,
                IsProtected = reader.GetInt64(15) != 0,
                Notes = reader.GetString(16),
                ThumbnailPath = reader.GetString(17),
                SourceDumpPath = reader.GetString(18),
                DumpDurationSeconds = reader.GetDouble(19),
                ParentId = reader.GetString(20),
                SessionId = reader.GetString(21),
                Origin = Enum.TryParse<ClipOrigin>(reader.GetString(22), out var origin) ? origin : ClipOrigin.Unknown,
            });
        }
        return list;
    }

    private static void Bind(SqliteCommand command, ClipRecord clip)
    {
        command.Parameters.AddWithValue("$id", clip.Id);
        command.Parameters.AddWithValue("$path", Path.GetFullPath(clip.FilePath));
        command.Parameters.AddWithValue("$kind", clip.Kind.ToString());
        command.Parameters.AddWithValue("$status", clip.Status.ToString());
        command.Parameters.AddWithValue("$title", clip.Title);
        command.Parameters.AddWithValue("$game", clip.Game);
        command.Parameters.AddWithValue("$created", FormatDate(clip.CreatedUtc));
        command.Parameters.AddWithValue("$duration", clip.DurationSeconds);
        command.Parameters.AddWithValue("$width", clip.Width);
        command.Parameters.AddWithValue("$height", clip.Height);
        command.Parameters.AddWithValue("$fps", clip.Fps);
        command.Parameters.AddWithValue("$size", clip.SizeBytes);
        command.Parameters.AddWithValue("$codec", clip.VideoCodec);
        command.Parameters.AddWithValue("$tracks", clip.AudioTracks);
        command.Parameters.AddWithValue("$fav", clip.IsFavorite ? 1 : 0);
        command.Parameters.AddWithValue("$prot", clip.IsProtected ? 1 : 0);
        command.Parameters.AddWithValue("$notes", clip.Notes);
        command.Parameters.AddWithValue("$thumb", clip.ThumbnailPath);
        command.Parameters.AddWithValue("$dump", clip.SourceDumpPath);
        command.Parameters.AddWithValue("$dumpDur", clip.DumpDurationSeconds);
        command.Parameters.AddWithValue("$parent", clip.ParentId);
        command.Parameters.AddWithValue("$session", clip.SessionId);
        command.Parameters.AddWithValue("$origin", clip.Origin.ToString());
    }

    // ISO-8601 round-trip strings sort lexicographically in time order, which
    // the created_utc index and range filters rely on.
    internal static string FormatDate(DateTime value) =>
        DateTime.SpecifyKind(value.ToUniversalTime(), DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture);

    internal static DateTime ParseDate(string value) =>
        DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    private static string EscapeLike(string text) =>
        text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
