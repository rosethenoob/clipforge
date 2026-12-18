using System.Text.Json.Nodes;
using ClipForge.Core.Settings;

namespace ClipForge.Core.Engine;

public enum EngineState
{
    Stopped,
    Starting,
    Ready,
    /// <summary>Crashed or failed to start; see <see cref="EngineSupervisor.FaultMessage"/>.</summary>
    Faulted,
}

/// <summary>One "stats" event (1 Hz) from the engine.</summary>
public sealed record EngineStats(
    double Fps,
    int TargetFps,
    long RenderLagged,
    long RenderTotal,
    long EncoderSkipped,
    long EncoderTotal,
    long OutputDropped,
    double CpuPercent,
    long MemoryMb,
    bool ReplayActive,
    bool RecordingActive,
    double BufferedSeconds,
    string VideoEncoder,
    string CaptureMode,
    int ContentWidth,
    int ContentHeight,
    int AudioTracks,
    AudioLevels? Levels)
{
    public static EngineStats From(JsonObject o) => new(
        o["fps"]?.GetValue<double>() ?? 0,
        (int)(o["targetFps"]?.GetValue<long>() ?? 0),
        o["renderLagged"]?.GetValue<long>() ?? 0,
        o["renderTotal"]?.GetValue<long>() ?? 0,
        o["encoderSkipped"]?.GetValue<long>() ?? 0,
        o["encoderTotal"]?.GetValue<long>() ?? 0,
        o["outputDropped"]?.GetValue<long>() ?? 0,
        o["cpuPercent"]?.GetValue<double>() ?? 0,
        o["memoryMb"]?.GetValue<long>() ?? 0,
        o["replayActive"]?.GetValue<bool>() ?? false,
        o["recordingActive"]?.GetValue<bool>() ?? false,
        o["bufferedSeconds"]?.GetValue<double>() ?? 0,
        o["videoEncoder"]?.GetValue<string>() ?? "",
        o["captureMode"]?.GetValue<string>() ?? "",
        (int)(o["contentWidth"]?.GetValue<long>() ?? 0),
        (int)(o["contentHeight"]?.GetValue<long>() ?? 0),
        (int)(o["audioTracks"]?.GetValue<long>() ?? 4),
        o["audioLevels"] is JsonObject levels ? AudioLevels.From(levels) : null);

    /// <summary>True when the capture source currently delivers no picture (e.g. game not hooked yet).</summary>
    public bool HasNoPicture => ContentWidth == 0 || ContentHeight == 0;
}

/// <summary>
/// Loudest peak per source over the last 100 ms, in dBFS (-100 = silence).
/// Measured before volume and mute, so a muted mic still shows it's working.
/// </summary>
public sealed record AudioLevels(double GameDb, double MicDb, IReadOnlyList<double> AppDbs, bool GameFromProcess)
{
    /// <summary>Below this a source is treated as silent: real sound, even quiet menus, peaks far above it.</summary>
    public const double SilenceThresholdDb = -60;

    public static AudioLevels From(JsonObject o) => new(
        o["game"]?.GetValue<double>() ?? -100,
        o["mic"]?.GetValue<double>() ?? -100,
        o["apps"]?.AsArray().Select(a => a?["peakDb"]?.GetValue<double>() ?? -100).ToList() ?? [],
        o["gameSource"]?.GetValue<string>() == "process");
}

/// <summary>What the engine is recording right now (from its "captureTarget" event).</summary>
/// <param name="Kind">"game", "monitor", "window", "test" or "none" (game capture waiting, no fallback).</param>
/// <param name="IsFallback">True when game capture found no game and the monitor is shown instead.</param>
public sealed record CaptureTarget(string Kind, string Title, string Executable, bool IsFallback)
{
    public static CaptureTarget From(JsonObject o) => new(
        o["kind"]?.GetValue<string>() ?? "none",
        o["title"]?.GetValue<string>() ?? "",
        o["executable"]?.GetValue<string>() ?? "",
        o["fallback"]?.GetValue<bool>() ?? false);
}

/// <summary>How patient the supervisor is. Tests use shorter times.</summary>
public sealed record EngineTimings
{
    /// <summary>How long to wait before each retry, and by its length how many there are.</summary>
    public IReadOnlyList<TimeSpan> RestartDelays { get; init; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)];

    /// <summary>
    /// How long a running engine may say nothing before it counts as frozen. It normally reports ten times a second;
    /// a graphics driver that resets itself can stall it for a few seconds.
    /// </summary>
    public TimeSpan SilenceLimit { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How long Auto monitor capture may show nothing before switching to WGC.</summary>
    public TimeSpan CaptureFallbackDelay { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Keeps exactly one capture engine running, configured from settings, and
/// brings it back after a crash.
/// </summary>
/// <remarks>
/// RESTART POLICY: an unexpected exit triggers a restart after 1, 2, 5, 10, 20 s.
/// More than 5 crashes within 3 minutes means something is persistently wrong
/// (driver, broken setting); the supervisor then stays Faulted and the UI asks
/// the user to check settings instead of crash-looping and burning CPU.
/// Replay is resumed after a restart only if the user had it on.
/// Every start gets a number (<c>_run</c>), and a waiting restart does nothing
/// if a newer start came first, so it can't stop an engine that works.
///
/// FROZEN ENGINE: an engine that stops reporting is ended, which then counts
/// as a crash. Without this the app would go on showing that replay is on.
///
/// LOST GPU: after a driver reset the engine keeps running but can't capture
/// or encode again ("gpuLost" event). It is restarted like after a crash.
///
/// REFUSED SETTINGS: <c>_settings</c> is what the engine runs with, never what
/// it refused. When a change fails, the engine is put back to the settings
/// before it, replay included, so saving the same change again tries again.
///
/// REPLAY ON ITS OWN: OBS ends the replay buffer, but not the engine, when an
/// encoder fails or a save can't be written (a full drive). Nobody asked for
/// that, so replay is started again with the same delays and the same limit.
///
/// EVENTS fire on engine reader threads or the thread pool. UI code must
/// marshal to its dispatcher.
///
/// All lifecycle operations are serialised with <c>_lifecycle</c> so a crash
/// restart can't interleave with a settings change.
/// </remarks>
/// <param name="timings">Null for the usual ones.</param>
public sealed class EngineSupervisor(string enginePath, string dataDirectory, string replayCacheDirectory, EngineTimings? timings = null) : IAsyncDisposable
{
    private readonly EngineTimings _timings = timings ?? new EngineTimings();
    private static readonly TimeSpan CrashWindow = TimeSpan.FromMinutes(3);

    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly List<DateTime> _recentCrashes = []; // only touched while holding _lifecycle
    private int _run; // likewise; counts engine starts
    // Times replay ended by itself. Locked on itself: stops are noticed on the engine's reader thread.
    private readonly List<DateTime> _recentReplayStops = [];
    private EngineClient? _client;
    private AppSettings _settings = new();
    private bool _replayWanted;
    private bool _disposed;
    private DateTime? _noPictureSinceUtc;
    private bool _captureFallbackApplied;
    private string _inputOverlays = """{"overlays":[]}""";
    private IReadOnlyList<string> _failedInputOverlays = [];

    public EngineState State { get; private set; } = EngineState.Stopped;
    public string? FaultMessage { get; private set; }
    public bool ReplayActive { get; private set; }
    public bool RecordingActive { get; private set; }
    public string VideoEncoder { get; private set; } = "";
    public string ObsVersion { get; private set; } = "";
    public IReadOnlyList<string> MissingModules { get; private set; } = [];
    public EngineStats? LastStats { get; private set; }
    public int RestartCount { get; private set; }
    /// <summary>Latest capture target, or null until the engine reports one.</summary>
    public CaptureTarget? CaptureTarget { get; private set; }
    /// <summary>Runtime mic mute (hotkey/Home button). Starts from the "start muted" setting.</summary>
    public bool MicMuted { get; private set; }
    /// <summary>False on Windows versions without per-process audio capture (before Windows 10 2004).</summary>
    public bool ProcessAudioAvailable { get; private set; } = true;
    /// <summary>False after Windows refused to record "everything but the game", until the settings are applied again.</summary>
    public bool OtherAudioAvailable { get; private set; } = true;
    /// <summary>Names of the sound tracks being recorded right now.</summary>
    public IReadOnlyList<string> TrackTitles => Editing.SoundTracks.RecordingTitles(_settings.Audio,
        GameAudioTarget.Length > 0 && ProcessAudioAvailable && (_settings.Audio.GameAudioMode != GameAudioMode.Split || OtherAudioAvailable));
    /// <summary>Process whose sound is the game track (window spec), or "" while no game is known.</summary>
    public string GameAudioTarget { get; private set; } = "";

    public event Action? StateChanged;
    public event Action<EngineStats>? StatsReceived;
    /// <summary>Audio peaks, 10 times a second (engine reader thread).</summary>
    public event Action<AudioLevels>? LevelsReceived;
    public event Action<EngineEvent>? EventReceived;
    public event Action<string>? LogLine;
    /// <summary>
    /// Replay ended without anyone asking (thread pool). True: it's running again, without the footage it held.
    /// False: it kept ending and stays off until the user turns it on.
    /// </summary>
    public event Action<bool>? ReplayInterrupted;
    /// <summary>The graphics device was lost and the engine is being restarted (thread pool). Replay's footage is gone.</summary>
    public event Action? GpuReset;

    public async Task StartAsync(AppSettings settings, bool startReplay, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _settings = settings;
            _replayWanted = startReplay;
            MicMuted = settings.Audio.Microphone.Muted;
            await StartLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private static bool IsStartFailure(Exception ex) =>
        ex is EngineCommandException or TimeoutException or FileNotFoundException or InvalidOperationException or System.ComponentModel.Win32Exception;

    /// <param name="isRetry">A retry that fails plans the next one. A first start only does so if the engine crashed, not if it refused something.</param>
    private async Task StartLockedAsync(CancellationToken cancellationToken, bool isRetry = false)
    {
        _run++;
        SetState(EngineState.Starting, null);
        CaptureTarget = null;
        _captureFallbackApplied = false;
        _noPictureSinceUtc = null;
        try
        {
            Directory.CreateDirectory(replayCacheDirectory);
            var client = await EngineClient.StartAsync(enginePath, dataDirectory, cancellationToken).ConfigureAwait(false);
            client.EventReceived += OnEngineEvent;
            client.Exited += (exitCode, expected) => OnEngineExited(client, exitCode, expected);
            client.StandardErrorLine += line => LogLine?.Invoke(line);
            _client = client;

            var init = await client.SendAsync("init", new JsonObject { ["video"] = EngineCommands.Video(_settings.Video) },
                TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
            ObsVersion = init["obsVersion"]?.GetValue<string>() ?? "";
            MissingModules = init["missingModules"]?.AsArray().Select(m => m?["name"]?.GetValue<string>() ?? "").ToList() ?? [];
            ProcessAudioAvailable = init["processAudio"]?.GetValue<bool>() ?? true;

            await ConfigureLockedAsync(cancellationToken).ConfigureAwait(false);
            await SendInputOverlaysLockedAsync(cancellationToken).ConfigureAwait(false);
            SetState(EngineState.Ready, null);

            if (_replayWanted)
                await StartReplayLockedAsync(cancellationToken).ConfigureAwait(false);
            _ = Task.Run(() => WatchAsync(client), CancellationToken.None);
        }
        catch (Exception ex) when (IsStartFailure(ex))
        {
            // The pipe can break a moment before Windows reports the exit, so give it that moment.
            var crashed = _client is { } failed && await failed.HasExitedWithinAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            await StopClientLockedAsync().ConfigureAwait(false);
            SetState(EngineState.Faulted, ex.Message);
            if (crashed || isRetry)
                PlanRestartLocked();
            throw;
        }
    }

    private async Task ConfigureLockedAsync(CancellationToken cancellationToken)
    {
        OtherAudioAvailable = true; // the engine tries again with every change
        // The mute state of this moment, not the saved one: sent separately afterwards, the mic would be live in between.
        var settings = _settings with
        {
            Capture = EngineCommands.SessionCapture(_settings.Capture, _captureFallbackApplied),
            Audio = _settings.Audio with { Microphone = _settings.Audio.Microphone with { Muted = MicMuted } },
        };
        var result = await RequireClient().SendAsync("configure", EngineCommands.Configure(settings),
            TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        VideoEncoder = result["videoEncoder"]?.GetValue<string>() ?? "";
        // A fresh engine's game source has no target yet.
        if (GameAudioTarget.Length > 0)
            await RequireClient().SendAsync("setGameAudio", new JsonObject { ["window"] = GameAudioTarget },
                cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Mutes or unmutes the microphone instantly, without touching saved settings.</summary>
    public async Task SetMicMutedAsync(bool muted, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            MicMuted = muted;
            if (State == EngineState.Ready && _client is not null)
                await _client.SendAsync("setMuted", new JsonObject { ["source"] = "microphone", ["muted"] = muted },
                    cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Points the game track at a process (window spec from
    /// <see cref="EngineCommands.WindowSpecForExecutable"/>), or "" for none.
    /// Has no effect in <see cref="GameAudioMode.Device"/>.
    /// </summary>
    public async Task SetGameAudioTargetAsync(string windowSpec, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (windowSpec == GameAudioTarget)
                return;
            GameAudioTarget = windowSpec;
            if (State == EngineState.Ready && _client is not null)
                await _client.SendAsync("setGameAudio", new JsonObject { ["window"] = windowSpec },
                    cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Replaces the input overlays (message from <see cref="EngineCommands.InputOverlays"/>). Applied live, kept
    /// across engine restarts. Returns the ids whose image couldn't be loaded.
    /// </summary>
    public async Task<IReadOnlyList<string>> SetInputOverlaysAsync(JsonObject message, CancellationToken cancellationToken = default)
    {
        var json = message.ToJsonString();
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (json == _inputOverlays)
                return _failedInputOverlays;
            _inputOverlays = json;
            if (State == EngineState.Ready && _client is not null)
                await SendInputOverlaysLockedAsync(cancellationToken).ConfigureAwait(false);
            return _failedInputOverlays;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task SendInputOverlaysLockedAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await RequireClient().SendAsync("setInputOverlays", (JsonObject)JsonNode.Parse(_inputOverlays)!,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            _failedInputOverlays = result["failed"]?.AsArray().Select(f => f?["id"]?.GetValue<string>() ?? "").ToList() ?? [];
        }
        catch (EngineCommandException ex)
        {
            // An overlay is decoration. It must never be the reason capture doesn't start.
            LogLine?.Invoke("Input overlays couldn't be applied: " + ex.Message);
        }
    }

    private async Task StartReplayLockedAsync(CancellationToken cancellationToken)
    {
        await RequireClient().SendAsync("startReplay", EngineCommands.StartReplay(_settings, replayCacheDirectory),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        ReplayActive = true;
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Applies new settings. Video/encoder/buffer changes need the replay
    /// buffer stopped (its RAM history is lost); everything else applies live.
    /// </summary>
    /// <exception cref="EngineCommandException">The engine refused them. It runs with the previous settings again.</exception>
    public async Task ApplySettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previous = _settings;
            var (micWasMuted, fallbackWasApplied) = (MicMuted, _captureFallbackApplied);
            void Revert()
            {
                _settings = previous;
                MicMuted = micWasMuted;
                _captureFallbackApplied = fallbackWasApplied;
            }
            _settings = settings;
            if (previous.Audio.Microphone.Muted != settings.Audio.Microphone.Muted)
                MicMuted = settings.Audio.Microphone.Muted;
            if (previous.Capture != settings.Capture)
            {
                _captureFallbackApplied = false;
                _noPictureSinceUtc = null;
            }
            if (State != EngineState.Ready || _client is null)
                return;

            var restart = EngineCommands.NeedsPipelineRestart(previous, settings);
            var wasActive = ReplayActive;
            if (restart && RecordingActive)
            {
                Revert();
                throw new EngineCommandException("configure", "Stop the session recording before changing video or encoder settings.");
            }
            try
            {
                if (restart && wasActive)
                    await StopReplayLockedAsync(cancellationToken).ConfigureAwait(false);
                if (restart || EngineCommands.NeedsConfigure(previous, settings))
                    await ConfigureLockedAsync(cancellationToken).ConfigureAwait(false);
                if (restart && wasActive)
                    await StartReplayLockedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (EngineCommandException)
            {
                Revert();
                await RestoreLockedAsync(wasActive).ConfigureAwait(false);
                throw;
            }
            StateChanged?.Invoke();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Puts the engine back to <c>_settings</c> after a change that failed partway: the picture size may already be
    /// the new one while the encoder isn't. If that fails too, only a fresh engine is sure to match.
    /// </summary>
    private async Task RestoreLockedAsync(bool replayWasActive)
    {
        try
        {
            await ConfigureLockedAsync(CancellationToken.None).ConfigureAwait(false);
            if (replayWasActive)
                await StartReplayLockedAsync(CancellationToken.None).ConfigureAwait(false);
            StateChanged?.Invoke();
        }
        catch (EngineCommandException ex)
        {
            LogLine?.Invoke("The previous settings couldn't be put back: " + ex.Message);
            await StopClientLockedAsync().ConfigureAwait(false);
            SetState(EngineState.Faulted, "The capture engine couldn't go back to your previous settings. Restarting it…");
            PlanRestartLocked();
        }
    }

    public async Task SetReplayAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _replayWanted = enabled;
            lock (_recentReplayStops)
                _recentReplayStops.Clear(); // turned on by hand, so it gets all its retries again
            if (State != EngineState.Ready)
                return; // applied when the engine (re)starts
            if (enabled && !ReplayActive)
                await StartReplayLockedAsync(cancellationToken).ConfigureAwait(false);
            else if (!enabled && ReplayActive)
                await StopReplayLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Stops the session recording and waits until its file is complete. The engine answers before that.</summary>
    /// <exception cref="EngineCommandException">It ended with a problem. The file may still hold what was recorded.</exception>
    public async Task StopRecordingAsync(TimeSpan limit)
    {
        var finished = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnEvent(EngineEvent engineEvent)
        {
            if (engineEvent.Name != "recordingState" || engineEvent.Payload["active"]?.GetValue<bool>() == true)
                return;
            var error = engineEvent.Payload["error"]?.GetValue<string>();
            finished.TrySetResult((engineEvent.Payload["code"]?.GetValue<int>() ?? 0) == 0 ? null
                : string.IsNullOrWhiteSpace(error) ? "The end of the recording couldn't be written." : error);
        }
        void OnState()
        {
            if (State != EngineState.Ready)
                finished.TrySetResult("Capture stopped before the recording was finished.");
        }
        EventReceived += OnEvent;
        StateChanged += OnState;
        try
        {
            await SendAsync("stopRecording", timeout: limit).ConfigureAwait(false);
            if (await finished.Task.WaitAsync(limit).ConfigureAwait(false) is { } problem)
                throw new EngineCommandException("stopRecording", problem);
        }
        catch (TimeoutException)
        {
            throw new EngineCommandException("stopRecording", "The recording took too long to finish.");
        }
        finally
        {
            EventReceived -= OnEvent;
            StateChanged -= OnState;
        }
    }

    private async Task StopReplayLockedAsync(CancellationToken cancellationToken)
    {
        await RequireClient().SendAsync("stopReplay", cancellationToken: cancellationToken).ConfigureAwait(false);
        ReplayActive = false;
        StateChanged?.Invoke();
    }

    /// <summary>Sends a command to the running engine (save, screenshot, recording, queries).</summary>
    public Task<JsonObject> SendAsync(string command, JsonObject? arguments = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        RequireClient().SendAsync(command, arguments, timeout, cancellationToken);

    /// <summary>Manual restart from the UI after a persistent fault.</summary>
    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _recentCrashes.Clear();
            await StopClientLockedAsync().ConfigureAwait(false);
            await StartLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private EngineClient RequireClient() =>
        _client ?? throw new EngineCommandException("", "The capture engine isn't running.");

    private void OnEngineEvent(EngineEvent engineEvent)
    {
        switch (engineEvent.Name)
        {
            case "stats":
                var stats = EngineStats.From(engineEvent.Payload);
                LastStats = stats;
                CheckCaptureFallback(stats);
                var changed = stats.ReplayActive != ReplayActive || stats.RecordingActive != RecordingActive;
                ReplayActive = stats.ReplayActive;
                RecordingActive = stats.RecordingActive;
                StatsReceived?.Invoke(stats);
                if (changed)
                    StateChanged?.Invoke();
                break;
            case "replayState":
                ReplayActive = engineEvent.Payload["active"]?.GetValue<bool>() ?? false;
                StateChanged?.Invoke();
                // A stop we asked for has code 0.
                if (!ReplayActive && engineEvent.Payload["code"]?.GetValue<long>() is { } code and not 0)
                {
                    LogLine?.Invoke($"Instant replay stopped by itself (code {code}). {engineEvent.Payload["error"]?.GetValue<string>()}");
                    _ = Task.Run(ResumeReplayAsync);
                }
                break;
            case "recordingState":
                RecordingActive = engineEvent.Payload["active"]?.GetValue<bool>() ?? false;
                StateChanged?.Invoke();
                break;
            case "audioLevels":
                LevelsReceived?.Invoke(AudioLevels.From(engineEvent.Payload));
                return; // high-frequency; not forwarded to generic listeners
            case "captureTarget":
                CaptureTarget = CaptureTarget.From(engineEvent.Payload);
                _noPictureSinceUtc = null;
                StateChanged?.Invoke();
                break;
            case "processAudioUnavailable":
                ProcessAudioAvailable = false;
                LogLine?.Invoke("Per-app audio isn't available on this version of Windows; recording the output device instead.");
                StateChanged?.Invoke();
                break;
            case "otherAudioUnavailable":
                OtherAudioAvailable = false;
                LogLine?.Invoke("Windows can't record the game and the other sound separately here; recording the output device instead.");
                StateChanged?.Invoke();
                break;
            case "gpuLost":
                LogLine?.Invoke($"The graphics device was lost ({engineEvent.Payload["reason"]?.GetValue<string>()}). Restarting the capture engine.");
                if (_client is { } lost)
                    _ = Task.Run(() => RestartAfterGpuLossAsync(lost));
                break;
        }
        EventReceived?.Invoke(engineEvent);
    }

    /// <summary>
    /// DXGI desktop duplication sometimes never delivers a frame (monitor on
    /// another GPU, a mode change while starting, some HDR/MPO setups). OBS's
    /// "auto" picks DXGI anyway, so with Auto selected we switch this session
    /// to Windows Graphics Capture after a few seconds of no picture. Not
    /// persisted: the next start tries the faster DXGI path again.
    /// </summary>
    private void CheckCaptureFallback(EngineStats stats)
    {
        // Applies to plain monitor capture and to game capture's monitor
        // fallback while it's the visible source.
        var monitorShown = _settings.Capture.Source == CaptureSource.Monitor ||
                           (_settings.Capture.Source == CaptureSource.Game && CaptureTarget?.IsFallback == true);
        if (_captureFallbackApplied || !monitorShown || _settings.Capture.Method != 0)
            return;
        if (!stats.HasNoPicture)
        {
            _noPictureSinceUtc = null;
            return;
        }
        _noPictureSinceUtc ??= DateTime.UtcNow;
        if (DateTime.UtcNow - _noPictureSinceUtc < _timings.CaptureFallbackDelay)
            return;

        _captureFallbackApplied = true;
        LogLine?.Invoke("Monitor capture showed no picture; switching to Windows Graphics Capture for this session.");
        _ = Task.Run(ApplyCaptureFallbackAsync);
    }

    private async Task ApplyCaptureFallbackAsync()
    {
        if (_disposed)
            return;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            // Read here, not when the missing picture was noticed: the user may have picked another source meanwhile.
            if (_disposed || !_captureFallbackApplied || State != EngineState.Ready)
                return;
            var capture = EngineCommands.Capture(EngineCommands.SessionCapture(_settings.Capture, fallbackApplied: true));
            await RequireClient().SendAsync("configure", new JsonObject { ["capture"] = capture }).ConfigureAwait(false);
        }
        catch (EngineCommandException ex)
        {
            LogLine?.Invoke("Capture fallback failed: " + ex.Message);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private void OnEngineExited(EngineClient client, int exitCode, bool expected)
    {
        if (expected || _disposed)
            return;
        LogLine?.Invoke($"Capture engine exited unexpectedly (code {exitCode}).");
        _ = Task.Run(() => RecoverFromCrashAsync(client));
    }

    private async Task RecoverFromCrashAsync(EngineClient client)
    {
        // Never waits long: whatever holds the lock is talking to the engine that just died, and that fails at once.
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            // An engine that died while starting, or was replaced since, has been dealt with by whoever held the lock.
            if (_disposed || _client != client)
                return;
            await StopClientLockedAsync().ConfigureAwait(false);
            SetState(EngineState.Faulted, "The capture engine stopped unexpectedly. Restarting it…");
            PlanRestartLocked();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// A lost graphics device (driver reset, GPU dropped off) leaves the engine running but blind: every capture,
    /// texture and hardware encoder fails from then on, and libobs can't recover it without a swap chain. So the
    /// engine is stopped (a session recording still gets its end written) and started fresh, like after a crash.
    /// </summary>
    private async Task RestartAfterGpuLossAsync(EngineClient client)
    {
        if (_disposed)
            return;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || _client != client)
                return; // replaced meanwhile
            await StopClientLockedAsync().ConfigureAwait(false);
            SetState(EngineState.Faulted, "Your graphics driver reset. Restarting capture…");
            PlanRestartLocked();
        }
        finally
        {
            _lifecycle.Release();
        }
        GpuReset?.Invoke();
    }

    /// <summary>Starts the engine again after a delay, or gives up after too many crashes. The old engine has to be gone already.</summary>
    private void PlanRestartLocked()
    {
        var now = DateTime.UtcNow;
        _recentCrashes.RemoveAll(t => now - t > CrashWindow);
        _recentCrashes.Add(now);
        if (_recentCrashes.Count > _timings.RestartDelays.Count)
        {
            SetState(EngineState.Faulted,
                "The capture engine keeps stopping. Check your capture and encoder settings, then press Restart capture.");
            return;
        }
        var (run, delay) = (_run, _timings.RestartDelays[_recentCrashes.Count - 1]);
        _ = Task.Run(() => RestartLaterAsync(run, delay));
    }

    private async Task RestartLaterAsync(int run, TimeSpan delay)
    {
        await Task.Delay(delay).ConfigureAwait(false);
        if (_disposed)
            return;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || run != _run)
                return; // started by hand during the delay
            RestartCount++;
            await StartLockedAsync(CancellationToken.None, isRetry: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsStartFailure(ex))
        {
            LogLine?.Invoke("Engine restart failed: " + ex.Message); // the next try is already planned
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Ends <paramref name="client"/> if it goes quiet. Its exit is then handled like any crash.</summary>
    /// <remarks>
    /// Counts ticks instead of comparing times, so waking the PC from sleep doesn't look like hours of silence. Waits
    /// while the lock is held: applying settings can keep the engine from reporting, and those commands have their own limit.
    /// </remarks>
    private async Task WatchAsync(EngineClient client)
    {
        const int ticksToLimit = 10;
        using var timer = new PeriodicTimer(_timings.SilenceLimit / ticksToLimit);
        var (seen, quietTicks) = (client.EventCount, 0);
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            if (_disposed || _client != client)
                return;
            var count = client.EventCount;
            if (count != seen || _lifecycle.CurrentCount == 0)
            {
                (seen, quietTicks) = (count, 0);
                continue;
            }
            if (++quietTicks < ticksToLimit)
                continue;
            LogLine?.Invoke($"The capture engine said nothing for {_timings.SilenceLimit.TotalSeconds:0} seconds, so it's being restarted.");
            client.Kill();
            return;
        }
    }

    private async Task ResumeReplayAsync()
    {
        int attempt;
        lock (_recentReplayStops)
        {
            var now = DateTime.UtcNow;
            _recentReplayStops.RemoveAll(t => now - t > CrashWindow);
            _recentReplayStops.Add(now);
            attempt = _recentReplayStops.Count;
        }
        if (attempt > _timings.RestartDelays.Count)
        {
            ReplayInterrupted?.Invoke(false);
            return;
        }

        await Task.Delay(_timings.RestartDelays[attempt - 1]).ConfigureAwait(false);
        if (_disposed)
            return;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            // Turned off meanwhile, or brought back already by a settings change or by an engine restart.
            if (_disposed || !_replayWanted || ReplayActive || State != EngineState.Ready)
                return;
            await StartReplayLockedAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is EngineCommandException or TimeoutException)
        {
            // A start that fails isn't reported as a stop, so the next try has to come from here.
            LogLine?.Invoke("Instant replay couldn't start again: " + ex.Message);
            _ = Task.Run(ResumeReplayAsync);
            return;
        }
        finally
        {
            _lifecycle.Release();
        }
        ReplayInterrupted?.Invoke(true);
    }

    private async Task StopClientLockedAsync()
    {
        var client = _client;
        _client = null;
        if (client is null)
            return;
        client.EventReceived -= OnEngineEvent;
        await client.DisposeAsync().ConfigureAwait(false);
        ReplayActive = false;
        RecordingActive = false;
    }

    private void SetState(EngineState state, string? fault)
    {
        State = state;
        FaultMessage = fault;
        StateChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopClientLockedAsync().ConfigureAwait(false);
            State = EngineState.Stopped;
        }
        finally
        {
            _lifecycle.Release();
            _lifecycle.Dispose();
        }
    }
}
