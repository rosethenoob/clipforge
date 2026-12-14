using System.Diagnostics;
using ClipForge.Core.Editing;
using ClipForge.Core.Media;

namespace ClipForge.Tests;

public class TimelineEditTests
{
    private const long S = Ticks.PerSecond;

    private static readonly MediaRef Video = new()
    {
        Id = "m1", Path = "a.mp4", Kind = MediaKind.Video, Duration = 10 * S, Width = 1920, Height = 1080, Fps = 60, AudioTracks = 1,
    };

    private static Timeline OneClip() => TimelineEdits.Insert(new Timeline(), [Video]).Timeline;

    private static IReadOnlyDictionary<string, MediaRef> Media => new Dictionary<string, MediaRef> { ["m1"] = Video };

    [Fact]
    public void Split_KeepsTotalLengthAndContinuesTheSource()
    {
        var split = TimelineEdits.Split(OneClip(), 4 * S).Timeline;

        Assert.Equal(2, split.Clips.Count);
        Assert.Equal(10 * S, split.Duration);
        Assert.Equal(split.Clips[0].SourceOut, split.Clips[1].SourceIn);
        Assert.Null(TimelineEdits.Validate(split));
    }

    [Fact]
    public void Split_OnAnExistingCut_DoesNothing()
    {
        var once = TimelineEdits.Split(OneClip(), 4 * S).Timeline;
        Assert.Same(once, TimelineEdits.Split(once, 4 * S).Timeline);
    }

    [Fact]
    public void SplitThenMerge_RestoresOneClip()
    {
        var split = TimelineEdits.Split(OneClip(), 4 * S).Timeline;
        var merged = TimelineEdits.MergeWithNext(split, split.Clips[0].Id).Timeline;

        Assert.Single(merged.Clips);
        Assert.Equal(10 * S, merged.Duration);
    }

    [Fact]
    public void DeleteRange_RemovesOnlyThatSection()
    {
        var cut = TimelineEdits.DeleteRange(OneClip(), 2 * S, 5 * S).Timeline;

        Assert.Equal(7 * S, cut.Duration);
        Assert.Equal(2, cut.Clips.Count);
        Assert.True(cut.Clips[1].SourceIn >= 5 * S - Ticks.Frame(60));
    }

    [Fact]
    public void TrimStart_StopsAtTheFirstFrameOfTheMedia()
    {
        var timeline = OneClip();
        var result = TimelineEdits.TrimStart(timeline, timeline.Clips[0].Id, -3 * S, Media);

        Assert.Same(timeline, result.Timeline); // already at source start: nothing to reveal
        Assert.Equal(0, result.Applied);
    }

    [Fact]
    public void TrimEnd_StopsAtTheLastFrameOfTheMedia()
    {
        var shortened = TimelineEdits.TrimEnd(OneClip(), OneClip().Clips[0].Id, -4 * S, Media).Timeline;
        var id = shortened.Clips[0].Id;
        var result = TimelineEdits.TrimEnd(shortened, id, 20 * S, Media);

        Assert.True(result.Applied <= 4 * S);
        Assert.True(result.Timeline.Clips[0].SourceOut <= Video.Duration);
    }

    [Fact]
    public void TrimNeverLeavesAClipShorterThanAFrame()
    {
        var timeline = OneClip();
        var trimmed = TimelineEdits.TrimStart(timeline, timeline.Clips[0].Id, 60 * S, Media).Timeline;

        Assert.True(trimmed.Clips[0].Duration >= Ticks.Frame(60));
    }

    [Fact]
    public void Move_ReordersWithoutChangingLength()
    {
        var split = TimelineEdits.Split(OneClip(), 3 * S).Timeline;
        var moved = TimelineEdits.Move(split, split.Clips[1].Id, 0).Timeline;

        Assert.Equal(split.Clips[1].Id, moved.Clips[0].Id);
        Assert.Equal(split.Duration, moved.Duration);
    }

    [Fact]
    public void FastClip_UsesMoreSourceThanItsLength()
    {
        var timeline = OneClip();
        var fast = TimelineEdits.Update(timeline, timeline.Clips[0].Id, c => c with { Speed = 2, Duration = 5 * S }).Timeline;

        Assert.True(fast.Clips[0].SourceDuration > fast.Clips[0].Duration);
    }
}

public class EditHistoryTests
{
    [Fact]
    public void UndoRedo_RoundTrips()
    {
        var history = new EditHistory<string>("a");
        history.Do("b", "b");
        history.Do("c", "c");

        Assert.True(history.Undo());
        Assert.Equal("b", history.Current);
        Assert.True(history.Redo());
        Assert.Equal("c", history.Current);
    }

    [Fact]
    public void DragSteps_WithOneMergeKey_UndoInOneStep()
    {
        var history = new EditHistory<string>("start");
        history.Do("trim", "1", "drag");
        history.Do("trim", "2", "drag");
        history.Do("trim", "3", "drag");
        history.EndMerge();

        history.Undo();
        Assert.Equal("start", history.Current);
    }

    [Fact]
    public void NewEdit_ClearsRedo()
    {
        var history = new EditHistory<string>("a");
        history.Do("b", "b");
        history.Undo();
        history.Do("c", "c");

        Assert.False(history.CanRedo);
    }
}

public class TimelineRenderTests
{
    private static EditProject Project(FrameFill fill = FrameFill.Crop) => new()
    {
        Id = "p",
        Media = [new MediaRef { Id = "m1", Path = "a.mp4", Duration = 10 * Ticks.PerSecond, Width = 1920, Height = 1080, Fps = 60, AudioTracks = 4 }],
        Timeline = new Timeline
        {
            Canvas = new CanvasSettings { Width = 1080, Height = 1920, Fps = 30 },
            Fill = fill,
            Clips = [new TimelineClip { Id = "c1", MediaId = "m1", Duration = 5 * Ticks.PerSecond, SourceIn = Ticks.PerSecond }],
        },
    };

    private static string Graph(EditProject project)
    {
        var args = TimelineRenderer.Build(project, new RenderOptions()).Arguments;
        return args[args.ToList().IndexOf("-filter_complex") + 1];
    }

    [Fact]
    public void EveryClip_IsPaddedToItsExactLength_ForSync()
    {
        var graph = Graph(Project());
        Assert.Contains("trim=duration=5", graph);
        Assert.Contains("atrim=duration=5", graph);
    }

    [Fact]
    public void CropFill_CoversTheCanvasWithoutStretching()
    {
        var graph = Graph(Project());
        Assert.Contains("force_original_aspect_ratio=increase", graph);
        Assert.Contains("crop=1080:1920", graph);
    }

    [Fact]
    public void BlurFill_OverlaysTheWholePicture()
    {
        Assert.Contains("boxblur", Graph(Project(FrameFill.Blur)));
    }

    [Fact]
    public void SpeedBeyondTwo_ChainsAtempo()
    {
        Assert.Equal("atempo=2,atempo=2,", TimelineRenderer.Atempo(4));
        Assert.StartsWith("atempo=0.5,", TimelineRenderer.Atempo(0.25));
    }

    [Fact]
    public void SeparateTrackGains_RemixWithoutMutedTracks()
    {
        var project = Project();
        project = project with
        {
            Timeline = project.Timeline with { Clips = [project.Timeline.Clips[0] with { TrackGains = [1, 1, 0, 1] }] },
        };
        var graph = Graph(project);
        Assert.Contains("amix=inputs=2", graph);
        Assert.DoesNotContain("[0:a:2]", graph);
    }

    [Fact]
    public void Project_SurvivesSaveAndLoad()
    {
        var project = Project();
        var copy = EditProjectStore.Deserialize(EditProjectStore.Serialize(project))!;
        Assert.Equal(project.Timeline.Clips[0], copy.Timeline.Clips[0]);
        Assert.Equal(project.Timeline.Canvas, copy.Timeline.Canvas);
    }

    [Fact]
    public void Slice_KeepsOnlyTheRange()
    {
        var sliced = TimelineSlicer.Slice(Project().Timeline, Ticks.PerSecond, 3 * Ticks.PerSecond);
        Assert.Equal(2 * Ticks.PerSecond, sliced.Duration);
    }
}

/// <summary>Renders real timelines with ffmpeg from generated media. Skips when ffmpeg isn't available.</summary>
public class TimelineRenderIntegrationTests
{
    private static readonly MediaTools Media = Ffmpeg.Tools;
    private static readonly string[] QuietArgs = ["-hide_banner", "-loglevel", "error", "-y"];

    private static string Generate(string directory, string name, params string[] args)
    {
        var path = Path.Combine(directory, name);
        var info = new ProcessStartInfo(Media.FfmpegPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in QuietArgs.Concat(args).Append(path))
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return path;
    }

    [FfmpegFact]
    public async Task Montage_WithSplitSpeedAndStill_RendersExpectedLength()
    {
        var dir = Directory.CreateTempSubdirectory("cf-edit-").FullName;
        try
        {
            var video = Generate(dir, "a.mp4", "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=60:duration=6",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=6", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest");
            var still = Generate(dir, "b.png", "-f", "lavfi", "-i", "testsrc=size=800x800", "-frames:v", "1");

            var a = EditProject.MediaFromProbe(video, await Media.ProbeAsync(video, default));
            var b = EditProject.MediaFromProbe(still, await Media.ProbeAsync(still, default));
            var timeline = new Timeline { Canvas = new CanvasSettings { Width = 1080, Height = 1920, Fps = 30 } };
            timeline = TimelineEdits.Insert(timeline, [a, b]).Timeline;              // 6 s + 3 s
            timeline = TimelineEdits.Split(timeline, 2 * Ticks.PerSecond).Timeline;    // 2 + 4 + 3
            timeline = TimelineEdits.Update(timeline, timeline.Clips[1].Id, c => c with { Speed = 2, Duration = c.Duration / 2 }).Timeline; // 2 + 2 + 3
            var project = new EditProject { Id = "t", Media = [a, b], Timeline = timeline };

            var plan = TimelineRenderer.Build(project, new RenderOptions { VideoEncoder = "libx264" });
            var output = Path.Combine(dir, "out.mp4");
            var info = await Media.RenderAsync(plan.Arguments, plan.DurationSeconds, output, null, default);

            Assert.InRange(info.DurationSeconds, 6.9, 7.15);
            Assert.Equal(1080, info.Width);
            Assert.Equal(1920, info.Height);
            Assert.Equal(1, info.AudioStreamCount);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [FfmpegFact]
    public async Task HardwareEncoder_WhenThisPcHasOne_RendersTheSameTimeline()
    {
        var hardware = await EncoderProbe.WorkingHardwareEncodersAsync(Media);
        var encoder = EncoderProbe.Pick(EncoderChoice.Hardware, VideoCodec.H264, hardware);
        if (encoder == "libx264")
            return; // no working GPU encoder here; the CPU path is covered above
        var dir = Directory.CreateTempSubdirectory("cf-hw-").FullName;
        try
        {
            var video = Generate(dir, "a.mp4", "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=60:duration=4",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=4", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest");
            var a = EditProject.MediaFromProbe(video, await Media.ProbeAsync(video, default));
            var timeline = TimelineEdits.Insert(new Timeline { Canvas = new CanvasSettings { Width = 1920, Height = 1080, Fps = 60 } }, [a]).Timeline;
            var project = new EditProject { Id = "hw", Media = [a], Timeline = timeline };

            var plan = TimelineRenderer.Build(project, new RenderOptions { VideoEncoder = encoder });
            var info = await Media.RenderAsync(plan.Arguments, plan.DurationSeconds, Path.Combine(dir, "hw.mp4"), null, default);

            Assert.InRange(info.DurationSeconds, 3.9, 4.15);
            Assert.Equal(1920, info.Width);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
