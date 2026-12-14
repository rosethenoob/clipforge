using System.Diagnostics;
using System.Globalization;
using ClipForge.Core.Editing;
using ClipForge.Core.Engine;
using ClipForge.Core.Media;
using ClipForge.Core.Settings;
using Xunit;

namespace ClipForge.Tests;

public class SoundTrackEditTests
{
    private const long S = Ticks.PerSecond;

    private static readonly MediaRef New = new()
    {
        Id = "new", Path = "new.mp4", Duration = 20 * S, Width = 1920, Height = 1080, Fps = 60, AudioTracks = 4,
        TrackTitles = [SoundTracks.MixTitle, SoundTracks.GameTitle, SoundTracks.MicTitle, SoundTracks.OtherTitle],
    };
    private static readonly MediaRef Old = New with { Id = "old", AudioTracks = 5, TrackTitles = [] };
    private static readonly MediaRef Phone = New with { Id = "phone", AudioTracks = 1, TrackTitles = [] };

    private static TimelineClip Clip(string id, MediaRef media) => new() { Id = id, MediaId = media.Id, Duration = 4 * S };

    private static Timeline With(params TimelineClip[] clips) => new() { Clips = clips };

    [Fact]
    public void Tracks_AreNamedFromTheFile_OrByPositionInOldRecordings()
    {
        Assert.Equal(["Game", "Mic", "Everything else"], SoundTracks.Of(New).Select(t => t.Name));
        Assert.Equal(["Game and other sound", "Mic", "App 1", "App 2"], SoundTracks.Of(Old).Select(t => t.Name));
        Assert.Equal([SoundTracks.ClipRole], SoundTracks.Of(Phone).Select(t => t.Role));
        // The same kind of sound shares a row across clips.
        Assert.Equal(SoundTracks.Of(New).Take(2).Select(t => t.Role), SoundTracks.Of(Old).Take(2).Select(t => t.Role));
    }

    [Theory]
    [InlineData(GameAudioMode.Device, true, "Everything|Game and other sound|Microphone")]
    [InlineData(GameAudioMode.Process, true, "Everything|Game|Microphone")]
    [InlineData(GameAudioMode.Process, false, "Everything|Game and other sound|Microphone")]
    [InlineData(GameAudioMode.Split, true, "Everything|Game|Microphone|Everything else")]
    [InlineData(GameAudioMode.Split, false, "Everything|Game and other sound|Microphone|Everything else")]
    public void RecordingTitles_SayWhatTrackTwoHolds(GameAudioMode mode, bool gameFound, string expected) =>
        Assert.Equal(expected, string.Join('|', SoundTracks.RecordingTitles(new AudioSettings { GameAudioMode = mode }, gameFound)));

    [Fact]
    public void RecordingTitles_AppsTakeTheOtherTrack_AndReachTheEngine()
    {
        var audio = new AudioSettings { GameAudioMode = GameAudioMode.Split, ApplicationWindowSpecs = ["Chat:Chrome:Discord.exe", "::spotify.exe"] };
        string[] names = ["Everything", "Game", "Microphone", "Discord", "Spotify"];
        Assert.Equal(names, SoundTracks.RecordingTitles(audio, gameAlone: true));
        var message = EngineCommands.Audio(audio);
        Assert.Equal("split", message["gameAudioMode"]!.GetValue<string>());
        Assert.Equal(names, message["trackNames"]!.AsArray().Select(n => n!["name"]!.GetValue<string>()));
        // What the recorder writes is what the editor reads back.
        Assert.Equal(["Game", "Mic", "Discord", "Spotify"], SoundTracks.Of(New with { AudioTracks = 5, TrackTitles = names }).Select(t => t.Name));
    }

    [Fact]
    public void SplitMode_SurvivesSavingTheSettings()
    {
        var store = new SettingsStore(Path.Combine(TestPaths.NewTempDirectory(), "settings.json"));
        store.Save(new AppSettings { Audio = new AudioSettings { GameAudioMode = GameAudioMode.Split } });
        var loaded = store.Load();
        Assert.Equal(GameAudioMode.Split, loaded.Settings.Audio.GameAudioMode);
        Assert.Empty(loaded.Notes);
    }

    [Fact]
    public void TwoTracksWithOneName_GetTheirOwnRows()
    {
        var twice = New with { TrackTitles = ["Everything", "Game", "Microphone", "Discord"], AudioTracks = 5 };
        twice = twice with { TrackTitles = [.. twice.TrackTitles, "Discord"] };
        Assert.Equal(4, SoundTracks.Of(twice).Select(t => t.Role).Distinct().Count());
    }

    [Fact]
    public void UntouchedClip_PlaysItsMix()
    {
        Assert.Equal([new HeardTrack(0, 1, default)], SoundTracks.Heard(With(), Clip("a", New), New));
        var changedBack = SoundTracks.WithGain(SoundTracks.WithGain(Clip("a", New), 2, 0.5), 2, 1);
        Assert.Equal(Clip("a", New), changedBack);
    }

    [Fact]
    public void ALevelAFadeOrAMutedRow_PlaysTheSeparateTracks()
    {
        var quietMic = SoundTracks.WithGain(Clip("a", New), 2, 0.5);
        Assert.Equal([1, 0.5, 1], SoundTracks.Heard(With(), quietMic, New).Select(t => t.Gain));
        var faded = SoundTracks.WithFade(Clip("a", New), 1, new TrackFade(S, 0));
        Assert.Equal([1, 2, 3], SoundTracks.Heard(With(), faded, New).Select(t => t.Index));
        var muted = With() with { SoundRows = [new SoundRowState(SoundTracks.MicRole) { Muted = true }] };
        Assert.Equal([1, 3], SoundTracks.Heard(muted, Clip("a", New), New).Select(t => t.Index));
    }

    [Fact]
    public void JoinedSound_IgnoresTheSeparateLevels()
    {
        var joined = With() with { SoundJoined = true, SoundRows = [new SoundRowState(SoundTracks.GameRole) { Muted = true }] };
        Assert.Equal([new HeardTrack(0, 1, default)], SoundTracks.Heard(joined, SoundTracks.WithGain(Clip("a", New), 2, 0), New));
    }

    [Fact]
    public void Solo_LeavesOutTheOtherRows_OnlyWhileListening()
    {
        var solo = With() with { SoundRows = [new SoundRowState(SoundTracks.MicRole) { Solo = true }] };
        Assert.True(SoundTracks.SoloActive(solo));
        Assert.Equal([2], SoundTracks.Heard(solo, Clip("a", New), New, onlySolo: true).Select(t => t.Index));
        Assert.Equal([0], SoundTracks.Heard(solo, Clip("a", New), New).Select(t => t.Index));
        Assert.Empty(SoundTracks.Heard(solo, Clip("b", Phone), Phone, onlySolo: true));
    }

    [Fact]
    public void RowSwitch_StartsFromWhatTheOneRowHad()
    {
        // All clip sound was muted on the single row; unmuting Mic leaves the other two muted.
        var muted = With() with { AudioMuted = true };
        var next = SoundTracks.WithRow(muted, ["game", "mic", "other"], "mic", r => r with { Muted = !r.Muted });
        Assert.False(next.AudioMuted);
        Assert.False(SoundTracks.Row(next, "mic").Muted);
        Assert.True(SoundTracks.Row(next, "game").Muted && SoundTracks.Row(next, "other").Muted);
        Assert.Empty(SoundTracks.WithRow(SoundTracks.WithRow(With(), ["mic"], "mic", r => r with { Solo = true }), ["mic"], "mic", r => r with { Solo = false }).SoundRows);
    }

    [Fact]
    public void Fades_StayAtTheOuterEdges_WhenAClipIsSplitAndJoined()
    {
        var t = With(SoundTracks.WithFade(Clip("a", New), 2, new TrackFade(S, S / 2)));
        var split = TimelineEdits.Split(t, 2 * S).Timeline;
        Assert.Equal(new TrackFade(S, 0), SoundTracks.FadeOf(split.Clips[0], 2));
        Assert.Equal(new TrackFade(0, S / 2), SoundTracks.FadeOf(split.Clips[1], 2));
        var back = TimelineEdits.MergeWithNext(split, "a").Timeline;
        Assert.Equal(t.Clips[0], Assert.Single(back.Clips));
        // A fade right at the cut would be lost, so those two can't be joined.
        Assert.False(TimelineEdits.CanMerge(SoundTracks.WithFade(split.Clips[0], 1, new TrackFade(0, S)), split.Clips[1]));
    }

    [Fact]
    public void Detaching_GivesEachSoundItsOwnTrackAtItsLevel()
    {
        var clip = SoundTracks.WithFade(SoundTracks.WithGain(Clip("a", New), 2, 0.5), 2, new TrackFade(S, 0)) with { Volume = 0.8 };
        var media = new Dictionary<string, MediaRef> { ["new"] = New };
        var t = With(clip) with { SoundRows = [new SoundRowState(SoundTracks.GameRole) { Muted = true }] };
        var detached = TimelineEdits.DetachAudio(t, "a", media, (_, track) => track == 3).Timeline;
        Assert.Null(TimelineEdits.Validate(detached));
        Assert.Equal(["Game", "Mic"], detached.AudioLanes.Select(l => l.Name)); // the silent track is left out
        var mic = Assert.Single(detached.AudioLanes[1].Clips);
        Assert.Equal((2, 0.4, S), (mic.SourceTrack, Math.Round(mic.Volume, 6), mic.FadeIn));
        Assert.Equal(0, Assert.Single(detached.AudioLanes[0].Clips).Volume);
        Assert.Empty(SoundTracks.Heard(detached, detached.Clips[0], New));
        // Splitting keeps every sound with its half, and putting it back removes them all.
        var split = TimelineEdits.Split(detached, 2 * S).Timeline;
        Assert.All(split.AudioLanes, l => Assert.Equal(2, l.Clips.Count));
        Assert.Empty(TimelineEdits.ReattachAudio(detached, "a").Timeline.AudioLanes);
    }

    [Fact]
    public void Detaching_JoinedSound_UsesTheMix()
    {
        var t = With(Clip("a", New)) with { SoundJoined = true };
        var lane = Assert.Single(TimelineEdits.DetachAudio(t, "a", new Dictionary<string, MediaRef> { ["new"] = New }).Timeline.AudioLanes);
        Assert.Equal(("Detached audio", 0), (lane.Name, lane.Clips[0].SourceTrack));
    }

    [Fact]
    public void Stems_AreEverySoundThatIsHeard()
    {
        var music = new AudioLane { Id = "m", Name = "Music", Clips = [new AudioClip { Id = "x", MediaId = "phone", Duration = S }] };
        var timeline = With(Clip("a", New), Clip("b", Phone)) with
        {
            SoundRows = [new SoundRowState(SoundTracks.OtherRole) { Muted = true }],
            AudioLanes = [music, music with { Id = "n", Name = "Muted", Muted = true }],
        };
        var project = new EditProject { Id = "p", Media = [New, Phone], Timeline = timeline };
        Assert.Equal(["Game", "Mic", "Clip sound", "Music"], SoundTracks.Stems(project).Select(s => s.Name));
        Assert.Equal(["Game", "Clip sound", "Music"], SoundTracks.Stems(project, (_, track) => track == 2).Select(s => s.Name));
    }

    [Fact]
    public void Amend_ReachesEveryState_WithoutAnUndoStep()
    {
        var history = new EditHistory<string>("a");
        history.Do("first", "b");
        history.Do("second", "c");
        history.Undo();
        history.Amend(s => s + "!");
        Assert.Equal("b!", history.Current);
        Assert.True(history.Redo());
        Assert.Equal("c!", history.Current);
        history.Undo();
        history.Undo();
        Assert.Equal("a!", history.Current);
        Assert.False(history.CanUndo);
    }

    [Fact]
    public void SoundSettings_SurviveSaveAndLoad()
    {
        var clip = SoundTracks.WithFade(SoundTracks.WithGain(Clip("a", New), 2, 0.5), 1, new TrackFade(S, 0));
        var project = new EditProject
        {
            Id = "p", Media = [New], Export = new ExportSettings { SeparateSound = true },
            Timeline = With(clip) with { SoundJoined = true, SoundRows = [new SoundRowState("mic") { Locked = true }] },
        };
        var copy = EditProjectStore.Deserialize(EditProjectStore.Serialize(project))!;
        Assert.Equal(clip, copy.Timeline.Clips[0]);
        Assert.Equal(New, copy.Media[0]);
        Assert.Equal(project.Export, copy.Export);
        Assert.Equal(project.Timeline.SoundRows, copy.Timeline.SoundRows);
        Assert.True(copy.Timeline.SoundJoined);
    }
}

/// <summary>
/// Renders clips whose tracks each hold one tone (game 500 Hz, mic 1500 Hz, everything else 3000 Hz) and measures
/// which tones come out, and how loud. Skipped when the bundled ffmpeg isn't next to the test binaries.
/// </summary>
public sealed class SoundTrackRenderTests : IDisposable
{
    private const long S = Ticks.PerSecond;
    private const int Rate = 16000;
    private const double Level = 0.1;
    private static readonly MediaTools Tools = Ffmpeg.Tools;
    private readonly string _dir = Directory.CreateTempSubdirectory("cf-sound-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private byte[] Run(params string[] args)
    {
        var info = new ProcessStartInfo(Tools.FfmpegPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-y" }.Concat(args))
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        using var output = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(output);
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, errors.Result);
        return output.ToArray();
    }

    private async Task<MediaRef> Recording(double seconds = 4)
    {
        var raw = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".mkv");
        var d = seconds.ToString(CultureInfo.InvariantCulture);
        string Tone(int hz) => string.Create(CultureInfo.InvariantCulture, $"aevalsrc={Level}*sin(2*PI*{hz}*t):s=48000:d={d}");
        Run("-f", "lavfi", "-i", $"testsrc2=s=320x180:r=30:d={d}", "-f", "lavfi", "-i", Tone(500), "-f", "lavfi", "-i", Tone(1500), "-f", "lavfi", "-i", Tone(3000),
            "-filter_complex", "[1]asplit[g][g2];[2]asplit[m][m2];[3]asplit[o][o2];[g2][m2][o2]amix=inputs=3:normalize=0[mix]",
            "-map", "0:v", "-map", "[mix]", "-map", "[g]", "-map", "[m]", "-map", "[o]", "-c:v", "libx264", "-g", "30", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "160k", raw);
        // Names go in the way a saved clip gets them.
        var path = Path.ChangeExtension(raw, ".mp4");
        await Tools.CutLosslessAsync(raw, path, 0, seconds, titles: [SoundTracks.MixTitle, SoundTracks.GameTitle, SoundTracks.MicTitle, SoundTracks.OtherTitle]);
        return EditProject.MediaFromProbe(path, await Tools.ProbeAnyAsync(path, default));
    }

    private static Timeline One(MediaRef media) => new()
    {
        Canvas = new CanvasSettings { Width = 320, Height = 180, Fps = 30 },
        Clips = [new TimelineClip { Id = "c", MediaId = media.Id, Duration = 4 * S }],
    };

    private static EditProject Project(Timeline timeline, params MediaRef[] media) => new() { Id = "e", Media = media, Timeline = timeline };

    private async Task<string> Render(EditProject project)
    {
        Assert.Null(TimelineEdits.Validate(project.Timeline));
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".mp4");
        var plan = TimelineRenderer.Build(project, new RenderOptions());
        try
        {
            if (project.Export.SeparateSound)
            {
                var stems = SoundTracks.Stems(project).Select(s => (s.Name, TimelineRenderer.Build(project with { Timeline = s.Timeline }, new RenderOptions { SoundOnly = true }))).ToList();
                await Tools.RenderSeparateAsync(plan, stems, path, null, default);
            }
            else
            {
                await Tools.RenderAsync(plan.Arguments, plan.DurationSeconds, path, null, default);
            }
        }
        catch (MediaToolException ex)
        {
            throw new MediaToolException($"{ex.Message} {ex.Details}", ex.Details);
        }
        return path;
    }

    /// <summary>How loud the game, mic and other tones are between two moments, where 1 = as recorded.</summary>
    private (double Game, double Mic, double Other) Tones(string path, double from = 1, double to = 3, int track = 0)
    {
        var raw = Run("-i", path, "-map", $"0:a:{track}", "-ac", "1", "-ar", Rate.ToString(CultureInfo.InvariantCulture), "-f", "f32le", "-");
        var samples = new float[raw.Length / 4];
        Buffer.BlockCopy(raw, 0, samples, 0, samples.Length * 4);
        var part = samples[(int)(from * Rate)..(int)(to * Rate)];
        double Amplitude(int hz)
        {
            double re = 0, im = 0;
            for (var i = 0; i < part.Length; i++)
            {
                re += part[i] * Math.Cos(2 * Math.PI * hz * i / Rate);
                im += part[i] * Math.Sin(2 * Math.PI * hz * i / Rate);
            }
            return Math.Round(2 * Math.Sqrt(re * re + im * im) / part.Length / Level, 2);
        }
        return (Amplitude(500), Amplitude(1500), Amplitude(3000));
    }

    private static void Near((double Game, double Mic, double Other) expected, (double Game, double Mic, double Other) actual) =>
        Assert.True(Math.Abs(expected.Game - actual.Game) < 0.08 && Math.Abs(expected.Mic - actual.Mic) < 0.08 && Math.Abs(expected.Other - actual.Other) < 0.08,
            $"expected {expected}, got {actual}");

    [FfmpegFact]
    public async Task SavedClip_KeepsTheNamesOfItsTracks()
    {
        if (Tools is null) return;
        var media = await Recording();
        Assert.Equal(["Everything", "Game", "Microphone", "Everything else"], media.TrackTitles);
        // ... and passes them on when it's cut again without new names.
        var again = Path.Combine(_dir, "again.mp4");
        Assert.Equal(media.TrackTitles, (await Tools.CutLosslessAsync(media.Path, again, 0, 2)).AudioTitles);
    }

    [FfmpegFact]
    public async Task SharedCut_HasOnlyTheMix()
    {
        if (Tools is null) return;
        var media = await Recording();
        var path = Path.Combine(_dir, "shared.mp4");
        Assert.Equal(1, (await Tools.CutLosslessAsync(media.Path, path, 0, 4, mixOnly: true)).AudioStreamCount);
        Near((1, 1, 1), Tones(path));
    }

    [FfmpegFact]
    public async Task MutedRowAndLevels_ChangeOnlyTheirSound()
    {
        if (Tools is null) return;
        var media = await Recording();
        var timeline = One(media);
        Near((1, 1, 1), Tones(await Render(Project(timeline, media))));
        var noMic = timeline with { SoundRows = [new SoundRowState(SoundTracks.MicRole) { Muted = true }] };
        Near((1, 0, 1), Tones(await Render(Project(noMic, media))));
        var levels = timeline with { Clips = [SoundTracks.WithGain(SoundTracks.WithGain(timeline.Clips[0], 1, 0.5), 2, 2) with { Volume = 0.5 }] };
        Near((0.25, 1, 0.5), Tones(await Render(Project(levels, media))));
    }

    [FfmpegTheory]
    [InlineData(1.0, false)]
    [InlineData(2.0, false)]
    [InlineData(0.5, true)]
    public async Task Fade_IsInTimelineTime_AtAnySpeedAndDirection(double speed, bool reverse)
    {
        if (Tools is null) return;
        var media = await Recording(9);
        var timeline = One(media);
        timeline = timeline with { Clips = [SoundTracks.WithFade(timeline.Clips[0], 2, new TrackFade(2 * S, 2 * S)) with { Speed = speed, Reverse = reverse }] };
        var path = await Render(Project(timeline, media));
        // The mic rises over two seconds and falls over the next two; the game doesn't change.
        Near((1, 0.25, 1), Tones(path, 0.4, 0.6));
        Near((1, 0.75, 1), Tones(path, 1.4, 1.6));
        Near((1, 0.25, 1), Tones(path, 3.4, 3.6));
    }

    [FfmpegFact]
    public async Task Fade_StartsAtTheClip_AfterATransition()
    {
        if (Tools is null) return;
        var media = await Recording(9);
        var first = new TimelineClip { Id = "a", MediaId = media.Id, SourceIn = S, Duration = 3 * S };
        var second = SoundTracks.WithFade(first with { Id = "b", SourceIn = 5 * S }, 2, new TrackFade(2 * S, 0));
        var timeline = One(media) with { Clips = [first, second], Transitions = [new Transition("a", TransitionKind.Fade, S)] };
        var path = await Render(Project(timeline, media));
        Near((1, 1, 1), Tones(path, 1.5, 2.2));
        Near((1, 0.5, 1), Tones(path, 3.9, 4.1));
        Near((1, 1, 1), Tones(path, 5.2, 5.8));
    }

    [FfmpegFact]
    public async Task DetachedSounds_AddUpToTheClip()
    {
        if (Tools is null) return;
        var media = await Recording();
        var timeline = One(media);
        timeline = timeline with { Clips = [SoundTracks.WithGain(timeline.Clips[0], 2, 0.5)] };
        var detached = TimelineEdits.DetachAudio(timeline, "c", new Dictionary<string, MediaRef> { [media.Id] = media }).Timeline;
        Near((1, 0.5, 1), Tones(await Render(Project(detached, media))));
    }

    [FfmpegFact]
    public async Task SeparateTracks_AreTheMixAndThenEachSound()
    {
        if (Tools is null) return;
        var media = await Recording();
        var timeline = One(media);
        timeline = timeline with { Clips = [SoundTracks.WithGain(timeline.Clips[0], 2, 0.5)] };
        // Cut in two with a transition, so every sound goes through the same joins as the mix.
        timeline = TimelineEdits.Split(timeline, 2 * S).Timeline;
        timeline = timeline with { Transitions = [new Transition("c", TransitionKind.Fade, S / 2)] };
        var path = await Render(Project(timeline, media) with { Export = new ExportSettings { SeparateSound = true } });
        var info = await Tools.ProbeAsync(path);
        Assert.Equal(["Everything", "Game", "Mic", "Everything else"], info.AudioTitles);
        Assert.Equal(4, info.DurationSeconds, 1);
        Near((1, 0.5, 1), Tones(path, 0.5, 1.5, track: 0));
        Near((1, 0, 0), Tones(path, 0.5, 1.5, track: 1));
        Near((0, 0.5, 0), Tones(path, 2.5, 3.5, track: 2));
        Near((0, 0, 1), Tones(path, 2.5, 3.5, track: 3));
        Assert.Single(Directory.GetFiles(_dir, "*partial*").Concat([""])); // no leftovers
    }
}
