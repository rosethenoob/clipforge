using ClipForge.Core.Editing;

namespace ClipForge.Tests;

/// <summary>Keyframes: interpolation, edits, and how splits, trims and speed changes keep animations in place.</summary>
public class EditingKeyframeTests
{
    private const long S = Ticks.PerSecond;

    private static readonly MediaRef Video = new()
    {
        Id = "m1", Path = "a.mp4", Kind = MediaKind.Video, Duration = 10 * S, Width = 1920, Height = 1080, Fps = 60, AudioTracks = 1,
    };

    private static readonly MediaRef Logo = new() { Id = "logo", Path = "logo.png", Kind = MediaKind.Image, Width = 512, Height = 512 };

    private static IReadOnlyDictionary<string, MediaRef> Media => new Dictionary<string, MediaRef> { ["m1"] = Video, ["logo"] = Logo };

    /// <summary>One 10 s clip whose zoom goes 1 → 2 over 0..4 s with the given easing.</summary>
    private static Timeline ZoomingClip(KeyEasing easing = KeyEasing.Linear)
    {
        var t = TimelineEdits.Insert(new Timeline(), [Video]).Timeline;
        var id = t.Clips[0].Id;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Zoom, 0, 1, easing).Timeline;
        return TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Zoom, 4 * S, 2).Timeline;
    }

    [Theory]
    [InlineData(KeyEasing.Linear, 1 * S, 1.25)]
    [InlineData(KeyEasing.Linear, 2 * S, 1.5)]
    [InlineData(KeyEasing.Smooth, 1 * S, 1.15625)] // smoothstep(0.25) = 0.15625
    [InlineData(KeyEasing.Smooth, 2 * S, 1.5)]
    [InlineData(KeyEasing.Hold, 3 * S, 1)]
    public void ValueAt_FollowsTheEasing(KeyEasing easing, long time, double expected)
    {
        var clip = ZoomingClip(easing).Clips[0];
        Assert.Equal(expected, clip.ValueAt(AnimatedProperty.Zoom, time), 4);
    }

    [Fact]
    public void ValueAt_HoldsTheEndValuesOutsideTheKeys()
    {
        var clip = ZoomingClip().Clips[0];
        Assert.Equal(1, clip.ValueAt(AnimatedProperty.Zoom, -S), 6);
        Assert.Equal(2, clip.ValueAt(AnimatedProperty.Zoom, 8 * S), 6);
        // Properties without keys use the clip's own value.
        Assert.Equal(clip.Volume, clip.ValueAt(AnimatedProperty.Volume, S), 6);
    }

    [Fact]
    public void SetKeyframe_ReplacesAKeyOnTheSameFrame()
    {
        var t = ZoomingClip();
        var id = t.Clips[0].Id;
        // 4 ms off at 60 fps is still the same frame.
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Zoom, 4 * S + 4000, 3).Timeline;
        var keys = t.Clips[0].Keyframes!.Track(AnimatedProperty.Zoom)!.Keys;
        Assert.Equal(2, keys.Count);
        Assert.Equal(3, keys[1].Value, 6);
    }

    [Fact]
    public void SetKeyframe_RefusesOutsideTheItemAndUnsupportedProperties()
    {
        var t = TimelineEdits.Insert(new Timeline(), [Video]).Timeline;
        var id = t.Clips[0].Id;
        Assert.Same(t, TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Zoom, 11 * S, 2).Timeline);
        Assert.Same(t, TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Rotation, S, 30).Timeline);
        // Values are kept in range.
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Zoom, S, 50).Timeline;
        Assert.Equal(8, t.Clips[0].ValueAt(AnimatedProperty.Zoom, S), 6);
    }

    [Fact]
    public void LockedTrack_RefusesKeyframes()
    {
        var t = TimelineEdits.Insert(new Timeline(), [Video]).Timeline with { VideoLocked = true };
        Assert.Same(t, TimelineEdits.SetKeyframe(t, t.Clips[0].Id, AnimatedProperty.Zoom, S, 2).Timeline);
    }

    [Fact]
    public void Split_KeepsTheCurveExactlyOnBothHalves()
    {
        var t = ZoomingClip(KeyEasing.Smooth);
        var before = Enumerable.Range(0, 11).Select(i => t.Clips[0].ValueAt(AnimatedProperty.Zoom, i * S / 2)).ToList();
        var split = TimelineEdits.Split(t, 2 * S).Timeline;
        Assert.Equal(2, split.Clips.Count);
        for (var i = 0; i <= 10; i++)
        {
            var time = i * S / 2;
            var value = time < 2 * S
                ? split.Clips[0].ValueAt(AnimatedProperty.Zoom, time)
                : split.Clips[1].ValueAt(AnimatedProperty.Zoom, time - 2 * S);
            Assert.Equal(before[i], value, 6);
        }
        Assert.Equal(KeyframeTimesInside(split.Clips[1]), [2 * S]);
    }

    private static IReadOnlyList<long> KeyframeTimesInside(IAnimatedItem item) => TimelineEdits.VisibleKeyTimes(new Timeline(), item);

    [Fact]
    public void TrimStart_KeepsKeysOnTheSameMomentOfThePicture()
    {
        var t = ZoomingClip();
        var trimmed = TimelineEdits.TrimStart(t, t.Clips[0].Id, S, Media).Timeline;
        // What was 2 s into the clip is now 1 s in.
        Assert.Equal(1.5, trimmed.Clips[0].ValueAt(AnimatedProperty.Zoom, S), 4);
        Assert.Equal(-S, trimmed.Clips[0].Keyframes!.Track(AnimatedProperty.Zoom)!.Keys[0].Time);
    }

    [Fact]
    public void SetSpeed_StretchesKeyTimes()
    {
        var t = ZoomingClip();
        var faster = TimelineEdits.SetSpeed(t, t.Clips[0].Id, 2).Timeline;
        Assert.InRange(faster.Clips[0].Keyframes!.Track(AnimatedProperty.Zoom)!.Keys[1].Time, 2 * S - 1000, 2 * S + 1000);
    }

    [Fact]
    public void ClearKeyframes_KeepsTheValueAsTheFixedOne()
    {
        var t = ZoomingClip();
        var id = t.Clips[0].Id;
        var cleared = TimelineEdits.ClearKeyframes(t, id, AnimatedProperty.Zoom, 1.5).Timeline;
        Assert.Null(cleared.Clips[0].Keyframes);
        Assert.Equal(1.5, cleared.Clips[0].Motion.Zoom, 6);
    }

    [Fact]
    public void MoveKeyframes_MovesAndMerges()
    {
        var t = ZoomingClip();
        var id = t.Clips[0].Id;
        var moved = TimelineEdits.MoveKeyframes(t, id, 4 * S, 6 * S).Timeline;
        Assert.Equal([0L, 6 * S], moved.Clips[0].Keyframes!.Times());
        // Dropping one key on the other leaves one.
        var merged = TimelineEdits.MoveKeyframes(moved, id, 6 * S, 0).Timeline;
        Assert.Single(merged.Clips[0].Keyframes!.Times());
    }

    [Fact]
    public void RemoveKeyframe_LastKeyLeavesNoAnimation()
    {
        var t = ZoomingClip();
        var id = t.Clips[0].Id;
        t = TimelineEdits.RemoveKeyframe(t, id, AnimatedProperty.Zoom, 0).Timeline;
        t = TimelineEdits.RemoveKeyframe(t, id, null, 4 * S).Timeline;
        Assert.Null(t.Clips[0].Keyframes);
    }

    [Fact]
    public void Freeze_KeepsTheFramingOfThatMoment()
    {
        var t = ZoomingClip();
        var frozen = TimelineEdits.InsertFreeze(t, 2 * S, Media);
        var hold = frozen.Timeline.Clips.First(c => c.Hold);
        Assert.Equal(1.5, hold.Motion.Zoom, 2);
        Assert.Null(hold.Keyframes);
    }

    [Fact]
    public void AnimatedPieces_DoNotMerge()
    {
        var t = TimelineEdits.Split(ZoomingClip(), 6 * S).Timeline;
        Assert.False(TimelineEdits.CanMerge(t.Clips[0], t.Clips[1]));
    }

    [Fact]
    public void DetachAudio_TakesTheVolumeAnimation()
    {
        var t = ZoomingClip();
        var id = t.Clips[0].Id;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Volume, S, 0.2).Timeline;
        var detached = TimelineEdits.DetachAudio(t, id, Media).Timeline;
        var audio = detached.AudioLanes.SelectMany(l => l.Clips).Single();
        Assert.True(audio.IsAnimated(AnimatedProperty.Volume));
        Assert.False(audio.IsAnimated(AnimatedProperty.Zoom));
    }

    [Fact]
    public void OverlayAndText_SplitAndTrimKeepPositions()
    {
        var t = TimelineEdits.Insert(new Timeline(), [Video]).Timeline;
        var overlay = TimelineEdits.AddOverlay(t, Logo, 0);
        t = TimelineEdits.SetKeyframe(overlay.Timeline, overlay.ClipId!, AnimatedProperty.X, 0, 0).Timeline;
        t = TimelineEdits.SetKeyframe(t, overlay.ClipId!, AnimatedProperty.X, 2 * S, 0.5, KeyEasing.Linear).Timeline;
        var trimmed = TimelineEdits.TrimOverlay(t, overlay.ClipId!, TrimEdge.Start, S, Media).Timeline;
        var o = trimmed.Overlays.Single();
        Assert.Equal(S, o.Start);
        // 1.5 s on the timeline: 1.5 s into the original, 0.5 s into the trimmed one.
        Assert.Equal(t.Overlays[0].ValueAt(AnimatedProperty.X, 3 * S / 2), o.ValueAt(AnimatedProperty.X, S / 2), 6);

        var text = TimelineEdits.AddText(t, 0, "Hi");
        var tt = TimelineEdits.SetKeyframe(text.Timeline, text.ClipId!, AnimatedProperty.Opacity, 0, 0, KeyEasing.Linear).Timeline;
        tt = TimelineEdits.SetKeyframe(tt, text.ClipId!, AnimatedProperty.Opacity, 2 * S, 1).Timeline;
        var split = TimelineEdits.SplitItem(tt, text.ClipId!, S).Timeline;
        var right = split.Texts.Single(x => x.Start == S);
        Assert.Equal(0.5, right.ValueAt(AnimatedProperty.Opacity, 0), 4);
    }

    [Fact]
    public void LegacyStartEndFraming_LoadsAsKeyframes()
    {
        var clip = new TimelineClip
        {
            Id = "c1", MediaId = "m1", Duration = 4 * S,
            Motion = new Motion { Zoom = 1 }, MotionEnd = new Motion { Zoom = 2, PanX = 0.5 },
        };
        var project = new EditProject { Id = "p", Media = [Video], Timeline = new Timeline { Clips = [clip] }, SchemaVersion = 3 };
        var loaded = EditProjectStore.Deserialize(EditProjectStore.Serialize(project))!;
        var c = loaded.Timeline.Clips[0];

        Assert.Null(c.MotionEnd);
        Assert.Equal(EditProject.CurrentSchemaVersion, loaded.SchemaVersion);
        Assert.Equal(1.5, c.ValueAt(AnimatedProperty.Zoom, 2 * S), 4);
        Assert.Equal(0.5, c.ValueAt(AnimatedProperty.PanX, 4 * S), 4);
        Assert.False(c.IsAnimated(AnimatedProperty.PanY));
    }

    [Fact]
    public void Keyframes_SurviveSaveAndLoadAsEqualValues()
    {
        var t = ZoomingClip(KeyEasing.Smooth);
        var project = new EditProject { Id = "p", Media = [Video], Timeline = t };
        var loaded = EditProjectStore.Deserialize(EditProjectStore.Serialize(project))!;
        Assert.Equal(t.Clips[0], loaded.Timeline.Clips[0]);
    }

    [Fact]
    public void Expression_HasOneBranchPerSegment()
    {
        var track = ZoomingClip().Clips[0].Keyframes!.Track(AnimatedProperty.Zoom)!;
        var expression = Keyframes.Expression(track, "t");
        Assert.Equal("if(lt(t,0),1,if(lt(t,4),1+1*((t-0)/4),2))", expression);
    }
}
