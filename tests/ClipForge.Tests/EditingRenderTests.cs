using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using ClipForge.Core.Editing;
using ClipForge.Core.Media;

namespace ClipForge.Tests;

/// <summary>
/// Real ffmpeg renders of stage-2 timelines (transitions, reverse, freeze,
/// animated zoom, overlays, lane audio). Skipped when the bundled ffmpeg
/// isn't next to the test binaries.
/// </summary>
public sealed partial class EditingRenderTests : IDisposable
{
    private const long S = Ticks.PerSecond;
    private static readonly MediaTools Tools = Ffmpeg.Tools;
    private static readonly string[] QuietArgs = ["-hide_banner", "-loglevel", "error", "-y"];
    private readonly string _dir = Directory.CreateTempSubdirectory("cf-render2-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Generate(string name, params string[] args)
    {
        var path = Path.Combine(_dir, name);
        var info = new ProcessStartInfo(Tools.FfmpegPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in QuietArgs.Concat(args).Append(path))
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, errors);
        return path;
    }

    private static async Task<MediaRef> Probe(string path) => EditProject.MediaFromProbe(path, await Tools.ProbeAnyAsync(path, default));

    /// <summary>A test-pattern video with a tone, or with silence.</summary>
    private Task<MediaRef> Video(string name, double seconds, int width = 640, int height = 360, bool silent = false) =>
        Probe(Generate(name, "-f", "lavfi", "-i", string.Create(CultureInfo.InvariantCulture, $"testsrc2=size={width}x{height}:rate=30:duration={seconds}"),
            "-f", "lavfi", "-i", silent
                ? string.Create(CultureInfo.InvariantCulture, $"anullsrc=r=48000:cl=stereo:d={seconds}")
                : string.Create(CultureInfo.InvariantCulture, $"sine=frequency=440:duration={seconds}"),
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest"));

    private async Task<MediaInfo> Render(EditProject project, string name, string encoder = "libx264")
    {
        var plan = TimelineRenderer.Build(project, new RenderOptions { VideoEncoder = encoder });
        try
        {
            return await Tools.RenderAsync(plan.Arguments, plan.DurationSeconds, Path.Combine(_dir, name), null, default);
        }
        catch (MediaToolException ex)
        {
            // ffmpeg's own words, so a failing graph is diagnosable from the test log.
            throw new MediaToolException($"{ex.Message} {ex.Details}", ex.Details);
        }
    }

    /// <summary>Mean loudness of part of a file in dB (-91 for digital silence).</summary>
    private static async Task<double> MeanVolume(string path, double from, double length)
    {
        var (_, errors) = await Tools.RunFfmpegAsync(
            ["-hide_banner", "-ss", F(from), "-t", F(length), "-i", path, "-af", "volumedetect", "-vn", "-f", "null", "-"], default);
        var match = MeanVolumeLine().Match(errors);
        return !match.Success ? -91 : match.Groups[1].Value == "-inf" ? -91 : double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private static string F(double value) => value.ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex(@"mean_volume:\s*(-inf|-?[\d.]+) dB")]
    private static partial Regex MeanVolumeLine();

    private static Timeline Canvas(int width = 640, int height = 360) =>
        new() { Canvas = new CanvasSettings { Width = width, Height = height, Fps = 30 } };

    [FfmpegFact]
    public async Task Transitions_KeepTheExactLength()
    {
        var video = await Video("a.mp4", 6);
        var still = await Probe(Generate("b.png", "-f", "lavfi", "-i", "testsrc=size=400x400", "-frames:v", "1"));
        var t = TimelineEdits.Insert(Canvas(), [video, still]).Timeline;      // 6 + 3
        t = TimelineEdits.Split(t, 2 * S).Timeline;
        t = TimelineEdits.Split(t, 4 * S).Timeline;                           // 2 + 2 + 2 + 3
        t = TimelineEdits.SetTransition(t, t.Clips[0].Id, TransitionKind.Fade, S / 2).Timeline;
        t = TimelineEdits.SetTransition(t, t.Clips[1].Id, TransitionKind.WipeLeft, S).Timeline;
        // Into the still: the video's last frame is at the file's end, so its tail handle is a held frame.
        t = TimelineEdits.SetTransition(t, t.Clips[2].Id, TransitionKind.Dissolve, S).Timeline;
        Assert.Equal(3, t.Transitions.Count);

        var info = await Render(new EditProject { Id = "t", Media = [video, still], Timeline = t }, "out.mp4");

        Assert.InRange(info.DurationSeconds, 8.95, 9.1);
        Assert.Equal(640, info.Width);
        Assert.Equal(1, info.AudioStreamCount);
    }

    [FfmpegFact]
    public async Task EveryTransitionKind_IsAcceptedByTheBundledFfmpeg()
    {
        var video = await Video("a.mp4", 2, 320, 180);
        var failures = new List<string>();
        foreach (var kind in Enum.GetValues<TransitionKind>())
        {
            var t = TimelineEdits.Insert(Canvas(320, 180), [video]).Timeline;
            t = TimelineEdits.Split(t, S).Timeline;
            t = TimelineEdits.SetTransition(t, t.Clips[0].Id, kind, 4 * S / 10).Timeline;
            try
            {
                var info = await Render(new EditProject { Id = "k", Media = [video], Timeline = t }, $"{kind}.mp4");
                if (info.DurationSeconds is < 1.95 or > 2.1)
                    failures.Add($"{kind}: {info.DurationSeconds} s");
            }
            catch (MediaToolException ex)
            {
                failures.Add($"{kind}: {ex.Message} {ex.Details}");
            }
        }
        Assert.Empty(failures);
    }

    [FfmpegFact]
    public async Task ReverseFreezeAndAnimatedZoom_RenderAtTheRightLength()
    {
        var video = await Video("a.mp4", 4);
        var media = new Dictionary<string, MediaRef> { [video.Id] = video };
        var t = TimelineEdits.Insert(Canvas(), [video]).Timeline;
        t = TimelineEdits.Split(t, 2 * S).Timeline;
        t = TimelineEdits.SetReverse(t, t.Clips[0].Id, true).Timeline;
        t = TimelineEdits.SetKeyframe(t, t.Clips[1].Id, AnimatedProperty.Zoom, 0, 1).Timeline;
        t = TimelineEdits.SetKeyframe(t, t.Clips[1].Id, AnimatedProperty.Zoom, t.Clips[1].Duration, 2).Timeline;
        t = TimelineEdits.SetKeyframe(t, t.Clips[1].Id, AnimatedProperty.PanX, t.Clips[1].Duration, 0.5).Timeline;
        t = TimelineEdits.InsertFreeze(t, 3 * S, media, S).Timeline;            // 2 + 1 + 1 (hold) + 1
        t = TimelineEdits.SetSpeed(t, t.Clips[^1].Id, 0.5).Timeline;             // last 1 s at half speed = 2 s
        t = TimelineEdits.SetTransition(t, t.Clips[0].Id, TransitionKind.Fade, S / 2).Timeline;
        Assert.InRange(t.Duration, 6 * S - 30_000, 6 * S + 30_000);

        var info = await Render(new EditProject { Id = "fx", Media = [video], Timeline = t }, "fx.mp4");

        Assert.InRange(info.DurationSeconds, 5.95, 6.1);
        Assert.Equal(640, info.Width);
    }

    [FfmpegFact]
    public async Task OverlayWithChromaKey_ProducesOnePicture()
    {
        var video = await Video("a.mp4", 3);
        var green = await Probe(Generate("logo.png", "-f", "lavfi", "-i", "color=c=0x00FF00:s=300x200,drawbox=x=100:y=50:w=100:h=100:color=red:t=fill", "-frames:v", "1"));
        var gif = await Probe(Generate("spin.gif", "-f", "lavfi", "-i", "testsrc=size=120x120:rate=10:duration=1"));
        var t = TimelineEdits.Insert(Canvas(), [video]).Timeline;
        var added = TimelineEdits.AddOverlay(t, green, S / 2);
        t = TimelineEdits.UpdateOverlay(added.Timeline, added.ClipId!, o => o with { ChromaKey = new ChromaKey() }).Timeline;
        t = TimelineEdits.AddOverlay(t, gif, 0).Timeline;
        Assert.Equal(2, t.Overlays.Count);

        var info = await Render(new EditProject { Id = "ov", Media = [video, green, gif], Timeline = t }, "ov.mp4");

        Assert.InRange(info.DurationSeconds, 2.95, 3.1);
        Assert.Equal(640, info.Width);
        Assert.Equal(360, info.Height);
    }

    [FfmpegFact]
    public async Task LaneAudio_MusicAndVoiceoverAreHeardWhereTheyArePlaced()
    {
        var video = await Video("quiet.mp4", 5, silent: true);
        var music = await Probe(Generate("music.mp3", "-f", "lavfi", "-i", "sine=frequency=330:duration=2", "-c:a", "libmp3lame"));
        var voice = await Probe(Generate("voiceover-001.wav", "-f", "lavfi", "-i", "sine=frequency=600:duration=1", "-ac", "1", "-c:a", "pcm_s16le"));
        var t = TimelineEdits.Insert(Canvas(), [video]).Timeline;
        var withMusic = TimelineEdits.AddAudioClip(t, music, S);
        t = TimelineEdits.UpdateAudioClip(withMusic.Timeline, withMusic.ClipId!, a => a with { FadeIn = S / 4, FadeOut = S / 4 }).Timeline;
        var lane = TimelineEdits.AddLane(t, AudioLaneKind.Voiceover);
        t = TimelineEdits.AddAudioClip(lane.Timeline, voice, (long)(3.5 * S), lane.ClipId).Timeline;

        var info = await Render(new EditProject { Id = "mix", Media = [video, music, voice], Timeline = t }, "mix.mp4");
        var path = Path.Combine(_dir, "mix.mp4");

        Assert.InRange(info.DurationSeconds, 4.95, 5.1);
        Assert.True(await MeanVolume(path, 0, 0.8) < -60, "silent before the music");
        Assert.True(await MeanVolume(path, 1.5, 1.0) > -35, "music is heard");
        Assert.True(await MeanVolume(path, 3.1, 0.3) < -60, "silent between music and voiceover");
        Assert.True(await MeanVolume(path, 3.6, 0.7) > -35, "voiceover is heard");
    }

    [FfmpegFact]
    public async Task FullStage2Project_RendersOnThisPcsHardwareEncoder()
    {
        var hardware = await EncoderProbe.WorkingHardwareEncodersAsync(Tools);
        var encoder = EncoderProbe.Pick(EncoderChoice.Hardware, VideoCodec.H264, hardware);
        if (encoder == "libx264")
            return; // no working GPU encoder here; the CPU renders above cover the graph
        var video = await Video("a.mp4", 4, 1280, 720);
        var logo = await Probe(Generate("logo.png", "-f", "lavfi", "-i", "color=c=0x00FF00:s=300x200", "-frames:v", "1"));
        var music = await Probe(Generate("music.mp3", "-f", "lavfi", "-i", "sine=frequency=330:duration=3", "-c:a", "libmp3lame"));
        var media = new Dictionary<string, MediaRef> { [video.Id] = video };
        var t = TimelineEdits.Insert(Canvas(1920, 1080), [video]).Timeline;
        t = TimelineEdits.Split(t, 2 * S).Timeline;
        t = TimelineEdits.SetTransitionOnAllCuts(t, TransitionKind.SlideLeft, S / 2).Timeline;
        t = TimelineEdits.SetReverse(t, t.Clips[1].Id, true).Timeline;
        t = TimelineEdits.InsertFreeze(t, S, media, S / 2).Timeline;
        var overlay = TimelineEdits.AddOverlay(t, logo, 0);
        t = TimelineEdits.UpdateOverlay(overlay.Timeline, overlay.ClipId!, o => o with { ChromaKey = new ChromaKey() }).Timeline;
        t = TimelineEdits.AddAudioClip(t, music, 0).Timeline;
        t = TimelineEdits.DetachAudio(t, t.Clips[0].Id, media).Timeline;

        var info = await Render(new EditProject { Id = "hw2", Media = [video, logo, music], Timeline = t }, "hw2.mp4", encoder);

        Assert.InRange(info.DurationSeconds, 4.45, 4.6);
        Assert.Equal(1920, info.Width);
        Assert.Equal(1, info.AudioStreamCount);
    }
}
