using ClipForge.Core.Hotkeys;
using ClipForge.Core.Library;
using ClipForge.Core.Media;
using ClipForge.Core.Replay;
using ClipForge.Core.Settings;
using ClipForge.Core.Storage;

namespace ClipForge.Tests;

public class SettingsTests
{
    [Fact]
    public void Validate_ClampsOutOfRangeValues_AndReportsCorrections()
    {
        var input = new AppSettings
        {
            Replay = new ReplaySettings { ClipSeconds = 1, MaxBufferMegabytes = 1 },
            Video = new VideoSettings { Fps = 75, OutputWidth = 1921 },
            Encoder = new EncoderSettings { BitrateKbps = 10, Preset = "turbo" },
        };

        var (settings, corrections) = SettingsValidator.Validate(input);

        Assert.Equal(5, settings.Replay.ClipSeconds);
        Assert.Equal(128, settings.Replay.MaxBufferMegabytes);
        Assert.Equal(60, settings.Video.Fps);
        Assert.Equal(1920, settings.Video.OutputWidth);
        Assert.Equal(1000, settings.Encoder.BitrateKbps);
        Assert.Equal("balanced", settings.Encoder.Preset);
        Assert.NotEmpty(corrections);
    }

    [Fact]
    public void Validate_LeavesDefaultsUntouched()
    {
        var (_, corrections) = SettingsValidator.Validate(new AppSettings());
        Assert.Empty(corrections);
    }

    [Fact]
    public void Store_RoundTripsAndQuarantinesCorruptFile()
    {
        var directory = TestPaths.NewTempDirectory();
        var store = new SettingsStore(Path.Combine(directory, "settings.json"));
        var settings = new AppSettings { Replay = new ReplaySettings { ClipSeconds = 60 } };

        store.Save(settings);
        store.Save(settings with { Hotkeys = new HotkeySettings { SaveReplay = "Ctrl+F5" } });
        var loaded = store.Load();
        Assert.Equal(60, loaded.Settings.Replay.ClipSeconds);
        Assert.Equal("Ctrl+F5", loaded.Settings.Hotkeys.SaveReplay);
        Assert.True(File.Exists(store.SettingsPath + ".bak"));

        File.WriteAllText(store.SettingsPath, "{ not json");
        var recovered = store.Load();
        Assert.Equal(60, recovered.Settings.Replay.ClipSeconds); // from the copy before the last change
        Assert.Single(recovered.Notes);
        Assert.Single(Directory.GetFiles(directory, "settings.corrupt-*.json"));
    }

    [Fact]
    public void Load_WhenTheCopyIsDamagedToo_UsesDefaults()
    {
        var store = new SettingsStore(Path.Combine(TestPaths.NewTempDirectory(), "settings.json"));
        File.WriteAllText(store.SettingsPath, "{ not json");
        File.WriteAllText(store.SettingsPath + ".bak", "neither is this");

        var loaded = store.Load();

        Assert.Equal(new AppSettings().Replay.ClipSeconds, loaded.Settings.Replay.ClipSeconds);
        Assert.Contains("defaults", Assert.Single(loaded.Notes));
    }

    [Fact]
    public async Task Load_WhenTheFileIsBusyForAMoment_WaitsForIt()
    {
        var store = new SettingsStore(Path.Combine(TestPaths.NewTempDirectory(), "settings.json"));
        store.Save(new AppSettings { Replay = new ReplaySettings { ClipSeconds = 45 } });
        var busy = new FileStream(store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None);
        var loading = Task.Run(store.Load);
        await Task.Delay(250);
        await busy.DisposeAsync();

        var loaded = await loading;

        Assert.Equal(45, loaded.Settings.Replay.ClipSeconds);
        Assert.Empty(loaded.Notes);
    }

    [Fact]
    public void Load_WhenTheFileStaysBusy_UsesTheCopyAndLeavesTheFileAlone()
    {
        var directory = TestPaths.NewTempDirectory();
        var store = new SettingsStore(Path.Combine(directory, "settings.json"));
        store.Save(new AppSettings { Replay = new ReplaySettings { ClipSeconds = 45 } });
        store.Save(new AppSettings { Replay = new ReplaySettings { ClipSeconds = 50 } });
        using var busy = new FileStream(store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None);

        var loaded = store.Load();

        Assert.Equal(45, loaded.Settings.Replay.ClipSeconds);
        Assert.Single(loaded.Notes);
        Assert.True(File.Exists(store.SettingsPath));
        Assert.Empty(Directory.GetFiles(directory, "settings.corrupt-*"));
    }

    [Theory]
    [InlineData("Clips", "", 1)]
    [InlineData(@"\Clips", "", 1)]
    [InlineData("D:Clips", "", 1)]
    [InlineData(@" D:\Clips ", @"D:\Clips", 0)]
    [InlineData(@"\\server\share\Clips", @"\\server\share\Clips", 0)]
    [InlineData("", "", 0)]
    public void Validate_TakesOnlyAFullClipsFolder(string typed, string used, int corrections)
    {
        var (settings, notes) = SettingsValidator.Validate(new AppSettings { Storage = new StorageSettings { LibraryRoot = typed } });

        Assert.Equal(used, settings.Storage.LibraryRoot);
        Assert.Equal(corrections, notes.Count);
    }
}

public class ReplayMathTests
{
    [Fact]
    public void BufferSeconds_IsMaxOfClipAndExtensionWindow()
    {
        Assert.Equal(120, ReplayMath.BufferSeconds(new ReplaySettings { ClipSeconds = 30, ExtensionWindowSeconds = 120 }));
        Assert.Equal(180, ReplayMath.BufferSeconds(new ReplaySettings { ClipSeconds = 180, ExtensionWindowSeconds = 120 }));
    }

    [Theory]
    [InlineData(120, 30, 90)]
    [InlineData(20, 30, 0)] // less history than requested: keep everything
    [InlineData(0, 30, 0)]
    public void TrimStart_KeepsTheLastRequestedSeconds(double dump, double requested, double expected) =>
        Assert.Equal(expected, ReplayMath.TrimStart(dump, requested));

    [Fact]
    public void PlanExtension_ReportsShortfallInsteadOfInventingFootage()
    {
        var plan = ReplayMath.PlanExtension(dumpDurationSeconds: 45, originalClipSeconds: 30, extraSeconds: 60);
        Assert.Equal(45, plan.DurationSeconds);
        Assert.Equal(0, plan.StartOffsetSeconds);
        Assert.True(plan.IsShorterThanRequested);

        var full = ReplayMath.PlanExtension(120, 30, 30);
        Assert.Equal(60, full.DurationSeconds);
        Assert.Equal(60, full.StartOffsetSeconds);
        Assert.False(full.IsShorterThanRequested);
    }

    [Fact]
    public void AchievableBufferSeconds_IsLimitedByMemoryCap()
    {
        var replay = new ReplaySettings { ClipSeconds = 30, ExtensionWindowSeconds = 600, MaxBufferMegabytes = 512 };
        var encoder = new EncoderSettings { BitrateKbps = 40_000, AudioBitrateKbps = 192 };
        var seconds = ReplayMath.AchievableBufferSeconds(replay, encoder);
        Assert.InRange(seconds, 80, 110); // ~5.5 MB/s with overhead
    }
}

public class ClipPathBuilderTests
{
    [Theory]
    [InlineData("..\\..\\Windows", ".._.._Windows")]
    [InlineData("Half-Life: Alyx", "Half-Life_ Alyx")]
    [InlineData("CON", "_CON")]
    [InlineData("  ", "Desktop")]
    [InlineData("..", "Desktop")]
    [InlineData("Game. ", "Game")]
    public void SanitizeSegment_ProducesSafeNames(string raw, string expected) =>
        Assert.Equal(expected, ClipPathBuilder.SanitizeSegment(raw));

    [Fact]
    public void BuildDirectory_StaysUnderRoot_EvenWithHostileGameName()
    {
        var root = TestPaths.NewTempDirectory();
        var directory = ClipPathBuilder.BuildDirectory(root, "{game}\\{date}", "..\\..\\evil", new DateTime(2026, 12, 10, 21, 4, 33));
        Assert.True(ClipPathBuilder.IsUnderRoot(root, directory));
        Assert.EndsWith(Path.Combine(".._.._evil", "2026-12-10"), directory);
    }

    [Fact]
    public void BuildDirectory_RejectsTraversalInPattern()
    {
        var root = TestPaths.NewTempDirectory();
        var directory = ClipPathBuilder.BuildDirectory(root, "..\\{game}", "Game", DateTime.Now);
        Assert.True(ClipPathBuilder.IsUnderRoot(root, directory));
    }

    [Fact]
    public void BuildFileName_UsesGameAndTimestamp()
    {
        var name = ClipPathBuilder.BuildFileName("Valorant", new DateTime(2026, 12, 10, 21, 4, 33), "mp4");
        Assert.Equal("Valorant 2026-12-10 21-04-33.mp4", name);
    }

    [Theory]
    [InlineData("{date}_{game}_{length}", 30.4, null, "2026-12-10_Valorant_30s.mp4")]
    [InlineData("{game} - {length}", null, null, "Valorant.mp4")] // no length known: no dangling dash
    [InlineData("clutch {time}", null, "bookmark", "clutch 21-04-33.mp4")] // the pattern decides; no {kind}, no kind
    [InlineData("{kind} - {game}", 25.0, "highlight", "highlight - Valorant.mp4")]
    [InlineData("{kind} {game}", null, null, "Valorant.mp4")] // a clip has no kind
    [InlineData("{oops}", null, "bookmark", "Valorant 2026-12-10 21-04-33 bookmark.mp4")] // the usual bookmark name
    [InlineData("{length}", null, null, "Valorant 2026-12-10 21-04-33.mp4")] // nothing left: the usual name
    [InlineData("{oops} {game}", null, null, "Valorant 2026-12-10 21-04-33.mp4")] // can't be used: the usual name
    [InlineData("best: {game}?", null, null, "best_ Valorant_.mp4")]
    public void BuildFileName_FollowsThePattern(string pattern, double? length, string? suffix, string expected)
    {
        var name = ClipPathBuilder.BuildFileName("Valorant", new DateTime(2026, 12, 10, 21, 4, 33), "mp4", suffix, pattern, length);
        Assert.Equal(expected, name);
    }

    [Fact]
    public void BuildFileName_WithALongGameName_KeepsTheTime()
    {
        var name = ClipPathBuilder.BuildFileName(new string('x', 120), new DateTime(2026, 12, 10, 21, 4, 33), "mp4");
        Assert.EndsWith(" 2026-12-10 21-04-33.mp4", name);
    }

    [Theory]
    [InlineData("{game} {date} {time}", true)]
    [InlineData("{game} {length}", true)]
    [InlineData("{Game}", false)]
    [InlineData("{game}\\{date}", false)]
    [InlineData("  ", false)]
    public void CheckFileNamePattern_AcceptsOnlyKnownTokens(string pattern, bool fine)
    {
        Assert.Equal(fine, ClipPathBuilder.CheckFileNamePattern(pattern) is null);
    }

    [Fact]
    public void MakeUnique_NeverReturnsAnExistingPath()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\x\a.mp4", @"C:\x\a (2).mp4" };
        Assert.Equal(@"C:\x\a (3).mp4", ClipPathBuilder.MakeUnique(@"C:\x\a.mp4", taken.Contains));
    }
}

public class HotkeyGestureTests
{
    [Theory]
    [InlineData("Alt+F10", HotkeyModifiers.Alt, 0x79)]
    [InlineData("ctrl + alt + o", HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x4F)]
    [InlineData("F9", HotkeyModifiers.None, 0x78)]
    [InlineData("Shift+Num5", HotkeyModifiers.Shift, 0x65)]
    public void TryParse_AcceptsValidGestures(string text, HotkeyModifiers modifiers, int key)
    {
        Assert.True(HotkeyGesture.TryParse(text, out var gesture, out _));
        Assert.Equal(new HotkeyGesture(modifiers, key), gesture);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl+Alt")]
    [InlineData("Ctrl+A+B")]
    [InlineData("Ctrl+Banana")]
    public void TryParse_RejectsInvalidGestures(string text)
    {
        Assert.False(HotkeyGesture.TryParse(text, out _, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Theory]
    [InlineData("End", 0x23)]
    [InlineData("A", 0x41)]
    [InlineData("F9", 0x78)]
    public void TryParse_AllowsKeysOnTheirOwn_WithAWarning(string text, int key)
    {
        Assert.True(HotkeyGesture.TryParse(text, out var gesture, out _));
        Assert.Equal(new HotkeyGesture(HotkeyModifiers.None, key), gesture);
        Assert.Contains(text, gesture!.Warning);
    }

    [Fact]
    public void Warning_IsNullWithAModifier()
    {
        Assert.True(HotkeyGesture.TryParse("Alt+End", out var gesture, out _));
        Assert.Null(gesture!.Warning);
    }

    [Fact]
    public void ToString_RoundTrips()
    {
        Assert.True(HotkeyGesture.TryParse("shift+ctrl+f12", out var gesture, out _));
        Assert.Equal("Ctrl+Shift+F12", gesture!.ToString());
    }
}

public class StoragePolicyTests
{
    private const long Gb = 1024L * 1024 * 1024;
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private static StorageCandidate Clip(string id, int ageDays, long sizeGb = 1, bool isProtected = false, bool favorite = false, bool busy = false) =>
        new(id, $@"C:\clips\{id}.mp4", sizeGb * Gb, Now.AddDays(-ageDays), isProtected, favorite, busy);

    [Fact]
    public void Plan_NeverSelectsProtectedFavouriteOrBusyClips()
    {
        var library = new[]
        {
            Clip("pinned", 100, isProtected: true), Clip("fav", 100, favorite: true), Clip("busy", 100, busy: true),
        };
        var settings = new StorageSettings { RetentionDays = 1, MinFreeSpaceGigabytes = 50 };

        var plan = StoragePolicy.Plan(library, settings, freeBytesOnLibraryDrive: 0, Now);

        Assert.Empty(plan.Deletions);
        Assert.False(plan.CanSatisfyPolicy);
        Assert.NotNull(plan.Warning);
    }

    [Fact]
    public void Plan_DeletesOldestFirst_OnlyAsMuchAsNeeded()
    {
        var library = new[] { Clip("new", 1), Clip("old", 30), Clip("mid", 10) };
        var settings = new StorageSettings { MaxLibraryGigabytes = 2, MinFreeSpaceGigabytes = 1 };

        var plan = StoragePolicy.Plan(library, settings, 100 * Gb, Now);

        Assert.Equal(["old"], plan.Deletions.Select(d => d.Candidate.Id));
        Assert.True(plan.CanSatisfyPolicy);
    }

    [Fact]
    public void Plan_RetentionRemovesOnlyExpiredClips()
    {
        var library = new[] { Clip("a", 40), Clip("b", 5) };
        var plan = StoragePolicy.Plan(library, new StorageSettings { RetentionDays = 30, MinFreeSpaceGigabytes = 1 }, 100 * Gb, Now);
        Assert.Equal(["a"], plan.Deletions.Select(d => d.Candidate.Id));
    }

    [Fact]
    public void Plan_FilesLeftAlone_DoNotCountTowardTheSizeLimit()
    {
        var own = Clip("my own video", 400, sizeGb: 300) with { IsLeftAlone = true };
        var settings = new StorageSettings { MaxLibraryGigabytes = 100, MinFreeSpaceGigabytes = 1 };

        Assert.Empty(StoragePolicy.Plan([own, Clip("a", 10, sizeGb: 50)], settings, 100 * Gb, Now).Deletions);

        var full = StoragePolicy.Plan([own], settings, 0, Now);
        Assert.Empty(full.Deletions);
        Assert.Contains("1 file alone", full.Warning);
    }

    [Fact]
    public void Plan_DoesNothingWhenWithinLimits()
    {
        var plan = StoragePolicy.Plan([Clip("a", 400)], new StorageSettings { MinFreeSpaceGigabytes = 5 }, 100 * Gb, Now);
        Assert.Empty(plan.Deletions);
        Assert.True(plan.CanSatisfyPolicy);
    }
}

public class BookmarkTests
{
    [Fact]
    public void OffsetFor_IsClampedAtZero()
    {
        var start = new DateTime(2026, 12, 10, 20, 0, 0, DateTimeKind.Utc);
        Assert.Equal(0, BookmarkRecord.OffsetFor(start, start.AddMilliseconds(-50)));
        Assert.Equal(90.5, BookmarkRecord.OffsetFor(start, start.AddSeconds(90.5)));
    }

    [Fact]
    public void ClipWindow_StaysInsideRecording()
    {
        var bookmark = new BookmarkRecord("b", "s", 5, DateTime.UtcNow, "", "");
        Assert.Equal((0.0, 15.0), bookmark.ClipWindow(20, 10));
        var late = bookmark with { OffsetSeconds = 100 };
        Assert.Equal((80.0, 103.0), late.ClipWindow(20, 10, recordingLength: 103));
    }
}

public class ExportCommandBuilderTests
{
    private static ExportRequest Request(AspectPreset aspect = AspectPreset.Original) => new()
    {
        Source = @"C:\in.mp4",
        Destination = @"C:\out.mp4",
        StartSeconds = 2,
        EndSeconds = 12,
        Aspect = aspect,
    };

    private static string Graph(List<string> args) => args[args.IndexOf("-filter_complex") + 1];

    [Fact]
    public void Vertical_CropsNineBySixteen_WithoutStretching()
    {
        var args = ExportCommandBuilder.Build(Request(AspectPreset.Vertical));
        var graph = Graph(args);
        Assert.Contains("crop=ih*9/16:ih", graph);
        Assert.Contains("scale=1080:1920", graph);
        Assert.DoesNotContain(";;", graph);
        Assert.False(graph.EndsWith(';'));
        Assert.Equal("10.000", args[args.IndexOf("-t") + 1]);
    }

    [Fact]
    public void BlurredBackground_UsesOverlay()
    {
        var graph = Graph(ExportCommandBuilder.Build(Request(AspectPreset.Vertical) with { Fill = VerticalFill.BlurredBackground }));
        Assert.Contains("boxblur", graph);
        Assert.Contains("overlay", graph);
    }

    [Fact]
    public void RemixTracks_SkipsMutedTracks()
    {
        var request = Request() with { RemixTracks = true, TrackVolumes = [1, 1, 0, 0.5] };
        var graph = Graph(ExportCommandBuilder.Build(request));
        Assert.Contains("[0:a:1]volume=1", graph);
        Assert.DoesNotContain("[0:a:2]", graph);
        Assert.Contains("[0:a:3]volume=0.5", graph);
        Assert.Contains("amix=inputs=2", graph);
    }

    [Fact]
    public void AllTracksMuted_ExportsWithoutAudio()
    {
        var args = ExportCommandBuilder.Build(Request() with { RemixTracks = true, TrackVolumes = [1, 0, 0, 0] });
        Assert.DoesNotContain("-c:a", args);
        Assert.False(Graph(args).EndsWith(';'));
    }

    [Fact]
    public void Caption_EscapesSpecialCharacters()
    {
        var graph = Graph(ExportCommandBuilder.Build(Request() with { Caption = "100% clutch: it's over" }));
        Assert.Contains("100\\% clutch\\: it\u2019s over", graph);
    }
}

internal static class TestPaths
{
    public static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "clipforge-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
