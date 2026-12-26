using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Media;
using ClipForge.App.Services;
using ClipForge.Core.Editing;

namespace ClipForge.App.Editor;

/// <summary>
/// Plays the audio tracks (music, effects, voiceover, detached clip sound), and a clip's separate sounds when
/// their levels differ from its mix, alongside the editor's main video player.
/// </summary>
/// <remarks>
/// One <see cref="MediaPlayer"/> per lane, driven from the editor clock: each
/// tick it opens the item under the playhead, applies volume (item × track ×
/// master × fades) and re-seeks only when it has drifted more than
/// <see cref="DriftLimit"/>, because seeking every tick makes audible clicks.
///
/// Solo is a preview aid only: while any track is soloed, only soloed tracks
/// are heard. The export ignores solo and plays every track that isn't muted.
///
/// Must be used from the UI thread (MediaPlayer has thread affinity).
/// </remarks>
public sealed class LanePlayback(PlayableMedia playable)
{
    /// <summary>Allowed audio/picture drift before re-seeking.</summary>
    private static readonly TimeSpan DriftLimit = TimeSpan.FromMilliseconds(120);

    /// <summary>Same base level as the main player (MediaElement's default), so tracks sit at the same loudness.</summary>
    private const double BaseVolume = 0.5;

    /// <summary>
    /// After a seek or Play, MediaPlayer reports the target position for a moment
    /// before audio really moves; drift checks wait this long so they don't chase
    /// that settling with more seeks (each seek restarts the audio a little late).
    /// </summary>
    private static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(400);

    /// <summary>A sound starting this soon is opened ahead of time, so its first words aren't lost to file opening.</summary>
    private const long PreloadWindow = 2 * Ticks.PerSecond;

    private sealed class Voice
    {
        public required MediaPlayer Player { get; init; }
        public string? Source { get; set; }
        public bool Opening { get; set; }
        /// <summary>Seek on the next update (computed then, so it's never stale).</summary>
        public bool NeedsSeek { get; set; }
        public bool Playing { get; set; }
        public double Rate { get; set; } = 1;
        public Stopwatch SinceSeek { get; } = new();
    }

    private readonly Dictionary<string, Voice> _voices = [];

    /// <summary>Voices of the current clip's separate sounds; lanes use their own id.</summary>
    private const string ClipVoice = "clip:";

    /// <summary>Brings every lane to <paramref name="time"/>. <paramref name="playing"/> false pauses them all.</summary>
    public void Update(Timeline timeline, IReadOnlyDictionary<string, MediaRef> media, long time, bool playing, bool silenced)
    {
        var solo = SoundTracks.SoloActive(timeline);
        foreach (var stale in _voices.Keys.Where(k => !k.StartsWith(ClipVoice, StringComparison.Ordinal)).Except(timeline.AudioLanes.Select(l => l.Id)).ToList())
        {
            _voices[stale].Player.Close();
            _voices.Remove(stale);
        }
        foreach (var lane in timeline.AudioLanes)
        {
            var current = lane.Clips.FirstOrDefault(c => c.Start <= time && time < c.End);
            // Nothing under the playhead: get the next sound ready (paused) if it starts soon.
            var item = current ?? lane.Clips.FirstOrDefault(c => c.Start > time && c.Start - time <= PreloadWindow);
            var file = item is null ? null : media.GetValueOrDefault(item.MediaId);
            if (item is null || file is null || !File.Exists(file.Path))
            {
                Pause(lane.Id);
                continue;
            }
            var voice = VoiceFor(lane.Id);
            // Video files with several audio tracks play silently in Windows; use the one-track copy.
            var source = file.Kind != MediaKind.Video ? file.Path
                : (item.SourceTrack > 0 || playable.NeedsConversion(file.Path, file.VideoCodec) ? playable.TryGetTrack(file.Path, item.SourceTrack) : playable.TryGet(file.Path, file.AudioTracks)) ?? file.Path;
            Open(voice, source);
            var audible = current is not null && playing && !silenced && !lane.Muted && (!solo || lane.Solo) && time < timeline.Duration;
            var offset = Math.Clamp(time - item.Start, 0, item.Duration);
            var position = TimeSpan.FromTicks((item.SourceIn + offset) * 10); // µs → 100 ns
            Follow(lane.Id, voice, position, audible, item.ValueAt(AnimatedProperty.Volume, time - item.Start) * lane.Gain * timeline.MasterGain * item.FadeGainAt(time));
        }
    }

    /// <summary>
    /// Plays a clip's sounds from one small file each, at their own levels.
    /// </summary>
    /// <param name="heard">What to play (<see cref="SoundTracks.Heard"/>). The mix isn't played here: the video player has it.</param>
    /// <param name="level">Volume of the whole clip at this moment.</param>
    /// <param name="rate">Clip speed × preview speed.</param>
    /// <returns>False while the files are still being made or there's only the mix to play, so the video player has to be heard.</returns>
    public bool UpdateClip(TimelineClip clip, MediaRef media, IReadOnlyList<HeardTrack> heard, long offset, double level, double rate, bool playing)
    {
        var files = heard.Where(h => h.Index > 0).Select(h => (Track: h, File: playable.TryGetTrack(media.Path, h.Index))).ToList();
        var ready = files.Count > 0 && files.TrueForAll(f => f.File is not null);
        var used = ready ? files.Select(f => ClipVoice + f.Track.Index).ToHashSet() : [];
        foreach (var other in _voices.Keys.Where(k => k.StartsWith(ClipVoice, StringComparison.Ordinal) && !used.Contains(k)))
            Pause(other);
        if (!ready)
            return false;
        var position = TimeSpan.FromTicks((clip.SourceIn + (long)(offset * clip.Speed)) * 10);
        foreach (var (track, file) in files)
        {
            var voice = VoiceFor(ClipVoice + track.Index);
            Open(voice, file!);
            if (Math.Abs(voice.Rate - rate) > 1e-6)
                voice.Player.SpeedRatio = voice.Rate = rate;
            Follow(ClipVoice + track.Index, voice, position, playing, level * track.Gain * track.Fade.GainAt(offset, clip.Duration));
        }
        return true;
    }

    private static void Open(Voice voice, string source)
    {
        if (string.Equals(voice.Source, source, StringComparison.OrdinalIgnoreCase))
            return;
        voice.Source = source;
        voice.Opening = true;
        voice.Playing = false;
        voice.Player.Open(new Uri(source));
    }

    /// <summary>Keeps one voice at <paramref name="position"/>, playing or parked there.</summary>
    private void Follow(string id, Voice voice, TimeSpan position, bool audible, double volume)
    {
        if (voice.Opening)
            return; // MediaOpened sets NeedsSeek; the next tick seeks with a fresh position
        if (!audible)
        {
            // Paused (or waiting for the next sound): park at the right spot so starting is instant.
            Pause(id);
            if ((voice.Player.Position - position).Duration() > DriftLimit)
                Seek(voice, position);
            return;
        }
        if (voice.NeedsSeek || !voice.Playing
            || (voice.SinceSeek.Elapsed > SettleTime && (voice.Player.Position - position).Duration() > DriftLimit))
            Seek(voice, position);
        voice.Player.Volume = Math.Clamp(BaseVolume * volume, 0, 1);
        if (!voice.Playing)
        {
            voice.Player.Play();
            voice.Playing = true;
        }
    }

    private static void Seek(Voice voice, TimeSpan position)
    {
        voice.Player.Position = position;
        voice.NeedsSeek = false;
        voice.SinceSeek.Restart();
    }

    public void PauseAll()
    {
        foreach (var id in _voices.Keys)
            Pause(id);
    }

    public void Close()
    {
        foreach (var voice in _voices.Values)
            voice.Player.Close();
        _voices.Clear();
    }

    private void Pause(string laneId)
    {
        if (_voices.TryGetValue(laneId, out var voice) && voice.Playing)
        {
            voice.Player.Pause();
            voice.Playing = false;
        }
    }

    private Voice VoiceFor(string laneId)
    {
        if (_voices.TryGetValue(laneId, out var existing))
            return existing;
        var voice = new Voice { Player = new MediaPlayer() };
        voice.Player.MediaOpened += (_, _) =>
        {
            voice.Opening = false;
            voice.NeedsSeek = true;
        };
        voice.Player.MediaFailed += (_, _) => voice.Opening = false;
        _voices[laneId] = voice;
        return voice;
    }
}
