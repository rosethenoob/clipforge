using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ClipForge.App.Services;
using ClipForge.App.Views;
using ClipForge.Core.Library;
using ClipForge.Core.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

public sealed record SessionItem(SessionRecord Session, int BookmarkCount)
{
    /// <summary>Checked once when the list is built; the list is rebuilt on every visit to the page.</summary>
    public bool IsMissing { get; } = Session.Status != SessionStatus.Recording && !File.Exists(Session.FilePath);
    public string Title => $"{Session.Game}  ·  {Formatting.When(Session.StartedUtc)}";
    public string Detail => IsMissing ? "File missing: deleted or moved outside ClipForge"
        : Session.Status switch
        {
            SessionStatus.Recording => "Recording now" + BookmarksText,
            SessionStatus.Interrupted => $"Interrupted{BookmarksText}. The file may end early.",
            _ => (Session.EndedUtc is { } end ? Formatting.Duration((end - Session.StartedUtc).TotalSeconds) : "") + BookmarksText,
        };
    private string BookmarksText => BookmarkCount switch { 0 => "", 1 => " · 1 bookmark", var n => $" · {n} bookmarks" };
    public string RemoveLabel => IsMissing ? "Remove from list" : "Delete session";
}

public sealed record LoudnessChoice(int Db, string Label);

/// <summary>A saved bookmark, or a loud-moment suggestion shaped like one (not saved until kept).</summary>
/// <param name="Moment">For a suggestion, the loud moment it came from (shown on the session's timeline).</param>
public sealed record BookmarkItem(BookmarkRecord Bookmark, bool IsSuggestion = false, string Detail = "", LoudMoment? Moment = null)
{
    public string Time => Formatting.Duration(Math.Max(1, Bookmark.OffsetSeconds));
    public string Label => string.IsNullOrWhiteSpace(Bookmark.Label) ? "Bookmark" : Bookmark.Label;

    public static BookmarkItem Suggest(SessionRecord session, LoudMoment moment) => new(
        new BookmarkRecord(
            Id: "",
            SessionId: session.Id,
            OffsetSeconds: moment.PeakSeconds,
            WallClockUtc: session.StartedUtc.AddSeconds(moment.PeakSeconds),
            Label: "Loud moment",
            Note: ""),
        IsSuggestion: true,
        Detail: string.Create(CultureInfo.CurrentCulture,
            $"{moment.LouderByDb:0} dB louder than usual, for {Lasting(moment.LengthSeconds)}"),
        Moment: moment);

    private static string Lasting(double seconds) => Math.Round(Math.Max(1, seconds)) switch
    {
        1 => "a second",
        < 60 and var n => $"{n} seconds",
        _ => Formatting.Duration(seconds),
    };
}

/// <summary>
/// Full-session recordings and their bookmarks: previewing the moment around
/// a bookmark, turning it into a clip, and deleting a session.
/// </summary>
public sealed partial class SessionsViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly ClipActions _actions;

    [ObservableProperty] private SessionItem? _selected;
    [ObservableProperty] private string _message = "";

    // The player: a bookmark's moment or the whole recording. The view plays PreviewPath.
    [ObservableProperty] private BookmarkItem? _previewBookmark;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasPreview))] private string? _previewPath;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasPreview))] private string _previewStatus = "";
    [ObservableProperty] private string _previewTitle = "";

    /// <summary>Finds or makes the file the player opens, and converts it when Windows can't play it.</summary>
    public PlaybackLoader PreviewLoader { get; }

    public bool HasPreview => PreviewPath is not null || PreviewStatus.Length > 0;
    private int _previewVersion;

    /// <summary>The bookmarks as marks on the player's time bar, while it plays the whole recording.</summary>
    public IReadOnlyList<PlayerMark> PreviewMarks => _isWholeRecording
        ? Bookmarks.Select(b => new PlayerMark(b.Bookmark.OffsetSeconds, $"{b.Time}  {b.Label}")).ToList()
        : [];
    private bool _isWholeRecording;

    // The list is being rebuilt: it lets go of its selection for a moment, which isn't the user picking something else.
    private bool _isRefreshing;
    // The session that the right side of the page is about.
    private string? _shownId;

    public ObservableCollection<SessionItem> Sessions { get; } = [];
    public ObservableCollection<BookmarkItem> Bookmarks { get; } = [];

    // Loud-moment suggestions for the selected session. Results are kept per
    // file for this run of the app, so switching sessions back and forth
    // doesn't re-read a long recording.
    public ObservableCollection<BookmarkItem> Suggestions { get; } = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanFindLoudMoments))] private bool _isListening;
    [ObservableProperty] private string _suggestionStatus = "";
    private CancellationTokenSource? _listening;
    // The raw readings, not the result, so changing the sensitivity re-ranks instantly without reading the file again.
    private readonly Dictionary<string, IReadOnlyList<LoudnessSample>> _loudnessByFile = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Sensitivity choices for Find loud moments (dB above the usual level).</summary>
    public static IReadOnlyList<LoudnessChoice> LoudnessChoices { get; } =
    [
        new(6, "A little louder than usual"),
        new(Core.Settings.GeneralSettings.DefaultLoudMomentThresholdDb, "Clearly louder (recommended)"),
        new(15, "Much louder"),
        new(20, "Only the loudest parts"),
    ];

    /// <summary>Saved in settings, so it's remembered between runs.</summary>
    public LoudnessChoice SelectedLoudness
    {
        get
        {
            var db = _services.GlobalSettings.General.LoudMomentThresholdDb;
            return LoudnessChoices.FirstOrDefault(c => c.Db == db) ?? LoudnessChoices[1];
        }
        set
        {
            if (value is null || value.Db == _services.GlobalSettings.General.LoudMomentThresholdDb)
                return;
            var settings = _services.GlobalSettings;
            _ = _services.UpdateSettingsAsync(settings with { General = settings.General with { LoudMomentThresholdDb = value.Db } });
            OnPropertyChanged();
            ShowSuggestions(Selected, value.Db);
        }
    }

    /// <summary>Not while the file is missing or still being written.</summary>
    public bool CanFindLoudMoments => !IsListening && Selected is { IsMissing: false } item && item.Session.Status != SessionStatus.Recording;

    [ObservableProperty] private bool _canRecord;

    public string RecordingHotkeyText => string.IsNullOrWhiteSpace(_services.Settings.Hotkeys.ToggleRecording)
        ? "" : $"Shortcut: {_services.Settings.Hotkeys.ToggleRecording}";

    public SessionsViewModel(AppServices services, ClipActions actions)
    {
        _services = services;
        _actions = actions;
        PreviewLoader = new PlaybackLoader(services.Playable, services.Log, Playback.FlyleafEngine.IsAvailable);
        PreviewLoader.Changed += () =>
        {
            if (PreviewLoader.Step == PlaybackStep.Idle)
                return; // whoever cleared it sets the page
            PreviewStatus = PreviewLoader.Message;
            PreviewPath = PreviewLoader.File;
        };
        Bookmarks.CollectionChanged += (_, _) => OnPropertyChanged(nameof(PreviewMarks));
        Bookmarks.CollectionChanged += (_, _) =>
        {
            UpdateTimeline();
            OnPropertyChanged(nameof(CanMakeReel));
        };
        Suggestions.CollectionChanged += (_, _) => UpdateTimeline();
        services.LibraryChanged += () => Formatting.OnUi(Refresh);
        actions.RecordingStarted += () => Formatting.OnUi(Refresh);
        actions.RecordingEnded += id => Formatting.OnUi(() => ShowFinished(id));
        actions.BookmarkAdded += () => Formatting.OnUi(Refresh);
        services.Engine.StateChanged += () => Formatting.OnUi(() =>
            CanRecord = services.Engine.State == Core.Engine.EngineState.Ready && !actions.IsRecording);
        services.SettingsChanged += () =>
        {
            OnPropertyChanged(nameof(RecordingHotkeyText));
            OnPropertyChanged(nameof(MakeClipHint));
            OnPropertyChanged(nameof(ReelHint));
        };
        CanRecord = services.Engine.State == Core.Engine.EngineState.Ready;
        Refresh();
    }

    [RelayCommand]
    private async Task StartRecording()
    {
        if (!_actions.IsRecording)
            await _actions.ToggleRecordingAsync();
        CanRecord = !_actions.IsRecording;
    }

    [RelayCommand]
    public void Refresh()
    {
        var selectedId = Selected?.Session.Id;
        var counts = _services.Sessions.BookmarkCounts();
        _isRefreshing = true;
        try
        {
            Sessions.Clear();
            foreach (var session in _services.Sessions.List())
                Sessions.Add(new SessionItem(session, counts.GetValueOrDefault(session.Id)));
            Selected = Sessions.FirstOrDefault(s => s.Session.Id == selectedId) ?? Sessions.FirstOrDefault();
        }
        finally
        {
            _isRefreshing = false;
        }
        ShowSelected();
    }

    /// <summary>A recording just ended: shows it, unless that would take away what's being watched or listened to.</summary>
    private void ShowFinished(string sessionId)
    {
        Refresh();
        if (!HasPreview && !IsListening && Sessions.FirstOrDefault(s => s.Session.Id == sessionId) is { } finished)
            Selected = finished;
    }

    partial void OnSelectedChanged(SessionItem? value)
    {
        if (!_isRefreshing)
            ShowSelected();
    }

    private void ShowSelected()
    {
        var value = Selected;
        Bookmarks.Clear();
        OnPropertyChanged(nameof(CanFindLoudMoments));
        OnPropertyChanged(nameof(CanMakeReel));
        // Refresh rebuilds the items, so the "same" session arrives as a new object; only a
        // different session resets the preview and the last message ("Clip saved…").
        var otherSession = _shownId != value?.Session.Id;
        _shownId = value?.Session.Id;
        if (otherSession)
        {
            StopPreview();
            Message = "";
        }
        FindSessionClips(value);
        if (value is not null)
        {
            foreach (var bookmark in _services.Sessions.Bookmarks(value.Session.Id))
                Bookmarks.Add(new BookmarkItem(bookmark));
        }
        if (otherSession)
            ShowSuggestions(value); // after the bookmarks: suggestions already kept as one are left out
    }

    /// <summary>
    /// Listens to the selected recording for moments much louder than the
    /// rest (see <see cref="LoudMoments"/> for the exact rule) and lists them
    /// with Preview / Make a clip / Keep as bookmark. Runs ffmpeg locally;
    /// nothing leaves the PC and nothing is saved until the user picks one.
    /// </summary>
    [RelayCommand]
    private async Task FindLoudMoments()
    {
        if (!CanFindLoudMoments || Selected is not { } item || _services.Media is null)
            return;
        var session = item.Session;
        CancelListening();
        var listening = _listening = new CancellationTokenSource();
        IsListening = true;
        Suggestions.Clear();
        SuggestionStatus = "Listening to the recording…";
        try
        {
            var info = await _services.Media.ProbeAsync(session.FilePath, listening.Token);
            var progress = new Progress<double>(fraction =>
            {
                if (_listening == listening)
                    SuggestionStatus = $"Listening to the recording… {fraction:0%}";
            });
            var samples = await _services.Media.MeasureLoudnessAsync(session.FilePath, info.DurationSeconds, progress, listening.Token);
            _loudnessByFile[session.FilePath] = samples;
            if (Selected?.Session.Id == session.Id)
                ShowSuggestions(Selected);
        }
        catch (OperationCanceledException)
        {
            // Another session was picked, the page was left, or Stop was pressed.
        }
        catch (Exception ex) when (ex is MediaToolException or IOException)
        {
            if (_listening == listening)
                SuggestionStatus = ex is MediaToolException media ? media.Message : "Couldn't read the recording.";
        }
        finally
        {
            if (_listening == listening)
            {
                _listening = null;
                IsListening = false;
            }
            listening.Dispose();
        }
    }

    [RelayCommand]
    private void StopListening()
    {
        CancelListening();
        SuggestionStatus = "";
    }

    private void CancelListening()
    {
        _listening?.Cancel();
        _listening = null;
        IsListening = false;
    }

    /// <summary>Shows the remembered results for this session, or nothing if it hasn't been listened to yet.</summary>
    private void ShowSuggestions(SessionItem? item, int? thresholdDb = null)
    {
        CancelListening();
        Suggestions.Clear();
        SuggestionStatus = "";
        if (item is null || !_loudnessByFile.TryGetValue(item.Session.FilePath, out var samples))
            return;
        // Cheap (a few ms even for an hour: 10 readings a second), so it runs here rather than on the pool.
        var result = LoudMoments.Find(samples, new LoudMoments.Options(
            ThresholdDb: thresholdDb ?? _services.GlobalSettings.General.LoudMomentThresholdDb));
        var moments = result.Moments;
        // A suggestion kept with Keep as bookmark is listed under Bookmarks instead.
        foreach (var moment in moments.Where(m => !Bookmarks.Any(b => Math.Abs(b.Bookmark.OffsetSeconds - m.PeakSeconds) < 1)))
            Suggestions.Add(BookmarkItem.Suggest(item.Session, moment));
        SuggestionStatus = (moments.Count, Suggestions.Count) switch
        {
            _ when result.TypicalLufs is null => "This recording is too short or too quiet to judge. Try a longer session with sound.",
            (0, _) => "Nothing stood out. The sound stays at a fairly even level all the way through.",
            (_, 0) => "You've kept every loud moment as a bookmark.",
            (_, 1) => "1 moment stood out.",
            (_, var n) => $"{n} moments stood out.",
        };
    }

    /// <summary>Saves a suggestion as an ordinary bookmark, so it stays with the session.</summary>
    [RelayCommand]
    private void KeepAsBookmark(BookmarkItem? suggestion)
    {
        if (suggestion is not { IsSuggestion: true } || Selected is not { } item)
            return;
        var bookmark = suggestion.Bookmark with { Id = Guid.NewGuid().ToString("N") };
        _services.Sessions.AddBookmark(bookmark);
        Suggestions.Remove(suggestion);
        Refresh();
        Message = $"Bookmark added at {Formatting.Duration(Math.Max(1, bookmark.OffsetSeconds))}.";
        if (PreviewBookmark == suggestion)
            PreviewBookmark = Bookmarks.FirstOrDefault(b => b.Bookmark.Id == bookmark.Id);
    }

    /// <summary>Stops and forgets the preview (also called when the page is left, so coming back is quiet).</summary>
    public void StopPreview()
    {
        if (IsListening)
            StopListening(); // leaving the page shouldn't keep ffmpeg reading a long recording
        NewPreview(); // a preview still being prepared is dropped when it finishes
        PlaysWholeRecording(false);
        PreviewBookmark = null;
        PreviewPath = null;
        PreviewStatus = "";
        PreviewTitle = "";
    }

    /// <summary>Something else is about to be played: stops getting the last one ready.</summary>
    private int NewPreview()
    {
        PreviewLoader.Clear();
        return ++_previewVersion;
    }

    private void PlaysWholeRecording(bool whole)
    {
        _isWholeRecording = whole;
        OnPropertyChanged(nameof(PreviewMarks));
    }

    /// <summary>What Make a clip saves, with the lengths from Settings, for its tooltip.</summary>
    public string MakeClipHint
    {
        get
        {
            var (before, after) = (_services.Settings.Sessions.BookmarkBeforeSeconds, _services.Settings.Sessions.BookmarkAfterSeconds);
            return after == 0
                ? $"Saves the {before} seconds before this moment as a new clip. Change it under Session recording in Settings."
                : $"Saves {before} seconds before and {after} seconds after this moment as a new clip. Change it under Session recording in Settings.";
        }
    }

    /// <summary>The part of a recording a bookmark stands for, cut short at the recording's ends.</summary>
    private async Task<(double Start, double End)> ClipWindowAsync(MediaTools media, BookmarkItem bookmark, string recording) =>
        ClipWindow(bookmark, await media.ProbeAsync(recording));

    private (double Start, double End) ClipWindow(BookmarkItem bookmark, MediaInfo info)
    {
        var lengths = _services.Settings.Sessions;
        return bookmark.Bookmark.ClipWindow(lengths.BookmarkBeforeSeconds, lengths.BookmarkAfterSeconds, info.DurationSeconds);
    }

    private const string CouldntPreview = "Couldn't preview this moment. Use Show in folder to play the recording in another app.";
    private const string CouldntOpen = "Couldn't open the recording here. Use Show in folder to play it in another app.";

    /// <summary>
    /// Plays the same stretch Make a clip would save (see
    /// <see cref="ClipWindowAsync"/>) from a short stream-copied excerpt. Playing the
    /// session file directly isn't reliable: Windows' player is silent on
    /// recordings with several audio tracks and slow to seek in long MKVs.
    /// </summary>
    [RelayCommand]
    private async Task Preview(BookmarkItem? bookmark)
    {
        if (bookmark is null || Selected is not { IsMissing: false } item || _services.Media is null)
            return;
        var version = NewPreview();
        PlaysWholeRecording(false);
        PreviewBookmark = bookmark;
        PreviewPath = null;
        PreviewStatus = "Getting the preview ready…";
        PreviewTitle = $"{bookmark.Time}  {bookmark.Label}  ·  This is the part Make a clip saves.";
        try
        {
            var info = await _services.Media.ProbeAsync(item.Session.FilePath);
            if (version != _previewVersion)
                return;
            var (start, end) = ClipWindow(bookmark, info);
            await PreviewLoader.LoadAsync(new PlaybackRequest(item.Session.FilePath, info.VideoCodec, info.AudioStreamCount, info.DurationSeconds)
            {
                Start = start,
                Length = Math.Max(1, end - start),
                PreparingText = "Getting the preview ready…",
                FailedText = CouldntPreview,
            });
        }
        catch (Exception ex) when (ex is MediaToolException or InvalidOperationException or IOException)
        {
            if (version == _previewVersion)
                PreviewStatus = CouldntPreview;
        }
    }

    /// <summary>
    /// Plays the whole session. Recordings with one sound track play straight
    /// from the file. With several tracks Windows' player would be silent, so
    /// it plays a copy with the video and the mix only (stream copy, cached
    /// like Library's copies); for a long session that takes a little while
    /// and briefly needs about as much disk space as the recording.
    /// </summary>
    [RelayCommand]
    private async Task WatchRecording()
    {
        if (Selected is not { IsMissing: false } item || _services.Media is null)
            return;
        var version = NewPreview();
        PlaysWholeRecording(true);
        PreviewBookmark = null;
        PreviewPath = null;
        PreviewTitle = "The whole recording";
        PreviewStatus = "Getting the recording ready…";
        try
        {
            var info = await _services.Media.ProbeAsync(item.Session.FilePath);
            if (version != _previewVersion)
                return;
            await PreviewLoader.LoadAsync(new PlaybackRequest(item.Session.FilePath, info.VideoCodec, info.AudioStreamCount, info.DurationSeconds)
            {
                PreparingText = PlayableMedia.NeedsCopy(info.AudioStreamCount) ? "Getting the recording ready. Long sessions take a little while…" : "Getting the recording ready…",
                FailedText = CouldntOpen,
            });
        }
        catch (Exception ex) when (ex is MediaToolException or InvalidOperationException or IOException)
        {
            if (version == _previewVersion)
                PreviewStatus = CouldntOpen;
        }
    }

    /// <summary>
    /// Deletes the selected session: the recording goes to the Recycle Bin
    /// (recoverable), and the session, its bookmarks and its Library entry
    /// are removed. Clips already cut from its bookmarks are separate files
    /// and stay. A session whose file is already gone is just removed.
    /// </summary>
    [RelayCommand]
    private async Task DeleteSession()
    {
        if (Selected is not { } item)
            return;
        var session = item.Session;
        if (session.Status == SessionStatus.Recording && _actions.IsRecording)
        {
            Message = "This session is still recording. Stop the recording first.";
            return;
        }
        var libraryEntry = _services.Clips.GetByPath(session.FilePath);
        if (libraryEntry is { IsProtected: true })
        {
            Message = "This recording is protected in the Library. Unprotect it there first.";
            return;
        }
        var bookmarks = Bookmarks.Count switch { 0 => "", 1 => " and its bookmark", var n => $" and its {n} bookmarks" };
        var title = item.IsMissing ? $"Remove this session{bookmarks} from the list?" : $"Delete this session{bookmarks}?";
        var details = item.IsMissing
            ? "Its recording was already deleted or moved."
            : "The recording goes to the Recycle Bin. Clips you made from it stay in your library." + EditUse.Warning(_services.Library, [session.FilePath]);
        if (!Dialogs.Confirm(title, details, item.RemoveLabel, destructive: true))
            return;

        StopPreview(); // the player may hold the excerpt; the session file itself is never opened by it
        try
        {
            await Task.Run(() => _services.Library.Delete(session));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // OperationCanceledException: the user cancelled Windows' own delete dialog. Nothing was removed from the list.
            Message = ex is OperationCanceledException ? "" : "Couldn't delete the recording: " + ex.Message;
            return;
        }
        Selected = null;
        _services.NotifyLibraryChanged(); // refreshes this list and Library
    }

    /// <summary>Asks the main window to show this recording's Library entry, where its transcript lives.</summary>
    public event Action<string>? ShowInLibraryRequested;

    [RelayCommand]
    private void ShowTranscript()
    {
        if (Selected is not { IsMissing: false } item)
            return;
        if (_services.Clips.GetByPath(item.Session.FilePath) is null)
        {
            Message = "This recording isn't in the Library yet, so it can't be transcribed. Press Rescan folders in the Library first.";
            return;
        }
        ShowInLibraryRequested?.Invoke(item.Session.FilePath);
    }

    [RelayCommand]
    private void Reveal() =>
        ClipActions.RevealInExplorer(Selected?.Session.FilePath ?? "");

    /// <summary>
    /// Cuts 20 s before to 10 s after the bookmark out of the session file,
    /// losslessly, into the clips library. The session file is untouched.
    /// </summary>
    [RelayCommand]
    private async Task MakeClip(BookmarkItem? bookmark)
    {
        if (bookmark is null || Selected is null || _services.Media is null || _services.Pipeline is null)
            return;
        var session = Selected.Session;
        if (Selected.IsMissing || !File.Exists(session.FilePath))
        {
            Message = "The recording file is missing, so a clip can't be made from it.";
            return;
        }
        try
        {
            var (start, end) = await ClipWindowAsync(_services.Media, bookmark, session.FilePath);
            var savedAt = bookmark.Bookmark.WallClockUtc.ToLocalTime();
            var directory = ClipPathBuilder.BuildDirectory(_services.LibraryRoot, _services.Settings.Storage.FolderPattern, session.Game, savedAt);
            var destination = ClipPathBuilder.MakeUnique(Path.Combine(directory, ClipPathBuilder.BuildFileName(session.Game, savedAt, ".mp4", bookmark.IsSuggestion ? "highlight" : "bookmark", _services.Settings.Storage.BookmarkNamePattern, end - start)));
            var clipInfo = await _services.Media.CutLosslessAsync(session.FilePath, destination, start, end - start);
            await _services.Library.AddAsync(new FinishedFile(destination, ClipKind.Clip) { Info = clipInfo, Game = session.Game, SessionId = session.Id });
            _services.NotifyLibraryChanged();
            Message = $"Clip saved ({Formatting.Duration(clipInfo.DurationSeconds)}). It's in your Library.";
        }
        catch (MediaToolException ex)
        {
            Message = "Couldn't make the clip: " + ex.Message;
        }
    }
}
