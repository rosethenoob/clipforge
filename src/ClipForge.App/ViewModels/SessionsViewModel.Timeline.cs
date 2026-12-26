using System;
using System.Collections.Generic;
using System.Linq;
using ClipForge.App.Services;
using ClipForge.Core.Library;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

// The session summary: what was saved, marked and loud, on one line above the bookmarks.
public sealed partial class SessionsViewModel
{
    [ObservableProperty] private IReadOnlyList<TimelineEntry> _timeline = [];
    [ObservableProperty] private double _timelineLength;
    [ObservableProperty] private string _timelineSummary = "";

    public bool HasTimeline => TimelineLength > 0;

    // Looked up once per selected session: going through the whole Library on every bookmark change would add up.
    private IReadOnlyList<ClipRecord> _sessionClips = [];

    partial void OnTimelineLengthChanged(double value) => OnPropertyChanged(nameof(HasTimeline));

    private void FindSessionClips(SessionItem? item)
    {
        _sessionClips = [];
        TimelineLength = 0;
        if (item is null)
            return;
        var session = item.Session;
        var all = _services.Clips.All();
        // The recording's own entry knows its true length; the start and end times are the fallback.
        var recorded = all.FirstOrDefault(c => string.Equals(c.FilePath, session.FilePath, StringComparison.OrdinalIgnoreCase))?.DurationSeconds ?? 0;
        TimelineLength = recorded > 0 ? recorded
            : ((session.EndedUtc ?? (session.Status == SessionStatus.Recording ? DateTime.UtcNow : session.StartedUtc)) - session.StartedUtc).TotalSeconds;
        var end = session.StartedUtc.AddSeconds(TimelineLength + 1);
        _sessionClips = all.Where(c => c.CreatedUtc >= session.StartedUtc && c.CreatedUtc <= end).ToList();
    }

    private void UpdateTimeline()
    {
        if (Selected is not { } item || TimelineLength <= 0)
        {
            Timeline = [];
            TimelineSummary = "";
            return;
        }
        Timeline = SessionTimeline.Build(item.Session, TimelineLength,
            Bookmarks.Select(b => b.Bookmark), _sessionClips,
            Suggestions.Select(s => s.Moment).OfType<Core.Media.LoudMoment>());
        var summary = SessionTimeline.Summary(Timeline);
        TimelineSummary = summary.Length == 0
            ? "Nothing saved or marked in this session yet."
            : $"In this session: {summary}.";
    }

    /// <summary>A mark on the timeline was clicked: watch that moment, or play the clip that was saved there.</summary>
    [RelayCommand]
    private void OpenTimelineEntry(TimelineEntry? entry)
    {
        switch (entry?.Kind)
        {
            case TimelineKind.Bookmark when Bookmarks.FirstOrDefault(b => b.Bookmark.Id == entry.Id) is { } bookmark:
                PreviewCommand.Execute(bookmark);
                break;
            case TimelineKind.LoudMoment when Suggestions.FirstOrDefault(s => s.Moment is { } m && entry.Start <= m.PeakSeconds && m.PeakSeconds <= entry.End) is { } suggestion:
                PreviewCommand.Execute(suggestion);
                break;
            case TimelineKind.Clip when _sessionClips.FirstOrDefault(c => c.Id == entry.Id) is { } clip:
                NewPreview();
                PlaysWholeRecording(false);
                PreviewBookmark = null;
                PreviewPath = null;
                PreviewStatus = System.IO.File.Exists(clip.FilePath) ? "" : "This clip was deleted or moved.";
                if (PreviewStatus.Length == 0) // one track: the file itself, unless Windows can't play it
                    _ = PreviewLoader.LoadAsync(new PlaybackRequest(clip.FilePath, clip.VideoCodec, AudioTracks: 1, clip.DurationSeconds));
                PreviewTitle = $"{Formatting.Duration(Math.Max(1, entry.Start))}  {clip.Title}  ·  Saved during this session";
                break;
            case TimelineKind.Screenshot when _sessionClips.FirstOrDefault(c => c.Id == entry.Id) is { } shot:
                ShowInLibraryRequested?.Invoke(shot.FilePath);
                break;
        }
    }
}
