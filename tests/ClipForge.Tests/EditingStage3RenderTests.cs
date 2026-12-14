using System.Diagnostics;
using System.Globalization;
using ClipForge.Core.Editing;

namespace ClipForge.Tests;

/// <summary>Real renders of stage-3 features: color looks match the formula, text pictures and animated overlays render.</summary>
public sealed partial class EditingRenderTests
{
    /// <summary>The colour at the centre of the frame at <paramref name="second"/> (0..1 per channel).</summary>
    private (double R, double G, double B) CenterPixel(string video, double second, int width, int height)
    {
        var raw = Path.Combine(_dir, Path.GetFileNameWithoutExtension(video) + ".rgb");
        var info = new ProcessStartInfo(Tools!.FfmpegPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in new[]
                 {
                     "-hide_banner", "-loglevel", "error", "-y", "-ss", F(second), "-i", video, "-frames:v", "1",
                     "-vf", string.Create(CultureInfo.InvariantCulture, $"crop=8:8:{width / 2 - 4}:{height / 2 - 4},scale=1:1:flags=area"),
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

    [FfmpegTheory]
    [InlineData(0, 0, 1.1, 0)]      // black and white
    [InlineData(0.6, 1.05, 1, 0)]   // warm
    [InlineData(0, 1.3, 1.2, 0.05)] // contrast + brightness
    public async Task ColorLook_ExportMatchesTheFormula(double temperature, double saturation, double contrast, double brightness)
    {
        var flat = await Probe(Generate("flat.mp4", "-f", "lavfi", "-i", "color=c=0x4a7fb5:s=320x180:r=30:d=2",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo:d=2", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest"));
        var look = new ColorAdjust { Temperature = temperature, Saturation = saturation, Contrast = contrast, Brightness = brightness };
        var t = TimelineEdits.Insert(Canvas(320, 180), [flat]).Timeline;
        var plain = await Render(new EditProject { Id = "c0", Media = [flat], Timeline = t }, "plain.mp4");
        var graded = TimelineEdits.SetColor(t, t.Clips[0].Id, look).Timeline;
        await Render(new EditProject { Id = "c1", Media = [flat], Timeline = graded }, "graded.mp4");
        Assert.True(plain.DurationSeconds > 1.9);

        var before = CenterPixel(Path.Combine(_dir, "plain.mp4"), 1, 320, 180);
        var after = CenterPixel(Path.Combine(_dir, "graded.mp4"), 1, 320, 180);
        var expected = look.Apply(before.R, before.G, before.B);
        // yuv420p round trips cost a few levels; the formula itself must match.
        const double tolerance = 6 / 255.0;
        Assert.InRange(after.R, expected.R - tolerance, expected.R + tolerance);
        Assert.InRange(after.G, expected.G - tolerance, expected.G + tolerance);
        Assert.InRange(after.B, expected.B - tolerance, expected.B + tolerance);
    }

    [FfmpegFact]
    public async Task TextPicturesCaptionsAndAnimatedOverlays_Render()
    {
        var video = await Video("a.mp4", 4);
        var logo = await Probe(Generate("logo.png", "-f", "lavfi", "-i", "color=c=0xE04A8A:s=200x100", "-frames:v", "1"));
        // Stand-ins for the app's rendered text (a transparent PNG with something drawn on it).
        var textPng = Generate("text.png", "-f", "lavfi", "-i", "color=c=0xFFFFFF@0.0:s=300x60,format=rgba,drawbox=x=10:y=10:w=280:h=40:color=white@1:t=fill", "-frames:v", "1");
        var cuePng = Generate("cue.png", "-f", "lavfi", "-i", "color=c=0x000000@0.6:s=400x50,format=rgba", "-frames:v", "1");

        var t = TimelineEdits.Insert(Canvas(), [video]).Timeline;
        var ov = TimelineEdits.AddOverlay(t, logo, S / 2);
        t = TimelineEdits.UpdateOverlay(ov.Timeline, ov.ClipId!, o => o with { Opacity = 0.7, AnimateIn = ItemAnimation.SlideRight, AnimateOut = ItemAnimation.Fade }).Timeline;
        var text = TimelineEdits.AddText(t, 0, "Hello");
        t = TimelineEdits.UpdateText(text.Timeline, text.ClipId!, x => x with { AnimateIn = ItemAnimation.SlideUp, Opacity = 0.9 }).Timeline;
        var cue = TimelineEdits.AddCaption(t, S, "A caption");
        t = cue.Timeline;
        var images = new Dictionary<string, TextImage>
        {
            [text.ClipId!] = new(textPng, 300, 60),
            [cue.ClipId!] = new(cuePng, 400, 50),
        };
        var plan = TimelineRenderer.Build(new EditProject { Id = "s3", Media = [video, logo], Timeline = t }, new RenderOptions { TextImages = images });
        var info = await Tools.RenderAsync(plan.Arguments, plan.DurationSeconds, Path.Combine(_dir, "s3.mp4"), null, default);
        Assert.InRange(info.DurationSeconds, 3.95, 4.1);

        // The caption box darkens the frame around its centre while it's on screen (1 s .. 3.5 s).
        var during = CenterPixel(Path.Combine(_dir, "s3.mp4"), 2, 640, 2 * (int)(360 * t.CaptionY));
        var after = CenterPixel(Path.Combine(_dir, "s3.mp4"), 3.8, 640, 2 * (int)(360 * t.CaptionY));
        Assert.True(during.R + during.G + during.B < after.R + after.G + after.B, "caption box should darken the frame");
    }

    [Fact]
    public void MissingTextPicture_IsAClearError()
    {
        var t = TimelineEdits.AddText(TimelineEdits.Insert(Canvas(), [new MediaRef { Id = "v", Path = "v.mp4", Kind = MediaKind.Video, Duration = 4 * S, Width = 640, Height = 360, AudioTracks = 1 }]).Timeline, 0).Timeline;
        Assert.Throws<InvalidOperationException>(() => TimelineRenderer.Build(new EditProject
        {
            Id = "x", Media = [new MediaRef { Id = "v", Path = "v.mp4", Kind = MediaKind.Video, Duration = 4 * S, Width = 640, Height = 360, AudioTracks = 1 }], Timeline = t,
        }, new RenderOptions()));
    }
}
