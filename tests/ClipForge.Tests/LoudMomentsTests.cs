using System.Diagnostics;
using ClipForge.Core.Media;

namespace ClipForge.Tests;

/// <summary>Highlight suggestions from loudness: the pure rule, the parser, and one real ffmpeg measurement.</summary>
public sealed class LoudMomentsTests : IDisposable
{
    private static readonly MediaTools Tools = Ffmpeg.Tools;
    private readonly string _dir = Directory.CreateTempSubdirectory("cf-loud-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>10 readings a second at <paramref name="quiet"/> LUFS, with louder stretches.</summary>
    private static List<LoudnessSample> Track(double seconds, double quiet, params (double From, double To, double Lufs)[] loud)
    {
        var samples = new List<LoudnessSample>();
        for (var i = 0; i < seconds * 10; i++)
        {
            var t = i / 10.0;
            var level = loud.Where(l => t >= l.From && t < l.To).Select(l => l.Lufs).DefaultIfEmpty(quiet).Max();
            samples.Add(new LoudnessSample(t, level));
        }
        return samples;
    }

    [Fact]
    public void FindsLoudStretches_InOrder_WithHowMuchLouder()
    {
        var moments = LoudMoments.Find(Track(300, -30, (100, 104, -12), (200, 201, -18))).Moments;
        Assert.Equal(2, moments.Count);
        Assert.InRange(moments[0].PeakSeconds, 100, 104);
        Assert.Equal(18, moments[0].LouderByDb, 3);
        Assert.Equal(4, moments[0].LengthSeconds, 3);
        Assert.Equal(200, moments[1].PeakSeconds);
    }

    [Fact]
    public void EvenLevel_OrSilence_SuggestsNothing()
    {
        Assert.Empty(LoudMoments.Find(Track(300, -25)).Moments);
        var silent = LoudMoments.Find(Track(300, -120));
        Assert.Empty(silent.Moments);
        Assert.Null(silent.TypicalLufs); // "too quiet to judge", not "nothing stood out"
        Assert.Null(LoudMoments.Find(Track(2, -30, (1, 2, -5))).TypicalLufs); // too short to judge
    }

    [Fact]
    public void QuietRecording_NeedsToPassTheFloor()
    {
        // 10 dB above a -60 background is still very quiet: below the -40 floor.
        Assert.Empty(LoudMoments.Find(Track(300, -60, (100, 102, -50))).Moments);
    }

    [Fact]
    public void NearbyLoudSeconds_MergeIntoOneMoment()
    {
        var moments = LoudMoments.Find(Track(300, -30, (100, 101, -10), (102, 103, -15))).Moments;
        var moment = Assert.Single(moments);
        Assert.Equal(100, moment.PeakSeconds);
    }

    [Fact]
    public void KeepsTheLoudest_SpacedApart_UpToMax()
    {
        // Loud bursts every 10 s: spacing 30 s keeps every third; MaxCount caps the list.
        var bursts = Enumerable.Range(0, 20).Select(i => (From: 50.0 + i * 10, To: 51.0 + i * 10, Lufs: -20.0 + i * 0.1)).ToArray();
        var moments = LoudMoments.Find(Track(400, -35, bursts), new LoudMoments.Options(MaxCount: 4)).Moments;
        Assert.Equal(4, moments.Count);
        Assert.All(moments.Zip(moments.Skip(1)), pair => Assert.True(pair.Second.PeakSeconds - pair.First.PeakSeconds >= 30));
        Assert.Contains(moments, m => m.PeakSeconds == 240); // the loudest burst is always picked
    }

    /// <summary>
    /// Per-second loudness measured from real short sessions the user recorded
    /// (2026-12-11). The first rule (median, 10 s minimum) suggested nothing
    /// for any of them.
    /// </summary>
    private static List<LoudnessSample> Seconds(params double[] lufs) =>
        lufs.SelectMany((level, second) => Enumerable.Range(0, 10).Select(i => new LoudnessSample(second + i / 10.0, level))).ToList();

    [Fact]
    public void RealShortSession_QuietThenSilentThenLoud_FindsTheLoudEnd()
    {
        var silence = Enumerable.Repeat(-168.0, 14);
        var result = LoudMoments.Find(Seconds([-33, -27, .. silence, -33, -7, -6, -5, -19, 0, 0]));
        var moment = Assert.Single(result.Moments);
        Assert.InRange(moment.PeakSeconds, 17, 22);
        Assert.True(moment.LouderByDb >= 20);
    }

    [Fact]
    public void RealShortSession_LoudThroughout_SuggestsNothingButIsJudged()
    {
        var result = LoudMoments.Find(Seconds(-14, -7, -7, -10, -18, -9, -7, -7, -7, -8, -9, -20, -34));
        Assert.Empty(result.Moments);
        Assert.NotNull(result.TypicalLufs);
    }

    [Fact]
    public void Parser_ReadsTimesAndLevels_AndTreatsInfAsSilence()
    {
        var parser = new LoudMoments.Parser();
        foreach (var line in new[]
        {
            "frame:0    pts:0       pts_time:0", "lavfi.r128.M=-120.691",
            "frame:1    pts:4410    pts_time:0.1", "lavfi.r128.M=-inf",
            "frame:2    pts:8820    pts_time:0.2", "lavfi.r128.M=-23.5",
        })
            parser.Add(line);
        Assert.Equal([new(0, -120.691), new(0.1, -120), new(0.2, -23.5)], parser.Samples);
        Assert.Equal(0.2, parser.LastSeconds);
    }

    [FfmpegFact]
    public async Task RealRecording_FindsTheLoudPart()
    {
        var path = Path.Combine(_dir, "loud.mp4");
        var info = new ProcessStartInfo(Tools.FfmpegPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in new[]
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "sine=f=440:d=90", "-f", "lavfi", "-i", "testsrc=d=90:r=10:s=160x90",
            "-af", "volume='if(between(t,60,62),1,0.05)':eval=frame", "-c:v", "libx264", "-c:a", "aac", path,
        })
            info.ArgumentList.Add(arg);
        using (var process = Process.Start(info)!)
        {
            var errors = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, errors);
        }

        var reports = new List<double>();
        var samples = await Tools.MeasureLoudnessAsync(path, 90, new SyncProgress(reports.Add), default);
        Assert.InRange(samples.Count, 850, 950);
        Assert.Equal(1.0, reports[^1]);

        var moment = Assert.Single(LoudMoments.Find(samples).Moments);
        Assert.InRange(moment.PeakSeconds, 60, 63);
        Assert.InRange(moment.LouderByDb, 20, 30); // volume 0.05 -> 1 is +26 dB
    }

    [FfmpegFact]
    public async Task NoSound_SaysSo()
    {
        var path = Path.Combine(_dir, "silent.mp4");
        var info = new ProcessStartInfo(Tools.FfmpegPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc=d=3:r=10:s=160x90", "-c:v", "libx264", path })
            info.ArgumentList.Add(arg);
        using (var process = Process.Start(info)!)
            await process.WaitForExitAsync();
        var error = await Assert.ThrowsAsync<MediaToolException>(() => Tools.MeasureLoudnessAsync(path, 3, null, default));
        Assert.Equal("This recording has no sound to listen to.", error.Message);
    }

    /// <summary>Progress&lt;T&gt; posts to the thread pool; this reports inline so the test sees every value.</summary>
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}

public sealed class LoudMomentSettingTests
{
    [Theory]
    [InlineData(0, 3)]
    [InlineData(10, 10)]
    [InlineData(99, 30)]
    public void Threshold_IsClampedToASaneRange(int input, int expected)
    {
        var settings = new ClipForge.Core.Settings.AppSettings();
        settings = settings with { General = settings.General with { LoudMomentThresholdDb = input } };
        var (validated, _) = ClipForge.Core.Settings.SettingsValidator.Validate(settings);
        Assert.Equal(expected, validated.General.LoudMomentThresholdDb);
    }

    [Fact]
    public void LowerThreshold_FindsMore()
    {
        var samples = Enumerable.Range(0, 3000).Select(i => new LoudnessSample(i / 10.0,
            i / 10.0 is >= 100 and < 101 ? -22 : i / 10.0 is >= 200 and < 201 ? -10 : -30)).ToList();
        Assert.Single(LoudMoments.Find(samples, new LoudMoments.Options(ThresholdDb: 10)).Moments);
        Assert.Equal(2, LoudMoments.Find(samples, new LoudMoments.Options(ThresholdDb: 6)).Moments.Count);
    }
}
