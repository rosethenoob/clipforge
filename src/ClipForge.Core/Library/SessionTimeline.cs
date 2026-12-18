using ClipForge.Core.Media;

namespace ClipForge.Core.Library;

public enum TimelineKind { Clip, Screenshot, Bookmark, LoudMoment }

/// <summary>
/// One thing on a session's timeline, in seconds from the start of its recording. A point (a bookmark, a screenshot)
/// has End equal to Start. <paramref name="Id"/> is the clip's or bookmark's id; "" for a loud moment, which isn't saved.
/// </summary>
public sealed record TimelineEntry(TimelineKind Kind, double Start, double End, string Label, string Id = "");

/// <summary>
/// Everything that happened in one session, on one line: replays and screenshots saved while it recorded, the
/// bookmarks, and the loud moments once they've been looked for.
/// </summary>
public static class SessionTimeline
{
    /// <param name="lengthSeconds">How long the recording is (or has been, while it still records).</param>
    /// <param name="library">The whole Library; this picks out what was saved while the session recorded.</param>
    public static IReadOnlyList<TimelineEntry> Build(
        SessionRecord session,
        double lengthSeconds,
        IEnumerable<BookmarkRecord> bookmarks,
        IEnumerable<ClipRecord> library,
        IEnumerable<LoudMoment> loudMoments)
    {
        var entries = new List<TimelineEntry>();
        double Fit(double seconds) => Math.Clamp(seconds, 0, Math.Max(0, lengthSeconds));

        foreach (var clip in library)
        {
            if (clip.Kind is not (ClipKind.Clip or ClipKind.Screenshot) || clip.Status is not (ClipStatus.Ready or ClipStatus.Recovered))
                continue;
            // Clips cut from this session's bookmarks are made afterwards, and their bookmark is on the line already.
            if (clip.SessionId == session.Id)
                continue;
            // A replay is saved when it ends, so it covers the seconds before its save time.
            var end = (clip.CreatedUtc - session.StartedUtc).TotalSeconds;
            if (end < 0 || end > lengthSeconds + 1)
                continue;
            entries.Add(clip.Kind == ClipKind.Screenshot
                ? new TimelineEntry(TimelineKind.Screenshot, Fit(end), Fit(end), clip.Title, clip.Id)
                : new TimelineEntry(TimelineKind.Clip, Fit(end - clip.DurationSeconds), Fit(end), clip.Title, clip.Id));
        }

        foreach (var bookmark in bookmarks)
        {
            var at = Fit(bookmark.OffsetSeconds);
            entries.Add(new TimelineEntry(TimelineKind.Bookmark, at, at,
                string.IsNullOrWhiteSpace(bookmark.Label) ? "Bookmark" : bookmark.Label, bookmark.Id));
        }

        foreach (var moment in loudMoments)
            entries.Add(new TimelineEntry(TimelineKind.LoudMoment, Fit(moment.PeakSeconds - moment.LengthSeconds / 2), Fit(moment.PeakSeconds + moment.LengthSeconds / 2), "Loud moment"));

        return entries.OrderBy(e => e.Start).ThenBy(e => e.Kind).ToList();
    }

    /// <summary>"2 clips, 3 bookmarks and 1 loud moment", leaving out what there's none of. "" if the line is empty.</summary>
    public static string Summary(IReadOnlyList<TimelineEntry> entries)
    {
        var parts = new List<string>();
        void Count(TimelineKind kind, string one, string many)
        {
            var n = entries.Count(e => e.Kind == kind);
            if (n > 0)
                parts.Add(n == 1 ? $"1 {one}" : $"{n} {many}");
        }
        Count(TimelineKind.Clip, "clip", "clips");
        Count(TimelineKind.Screenshot, "screenshot", "screenshots");
        Count(TimelineKind.Bookmark, "bookmark", "bookmarks");
        Count(TimelineKind.LoudMoment, "loud moment", "loud moments");
        return parts.Count switch
        {
            0 => "",
            1 => parts[0],
            _ => string.Join(", ", parts[..^1]) + " and " + parts[^1],
        };
    }
}
