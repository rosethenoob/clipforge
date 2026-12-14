using System.Diagnostics;
using System.Globalization;
using ClipForge.Core.Editing;
using ClipForge.Core.Media;

namespace ClipForge.Tests;

/// <summary>Blur edits: what a blur covers has to survive every change to the clip it's on.</summary>
public sealed class BlurEditTests
{
    private const long S = Ticks.PerSecond;
    private static readonly OverlayRect Area = new(0.2, 0.2, 0.3, 0.3);

    private static readonly Dictionary<string, MediaRef> Media = new()
    {
        ["m"] = new() { Id = "m", Path = "m.mp4", Duration = 20 * S, Width = 1920, Height = 1080, Fps = 60, AudioTracks = 1 },
        ["p"] = new() { Id = "p", Path = "p.png", Kind = MediaKind.Image, Width = 1920, Height = 1080 },
    };

    private static Timeline OneClip(long sourceIn = 5 * S, long duration = 10 * S) => new()
    {
        Clips = [new TimelineClip { Id = "c", MediaId = "m", SourceIn = sourceIn, Duration = duration }],
    };

    private static (Timeline Timeline, string Id) WithBlur(Timeline? timeline = null)
    {
        var result = TimelineEdits.AddBlur(timeline ?? OneClip(), "c", Area);
        return (result.Timeline, result.ClipId!);
    }

    private static BlurRegion Blur(Timeline timeline, string id) => Blurs.Find(timeline, id)!.Value.Blur;

    private static (long, long)? Window(Timeline timeline, string id)
    {
        var (index, blur) = Blurs.Find(timeline, id)!.Value;
        return Blurs.Window(timeline, index, blur, Media["m"]);
    }

    [Fact]
    public void NewBlur_CoversTheWholeFile_NotJustTheTrimmedPart()
    {
        var (t, id) = WithBlur();
        Assert.Equal((0, 10 * S), Window(t, id));
        // Revealing more of the file must not reveal what's hidden.
        t = TimelineEdits.TrimStart(t, "c", -3 * S, Media).Timeline;
        t = TimelineEdits.TrimEnd(t, "c", 2 * S, Media).Timeline;
        Assert.Equal((0, 15 * S), Window(t, id));
        Assert.Null(TimelineEdits.Validate(t));
    }

    [Fact]
    public void Trim_StaysOnTheSameMoments_WhenTheClipIsTrimmedAndSpedUp()
    {
        var (t, id) = WithBlur();
        t = TimelineEdits.TrimBlur(t, id, TrimEdge.Start, 2 * S, Media).Timeline;
        t = TimelineEdits.TrimBlur(t, id, TrimEdge.End, -3 * S, Media).Timeline;
        Assert.Equal((2 * S, 7 * S), Window(t, id));
        Assert.Equal((7 * S, 12 * S), (Blur(t, id).From, Blur(t, id).To!.Value));

        t = TimelineEdits.TrimStart(t, "c", 1 * S, Media).Timeline;
        Assert.Equal((1 * S, 6 * S), Window(t, id));
        t = TimelineEdits.SetSpeed(t, "c", 2).Timeline;
        Assert.Equal((S / 2, 3 * S), Window(t, id));
        Assert.Equal((7 * S, 12 * S), (Blur(t, id).From, Blur(t, id).To!.Value));
    }

    [Fact]
    public void Trim_ToTheClipsEdge_OpensThatEndAgain()
    {
        var (t, id) = WithBlur();
        t = TimelineEdits.TrimBlur(t, id, TrimEdge.Start, 2 * S, Media).Timeline;
        t = TimelineEdits.TrimBlur(t, id, TrimEdge.Start, -9 * S, Media).Timeline;
        Assert.Equal(0, Blur(t, id).From);
        t = TimelineEdits.TrimBlur(t, id, TrimEdge.End, -2 * S, Media).Timeline;
        t = TimelineEdits.TrimBlur(t, id, TrimEdge.End, 9 * S, Media).Timeline;
        Assert.Null(Blur(t, id).To);
    }

    [Fact]
    public void Reverse_MirrorsTheWindow_AndTrimsTheRightEnd()
    {
        var (t, id) = WithBlur();
        t = TimelineEdits.TrimBlur(t, id, TrimEdge.Start, 2 * S, Media).Timeline; // media 7 s to the end
        t = TimelineEdits.SetReverse(t, "c", true).Timeline;
        Assert.Equal((0, 8 * S), Window(t, id));
        t = TimelineEdits.TrimBlur(t, id, TrimEdge.Start, 1 * S, Media).Timeline;
        Assert.Equal((1 * S, 8 * S), Window(t, id));
        Assert.Equal((7 * S, 14 * S), (Blur(t, id).From, Blur(t, id).To!.Value));
    }

    [Fact]
    public void SplittingTheClip_KeepsBothHalvesCovered()
    {
        var (t, _) = WithBlur();
        t = TimelineEdits.Split(t, 4 * S).Timeline;
        Assert.All(t.Clips, c => Assert.Single(c.Blurs));
        Assert.NotEqual(t.Clips[0].Blurs[0].Id, t.Clips[1].Blurs[0].Id);
        Assert.Null(TimelineEdits.Validate(t));
        // And the cut can be taken back.
        var joined = TimelineEdits.MergeWithNext(t, t.Clips[0].Id).Timeline;
        Assert.Single(joined.Clips);
        Assert.Single(joined.Clips[0].Blurs);
    }

    [Fact]
    public void Merge_RefusesPiecesThatHideDifferentThings()
    {
        var t = TimelineEdits.Split(OneClip(), 4 * S).Timeline;
        t = TimelineEdits.AddBlur(t, t.Clips[0].Id, Area).Timeline;
        Assert.Same(t, TimelineEdits.MergeWithNext(t, t.Clips[0].Id).Timeline);
    }

    [Fact]
    public void Duplicate_CopiesTheBlurs_UnderNewIds()
    {
        var (t, _) = WithBlur();
        t = TimelineEdits.Duplicate(t, "c").Timeline;
        Assert.All(t.Clips, c => Assert.Single(c.Blurs));
        Assert.Null(TimelineEdits.Validate(t));
    }

    [Fact]
    public void Freeze_KeepsTheAreaWhereItWasAtThatMoment()
    {
        var (t, id) = WithBlur();
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.X, 5 * S, 0.0, KeyEasing.Linear).Timeline;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.X, 15 * S, 0.5, KeyEasing.Linear).Timeline;
        var frozen = TimelineEdits.InsertFreeze(t, 5 * S, Media);
        var hold = frozen.Timeline.Clips.Single(c => c.Hold);
        var still = Assert.Single(hold.Blurs);
        Assert.Null(still.Keyframes);
        Assert.Equal(0.25, still.Rect.X, 2);
        Assert.Null(TimelineEdits.Validate(frozen.Timeline));
    }

    [Fact]
    public void Freeze_OutsideTheBlur_HidesNothing()
    {
        var (t, id) = WithBlur();
        t = TimelineEdits.TrimBlur(t, id, TrimEdge.End, -8 * S, Media).Timeline;
        var frozen = TimelineEdits.InsertFreeze(t, 5 * S, Media).Timeline;
        Assert.Empty(frozen.Clips.Single(c => c.Hold).Blurs);
    }

    [Fact]
    public void Move_SlidesTheWindowAndItsMovement_InsideTheClip()
    {
        var (t, id) = WithBlur();
        Assert.Same(t, TimelineEdits.MoveBlur(t, id, 3 * S, Media).Timeline); // covers everything: nowhere to go
        t = TimelineEdits.TrimBlur(t, id, TrimEdge.End, -6 * S, Media).Timeline;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.X, 6 * S, 0.3).Timeline;
        var moved = TimelineEdits.MoveBlur(t, id, 2 * S, Media);
        Assert.Equal((2 * S, 6 * S), Window(moved.Timeline, id));
        Assert.Equal(8 * S, Blur(moved.Timeline, id).Keyframes!.Times().Single());
        Assert.Equal((6 * S, 10 * S), Window(TimelineEdits.MoveBlur(t, id, 60 * S, Media).Timeline, id));
    }

    [Fact]
    public void SplitAndDelete_WorkLikeOtherItems()
    {
        var (t, id) = WithBlur();
        var split = TimelineEdits.SplitItem(t, id, 4 * S);
        Assert.Equal(2, split.Timeline.Clips[0].Blurs.Count);
        Assert.Equal((0, 4 * S), Window(split.Timeline, id));
        Assert.Equal((4 * S, 10 * S), Window(split.Timeline, split.ClipId!));
        var left = TimelineEdits.DeleteItems(split.Timeline, [id]).Timeline;
        Assert.Equal(split.ClipId, Assert.Single(left.Clips[0].Blurs).Id);
        Assert.Single(left.Clips);
    }

    [Fact]
    public void KeyframeTimes_FollowSpeedAndReverse()
    {
        var (t, id) = WithBlur();
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.X, 8 * S, 0.3).Timeline;
        t = TimelineEdits.SetSpeed(t, "c", 2).Timeline;
        Assert.Equal(1_500_000, TimelineEdits.TimelineTimeOf(t, id, 8 * S));
        Assert.Equal(8 * S, TimelineEdits.ItemTimeAt(t, id, 1_500_000));
        t = TimelineEdits.SetReverse(t, "c", true).Timeline;
        Assert.Equal(8 * S, TimelineEdits.ItemTimeAt(t, id, TimelineEdits.TimelineTimeOf(t, id, 8 * S)));
        Assert.Null(TimelineEdits.ItemTimeAt(t, id, 60 * S));
    }

    [Fact]
    public void ABlurOnAPicture_AlwaysCoversIt()
    {
        var t = new Timeline { Clips = [new TimelineClip { Id = "c", MediaId = "p", Duration = 3 * S }] };
        t = TimelineEdits.AddBlur(t, "c", Area).Timeline;
        var id = t.Clips[0].Blurs[0].Id;
        Assert.Equal((0, 3 * S), Blurs.Window(t, 0, Blur(t, id), Media["p"]));
        Assert.Same(t, TimelineEdits.TrimBlur(t, id, TrimEdge.Start, S, Media).Timeline);
    }

    [Fact]
    public void SavedEdits_KeepTheirBlurs()
    {
        var (t, id) = WithBlur();
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Scale, 6 * S, 2).Timeline;
        t = TimelineEdits.UpdateBlur(t, id, b => b with { Style = BlurStyle.Solid, Shape = BlurShape.Oval, Color = "112233" }).Timeline;
        var project = new EditProject { Id = "e", Media = [Media["m"]], Timeline = t };
        var loaded = EditProjectStore.Deserialize(EditProjectStore.Serialize(project))!;
        Assert.Equal(t.Clips[0], loaded.Timeline.Clips[0]);
    }
}

/// <summary>When an export may copy the recording, and that quality, format and encoder choices count.</summary>
public sealed class StreamCopyTests
{
    private const long S = Ticks.PerSecond;

    private static EditProject Project(ExportSettings? export = null) => new()
    {
        Id = "e",
        Media = [new MediaRef { Id = "m", Path = "m.mp4", Duration = 20 * S, Width = 1920, Height = 1080, Fps = 60, AudioTracks = 4 }],
        Timeline = new Timeline { Clips = [new TimelineClip { Id = "c", MediaId = "m", SourceIn = S, Duration = 10 * S }] },
        Export = export ?? new ExportSettings(),
    };

    [Fact]
    public void AnUnchangedClip_IsCopied() => Assert.True(StreamCopy.IsPossible(Project()));

    [Theory]
    [InlineData(ExportQuality.High)]
    [InlineData(ExportQuality.Medium)]
    [InlineData(ExportQuality.Small)]
    public void AChosenQuality_IsRendered(ExportQuality quality) =>
        Assert.False(StreamCopy.IsPossible(Project(new ExportSettings { Quality = quality })));

    [Fact]
    public void AChosenFormatOrEncoder_IsRendered()
    {
        Assert.False(StreamCopy.IsPossible(Project(new ExportSettings { Codec = VideoCodec.Hevc })));
        Assert.False(StreamCopy.IsPossible(Project(new ExportSettings { Encoder = EncoderChoice.Cpu })));
        Assert.False(StreamCopy.IsPossible(Project(new ExportSettings { Encoder = EncoderChoice.Hardware })));
    }

    [Fact]
    public void ABlur_IsNeverSkipped()
    {
        var project = Project();
        project = project with { Timeline = TimelineEdits.AddBlur(project.Timeline, "c", new OverlayRect(0, 0, 0.5, 0.5)).Timeline };
        Assert.False(StreamCopy.IsPossible(project));
    }

    [Fact]
    public void EveryQualityLevel_AsksEachEncoderForSomethingElse()
    {
        foreach (var encoder in new[] { "libx264", "libx265", "h264_nvenc", "hevc_nvenc", "h264_amf", "hevc_amf", "h264_qsv", "hevc_qsv" })
        {
            var commands = Enum.GetValues<ExportQuality>().Select(q => string.Join(" ", TimelineRenderer.VideoEncoderArgs(encoder, q, 60))).ToList();
            Assert.Equal(commands.Count, commands.Distinct().Count());
        }
    }

    [Fact]
    public void OldEdits_LeftAtTheDefault_OpenAsOriginal()
    {
        EditProject Reload(EditProject p) => EditProjectStore.Deserialize(EditProjectStore.Serialize(p with { SchemaVersion = 4 }))!;
        Assert.Equal(ExportQuality.Original, Reload(Project(new ExportSettings { Quality = ExportQuality.High })).Export.Quality);
        // A choice someone made stays.
        Assert.Equal(ExportQuality.Small, Reload(Project(new ExportSettings { Quality = ExportQuality.Small })).Export.Quality);
        Assert.Equal(ExportQuality.High, Reload(Project(new ExportSettings { Quality = ExportQuality.High, PresetId = "youtube-1080" })).Export.Quality);
        var current = Project(new ExportSettings { Quality = ExportQuality.High });
        Assert.Equal(ExportQuality.High, EditProjectStore.Deserialize(EditProjectStore.Serialize(current))!.Export.Quality);
    }
}

/// <summary>
/// Real renders of blurred clips, checked pixel by pixel. The "secret" is a red box on green: if any frame of the
/// export has a red pixel, the blur missed. Skipped when the bundled ffmpeg isn't next to the test binaries.
/// </summary>
public sealed class BlurRenderTests : IDisposable
{
    private const long S = Ticks.PerSecond;
    private const int W = 640, H = 360;
    private static readonly MediaTools Tools = Ffmpeg.Tools;
    private readonly string _dir = Directory.CreateTempSubdirectory("cf-blur-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private byte[] Run(params string[] args)
    {
        var info = new ProcessStartInfo(Tools.FfmpegPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-y" }.Concat(args))
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        using var output = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(output);
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, errors.Result);
        return output.ToArray();
    }

    /// <summary>Green with a red 80×60 box whose left edge is at <paramref name="x"/> (an expression of t), top at 120.</summary>
    private async Task<MediaRef> Secret(string x = "100", double seconds = 4)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".mp4");
        var d = seconds.ToString(CultureInfo.InvariantCulture);
        Run("-f", "lavfi", "-i", $"color=0x00A000:s={W}x{H}:r=30:d={d}", "-f", "lavfi", "-i", $"color=0xFF0000:s=80x60:r=30:d={d}",
            "-filter_complex", $"[0][1]overlay=x='{x}':y=120", "-c:v", "libx264", "-crf", "10", "-pix_fmt", "yuv420p", path);
        return EditProject.MediaFromProbe(path, await Tools.ProbeAnyAsync(path, default));
    }

    private static Timeline One(MediaRef media, long sourceIn = 0, long? duration = null) => new()
    {
        Canvas = new CanvasSettings { Width = W, Height = H, Fps = 30 },
        Clips = [new TimelineClip { Id = "c", MediaId = media.Id, SourceIn = sourceIn, Duration = duration ?? media.Duration - sourceIn }],
    };

    private static OverlayRect Box(double x, double y, double w, double h) => new(x / W, y / H, w / W, h / H);

    /// <summary>Renders the edit and returns its frames as RGB.</summary>
    private async Task<List<byte[]>> Frames(Timeline timeline, params MediaRef[] media)
    {
        Assert.Null(TimelineEdits.Validate(timeline));
        var plan = TimelineRenderer.Build(new EditProject { Id = "e", Media = media, Timeline = timeline }, new RenderOptions());
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + "-out.mp4");
        try
        {
            await Tools.RenderAsync(plan.Arguments, plan.DurationSeconds, path, null, default);
        }
        catch (MediaToolException ex)
        {
            throw new MediaToolException($"{ex.Message} {ex.Details}", ex.Details);
        }
        var raw = Run("-i", path, "-f", "rawvideo", "-pix_fmt", "rgb24", "-");
        var size = timeline.Canvas.Width * timeline.Canvas.Height * 3;
        return Enumerable.Range(0, raw.Length / size).Select(i => raw.AsSpan(i * size, size).ToArray()).ToList();
    }

    private static int RedPixels(byte[] frame)
    {
        var count = 0;
        for (var i = 0; i < frame.Length; i += 3)
        {
            if (frame[i] > 110 && frame[i + 1] < 90)
                count++;
        }
        return count;
    }

    private static (int R, int G, int B) At(byte[] frame, int x, int y, int width = W) =>
        (frame[(y * width + x) * 3], frame[(y * width + x) * 3 + 1], frame[(y * width + x) * 3 + 2]);

    private static Timeline Solid(Timeline t, OverlayRect rect, BlurShape shape = BlurShape.Rectangle) =>
        TimelineEdits.AddBlur(t, t.Clips[0].Id, rect, new BlurRegion { Id = "", Style = BlurStyle.Solid, Shape = shape, Color = "0000FF" }).Timeline;

    [FfmpegFact]
    public async Task ASolidBlur_HidesTheBoxInEveryFrame_AndNothingElse()
    {
        var media = await Secret();
        var open = await Frames(One(media), media);
        Assert.All(open, f => Assert.InRange(RedPixels(f), 4000, 5500)); // the check itself can see the secret
        var frames = await Frames(Solid(One(media), Box(100, 120, 80, 60)), media);
        Assert.Equal(120, frames.Count);
        Assert.All(frames, f =>
        {
            Assert.Equal(0, RedPixels(f));
            Assert.True(At(f, 140, 150).B > 200);
            Assert.InRange(At(f, 90, 150).G, 140, 180); // just outside: untouched
            Assert.InRange(At(f, 190, 150).G, 140, 180);
        });
    }

    [FfmpegFact]
    public async Task AnOval_CoversItsMiddle_AndLeavesItsCorners()
    {
        var media = await Secret();
        var frames = await Frames(Solid(One(media), Box(80, 90, 120, 120), BlurShape.Oval), media);
        Assert.All(frames, f =>
        {
            Assert.Equal(0, RedPixels(f));
            Assert.True(At(f, 140, 150).B > 200);
            Assert.InRange(At(f, 84, 94).G, 140, 180);
        });
    }

    [FfmpegTheory]
    [InlineData(1.0, false)]
    [InlineData(2.0, false)]
    [InlineData(0.5, false)]
    [InlineData(1.0, true)]
    public async Task AMovingBlur_StaysOnTheBox(double speed, bool reverse)
    {
        var media = await Secret("100+60*t");
        // Trimmed, so the file's time and the clip's time differ.
        var t = Solid(One(media, S, 2 * S), Box(94, 114, 92, 72));
        var id = t.Clips[0].Blurs[0].Id;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.X, 0, 94.0 / W, KeyEasing.Linear).Timeline;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.X, 4 * S, (94 + 240.0) / W, KeyEasing.Linear).Timeline;
        t = TimelineEdits.SetSpeed(t, "c", speed).Timeline;
        t = TimelineEdits.SetReverse(t, "c", reverse).Timeline;
        var frames = await Frames(t, media);
        Assert.Equal((int)Math.Round(60 / speed), frames.Count);
        Assert.All(frames, f => Assert.Equal(0, RedPixels(f)));
        Assert.All(frames, f => Assert.InRange(At(f, 20, 20).G, 140, 180));
    }

    [FfmpegFact]
    public async Task AGrowingBlur_GrowsAroundItsCenter()
    {
        var media = await Secret();
        var t = Solid(One(media), Box(290, 150, 60, 60));
        var id = t.Clips[0].Blurs[0].Id;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Scale, 0, 1, KeyEasing.Linear).Timeline;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Scale, 4 * S, 4, KeyEasing.Linear).Timeline;
        var frames = await Frames(t, media);
        Assert.True(At(frames[0], 320, 180).B > 200);
        Assert.InRange(At(frames[0], 270, 180).G, 140, 180);
        Assert.True(At(frames[^1], 210, 180).B > 200);
        Assert.True(At(frames[^1], 430, 180).B > 200);
    }

    [FfmpegFact]
    public async Task ATrimmedBlur_CoversItsFirstAndLastFrame_AndNoMore()
    {
        var media = await Secret();
        var t = Solid(One(media), Box(96, 116, 88, 68));
        var id = t.Clips[0].Blurs[0].Id;
        var byId = new Dictionary<string, MediaRef> { [media.Id] = media };
        t = TimelineEdits.TrimBlur(t, id, TrimEdge.Start, S, byId).Timeline;
        t = TimelineEdits.TrimBlur(t, id, TrimEdge.End, -S, byId).Timeline;
        var frames = await Frames(t, media);
        for (var i = 30; i < 90; i++)
            Assert.Equal(0, RedPixels(frames[i]));
        Assert.True(RedPixels(frames[28]) > 4000);
        Assert.True(RedPixels(frames[91]) > 4000);
    }

    [FfmpegFact]
    public async Task ZoomCropSplitAndTransitions_DontUncoverIt()
    {
        var media = await Secret("100+60*t");
        var t = Solid(One(media), Box(94, 114, 92, 72));
        var id = t.Clips[0].Blurs[0].Id;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.X, 0, 94.0 / W, KeyEasing.Linear).Timeline;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.X, 4 * S, (94 + 240.0) / W, KeyEasing.Linear).Timeline;
        // Remove the middle: the transition then plays a few frames from the removed part on both sides.
        t = TimelineEdits.DeleteRange(t, 3 * S / 2, 5 * S / 2).Timeline;
        t = TimelineEdits.SetTransition(t, t.Clips[0].Id, TransitionKind.Fade, S / 2).Timeline;
        t = TimelineEdits.Update(t, t.Clips[1].Id, c => c with { Motion = new Motion { Zoom = 1.6, PanX = -0.3 } }).Timeline;
        t = TimelineEdits.InsertFreeze(t, S / 2, new Dictionary<string, MediaRef> { [media.Id] = media }, S / 2).Timeline;
        Assert.All(await Frames(t, media), f => Assert.Equal(0, RedPixels(f)));

        foreach (var fill in Enum.GetValues<FrameFill>())
        {
            var vertical = t with { Canvas = new CanvasSettings { Width = 360, Height = 640, Fps = 30 }, Fill = fill };
            Assert.All(await Frames(vertical, media), f => Assert.Equal(0, RedPixels(f)));
        }
    }

    [FfmpegTheory]
    [InlineData(BlurStyle.Pixelate)]
    [InlineData(BlurStyle.Blur)]
    public async Task PixelateAndBlur_RemoveTheDetail_InsideOnly(BlurStyle style)
    {
        // One-pixel-scale noise: all detail, so what's left of it can be measured.
        var path = Path.Combine(_dir, "noise.mp4");
        Run("-f", "lavfi", "-i", $"color=gray:s={W}x{H}:r=30:d=1,noise=alls=90:allf=t", "-c:v", "libx264", "-crf", "8", "-pix_fmt", "yuv420p", path);
        var media = EditProject.MediaFromProbe(path, await Tools.ProbeAnyAsync(path, default));
        var t = TimelineEdits.AddBlur(One(media), "c", Box(160, 90, 320, 180), new BlurRegion { Id = "", Style = style }).Timeline;
        var before = await Frames(One(media), media);
        var after = await Frames(t, media);
        Assert.Equal(before.Count, after.Count);
        for (var i = 0; i < after.Count; i++)
        {
            Assert.True(Detail(after[i], 170, 100, 300, 160) < Detail(before[i], 170, 100, 300, 160) / 6);
            Assert.InRange(Detail(after[i], 10, 10, 130, 340) / Detail(before[i], 10, 10, 130, 340), 0.8, 1.2);
        }
    }

    /// <summary>Mean difference between neighboring pixels.</summary>
    private static double Detail(byte[] frame, int x, int y, int w, int h)
    {
        double sum = 0;
        for (var row = y; row < y + h; row++)
        {
            for (var column = x; column < x + w - 1; column++)
                sum += Math.Abs(At(frame, column, row).G - At(frame, column + 1, row).G);
        }
        return sum / (w * h);
    }
}
