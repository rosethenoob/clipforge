using System.Diagnostics;
using System.Globalization;
using ClipForge.Core.Editing;

namespace ClipForge.Tests;

/// <summary>Real renders of keyframed position, size, opacity, rotation, zoom and volume.</summary>
public sealed partial class EditingRenderTests
{
    /// <summary>Average colour of a 4×4 block centred on (<paramref name="x"/>, <paramref name="y"/>) at <paramref name="second"/>.</summary>
    private (double R, double G, double B) PixelAt(string video, double second, int x, int y)
    {
        var raw = Path.Combine(_dir, $"px-{Guid.NewGuid():N}.rgb");
        var info = new ProcessStartInfo(Tools!.FfmpegPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in new[]
                 {
                     "-hide_banner", "-loglevel", "error", "-y", "-ss", F(second), "-i", video, "-frames:v", "1",
                     "-vf", string.Create(CultureInfo.InvariantCulture, $"crop=4:4:{x - 2}:{y - 2},scale=1:1:flags=area"),
                     "-f", "rawvideo", "-pix_fmt", "rgb24", raw,
                 })
            info.ArgumentList.Add(arg);
        using (var process = Process.Start(info)!)
        {
            var errors = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, errors);
        }
        var bytes = File.ReadAllBytes(raw);
        return (bytes[0] / 255.0, bytes[1] / 255.0, bytes[2] / 255.0);
    }

    private Task<MediaRef> BlackVideo(string name, double seconds) =>
        Probe(Generate(name, "-f", "lavfi", "-i", string.Create(CultureInfo.InvariantCulture, $"color=c=black:s=640x360:r=30:d={seconds}"),
            "-f", "lavfi", "-i", string.Create(CultureInfo.InvariantCulture, $"sine=frequency=440:duration={seconds}"),
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest"));

    private static bool IsRed((double R, double G, double B) c) => c.R > 0.6 && c.G < 0.3 && c.B < 0.3;

    [FfmpegFact]
    public async Task KeyframedOverlay_MovesGrowsAndFades()
    {
        var black = await BlackVideo("black.mp4", 3);
        var red = await Probe(Generate("red.png", "-f", "lavfi", "-i", "color=c=red:s=64x64", "-frames:v", "1"));
        var t = TimelineEdits.Insert(Canvas(), [black]).Timeline;
        // 64 px square (0.1 of the width) whose corner travels from x=0.05 to x=0.75 over 0..2 s.
        var added = TimelineEdits.AddOverlay(t, red, 0, new OverlayRect(0.05, 0.4, 0.1, 64 / 360.0));
        var id = added.ClipId!;
        // A still overlay is 3 s long, like the video.
        t = TimelineEdits.SetKeyframe(added.Timeline, id, AnimatedProperty.X, 0, 0.05, KeyEasing.Linear).Timeline;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.X, 2 * S, 0.75).Timeline;
        // Size doubles, and it fades from half to full opacity, over the same time; rotation just has to render.
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Scale, 0, 1, KeyEasing.Linear).Timeline;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Scale, 2 * S, 2).Timeline;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Opacity, 0, 0.5, KeyEasing.Linear).Timeline;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Opacity, 2 * S, 1).Timeline;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Rotation, 2 * S, 0).Timeline;

        var info = await Render(new EditProject { Id = "kf", Media = [black, red], Timeline = t }, "kf.mp4");
        Assert.InRange(info.DurationSeconds, 2.95, 3.1);
        var file = Path.Combine(_dir, "kf.mp4");
        var y = (int)(360 * (0.4 + 64 / 360.0 / 2));

        // Start: a half-transparent square around x = 0.1 of the frame.
        var start = PixelAt(file, 0.02, 64, y);
        Assert.InRange(start.R, 0.35, 0.65);
        Assert.True(PixelAt(file, 0.02, 520, y).R < 0.1, "nothing on the right at the start");
        // End: fully opaque at its new place, twice as big (128 px around centre x = 0.8 → 512 px).
        Assert.True(IsRed(PixelAt(file, 2.5, 512, y)), "square should have moved right");
        Assert.True(IsRed(PixelAt(file, 2.5, 512 - 56, y)), "square should have doubled in size");
        Assert.True(PixelAt(file, 2.5, 64, y).R < 0.1, "nothing left behind");
    }

    [FfmpegFact]
    public async Task KeyframedText_UsesItsPictureAndMoves()
    {
        var black = await BlackVideo("black.mp4", 2);
        var png = Generate("text.png", "-f", "lavfi", "-i", "color=c=red:s=60x40,format=rgba", "-frames:v", "1");
        var t = TimelineEdits.Insert(Canvas(), [black]).Timeline;
        var text = TimelineEdits.AddText(t, 0, "Go");
        var id = text.ClipId!;
        t = TimelineEdits.UpdateText(text.Timeline, id, x => x with { Y = 0.5 }).Timeline;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.X, 0, 0.2, KeyEasing.Hold).Timeline;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.X, S, 0.8).Timeline;
        t = t with { Texts = t.Texts.Select(x => x with { AnimateIn = ItemAnimation.None, AnimateOut = ItemAnimation.None }).ToList() };
        var plan = TimelineRenderer.Build(new EditProject { Id = "kt", Media = [black], Timeline = t },
            new RenderOptions { TextImages = new Dictionary<string, TextImage> { [id] = new(png, 60, 40) } });
        var file = Path.Combine(_dir, "kt.mp4");
        await Tools.RenderAsync(plan.Arguments, plan.DurationSeconds, file, null, default);

        // Hold: stays at 0.2 until the next key, then jumps to 0.8.
        Assert.True(IsRed(PixelAt(file, 0.5, 128, 180)));
        Assert.True(IsRed(PixelAt(file, 1.5, 512, 180)));
        Assert.True(PixelAt(file, 1.5, 128, 180).R < 0.1);
    }

    [FfmpegFact]
    public async Task KeyframedZoom_ZoomsIn()
    {
        // Left half white, right half black: zooming 3× into the left edge fills the frame with white.
        var split = await Probe(Generate("halves.mp4", "-f", "lavfi", "-i", "color=c=black:s=640x360:r=30:d=2,drawbox=x=0:y=0:w=320:h=360:color=white:t=fill",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo:d=2", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest"));
        var t = TimelineEdits.Insert(Canvas(), [split]).Timeline;
        var id = t.Clips[0].Id;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Zoom, 0, 1, KeyEasing.Hold).Timeline;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Zoom, S, 3).Timeline;
        t = TimelineEdits.Update(t, id, c => c with { Motion = c.Motion with { PanX = -1 } }).Timeline;
        await Render(new EditProject { Id = "kz", Media = [split], Timeline = t }, "kz.mp4");
        var file = Path.Combine(_dir, "kz.mp4");

        Assert.True(PixelAt(file, 0.5, 600, 180).R < 0.15, "not zoomed yet: right side black");
        Assert.True(PixelAt(file, 1.5, 600, 180).R > 0.85, "zoomed into the white half");
    }

    [FfmpegFact]
    public async Task KeyframedVolume_ClipAndLaneGetQuietWhereKeyed()
    {
        var video = await Video("tone.mp4", 4);
        var t = TimelineEdits.Insert(Canvas(), [video]).Timeline;
        var id = t.Clips[0].Id;
        // Silent for the first 2 s, then full volume.
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Volume, 0, 0, KeyEasing.Hold).Timeline;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Volume, 2 * S, 1).Timeline;
        await Render(new EditProject { Id = "kv", Media = [video], Timeline = t }, "kv.mp4");
        var file = Path.Combine(_dir, "kv.mp4");
        Assert.True(await MeanVolume(file, 0.2, 1.5) < -60, "keyed silent");
        Assert.True(await MeanVolume(file, 2.3, 1.2) > -30, "keyed loud");

        // The same on a music lane, on a silent picture: loud first, then silent.
        var quiet = await Video("quiet.mp4", 4, silent: true);
        var music = await Probe(Generate("music.mp3", "-f", "lavfi", "-i", "sine=frequency=330:duration=4", "-c:a", "libmp3lame"));
        var lane = TimelineEdits.Insert(Canvas(), [quiet]).Timeline;
        var added = TimelineEdits.AddAudioClip(lane, music, 0);
        lane = TimelineEdits.SetKeyframe(added.Timeline, added.ClipId!, AnimatedProperty.Volume, 0, 1, KeyEasing.Hold).Timeline;
        lane = TimelineEdits.SetKeyframe(lane, added.ClipId!, AnimatedProperty.Volume, 2 * S, 0).Timeline;
        await Render(new EditProject { Id = "kl", Media = [quiet, music], Timeline = lane }, "kl.mp4");
        var laneFile = Path.Combine(_dir, "kl.mp4");
        Assert.True(await MeanVolume(laneFile, 0.2, 1.5) > -30, "lane loud before the key");
        Assert.True(await MeanVolume(laneFile, 2.3, 1.2) < -60, "lane silent after the key");
    }
}
