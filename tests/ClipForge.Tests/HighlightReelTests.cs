using ClipForge.Core.Media;
using Xunit;

namespace ClipForge.Tests;

public class HighlightReelTests
{
    [Fact]
    public void Parts_OneMomentPerBookmark_InTimeOrder()
    {
        var parts = HighlightReel.Parts([300, 100], beforeSeconds: 20, afterSeconds: 10, recordingLength: 1800);

        Assert.Equal([new ReelPart(80, 110), new ReelPart(280, 310)], parts);
    }

    [Fact]
    public void Parts_ThatOverlapOrNearlyTouch_BecomeOne()
    {
        // 100 and 115 overlap; 146's moment starts 1 s after 115's ends.
        var parts = HighlightReel.Parts([100, 115, 146], beforeSeconds: 20, afterSeconds: 10, recordingLength: 1800);

        Assert.Equal([new ReelPart(80, 156)], parts);
    }

    [Fact]
    public void Parts_AreCutAtTheRecordingsEnds_AndSkipBookmarksPastTheEnd()
    {
        var parts = HighlightReel.Parts([5, 595, 700], beforeSeconds: 20, afterSeconds: 10, recordingLength: 600);

        Assert.Equal([new ReelPart(0, 15), new ReelPart(575, 600)], parts);
    }

    [Fact]
    public void Arguments_OpenTheRecordingOncePerPart_AndJoinPictureAndSound()
    {
        var arguments = HighlightReel.Arguments("session.mkv", [new ReelPart(80, 110), new ReelPart(280.5, 310)], hasSound: true);

        Assert.Equal(2, arguments.Count(a => a == "session.mkv"));
        Assert.Contains("[0:v:0][0:a:0][1:v:0][1:a:0]concat=n=2:v=1:a=1[v][a]", arguments);
        var firstSeek = arguments.ToList().IndexOf("-ss");
        Assert.Equal(["-ss", "80", "-t", "30", "-i"], arguments.Skip(firstSeek).Take(5));
        Assert.Contains("29.5", arguments);
    }

    [Fact]
    public void Arguments_WithoutSound_JoinOnlyThePicture()
    {
        var arguments = HighlightReel.Arguments("session.mkv", [new ReelPart(0, 10)], hasSound: false);

        Assert.Contains("[0:v:0]concat=n=1:v=1:a=0[v]", arguments);
        Assert.DoesNotContain("[a]", arguments);
    }

    [FfmpegFact]
    public async Task MakeHighlightReel_JoinsThePartsIntoOneVideoWithSound()
    {
        var media = Ffmpeg.Tools;
        var folder = TestPaths.NewTempDirectory();
        var recording = Path.Combine(folder, "session.mp4");
        await media.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=d=20:r=30:s=320x180", "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
            "-t", "20", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest", recording], default);

        var reel = await media.MakeHighlightReelAsync(recording, Path.Combine(folder, "reel.mp4"),
            [new ReelPart(2, 5), new ReelPart(12, 16)], progress: null, default);

        Assert.InRange(reel.DurationSeconds, 6.8, 7.3);
        Assert.Equal(1, reel.AudioStreamCount);
    }
}
