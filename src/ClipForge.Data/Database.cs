using Microsoft.Data.Sqlite;

namespace ClipForge.Data;

/// <summary>
/// Opens the library database and applies schema migrations.
/// </summary>
/// <remarks>
/// The database is an INDEX, not the custodian of clips: every row points at an
/// ordinary file, and <c>ClipLibrary.ScanAsync</c> can rebuild the index from the
/// folders. WAL mode keeps readers (UI) and the writer (save pipeline) from
/// blocking each other and makes interrupted writes roll back cleanly.
/// Migrations are append-only and tracked with PRAGMA user_version.
/// </remarks>
public sealed class Database
{
    private readonly string _connectionString;

    public string FilePath { get; }

    public Database(string filePath)
    {
        FilePath = filePath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = filePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
        }.ToString();
    }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        // busy_timeout: wait instead of failing when another connection holds
        // the write lock briefly (thumbnail worker vs. save pipeline).
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    /// <summary>The copy <see cref="BackUpIfDue"/> keeps. It holds what no file can give back: favorites, tags, notes, bookmarks, transcripts.</summary>
    private string BackupPath => FilePath + ".backup";

    /// <summary>When the copy was made that <see cref="Initialize"/> went back to. Null if it didn't have to, or had none.</summary>
    public DateTime? RestoredFromUtc { get; private set; }

    /// <summary>
    /// Creates/upgrades the schema. A damaged file is moved aside (never
    /// deleted) and replaced by the last backup, or by an empty database if
    /// there's no good one; the caller then rescans the library folders for
    /// clips the index doesn't know.
    /// </summary>
    /// <returns>true if a damaged database was replaced.</returns>
    public bool Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        if (TryOpen())
            return false;
        MoveAside();
        if (File.Exists(BackupPath))
        {
            var madeUtc = File.GetLastWriteTimeUtc(BackupPath);
            File.Copy(BackupPath, FilePath);
            if (TryOpen())
            {
                RestoredFromUtc = madeUtc;
                return true;
            }
            MoveAside();
        }
        Migrate();
        return true;
    }

    /// <summary>False if the file is damaged, also when only pages are that opening it doesn't read.</summary>
    private bool TryOpen()
    {
        try
        {
            Migrate();
            return CheckIntegrity();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 /*CORRUPT*/ or 26 /*NOTADB*/)
        {
            return false;
        }
    }

    private void MoveAside()
    {
        SqliteConnection.ClearAllPools();
        var stamp = FilePath + $".corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
        var quarantine = stamp;
        for (var i = 2; File.Exists(quarantine); i++)
            quarantine = $"{stamp}-{i}";
        File.Move(FilePath, quarantine);
        foreach (var sidecar in new[] { "-wal", "-shm" })
        {
            if (File.Exists(FilePath + sidecar))
                File.Move(FilePath + sidecar, quarantine + sidecar);
        }
    }

    /// <summary>Renews the backup if it's older than <paramref name="every"/>. A damaged database never replaces a good backup.</summary>
    /// <returns>false if the database is damaged.</returns>
    public bool BackUpIfDue(TimeSpan every, DateTime nowUtc)
    {
        if (File.Exists(BackupPath) && (nowUtc - File.GetLastWriteTimeUtc(BackupPath)).Duration() < every)
            return true;
        try
        {
            if (!CheckIntegrity())
                return false;
            using var connection = Open();
            CopyTo(connection, BackupPath);
            return true;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
        {
            return false;
        }
    }

    /// <summary>
    /// Copies with SQLite's own backup, because a plain file copy would miss what's still in the WAL file. The copy
    /// gets its name once it's complete.
    /// </summary>
    private static void CopyTo(SqliteConnection connection, string path)
    {
        var unfinished = path + ".tmp";
        File.Delete(unfinished);
        var target = new SqliteConnectionStringBuilder { DataSource = unfinished, Pooling = false }.ToString();
        using (var destination = new SqliteConnection(target))
        {
            destination.Open();
            connection.BackupDatabase(destination);
        }
        File.Move(unfinished, path, overwrite: true);
    }

    public bool CheckIntegrity()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        return string.Equals(command.ExecuteScalar() as string, "ok", StringComparison.OrdinalIgnoreCase);
    }

    private void Migrate()
    {
        using var connection = Open();
        using (var wal = connection.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode = WAL;";
            wal.ExecuteNonQuery();
        }

        long version;
        using (var read = connection.CreateCommand())
        {
            read.CommandText = "PRAGMA user_version;";
            version = (long)read.ExecuteScalar()!;
        }

        if (version > 0 && version < Migrations.All.Count)
            BackUpBeforeUpgrade(connection);

        for (var index = (int)version; index < Migrations.All.Count; index++)
        {
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = Migrations.All[index] + $"\nPRAGMA user_version = {index + 1};";
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    /// <summary>
    /// Copies the database next to itself before a schema change, so favorites,
    /// tags and bookmarks can be brought back by hand if an upgrade goes wrong.
    /// </summary>
    /// <remarks>
    /// A failed copy (full drive) doesn't stop the upgrade,
    /// because each migration only adds things and rolls back if it fails, and
    /// the alternative is an app that won't start. Corruption is passed on, so
    /// <see cref="Initialize"/> can rebuild the file.
    /// </remarks>
    private void BackUpBeforeUpgrade(SqliteConnection connection)
    {
        var backup = FilePath + $".before-v{Migrations.All.Count}";
        if (File.Exists(backup))
            return; // from an earlier try; it holds the older, untouched data
        try
        {
            CopyTo(connection, backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or SqliteException { SqliteErrorCode: not (11 or 26) })
        {
        }
    }
}

internal static class Migrations
{
    public static readonly IReadOnlyList<string> All =
    [
        """
        CREATE TABLE clips (
            id                  TEXT PRIMARY KEY,
            file_path           TEXT NOT NULL UNIQUE COLLATE NOCASE,
            kind                TEXT NOT NULL,
            status              TEXT NOT NULL,
            title               TEXT NOT NULL DEFAULT '',
            game                TEXT NOT NULL DEFAULT '',
            created_utc         TEXT NOT NULL,
            duration_s          REAL NOT NULL DEFAULT 0,
            width               INTEGER NOT NULL DEFAULT 0,
            height              INTEGER NOT NULL DEFAULT 0,
            fps                 REAL NOT NULL DEFAULT 0,
            size_bytes          INTEGER NOT NULL DEFAULT 0,
            video_codec         TEXT NOT NULL DEFAULT '',
            audio_tracks        INTEGER NOT NULL DEFAULT 0,
            is_favorite         INTEGER NOT NULL DEFAULT 0,
            is_protected        INTEGER NOT NULL DEFAULT 0,
            notes               TEXT NOT NULL DEFAULT '',
            thumbnail_path      TEXT NOT NULL DEFAULT '',
            source_dump_path    TEXT NOT NULL DEFAULT '',
            dump_duration_s     REAL NOT NULL DEFAULT 0,
            parent_id           TEXT NOT NULL DEFAULT '',
            session_id          TEXT NOT NULL DEFAULT ''
        );
        CREATE INDEX ix_clips_created ON clips(created_utc);
        CREATE INDEX ix_clips_game ON clips(game);

        CREATE TABLE clip_tags (
            clip_id TEXT NOT NULL REFERENCES clips(id) ON DELETE CASCADE,
            tag     TEXT NOT NULL COLLATE NOCASE,
            PRIMARY KEY (clip_id, tag)
        );

        CREATE TABLE sessions (
            id           TEXT PRIMARY KEY,
            file_path    TEXT NOT NULL,
            game         TEXT NOT NULL DEFAULT '',
            started_utc  TEXT NOT NULL,
            ended_utc    TEXT,
            status       TEXT NOT NULL
        );

        CREATE TABLE bookmarks (
            id            TEXT PRIMARY KEY,
            session_id    TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            offset_s      REAL NOT NULL,
            wall_utc      TEXT NOT NULL,
            label         TEXT NOT NULL DEFAULT '',
            note          TEXT NOT NULL DEFAULT ''
        );
        CREATE INDEX ix_bookmarks_session ON bookmarks(session_id);

        -- Never used: interrupted saves and recordings are found by their own
        -- rows. It stays because existing databases have it.
        CREATE TABLE operations (
            id           TEXT PRIMARY KEY,
            kind         TEXT NOT NULL,
            state        TEXT NOT NULL,
            payload      TEXT NOT NULL,
            created_utc  TEXT NOT NULL,
            updated_utc  TEXT NOT NULL
        );

        -- Human-readable record of automatic actions (cleanup deletions,
        -- recoveries). Required by the storage-safety rules.
        CREATE TABLE activity_log (
            id         INTEGER PRIMARY KEY AUTOINCREMENT,
            ts_utc     TEXT NOT NULL,
            kind       TEXT NOT NULL,
            message    TEXT NOT NULL
        );
        """,

        // v2: optional local transcripts (Whisper). One per Library item; kept
        // apart from notes/tags so the UI can always label it as transcription.
        // Removed with the item.
        """
        CREATE TABLE transcripts (
            clip_id        TEXT PRIMARY KEY REFERENCES clips(id) ON DELETE CASCADE,
            model          TEXT NOT NULL,
            language       TEXT NOT NULL DEFAULT '',
            source         TEXT NOT NULL,
            created_utc    TEXT NOT NULL,
            text           TEXT NOT NULL,
            segments_json  TEXT NOT NULL
        );
        """,
        // Rows linked to a replay dump, a session or a source clip were made by
        // ClipForge. The rest can't be told apart from the user's own videos, so
        // they stay Unknown and automatic cleanup leaves them alone.
        """
        ALTER TABLE clips ADD COLUMN origin TEXT NOT NULL DEFAULT 'Unknown';
        UPDATE clips SET origin = 'ClipForge' WHERE source_dump_path <> '' OR session_id <> '' OR parent_id <> '';
        """,
        // v4: files the user removed from the Library while they're still on disk. A rescan would add them again
        // otherwise. Saving or importing the same path takes it off the list. Older versions ignore the table.
        """
        CREATE TABLE removed_files (
            file_path    TEXT PRIMARY KEY COLLATE NOCASE,
            removed_utc  TEXT NOT NULL
        );
        """,
    ];
}
