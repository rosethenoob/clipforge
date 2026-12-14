namespace ClipForge.Core.Editing;

public static partial class TimelineEdits
{
    public const double MinSpeed = 0.25;
    public const double MaxSpeed = 4;
    public static readonly long DefaultFreezeDuration = 2 * Ticks.PerSecond;

    /// <summary>
    /// Changes playback speed while keeping the same source range, so the
    /// clip gets shorter when faster (what people expect from "2× speed").
    /// </summary>
    /// <remarks>Refused for clips whose sound is on a lane: that audio plays at 1× and would drift out of sync.</remarks>
    public static EditResult SetSpeed(Timeline timeline, string clipId, double speed)
    {
        var index = TimelineLayout.IndexOf(timeline, clipId);
        if (index < 0)
            return new EditResult(timeline);
        var clip = timeline.Clips[index];
        if (clip.Hold || clip.AudioDetached)
            return new EditResult(timeline);
        speed = Math.Clamp(Math.Round(speed, 3), MinSpeed, MaxSpeed);
        if (Math.Abs(speed - clip.Speed) < 1e-9)
            return new EditResult(timeline);
        var duration = Math.Max(Ticks.Frame(timeline.Canvas.Fps), (long)Math.Round(clip.SourceDuration / speed));
        // Keyframes stay on the same moments of the picture, so they stretch with the clip.
        var keys = Keyframes.Scaled(clip.Keyframes, duration / (double)clip.Duration);
        return Replace(timeline, index, clip with { Speed = speed, Duration = duration, Keyframes = keys }, duration - clip.Duration);
    }

    public static EditResult SetReverse(Timeline timeline, string clipId, bool reverse)
    {
        var index = TimelineLayout.IndexOf(timeline, clipId);
        if (index < 0 || timeline.Clips[index].Hold || timeline.Clips[index].AudioDetached || timeline.Clips[index].Reverse == reverse)
            return new EditResult(timeline);
        return Replace(timeline, index, timeline.Clips[index] with { Reverse = reverse }, 0);
    }

    /// <summary>
    /// Freezes the frame under <paramref name="time"/> for <paramref name="holdDuration"/>:
    /// splits there and puts a still of that frame in between. The edit gets longer by the hold.
    /// </summary>
    public static EditResult InsertFreeze(Timeline timeline, long time, IReadOnlyDictionary<string, MediaRef> media, long? holdDuration = null)
    {
        var fps = timeline.Canvas.Fps;
        time = Ticks.SnapToFrame(time, fps);
        var index = TimelineLayout.IndexAt(timeline, time);
        if (index < 0 && time >= timeline.Duration && timeline.Clips.Count > 0)
            index = timeline.Clips.Count - 1; // at the very end: freeze the last frame
        if (index < 0)
            return new EditResult(timeline);
        var clip = timeline.Clips[index];
        if (!media.TryGetValue(clip.MediaId, out var m) || m.Kind != MediaKind.Video)
            return new EditResult(timeline);

        var frame = Ticks.Frame(fps);
        var clipStart = TimelineLayout.StartOf(timeline, index);
        var offset = Math.Clamp(time - clipStart, 0, clip.Duration);
        long sourceTime = clip.Hold
            ? clip.SourceIn
            : clip.Reverse
                ? clip.SourceOut - (long)Math.Round(offset * clip.Speed)
                : clip.SourceIn + (long)Math.Round(offset * clip.Speed);
        // The frame AT the playhead; at a clip's end that's its last frame, not the next one.
        if (offset >= clip.Duration && !clip.Hold)
            sourceTime -= (long)Math.Round(frame * clip.Speed) * (clip.Reverse ? -1 : 1);
        sourceTime = Math.Clamp(sourceTime, 0, Math.Max(0, m.Duration - frame));

        // The still keeps the framing of that moment (an animated zoom stops where it was).
        var motion = clip.MotionAt(offset);
        var hold = new TimelineClip
        {
            Id = NewId(),
            MediaId = clip.MediaId,
            SourceIn = sourceTime,
            Duration = Math.Max(frame, holdDuration ?? DefaultFreezeDuration),
            Hold = true,
            Motion = motion,
            Label = ClipLabel.Mango,
            // What was hidden in this frame stays hidden, where it was at that moment.
            Blurs = clip.Blurs.Where(b => b.IsActive(clip, m, sourceTime))
                .Select(b => b with { Id = NewId(), From = 0, To = null, Keyframes = null, Rect = InsidePicture(b.RectAt(sourceTime)) }).ToList(),
        };

        var split = Split(timeline, time);
        var at = split.ClipId is not null ? index + 1 : offset < clip.Duration / 2 ? index : index + 1;
        var clips = split.Timeline.Clips.ToList();
        clips.Insert(at, hold);
        return Done(split.Timeline with { Clips = clips }, hold.Duration, hold.Id);
    }

    /// <summary>Why a clip's audio can't go to its own lane, or null when it can.</summary>
    public static string? WhyCantDetach(TimelineClip clip, MediaRef? media) =>
        clip.AudioDetached ? "This clip's sound is already on its own track."
        : media is null || media.AudioTracks == 0 || !media.HasVideo ? "This clip has no sound."
        : clip.Hold ? "A freeze frame has no sound."
        : clip.Reverse || Math.Abs(clip.Speed - 1) > 1e-9 ? "Set the speed back to 1× and turn off Reverse first."
        : null;

    /// <summary>
    /// Moves a clip's sound to a "Detached audio" lane, where it can be faded
    /// and adjusted on its own. It stays linked: it follows the clip and goes
    /// if the clip is deleted. A clip with separate sounds gets one item for each, at the level it had;
    /// otherwise it's the file's mix.
    /// </summary>
    /// <param name="isSilent">True when a file's track holds no sound, so it gets no item.</param>
    public static EditResult DetachAudio(Timeline timeline, string clipId, IReadOnlyDictionary<string, MediaRef> media, Func<MediaRef, int, bool>? isSilent = null)
    {
        var index = TimelineLayout.IndexOf(timeline, clipId);
        if (index < 0)
            return new EditResult(timeline);
        var clip = timeline.Clips[index];
        if (WhyCantDetach(clip, media.GetValueOrDefault(clip.MediaId)) is not null)
            return new EditResult(timeline);

        var source = media[clip.MediaId];
        List<(int Track, string Lane, double Gain)> sounds = [];
        if (SoundTracks.IsSplit(timeline, source))
        {
            sounds = SoundTracks.Of(source).Where(t => isSilent?.Invoke(source, t.Index) != true)
                .Select(t => (t.Index, t.Name, SoundTracks.Row(timeline, t.Role).Muted ? 0 : SoundTracks.GainOf(clip, t.Index))).ToList();
        }
        if (sounds.Count == 0)
            sounds = [(0, "Detached audio", 1)];

        var lanes = timeline.AudioLanes.ToList();
        var added = new List<string>();
        for (var i = 0; i < sounds.Count; i++)
        {
            var (track, name, gain) = sounds[i];
            var laneIndex = lanes.FindIndex(l => l.Kind == AudioLaneKind.Detached && l.Name == name);
            if (laneIndex < 0)
            {
                laneIndex = Math.Min(i, lanes.Count);
                lanes.Insert(laneIndex, new AudioLane { Id = NewId(), Name = name, Kind = AudioLaneKind.Detached });
            }
            var silent = clip.Muted || gain <= 0;
            var fade = SoundTracks.FadeOf(clip, track);
            var audio = new AudioClip
            {
                Id = NewId(),
                MediaId = clip.MediaId,
                SourceTrack = track,
                Duration = clip.Duration,
                Volume = silent ? 0 : clip.Volume * gain,
                FadeIn = fade.In,
                FadeOut = fade.Out,
                LinkedClipId = clip.Id,
                // A volume animation goes with the sound; zoom and pan stay on the picture.
                Keyframes = silent ? null : Keyframes.ScaledVolume(Keyframes.Only(clip.Keyframes, AnimatedProperty.Volume), gain),
            };
            lanes[laneIndex] = lanes[laneIndex] with { Clips = [.. lanes[laneIndex].Clips, audio] };
            added.Add(audio.Id);
        }
        var clips = timeline.Clips.ToList();
        clips[index] = clip with { AudioDetached = true };
        return Done(timeline with { Clips = clips, AudioLanes = lanes }, 0, added[0]);
    }

    /// <summary>Puts detached sound back on the clip (accepts the clip's id or its linked audio's id).</summary>
    public static EditResult ReattachAudio(Timeline timeline, string id)
    {
        var clipId = timeline.AudioLanes.SelectMany(l => l.Clips).FirstOrDefault(a => a.Id == id)?.LinkedClipId ?? id;
        var index = TimelineLayout.IndexOf(timeline, clipId);
        if (index < 0 || !timeline.Clips[index].AudioDetached)
            return new EditResult(timeline);
        var lanes = timeline.AudioLanes
            .Select(l => l with { Clips = l.Clips.Where(a => a.LinkedClipId != clipId).ToList() }).ToList();
        var clips = timeline.Clips.ToList();
        clips[index] = clips[index] with { AudioDetached = false };
        return Done(timeline with { Clips = clips, AudioLanes = lanes }, 0, clipId);
    }

    /// <summary>
    /// Frees detached audio from its clip so it can be moved anywhere. It moves
    /// to an "Audio" lane (the Detached lane only holds linked sound); the clip stays silent.
    /// </summary>
    public static EditResult UnlinkAudio(Timeline timeline, string audioId)
    {
        var audio = timeline.AudioLanes.SelectMany(l => l.Clips).FirstOrDefault(a => a.Id == audioId);
        if (audio?.LinkedClipId is null)
            return new EditResult(timeline);
        var freed = audio with { LinkedClipId = null };
        var lanes = timeline.AudioLanes
            .Select(l => l with { Clips = l.Clips.Where(a => a.Id != audioId).ToList() }).ToList();
        lanes = PlaceOnLaneWithRoom(lanes, freed, AudioLaneKind.Effects, "Audio");
        return Done(timeline with { AudioLanes = lanes }, 0, audioId);
    }

    /// <summary>Adds the item to the first lane of <paramref name="kind"/> with room at its time, or a new lane.</summary>
    private static List<AudioLane> PlaceOnLaneWithRoom(List<AudioLane> lanes, AudioClip audio, AudioLaneKind kind, string newLaneName)
    {
        for (var i = 0; i < lanes.Count; i++)
        {
            var lane = lanes[i];
            if (lane.Kind != kind || lane.Locked)
                continue;
            if (lane.Clips.All(c => audio.End <= c.Start || audio.Start >= c.End))
            {
                lanes[i] = lane with { Clips = lane.Clips.Append(audio).OrderBy(c => c.Start).ToList() };
                return lanes;
            }
        }
        lanes.Add(new AudioLane { Id = NewId(), Name = NextLaneName(lanes, newLaneName), Kind = kind, Clips = [audio] });
        return lanes;
    }

    private static string NextLaneName(IEnumerable<AudioLane> lanes, string baseName)
    {
        var names = lanes.Select(l => l.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!names.Contains(baseName))
            return baseName;
        for (var n = 2; ; n++)
        {
            var name = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{baseName} {n}");
            if (!names.Contains(name))
                return name;
        }
    }
}
