using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using ClipForge.Core;
using ClipForge.Core.Editing;
using ClipForge.Core.Engine;
using ClipForge.Core.Library;
using ClipForge.Core.Media;
using ClipForge.Core.Replay;
using ClipForge.Core.Settings;
using ClipForge.Data;
using Microsoft.Data.Sqlite;

namespace ClipForge.Tests;

/// <summary>The supervisor and the save coordinator against ClipForge.FakeEngine: real processes, no capture and no sound.</summary>
public class EngineSupervisorTests
{
    private static readonly MediaTools Media = Ffmpeg.Tools;
    private static readonly string FakeEngine = Path.Combine(AppContext.BaseDirectory, "ClipForge.FakeEngine.exe");
    private static readonly TimeSpan[] ShortDelays = [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50)];
    private static readonly EngineTimings Quick = new() { RestartDelays = ShortDelays };

    internal sealed class Rig : IAsyncDisposable
    {
        public string Folder { get; } = TestPaths.NewTempDirectory();
        public EngineSupervisor Engine { get; }
        /// <summary>What ReplayInterrupted said, in order.</summary>
        public BlockingCollection<bool> Interruptions { get; } = [];

        public Rig(EngineTimings timings)
        {
            Engine = new EngineSupervisor(FakeEngine, Folder, Path.Combine(Folder, "cache"), timings);
            Engine.ReplayInterrupted += Interruptions.Add;
        }

        public static async Task<Rig> StartAsync(EngineTimings? timings = null, AppSettings? settings = null)
        {
            var rig = new Rig(timings ?? Quick);
            await rig.Engine.StartAsync(settings ?? new AppSettings(), startReplay: true);
            Assert.True(rig.Engine.ReplayActive);
            return rig;
        }

        public void Behave(params string[] rules) => File.WriteAllLines(Path.Combine(Folder, "behavior.txt"), rules);

        public int Count(string command)
        {
            // Shared, because the engine may be writing to it right now.
            using var file = new FileStream(Path.Combine(Folder, "commands.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return new StreamReader(file).ReadToEnd().Split('\n').Count(line => line == command);
        }

        public string LastSaveId() => File.ReadAllText(Path.Combine(Folder, "last-save-id.txt"));

        /// <summary>The newest message of a command, as the engine received it.</summary>
        public JsonNode Last(string command) => JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, $"last-{command}.json")))!;

        /// <summary>Makes the running engine exit, with whatever <paramref name="rules"/> say waiting for the next one.</summary>
        public async Task CrashAsync(params string[] rules)
        {
            Behave(["crash die", .. rules]);
            await Assert.ThrowsAsync<EngineCommandException>(() => Engine.SendAsync("die"));
        }

        public static async Task UntilAsync(Func<bool> done, string what)
        {
            var watch = Stopwatch.StartNew();
            while (!done())
            {
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "Still waiting: " + what);
                await Task.Delay(10);
            }
        }

        public Task EmitAsync(JsonObject message) => Engine.SendAsync("emit", new JsonObject { ["message"] = message });

        /// <summary>What the real engine reports when OBS can't write a dump.</summary>
        public Task StopReplayByItselfAsync() =>
            EmitAsync(new JsonObject { ["event"] = "replayState", ["active"] = false, ["code"] = -8, ["error"] = "no space" });

        public bool NextInterruption()
        {
            Assert.True(Interruptions.TryTake(out var isRunningAgain, TimeSpan.FromSeconds(10)), "Nobody was told that replay stopped.");
            return isRunningAgain;
        }

        public async ValueTask DisposeAsync() => await Engine.DisposeAsync();
    }

    // ---- Replay that ends by itself -------------------------------------------

    [Fact]
    public async Task ReplayStopsByItself_IsStartedAgainAndTheUserIsTold()
    {
        await using var rig = await Rig.StartAsync();

        await rig.StopReplayByItselfAsync();

        Assert.True(rig.NextInterruption());
        Assert.True(rig.Engine.ReplayActive);
        Assert.Equal(2, rig.Count("startReplay"));
    }

    [Fact]
    public async Task ReplayStopsByItself_WhenItCannotStartAgain_GivesUpAndSaysSo()
    {
        await using var rig = await Rig.StartAsync();
        rig.Behave("fail startReplay");

        await rig.StopReplayByItselfAsync();

        Assert.False(rig.NextInterruption());
        Assert.False(rig.Engine.ReplayActive);
        Assert.Equal(1 + ShortDelays.Length, rig.Count("startReplay"));

        // Turning it on by hand works again, and brings the retries back.
        rig.Behave();
        await rig.Engine.SetReplayAsync(true);
        Assert.True(rig.Engine.ReplayActive);
        await rig.StopReplayByItselfAsync();
        Assert.True(rig.NextInterruption());
    }

    [Fact]
    public async Task ReplayTurnedOffByTheUser_StaysOff()
    {
        await using var rig = await Rig.StartAsync();

        await rig.Engine.SetReplayAsync(false);
        await Task.Delay(300);

        Assert.False(rig.Engine.ReplayActive);
        Assert.Equal(1, rig.Count("startReplay"));
        Assert.Empty(rig.Interruptions);
    }

    [Fact]
    public async Task ReplayStopsByItself_ThenTheUserTurnsItOff_IsNotStartedAgain()
    {
        await using var rig = await Rig.StartAsync();

        await rig.StopReplayByItselfAsync();
        await rig.Engine.SetReplayAsync(false);
        await Task.Delay(400);

        Assert.False(rig.Engine.ReplayActive);
        Assert.Empty(rig.Interruptions);
    }

    [Fact]
    public async Task ReplayStopsByItself_WhenSomethingElseBringsItBackFirst_IsNotStartedTwice()
    {
        await using var rig = await Rig.StartAsync();

        await rig.StopReplayByItselfAsync();
        await rig.Engine.SetReplayAsync(true); // before the retry's delay is over
        await Task.Delay(400);

        Assert.True(rig.Engine.ReplayActive);
        Assert.Equal(2, rig.Count("startReplay"));
    }

    // ---- Refused settings -----------------------------------------------------

    private static readonly AppSettings Defaults = new();
    private static readonly AppSettings OtherEncoder = Defaults with { Encoder = Defaults.Encoder with { BitrateKbps = Defaults.Encoder.BitrateKbps + 1000 } };

    private static int Bitrate(JsonNode configure) => configure["encoder"]!["bitrateKbps"]!.GetValue<int>();

    [Fact]
    public async Task ApplySettings_WhenRefused_GoesBackToTheOldOnesWithReplayOn()
    {
        await using var rig = await Rig.StartAsync();
        rig.Behave("fail-once configure");

        await Assert.ThrowsAsync<EngineCommandException>(() => rig.Engine.ApplySettingsAsync(OtherEncoder));

        Assert.Equal(EngineState.Ready, rig.Engine.State);
        Assert.True(rig.Engine.ReplayActive);
        Assert.Equal(Defaults.Encoder.BitrateKbps, Bitrate(rig.Last("configure")));

        // Saving the same settings again has to reach the engine.
        await rig.Engine.ApplySettingsAsync(OtherEncoder);
        Assert.True(rig.Engine.ReplayActive);
        Assert.Equal(OtherEncoder.Encoder.BitrateKbps, Bitrate(rig.Last("configure")));
    }

    [Fact]
    public async Task ApplySettings_WhileRecording_AreUsedWhenSavedAgainAfterwards()
    {
        await using var rig = await Rig.StartAsync();
        Task Recording(bool active) => rig.EmitAsync(new JsonObject { ["event"] = "recordingState", ["active"] = active });
        await Recording(true);
        await Assert.ThrowsAsync<EngineCommandException>(() => rig.Engine.ApplySettingsAsync(OtherEncoder));
        Assert.True(rig.Engine.ReplayActive);

        await Recording(false);
        await rig.Engine.ApplySettingsAsync(OtherEncoder);

        Assert.Equal(OtherEncoder.Encoder.BitrateKbps, Bitrate(rig.Last("configure")));
    }

    [Fact]
    public async Task ApplySettings_WhenTheOldOnesAreRefusedToo_RestartsTheEngineWithThem()
    {
        await using var rig = await Rig.StartAsync();
        rig.Behave("fail-once startReplay", "fail configure");
        var restarting = new TaskCompletionSource();
        rig.Engine.StateChanged += () =>
        {
            if (rig.Engine.State != EngineState.Faulted)
                return;
            rig.Behave(); // a fresh engine takes them
            restarting.TrySetResult();
        };

        await Assert.ThrowsAsync<EngineCommandException>(() => rig.Engine.ApplySettingsAsync(OtherEncoder));

        await restarting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Rig.UntilAsync(() => rig.Engine is { State: EngineState.Ready, ReplayActive: true }, "a fresh engine with replay on");
        Assert.Equal(Defaults.Encoder.BitrateKbps, Bitrate(rig.Last("configure")));
        Assert.Equal(1, rig.Engine.RestartCount);
    }

    // ---- Muted mic ------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Configure_CarriesTheMuteStateOfTheMoment(bool muted)
    {
        var saved = Defaults with { Audio = Defaults.Audio with { Microphone = Defaults.Audio.Microphone with { Muted = !muted } } };
        await using var rig = await Rig.StartAsync(settings: saved);
        await rig.Engine.SetMicMutedAsync(muted);

        await rig.Engine.ApplySettingsAsync(saved with { Audio = saved.Audio with { Desktop = saved.Audio.Desktop with { Volume = 0.5 } } });

        Assert.Equal(muted, rig.Last("configure")["audio"]!["microphone"]!["muted"]!.GetValue<bool>());
        Assert.Equal(1, rig.Count("setMuted")); // the press; nothing to put right afterwards
    }

    [Fact]
    public async Task Configure_CarriesTheMicCleanUpChoices()
    {
        await using var rig = await Rig.StartAsync();

        await rig.Engine.ApplySettingsAsync(Defaults with
        {
            Audio = Defaults.Audio with { Microphone = Defaults.Audio.Microphone with { NoiseSuppression = true, NoiseGate = true } },
        });

        var microphone = rig.Last("configure")["audio"]!["microphone"]!;
        Assert.True(microphone["noiseSuppression"]!.GetValue<bool>());
        Assert.True(microphone["noiseGate"]!.GetValue<bool>());
        Assert.Equal(0, rig.Count("stopReplay")); // changing them doesn't restart replay
    }

    // ---- Session recordings ---------------------------------------------------

    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(10);

    private static async Task<(Rig Rig, Task Stopping)> StopRecordingAsync(TimeSpan? limit = null)
    {
        var rig = await Rig.StartAsync();
        await rig.EmitAsync(new JsonObject { ["event"] = "recordingState", ["active"] = true });
        var stopping = rig.Engine.StopRecordingAsync(limit ?? StopLimit);
        await Rig.UntilAsync(() => rig.Count("stopRecording") == 1, "the stop is sent");
        await Task.Delay(100);
        return (rig, stopping);
    }

    [Fact]
    public async Task StopRecording_WaitsUntilTheFileIsFinished()
    {
        var (rig, stopping) = await StopRecordingAsync();
        await using var _ = rig;
        Assert.False(stopping.IsCompleted); // the engine has answered, but is still writing

        await rig.EmitAsync(new JsonObject { ["event"] = "recordingState", ["active"] = false, ["code"] = 0 });

        await stopping.WaitAsync(StopLimit);
    }

    [Fact]
    public async Task StopRecording_WhenTheFileCannotBeFinished_SaysWhy()
    {
        var (rig, stopping) = await StopRecordingAsync();
        await using var _ = rig;

        await rig.EmitAsync(new JsonObject { ["event"] = "recordingState", ["active"] = false, ["code"] = -4, ["error"] = "The drive is full." });

        Assert.Equal("The drive is full.", (await Assert.ThrowsAsync<EngineCommandException>(() => stopping)).Message);
    }

    [Fact]
    public async Task StopRecording_WhenTheEngineCrashes_FailsRightAway()
    {
        var (rig, stopping) = await StopRecordingAsync();
        await using var _ = rig;

        await rig.CrashAsync();

        await Assert.ThrowsAsync<EngineCommandException>(() => stopping.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task StopRecording_WhenNothingIsHeard_GivesUp()
    {
        var (rig, stopping) = await StopRecordingAsync(TimeSpan.FromMilliseconds(500));
        await using var _ = rig;

        await Assert.ThrowsAsync<EngineCommandException>(() => stopping.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // ---- Crashes and restarts -------------------------------------------------

    [Fact]
    public async Task Crash_BringsTheEngineAndReplayBack()
    {
        await using var rig = await Rig.StartAsync();

        await rig.CrashAsync();

        await Rig.UntilAsync(() => rig.Engine is { RestartCount: 1, State: EngineState.Ready, ReplayActive: true }, "the engine is back");
        Assert.Equal(2, rig.Count("init"));
    }

    [Fact]
    public async Task RestartByHand_DuringTheDelayAfterACrash_IsNotUndone()
    {
        await using var rig = await Rig.StartAsync(new EngineTimings { RestartDelays = [TimeSpan.FromSeconds(1)] });
        await rig.CrashAsync();
        await Rig.UntilAsync(() => rig.Engine.State == EngineState.Faulted, "the crash is noticed");

        await rig.Engine.RestartAsync();
        await Task.Delay(1500);

        Assert.Equal(2, rig.Count("init")); // the first start and the one by hand
        Assert.True(rig.Engine.ReplayActive);
        Assert.Equal(0, rig.Engine.RestartCount);
    }

    [Fact]
    public async Task CrashWhileRestarting_CountsOnceAndStartsOneEngine()
    {
        await using var rig = await Rig.StartAsync();
        var gaveUp = false;
        rig.Engine.StateChanged += () => gaveUp |= rig.Engine.FaultMessage?.Contains("keeps stopping", StringComparison.Ordinal) == true;

        await rig.CrashAsync("crash-once init");

        await Rig.UntilAsync(() => rig.Engine is { RestartCount: 2, State: EngineState.Ready, ReplayActive: true }, "the engine is back");
        await Task.Delay(300);
        Assert.Equal(3, rig.Count("init"));
        Assert.False(gaveUp); // two crashes and two delays: counting one twice is too many
        Assert.Equal(0, rig.Count("shutdown")); // no working engine was stopped
    }

    [Fact]
    public async Task CrashOnEveryStart_GivesUpWithAMessage()
    {
        await using var rig = await Rig.StartAsync();

        await rig.CrashAsync("crash init");

        await Rig.UntilAsync(() => rig.Engine.FaultMessage?.Contains("keeps stopping", StringComparison.Ordinal) == true, "giving up");
        await Task.Delay(300);
        Assert.Equal(1 + ShortDelays.Length, rig.Count("init"));
    }

    [Fact]
    public async Task CrashOnTheFirstStart_IsTriedAgain()
    {
        await using var rig = new Rig(Quick);
        rig.Behave("crash-once init");

        await Assert.ThrowsAsync<EngineCommandException>(() => rig.Engine.StartAsync(Defaults, startReplay: true));

        await Rig.UntilAsync(() => rig.Engine is { State: EngineState.Ready, ReplayActive: true }, "the second try works");
    }

    [Fact]
    public async Task FrozenEngine_IsRestarted()
    {
        await using var rig = await Rig.StartAsync(Quick with { SilenceLimit = TimeSpan.FromSeconds(1) });

        await rig.Engine.SendAsync("freeze");

        await Rig.UntilAsync(() => rig.Engine is { RestartCount: 1, State: EngineState.Ready, ReplayActive: true }, "the engine is back");
    }

    private static JsonObject GpuLost => new() { ["event"] = "gpuLost", ["reason"] = "0x887A0005" };

    [Fact]
    public async Task GpuLost_StopsTheEngineAndStartsAFreshOneWithReplay()
    {
        await using var rig = await Rig.StartAsync();
        var resets = 0;
        rig.Engine.GpuReset += () => Interlocked.Increment(ref resets);

        await rig.EmitAsync(GpuLost);

        await Rig.UntilAsync(() => rig.Engine is { RestartCount: 1, State: EngineState.Ready, ReplayActive: true }, "a fresh engine");
        Assert.Equal(2, rig.Count("init"));
        Assert.Equal(1, rig.Count("shutdown")); // stopped properly, so a session recording gets its end written
        await Rig.UntilAsync(() => Volatile.Read(ref resets) == 1, "the user is told");
    }

    [Fact]
    public async Task GpuLost_ReportedTwiceByOneEngine_RestartsOnce()
    {
        // A long delay, so the second report can only reach the engine that lost its GPU.
        await using var rig = await Rig.StartAsync(new EngineTimings { RestartDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)] });
        var resets = 0;
        rig.Engine.GpuReset += () => Interlocked.Increment(ref resets);

        await rig.EmitAsync(GpuLost);
        try
        {
            await rig.EmitAsync(GpuLost);
        }
        catch (EngineCommandException)
        {
            // already being stopped
        }
        await Rig.UntilAsync(() => rig.Engine is { RestartCount: 1, State: EngineState.Ready }, "a fresh engine");
        await Task.Delay(300);

        Assert.Equal(2, rig.Count("init")); // one event, one restart
        Assert.Equal(1, Volatile.Read(ref resets));
    }

    [FfmpegFact]
    public async Task SaveAsync_WhenTheGpuIsLost_FailsRightAway()
    {
        await using var rig = await Rig.StartAsync(new EngineTimings { RestartDelays = [TimeSpan.FromSeconds(5)] });
        var (saves, _) = NewCoordinator(rig);
        using var __ = saves;
        var save = saves.SaveAsync(3, _ => throw new InvalidOperationException("No dump, so nothing to build."));
        await Rig.UntilAsync(() => File.Exists(Path.Combine(rig.Folder, "last-save-id.txt")), "the save is sent");

        await rig.EmitAsync(GpuLost);

        var error = await Assert.ThrowsAsync<EngineCommandException>(() => save.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("stopped", error.Message);
    }

    [Fact]
    public async Task WorkingEngine_IsNotTakenForFrozen()
    {
        await using var rig = await Rig.StartAsync(Quick with { SilenceLimit = TimeSpan.FromMilliseconds(500) });

        await Task.Delay(1500);

        Assert.Equal(1, rig.Count("init"));
    }

    // ---- No picture -----------------------------------------------------------

    [Fact]
    public async Task CaptureFallback_WhenTheSourceJustChanged_DoesNotUndoIt()
    {
        var monitor = Defaults with { Capture = Defaults.Capture with { Source = CaptureSource.Monitor, Method = 0 } };
        var window = monitor with { Capture = monitor.Capture with { Source = CaptureSource.Window } };
        await using var rig = await Rig.StartAsync(Quick with { CaptureFallbackDelay = TimeSpan.Zero }, monitor);
        // Muting keeps the engine busy. The change waits for that first; then the engine reports the old source's
        // missing picture, so the fallback has its turn after the change.
        rig.Behave("no-picture setMuted");
        var muting = rig.Engine.SetMicMutedAsync(true);
        var changing = rig.Engine.ApplySettingsAsync(window);

        await Task.WhenAll(muting, changing);
        await Task.Delay(300);

        Assert.Equal(2, rig.Count("configure")); // the start and the change
        Assert.Equal("window", rig.Last("configure")["capture"]!["mode"]!.GetValue<string>());
    }

    [Fact]
    public async Task CaptureFallback_SwitchesMonitorCaptureToWindowsGraphicsCapture()
    {
        var monitor = Defaults with { Capture = Defaults.Capture with { Source = CaptureSource.Monitor, Method = 0 } };
        await using var rig = await Rig.StartAsync(Quick with { CaptureFallbackDelay = TimeSpan.Zero }, monitor);

        await rig.EmitAsync(new JsonObject { ["event"] = "stats", ["replayActive"] = true });

        await Rig.UntilAsync(() => rig.Count("configure") == 2, "the fallback is sent");
        Assert.Equal(2, rig.Last("configure")["capture"]!["method"]!.GetValue<int>());
    }

    // ---- Saves ----------------------------------------------------------------

    private static (ReplaySaveCoordinator Saves, ClipRepository Index) NewCoordinator(Rig rig)
    {
        var database = new Database(Path.Combine(rig.Folder, "library.db"));
        database.Initialize();
        var index = new ClipRepository(database);
        var library = new ClipLibrary(index, new EditProjectStore(Path.Combine(rig.Folder, "edits")), Path.Combine(rig.Folder, "thumbs"), Media, File.Delete);
        return (new ReplaySaveCoordinator(rig.Engine, new ClipSavePipeline(Media!, index, library)), index);
    }

    /// <summary>Answers the next save the way the engine does, once the save command has been sent.</summary>
    private static async Task AnswerSaveAsync(Rig rig, string answer, Action<JsonObject> describe)
    {
        var watch = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(rig.Folder, "last-save-id.txt")))
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
            await Task.Delay(20);
        }
        var message = new JsonObject { ["event"] = answer, ["ids"] = new JsonArray(new JsonObject { ["id"] = rig.LastSaveId() }) };
        describe(message);
        await rig.EmitAsync(message);
    }

    [FfmpegFact]
    public async Task FinishAsync_WaitsUntilTheClipIsInTheLibrary()
    {
        await using var rig = await Rig.StartAsync();
        var (saves, index) = NewCoordinator(rig);
        using var _ = saves;
        var dump = PipelineIntegrationTests.MakeDump(rig.Folder, 6);
        var save = saves.SaveAsync(3, path => new SaveRequest(path, 3, "Game", DateTime.Now, Path.Combine(rig.Folder, "Clips"), "{game}"));

        Assert.False(await saves.FinishAsync(TimeSpan.FromMilliseconds(200))); // the engine is still writing

        var quitting = saves.FinishAsync(TimeSpan.FromSeconds(20));
        await AnswerSaveAsync(rig, "replaySaved", m => m["path"] = dump);

        Assert.True(await quitting);
        Assert.Equal(0, saves.Pending);
        Assert.Equal(ClipStatus.Ready, Assert.Single(index.All()).Status);
        Assert.True(File.Exists((await save).Clip.FilePath));
    }

    [FfmpegFact]
    public async Task SaveAsync_WhenTheEngineCannotWrite_SaysSoInPlainWords()
    {
        await using var rig = await Rig.StartAsync();
        var (saves, _) = NewCoordinator(rig);
        using var __ = saves;
        var save = saves.SaveAsync(3, _ => throw new InvalidOperationException("No dump, so nothing to build."));

        await AnswerSaveAsync(rig, "replaySaveFailed", m => m["reason"] = "encoder-error");

        var error = await Assert.ThrowsAsync<EngineCommandException>(() => save);
        Assert.DoesNotContain("encoder-error", error.Message);
        Assert.Contains("drive", error.Message);
        Assert.True(await saves.FinishAsync(TimeSpan.FromSeconds(5))); // a failed save doesn't hold up quitting
    }

    [FfmpegFact]
    public async Task SaveAsync_WhenTheEngineCrashes_FailsRightAway()
    {
        await using var rig = await Rig.StartAsync();
        var (saves, _) = NewCoordinator(rig);
        using var __ = saves;
        var save = saves.SaveAsync(3, _ => throw new InvalidOperationException("No dump, so nothing to build."));
        await Rig.UntilAsync(() => File.Exists(Path.Combine(rig.Folder, "last-save-id.txt")), "the save is sent");
        await Task.Delay(100); // answered: only the footage is missing

        await rig.CrashAsync();

        var error = await Assert.ThrowsAsync<EngineCommandException>(() => save.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("stopped", error.Message);
    }

    [FfmpegFact]
    public async Task SaveAsync_WhenTheEnginePutsTwoSavesInOneFile_MakesOneClip()
    {
        await using var rig = await Rig.StartAsync();
        var (saves, _) = NewCoordinator(rig);
        using var __ = saves;
        var built = 0;
        SaveRequest Build(string path)
        {
            Interlocked.Increment(ref built);
            Thread.Sleep(300); // long enough for both to get here
            throw new InvalidOperationException("Only counting.");
        }
        async Task<(Task Save, string Id)> PressAsync(int count)
        {
            var save = saves.SaveAsync(3, Build);
            await Rig.UntilAsync(() => rig.Count("saveReplay") == count, "the save is sent");
            await Task.Delay(100);
            return (save, rig.LastSaveId());
        }
        var first = await PressAsync(1);
        await Task.Delay(ReplaySaveCoordinator.JoinWindow);
        var second = await PressAsync(2);

        await rig.EmitAsync(new JsonObject
        {
            ["event"] = "replaySaved",
            ["path"] = Path.Combine(rig.Folder, "dump.mkv"),
            ["ids"] = new JsonArray(new JsonObject { ["id"] = first.Id }, new JsonObject { ["id"] = second.Id }),
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => first.Save);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.Save);
        Assert.Equal(1, built);
    }

    // ---- Tools that hang ------------------------------------------------------

    [Fact]
    public async Task Probe_WhenTheToolHangs_IsEndedAfterTheLimit()
    {
        var media = new MediaTools(FakeEngine, FakeEngine) { ShortJobLimit = TimeSpan.FromMilliseconds(500) };

        await Assert.ThrowsAsync<MediaToolStuckException>(() => media.ProbeAsync("clip.mp4").WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Probe_WhenCanceled_IsNotReportedAsHanging()
    {
        var media = new MediaTools(FakeEngine, FakeEngine);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => media.ProbeAsync("clip.mp4", cancel.Token).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ---- Wording --------------------------------------------------------------

    [Fact]
    public void ErrorText_HasAnAnswerForErrorsNobodyExpected()
    {
        Assert.Equal("The drive is gone.", ErrorText.For(new IOException("The drive is gone."), out var isExplained));
        Assert.True(isExplained);

        foreach (var error in new Exception[] { new SqliteException("UNIQUE constraint failed: clips.file_path", 19), new Win32Exception(5), new KeyNotFoundException("missing-key") })
        {
            var text = ErrorText.For(error, out isExplained);
            Assert.False(isExplained); // so the caller logs it
            Assert.NotEqual("", text);
            Assert.DoesNotContain(error.Message, text);
        }
    }
}
