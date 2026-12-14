using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using ClipForge.Core.Engine;
using ClipForge.Core.Library;

namespace ClipForge.Core.Replay;

/// <summary>
/// Turns "save" presses into finished clips, safely under rapid repeats.
/// </summary>
/// <remarks>
/// FLOW: press → engine "saveReplay{saveId}" → engine dumps its RAM buffer to
/// the cache → "replaySaved{ids, path}" → ClipSavePipeline trims/moves/indexes.
///
/// REPEATED PRESSES:
///  * a press within <see cref="JoinWindow"/> of a request for the same length joins it
///    (same moment; one clip, no duplicate). The two save shortcuts can ask for
///    different lengths, and those must give two clips;
///  * later presses send their own saveId; the engine allows one dump at a
///    time and merges ids that queue up meanwhile into the NEXT dump. Ids that
///    share one dump share one clip per requested length (dedup by path and length).
///  * post-processing runs one clip at a time (_pipelineGate) so a burst of
///    saves can't launch a pile of concurrent ffmpeg processes mid-game.
///
/// FAILURE: engine "replaySaveFailed" or a 60 s timeout fails the save with a
/// readable message; nothing is reported as saved unless the pipeline finished.
/// An engine that stops takes its buffer along, so its saves fail right away.
/// </remarks>
public sealed class ReplaySaveCoordinator : IDisposable
{
    public static readonly TimeSpan JoinWindow = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan EngineTimeout = TimeSpan.FromSeconds(60);

    private readonly EngineSupervisor _engine;
    private readonly ClipSavePipeline _pipeline;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _awaitingDump = new();
    private readonly ConcurrentDictionary<DumpKey, Lazy<Task<SaveOutcome>>> _byDump = new();
    private readonly SemaphoreSlim _pipelineGate = new(1, 1);
    private readonly object _joinLock = new();
    private readonly ConcurrentDictionary<Task, bool> _unfinished = new();
    // Newest request per length: pressing the two shortcuts in turn must still join each with its own.
    private readonly Dictionary<int, (DateTime At, Task<SaveOutcome> Task)> _lastRequests = [];

    /// <summary>One finished cut: a dump can be cut to several lengths, but only once to each. Paths ignore case, like Windows.</summary>
    public readonly record struct DumpKey
    {
        public DumpKey(string path, int seconds) => (Path, Seconds) = (path.ToUpperInvariant(), seconds);
        public string Path { get; }
        public int Seconds { get; }
    }

    /// <summary>Whether a press joins an earlier request for the same length instead of making another clip.</summary>
    /// <param name="failed">A failed save is never joined, so pressing again retries.</param>
    public static bool Joins(DateTime earlier, DateTime now, bool failed) => !failed && now - earlier < JoinWindow;

    public ReplaySaveCoordinator(EngineSupervisor engine, ClipSavePipeline pipeline)
    {
        _engine = engine;
        _pipeline = pipeline;
        engine.EventReceived += OnEngineEvent;
        engine.StateChanged += OnEngineStateChanged;
    }

    /// <summary>Number of saves not yet finished (for "Saving…" UI).</summary>
    public int Pending => _unfinished.Count;

    /// <summary>The most recent successful save (target of "extend").</summary>
    public ClipRecord? LastSaved { get; private set; }

    /// <param name="seconds">Clip length. Has to be the length <paramref name="buildRequest"/> asks for.</param>
    /// <param name="buildRequest">Called once the dump exists, to fill in game/library details at that moment.</param>
    public Task<SaveOutcome> SaveAsync(int seconds, Func<string, SaveRequest> buildRequest)
    {
        lock (_joinLock)
        {
            var now = DateTime.UtcNow;
            // Join even if the earlier save already finished: on a fast SSD a
            // save completes in under a second, and a double-tap must still
            // yield one clip. A FAILED save is not joined so a retry works.
            if (_lastRequests.TryGetValue(seconds, out var last) && Joins(last.At, now, last.Task.IsFaulted || last.Task.IsCanceled))
                return last.Task;
            var task = Track(SaveCoreAsync(seconds, buildRequest));
            _lastRequests[seconds] = (now, task);
            return task;
        }
    }

    /// <summary>
    /// Waits until every save and extension is in the Library or has failed. For quitting: the engine has to stay
    /// up until its footage is written, and a clip cut off halfway would only come back at the next start.
    /// </summary>
    /// <returns>False if the limit passed first. What was being cut is then finished at the next start.</returns>
    public async Task<bool> FinishAsync(TimeSpan limit)
    {
        var deadline = Task.Delay(limit);
        while (!_unfinished.IsEmpty)
        {
            // Only waits: whoever asked for a save reports how it went.
            var all = Task.WhenAll(_unfinished.Keys.Select(t => t.ContinueWith(_ => { }, TaskScheduler.Default)));
            if (await Task.WhenAny(all, deadline).ConfigureAwait(false) == deadline)
                return false;
        }
        return true;
    }

    private Task<SaveOutcome> Track(Task<SaveOutcome> work)
    {
        _unfinished[work] = true;
        work.ContinueWith(t => _unfinished.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return work;
    }

    private async Task<SaveOutcome> SaveCoreAsync(int seconds, Func<string, SaveRequest> buildRequest)
    {
        if (!_engine.ReplayActive)
            throw new EngineCommandException("saveReplay", "Instant replay is off. Turn it on to start keeping your gameplay.");

        var saveId = Guid.NewGuid().ToString("N")[..12];
        var dumpReady = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _awaitingDump[saveId] = dumpReady;
        string dumpPath;
        try
        {
            await _engine.SendAsync("saveReplay", new JsonObject { ["saveId"] = saveId }).ConfigureAwait(false);
            dumpPath = await dumpReady.Task.WaitAsync(EngineTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new EngineCommandException("saveReplay", "Saving took too long and was canceled.");
        }
        finally
        {
            _awaitingDump.TryRemove(saveId, out _);
        }

        // Several ids can resolve to the same dump; process it once. All ids of
        // one dump are resolved by the same event, so forgetting the path after
        // a grace period can't cause a duplicate clip, and keeps the map small.
        var key = new DumpKey(dumpPath, seconds);
        // Lazy, because GetOrAdd may call its factory for each of them at once, and each call would cut a clip.
        var processing = _byDump.GetOrAdd(key, _ => new(() => ProcessDumpAsync(buildRequest(dumpPath))));
        try
        {
            var outcome = await processing.Value.ConfigureAwait(false);
            LastSaved = outcome.Clip;
            return outcome;
        }
        finally
        {
            _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => _byDump.TryRemove(key, out Lazy<Task<SaveOutcome>>? _),
                TaskScheduler.Default);
        }
    }

    private async Task<SaveOutcome> ProcessDumpAsync(SaveRequest request)
    {
        await _pipelineGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await _pipeline.SaveAsync(request).ConfigureAwait(false);
        }
        finally
        {
            _pipelineGate.Release();
        }
    }

    public Task<SaveOutcome> ExtendLastAsync(double extraSeconds) => Track(ExtendLastCoreAsync(extraSeconds));

    private async Task<SaveOutcome> ExtendLastCoreAsync(double extraSeconds)
    {
        var last = LastSaved ?? throw new ExtensionUnavailableException();
        await _pipelineGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await _pipeline.ExtendAsync(last, extraSeconds).ConfigureAwait(false);
        }
        finally
        {
            _pipelineGate.Release();
        }
    }

    private void OnEngineEvent(EngineEvent engineEvent)
    {
        if (engineEvent.Name is not ("replaySaved" or "replaySaveFailed"))
            return;
        var ids = engineEvent.Payload["ids"]?.AsArray()
            .Select(node => node?["id"]?.GetValue<string>())
            .Where(id => id is not null)
            .ToList() ?? [];

        foreach (var id in ids)
        {
            if (!_awaitingDump.TryGetValue(id!, out var completion))
                continue;
            if (engineEvent.Name == "replaySaved")
                completion.TrySetResult(engineEvent.Payload["path"]?.GetValue<string>() ?? "");
            else
                completion.TrySetException(new EngineCommandException("saveReplay", Explain(engineEvent.Payload["reason"]?.GetValue<string>())));
        }
    }

    private void OnEngineStateChanged()
    {
        if (_engine.State == EngineState.Ready)
            return;
        foreach (var completion in _awaitingDump.Values)
            completion.TrySetException(new EngineCommandException("saveReplay", "The capture engine stopped before the footage was written."));
    }

    /// <summary>The engine reports why a save failed as a code; this is what the user reads.</summary>
    private static string Explain(string? reason) => reason switch
    {
        "replay-stopped" => "Instant replay was turned off before the clip was finished.",
        "encoder-error" => "The footage couldn't be written. The drive may be full or unavailable.",
        "timeout" => "Writing the footage took too long.",
        _ => "The capture engine couldn't write the footage.",
    };

    public void Dispose()
    {
        _engine.EventReceived -= OnEngineEvent;
        _engine.StateChanged -= OnEngineStateChanged;
        _pipelineGate.Dispose();
    }
}
