using ClipForge.Core.Editing;
using ClipForge.Core.Library;
using ClipForge.Core.Media;
using ClipForge.Core.Settings;
using ClipForge.Core.Storage;
using ClipForge.Data;
using Microsoft.Data.Sqlite;

namespace ClipForge.Tests;

/// <summary>The Library module against a real database and real files in a temporary folder. "Recycling" a file deletes it.</summary>
public class ClipLibraryTests
{
    private static readonly MediaTools Media = Ffmpeg.Tools;
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
    private static readonly MediaInfo Info = new(30, 1920, 1080, 60, "h264", 4, 1000);
    /// <summary>With no free space, cleanup wants to delete everything it may.</summary>
    private static readonly StorageSettings DeleteAllYouMay = new() { AutoCleanupEnabled = true, MinFreeSpaceGigabytes = 1 };

    private sealed class World
    {
        public string Root { get; } = TestPaths.NewTempDirectory();
        public string Clips => Path.Combine(Root, "Clips");
        public Database Database { get; }
        public ClipRepository Index { get; }
        public SessionRepository Sessions { get; }
        public EditProjectStore Edits { get; }
        public ClipLibrary Library { get; }
        public List<string> Recycled { get; } = [];

        public World(MediaTools? media = null)
        {
            Database = new Database(Path.Combine(Root, "library.db"));
            Database.Initialize();
            Index = new ClipRepository(Database);
            Sessions = new SessionRepository(Database);
            Edits = new EditProjectStore(Path.Combine(Root, "edits"));
            Library = new ClipLibrary(Index, Edits, Path.Combine(Root, "thumbs"), media, path =>
            {
                Recycled.Add(path);
                File.Delete(path);
            });
        }

        public string NewFile(string name)
        {
            var path = Path.Combine(Clips, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, name);
            return path;
        }

        public Task<ClipRecord> AddAsync(string name, ClipKind kind = ClipKind.Clip, string sessionId = "") =>
            Library.AddAsync(new FinishedFile(NewFile(name), kind) { Info = Info, SessionId = sessionId, CreatedUtc = Now });

        public SessionRecord NewSession(string id, string path, SessionStatus status = SessionStatus.Completed)
        {
            var session = new SessionRecord(id, path, "Game", Now, null, SessionStatus.Recording);
            Sessions.Start(session);
            if (status != SessionStatus.Recording)
                Sessions.Finish(id, Now, status);
            return session;
        }

        public void Bookmark(string sessionId) => Sessions.AddBookmark(new BookmarkRecord(Guid.NewGuid().ToString("N"), sessionId, 5, Now, "", ""));

        public EditProject SaveEdit(string id, string clipPath, bool untouched = false)
        {
            var edit = Edit(id, clipPath, untouched);
            Edits.Save(edit);
            return edit;
        }

        /// <summary>Plans and runs cleanup, and returns the names of the files that are gone.</summary>
        public List<string> CleanUp(StorageSettings? settings = null, long freeBytes = 0)
        {
            var before = Index.All();
            Library.CleanUp(Library.PlanCleanup(Clips, settings ?? DeleteAllYouMay, freeBytes, Now), Clips);
            return before.Where(c => !File.Exists(c.FilePath)).Select(c => Path.GetFileName(c.FilePath)).Order().ToList();
        }
    }

    private static EditProject Edit(string id, string clipPath, bool untouched = false) => new()
    {
        Id = id,
        IsUntouched = untouched,
        Media = [new MediaRef { Id = "m", Path = clipPath, Kind = MediaKind.Video, Name = "clip" }],
    };

    private sealed class OpenEditStub(EditProject project) : IOpenEdit
    {
        public EditProject? Project { get; private set; } = project;
        public void FileMoved(string from, string to) => Project = Project!.WithMovedFile(from, to);
    }

    // ---- Adding ---------------------------------------------------------------

    [Fact]
    public async Task AddAsync_WhenTheFileIsAlreadyListed_UpdatesItAndKeepsWhatTheUserSet()
    {
        var world = new World();
        var first = await world.AddAsync("a.mp4");
        world.Library.SetMarks(first.Id, new ClipMarks { IsFavorite = true, Notes = "great", Tags = ["ace"] });

        var again = await world.Library.AddAsync(new FinishedFile(first.FilePath.ToUpperInvariant(), ClipKind.Clip) { Info = Info with { DurationSeconds = 42 } });

        var only = Assert.Single(world.Index.All());
        Assert.Equal(first.Id, again.Id);
        Assert.Equal(42, only.DurationSeconds);
        Assert.Equal(first.CreatedUtc, only.CreatedUtc);
        Assert.True(only.IsFavorite);
        Assert.Equal("great", only.Notes);
        Assert.Equal(["ace"], only.Tags);
    }

    [FfmpegFact]
    public async Task ScanAsync_WhileASessionIsRecording_LeavesItForWhenItEnds()
    {
        var world = new World(Media);
        var folder = Path.Combine(world.Clips, "Sessions", "Game");
        Directory.CreateDirectory(folder);
        var path = PipelineIntegrationTests.MakeDump(folder, 3);
        world.NewSession("s", path, SessionStatus.Recording);

        Assert.Equal(0, (await world.Library.ScanAsync(world.Clips)).Added);

        world.Sessions.Finish("s", Now, SessionStatus.Completed);
        await world.Library.AddAsync(new FinishedFile(path, ClipKind.Recording) { SessionId = "s" });
        Assert.Equal(0, (await world.Library.ScanAsync(world.Clips)).Added);
        Assert.Equal("s", Assert.Single(world.Index.All()).SessionId);
    }

    [FfmpegFact]
    public async Task AddAsync_AfterAScanFoundTheRecordingFirst_LinksTheSameEntryToItsSession()
    {
        var world = new World(Media);
        var folder = Path.Combine(world.Clips, "Sessions", "Game");
        Directory.CreateDirectory(folder);
        var path = PipelineIntegrationTests.MakeDump(folder, 3);
        Assert.Equal(1, (await world.Library.ScanAsync(world.Clips)).Added);
        Assert.Equal(ClipOrigin.Unknown, world.Index.GetByPath(path)!.Origin);

        await world.Library.AddAsync(new FinishedFile(path, ClipKind.Recording) { SessionId = "s" });

        var entry = Assert.Single(world.Index.All());
        Assert.Equal("s", entry.SessionId);
        Assert.Equal(ClipOrigin.ClipForge, entry.Origin);
    }

    // ---- Cleanup --------------------------------------------------------------

    [FfmpegFact]
    public async Task CleanUp_AfterADatabaseRebuild_LeavesEveryFoundFileAlone()
    {
        var world = new World(Media);
        Directory.CreateDirectory(world.Clips);
        var path = PipelineIntegrationTests.MakeDump(world.Clips, 3);
        await world.Library.ScanAsync(world.Clips);

        Assert.Empty(world.CleanUp());

        world.Library.SetMarks(world.Index.GetByPath(path)!.Id, new ClipMarks { Origin = ClipOrigin.Released });
        Assert.Equal([Path.GetFileName(path)], world.CleanUp());
    }

    [Fact]
    public async Task CleanUp_KeepsProtectedFavoriteEditedAndBookmarkedFiles()
    {
        var world = new World();
        var old = await world.AddAsync("old.mp4");
        world.Library.SetMarks((await world.AddAsync("protected.mp4")).Id, new ClipMarks { IsProtected = true });
        world.Library.SetMarks((await world.AddAsync("favorite.mp4")).Id, new ClipMarks { IsFavorite = true });
        world.SaveEdit("changed", (await world.AddAsync("edited.mp4")).FilePath);
        world.SaveEdit("only-opened", (await world.AddAsync("looked at.mp4")).FilePath, untouched: true);
        world.Library.OpenEdit = new OpenEditStub(Edit("open", (await world.AddAsync("open.mp4")).FilePath, untouched: true));
        var marked = await world.AddAsync("marked.mkv", ClipKind.Recording, "marked");
        var plain = await world.AddAsync("plain.mkv", ClipKind.Recording, "plain");
        world.NewSession("marked", marked.FilePath);
        world.NewSession("plain", plain.FilePath);
        world.Bookmark("marked");

        Assert.Equal(["looked at.mp4", "old.mp4", "plain.mkv"], world.CleanUp());

        Assert.Null(world.Index.Get(old.Id));
        Assert.Equal("marked", Assert.Single(world.Sessions.List()).Id); // the other session went with its recording
        Assert.Empty(world.Recycled); // in the Recycle Bin they would still take up the space
    }

    [Fact]
    public async Task CleanUp_WhenAClipIsProtectedAfterPlanning_KeepsIt()
    {
        var world = new World();
        var clip = await world.AddAsync("a.mp4");
        var plan = world.Library.PlanCleanup(world.Clips, DeleteAllYouMay, 0, Now);
        Assert.Single(plan.Deletions);

        world.Library.SetMarks(clip.Id, new ClipMarks { IsProtected = true });

        Assert.Equal(0, world.Library.CleanUp(plan, world.Clips));
        Assert.True(File.Exists(clip.FilePath));
    }

    [Fact]
    public async Task CleanUp_NeverTouchesAFileOutsideTheClipsFolder()
    {
        var world = new World();
        var outside = Path.Combine(world.Root, "elsewhere.mp4");
        File.WriteAllText(outside, "");
        await world.Library.AddAsync(new FinishedFile(outside, ClipKind.Clip) { Info = Info });

        Assert.Empty(world.CleanUp());
    }

    [Fact]
    public async Task PlanCleanup_WhenAnEditCannotBeRead_RefusesRatherThanGuess()
    {
        var world = new World();
        var clip = await world.AddAsync("a.mp4");
        world.SaveEdit("e", clip.FilePath);
        using var locked = new FileStream(world.Edits.PathFor("e"), FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.Throws<IOException>(() => world.Library.PlanCleanup(world.Clips, DeleteAllYouMay, 0, Now));
    }

    // ---- Renaming -------------------------------------------------------------

    [Fact]
    public async Task Rename_TakesSessionBookmarksAndEditsAlong()
    {
        var world = new World();
        var clip = await world.AddAsync("old.mkv", ClipKind.Recording, "s");
        world.NewSession("s", clip.FilePath);
        world.Bookmark("s");
        world.SaveEdit("saved", clip.FilePath);
        var written = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(world.Edits.PathFor("saved"), written);
        var open = new OpenEditStub(Edit("open", clip.FilePath));
        world.Library.OpenEdit = open;

        var renamed = world.Library.Rename(clip, "new");

        Assert.Equal(Path.Combine(world.Clips, "new.mkv"), renamed.FilePath);
        Assert.Equal("new", renamed.Title);
        Assert.True(File.Exists(renamed.FilePath));
        Assert.False(File.Exists(clip.FilePath));
        Assert.Equal(renamed.FilePath, Assert.Single(world.Sessions.List()).FilePath);
        Assert.Single(world.Sessions.Bookmarks("s"));
        Assert.True(world.Edits.Load("saved")!.Uses(renamed.FilePath));
        Assert.True(open.Project!.Uses(renamed.FilePath));
        Assert.Equal(written, File.GetLastWriteTimeUtc(world.Edits.PathFor("saved"))); // the recent list keeps its order
    }

    [Fact]
    public async Task Rename_OfAClipFromABookmark_LeavesTheSessionAlone()
    {
        var world = new World();
        var recording = world.NewFile("session.mkv");
        world.NewSession("s", recording);

        world.Library.Rename(await world.AddAsync("cut.mp4", ClipKind.Clip, "s"), "best moment");

        Assert.Equal(recording, Assert.Single(world.Sessions.List()).FilePath);
    }

    [Fact]
    public async Task Rename_OfAScreenshot_MovesItsThumbnailToo()
    {
        var world = new World();
        var shot = await world.Library.AddAsync(new FinishedFile(world.NewFile("shot.png"), ClipKind.Screenshot));

        var renamed = world.Library.Rename(shot, "win");

        Assert.Equal(renamed.FilePath, renamed.ThumbnailPath);
    }

    [Fact]
    public async Task Rename_WhenAnEditCannotFollow_KeepsTheOldNameEverywhere()
    {
        var world = new World();
        var clip = await world.AddAsync("old.mp4");
        world.SaveEdit("a", clip.FilePath);
        world.SaveEdit("b", clip.FilePath);
        // Readable, so the rename starts, but it can't be replaced.
        using (new FileStream(world.Edits.PathFor("b"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<RenameFailedException>(() => world.Library.Rename(clip, "new"));

        Assert.True(File.Exists(clip.FilePath));
        Assert.Equal("old.mp4", Path.GetFileName(world.Index.Get(clip.Id)!.FilePath));
        Assert.All(world.Edits.All(), e => Assert.True(e.Uses(clip.FilePath)));
    }

    // ---- Removing and marks ---------------------------------------------------

    [Fact]
    public async Task Delete_OfARecording_RecyclesItAndRemovesItsSession()
    {
        var world = new World();
        var clip = await world.AddAsync("s.mkv", ClipKind.Recording, "s");
        world.NewSession("s", clip.FilePath);

        world.Library.Delete(clip);

        Assert.Equal([clip.FilePath], world.Recycled);
        Assert.Empty(world.Index.All());
        Assert.Empty(world.Sessions.List());
    }

    [Fact]
    public async Task Delete_WhenRecyclingFails_RemovesNothing()
    {
        var world = new World();
        var clip = await world.AddAsync("a.mp4");
        using (new FileStream(clip.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(() => world.Library.Delete(clip));

        Assert.NotNull(world.Index.Get(clip.Id));
    }

    [Fact]
    public async Task Forget_NeverTouchesTheFile()
    {
        var world = new World();
        var clip = await world.AddAsync("a.mp4");

        world.Library.Forget(clip);

        Assert.True(File.Exists(clip.FilePath));
        Assert.Empty(world.Index.All());
    }

    [Fact]
    public async Task CountEditsUsing_CountsEachChangedEditOnce()
    {
        var world = new World();
        var a = (await world.AddAsync("a.mp4")).FilePath;
        var b = (await world.AddAsync("b.mp4")).FilePath;
        world.SaveEdit("one", a);
        world.SaveEdit("looked", a, untouched: true);
        world.SaveEdit("open", b);
        world.Library.OpenEdit = new OpenEditStub(Edit("open", a)); // swapped the clip since it was last saved

        Assert.Equal(2, world.Library.CountEditsUsing([a, b]));
        Assert.Equal(0, world.Library.CountEditsUsing([b]));
    }

    [Fact]
    public async Task SetMarks_ChangesOnlyWhatWasGiven()
    {
        var world = new World();
        var clip = await world.AddAsync("a.mp4");
        world.Library.SetMarks(clip.Id, new ClipMarks { IsFavorite = true, Notes = "note", Tags = ["x"] });

        // Another page still shows the clip as it was. Its change must not undo the first one.
        var after = world.Library.SetMarks(clip.Id, new ClipMarks { IsProtected = true })!;

        Assert.True(after is { IsFavorite: true, IsProtected: true, Notes: "note", Origin: ClipOrigin.ClipForge });
        Assert.Equal(["x"], after.Tags);
        Assert.Null(world.Library.SetMarks("gone", new ClipMarks { Tags = ["x"] }));
    }

    // ---- Existing data --------------------------------------------------------

    [Fact]
    public void Initialize_OnAnOlderDatabase_CopiesItFirstAndMarksOnlyWhatIsSurelyClipForges()
    {
        var root = TestPaths.NewTempDirectory();
        var path = Path.Combine(root, "library.db");
        var database = new Database(path);
        database.Initialize();
        long version;
        using (var connection = database.Open())
        {
            version = (long)Run(connection, "PRAGMA user_version")!;
            // Back to the version before origin existed.
            Run(connection, $"ALTER TABLE clips DROP COLUMN origin; PRAGMA user_version = {version - 1};");
            foreach (var (id, dump, session, parent) in new[] { ("saved", "d.mkv", "", ""), ("recorded", "", "s", ""), ("exported", "", "", "p"), ("unclear", "", "", "") })
            {
                Run(connection, $"""
                    INSERT INTO clips (id, file_path, kind, status, created_utc, source_dump_path, session_id, parent_id)
                    VALUES ('{id}', 'C:\clips\{id}.mp4', 'Clip', 'Ready', '2026-12-10T12:00:00.0000000Z', '{dump}', '{session}', '{parent}')
                    """);
            }
        }

        Assert.False(new Database(path).Initialize());

        var rows = new ClipRepository(database).All().ToDictionary(c => c.Id, c => c.Origin);
        Assert.Equal(ClipOrigin.Unknown, rows["unclear"]);
        Assert.All(["saved", "recorded", "exported"], id => Assert.Equal(ClipOrigin.ClipForge, rows[id]));
        using var copy = new SqliteConnection($"Data Source={path}.before-v{version};Pooling=False");
        copy.Open();
        Assert.Equal(4L, Run(copy, "SELECT COUNT(*) FROM clips"));
        Assert.Equal(version - 1, Run(copy, "PRAGMA user_version"));

        static object? Run(SqliteConnection connection, string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar();
        }
    }

    [Fact]
    public void EditProject_SavedBeforeChangesWereTracked_CountsAsChanged()
    {
        var json = EditProjectStore.Serialize(Edit("e", @"C:\clips\a.mp4"));
        Assert.DoesNotContain("IsUntouched", json);
        Assert.False(EditProjectStore.Deserialize(json)!.IsUntouched);
        Assert.True(EditProjectStore.Deserialize(EditProjectStore.Serialize(Edit("e", "a", untouched: true)))!.IsUntouched);
    }
}
