using System.Globalization;
using ClipForge.Core.Settings;

namespace ClipForge.Core.Editing;

/// <summary>Fade at the start and end of one sound track of a clip, in timeline time.</summary>
public readonly record struct TrackFade(long In, long Out)
{
    /// <summary>Level (0..1) at <paramref name="time"/> into a clip of <paramref name="duration"/>; straight lines, like the export.</summary>
    public double GainAt(long time, long duration)
    {
        var level = 1.0;
        if (In > 0)
            level = Math.Min(level, (double)time / In);
        if (Out > 0)
            level = Math.Min(level, (double)(duration - time) / Out);
        return Math.Clamp(level, 0, 1);
    }
}

/// <summary>Header switches of one sound row. Rows without a state have everything off.</summary>
/// <param name="Role">Which sound the row shows; see <see cref="SoundTrack.Role"/>.</param>
public sealed record SoundRowState(string Role)
{
    public bool Muted { get; init; }
    /// <summary>Preview-only, like <see cref="AudioLane.Solo"/>.</summary>
    public bool Solo { get; init; }
    public bool Locked { get; init; }
}

/// <summary>One sound track of a file that can be heard on its own.</summary>
/// <param name="Index">Audio track number in the file, from 0.</param>
/// <param name="Role">Groups the same kind of sound from different clips on one timeline row.</param>
/// <param name="Name">What the row is called.</param>
public sealed record SoundTrack(int Index, string Role, string Name);

/// <summary>A track as it should sound: which one, how loud, and its fade.</summary>
public readonly record struct HeardTrack(int Index, double Gain, TrackFade Fade);

/// <summary>
/// The separate sounds inside a clip: game, mic, everything else, or one per app.
/// </summary>
/// <remarks>
/// ClipForge records the full mix on track 1 and each sound alone on the tracks after it. The editor shows those as
/// rows. They are views of the clip's own tracks, so cutting, speed, reverse and transitions keep working on them.
///
/// WHY the mix is still used while nothing differs: it's exactly what was heard, and it can hold sound that has no track
/// of its own. Adding the tracks up again is only done once a level, fade or mute on a row asks for it
/// (<see cref="Heard"/>).
/// </remarks>
public static class SoundTracks
{
    /// <summary>Names written into recordings. The editor reads them back, so a changed name here orphans older files.</summary>
    public const string MixTitle = "Everything";
    public const string GameTitle = "Game";
    /// <summary>Track 2 when it recorded the whole PC, because no game was known or that's the chosen mode.</summary>
    public const string PcSoundTitle = "Game and other sound";
    public const string MicTitle = "Microphone";
    public const string OtherTitle = "Everything else";

    public const string GameRole = "game";
    public const string MicRole = "mic";
    public const string OtherRole = "other";
    /// <summary>The whole sound of a file without separate tracks.</summary>
    public const string ClipRole = "clip";

    /// <summary>Files with fewer tracks than this have nothing to take apart.</summary>
    private const int MinSplittable = 3;
    /// <summary>OBS records at most six.</summary>
    private const int MaxTracks = 6;

    /// <summary>The track names for a recording made with these settings, the mix first.</summary>
    /// <param name="gameAlone">A game was found, so track 2 holds only its sound.</param>
    public static IReadOnlyList<string> RecordingTitles(AudioSettings audio, bool gameAlone)
    {
        var game = gameAlone && audio.GameAudioMode != GameAudioMode.Device ? GameTitle : PcSoundTitle;
        var apps = audio.ApplicationWindowSpecs.Take(AudioSettings.MaxApplications).Select(AppName).ToList();
        if (apps.Count == 0 && audio.GameAudioMode == GameAudioMode.Split)
            apps.Add(OtherTitle);
        return [MixTitle, game, MicTitle, .. apps];
    }

    /// <summary>"Discord" from a window spec "title:class:Discord.exe".</summary>
    private static string AppName(string spec)
    {
        var name = Path.GetFileNameWithoutExtension(spec.Split(':')[^1].Replace("#3A", ":").Replace("#22", "#"));
        return name.Length == 0 ? "App" : char.ToUpperInvariant(name[0]) + name[1..];
    }

    /// <summary>
    /// The tracks of <paramref name="media"/> that can be heard on their own, without the mix.
    /// A file that can't be split gives one entry for its whole sound; a silent file gives none.
    /// </summary>
    public static IReadOnlyList<SoundTrack> Of(MediaRef media)
    {
        if (media.Kind != MediaKind.Video || media.AudioTracks <= 0)
            return [];
        if (media.AudioTracks < MinSplittable)
            return [new SoundTrack(0, ClipRole, "Clip sound")];
        var tracks = new List<SoundTrack>();
        for (var index = 1; index < Math.Min(media.AudioTracks, MaxTracks); index++)
        {
            var track = Describe(index, index < media.TrackTitles.Count ? media.TrackTitles[index] : "");
            // Two tracks with one name (the same app picked twice) still need a row each.
            tracks.Add(tracks.Any(t => t.Role == track.Role)
                ? track with { Role = string.Create(CultureInfo.InvariantCulture, $"{track.Role}#{index}") }
                : track);
        }
        return tracks;
    }

    private static SoundTrack Describe(int index, string title) => title switch
    {
        GameTitle => new(index, GameRole, GameTitle),
        MicTitle or "Mic" => new(index, MicRole, "Mic"),
        OtherTitle => new(index, OtherRole, OtherTitle),
        PcSoundTitle => new(index, GameRole, PcSoundTitle),
        // Recordings from before tracks had names, in their fixed order. Track 2 held the game or the whole PC,
        // and the file doesn't say which.
        "" => index switch
        {
            1 => new(index, GameRole, PcSoundTitle),
            2 => new(index, MicRole, "Mic"),
            _ => new(index, $"app:App {index - 2}", $"App {index - 2}"),
        },
        _ => new(index, "app:" + title, title),
    };

    /// <summary>True when this file's sounds show as rows of their own.</summary>
    public static bool IsSplit(Timeline timeline, MediaRef media) =>
        !timeline.SoundJoined && media.AudioTracks >= MinSplittable && media.Kind == MediaKind.Video;

    public static SoundRowState Row(Timeline timeline, string role) =>
        timeline.SoundRows.FirstOrDefault(r => r.Role == role) ?? new SoundRowState(role);

    /// <summary>A clip's own level for one of its tracks (the row's mute not included).</summary>
    public static double GainOf(TimelineClip clip, int track) => track < clip.TrackGains.Count ? clip.TrackGains[track] : 1;

    public static TrackFade FadeOf(TimelineClip clip, int track) => track < clip.TrackFades.Count ? clip.TrackFades[track] : default;

    /// <summary>
    /// What to play for a clip: its mix, its separate tracks with their levels, or nothing.
    /// The clip's own volume and animation come on top.
    /// </summary>
    /// <param name="onlySolo">For listening while editing: leave out rows that aren't soloed.</param>
    public static IReadOnlyList<HeardTrack> Heard(Timeline timeline, TimelineClip clip, MediaRef media, bool onlySolo = false)
    {
        if (timeline.AudioMuted || clip.Muted || clip.AudioDetached || clip.Hold || media.Kind != MediaKind.Video || media.AudioTracks == 0)
            return [];
        HeardTrack[] mix = [new(0, 1, FadeOf(clip, 0))];
        // Solo on the one joined row means all of it.
        onlySolo &= !timeline.AudioSolo;
        if (timeline.SoundJoined)
            return onlySolo ? [] : mix;
        var tracks = Of(media);
        var rows = tracks.Select(t => Row(timeline, t.Role)).ToList();
        if (!IsSplit(timeline, media))
            return rows[0].Muted || (onlySolo && !rows[0].Solo) ? [] : mix;
        var heard = tracks.Zip(rows, (t, row) =>
            new HeardTrack(t.Index, row.Muted || (onlySolo && !row.Solo) ? 0 : GainOf(clip, t.Index), FadeOf(clip, t.Index))).ToList();
        return heard.All(t => Math.Abs(t.Gain - 1) < 1e-9 && t.Fade == default)
            ? [new HeardTrack(0, 1, default)]
            : heard.Where(t => t.Gain > 0).ToList();
    }

    public static TimelineClip WithGain(TimelineClip clip, int track, double gain) =>
        clip with { TrackGains = Trimmed(Set(clip.TrackGains, track, Math.Clamp(gain, 0, 2), 1), 1) };

    public static TimelineClip WithFade(TimelineClip clip, int track, TrackFade fade) =>
        clip with { TrackFades = Trimmed(Set(clip.TrackFades, track, fade, default), default) };

    private static List<T> Set<T>(IReadOnlyList<T> values, int index, T value, T filler)
    {
        var list = values.ToList();
        while (list.Count <= index)
            list.Add(filler);
        list[index] = value;
        return list;
    }

    /// <summary>Without trailing defaults, so a level that's put back leaves the clip equal to an untouched one.</summary>
    private static List<T> Trimmed<T>(List<T> values, T filler)
    {
        while (values.Count > 0 && EqualityComparer<T>.Default.Equals(values[^1], filler))
            values.RemoveAt(values.Count - 1);
        return values;
    }

    /// <summary>
    /// Changes one row's switches. <paramref name="roles"/> are all rows on screen: a switch that was set for the whole
    /// clip sound (joined, or an older edit) is first spread over them, so only the clicked row changes.
    /// </summary>
    public static Timeline WithRow(Timeline timeline, IReadOnlyCollection<string> roles, string role, Func<SoundRowState, SoundRowState> change)
    {
        var states = timeline.SoundRows.ToDictionary(r => r.Role);
        foreach (var each in roles.Append(role).Distinct())
        {
            var state = states.GetValueOrDefault(each) ?? new SoundRowState(each);
            states[each] = state with
            {
                Muted = state.Muted || timeline.AudioMuted, Solo = state.Solo || timeline.AudioSolo, Locked = state.Locked || timeline.AudioLocked,
            };
        }
        states[role] = change(states[role]);
        return timeline with
        {
            AudioMuted = false, AudioSolo = false, AudioLocked = false,
            SoundRows = states.Values.Where(s => s != new SoundRowState(s.Role)).OrderBy(s => s.Role, StringComparer.Ordinal).ToList(),
        };
    }

    /// <summary>True while any sound is soloed, so the rest is silent in the preview.</summary>
    public static bool SoloActive(Timeline timeline) =>
        timeline.AudioSolo || timeline.AudioLanes.Any(l => l.Solo) || (!timeline.SoundJoined && timeline.SoundRows.Any(r => r.Solo));

    /// <summary>
    /// Every sound of the edit on its own, for an export with separate tracks: each is the same timeline with
    /// everything else silent. Muted rows and tracks are left out.
    /// </summary>
    /// <param name="isSilent">True when a file's track holds no sound at all, so it would only add an empty track.</param>
    public static IReadOnlyList<(string Name, Timeline Timeline)> Stems(EditProject project, Func<MediaRef, int, bool>? isSilent = null)
    {
        var timeline = project.Timeline;
        var stems = new List<(string, Timeline)>();
        var withoutLanes = timeline with { AudioLanes = [] };
        var byId = project.MediaById;
        var files = timeline.Clips.Where(c => byId.ContainsKey(c.MediaId) && !c.AudioDetached && !c.Muted && !c.Hold)
            .Select(c => byId[c.MediaId]).DistinctBy(m => m.Id).ToList();
        var audible = files.SelectMany(m => Of(m).Where(t => isSilent?.Invoke(m, t.Index) != true)).DistinctBy(t => t.Role).ToList();
        if (!timeline.AudioMuted && timeline.SoundJoined && audible.Count > 0)
            stems.Add(("Clip sound", withoutLanes));
        if (!timeline.AudioMuted && !timeline.SoundJoined)
        {
            var roles = files.SelectMany(Of).Select(t => t.Role).Distinct().ToList();
            foreach (var track in audible.Where(t => !Row(timeline, t.Role).Muted))
            {
                var others = roles.Where(r => r != track.Role).Select(r => new SoundRowState(r) { Muted = true }).ToList();
                stems.Add((track.Name, withoutLanes with { SoundRows = others }));
            }
        }
        foreach (var lane in timeline.AudioLanes.Where(l => !l.Muted && l.Clips.Count > 0))
            stems.Add((lane.Name, timeline with { AudioMuted = true, AudioLanes = [lane] }));
        return stems;
    }
}
