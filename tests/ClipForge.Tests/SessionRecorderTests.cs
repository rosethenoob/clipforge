using System.Text.Json.Nodes;
using ClipForge.Core.Editing;
using ClipForge.Core.Engine;
using ClipForge.Core.Library;
using ClipForge.Data;
using Rig = ClipForge.Tests.EngineSupervisorTests.Rig;

namespace ClipForge.Tests;

/// <summary>Session recordings from start to Library, against ClipForge.FakeEngine and a real database. Nothing is captured.</summary>
public class SessionRecorderTests
{
    private sealed class World : IAsyncDisposable
    {
        public required Rig Rig { get; init; }
        public required ClipRepository Clips { get; init; }
        public required SessionRepository Sessions { get; init; }
        public required SessionRecorder Recorder { get; init; }
        public string LibraryRoot => Path.Combine(Rig.Folder, "Clips");
        public SessionRecord Session => Assert.Single(Sessions.List());

        public static async Task<World> StartAsync()
        {
            var rig = await Rig.StartAsync();
            var database = new Database(Path.Combine(rig.Folder, "library.db"));
            database.Initialize();
            var (clips, sessions) = (new ClipRepository(database), new SessionRepository(database));
            var library = new ClipLibrary(clips, new EditProjectStore(Path.Combine(rig.Folder, "edits")), Path.Combine(rig.Folder, "thumbs"), Ffmpeg.Missing is null ? Ffmpeg.Tools : null, File.Delete);
            return new World { Rig = rig, Clips = clips, Sessions = sessions, Recorder = new SessionRecorder(rig.Engine, sessions, clips, library, _ => { }) };
        }

        /// <summary>A recording that the engine has confirmed, with a real video where the engine would write it.</summary>
        public async Task RecordAsync()
        {
            Assert.True(await Recorder.StartAsync(LibraryRoot, "Some Game"));
            await EngineSaysAsync(active: true);
            Assert.Null(Recorder.CheckCutOff());
            var made = await Ffmpeg.Tools.RunFfmpegAsync(["-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30", "-t", "2", "-c:v", "libx264", Session.FilePath], default);
            Assert.Equal(0, made.ExitCode);
        }

        public Task EngineSaysAsync(bool active, int code = 0) =>
            Rig.EmitAsync(new JsonObject { ["event"] = "recordingState", ["active"] = active, ["code"] = code, ["error"] = code == 0 ? null : "The drive is full." });

        public async Task<RecordingEnd?> StopAsync(int code)
        {
            var stopping = Recorder.StopAsync();
            await Rig.UntilAsync(() => Rig.Count("stopRecording") == 1, "the stop is sent");
            await Task.Delay(100);
            await EngineSaysAsync(active: false, code);
            return await stopping;
        }

        public ValueTask DisposeAsync() => Rig.DisposeAsync();
    }

    [FfmpegTheory]
    [InlineData(0, SessionStatus.Completed, ClipStatus.Ready)]
    [InlineData(-4, SessionStatus.Interrupted, ClipStatus.Recovered)]
    public async Task Stop_AddsTheRecordingAndSaysHowItEnded(int code, SessionStatus sessionStatus, ClipStatus clipStatus)
    {
        await using var world = await World.StartAsync();
        await world.RecordAsync();

        var end = await world.StopAsync(code);

        Assert.True(end!.IsInLibrary);
        Assert.Equal(code == 0 ? null : "The drive is full.", end.Problem?.Message);
        Assert.False(world.Recorder.IsRecording);
        Assert.Equal(sessionStatus, world.Session.Status);
        var clip = Assert.Single(world.Clips.All());
        Assert.Equal((ClipKind.Recording, clipStatus, "Some Game", world.Session.Id), (clip.Kind, clip.Status, clip.Game, clip.SessionId));
    }

    [FfmpegFact]
    public async Task EngineCrash_ClosesTheSessionAndKeepsTheFile()
    {
        await using var world = await World.StartAsync();
        await world.RecordAsync();

        await world.Rig.CrashAsync();
        await Rig.UntilAsync(() => !world.Rig.Engine.RecordingActive, "the crash is noticed"); // the app asks on every change of state
        var adding = world.Recorder.CheckCutOff();

        Assert.NotNull(adding);
        Assert.False(world.Recorder.IsRecording); // right away, not when the file is in the Library
        Assert.True(await adding);
        Assert.Equal(SessionStatus.Interrupted, world.Session.Status);
        Assert.Equal(ClipStatus.Recovered, Assert.Single(world.Clips.All()).Status);
        Assert.Null(world.Recorder.CheckCutOff());
    }

    [Fact]
    public async Task CheckCutOff_BeforeTheEngineConfirmed_LeavesTheRecordingAlone()
    {
        await using var world = await World.StartAsync();
        Assert.True(await world.Recorder.StartAsync(world.LibraryRoot, "Some Game"));

        Assert.Null(world.Recorder.CheckCutOff());

        Assert.True(world.Recorder.IsRecording);
    }

    [Fact]
    public async Task Start_WhenTheEngineRefuses_ClosesTheSession()
    {
        await using var world = await World.StartAsync();
        world.Rig.Behave("fail startRecording");

        await Assert.ThrowsAsync<EngineCommandException>(() => world.Recorder.StartAsync(world.LibraryRoot, "Some Game"));

        Assert.False(world.Recorder.IsRecording);
        Assert.Equal(SessionStatus.Interrupted, world.Session.Status);
    }

    [Fact]
    public async Task Start_WhileOneIsStarting_DoesNothing()
    {
        await using var world = await World.StartAsync();

        var first = world.Recorder.StartAsync(world.LibraryRoot, "Some Game");
        var second = world.Recorder.StartAsync(world.LibraryRoot, "Some Game");

        Assert.False(await second);
        Assert.True(await first);
        Assert.False(await world.Recorder.StartAsync(world.LibraryRoot, "Some Game"));
        Assert.Equal(1, world.Rig.Count("startRecording"));
    }

    [Fact]
    public async Task AddBookmark_GoesToTheRunningSession()
    {
        await using var world = await World.StartAsync();
        Assert.Null(world.Recorder.AddBookmark());
        await world.Recorder.StartAsync(world.LibraryRoot, "Some Game");
        await Task.Delay(300);

        var offset = world.Recorder.AddBookmark();
        world.Recorder.AddBookmark();

        Assert.InRange(offset!.Value, 0.2, 5);
        Assert.Equal(world.Session.Id, world.Recorder.SessionId);
        Assert.Equal(2, world.Sessions.BookmarkCounts()[world.Session.Id]);
        Assert.Equal(offset.Value, world.Sessions.Bookmarks(world.Session.Id)[0].OffsetSeconds, 3);
    }
}
