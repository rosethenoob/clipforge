using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ClipForge.App.Editor;
using ClipForge.Core.Editing;
using ClipForge.Core.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>Level and fades of one sound inside the selected clip (the Sound part of the Clip tab).</summary>
public sealed partial class ClipSoundViewModel : ObservableObject
{
    private readonly EditorViewModel _editor;
    private readonly int _track;
    private readonly bool _loading;

    internal ClipSoundViewModel(EditorViewModel editor, TimelineClip clip, SoundTrack track, bool hasVolume)
    {
        _editor = editor;
        _track = track.Index;
        Role = track.Role;
        Name = track.Name;
        HasVolume = hasVolume;
        _loading = true;
        Volume = SoundTracks.GainOf(clip, _track) * 100;
        var fade = SoundTracks.FadeOf(clip, _track);
        FadeIn = Ticks.ToSeconds(fade.In);
        FadeOut = Ticks.ToSeconds(fade.Out);
        _loading = false;
    }

    public string Role { get; }
    public string Name { get; }
    /// <summary>False for a clip's whole sound: the clip's Volume slider above already sets that.</summary>
    public bool HasVolume { get; }

    [ObservableProperty] private double _volume;
    [ObservableProperty] private double _fadeIn;
    [ObservableProperty] private double _fadeOut;

    partial void OnVolumeChanged(double value) =>
        Change("volume", c => SoundTracks.WithGain(c, _track, value / 100));

    partial void OnFadeInChanged(double value) =>
        Change("fade in", c => SoundTracks.WithFade(c, _track, SoundTracks.FadeOf(c, _track) with { In = Ticks.FromSeconds(value) }));

    partial void OnFadeOutChanged(double value) =>
        Change("fade out", c => SoundTracks.WithFade(c, _track, SoundTracks.FadeOf(c, _track) with { Out = Ticks.FromSeconds(value) }));

    private void Change(string what, Func<TimelineClip, TimelineClip> change)
    {
        if (!_loading)
            _editor.ChangeClipSound(Role, $"{Name.ToLowerInvariant()} {what}", change);
    }
}

/// <summary>The separate sounds of clips: which rows there are, their switches, and the levels of the selected clip.</summary>
public sealed partial class EditorViewModel
{
    /// <summary>Prefix of a sound row's key; the rest is its role.</summary>
    private const string SoundKey = "S:";

    /// <summary>
    /// The rows that replace the single clip sound row, or null while there's only that one: the sound is joined,
    /// no clip has separate tracks (or it was moved to its own track), or the files haven't been listened to yet (tracks without any sound get no row).
    /// </summary>
    private List<SoundTrack>? SeparateSounds() => Timeline.SoundJoined ? null : FindSounds();

    private List<SoundTrack>? FindSounds()
    {
        if (Project is not { } project)
            return null;
        var files = project.Timeline.Clips.Where(c => !c.AudioDetached && !c.Hold).Select(c => project.MediaById.GetValueOrDefault(c.MediaId)).OfType<MediaRef>()
            .DistinctBy(m => m.Id).Where(m => m.Kind == MediaKind.Video && m.AudioTracks > 0).ToList();
        var split = timelineWithRows(project.Timeline);
        if (!files.Any(m => SoundTracks.IsSplit(split, m)) || files.Any(m => SoundTracks.IsSplit(split, m) && !Previews.HasSound(m)))
            return null;
        var sounds = files.SelectMany(m => SoundTracks.Of(m).Where(t => !Previews.IsSilent(m, t.Index)))
            .GroupBy(t => t.Role)
            // Clips recorded in different ways can share a row; the wider name is then the right one.
            .Select(g => g.FirstOrDefault(t => t.Name == SoundTracks.PcSoundTitle) ?? g.First())
            .OrderBy(t => t.Role switch
            {
                SoundTracks.GameRole => 0, SoundTracks.MicRole => 1, SoundTracks.OtherRole => 3, SoundTracks.ClipRole => 4, _ => 2,
            }).ThenBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        return sounds.Count == 0 ? null : sounds;

        static Timeline timelineWithRows(Timeline timeline) => timeline with { SoundJoined = false };
    }

    /// <summary>
    /// Reads the names of clips' sound tracks from their files: the Library doesn't keep them, and edits from older
    /// versions never had them. Not an undo step, because it isn't something the user did.
    /// </summary>
    private async Task ReadTrackNamesAsync(string projectId)
    {
        if (_services.Media is not { } tools || Project is not { } project)
            return;
        foreach (var media in project.Media.Where(m => m is { Kind: MediaKind.Video, AudioTracks: > 2, TrackTitles.Count: 0 } && File.Exists(m.Path)))
        {
            IReadOnlyList<string> names;
            try
            {
                names = (await tools.ProbeAsync(media.Path).ConfigureAwait(true)).AudioTitles;
            }
            catch (Exception ex) when (ex is MediaToolException or IOException)
            {
                continue; // rows then go by position: game, mic, apps
            }
            if (Project?.Id != projectId)
                return; // another edit was opened meanwhile
            if (names.All(n => n.Length == 0))
                continue;
            EditProject WithNames(EditProject p) =>
                p with { Media = p.Media.Select(m => m.Id == media.Id ? m with { TrackTitles = names } : m).ToList() };
            if (_gestureBase is { } started)
                _gestureBase = WithNames(started); // a drag builds on the state it began with
            _history!.Amend(WithNames);
        }
    }

    /// <summary>The Join sound / Split sound button shows once there's something to switch between.</summary>
    public bool CanSplitSound => FindSounds() is { Count: > 1 };
    public string SplitSoundText => Timeline.SoundJoined ? "Split sound" : "Join sound";

    [RelayCommand]
    private void ToggleSplitSound()
    {
        if (Project is not { } project || SoundLocked(null))
            return;
        var join = !project.Timeline.SoundJoined;
        Apply(join ? "join sound" : "split sound", project with { Timeline = project.Timeline with { SoundJoined = join } });
        if (join && Timeline.Clips.Any(c => c.TrackGains.Count > 0 || c.TrackFades.Count > 0) | Timeline.SoundRows.Any(r => r.Muted))
            Message = "Clips play their original mix now. The levels you set come back with Split sound.";
    }

    /// <summary>A finished waveform can add rows, and shows whether a track is silent.</summary>
    private void OnSoundsAnalyzed()
    {
        // Not TimelineChanged: that stops playback, and other previews finish while something plays.
        _rowsFor = null;
        OnPropertyChanged(nameof(TrackRows));
        OnPropertyChanged(nameof(CanSplitSound));
        SyncClipSounds();
    }

    private void ToggleSoundRow(string key, string what)
    {
        if (Project is not { } project)
            return;
        var roles = (SeparateSounds() ?? []).Select(s => s.Role).ToList();
        var next = SoundTracks.WithRow(project.Timeline, roles, key[SoundKey.Length..], row => what switch
        {
            "mute" => row with { Muted = !row.Muted },
            "solo" => row with { Solo = !row.Solo },
            _ => row with { Locked = !row.Locked },
        });
        Apply($"{what} track", project with { Timeline = next });
    }

    /// <summary>True (with a message) when the row can't be changed. Null = any row of the clips' sound.</summary>
    private bool SoundLocked(string? role)
    {
        var locked = Timeline.AudioLocked || (role is null ? Timeline.SoundRows.Any(r => r.Locked) : !Timeline.SoundJoined && SoundTracks.Row(Timeline, role).Locked);
        if (locked)
            LockedLane();
        return locked;
    }

    // ---- The selected clip's sounds --------------------------------------------

    private string _clipSoundsFor = "";

    /// <summary>One entry per sound of the selected clip.</summary>
    [ObservableProperty] private IReadOnlyList<ClipSoundViewModel> _clipSounds = [];

    /// <summary>The longest fade that fits the selected clip, in seconds.</summary>
    public double ClipFadeMax => Math.Min(10, Ticks.ToSeconds(SelectedClip?.Duration ?? 0));

    /// <summary>
    /// Rebuilds the entries when the clip, its sounds or its levels changed, but not while one of these sliders is
    /// doing the changing: replacing the slider under the mouse would end the drag.
    /// </summary>
    private void SyncClipSounds()
    {
        if (_changingClipSound)
            return;
        OnPropertyChanged(nameof(ClipFadeMax));
        var (shown, split, key) = ShownSounds();
        if (key == _clipSoundsFor)
            return;
        _clipSoundsFor = key;
        ClipSounds = SelectedClip is { } clip ? shown.Select(t => new ClipSoundViewModel(this, clip, t, split)).ToList() : [];
    }

    /// <summary>The sounds to list for the selected clip, and a key that changes with anything shown about them.</summary>
    private (IReadOnlyList<SoundTrack> Sounds, bool Split, string Key) ShownSounds()
    {
        if (SelectedClip is not { } clip || MediaFor(clip) is not { } media || clip.Hold || clip.AudioDetached || SoundTracks.Of(media) is not { Count: > 0 } tracks)
            return ([], false, "");
        var split = SoundTracks.IsSplit(Timeline, media);
        var shown = split ? tracks.Where(t => !Previews.IsSilent(media, t.Index)).ToList() : [new SoundTrack(0, SoundTracks.ClipRole, "Clip sound")];
        return (shown, split, string.Join('|', shown.Select(t => $"{t.Index}{t.Name}{SoundTracks.GainOf(clip, t.Index)}{SoundTracks.FadeOf(clip, t.Index)}").Prepend(clip.Id)));
    }

    private bool _changingClipSound;

    internal void ChangeClipSound(string role, string what, Func<TimelineClip, TimelineClip> change)
    {
        if (Project is null || SelectedClip is null)
            return;
        if (SoundLocked(role) || Locked())
        {
            _clipSoundsFor = "refused"; // puts the slider back
            SyncClipSounds();
            return;
        }
        _changingClipSound = true;
        try
        {
            UpdateSelected(what, change);
        }
        finally
        {
            _changingClipSound = false;
            _clipSoundsFor = ShownSounds().Key; // the sliders already show it
        }
    }
}
