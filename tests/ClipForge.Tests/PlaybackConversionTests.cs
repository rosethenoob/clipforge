using System.Security.Cryptography;
using ClipForge.App.Services;
using ClipForge.Core.Media;

namespace ClipForge.Tests;

/// <summary>AV1 clips play from a converted copy. All videos here are generated.</summary>
public sealed class PlaybackConversionTests
{
    private static readonly MediaTools Media = Ffmpeg.Tools;

    // ---- Rules --------------------------------------------------------------

    [Theory]
    [InlineData("av1", true)]
    [InlineData("AV1", true)]
    [InlineData("h264", false)]
    [InlineData("hevc", false)]
    [InlineData("", false)]
    public void IsNeededFor_OnlyAv1(string codec, bool needed) => Assert.Equal(needed, PlaybackConversion.IsNeededFor(codec));

    [Theory]
    [InlineData(30, false)]
    [InlineData(299.9, false)]
    [InlineData(300, true)]
    [InlineData(3600, true)]
    [InlineData(0, true)] // unknown length
    [InlineData(double.NaN, true)]
    public void AsksFirst_FromFiveMinutesOn(double seconds, bool asks) => Assert.Equal(asks, PlaybackConversion.AsksFirst(seconds));

    [Theory]
    [InlineData(2560, 1440, 2560, 1440)]
    [InlineData(1920, 1080, 1920, 1080)]
    [InlineData(3840, 2160, 2560, 1440)]
    [InlineData(5120, 1440, 4096, 1152)] // as wide as H.264 on a graphics card goes
    [InlineData(1440, 2560, 1440, 2560)] // vertical
    [InlineData(641, 361, 640, 360)]
    [InlineData(0, 0, 0, 0)]
    public void PictureSize_FitsTheEncoder(int width, int height, int expectedWidth, int expectedHeight) =>
        Assert.Equal((expectedWidth, expectedHeight), PlaybackConversion.PictureSize(width, height, 40_000_000));

    [Theory]
    [InlineData(600)]
    [InlineData(3600)]
    [InlineData(4 * 3600)]
    public void Arguments_LongVideo_StaysUnderTheCacheLimit(double seconds)
    {
        var info = new MediaInfo(seconds, 2560, 1440, 60, "av1", 1, 1) { AudioCodec = "aac" };
        foreach (var encoder in new[] { "libx264", "h264_amf", "h264_nvenc", "h264_qsv" })
        {
            var arguments = PlaybackConversion.Arguments("in.mp4", info, encoder);
            var rate = double.Parse(arguments[arguments.IndexOf("-maxrate") + 1], System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange((rate + 192_000) * seconds / 8, 1, 3L * 1024 * 1024 * 1024);
        }
    }

    [Theory]
    [InlineData("aac", "copy")]
    [InlineData("mp3", "copy")]
    [InlineData("flac", "copy")]
    [InlineData("opus", "aac")] // the player refuses it in an MP4
    [InlineData("alac", "aac")]
    public void Arguments_KeepSoundThePlayerCanPlay(string codec, string expected)
    {
        var arguments = PlaybackConversion.Arguments("in.mp4", new MediaInfo(10, 640, 360, 30, "av1", 1, 1) { AudioCodec = codec }, "libx264");
        Assert.Equal(expected, arguments[arguments.IndexOf("-c:a") + 1]);
    }

    // ---- With real files -----------------------------------------------------

    [FfmpegFact]
    public async Task Load_Av1_ConvertsPictureCopiesSoundAndLeavesTheOriginalAlone()
    {
        var (playable, clip, cache) = await SetUpAsync(audioTracks: 3);
        var before = Fingerprint(clip);
        var loader = new PlaybackLoader(playable);
        var steps = new List<PlaybackStep>();
        loader.Changed += () => { lock (steps) steps.Add(loader.Step); };

        await loader.LoadAsync(new PlaybackRequest(clip, "av1", 3, 3));

        Assert.Equal(PlaybackStep.Ready, loader.Step);
        Assert.Contains(PlaybackStep.Converting, steps);
        Assert.StartsWith(cache, loader.File, StringComparison.OrdinalIgnoreCase);
        var made = await Media.ProbeAsync(loader.File!);
        Assert.Equal("h264", made.VideoCodec);
        Assert.Equal(1, made.AudioStreamCount);
        Assert.InRange(made.DurationSeconds, 2.9, 3.1);
        Assert.InRange(made.Fps, 29.5, 30.5);
        Assert.Equal(await SoundHashAsync(clip), await SoundHashAsync(loader.File!)); // the same packets, not encoded again
        Assert.Equal(before, Fingerprint(clip));
        Assert.Equal([loader.File], Directory.GetFiles(cache));

        // The second time it's there at once.
        steps.Clear();
        await loader.LoadAsync(new PlaybackRequest(clip, "av1", 3, 3));
        Assert.DoesNotContain(PlaybackStep.Converting, steps);
    }

    [FfmpegTheory]
    [InlineData("libx264", "h264")]
    [InlineData("libx265", "hevc")]
    public async Task Load_FormatThatPlays_IsNeverConverted(string encoder, string codec)
    {
        var (playable, clip, cache) = await SetUpAsync(encoder: encoder);
        var loader = new PlaybackLoader(playable);

        await loader.LoadAsync(new PlaybackRequest(clip, codec, 1, 3));

        Assert.Equal(clip, loader.File);
        Assert.False(Directory.Exists(cache) && Directory.EnumerateFiles(cache).Any());
    }

    [FfmpegFact]
    public async Task Load_FiveMinutesOrMore_WaitsForTheButton()
    {
        var (playable, clip, cache) = await SetUpAsync();
        var loader = new PlaybackLoader(playable);

        await loader.LoadAsync(new PlaybackRequest(clip, "av1", 1, 300)); // what the Library would say about a long one

        Assert.Equal((PlaybackStep.Asking, "Convert"), (loader.Step, loader.ActionText));
        Assert.Contains("5 minutes", loader.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(cache) && Directory.EnumerateFiles(cache).Any());

        await loader.ActAsync();
        Assert.Equal(PlaybackStep.Ready, loader.Step);
        Assert.True(File.Exists(loader.File));
    }

    [FfmpegFact]
    public async Task Sharing_Av1_StillGetsTheOriginalPicture()
    {
        var (playable, clip, cache) = await SetUpAsync(audioTracks: 2);
        await playable.ConvertAsync(clip, null, null, null, CancellationToken.None);

        var shared = await new ShareCopies(cache + "-share", playable).GetAsync(clip, 2);
        Assert.Equal("av1", (await Media.ProbeAsync(shared)).VideoCodec);
        Assert.Equal(await PictureHashAsync(clip), await PictureHashAsync(shared));

        var (other, single, _) = await SetUpAsync();
        await other.ConvertAsync(single, null, null, null, CancellationToken.None);
        Assert.Equal(single, await new ShareCopies(cache + "-share", other).GetAsync(single, 1)); // the file itself
    }

    [FfmpegFact]
    public async Task Cancel_WhileConverting_LeavesNothingAndCanBeDoneAgain()
    {
        var (playable, clip, cache) = await SetUpAsync(seconds: 30, size: "1920x1080");
        var loader = new PlaybackLoader(playable);
        var load = loader.LoadAsync(new PlaybackRequest(clip, "av1", 1, 30));
        await UntilAsync(() => Directory.Exists(cache) && Directory.EnumerateFiles(cache).Any());

        await loader.ActAsync(); // Stop converting
        await load;

        Assert.Equal(PlaybackStep.Asking, loader.Step);
        await UntilAsync(() => !Directory.EnumerateFiles(cache).Any());
        Assert.Null(playable.TryGetConverted(clip));

        await loader.ActAsync(); // at once, while the old one may still be cleaning up
        Assert.Equal(PlaybackStep.Ready, loader.Step);
        Assert.InRange((await Media.ProbeAsync(loader.File!)).DurationSeconds, 29.8, 30.2);
        Assert.Equal([loader.File], Directory.GetFiles(cache));
    }

    [FfmpegFact]
    public async Task Convert_TwoPlayers_ShareOneAndOneLeavingDoesntStopIt()
    {
        var (playable, clip, cache) = await SetUpAsync(seconds: 10);
        using var leaving = new CancellationTokenSource();
        var first = playable.ConvertAsync(clip, null, null, null, leaving.Token);
        var second = playable.ConvertAsync(clip, null, null, null, CancellationToken.None);

        await leaving.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.True(File.Exists(await second));
        Assert.Single(Directory.GetFiles(cache));
    }

    [FfmpegFact]
    public async Task StopConversions_WhenClosing_WaitsUntilNothingIsLeft()
    {
        var (playable, clip, cache) = await SetUpAsync(seconds: 30, size: "1920x1080");
        var running = playable.ConvertAsync(clip, null, null, null, CancellationToken.None);
        await UntilAsync(() => Directory.Exists(cache) && Directory.EnumerateFiles(cache).Any());

        await playable.StopConversionsAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Empty(Directory.GetFiles(cache));
    }

    [FfmpegFact]
    public async Task ChangedOriginal_GetsNewCopies()
    {
        var (playable, clip, _) = await SetUpAsync(audioTracks: 2);
        var converted = await playable.ConvertAsync(clip, null, null, null, CancellationToken.None);
        var copied = await playable.GetAsync(clip, 2);

        await GenerateAsync(clip, 5, "libsvtav1", 2, "320x180");

        Assert.Null(playable.TryGetConverted(clip));
        var again = await playable.ConvertAsync(clip, null, null, null, CancellationToken.None);
        Assert.NotEqual(converted, again);
        Assert.InRange((await Media.ProbeAsync(again)).DurationSeconds, 4.9, 5.1);
        // The one-track copy used to be remembered by path alone.
        var copiedAgain = await playable.GetAsync(clip, 2);
        Assert.NotEqual(copied, copiedAgain);
        Assert.InRange((await Media.ProbeAsync(copiedAgain)).DurationSeconds, 4.9, 5.1);
    }

    [FfmpegFact]
    public async Task OriginalChangingDuringConversion_IsntCached()
    {
        var (playable, clip, cache) = await SetUpAsync(seconds: 20, size: "1280x720");
        var running = playable.ConvertAsync(clip, null, null, null, CancellationToken.None);
        await UntilAsync(() => Directory.Exists(cache) && Directory.EnumerateFiles(cache).Any());

        File.SetLastWriteTimeUtc(clip, DateTime.UtcNow.AddMinutes(1));

        await Assert.ThrowsAsync<InvalidOperationException>(() => running);
        Assert.Empty(Directory.GetFiles(cache));
    }

    /// <summary>Graphics cards refuse tiny pictures, so this takes the way back to the processor on a PC with a working encoder.</summary>
    [FfmpegFact]
    public async Task Convert_SizeTheGraphicsCardRefuses_FallsBackToTheProcessor()
    {
        var (playable, clip, _) = await SetUpAsync(size: "64x64");
        Assert.Equal("h264", (await Media.ProbeAsync(await playable.ConvertAsync(clip, null, null, null, CancellationToken.None))).VideoCodec);
    }

    [FfmpegFact]
    public async Task Load_PartOfALongAv1Recording_ConvertsOnlyThatPart()
    {
        var (playable, clip, _) = await SetUpAsync(seconds: 20);
        var loader = new PlaybackLoader(playable);

        await loader.LoadAsync(new PlaybackRequest(clip, "av1", 1, 3600) { Start = 8, Length = 4 });

        Assert.Equal(PlaybackStep.Ready, loader.Step); // no question: the part is short
        Assert.InRange((await Media.ProbeAsync(loader.File!)).DurationSeconds, 3.8, 5.2); // from the keyframe before it
    }

    [FfmpegFact]
    public async Task PlaybackFailed_OriginalIsConvertedOnce_BadCopyIsThrownAway()
    {
        var (playable, clip, _) = await SetUpAsync(encoder: "libx264");
        var loader = new PlaybackLoader(playable);
        await loader.LoadAsync(new PlaybackRequest(clip, "h264", 1, 3));
        Assert.Equal(clip, loader.File);

        await loader.PlaybackFailedAsync(clip, "0xC00D11B1");
        Assert.Equal(PlaybackStep.Ready, loader.Step);
        var copy = loader.File!;
        Assert.NotEqual(clip, copy);

        await loader.PlaybackFailedAsync(copy, "0xC00D11B1");
        Assert.Equal(PlaybackStep.Failed, loader.Step);
        Assert.False(File.Exists(copy));
        Assert.True(File.Exists(clip));

        playable.DiscardConverted(clip); // only ever deletes from the cache
        Assert.True(File.Exists(clip));
    }

    // ---- With Flyleaf ----------------------------------------------------------

    [Theory]
    [InlineData("av1", 1, 30)]
    [InlineData("av1", 3, 7200)] // long, and with several sound tracks
    [InlineData("h264", 3, 30)]
    public async Task Load_WithFlyleaf_PlaysTheOriginalAtOnce(string codec, int audioTracks, double seconds)
    {
        var cache = TestPaths.NewTempDirectory();
        var loader = new PlaybackLoader(new PlayableMedia(cache, null), hasFlyleaf: () => true);

        await loader.LoadAsync(new PlaybackRequest(@"C:\clips\a.mp4", codec, audioTracks, seconds));

        Assert.Equal((PlaybackStep.Ready, @"C:\clips\a.mp4", true), (loader.Step, loader.File, loader.PlaysOriginal));
        Assert.Empty(Directory.GetFiles(cache));
    }

    [FfmpegFact]
    public async Task Load_WithFlyleaf_PartOfARecordingKeepsItsFormat()
    {
        var (playable, clip, _) = await SetUpAsync(seconds: 20);
        var loader = new PlaybackLoader(playable, hasFlyleaf: () => true);

        await loader.LoadAsync(new PlaybackRequest(clip, "av1", 1, 3600) { Start = 8, Length = 4 });

        var part = await Media.ProbeAsync(loader.File!);
        Assert.Equal("av1", part.VideoCodec);
        Assert.InRange(part.DurationSeconds, 3.8, 5.2);
        Assert.True(loader.PlaysOriginal);
    }

    [FfmpegFact]
    public async Task PlaybackFailed_InFlyleaf_FallsBackToWhatWindowsCanPlay()
    {
        var (playable, clip, _) = await SetUpAsync();
        var loader = new PlaybackLoader(playable, hasFlyleaf: () => true);
        var request = new PlaybackRequest(clip, "av1", 1, 3);
        await loader.LoadAsync(request);

        await loader.PlaybackFailedAsync(clip, "no graphics device");

        Assert.Equal((PlaybackStep.Ready, false), (loader.Step, loader.PlaysOriginal));
        Assert.Equal("h264", (await Media.ProbeAsync(loader.File!)).VideoCodec);

        await loader.LoadAsync(request); // the next time starts with Flyleaf again
        Assert.True(loader.PlaysOriginal);
    }

    [Fact]
    public async Task PlaybackFailed_InFlyleaf_LongAv1StillAsksFirst()
    {
        var loader = new PlaybackLoader(new PlayableMedia(TestPaths.NewTempDirectory(), null), hasFlyleaf: () => true);
        await loader.LoadAsync(new PlaybackRequest(@"C:\clips\a.mp4", "av1", 1, 600));

        await loader.PlaybackFailedAsync(@"C:\clips\a.mp4", "no graphics device");

        Assert.Equal(PlaybackStep.Asking, loader.Step);
    }

    [FfmpegFact]
    public async Task Load_DamagedFile_SaysSoAndLeavesNothing()
    {
        var (playable, clip, cache) = await SetUpAsync();
        await File.WriteAllBytesAsync(clip, new byte[5000]);
        var loader = new PlaybackLoader(playable);

        await loader.LoadAsync(new PlaybackRequest(clip, "av1", 1, 3));

        Assert.Equal(PlaybackStep.Failed, loader.Step);
        Assert.StartsWith("Couldn't convert this video.", loader.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(cache));
    }

    [Fact]
    public void Prune_RemovesOldAndCrashedFiles_KeepsTheRest()
    {
        var cache = TestPaths.NewTempDirectory();
        string Add(string name, TimeSpan used, TimeSpan written)
        {
            var path = Path.Combine(cache, name);
            File.WriteAllText(path, "x");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - written);
            File.SetLastAccessTimeUtc(path, DateTime.UtcNow - used);
            return path;
        }
        var fresh = Add("a_h264.mp4", TimeSpan.FromDays(2), TimeSpan.FromDays(9));
        var old = Add("b_h264.mp4", TimeSpan.FromDays(3.1), TimeSpan.FromDays(9));
        var crashed = Add("c_h264.mp4.partial.mp4", TimeSpan.Zero, TimeSpan.FromDays(1));
        var running = Add("d_h264.mp4.partial.mp4", TimeSpan.Zero, TimeSpan.FromMinutes(-1));

        new PlayableMedia(cache, null).Prune();

        Assert.Equal((true, false, false, true), (File.Exists(fresh), File.Exists(old), File.Exists(crashed), File.Exists(running)));
    }

    // ---- Helpers ---------------------------------------------------------------

    private static async Task<(PlayableMedia Playable, string Clip, string Cache)> SetUpAsync(double seconds = 3, string encoder = "libsvtav1", int audioTracks = 1, string size = "320x180")
    {
        var root = TestPaths.NewTempDirectory();
        var clip = Path.Combine(root, "clip.mp4");
        await GenerateAsync(clip, seconds, encoder, audioTracks, size);
        var cache = Path.Combine(root, "cache");
        return (new PlayableMedia(cache, Media), clip, cache);
    }

    private static async Task GenerateAsync(string path, double seconds, string encoder, int audioTracks, string size)
    {
        var length = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        List<string> arguments = ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", $"testsrc2=size={size}:rate=30:duration={length}"];
        for (var i = 0; i < audioTracks; i++)
            arguments.AddRange(["-f", "lavfi", "-i", $"sine=frequency={300 + i * 100}:duration={length}"]);
        for (var i = 0; i <= audioTracks; i++)
            arguments.AddRange(["-map", $"{i}"]);
        arguments.AddRange(["-c:v", encoder, "-preset", encoder == "libsvtav1" ? "12" : "ultrafast", "-g", "30", "-pix_fmt", "yuv420p", "-c:a", "aac", path]);
        var (exitCode, errors) = await Media.RunFfmpegAsync(arguments, CancellationToken.None);
        Assert.True(exitCode == 0, errors);
    }

    private static (string Hash, long Length, DateTime Written) Fingerprint(string path) =>
        (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), new FileInfo(path).Length, File.GetLastWriteTimeUtc(path));

    private static Task<string> SoundHashAsync(string path) => PacketHashAsync(path, "0:a:0");
    private static Task<string> PictureHashAsync(string path) => PacketHashAsync(path, "0:v:0");

    /// <summary>Hash of a track's packets as they are in the file.</summary>
    private static async Task<string> PacketHashAsync(string path, string track)
    {
        var output = Path.Combine(TestPaths.NewTempDirectory(), "hash.txt");
        var (exitCode, errors) = await Media.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-i", path, "-map", track, "-c", "copy", "-f", "hash", output], CancellationToken.None);
        Assert.True(exitCode == 0, errors);
        return await File.ReadAllTextAsync(output);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var limit = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < limit, "It took too long.");
            await Task.Delay(20);
        }
    }
}
