using ClipForge.Core.Library;
using ClipForge.Data;

namespace ClipForge.Tests;

public class ClipRepositoryTests
{
    private static (Database Db, ClipRepository Repo, string Dir) Create()
    {
        var directory = TestPaths.NewTempDirectory();
        var database = new Database(Path.Combine(directory, "library.db"));
        database.Initialize();
        return (database, new ClipRepository(database), directory);
    }

    private static ClipRecord Clip(string id, string game, int ageMinutes, double duration = 30, bool favorite = false, params string[] tags) => new()
    {
        Id = id,
        FilePath = $@"C:\clips\{id}.mp4",
        Game = game,
        Title = $"{game} clip {id}",
        CreatedUtc = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc).AddMinutes(-ageMinutes),
        DurationSeconds = duration,
        Height = 1080,
        IsFavorite = favorite,
        Tags = tags,
    };

    [Fact]
    public void Upsert_ThenGet_RoundTripsAllFields()
    {
        var (_, repo, _) = Create();
        var clip = Clip("a", "Valorant", 0, 31.5, favorite: true, "ace", "clutch") with
        {
            Width = 1920, Fps = 59.94, SizeBytes = 12345, Notes = "nice", IsProtected = true, Status = ClipStatus.Recovered,
        };
        repo.Upsert(clip);

        var loaded = repo.Get("a")!;
        Assert.Equal(clip.CreatedUtc, loaded.CreatedUtc);
        Assert.Equal(59.94, loaded.Fps);
        Assert.True(loaded.IsProtected);
        Assert.Equal(ClipStatus.Recovered, loaded.Status);
        Assert.Equal(["ace", "clutch"], loaded.Tags.Order());
        Assert.NotNull(repo.GetByPath(@"c:\CLIPS\a.mp4")); // case-insensitive paths
    }

    [Fact]
    public void Query_FiltersSortsAndSearches()
    {
        var (_, repo, _) = Create();
        repo.Upsert(Clip("1", "Valorant", 30, 15));
        repo.Upsert(Clip("2", "Apex", 20, 60, favorite: true, "win"));
        repo.Upsert(Clip("3", "Valorant", 10, 180, tags: "100%"));

        Assert.Equal(["3", "2", "1"], repo.Query(new ClipQuery()).Select(c => c.Id));
        Assert.Equal(["1", "2", "3"], repo.Query(new ClipQuery { Sort = ClipSort.Oldest }).Select(c => c.Id));
        Assert.Equal(["3", "1"], repo.Query(new ClipQuery { Game = "valorant" }).Select(c => c.Id));
        Assert.Equal(["2"], repo.Query(new ClipQuery { FavoritesOnly = true }).Select(c => c.Id));
        Assert.Equal(["2"], repo.Query(new ClipQuery { Tag = "WIN" }).Select(c => c.Id));
        Assert.Equal(["3"], repo.Query(new ClipQuery { Search = "100%" }).Select(c => c.Id));
        Assert.Equal(["2"], repo.Query(new ClipQuery { Search = "apex" }).Select(c => c.Id));
        Assert.Equal(["3", "2"], repo.Query(new ClipQuery { MinDurationSeconds = 60 }).Select(c => c.Id));
        Assert.Equal(["3"], repo.Query(new ClipQuery { Sort = ClipSort.Longest, Limit = 1 }).Select(c => c.Id));
        Assert.Equal(["Apex", "Valorant"], repo.ListGames());
    }

    [Fact]
    public void Delete_RemovesRowAndTags()
    {
        var (_, repo, _) = Create();
        repo.Upsert(Clip("x", "G", 0, tags: "t"));
        repo.Delete("x");
        Assert.Null(repo.Get("x"));
        Assert.Empty(repo.ListTags());
    }

    [Fact]
    public void Initialize_QuarantinesCorruptDatabase()
    {
        var directory = TestPaths.NewTempDirectory();
        var path = Path.Combine(directory, "library.db");
        File.WriteAllText(path, "this is definitely not a sqlite database, just some bytes padded out......");

        var database = new Database(path);
        Assert.True(database.Initialize());
        Assert.True(database.CheckIntegrity());
        Assert.Single(Directory.GetFiles(directory, "library.db.corrupt-*"));
    }

    private static readonly TimeSpan Daily = TimeSpan.FromDays(1);

    private static string Damage(Database database, Action<string> damage)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); // closes the file and folds the WAL into it
        damage(database.FilePath);
        return Path.GetDirectoryName(database.FilePath)!;
    }

    /// <summary>Databases that were moved aside, without the WAL files that go with them.</summary>
    private static int DamagedFilesIn(string directory) =>
        Directory.GetFiles(directory, "library.db.corrupt-*").Count(f => Path.GetFileName(f).Split('-') is not [.., "wal" or "shm"]);

    private static void Scribble(string path) => File.WriteAllText(path, "this is definitely not a sqlite database, just some bytes padded out......");

    /// <summary>Ruins everything but the first page, so the file still opens.</summary>
    private static void ScribbleLater(string path)
    {
        using var file = File.OpenWrite(path);
        file.Position = 4096;
        file.Write(Enumerable.Repeat((byte)0xAB, (int)file.Length - 4096).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Initialize_WhenDamaged_GoesBackToTheBackup(bool stillOpens)
    {
        var (database, repo, _) = Create();
        repo.Upsert(Clip("a", "Valorant", 0, favorite: true, tags: "ace"));
        Assert.True(database.BackUpIfDue(Daily, DateTime.UtcNow));
        var directory = Damage(database, stillOpens ? ScribbleLater : Scribble);

        var reopened = new Database(database.FilePath);
        Assert.True(reopened.Initialize());

        var clip = new ClipRepository(reopened).Get("a")!;
        Assert.True(clip.IsFavorite);
        Assert.Equal(["ace"], clip.Tags);
        Assert.NotNull(reopened.RestoredFromUtc);
        Assert.Equal(1, DamagedFilesIn(directory));
        Assert.False(new Database(database.FilePath).Initialize()); // and it stays healthy
    }

    [Fact]
    public void Initialize_WhenTheBackupIsDamagedToo_StartsEmptyAndKeepsBothFiles()
    {
        var (database, _, _) = Create();
        Scribble(database.FilePath + ".backup");
        var directory = Damage(database, Scribble);

        var reopened = new Database(database.FilePath);
        Assert.True(reopened.Initialize());

        Assert.Null(reopened.RestoredFromUtc);
        Assert.True(reopened.CheckIntegrity());
        Assert.Equal(2, DamagedFilesIn(directory));
    }

    [Fact]
    public void BackUpIfDue_RenewsAnOldBackupOnly()
    {
        var (database, repo, _) = Create();
        var backup = database.FilePath + ".backup";
        database.BackUpIfDue(Daily, DateTime.UtcNow);
        var first = File.ReadAllBytes(backup);
        repo.Upsert(Clip("a", "Valorant", 0));

        database.BackUpIfDue(Daily, DateTime.UtcNow.AddHours(23));
        Assert.Equal(first, File.ReadAllBytes(backup));

        database.BackUpIfDue(Daily, DateTime.UtcNow.AddHours(25));
        Assert.NotEqual(first, File.ReadAllBytes(backup));
        Assert.False(File.Exists(backup + ".tmp"));
    }

    [Fact]
    public void BackUpIfDue_WhenTheDatabaseIsDamaged_KeepsTheGoodBackup()
    {
        var (database, _, _) = Create();
        database.BackUpIfDue(Daily, DateTime.UtcNow);
        var good = File.ReadAllBytes(database.FilePath + ".backup");
        Damage(database, ScribbleLater);

        Assert.False(database.BackUpIfDue(Daily, DateTime.UtcNow.AddDays(2)));

        Assert.Equal(good, File.ReadAllBytes(database.FilePath + ".backup"));
    }

    [Fact]
    public void ActivityLog_KeepsNewestFirst()
    {
        var (_, repo, _) = Create();
        repo.LogActivity("cleanup", "first");
        repo.LogActivity("cleanup", "second");
        Assert.Equal("second", repo.RecentActivity()[0].Message);
    }
}

public class SessionRepositoryTests
{
    [Fact]
    public void Sessions_TrackBookmarksAndUnfinishedState()
    {
        var database = new Database(Path.Combine(TestPaths.NewTempDirectory(), "library.db"));
        database.Initialize();
        var sessions = new SessionRepository(database);
        var started = new DateTime(2026, 12, 10, 20, 0, 0, DateTimeKind.Utc);

        sessions.Start(new SessionRecord("s1", @"C:\rec.mkv", "Apex", started, null, SessionStatus.Recording));
        sessions.AddBookmark(new BookmarkRecord("b2", "s1", 95, started.AddSeconds(95), "", ""));
        sessions.AddBookmark(new BookmarkRecord("b1", "s1", 12.5, started.AddSeconds(12.5), "first", ""));

        Assert.Single(sessions.Unfinished());
        Assert.Equal(["b1", "b2"], sessions.Bookmarks("s1").Select(b => b.Id));

        sessions.Finish("s1", started.AddMinutes(30), SessionStatus.Completed);
        Assert.Empty(sessions.Unfinished());
        Assert.Equal(started.AddMinutes(30), sessions.List()[0].EndedUtc);
    }
}

public class SessionDeleteAndPresenceTests
{
    [Fact]
    public void DeletingASession_RemovesItsBookmarks_AndLeavesOthers()
    {
        var database = new Database(Path.Combine(TestPaths.NewTempDirectory(), "library.db"));
        database.Initialize();
        var sessions = new SessionRepository(database);
        var started = new DateTime(2026, 12, 10, 20, 0, 0, DateTimeKind.Utc);
        sessions.Start(new SessionRecord("s1", @"C:\a.mkv", "Apex", started, null, SessionStatus.Completed));
        sessions.Start(new SessionRecord("s2", @"C:\b.mkv", "Apex", started.AddHours(1), null, SessionStatus.Completed));
        sessions.AddBookmark(new BookmarkRecord("b1", "s1", 10, started.AddSeconds(10), "", ""));
        sessions.AddBookmark(new BookmarkRecord("b2", "s2", 20, started.AddSeconds(20), "", ""));

        sessions.Delete("s1");

        Assert.Equal(["s2"], sessions.List().Select(s => s.Id));
        Assert.Empty(sessions.Bookmarks("s1"));
        Assert.Single(sessions.Bookmarks("s2"));
    }

    [Fact]
    public void Presence_FlagsDeletedFilesMissing_AndRestoresReturnedOnes_WithoutDeletingRows()
    {
        var database = new Database(Path.Combine(TestPaths.NewTempDirectory(), "library.db"));
        database.Initialize();
        var clips = new ClipRepository(database);
        ClipRecord Row(string id, ClipStatus status) => new()
        {
            Id = id, FilePath = $@"C:\clips\{id}.mp4", Title = id, Game = "Apex", CreatedUtc = DateTime.UtcNow, Status = status,
        };
        clips.Upsert(Row("gone", ClipStatus.Ready));
        clips.Upsert(Row("back", ClipStatus.Missing));
        clips.Upsert(Row("busy", ClipStatus.Processing));
        clips.Upsert(Row("fine", ClipStatus.Ready));
        var onDisk = new HashSet<string> { @"C:\clips\back.mp4", @"C:\clips\fine.mp4" };

        var (rows, missing, restored) = ClipPresence.Reconcile(clips, clips.All(), onDisk.Contains);

        Assert.Equal((1, 1), (missing, restored));
        Assert.Equal(4, clips.All().Count);
        Assert.Equal(ClipStatus.Missing, clips.Get("gone")!.Status);
        Assert.Equal(ClipStatus.Ready, clips.Get("back")!.Status);
        Assert.Equal(ClipStatus.Processing, clips.Get("busy")!.Status);
        Assert.Equal(ClipStatus.Missing, rows.Single(r => r.Id == "gone").Status);
    }
}
