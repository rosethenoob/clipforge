using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClipForge.Core.Engine;

/// <summary>One event line from the engine, e.g. "replaySaved" or "stats".</summary>
public sealed record EngineEvent(string Name, JsonObject Payload);

public sealed class EngineCommandException(string command, string message) : Exception(message)
{
    public string Command { get; } = command;
}

/// <summary>
/// Owns the clipforge-engine.exe child process and its NDJSON stdio protocol.
/// </summary>
/// <remarks>
/// THREADING: a dedicated reader task parses stdout; replies complete the
/// matching <see cref="TaskCompletionSource{T}"/>, everything else is raised
/// through <see cref="EventReceived"/> ON THE READER THREAD. UI subscribers
/// must marshal to the dispatcher themselves.
///
/// LIFETIME: the engine exits when its stdin closes, so disposing this object
/// (or the UI process dying for any reason) always stops capture.
///
/// CRASHES: if the process exits unexpectedly, every pending request fails
/// with <see cref="EngineCommandException"/> and <see cref="Exited"/> fires
/// with the exit code, letting the host restart it with backoff.
/// </remarks>
public sealed class EngineClient : IAsyncDisposable
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Process _process;
    private long _nextRequestId;
    private bool _disposed;
    private volatile bool _shutdownRequested;
    private long _eventCount;

    public event Action<EngineEvent>? EventReceived;
    public event Action<int, bool>? Exited; // (exitCode, wasExpected)
    public event Action<string>? StandardErrorLine;

    public int ProcessId => _process.Id;

    /// <summary>Events received so far. Replies don't count: the engine answers commands on another thread than the one that reports.</summary>
    public long EventCount => Interlocked.Read(ref _eventCount);

    private EngineClient(Process process)
    {
        _process = process;
    }

    /// <summary>Starts the engine and waits for its "engineReady" handshake.</summary>
    public static async Task<EngineClient> StartAsync(string engineExePath, string dataDirectory, CancellationToken cancellationToken)
    {
        if (!File.Exists(engineExePath))
            throw new FileNotFoundException("The capture engine is missing from the ClipForge folder.", engineExePath);

        var startInfo = new ProcessStartInfo(engineExePath)
        {
            WorkingDirectory = Path.GetDirectoryName(engineExePath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        startInfo.ArgumentList.Add("--data-dir");
        startInfo.ArgumentList.Add(dataDirectory);

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start())
            throw new InvalidOperationException("The capture engine couldn't be started.");

        var client = new EngineClient(process);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnReady(EngineEvent e)
        {
            if (e.Name == "engineReady")
                ready.TrySetResult();
        }
        client.EventReceived += OnReady;
        client.StartReaders();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await ready.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw new TimeoutException("The capture engine didn't respond after starting.");
        }
        finally
        {
            client.EventReceived -= OnReady;
        }
        return client;
    }

    private void StartReaders()
    {
        _ = Task.Run(ReadStdoutAsync);
        _ = Task.Run(ReadStderrAsync);
        _process.Exited += (_, _) => OnProcessExited();
    }

    private async Task ReadStdoutAsync()
    {
        var reader = _process.StandardOutput;
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
                continue;
            JsonObject? message;
            try
            {
                message = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                StandardErrorLine?.Invoke("Unparseable engine output: " + line);
                continue;
            }
            if (message is null)
                continue;
            Dispatch(message);
        }
    }

    private async Task ReadStderrAsync()
    {
        var reader = _process.StandardError;
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            StandardErrorLine?.Invoke(line);
    }

    private void Dispatch(JsonObject message)
    {
        var name = message["event"]?.GetValue<string>() ?? "";
        if (name == "reply")
        {
            var requestId = message["requestId"]?.GetValue<long>() ?? -1;
            if (_pending.TryRemove(requestId, out var completion))
            {
                if (message["ok"]?.GetValue<bool>() == true)
                    completion.TrySetResult(message["data"] as JsonObject ?? []);
                else
                    completion.TrySetException(new EngineCommandException("", message["error"]?.GetValue<string>() ?? "The capture engine reported an error."));
            }
            return;
        }
        message.Remove("event");
        Interlocked.Increment(ref _eventCount);
        try
        {
            EventReceived?.Invoke(new EngineEvent(name, message));
        }
        catch (Exception ex)
        {
            // A faulty subscriber must not kill the reader loop (that would
            // look like an engine hang to the rest of the app).
            StandardErrorLine?.Invoke($"Event handler for '{name}' failed: {ex.Message}");
        }
    }

    private void OnProcessExited()
    {
        var exitCode = SafeExitCode();
        foreach (var (id, completion) in _pending)
        {
            if (_pending.TryRemove(id, out _))
                completion.TrySetException(new EngineCommandException("", "The capture engine stopped unexpectedly."));
        }
        Exited?.Invoke(exitCode, _shutdownRequested);
    }

    private int SafeExitCode()
    {
        try
        {
            return _process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return -1;
        }
    }

    /// <summary>
    /// Ends an engine that no longer responds; <see cref="Exited"/> follows. Only the engine itself, not the muxer
    /// processes it started: they finish their file when the engine's end of the pipe closes.
    /// </summary>
    public void Kill()
    {
        try
        {
            _process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone or on its way out.
        }
    }

    /// <summary>Whether the process is gone, waiting up to <paramref name="limit"/> for it.</summary>
    public async Task<bool> HasExitedWithinAsync(TimeSpan limit)
    {
        using var wait = new CancellationTokenSource(limit);
        try
        {
            await _process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Sends a command and awaits its reply payload.</summary>
    public async Task<JsonObject> SendAsync(string command, JsonObject? arguments = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var requestId = Interlocked.Increment(ref _nextRequestId);
        var message = arguments is null ? new JsonObject() : (JsonObject)arguments.DeepClone();
        message["requestId"] = requestId;
        message["cmd"] = command;

        var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = completion;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_process.HasExited)
                throw new EngineCommandException(command, "The capture engine isn't running.");
            await _process.StandardInput.WriteLineAsync(message.ToJsonString()).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            _pending.TryRemove(requestId, out _);
            throw new EngineCommandException(command, "The capture engine isn't running.");
        }
        finally
        {
            _writeLock.Release();
        }

        try
        {
            return await completion.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _pending.TryRemove(requestId, out _);
            throw new EngineCommandException(command, "The capture engine took too long to respond.");
        }
        catch (EngineCommandException ex) when (ex.Command.Length == 0)
        {
            throw new EngineCommandException(command, ex.Message);
        }
    }

    /// <summary>
    /// Graceful stop: asks the engine to finalise outputs and exit, then
    /// waits. Falls back to killing the process if it doesn't exit in time.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _shutdownRequested = true;
        try
        {
            if (!_process.HasExited)
            {
                try
                {
                    await SendAsync("shutdown", timeout: TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                }
                catch (EngineCommandException)
                {
                    // Already gone or unresponsive; handled below.
                }
                _process.StandardInput.Close();
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    await _process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
        }
        catch (InvalidOperationException)
        {
            // Process was never fully started or already disposed.
        }
        finally
        {
            _disposed = true;
            _process.Dispose();
            _writeLock.Dispose();
        }
    }
}
