using System.Diagnostics;
using System.Text.Json.Nodes;
using ClipForge.Core.Library;
using ClipForge.Core.Media;
using ClipForge.Core.Replay;
using ClipForge.Core.Settings;
using ClipForge.Data;

namespace ClipForge.Tests;

public class SharedTagsTests
{
    private static readonly IReadOnlyList<string>[] Clips = [["ranked", "Clutch"], ["clutch", "funny"], ["clutch"]];

    [Fact]
    public void OnlyTagsEveryClipHasCanBeEdited()
    {
        var tags = SharedTags.Of(Clips);
        Assert.Equal("clutch", Assert.Single(tags.OnAll), ignoreCase: true);
        Assert.Equal(["funny", "ranked"], tags.OnSome);
    }

    [Fact]
    public void EditingTheBoxAddsAndRemovesForAll()
    {
        var (add, remove) = SharedTags.Of(Clips).ChangesTo(" win,, WIN , funny");
        Assert.Equal(["win", "funny"], add);
        Assert.Equal("clutch", Assert.Single(remove), ignoreCase: true);

        var (nothingAdded, nothingRemoved) = SharedTags.Of(Clips).ChangesTo("CLUTCH");
        Assert.Empty(nothingAdded);
        Assert.Empty(nothingRemoved);
    }
}

public class SizeTargetTests
{
    private static MediaInfo Clip(double seconds, int width = 1920, int height = 1080, double fps = 60, int audio = 4) =>
        new(seconds, width, height, fps, "h264", audio, 500_000_000);

    [Theory]
    [InlineData(10, 10, 1080, null)]    // plenty of bits: keep the picture
    [InlineData(30, 10, 720, 30.0)]     // about 2.4 Mbps of video
    [InlineData(120, 10, 480, 30.0)]
    [InlineData(30, 25, 1080, null)]
    [InlineData(60, 50, 1080, null)]
    [InlineData(60, 500, 1080, null)]   // never scaled up
    public void Plan_PicksThePictureTheBitrateCanCarry(double seconds, int megabytes, int height, double? fps)
    {
        var plan = SizeTarget.Plan(Clip(seconds), SizeTarget.Bytes(megabytes))!;
        Assert.Equal(height, plan.Height);
        Assert.Equal(fps, plan.Fps);
    }

    [Theory]
    [InlineData(60, 100, 1440)]
    [InlineData(60, 250, 2160)]
    [InlineData(300, 500, 1440)]
    public void Plan_UsesBigLimitsForABiggerPicture(double seconds, int megabytes, int height)
    {
        var plan = SizeTarget.Plan(Clip(seconds, 3840, 2160), SizeTarget.Bytes(megabytes))!;
        Assert.Equal(height, plan.Height);
        Assert.InRange((plan.VideoKbps + plan.AudioKbps) * 1000.0 / 8 * seconds, 1, SizeTarget.Bytes(megabytes));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(45)]
    [InlineData(200)]
    public void Plan_StaysUnderTheLimitOnPaper(double seconds)
    {
        var plan = SizeTarget.Plan(Clip(seconds), SizeTarget.Bytes(10))!;
        var bytes = (plan.VideoKbps + plan.AudioKbps) * 1000.0 / 8 * seconds;
        Assert.InRange(bytes, 1, 10_000_000);
    }

    [Fact]
    public void Plan_WorksFromTheShortSide_NeverEnlarges_AndKeepsDimensionsEven()
    {
        var vertical = SizeTarget.Plan(Clip(30, 1080, 1920), SizeTarget.Bytes(10))!;
        Assert.Equal((720, 1280), (vertical.Width, vertical.Height));

        var small = SizeTarget.Plan(Clip(5, 853, 479, 30), SizeTarget.Bytes(50))!;
        Assert.InRange(small.Width, 852, 854);
        Assert.InRange(small.Height, 478, 480);
        Assert.Equal((0, 0), (small.Width % 2, small.Height % 2));
        Assert.Null(small.Fps);

        // A 720p clip with bits for 1080p60 keeps its size and its 60 fps.
        var medium = SizeTarget.Plan(Clip(8, 1280, 720), SizeTarget.Bytes(10))!;
        Assert.Equal((1280, 720, (double?)null), (medium.Width, medium.Height, medium.Fps));
    }

    [Fact]
    public void Plan_AlmostRoundFrameRates_AreKept_And120BecomesSixty()
    {
        Assert.Null(SizeTarget.Plan(Clip(10, fps: 59.94), SizeTarget.Bytes(10))!.Fps);
        Assert.Null(SizeTarget.Plan(Clip(60, fps: 29.97), SizeTarget.Bytes(10))!.Fps);
        Assert.Equal(60, SizeTarget.Plan(Clip(10, fps: 120), SizeTarget.Bytes(10))!.Fps);
    }

    [Fact]
    public void Plan_TooLong_IsRefused_AndTheLongestLengthFits()
    {
        var limit = SizeTarget.Bytes(10);
        var longest = SizeTarget.LongestSeconds(limit, hasAudio: true);
        Assert.NotNull(SizeTarget.Plan(Clip(longest), limit));
        Assert.Null(SizeTarget.Plan(Clip(longest + 2), limit));
        Assert.Null(SizeTarget.Plan(Clip(0), limit));
    }

    [Fact]
    public void AfterMiss_LowersTheBitrate_AndShrinksThePictureOnlyAfterABigMiss()
    {
        var plan = new SizePlan(10_000_000, 2000, 96, 1280, 720, 30);
        var small = SizeTarget.AfterMiss(plan, 10_500_000);
        Assert.Equal((1280, 720), (small.Width, small.Height));
        Assert.InRange(small.VideoKbps, 1700, 1900);

        var big = SizeTarget.AfterMiss(plan, 20_000_000);
        Assert.Equal((906, 510), (big.Width, big.Height));
        Assert.Equal((640, 360), (SizeTarget.AfterMiss(plan, 90_000_000).Width, SizeTarget.AfterMiss(plan, 90_000_000).Height));
    }

    [Fact]
    public void Plan_WithoutSound_SpendsNothingOnIt() => Assert.Equal(0, SizeTarget.Plan(Clip(30, audio: 0), SizeTarget.Bytes(10))!.AudioKbps);
}

public class CompressToSizeTests
{
    private static readonly MediaTools Media = Ffmpeg.Tools;

    // Noise is the hardest thing to compress, so this is the case most likely to overshoot.
    private static string MakeClip(string directory, int seconds)
    {
        var path = Path.Combine(directory, "noisy.mp4");
        string[] args =
        [
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", $"testsrc2=size=1280x720:rate=60:duration={seconds},noise=alls=60:allf=t",
            "-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}", "-f", "lavfi", "-i", $"sine=frequency=880:duration={seconds}",
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "20", "-pix_fmt", "yuv420p", "-c:a", "aac", path,
        ];
        var start = new ProcessStartInfo(Media.FfmpegPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, errors);
        return path;
    }

    [FfmpegFact]
    public async Task Compress_LandsUnderTheLimit_WithOneTrackAndTheWholeLength()
    {
        var directory = TestPaths.NewTempDirectory();
        var source = MakeClip(directory, 8);
        var info = await Media.ProbeAsync(source);
        const long limit = 2_000_000;
        Assert.True(info.SizeBytes > limit);

        var progress = new List<double>();
        var destination = Path.Combine(directory, "small.mp4");
        var result = await Media.CompressToSizeAsync(source, destination, SizeTarget.Plan(info, limit)!, info.DurationSeconds,
            new Recorder(progress), CancellationToken.None);

        Assert.InRange(new FileInfo(destination).Length, limit / 2, limit);
        Assert.InRange(result.DurationSeconds, 7.8, 8.2);
        Assert.Equal(1, result.AudioStreamCount);
        Assert.Equal("h264", result.VideoCodec);
        Assert.Equal(1.0, progress[^1]);
        Assert.Empty(Directory.GetFiles(directory, "*.partial*"));
        Assert.True(File.Exists(source));
    }

    [FfmpegFact]
    public async Task MakeGif_GivesAnAnimatedGifAtTheChosenSize()
    {
        var directory = TestPaths.NewTempDirectory();
        var source = MakeClip(directory, 3);
        var progress = new List<double>();
        var destination = Path.Combine(directory, "clip.gif");

        var result = await Media.MakeGifAsync(source, destination, GifSize.All[0], 3, new Recorder(progress), CancellationToken.None);

        Assert.Equal("gif", result.VideoCodec);
        Assert.Equal(360, result.Height);
        Assert.InRange(result.DurationSeconds, 2.7, 3.3);
        Assert.Equal(0, result.AudioStreamCount);
        Assert.Equal(1.0, progress[^1]);
        Assert.Empty(Directory.GetFiles(directory, "*.partial*"));
    }

    [FfmpegFact]
    public async Task MakeGif_OfALongClip_KeepsOnlyItsEnd()
    {
        var directory = TestPaths.NewTempDirectory();
        var source = MakeClip(directory, GifSize.MaxSeconds + 4);

        var result = await Media.MakeGifAsync(source, Path.Combine(directory, "clip.gif"), GifSize.All[0], GifSize.MaxSeconds + 4, null, CancellationToken.None);

        Assert.InRange(result.DurationSeconds, GifSize.MaxSeconds - 0.5, GifSize.MaxSeconds + 0.5);
    }

    [FfmpegFact]
    public async Task Compress_WhenItCantFit_FailsAndLeavesNoFile()
    {
        var directory = TestPaths.NewTempDirectory();
        var source = MakeClip(directory, 3);
        var destination = Path.Combine(directory, "small.mp4");
        // A plan nobody would make: full size in 40 KB. Sound alone nearly fills it.
        var plan = new SizePlan(40_000, 100, 128, 1280, 720, null);
        await Assert.ThrowsAsync<MediaToolException>(() => Media.CompressToSizeAsync(source, destination, plan, 3, null, CancellationToken.None));
        Assert.Equal(["noisy.mp4"], Directory.GetFiles(directory).Select(Path.GetFileName));
    }

    [FfmpegFact]
    public async Task Compress_Stopped_LeavesNoFile()
    {
        var directory = TestPaths.NewTempDirectory();
        var source = MakeClip(directory, 8);
        var info = await Media.ProbeAsync(source);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Media.CompressToSizeAsync(source, Path.Combine(directory, "small.mp4"),
            SizeTarget.Plan(info, 2_000_000)!, info.DurationSeconds, null, cancel.Token));
        Assert.Equal(["noisy.mp4"], Directory.GetFiles(directory).Select(Path.GetFileName));
    }

    // Progress<T> posts to the thread pool, which can reorder reports.
    private sealed class Recorder(List<double> values) : IProgress<double>
    {
        public void Report(double value) => values.Add(value);
    }
}

public class SecondClipTests
{
    [Fact]
    public void Buffer_CountsTheSecondLength_OnlyWhenItsShortcutIsSet()
    {
        var settings = new AppSettings { Replay = new ReplaySettings { ClipSeconds = 30, ExtensionWindowSeconds = 60, SecondClipSeconds = 300 } };
        Assert.Equal(60, ReplayMath.BufferSeconds(settings));
        Assert.Equal(300, ReplayMath.BufferSeconds(settings with { Hotkeys = settings.Hotkeys with { SaveReplaySecond = "Alt+F5" } }));
    }

    [Theory]
    [InlineData(30, 120, 90)]
    [InlineData(15, 120, 105)] // the second shortcut's shorter clip reaches just as far back
    [InlineData(120, 120, 15)]
    public void Extension_ReachesBackOverTheWholeWindow(double saved, int window, double extra) =>
        Assert.Equal(extra, ReplayMath.ExtensionSeconds(saved, window));

    [Fact]
    public void Presses_JoinWithinTheWindow_UnlessTheEarlierSaveFailed()
    {
        var now = new DateTime(2026, 12, 12, 20, 0, 0, DateTimeKind.Utc);
        Assert.True(ReplaySaveCoordinator.Joins(now, now.AddSeconds(1), failed: false));
        Assert.False(ReplaySaveCoordinator.Joins(now, now.AddSeconds(1), failed: true));
        Assert.False(ReplaySaveCoordinator.Joins(now, now.AddSeconds(2), failed: false));
    }

    [Fact]
    public void Dump_IsSharedPerLength_AndPathsIgnoreCase()
    {
        Assert.Equal(new ReplaySaveCoordinator.DumpKey(@"C:\t\Replay.mkv", 30), new ReplaySaveCoordinator.DumpKey(@"c:\T\replay.mkv", 30));
        Assert.NotEqual(new ReplaySaveCoordinator.DumpKey(@"C:\t\Replay.mkv", 30), new ReplaySaveCoordinator.DumpKey(@"C:\t\Replay.mkv", 15));
    }
}

public class DateRangeTests
{
    private static readonly DateOnly Today = new(2026, 12, 12);

    // UTC-5, one hour ahead in summer. Clocks change at midnight on purpose: that day has no 0:00.
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(-5), "test", "test", "test summer",
    [
        TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2020, 1, 1), new DateTime(2030, 12, 31), TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 0, 0, 0), 3, 8),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1)),
    ]);

    private static DateTime Utc(int month, int day, int hour) => new(2026, month, day, hour, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Presets_StartAtLocalMidnight()
    {
        Assert.Equal((null, null), DateRange.Resolve(DateFilter.AnyTime, Today, Zone));
        Assert.Equal((Utc(12, 12, 5), null), DateRange.Resolve(DateFilter.Today, Today, Zone));
        Assert.Equal((Utc(12, 11, 5), Utc(12, 12, 5)), DateRange.Resolve(DateFilter.Yesterday, Today, Zone));
        Assert.Equal((Utc(12, 6, 5), null), DateRange.Resolve(DateFilter.Last7Days, Today, Zone));
        Assert.Equal((Utc(11, 13, 5), null), DateRange.Resolve(DateFilter.Last30Days, Today, Zone));
    }

    [Fact]
    public void Custom_IncludesTheLastDay_AndAcceptsOpenOrReversedEnds()
    {
        var (first, last) = (new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 3));
        var expected = ((DateTime?)Utc(12, 1, 5), (DateTime?)Utc(12, 4, 5));
        Assert.Equal(expected, DateRange.Resolve(DateFilter.Custom, Today, Zone, first, last));
        Assert.Equal(expected, DateRange.Resolve(DateFilter.Custom, Today, Zone, last, first));
        Assert.Equal((Utc(12, 1, 5), null), DateRange.Resolve(DateFilter.Custom, Today, Zone, first));
        Assert.Equal((null, Utc(12, 4, 5)), DateRange.Resolve(DateFilter.Custom, Today, Zone, null, last));
    }

    [Fact]
    public void DaysWhenClocksChange_AreShorterOrLonger()
    {
        // Mar 8 has no midnight, so it starts at 1:00 summer time.
        var spring = DateRange.Resolve(DateFilter.Yesterday, new DateOnly(2026, 3, 9), Zone);
        Assert.Equal((Utc(3, 8, 5), Utc(3, 9, 4)), spring);
        var autumn = DateRange.Resolve(DateFilter.Yesterday, new DateOnly(2026, 11, 2), Zone);
        Assert.Equal(TimeSpan.FromHours(25), autumn.ToUtc - autumn.FromUtc);
    }

    [Fact]
    public void Query_UsesTheRange()
    {
        var database = new Database(Path.Combine(TestPaths.NewTempDirectory(), "library.db"));
        database.Initialize();
        var repository = new ClipRepository(database);
        foreach (var (id, at) in new[] { ("before", Utc(12, 11, 4)), ("first", Utc(12, 11, 5)), ("after", Utc(12, 12, 5)) })
            repository.Upsert(new ClipRecord { Id = id, FilePath = $@"C:\clips\{id}.mp4", CreatedUtc = at });
        var (from, to) = DateRange.Resolve(DateFilter.Yesterday, Today, Zone);
        Assert.Equal(["first"], repository.Query(new ClipQuery { FromUtc = from, ToUtc = to }).Select(c => c.Id));
    }
}

public class ChangeTagsTests
{
    [Fact]
    public void ChangeTags_TouchesOnlyTheNamedTags()
    {
        var database = new Database(Path.Combine(TestPaths.NewTempDirectory(), "library.db"));
        database.Initialize();
        var repository = new ClipRepository(database);
        ClipRecord Clip(string id, params string[] tags) => new()
        {
            Id = id, FilePath = $@"C:\clips\{id}.mp4", CreatedUtc = DateTime.UtcNow, Notes = "note " + id, Tags = tags,
        };
        repository.Upsert(Clip("a", "ace", "old"));
        repository.Upsert(Clip("b", "funny"));
        repository.Upsert(Clip("c", "old"));

        repository.ChangeTags(["a", "b", "deleted-meanwhile"], ["Win", " ace ", ""], ["OLD"]);

        Assert.Equal(["ace", "Win"], repository.Get("a")!.Tags.Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(["ace", "funny", "Win"], repository.Get("b")!.Tags.Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(["old"], repository.Get("c")!.Tags);
        Assert.Equal("note a", repository.Get("a")!.Notes);
    }
}

public class SettingsBackupTests
{
    private static readonly DateTime Now = new(2026, 12, 12, 18, 0, 0, DateTimeKind.Utc);

    private static string Write(string text)
    {
        var path = Path.Combine(TestPaths.NewTempDirectory(), "backup.json");
        File.WriteAllText(path, text);
        return path;
    }

    private static string Valid(Action<JsonObject>? change = null)
    {
        var path = Write("");
        SettingsBackup.Write(path, new AppSettings(), [], Now);
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        change?.Invoke(json);
        File.WriteAllText(path, json.ToJsonString());
        return path;
    }

    [Fact]
    public void WriteThenRead_KeepsSettingsAndProfiles()
    {
        var (settings, _) = SettingsValidator.Validate(new AppSettings
        {
            Replay = new ReplaySettings { ClipSeconds = 45, SecondClipSeconds = 90 },
            Hotkeys = new HotkeySettings { SaveReplaySecond = "Alt+F5" },
            Sessions = new SessionSettings { AutoRecord = true, BookmarkBeforeSeconds = 40 },
        });
        var profile = GameProfile.Create("Apex", ["r5apex.exe"]) with { Overrides = new ProfileOverrides { ClipSeconds = 60 } };
        var path = Path.Combine(TestPaths.NewTempDirectory(), "backup.json");
        SettingsBackup.Write(path, settings, [profile], Now);

        var read = SettingsBackup.Read(path);
        Assert.Equal(settings.Replay, read.Settings.Replay);
        Assert.Equal(settings.Hotkeys, read.Settings.Hotkeys);
        Assert.Equal(settings.Sessions, read.Settings.Sessions);
        Assert.Equal([profile], read.Profiles);
        Assert.Equal(Now, read.CreatedUtc);
        Assert.Empty(read.Notes);
        Assert.Equal(["backup.json"], Directory.GetFiles(Path.GetDirectoryName(path)!).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"kind":"clipforge-settings-backup","version":1}""")]
    [InlineData("""{"kind":"clipforge-profile","version":1,"settings":{},"profiles":[]}""")]
    [InlineData("""{"kind":"clipforge-settings-backup","version":1,"settings":{"replay":null},"profiles":[]}""")]
    [InlineData("""{"kind":"clipforge-settings-backup","version":1,"settings":{},"profiles":[null]}""")]
    public void Read_RefusesOtherAndDamagedFiles(string text)
    {
        var path = Write(text);
        Assert.Contains("isn't a ClipForge settings backup", Assert.Throws<InvalidDataException>(() => SettingsBackup.Read(path)).Message);
    }

    [Fact]
    public void Read_RefusesNewerFiles()
    {
        Assert.Contains("newer version", Assert.Throws<InvalidDataException>(() => SettingsBackup.Read(Valid(j => j["version"] = 99))).Message);
        Assert.Contains("newer version", Assert.Throws<InvalidDataException>(() =>
            SettingsBackup.Read(Valid(j => j["settings"]!["schemaVersion"] = 99))).Message);
    }

    [Fact]
    public void Read_CorrectsValuesOutOfRange_AndSaysSo()
    {
        var read = SettingsBackup.Read(Valid(j => j["settings"]!["replay"]!["secondClipSeconds"] = 1));
        Assert.Equal(5, read.Settings.Replay.SecondClipSeconds);
        Assert.NotEmpty(read.Notes);
    }

    [Fact]
    public void Read_GivesDuplicateProfilesTheirOwnIds()
    {
        var path = Path.Combine(TestPaths.NewTempDirectory(), "backup.json");
        var profile = GameProfile.Create("Apex", ["r5apex.exe"]);
        SettingsBackup.Write(path, new AppSettings(), [profile, profile with { Name = "Copy" }], Now);
        Assert.Equal(2, SettingsBackup.Read(path).Profiles.Select(p => p.Id).Distinct().Count());
    }

    [Fact]
    public void SettingsFromBeforeThisVersion_LoadWithTheOldBehavior()
    {
        var path = Write("""{"schemaVersion":2,"replay":{"clipSeconds":45},"general":{"firstRunCompleted":true}}""");
        var settings = new SettingsStore(path).Load().Settings;
        Assert.Equal(45, settings.Replay.ClipSeconds);
        Assert.Equal("", settings.Hotkeys.SaveReplaySecond);
        Assert.Equal((20, 10, false), (settings.Sessions.BookmarkBeforeSeconds, settings.Sessions.BookmarkAfterSeconds, settings.Sessions.AutoRecord));
    }
}

public class AutoRecordPolicyTests
{
    private readonly AutoRecordPolicy _policy = new();
    private readonly HashSet<string> _running = ["game.exe"];
    private DateTime _now = new(2026, 12, 12, 20, 0, 0, DateTimeKind.Utc);
    private bool _recording;

    private AutoRecordAction Tick(string? game = "game.exe", bool enabled = true, bool settled = true, bool space = true)
    {
        _now += TimeSpan.FromSeconds(2);
        var action = _policy.Next(new AutoRecordState(_now, enabled, game, _recording, settled, space), _running.Contains);
        if (action is AutoRecordAction.Start or AutoRecordAction.Stop)
            _recording = action == AutoRecordAction.Start;
        return action;
    }

    private List<AutoRecordAction> Ticks(int count, string? game = "game.exe", bool enabled = true, bool settled = true, bool space = true) =>
        Enumerable.Range(0, count).Select(_ => Tick(game, enabled, settled, space)).Where(a => a != AutoRecordAction.None).ToList();

    [Fact]
    public void RecordsAGame_FromAFewSecondsIn_UntilItCloses()
    {
        Assert.Empty(Ticks(3));
        Assert.Equal([AutoRecordAction.Start], Ticks(10));
        _running.Clear();
        Assert.Empty(Ticks(5, game: null));
        Assert.Equal([AutoRecordAction.Stop], Ticks(5, game: null));
    }

    [Fact]
    public void KeepsRecording_WhenTheHookLetsGoButTheGameStillRuns()
    {
        Ticks(6);
        Assert.Empty(Ticks(30, game: null));
        Assert.True(_recording);
    }

    [Fact]
    public void KeepsRecording_WhenTheGameRestartsQuickly()
    {
        Ticks(6);
        _running.Clear();
        Ticks(3, game: null);
        _running.Add("game.exe");
        Assert.Empty(Ticks(20));
        Assert.True(_recording);
    }

    [Fact]
    public void StoppedByTheUser_StaysStopped_UntilTheGameClosed()
    {
        Ticks(6);
        _recording = false;
        Assert.Empty(Ticks(30));
        _running.Clear();
        Ticks(2, game: null);
        _running.Add("game.exe");
        Assert.Equal([AutoRecordAction.Start], Ticks(10));
    }

    [Fact]
    public void StartedByTheUser_IsNeverStoppedOrRestarted()
    {
        _recording = true;
        Assert.Empty(Ticks(10));
        _running.Clear();
        Assert.Empty(Ticks(10, game: null));
        Assert.True(_recording);

        _running.Add("game.exe");
        Ticks(1);
        _recording = false;
        Assert.Empty(Ticks(10));
    }

    [Fact]
    public void EngineRestart_RecordsTheSameGameAgain()
    {
        Ticks(6);
        _recording = false;
        _policy.RecordingInterrupted();
        Assert.Equal([AutoRecordAction.Start], Ticks(10));
    }

    [Fact]
    public void DoesNothing_WhileOff_WithoutAGame_OrBeforeTheProfileSettled()
    {
        Assert.Empty(Ticks(10, enabled: false));
        Assert.Empty(Ticks(10, game: null));
        Assert.Empty(Ticks(10, settled: false));
        Assert.Equal([AutoRecordAction.Start], Ticks(10));
    }

    [Fact]
    public void LowSpace_IsReportedOncePerGame() => Assert.Equal([AutoRecordAction.SkippedForSpace], Ticks(30, space: false));
}
