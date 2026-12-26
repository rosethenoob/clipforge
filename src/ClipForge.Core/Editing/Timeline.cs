using System.Text.Json.Serialization;

namespace ClipForge.Core.Editing;

public enum MediaKind { Video, Image, Gif, Audio }

/// <summary>A file used by a project. Probed once when added; the file itself is never modified.</summary>
public sealed record MediaRef
{
    public required string Id { get; init; }
    public required string Path { get; init; }
    public MediaKind Kind { get; init; } = MediaKind.Video;
    public string Name { get; init; } = "";
    /// <summary>Length of the file; 0 for stills, which can be any length on the timeline.</summary>
    public long Duration { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double Fps { get; init; }
    public int AudioTracks { get; init; }
    /// <summary>Format of the picture as ffmpeg names it ("h264", "av1"); "" in edits from before it was saved.</summary>
    public string VideoCodec { get; init; } = "";
    /// <summary>Names of the sound tracks as recorded; "" for one without a name, empty for files from before names were saved.</summary>
    public IReadOnlyList<string> TrackTitles { get; init; } = [];
    public bool HasVideo => Kind != MediaKind.Audio;

    // Lists compare by reference in records; see TimelineClip.Equals.
    public bool Equals(MediaRef? other) =>
        other is not null && Id == other.Id && Path == other.Path && Kind == other.Kind && Name == other.Name && Duration == other.Duration &&
        Width == other.Width && Height == other.Height && Fps.Equals(other.Fps) && AudioTracks == other.AudioTracks &&
        VideoCodec == other.VideoCodec &&
        TrackTitles.SequenceEqual(other.TrackTitles);

    public override int GetHashCode() => HashCode.Combine(Id, Path, Kind, Name, Duration, AudioTracks);
}

/// <summary>How each clip's picture fits a canvas of a different shape.</summary>
public enum FrameFill
{
    /// <summary>Scale up until the canvas is covered and crop the rest (no bars).</summary>
    Crop,
    /// <summary>Show the whole picture with black bars.</summary>
    Fit,
    /// <summary>Whole picture over a blurred, zoomed copy of itself.</summary>
    Blur,
}

/// <summary>Clip colour in the timeline; purely visual, saved with the project.</summary>
public enum ClipLabel { Iris, Caribbean, Lavender, Mango, Violet, Rose, Cerulean, Forest }

/// <summary>
/// Picture placement inside the canvas: zoom (1 = just fills per <see cref="FrameFill"/>)
/// and pan, where -1..1 moves the crop window from one edge to the other.
/// </summary>
public sealed record Motion
{
    public double Zoom { get; init; } = 1;
    public double PanX { get; init; }
    public double PanY { get; init; }

    public static Motion Default { get; } = new();

    /// <summary>Straight-line blend, used for animated zoom/pan and for splitting an animated clip.</summary>
    public static Motion Lerp(Motion from, Motion to, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return new Motion
        {
            Zoom = from.Zoom + (to.Zoom - from.Zoom) * t,
            PanX = from.PanX + (to.PanX - from.PanX) * t,
            PanY = from.PanY + (to.PanY - from.PanY) * t,
        };
    }
}

/// <summary>
/// A piece of a media file on the main (V1) track, with its linked audio.
/// </summary>
/// <remarks>
/// The main track is magnetic: clips play one after another with no gaps, so
/// a clip has no stored timeline position; <see cref="TimelineLayout"/> derives
/// it. <see cref="Duration"/> is the time the clip occupies on the timeline;
/// at <see cref="Speed"/> 2 it consumes twice that much source.
/// </remarks>
public sealed record TimelineClip : IAnimatedItem
{
    public required string Id { get; init; }
    public required string MediaId { get; init; }
    /// <summary>First source frame used, in media time.</summary>
    public long SourceIn { get; init; }
    /// <summary>Time on the timeline (after speed).</summary>
    public required long Duration { get; init; }
    public double Speed { get; init; } = 1;
    public Motion Motion { get; init; } = Motion.Default;
    public double Volume { get; init; } = 1;
    public bool Muted { get; init; }
    /// <summary>
    /// Level of each sound track of the file (by its number; 0 is the mix and isn't used).
    /// Missing = 1. Only counts while the sound is split; see <see cref="SoundTracks"/>.
    /// </summary>
    public IReadOnlyList<double> TrackGains { get; init; } = [];
    /// <summary>Fades by sound track, like <see cref="TrackGains"/>; 0 is the fade of the mix.</summary>
    public IReadOnlyList<TrackFade> TrackFades { get; init; } = [];
    public ClipLabel Label { get; init; } = ClipLabel.Iris;
    /// <summary>Plays the source range backward (picture and sound).</summary>
    public bool Reverse { get; init; }
    /// <summary>Freeze frame: shows the <see cref="SourceIn"/> frame for the whole duration, silently.</summary>
    public bool Hold { get; init; }
    /// <summary>
    /// LEGACY (schema 3): start-to-end zoom/pan. Loading converts it to
    /// keyframes (<see cref="AnimatedItems.WithLegacyMotionAsKeyframes"/>), so
    /// it is always null in memory and kept only to read old files.
    /// </summary>
    public Motion? MotionEnd { get; init; }
    /// <summary>Animated zoom, pan and volume (null = none); values without keys use <see cref="Motion"/> and <see cref="Volume"/>.</summary>
    public Keyframes? Keyframes { get; init; }
    /// <summary>The clip's sound was moved to an audio lane, so the main track plays it silent.</summary>
    public bool AudioDetached { get; init; }
    /// <summary>Color look (stage 3); null = untouched.</summary>
    public ColorAdjust? Color { get; init; }

    /// <summary>Areas of the picture that are hidden, in this media's own time and picture.</summary>
    public IReadOnlyList<BlurRegion> Blurs { get; init; } = [];

    /// <summary>Source time consumed: <see cref="Duration"/> × <see cref="Speed"/>.</summary>
    [JsonIgnore]
    public long SourceDuration => Hold ? 0 : (long)Math.Round(Duration * Speed);

    [JsonIgnore]
    public long SourceOut => SourceIn + SourceDuration;

    // Value equality for the gains list too (records compare lists by
    // reference), so a reloaded project equals the saved one and "no change"
    // edits are recognised and don't add undo steps.
    public bool Equals(TimelineClip? other) =>
        other is not null && Id == other.Id && MediaId == other.MediaId && SourceIn == other.SourceIn &&
        Duration == other.Duration && Speed.Equals(other.Speed) && Motion == other.Motion && Volume.Equals(other.Volume) &&
        Muted == other.Muted && Label == other.Label && Reverse == other.Reverse && Hold == other.Hold &&
        MotionEnd == other.MotionEnd && AudioDetached == other.AudioDetached && Color == other.Color && Keyframes == other.Keyframes &&
        TrackGains.SequenceEqual(other.TrackGains) && TrackFades.SequenceEqual(other.TrackFades) && Blurs.SequenceEqual(other.Blurs);

    public override int GetHashCode() => HashCode.Combine(Id, MediaId, SourceIn, Duration, Speed, Motion, Volume, Muted);

    public double BaseValue(AnimatedProperty property) => property switch
    {
        AnimatedProperty.Zoom => Motion.Zoom,
        AnimatedProperty.PanX => Motion.PanX,
        AnimatedProperty.PanY => Motion.PanY,
        AnimatedProperty.Volume => Volume,
        _ => 0,
    };

    public bool Supports(AnimatedProperty property) =>
        property is AnimatedProperty.Zoom or AnimatedProperty.PanX or AnimatedProperty.PanY or AnimatedProperty.Volume;
}

public sealed record Marker(long Time, string Label = "");

/// <summary>Output shape and rate. Width and height are always even (H.264 needs it).</summary>
public sealed record CanvasSettings
{
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public double Fps { get; init; } = 60;
}

/// <summary>An immutable timeline. Every edit returns a new instance, which makes undo a list of snapshots.</summary>
public sealed record Timeline
{
    public CanvasSettings Canvas { get; init; } = new();
    public FrameFill Fill { get; init; } = FrameFill.Crop;
    public IReadOnlyList<TimelineClip> Clips { get; init; } = [];
    public IReadOnlyList<Marker> Markers { get; init; } = [];
    /// <summary>Text drawn over the whole edit (kept from the first editor; full text tools come later).</summary>
    public string Caption { get; init; } = "";
    public double MasterGain { get; init; } = 1;
    /// <summary>Track switches from the timeline header. Locked tracks refuse edits; hidden/muted ones export as black/silence.</summary>
    public bool VideoLocked { get; init; }
    public bool VideoHidden { get; init; }
    public bool AudioLocked { get; init; }
    public bool AudioMuted { get; init; }
    /// <summary>Preview-only: when any row is soloed, only soloed rows are heard while editing.</summary>
    public bool AudioSolo { get; init; }
    /// <summary>Switches of the separate sound rows (game, mic…). The three above cover all clip sound at once.</summary>
    public IReadOnlyList<SoundRowState> SoundRows { get; init; } = [];
    /// <summary>One row with the mix as it was recorded. Levels, fades and switches of the separate rows are kept but not used.</summary>
    public bool SoundJoined { get; init; }
    public bool OverlaysLocked { get; init; }
    public bool OverlaysHidden { get; init; }
    /// <summary>Transitions at cuts on the main track (see <see cref="Transition"/>).</summary>
    public IReadOnlyList<Transition> Transitions { get; init; } = [];
    /// <summary>Music, effects, voiceover and detached-audio lanes (A2 and up).</summary>
    public IReadOnlyList<AudioLane> AudioLanes { get; init; } = [];
    /// <summary>Pictures over the main track (V2).</summary>
    public IReadOnlyList<OverlayClip> Overlays { get; init; } = [];

    /// <summary>Text items (stage 3), on tracks T1, T2… above the overlays.</summary>
    public IReadOnlyList<TextClip> Texts { get; init; } = [];
    public bool TextsLocked { get; init; }
    public bool TextsHidden { get; init; }

    /// <summary>Timed captions (stage 3), burned into the export; also saved and loaded as SRT.</summary>
    public IReadOnlyList<CaptionCue> Captions { get; init; } = [];
    public TextStyle CaptionStyle { get; init; } = TextStyle.Caption;
    /// <summary>Vertical centre of captions, as a fraction of the frame.</summary>
    public double CaptionY { get; init; } = 0.86;
    public bool CaptionsLocked { get; init; }
    public bool CaptionsHidden { get; init; }

    [JsonIgnore]
    public long Duration => Clips.Sum(c => c.Duration);
}

/// <summary>Where each main-track clip sits, derived from order and durations.</summary>
public static class TimelineLayout
{
    public static long StartOf(Timeline timeline, int index)
    {
        long start = 0;
        for (var i = 0; i < index && i < timeline.Clips.Count; i++)
            start += timeline.Clips[i].Duration;
        return start;
    }

    public static long StartOf(Timeline timeline, string clipId)
    {
        var index = IndexOf(timeline, clipId);
        return index < 0 ? -1 : StartOf(timeline, index);
    }

    public static int IndexOf(Timeline timeline, string clipId)
    {
        for (var i = 0; i < timeline.Clips.Count; i++)
        {
            if (timeline.Clips[i].Id == clipId)
                return i;
        }
        return -1;
    }

    /// <summary>The clip under <paramref name="time"/> (end-exclusive), or -1 past the end.</summary>
    public static int IndexAt(Timeline timeline, long time)
    {
        long start = 0;
        for (var i = 0; i < timeline.Clips.Count; i++)
        {
            var end = start + timeline.Clips[i].Duration;
            if (time >= start && time < end)
                return i;
            start = end;
        }
        return -1;
    }

    /// <summary>All cut points, including 0 and the end.</summary>
    public static IReadOnlyList<long> Cuts(Timeline timeline)
    {
        var cuts = new List<long> { 0 };
        long position = 0;
        foreach (var clip in timeline.Clips)
        {
            position += clip.Duration;
            cuts.Add(position);
        }
        return cuts;
    }

    /// <summary>Source (media) time shown at timeline <paramref name="time"/> inside clip <paramref name="index"/>.</summary>
    public static long SourceTimeAt(Timeline timeline, int index, long time)
    {
        var clip = timeline.Clips[index];
        var offset = Math.Clamp(time - StartOf(timeline, index), 0, clip.Duration);
        // A freeze frame shows its one frame throughout; a backward clip runs from its out point.
        if (clip.Hold)
            return clip.SourceIn;
        var played = (long)Math.Round(offset * clip.Speed);
        return clip.Reverse ? Math.Max(clip.SourceIn, clip.SourceOut - played) : clip.SourceIn + played;
    }
}
