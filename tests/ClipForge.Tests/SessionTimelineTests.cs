using ClipForge.Core.Library;
using ClipForge.Core.Media;
using Xunit;

namespace ClipForge.Tests;

public class SessionTimelineTests
{
    private static readonly DateTime Start = new(2026, 12, 18, 20, 0, 0, DateTimeKind.Utc);
    private static readonly SessionRecord Session = new("s1", @"C:\Clips\Game\session.mkv", "Game", Start, Start.AddMinutes(30), SessionStatus.Completed);

    private static ClipRecord Clip(string id, double savedAfterSeconds, double length = 30, ClipKind kind = ClipKind.Clip, string sessionId = "") => new()
    {
        Id = id,
        FilePath = $@"C:\Clips\Game\{id}.mp4",
        Kind = kind,
        Title = id,
        CreatedUtc = Start.AddSeconds(savedAfterSeconds),
        DurationSeconds = length,
        SessionId = sessionId,
    };

    [Fact]
    public void Build_AReplaySavedDuringTheSession_CoversTheSecondsBeforeItsSave()
    {
        var entry = Assert.Single(SessionTimeline.Build(Session, 1800, [], [Clip("ace", 600)], []));

        Assert.Equal(TimelineKind.Clip, entry.Kind);
        Assert.Equal(570, entry.Start);
        Assert.Equal(600, entry.End);
    }

    [Fact]
    public void Build_LeavesOutWhatWasntSavedDuringIt_AndClipsCutFromItsBookmarks()
    {
        var library = new[]
        {
            Clip("before", -60),
            Clip("after", 1900),
            Clip("from a bookmark", 2500, sessionId: "s1"),
            Clip("the recording", 1800, kind: ClipKind.Recording),
            Clip("an export", 900, kind: ClipKind.Export),
        };

        Assert.Empty(SessionTimeline.Build(Session, 1800, [], library, []));
    }

    [Fact]
    public void Build_AClipSavedRightAfterTheStart_IsCutAtZero()
    {
        var entry = Assert.Single(SessionTimeline.Build(Session, 1800, [], [Clip("early", 10)], []));

        Assert.Equal(0, entry.Start);
        Assert.Equal(10, entry.End);
    }

    [Fact]
    public void Build_PutsEverythingInTimeOrder()
    {
        var bookmarks = new[] { new BookmarkRecord("b1", "s1", 300, Start.AddSeconds(300), "", "") };
        var loud = new[] { new LoudMoment(PeakSeconds: 1200, LouderByDb: 12, LengthSeconds: 4) };
        var library = new[] { Clip("ace", 600), Clip("shot", 100, kind: ClipKind.Screenshot) };

        var entries = SessionTimeline.Build(Session, 1800, bookmarks, library, loud);

        Assert.Equal([TimelineKind.Screenshot, TimelineKind.Bookmark, TimelineKind.Clip, TimelineKind.LoudMoment], entries.Select(e => e.Kind));
        Assert.Equal("Bookmark", entries[1].Label);
        Assert.Equal((1198.0, 1202.0), (entries[3].Start, entries[3].End));
    }

    [Theory]
    [InlineData(0, 0, 0, "")]
    [InlineData(1, 0, 0, "1 clip")]
    [InlineData(2, 1, 0, "2 clips and 1 bookmark")]
    [InlineData(2, 3, 4, "2 clips, 3 bookmarks and 4 loud moments")]
    public void Summary_CountsWhatsThere(int clips, int bookmarks, int loud, string expected)
    {
        var entries = Enumerable.Repeat(new TimelineEntry(TimelineKind.Clip, 0, 1, ""), clips)
            .Concat(Enumerable.Repeat(new TimelineEntry(TimelineKind.Bookmark, 0, 0, ""), bookmarks))
            .Concat(Enumerable.Repeat(new TimelineEntry(TimelineKind.LoudMoment, 0, 1, ""), loud))
            .ToList();

        Assert.Equal(expected, SessionTimeline.Summary(entries));
    }
}
