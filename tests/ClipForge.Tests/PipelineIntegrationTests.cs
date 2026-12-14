using System.Diagnostics;
using ClipForge.Core.Editing;
using ClipForge.Core.Library;
using ClipForge.Core.Media;
using ClipForge.Data;

namespace ClipForge.Tests;

/// <summary>
/// Runs the real save/extend pipeline against ffmpeg-generated media shaped
/// like an engine dump (H.264 1 s GOP, 4 AAC tracks, MKV). Skips when ffmpeg
/// isn't installed so the unit suite still runs anywhere.
/// </summary>
public class PipelineIntegrationTests
{
    private static readonly MediaTools Media = Ffmpeg.Tools;

    private static ClipSavePipeline NewPipeline(string root, ClipRepository repository) =>
        new(Media!, repository, new ClipLibrary(repository, new EditProjectStore(Path.Combine(root, "edits")), Path.Combine(root, "thumbs"), Media, File.Delete));

    internal static string MakeDump(string directory, int seconds)
    {
        var path = Path.Combine(directory, $"replay_{seconds}s.mkv");
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", $"testsrc2=size=640x360:rate=30:duration={seconds}" };
        for (var i = 0; i < 4; i++)
            args.AddRange(["-f", "lavfi", "-i", $"sine=frequency={300 + i * 100}:duration={seconds}"]);
        args.AddRange(["-map", "0:v"]);
        for (var i = 1; i <= 4; i++)
            args.AddRange(["-map", $"{i}:a"]);
        args.AddRange(["-c:v", "libx264", "-preset", "ultrafast", "-g", "30", "-c:a", "aac", path]);

        var info = new ProcessStartInfo(Media.FfmpegPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        args.ForEach(info.ArgumentList.Add);
        using var process = Process.Start(info)!;
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return path;
    }

    [FfmpegFact]
    public async Task SaveThenExtend_ProducesTwoValidClipsAndKeepsOriginal()
    {
        var root = TestPaths.NewTempDirectory();
        var database = new Database(Path.Combine(root, "library.db"));
        database.Initialize();
        var repository = new ClipRepository(database);
        var pipeline = NewPipeline(root, repository);
        var dump = MakeDump(root, 40);
        var library = Path.Combine(root, "Clips");
        string[] names = ["Everything", "Game", "Microphone", "Everything else"];

        var saved = await pipeline.SaveAsync(new SaveRequest(dump, 15, "Test Game", new DateTime(2026, 12, 10, 21, 0, 0), library, "{game}\\{date}",
            TrackTitles: names));
        Assert.Equal(names, (await Media.ProbeAsync(saved.Clip.FilePath)).AudioTitles);

        Assert.False(saved.IsShorterThanRequested);
        Assert.Equal(ClipStatus.Ready, saved.Clip.Status);
        Assert.InRange(saved.Clip.DurationSeconds, 14, 17); // keyframe-aligned cut
        Assert.Equal(4, saved.Clip.AudioTracks);
        Assert.True(File.Exists(saved.Clip.FilePath));
        Assert.True(File.Exists(saved.Clip.ThumbnailPath));
        Assert.Contains(Path.Combine("Clips", "Test Game", "2026-12-10"), saved.Clip.FilePath);

        var extended = await pipeline.ExtendAsync(saved.Clip, 15);
        Assert.Equal(names, (await Media.ProbeAsync(extended.Clip.FilePath)).AudioTitles);
        Assert.InRange(extended.Clip.DurationSeconds, 29, 32);
        Assert.Equal(saved.Clip.Id, extended.Clip.ParentId);
        Assert.True(File.Exists(saved.Clip.FilePath)); // original preserved

        var tooFar = await pipeline.ExtendAsync(saved.Clip, 600);
        Assert.True(tooFar.IsShorterThanRequested);
        Assert.InRange(tooFar.Clip.DurationSeconds, 39, 41);

        Assert.Empty(Directory.GetFiles(library, "*.partial.*", SearchOption.AllDirectories));
        Assert.Equal(3, repository.All().Count(c => c.Status == ClipStatus.Ready));
    }

    [FfmpegFact]
    public async Task Save_WhenDumpShorterThanRequested_KeepsEverythingAndSaysSo()
    {
        var root = TestPaths.NewTempDirectory();
        var database = new Database(Path.Combine(root, "library.db"));
        database.Initialize();
        var pipeline = NewPipeline(root, new ClipRepository(database));

        var result = await pipeline.SaveAsync(new SaveRequest(MakeDump(root, 6), 30, null, DateTime.Now, Path.Combine(root, "Clips"), "{game}"));

        Assert.True(result.IsShorterThanRequested);
        Assert.InRange(result.Clip.DurationSeconds, 5.5, 6.5);
        Assert.Equal("Desktop", result.Clip.Game);
    }

    [FfmpegFact]
    public async Task PlayableExcerpt_WhenItsFileWasCleanedUp_IsMadeAgain()
    {
        var root = TestPaths.NewTempDirectory();
        var recording = MakeDump(root, 6);
        var playable = new ClipForge.App.Services.PlayableMedia(Path.Combine(root, "cache"), Media);
        var first = await playable.GetExcerptAsync(recording, 1, 2);
        File.Delete(first);

        Assert.True(File.Exists(await playable.GetExcerptAsync(recording, 1, 2)));
    }

    [FfmpegFact]
    public async Task Scan_WhenAFolderCannotBeOpened_AddsTheRest()
    {
        var root = TestPaths.NewTempDirectory();
        var database = new Database(Path.Combine(root, "library.db"));
        database.Initialize();
        var repository = new ClipRepository(database);
        var library = Path.Combine(root, "Clips");
        var locked = Directory.CreateDirectory(Path.Combine(library, "A locked")).FullName;
        var open = Directory.CreateDirectory(Path.Combine(library, "B open")).FullName;
        var clip = MakeDump(open, 3);
        File.SetAttributes(clip, FileAttributes.Hidden); // still found, as before
        static void Access(string change, string folder) =>
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("icacls", $"\"{folder}\" {change}") { RedirectStandardOutput = true })!.WaitForExit();
        Access("/deny *S-1-1-0:(RD)", locked);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFiles(locked));

            var result = await new ClipLibrary(repository, new ClipForge.Core.Editing.EditProjectStore(Path.Combine(root, "edits")), Path.Combine(root, "thumbnails"), Media, File.Delete).ScanAsync(library);

            Assert.Equal(1, result.Added);
            Assert.NotNull(repository.GetByPath(clip));
        }
        finally
        {
            Access("/remove:d *S-1-1-0", locked);
        }
    }

    /// <summary>Everything a test has made so far is from before this.</summary>
    private static DateTime NextStart => DateTime.UtcNow.AddSeconds(5);

    [FfmpegFact]
    public async Task RecoverInterrupted_LeavesASaveOfThisRunAlone()
    {
        var root = TestPaths.NewTempDirectory();
        var database = new Database(Path.Combine(root, "library.db"));
        database.Initialize();
        var repository = new ClipRepository(database);
        var library = Path.Combine(root, "Clips");
        Directory.CreateDirectory(library);
        var started = DateTime.UtcNow.AddSeconds(-5);
        repository.Upsert(new ClipRecord { Id = "saving", FilePath = Path.Combine(library, "now.mp4"), Status = ClipStatus.Processing, CreatedUtc = DateTime.UtcNow });
        var partial = Path.Combine(library, "now.partial.mp4");
        File.WriteAllText(partial, "half");

        Assert.Equal(0, await NewPipeline(root, repository).RecoverInterrupted(library, started));

        Assert.NotNull(repository.Get("saving"));
        Assert.True(File.Exists(partial));
    }

    [FfmpegFact]
    public async Task RecoverInterrupted_ResolvesProcessingRowsAndPartials()
    {
        var root = TestPaths.NewTempDirectory();
        var database = new Database(Path.Combine(root, "library.db"));
        database.Initialize();
        var repository = new ClipRepository(database);
        var pipeline = NewPipeline(root, repository);
        var library = Path.Combine(root, "Clips");
        Directory.CreateDirectory(library);

        var good = MakeDump(library, 3);
        repository.Upsert(new ClipRecord { Id = "done", FilePath = good, Status = ClipStatus.Processing, CreatedUtc = DateTime.UtcNow });
        repository.Upsert(new ClipRecord { Id = "lost", FilePath = Path.Combine(library, "never.mp4"), Status = ClipStatus.Processing, CreatedUtc = DateTime.UtcNow });
        var exports = Directory.CreateDirectory(Path.Combine(library, "Exports")).FullName;
        string[] ours =
        [
            Path.Combine(library, "never.partial.mp4"), // of an interrupted save, whatever its name
            Path.Combine(library, "Game 2026-12-10 19-02-41 bookmark.partial.mp4"),
            Path.Combine(exports, "My edit picture.partial.mp4"),
        ];
        var theirs = Path.Combine(library, "holiday.partial.mp4");
        foreach (var file in ours.Append(theirs))
            File.WriteAllText(file, "half");

        Assert.Equal(2, await pipeline.RecoverInterrupted(library, NextStart));
        Assert.Equal(ClipStatus.Recovered, repository.Get("done")!.Status);
        Assert.Null(repository.Get("lost"));
        Assert.DoesNotContain(ours, File.Exists);
        Assert.True(File.Exists(theirs));
        Assert.True(File.Exists(good));
    }

    [FfmpegFact]
    public async Task RecoverInterrupted_WhenTheDumpIsStillThere_CutsTheClipAgain()
    {
        var root = TestPaths.NewTempDirectory();
        var database = new Database(Path.Combine(root, "library.db"));
        database.Initialize();
        var repository = new ClipRepository(database);
        var library = Path.Combine(root, "Clips");
        // What a crash during the cut leaves: the row with the planned length, the dump, and no finished file.
        repository.Upsert(new ClipRecord
        {
            Id = "cut-off", FilePath = Path.Combine(library, "Game", "moment.mp4"), Title = "moment", Game = "Game", Status = ClipStatus.Processing,
            CreatedUtc = DateTime.UtcNow, SourceDumpPath = MakeDump(root, 20), DumpDurationSeconds = 20, DurationSeconds = 8,
        });

        Assert.Equal(1, await NewPipeline(root, repository).RecoverInterrupted(library, NextStart));

        var clip = repository.Get("cut-off")!;
        Assert.Equal(ClipStatus.Recovered, clip.Status);
        Assert.InRange((await Media.ProbeAsync(clip.FilePath)).DurationSeconds, 7, 10);
        Assert.True(File.Exists(clip.ThumbnailPath));
    }

    [FfmpegFact]
    public async Task RecoverInterrupted_WhenTheClipCannotBeCutYet_KeepsTheEntryForNextTime()
    {
        var root = TestPaths.NewTempDirectory();
        var database = new Database(Path.Combine(root, "library.db"));
        database.Initialize();
        var repository = new ClipRepository(database);
        // A file where the game's folder should go, so nothing can be written there.
        var blocked = Path.Combine(root, "Clips");
        File.WriteAllText(blocked, "");
        repository.Upsert(new ClipRecord
        {
            Id = "waiting", FilePath = Path.Combine(blocked, "moment.mp4"), Status = ClipStatus.Processing, CreatedUtc = DateTime.UtcNow,
            SourceDumpPath = MakeDump(root, 6), DumpDurationSeconds = 6, DurationSeconds = 5,
        });

        await NewPipeline(root, repository).RecoverInterrupted(blocked, NextStart);

        Assert.Equal(ClipStatus.Processing, repository.Get("waiting")!.Status);
    }

    [Fact]
    public void PruneDumpCache_OnlyRemovesOldMkvFiles()
    {
        var cache = TestPaths.NewTempDirectory();
        var old = Path.Combine(cache, "old.mkv");
        var fresh = Path.Combine(cache, "fresh.mkv");
        var other = Path.Combine(cache, "keep.txt");
        File.WriteAllText(old, "");
        File.WriteAllText(fresh, "");
        File.WriteAllText(other, "");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddHours(-2));

        Assert.Equal(1, ClipSavePipeline.PruneDumpCache(cache, TimeSpan.FromMinutes(15), DateTime.UtcNow));
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(other));
    }
}
