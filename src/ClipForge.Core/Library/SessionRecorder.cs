using System.Data.Common;
using System.Text.Json.Nodes;
using ClipForge.Core.Engine;

namespace ClipForge.Core.Library;

/// <summary>
/// Where session recordings and their bookmarks are kept. Implemented by
/// ClipForge.Data.SessionRepository; an interface so Core stays free of SQLite.
/// </summary>
public interface ISessionIndex
{
    void Start(SessionRecord session);
    void Finish(string sessionId, DateTime endedUtc, SessionStatus status);
    void AddBookmark(BookmarkRecord bookmark);
}

/// <summary>How a recording ended.</summary>
/// <param name="Problem">Why it didn't end cleanly. Null when it did.</param>
/// <param name="IsInLibrary">False when the file couldn't be added. It's still on the drive, and the reason is in the log.</param>
public sealed record RecordingEnd(Exception? Problem, bool IsInLibrary);

/// <summary>
/// One full-session recording at a time, from the first row in the database to
/// the finished file in the Library. Knows nothing about messages or shortcuts.
/// </summary>
/// <remarks>
/// THREADING: call it from the UI thread. Its awaits come back to the caller's
/// thread on purpose (no ConfigureAwait), so the fields need no lock.
/// </remarks>
public sealed class SessionRecorder(EngineSupervisor engine, ISessionIndex sessions, IClipIndex index, ClipLibrary library, Action<string> log)
{
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(30);

    private sealed record Recording(string SessionId, string Path, DateTime StartedUtc);

    private Recording? _active;
    // The engine confirmed this recording. Before that, "not recording" only means it hasn't started yet.
    private bool _isConfirmed;
    // A start or stop is on its way. Shortcuts, the storage guard and automatic recording can all ask at once.
    private bool _isChanging;

    public bool IsRecording => _active is not null;

    /// <summary>The session being recorded, or null.</summary>
    public string? SessionId => _active?.SessionId;

    /// <returns>False when there was nothing to do, because a recording runs or is starting or stopping.</returns>
    /// <remarks>Throws whatever kept it from starting.</remarks>
    public async Task<bool> StartAsync(string libraryRoot, string game)
    {
        if (IsRecording || _isChanging)
            return false;
        _isChanging = true;
        try
        {
            var now = DateTime.Now;
            var directory = ClipPathBuilder.BuildDirectory(Path.Combine(libraryRoot, "Sessions"), "{game}", game, now);
            Directory.CreateDirectory(directory);
            // MKV, not MP4: an MKV cut short by a crash or power loss is still
            // playable up to the last written cluster; an unfinished MP4 isn't.
            var path = ClipPathBuilder.MakeUnique(Path.Combine(directory, ClipPathBuilder.BuildFileName(game, now, ".mkv", "session")));
            var sessionId = Guid.NewGuid().ToString("N");

            // Row first, so bookmarks and the file stay associated even if we crash mid-session.
            sessions.Start(new SessionRecord(sessionId, path, ClipPathBuilder.SanitizeSegment(game), now.ToUniversalTime(), null, SessionStatus.Recording));
            try
            {
                await engine.SendAsync("startRecording", new JsonObject { ["path"] = path });
            }
            catch
            {
                sessions.Finish(sessionId, DateTime.UtcNow, SessionStatus.Interrupted);
                throw;
            }
            _isConfirmed = engine.RecordingActive;
            _active = new Recording(sessionId, path, DateTime.UtcNow);
            return true;
        }
        finally
        {
            _isChanging = false;
        }
    }

    /// <returns>Null when there was nothing to stop, or a stop is already on its way.</returns>
    public async Task<RecordingEnd?> StopAsync()
    {
        if (_active is not { } recording || _isChanging)
            return null;
        _isChanging = true;
        try
        {
            Exception? problem = null;
            try
            {
                await engine.StopRecordingAsync(StopLimit);
            }
            catch (Exception ex)
            {
                problem = ex;
            }
            _active = null;
            TryWrite(() => sessions.Finish(recording.SessionId, DateTime.UtcNow, problem is null ? SessionStatus.Completed : SessionStatus.Interrupted));
            return new RecordingEnd(problem, await AddToLibraryAsync(recording.SessionId, recording.Path, problem is null ? ClipStatus.Ready : ClipStatus.Recovered));
        }
        finally
        {
            _isChanging = false;
        }
    }

    /// <summary>
    /// Call whenever the engine's state changed. If the engine crashed or its output failed, the recording is over
    /// although nobody stopped it: this closes the session and keeps the file. Without it the app would go on showing
    /// "Recording", and bookmarks would go into a session that isn't being written.
    /// </summary>
    /// <returns>
    /// Null unless the recording just ended that way. Otherwise whether what was recorded got into the Library;
    /// <see cref="IsRecording"/> is already false while that runs.
    /// </returns>
    public Task<bool>? CheckCutOff()
    {
        if (_active is not { } recording || _isChanging)
            return null;
        if (engine.RecordingActive)
        {
            _isConfirmed = true;
            return null;
        }
        if (!_isConfirmed && engine.State == EngineState.Ready)
            return null;
        _active = null;
        TryWrite(() => sessions.Finish(recording.SessionId, DateTime.UtcNow, SessionStatus.Interrupted));
        TryWrite(() => index.LogActivity("recording", $"A session recording ended early because capture stopped: {recording.Path}"));
        return AddToLibraryAsync(recording.SessionId, recording.Path, ClipStatus.Recovered);
    }

    /// <summary>Adds a finished (or recovered) session file to the Library. False if that didn't work; the reason is in the log.</summary>
    public async Task<bool> AddToLibraryAsync(string sessionId, string path, ClipStatus status)
    {
        if (!File.Exists(path))
            return false;
        // The engine reports "stopped" when the muxer exits; give the file
        // system a moment in case the final flush is still landing.
        await Task.Delay(500);
        try
        {
            await library.AddAsync(new FinishedFile(path, ClipKind.Recording)
            {
                Status = status,
                Game = new DirectoryInfo(Path.GetDirectoryName(path)!).Name,
                CreatedUtc = File.GetCreationTimeUtc(path),
                SessionId = sessionId,
            });
            return true;
        }
        catch (Exception ex)
        {
            TryWrite(() => index.LogActivity("recording", $"A session recording couldn't be read and wasn't added to the library: {path}"));
            log(ex.ToString());
            return false;
        }
    }

    /// <returns>Where in the recording the bookmark is, in seconds. Null when nothing is being recorded.</returns>
    public double? AddBookmark()
    {
        if (_active is not { } recording)
            return null;
        var now = DateTime.UtcNow;
        var offset = BookmarkRecord.OffsetFor(recording.StartedUtc, now);
        sessions.AddBookmark(new BookmarkRecord(Guid.NewGuid().ToString("N"), recording.SessionId, offset, now, "", ""));
        return offset;
    }

    /// <summary>
    /// A database write that adding the recording shouldn't depend on. A session left open by a failure is closed at
    /// the next start.
    /// </summary>
    private void TryWrite(Action write)
    {
        try
        {
            write();
        }
        catch (DbException ex)
        {
            log(ex.ToString());
        }
    }
}
