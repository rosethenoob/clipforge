using ClipForge.Core.Editing;

namespace ClipForge.Tests;

/// <summary>Speed, freeze frames, transitions, audio lanes, overlays and detached audio (editor stage 2).</summary>
public class TimelineStage2EditTests
{
    private const long S = Ticks.PerSecond;

    private static readonly MediaRef Video = new()
    {
        Id = "m1", Path = "a.mp4", Kind = MediaKind.Video, Duration = 10 * S, Width = 1920, Height = 1080, Fps = 60, AudioTracks = 4,
    };

    private static readonly MediaRef Song = new() { Id = "song", Path = "song.mp3", Kind = MediaKind.Audio, Duration = 20 * S, AudioTracks = 1 };

    private static readonly MediaRef Logo = new() { Id = "logo", Path = "logo.png", Kind = MediaKind.Image, Width = 512, Height = 512 };

    private static IReadOnlyDictionary<string, MediaRef> Media => new Dictionary<string, MediaRef>
    {
        ["m1"] = Video, ["song"] = Song, ["logo"] = Logo,
    };

    private static void Near(long expected, long actual, long tolerance) =>
        Assert.InRange(actual, expected - tolerance, expected + tolerance);

    /// <summary>Three clips of 2 s, 3 s and 5 s from the same file.</summary>
    private static Timeline ThreeClips()
    {
        var t = TimelineEdits.Insert(new Timeline(), [Video]).Timeline;
        t = TimelineEdits.Split(t, 2 * S).Timeline;
        return TimelineEdits.Split(t, 5 * S).Timeline;
    }

    [Fact]
    public void SetSpeed_KeepsTheSourceRangeAndChangesTheLength()
    {
        var t = ThreeClips();
        var clip = t.Clips[1];
        var faster = TimelineEdits.SetSpeed(t, clip.Id, 2).Timeline;

        Assert.Equal(clip.SourceIn, faster.Clips[1].SourceIn);
        Assert.Equal(clip.SourceOut, faster.Clips[1].SourceOut);
        Near((long)(1.5 * S), faster.Clips[1].Duration, 1000);
        Assert.Null(TimelineEdits.Validate(faster));
    }

    [Fact]
    public void SetSpeed_ClampsToQuarterAndFourTimes()
    {
        var t = ThreeClips();
        Assert.Equal(4, TimelineEdits.SetSpeed(t, t.Clips[0].Id, 10).Timeline.Clips[0].Speed);
        Assert.Equal(0.25, TimelineEdits.SetSpeed(t, t.Clips[0].Id, 0.01).Timeline.Clips[0].Speed);
    }

    [Fact]
    public void InsertFreeze_AddsAHoldOfTheFrameUnderThePlayhead()
    {
        var t = ThreeClips();
        var frozen = TimelineEdits.InsertFreeze(t, 3 * S, Media);
        var hold = frozen.Timeline.Clips.Single(c => c.Hold);

        Assert.Equal(t.Duration + TimelineEdits.DefaultFreezeDuration, frozen.Timeline.Duration);
        Near(3 * S, hold.SourceIn, 1000);
        Assert.Equal(0, hold.SourceDuration);
        Assert.Equal(3 * S, TimelineLayout.StartOf(frozen.Timeline, hold.Id));
        Assert.Null(TimelineEdits.Validate(frozen.Timeline));
    }

    [Fact]
    public void SplitReversedClip_FirstHalfPlaysTheEndOfTheSource()
    {
        var t = TimelineEdits.Insert(new Timeline(), [Video]).Timeline;
        t = TimelineEdits.SetReverse(t, t.Clips[0].Id, true).Timeline;
        var split = TimelineEdits.Split(t, 4 * S).Timeline;

        Near(6 * S, split.Clips[0].SourceIn, 1000);
        Near(10 * S, split.Clips[0].SourceOut, 1000);
        Assert.Equal(0, split.Clips[1].SourceIn);
    }

    [Fact]
    public void SplitAnimatedClip_ContinuesTheMove()
    {
        var t = TimelineEdits.Insert(new Timeline(), [Video]).Timeline;
        var id = t.Clips[0].Id;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Zoom, 0, 1, KeyEasing.Linear).Timeline;
        t = TimelineEdits.SetKeyframe(t, id, AnimatedProperty.Zoom, t.Clips[0].Duration, 2).Timeline;
        var split = TimelineEdits.Split(t, 5 * S).Timeline;

        // Each half plays its part of the same move.
        Assert.Equal(1.5, split.Clips[0].MotionAt(split.Clips[0].Duration).Zoom, 2);
        Assert.Equal(1.5, split.Clips[1].MotionAt(0).Zoom, 2);
        Assert.Equal(2, split.Clips[1].MotionAt(split.Clips[1].Duration).Zoom, 3);
    }

    [Fact]
    public void Transition_FollowsSplitMergeAndDelete()
    {
        var t = ThreeClips();
        var first = t.Clips[0].Id;
        t = TimelineEdits.SetTransition(t, first, TransitionKind.Fade, S).Timeline;
        Assert.Single(t.Transitions);

        // Split the outgoing clip: the transition stays on the same cut, now after the right half.
        var split = TimelineEdits.Split(t, 1 * S).Timeline;
        Assert.Equal(split.Clips[1].Id, split.Transitions.Single().AfterClipId);

        // Merge the halves back: still on that cut.
        var merged = TimelineEdits.MergeWithNext(split, split.Clips[0].Id).Timeline;
        Assert.Equal(merged.Clips[0].Id, merged.Transitions.Single().AfterClipId);

        // Delete the clip after the cut: the transition now leads into the third clip.
        var deleted = TimelineEdits.Delete(merged, [merged.Clips[1].Id]).Timeline;
        Assert.Single(deleted.Transitions);

        // Delete the last remaining next clip: nothing to transition into, so it goes.
        var alone = TimelineEdits.Delete(deleted, [deleted.Clips[1].Id]).Timeline;
        Assert.Empty(alone.Transitions);
    }

    [Fact]
    public void Transition_IsShortenedWhenAClipIsTrimmed()
    {
        var t = TimelineEdits.SetTransition(ThreeClips(), ThreeClips().Clips[0].Id, TransitionKind.Fade, S).Timeline;
        t = TimelineEdits.SetTransition(t, t.Clips[0].Id, TransitionKind.Dissolve, 2 * S).Timeline;
        Assert.Equal(2 * S, t.Transitions.Single().Duration);

        var trimmed = TimelineEdits.TrimEnd(t, t.Clips[0].Id, -1 * S, Media).Timeline;
        Near(1 * S, trimmed.Transitions.Single().Duration, 20_000);
        Assert.Null(TimelineEdits.Validate(trimmed));
    }

    [Fact]
    public void TransitionOnAllCuts_CoversEveryInnerCut()
    {
        var t = TimelineEdits.SetTransitionOnAllCuts(ThreeClips(), TransitionKind.WipeLeft, Transitions.DefaultDuration).Timeline;
        Assert.Equal(2, t.Transitions.Count);
        Assert.Null(TimelineEdits.Validate(t));
    }

    [Fact]
    public void LaneAudio_NeverOverlaps()
    {
        var t = TimelineEdits.AddAudioClip(ThreeClips(), Song with { Duration = 4 * S }, 0).Timeline;
        var second = TimelineEdits.AddAudioClip(t, Song with { Duration = 4 * S }, 2 * S);
        var lane = second.Timeline.AudioLanes.Single();

        Assert.Equal(2, lane.Clips.Count);
        Assert.Equal(4 * S, lane.Clips[1].Start); // pushed to the end of the first
        Assert.Null(TimelineEdits.Validate(second.Timeline));

        var moved = TimelineEdits.MoveAudioClip(second.Timeline, second.ClipId!, 1 * S).Timeline;
        Assert.Null(TimelineEdits.Validate(moved));
    }

    [Fact]
    public void LaneAudioTrim_StopsAtTheFileAndTheNeighbour()
    {
        var t = TimelineEdits.AddAudioClip(ThreeClips(), Song, 0);
        var trimmedLonger = TimelineEdits.TrimAudioClip(t.Timeline, t.ClipId!, TrimEdge.End, 5 * S, Media);
        Assert.Equal(0, trimmedLonger.Applied); // already the whole song

        var shorter = TimelineEdits.TrimAudioClip(t.Timeline, t.ClipId!, TrimEdge.Start, 3 * S, Media).Timeline;
        var clip = shorter.AudioLanes.Single().Clips.Single();
        Assert.Equal(3 * S, clip.Start);
        Assert.Equal(3 * S, clip.SourceIn);
        Assert.Equal(17 * S, clip.Duration);
    }

    [Fact]
    public void DetachAudio_FollowsTheClipAndReattachRemovesIt()
    {
        var t = ThreeClips() with { SoundJoined = true }; // one lane; SoundTrackTests covers one per sound
        var clip = t.Clips[1];
        var detached = TimelineEdits.DetachAudio(t, clip.Id, Media);
        var audio = detached.Timeline.AudioLanes.Single().Clips.Single();

        Assert.True(detached.Timeline.Clips[1].AudioDetached);
        Assert.Equal(2 * S, audio.Start);
        Assert.Equal(clip.SourceIn, audio.SourceIn);

        // Ripple: deleting the first clip moves the clip, and its audio with it.
        var rippled = TimelineEdits.Delete(detached.Timeline, [t.Clips[0].Id]).Timeline;
        Assert.Equal(0, rippled.AudioLanes.Single().Clips.Single().Start);

        // Splitting splits the audio too.
        var split = TimelineEdits.Split(rippled, 1 * S).Timeline;
        Assert.Equal(2, split.AudioLanes.Single().Clips.Count);
        Assert.Null(TimelineEdits.Validate(split));

        var back = TimelineEdits.ReattachAudio(detached.Timeline, audio.Id).Timeline;
        Assert.False(back.Clips[1].AudioDetached);
        Assert.Empty(back.AudioLanes); // the automatic lane goes when empty
    }

    [Fact]
    public void DetachAudio_RefusesSpedUpClips()
    {
        var t = ThreeClips();
        t = TimelineEdits.SetSpeed(t, t.Clips[0].Id, 2).Timeline;
        Assert.NotNull(TimelineEdits.WhyCantDetach(t.Clips[0], Video));
        Assert.Same(t, TimelineEdits.DetachAudio(t, t.Clips[0].Id, Media).Timeline);
    }

    [Fact]
    public void DeletingAClip_TakesItsDetachedAudio()
    {
        var t = ThreeClips();
        t = TimelineEdits.DetachAudio(t, t.Clips[2].Id, Media).Timeline;
        var gone = TimelineEdits.DeleteItems(t, [t.Clips[2].Id]).Timeline;
        Assert.Empty(gone.AudioLanes);
    }

    [Fact]
    public void UnlinkAudio_MovesItToAFreeLane()
    {
        var t = ThreeClips() with { SoundJoined = true }; // one lane; SoundTrackTests covers one per sound
        var detached = TimelineEdits.DetachAudio(t, t.Clips[0].Id, Media);
        var unlinked = TimelineEdits.UnlinkAudio(detached.Timeline, detached.ClipId!).Timeline;

        var lane = unlinked.AudioLanes.Single();
        Assert.Equal(AudioLaneKind.Effects, lane.Kind);
        Assert.Null(lane.Clips.Single().LinkedClipId);
        Assert.True(unlinked.Clips[0].AudioDetached); // the clip stays silent; its sound lives on the lane
    }

    [Fact]
    public void Overlay_StaysInsideTheFrameAndDoesNotOverlap()
    {
        var t = TimelineEdits.AddOverlay(ThreeClips(), Logo, 1 * S);
        var second = TimelineEdits.AddOverlay(t.Timeline, Logo, 2 * S).Timeline;

        Assert.Equal(4 * S, second.Overlays[1].Start);
        var moved = TimelineEdits.UpdateOverlay(second, t.ClipId!, o => o with { Rect = new OverlayRect(0.9, 0.9, 0.5, 0.5) }).Timeline;
        var rect = moved.Overlays.Single(o => o.Id == t.ClipId).Rect;
        Assert.True(rect.X + rect.Width <= 1 + 1e-9 && rect.Y + rect.Height <= 1 + 1e-9);
        Assert.Null(TimelineEdits.Validate(moved));
    }

    [Fact]
    public void SplitItem_CutsLaneAudioInTwo()
    {
        var t = TimelineEdits.AddAudioClip(ThreeClips(), Song, 0);
        var split = TimelineEdits.SplitItem(t.Timeline, t.ClipId!, 8 * S).Timeline;
        var clips = split.AudioLanes.Single().Clips;

        Assert.Equal(2, clips.Count);
        Assert.Equal(8 * S, clips[1].SourceIn);
        Assert.Equal(clips[0].End, clips[1].Start);
    }

    [Fact]
    public void Version1Project_LoadsWithEmptyStage2Tracks()
    {
        const string json = """
            {"SchemaVersion":1,"Id":"p","Name":"Old","Media":[{"Id":"m1","Path":"a.mp4","Kind":"Video","Duration":10000000}],
             "Timeline":{"Clips":[{"Id":"c1","MediaId":"m1","Duration":5000000}]}}
            """;
        var project = EditProjectStore.Deserialize(json);

        Assert.NotNull(project);
        Assert.Equal(EditProject.CurrentSchemaVersion, project!.SchemaVersion);
        Assert.Empty(project.Timeline.Transitions);
        Assert.Empty(project.Timeline.AudioLanes);
        Assert.Empty(project.Timeline.Overlays);
        Assert.False(project.Timeline.Clips[0].Reverse);
    }

    [Fact]
    public void Stage2Project_RoundTripsThroughJson()
    {
        var t = TimelineEdits.SetTransition(ThreeClips(), ThreeClips().Clips[0].Id, TransitionKind.Fade, S).Timeline;
        t = TimelineEdits.SetTransition(t, t.Clips[0].Id, TransitionKind.Radial, S).Timeline;
        t = TimelineEdits.AddAudioClip(t, Song, 0).Timeline;
        t = TimelineEdits.AddOverlay(t, Logo, S).Timeline;
        t = TimelineEdits.UpdateOverlay(t, t.Overlays[0].Id, o => o with { ChromaKey = new ChromaKey() }).Timeline;
        t = TimelineEdits.DetachAudio(t, t.Clips[2].Id, Media).Timeline;
        var project = new EditProject { Id = "p", Name = "x", Media = [Video, Song, Logo], Timeline = t };

        var back = EditProjectStore.Deserialize(EditProjectStore.Serialize(project))!;
        Assert.Equal(t.Transitions, back.Timeline.Transitions);
        Assert.Equal(t.Overlays, back.Timeline.Overlays);
        Assert.Equal(t.AudioLanes.SelectMany(l => l.Clips), back.Timeline.AudioLanes.SelectMany(l => l.Clips));
        Assert.Equal(t.Clips, back.Timeline.Clips);
    }

    [Fact]
    public void RenderGraph_UsesXfadeOnlyOnCutsWithATransition()
    {
        var t = ThreeClips();
        t = TimelineEdits.SetTransition(t, t.Clips[1].Id, TransitionKind.CircleOpen, S).Timeline;
        var project = new EditProject { Id = "g", Media = [Video], Timeline = t };
        var graph = string.Join(' ', TimelineRenderer.Build(project, new RenderOptions()).Arguments);

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(graph, "xfade="));
        Assert.Contains("transition=circleopen", graph, StringComparison.Ordinal);
        Assert.Contains("acrossfade=d=1", graph, StringComparison.Ordinal);
        Assert.Contains("concat=n=2", graph, StringComparison.Ordinal); // clips 1 and 2 form a run
        // Offset = cut (5 s) minus half the transition.
        Assert.Contains("offset=4.5", graph, StringComparison.Ordinal);
    }
}
