using ClipForge.Core.Editing;

namespace ClipForge.Tests;

/// <summary>Color looks, text items, captions and SRT (editor stage 3).</summary>
public class EditingStage3Tests
{
    private const long S = Ticks.PerSecond;

    private static readonly MediaRef Video = new()
    {
        Id = "m1", Path = "a.mp4", Kind = MediaKind.Video, Duration = 10 * S, Width = 1920, Height = 1080, Fps = 60, AudioTracks = 1,
    };

    private static Timeline OneClip() => TimelineEdits.Insert(new Timeline(), [Video]).Timeline;

    [Fact]
    public void ColorAdjust_NeutralLeavesColoursAlone()
    {
        var (r, g, b) = ColorAdjust.Neutral.Apply(0.2, 0.4, 0.6);
        Assert.Equal(0.2, r, 6);
        Assert.Equal(0.4, g, 6);
        Assert.Equal(0.6, b, 6);
    }

    [Fact]
    public void ColorAdjust_ZeroSaturationGivesGreyOfTheSameLuma()
    {
        var (r, g, b) = new ColorAdjust { Saturation = 0 }.Apply(0.2, 0.4, 0.6);
        var luma = 0.2126 * 0.2 + 0.7152 * 0.4 + 0.0722 * 0.6;
        Assert.Equal(luma, r, 6);
        Assert.Equal(luma, g, 6);
        Assert.Equal(luma, b, 6);
    }

    [Fact]
    public void ColorAdjust_WarmRaisesRedAndLowersBlue()
    {
        var (r, _, b) = new ColorAdjust { Temperature = 1 }.Apply(0.5, 0.5, 0.5);
        Assert.True(r > 0.5);
        Assert.True(b < 0.5);
    }

    [Fact]
    public void SetColor_NeutralLookClearsIt()
    {
        var t = OneClip();
        var id = t.Clips[0].Id;
        t = TimelineEdits.SetColor(t, id, new ColorAdjust { Saturation = 0 }).Timeline;
        Assert.NotNull(t.Clips[0].Color);
        t = TimelineEdits.SetColor(t, id, ColorAdjust.Neutral).Timeline;
        Assert.Null(t.Clips[0].Color);
    }

    [Fact]
    public void SetColor_ClampsOutOfRangeValues()
    {
        var t = OneClip();
        t = TimelineEdits.SetColor(t, t.Clips[0].Id, new ColorAdjust { Contrast = 9, Brightness = -3 }).Timeline;
        Assert.Equal(ColorAdjust.MaxContrast, t.Clips[0].Color!.Contrast);
        Assert.Equal(ColorAdjust.MinBrightness, t.Clips[0].Color!.Brightness);
    }

    [Fact]
    public void AddText_UsesTheFirstTrackWithRoom()
    {
        var t = OneClip();
        t = TimelineEdits.AddText(t, 0).Timeline;
        t = TimelineEdits.AddText(t, S).Timeline;   // overlaps the first → T2
        t = TimelineEdits.AddText(t, 5 * S).Timeline; // free on T1 again
        Assert.Equal([0, 1, 0], t.Texts.OrderBy(x => x.Start).Select(x => x.Track));
        Assert.Null(TimelineEdits.Validate(t));
    }

    [Fact]
    public void MoveText_ToAnotherTrackFindsFreeSpace()
    {
        var t = OneClip();
        t = TimelineEdits.AddText(t, 0).Timeline;
        var second = TimelineEdits.AddText(t, 4 * S);
        t = TimelineEdits.MoveText(second.Timeline, second.ClipId!, S, track: 0).Timeline;
        var moved = t.Texts.Single(x => x.Id == second.ClipId);
        Assert.Equal(0, moved.Track);
        Assert.Equal(TimelineEdits.DefaultTextDuration, moved.Start); // pushed past the first item
        Assert.Null(TimelineEdits.Validate(t));
    }

    [Fact]
    public void SplitAndDelete_WorkOnTextAndCaptions()
    {
        var t = OneClip();
        var text = TimelineEdits.AddText(t, 0);
        var cue = TimelineEdits.AddCaption(text.Timeline, 0, "hi");
        t = TimelineEdits.SplitItem(cue.Timeline, text.ClipId!, S).Timeline;
        t = TimelineEdits.SplitItem(t, cue.ClipId!, S).Timeline;
        Assert.Equal(2, t.Texts.Count);
        Assert.Equal(2, t.Captions.Count);
        Assert.Null(TimelineEdits.Validate(t));
        t = TimelineEdits.DeleteItems(t, [.. t.Texts.Select(x => x.Id), .. t.Captions.Select(c => c.Id)]).Timeline;
        Assert.Empty(t.Texts);
        Assert.Empty(t.Captions);
        Assert.Single(t.Clips); // the main track is untouched
    }

    [Fact]
    public void ReplaceCaptions_TrimsOverlapsAndDropsEmptyCues()
    {
        var t = TimelineEdits.ReplaceCaptions(OneClip(), [(0, 3 * S, "a"), (2 * S, 4 * S, "b"), (5 * S, 5 * S, "zero")]).Timeline;
        Assert.Equal(2, t.Captions.Count);
        Assert.Equal(2 * S, t.Captions[0].End);
        Assert.Null(TimelineEdits.Validate(t));
    }

    [Fact]
    public void Slice_KeepsTextAndCaptionsInsideTheWindow()
    {
        var t = TimelineEdits.AddText(OneClip(), S).Timeline;   // 1 s .. 4 s
        t = TimelineEdits.AddCaption(t, 6 * S, "late").Timeline;
        var sliced = TimelineSlicer.Slice(t, 2 * S, 5 * S);
        var text = Assert.Single(sliced.Texts);
        Assert.Equal(0, text.Start);
        Assert.Equal(2 * S, text.Duration);
        Assert.Empty(sliced.Captions);
    }

    [Fact]
    public void ItemMotion_SlideComesInFromItsSideAndSettles()
    {
        var (alpha0, dx0, _) = ItemMotion.At(ItemAnimation.SlideLeft, ItemAnimation.None, S, 0, 4 * S, 0);
        var (alpha1, dx1, _) = ItemMotion.At(ItemAnimation.SlideLeft, ItemAnimation.None, S, 0, 4 * S, 2 * S);
        Assert.Equal(0, alpha0, 6);
        Assert.Equal(ItemMotion.SlideDistance, dx0, 6); // starts to the right, moving left
        Assert.Equal(1, alpha1, 6);
        Assert.Equal(0, dx1, 6);
    }

    [Fact]
    public void Srt_ParsesCommonVariations()
    {
        const string srt = "﻿1\r\n00:00:01,000 --> 00:00:02,500\r\n<i>Hello</i>\r\nthere\r\n\r\n\r\n00:00:03.25 --> 00:00:04\nNo number\n2\n00:00:05,000 --> 00:00:06,000\n{\\an8}Top\n";
        var cues = Srt.Parse(srt);
        Assert.Equal(3, cues.Count);
        Assert.Equal((1 * S, 2_500_000L, "Hello\nthere"), cues[0]);
        Assert.Equal((3_250_000L, 4 * S, "No number"), cues[1]);
        Assert.Equal("Top", cues[2].Text);
    }

    [Fact]
    public void Srt_RoundTrips()
    {
        var cues = new[]
        {
            new CaptionCue { Id = "a", Start = 1_234_000, Duration = 2 * S, Text = "One\nTwo" },
            new CaptionCue { Id = "b", Start = 3_661_000_000, Duration = S, Text = "Late" },
        };
        var text = Srt.Write(cues);
        Assert.Contains("01:01:01,000 --> 01:01:02,000", text, StringComparison.Ordinal);
        var parsed = Srt.Parse(text);
        Assert.Equal(cues.Select(c => (c.Start, c.End, c.Text)), parsed);
    }

    [Fact]
    public void Schema2Project_LoadsWithNoStage3Items()
    {
        var project = new EditProject { Id = "p", Timeline = OneClip() };
        var json = EditProjectStore.Serialize(project).Replace("\"SchemaVersion\": 3", "\"SchemaVersion\": 2", StringComparison.Ordinal);
        var loaded = EditProjectStore.Deserialize(json);
        Assert.NotNull(loaded);
        Assert.Empty(loaded!.Timeline.Texts);
        Assert.Null(loaded.Timeline.Clips[0].Color);
        Assert.Equal(EditProject.CurrentSchemaVersion, loaded.SchemaVersion);
    }
}
