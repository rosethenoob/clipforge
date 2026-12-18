using System.Linq;
using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using ClipForge.Core.Engine;
using ClipForge.Core.Library;
using ClipForge.Core.Media;
using ClipForge.Core.Replay;
using ClipForge.Core.Settings;

namespace ClipForge.App.Services;

/// <summary>A user-visible result of an action: shown as an overlay toast and in the main window.</summary>
public sealed record ActionFeedback(string Message, ToastKind Kind);

/// <summary>
/// The things a user can DO (save, extend, screenshot, record, bookmark).
/// Hotkeys, the tray menu and on-screen buttons all call these, so behaviour
/// and wording are identical no matter how an action was triggered.
/// </summary>
/// <remarks>
/// Every method catches every failure and reports it through
/// <see cref="Feedback"/> instead of throwing: a failed save must never crash
/// the app mid-game, and the user must always hear about it. Callers don't
/// wait for these, so anything let through would vanish. See ErrorText.
/// </remarks>
public sealed class ClipActions(AppServices services)
{
    private string? _lastHookedExecutable;

    /// <summary>Raised (any thread) after each action, success or failure.</summary>
    public event Action<ActionFeedback>? Feedback;

    /// <summary>Raised (any thread) when a save starts/ends, for "Saving…" indicators.</summary>
    public event Action<bool>? SavingChanged;

    public bool IsRecording => services.Recorder.IsRecording;

    /// <summary>Raised on the UI thread when a session recording ended because the capture engine stopped.</summary>
    public event Action? RecordingInterrupted;

    /// <summary>Raised (any thread) when a session recording started.</summary>
    public event Action? RecordingStarted;

    /// <summary>Raised (any thread) with the session's id when its recording is over and the file is as finished as it gets.</summary>
    public event Action<string>? RecordingEnded;

    /// <summary>Raised (any thread) when the running recording got a bookmark.</summary>
    public event Action? BookmarkAdded;

    // Saves in flight; ProfileSwitcher holds back a capture restart while > 0.
    private int _savesInFlight;
    public bool IsSaving => Volatile.Read(ref _savesInFlight) > 0;

    /// <summary>The capture hook tells us exactly which game it attached to; prefer that for naming.</summary>
    public void OnCaptureHook(JsonObject payload)
    {
        var hooked = payload["hooked"]?.GetValue<bool>() ?? false;
        _lastHookedExecutable = hooked ? payload["executable"]?.GetValue<string>() : null;
    }

    public string CurrentGameName()
    {
        if (services.Settings.Capture.Source == CaptureSource.Game && !string.IsNullOrEmpty(_lastHookedExecutable))
            return GameDetector.NameFromExecutable(_lastHookedExecutable);
        return GameDetector.DetectForeground()?.Name ?? ClipPathBuilder.UnknownGame;
    }

    /// <summary>Saves the length of the second save shortcut.</summary>
    public Task SaveSecondClipAsync() => SaveClipAsync(services.Settings.Replay.SecondClipSeconds);

    public Task SaveClipAsync() => SaveClipAsync(services.Settings.Replay.ClipSeconds);

    private async Task SaveClipAsync(int clipSeconds)
    {
        if (services.Replay is null)
        {
            Report("Clips can't be saved because ffmpeg is missing from the ClipForge folder.", ToastKind.Error);
            return;
        }
        var game = CurrentGameName(); // capture now: the foreground app may change while saving
        var savedAt = DateTime.Now;
        var settings = services.Settings;
        var titles = services.Engine.TrackTitles; // now too: the game may be gone by the time the file is written
        Interlocked.Increment(ref _savesInFlight);
        SavingChanged?.Invoke(true);
        try
        {
            var outcome = await services.Replay.SaveAsync(clipSeconds, dump => new SaveRequest(
                dump, clipSeconds, game, savedAt, services.LibraryRoot, settings.Storage.FolderPattern,
                TrackTitles: titles, NamePattern: settings.Storage.ClipNamePattern));
            services.NotifyLibraryChanged();
            var seconds = (int)Math.Round(outcome.Clip.DurationSeconds);
            var message = outcome.IsShorterThanRequested
                ? $"Saved {seconds}s. That's all the replay had so far."
                : $"Clip saved ({seconds}s)";
            // Saving can't fix a silent device, but telling the user now
            // beats them finding a mute clip after the session.
            if (services.Silence.GameSilent)
                message += ". It has no game sound, so check Settings > Audio.";
            Report(message, services.Silence.GameSilent ? ToastKind.Warning : ToastKind.Success);
            PlaySound(SoundEvent.ClipSaved);
        }
        catch (Exception ex)
        {
            Report(SaveFailureMessage(ex), ToastKind.Error);
            PlaySound(SoundEvent.SaveFailed);
        }
        finally
        {
            Interlocked.Decrement(ref _savesInFlight);
            SavingChanged?.Invoke(false);
        }
    }

    public async Task ExtendLastClipAsync()
    {
        if (services.Replay is null)
            return;
        // From the clip itself: the two save shortcuts make clips of different lengths.
        var extra = ReplayMath.ExtensionSeconds(services.Replay.LastSaved?.DurationSeconds ?? 0, services.Settings.Replay.ExtensionWindowSeconds);
        try
        {
            var outcome = await services.Replay.ExtendLastAsync(extra);
            services.NotifyLibraryChanged();
            var seconds = (int)Math.Round(outcome.Clip.DurationSeconds);
            Report(outcome.IsShorterThanRequested
                    ? $"Extended to {seconds}s, which is everything that was still buffered. The original clip is unchanged."
                    : $"Extended copy saved ({seconds}s). The original clip is unchanged.",
                ToastKind.Success);
            PlaySound(SoundEvent.ClipSaved);
        }
        catch (ExtensionUnavailableException ex)
        {
            Report(services.Replay.LastSaved is null ? "Save a clip first, then you can extend it." : ex.Message, ToastKind.Warning);
            PlaySound(SoundEvent.SaveFailed);
        }
        catch (Exception ex)
        {
            Report(SaveFailureMessage(ex), ToastKind.Error);
            PlaySound(SoundEvent.SaveFailed);
        }
    }

    /// <summary>
    /// The newest clip on the clipboard, with one mixed sound track, as the Library's Copy file does. For pasting into
    /// a chat right after saving, without opening ClipForge.
    /// </summary>
    public async Task ShareLastClipAsync()
    {
        var newest = services.Clips.All()
            .Where(c => c.Kind == ClipKind.Clip && c.Status == ClipStatus.Ready && File.Exists(c.FilePath))
            .MaxBy(c => c.CreatedUtc);
        if (newest is null)
        {
            Report("There's no clip to copy yet. Save one first.", ToastKind.Warning);
            return;
        }
        try
        {
            var file = await services.ShareCopies.GetAsync(newest.FilePath, newest.AudioTracks);
            // Back on the UI thread here, which the clipboard needs.
            if (ClipboardFiles.Copy([file]) > 0)
                Report("Last clip copied. Paste it wherever you want to share it.", ToastKind.Success);
            else
                Report("Couldn't copy the clip. Another app is using the clipboard, so try again in a moment.", ToastKind.Warning);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Report("Couldn't get the clip ready to share. " + services.Describe(ex), ToastKind.Error);
        }
    }

    public async Task ToggleReplayAsync()
    {
        var turnOn = !services.Engine.ReplayActive;
        try
        {
            await services.Engine.SetReplayAsync(turnOn);
            Report(turnOn ? "Instant replay is on" : "Instant replay is off", ToastKind.Info);
        }
        catch (Exception ex)
        {
            Report($"Couldn't turn {(turnOn ? "on" : "off")} instant replay. {services.Describe(ex)}", ToastKind.Error);
        }
    }

    public async Task TakeScreenshotAsync()
    {
        var settings = services.Settings;
        var game = CurrentGameName();
        var now = DateTime.Now;
        var extension = settings.Screenshots.Format == ScreenshotFormat.Jpg ? ".jpg" : ".png";
        try
        {
            var directory = ClipPathBuilder.BuildDirectory(Path.Combine(services.LibraryRoot, "Screenshots"), "{game}", game, now);
            Directory.CreateDirectory(directory);
            var path = ClipPathBuilder.MakeUnique(Path.Combine(directory, ClipPathBuilder.BuildFileName(game, now, extension, pattern: settings.Storage.ScreenshotNamePattern)));
            await services.Engine.SendAsync("screenshot", new JsonObject
            {
                ["path"] = path,
                ["format"] = extension.TrimStart('.'),
                ["quality"] = settings.Screenshots.JpegQuality,
            });

            var image = LoadImage(path);
            await services.Library.AddAsync(new FinishedFile(path, ClipKind.Screenshot)
            {
                Game = ClipPathBuilder.SanitizeSegment(game),
                CreatedUtc = now.ToUniversalTime(),
                Width = image?.PixelWidth ?? 0,
                Height = image?.PixelHeight ?? 0,
            });
            services.NotifyLibraryChanged();

            if (settings.Screenshots.CopyToClipboard && image is not null)
                await Application.Current.Dispatcher.InvokeAsync(() => TrySetClipboard(image));
            Report(settings.Screenshots.CopyToClipboard ? "Screenshot saved and copied" : "Screenshot saved", ToastKind.Success);
            PlaySound(SoundEvent.ClipSaved);
        }
        catch (Exception ex)
        {
            Report($"Screenshot failed. {services.Describe(ex)}", ToastKind.Error);
            PlaySound(SoundEvent.SaveFailed);
        }
    }

    public async Task ToggleRecordingAsync()
    {
        if (IsRecording)
            await StopRecordingAsync();
        else
            await StartRecordingAsync();
    }

    /// <param name="startedMessage">Replaces the usual message when the recording starts.</param>
    public async Task StartRecordingAsync(string startedMessage = "Session recording started. Press the bookmark shortcut to mark moments.")
    {
        try
        {
            if (!await services.Recorder.StartAsync(services.LibraryRoot, CurrentGameName()))
                return;
            RecordingStarted?.Invoke();
            Report(startedMessage, ToastKind.Info);
        }
        catch (Exception ex)
        {
            Report($"Couldn't start recording. {services.Describe(ex)}", ToastKind.Error);
        }
    }

    private const string RescanHint = "To try again, rescan your folders in the Library.";

    public async Task StopRecordingAsync()
    {
        var sessionId = services.Recorder.SessionId;
        if (await services.Recorder.StopAsync() is not { } end)
            return;
        if (end.IsInLibrary)
            services.NotifyLibraryChanged();
        RecordingEnded?.Invoke(sessionId!);
        var problem = end.Problem is null ? null : services.Describe(end.Problem);
        var (message, kind) = (problem, end.IsInLibrary) switch
        {
            (null, true) => ("Recording saved", ToastKind.Success),
            (null, false) => ("The recording ended, but it couldn't be added to your Library. " + RescanHint, ToastKind.Warning),
            (_, true) => ("The recording ended with a problem. What was recorded is in your Library. " + problem, ToastKind.Warning),
            (_, false) => ($"The recording ended with a problem and couldn't be added to your Library. {problem} {RescanHint}", ToastKind.Error),
        };
        Report(message, kind);
    }

    /// <summary>Call on the UI thread whenever the engine's state changed. See <see cref="SessionRecorder.CheckCutOff"/>.</summary>
    public void CheckRecording()
    {
        var sessionId = services.Recorder.SessionId;
        if (services.Recorder.CheckCutOff() is not { } adding)
            return;
        RecordingInterrupted?.Invoke();
        _ = ReportCutOffAsync(sessionId!, adding);
    }

    private async Task ReportCutOffAsync(string sessionId, Task<bool> adding)
    {
        var isInLibrary = await adding;
        if (isInLibrary)
            services.NotifyLibraryChanged();
        RecordingEnded?.Invoke(sessionId);
        if (isInLibrary)
        {
            Report("The session recording was cut off because capture stopped. What was recorded is in your Library.", ToastKind.Warning);
        }
        else
        {
            Report("The session recording was cut off because capture stopped, and it couldn't be added to your Library. " + RescanHint, ToastKind.Error);
        }
    }

    public void AddBookmark()
    {
        try
        {
            if (services.Recorder.AddBookmark() is not { } offset)
            {
                Report("Bookmarks work while a session is recording.", ToastKind.Warning);
                return;
            }
            BookmarkAdded?.Invoke();
            Report($"Bookmarked at {TimeSpan.FromSeconds(offset):h\\:mm\\:ss}", ToastKind.Info);
        }
        catch (Exception ex)
        {
            Report($"Bookmark not saved. {services.Describe(ex)}", ToastKind.Error);
        }
    }

    /// <summary>The graphics driver reset and capture is starting again by itself.</summary>
    public void ReportGpuReset()
    {
        Report("Your graphics driver reset, so capture is restarting. Footage from before the reset is gone.", ToastKind.Warning);
        PlaySound(SoundEvent.SaveFailed);
    }

    /// <summary>
    /// Replay ended without anyone asking. The user has to hear it either way: the footage it held is gone, and if it
    /// stays off, nothing more can be saved.
    /// </summary>
    public async Task ReportReplayInterruptedAsync(bool isRunningAgain)
    {
        if (!isRunningAgain)
        {
            Report("Instant replay keeps stopping, so it's off now. Check Diagnostics for the reason, then turn it on again.", ToastKind.Error);
            PlaySound(SoundEvent.SaveFailed);
            return;
        }
        // Often it's a save that failed and took replay down with it. That message is on screen now and says more, so let it be read.
        await Task.Delay(TimeSpan.FromSeconds(services.Settings.Overlay.ToastSeconds));
        Report("Instant replay stopped and is running again. What it held before that is gone.", ToastKind.Warning);
    }

    /// <summary>On exit: waits for clips that are still being saved. A longer one is finished at the next start.</summary>
    public async Task FinishSavesAsync()
    {
        if (services.Replay is not { Pending: > 0 } replay)
            return;
        Report("Finishing your clip before ClipForge closes…", ToastKind.Info);
        if (!await replay.FinishAsync(TimeSpan.FromSeconds(30)))
            services.Log("Closed while a clip was still being saved.");
    }

    /// <summary>Stops a running session cleanly on app exit.</summary>
    public async Task StopRecordingIfActiveAsync()
    {
        if (IsRecording)
            await StopRecordingAsync();
    }

    public void Report(string message, ToastKind kind) => Feedback?.Invoke(new ActionFeedback(message, kind));

    /// <summary>Mutes or unmutes the mic right away (hotkey, Home button). Doesn't change saved settings.</summary>
    public async Task ToggleMicAsync()
    {
        if (!services.Settings.Audio.Microphone.Enabled)
        {
            Report("Your microphone isn't being recorded. Turn it on in Settings > Audio.", ToastKind.Warning);
            return;
        }
        var mute = !services.Engine.MicMuted;
        try
        {
            await services.Engine.SetMicMutedAsync(mute);
            Report(mute ? "Mic muted" : "Mic on", ToastKind.Info);
            PlaySound(mute ? SoundEvent.MicMuted : SoundEvent.MicUnmuted);
        }
        catch (Exception ex)
        {
            Report($"Couldn't change the mic. {services.Describe(ex)}", ToastKind.Error);
        }
    }

    // Sounds go through WPF's MediaPlayer for custom files, which must be
    // used from the UI thread; actions can finish on the thread pool.
    private void PlaySound(SoundEvent soundEvent) =>
        ViewModels.Formatting.OnUi(() => services.Sounds.Play(soundEvent, services.Settings.General));

    /// <summary>
    /// A full drive is checked for whatever the error was: the engine and ffmpeg only say they couldn't write. Footage
    /// passes through the replay cache first, which can be on another drive than the clips.
    /// </summary>
    private string SaveFailureMessage(Exception ex)
    {
        const long almostFull = 512L * 1024 * 1024;
        if (StorageGuard.FreeBytes(services.LibraryRoot) < almostFull || StorageGuard.FreeBytes(services.Paths.ReplayCacheDirectory) < almostFull)
            return "Clip not saved: the drive is full. Free up some space and try again.";
        return $"Clip not saved. {services.Describe(ex)}";
    }

    private static BitmapSource? LoadImage(string path)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad; // don't keep the file locked
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException)
        {
            return null;
        }
    }

    private static void TrySetClipboard(BitmapSource image)
    {
        try
        {
            Clipboard.SetImage(image);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // Another app holds the clipboard open; the file is saved anyway.
        }
    }

    /// <summary>Opens Explorer with the file selected.</summary>
    public static void RevealInExplorer(string path) => ShellOpen.Reveal(path);
}
