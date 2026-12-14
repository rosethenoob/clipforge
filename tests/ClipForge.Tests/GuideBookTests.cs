using System.Text.RegularExpressions;
using ClipForge.Core.Help;
using ClipForge.Core.Settings;

namespace ClipForge.Tests;

public sealed partial class GuideBookTests
{
    private const string Small = """
        # Guide

        Hello there.

        <!-- group: First -->

        ## Clips

        <!-- topic: E768 | Clips, Settings/Storage | All about clips -->

        Clips are short videos. See [profiles](#profiles).

        > **Careful:** They take
        > space.

        ### Sharing clips

        Drag one into a chat window to send it to a friend.

        ## Profiles

        Settings for one game.
        """;

    [Fact]
    public void Parse_MakesGroupsTopicsAndSections()
    {
        var book = GuideBook.Parse(Small);
        Assert.Equal("Hello there.", book.Introduction);
        Assert.Equal(["Clips", "Profiles"], Assert.Single(book.Groups).Topics.Select(t => t.Title));
        var clips = book.Topics[0];
        Assert.Equal(("", "All about clips"), (clips.Glyph, clips.Summary));
        Assert.Equal(["Clips", "Settings/Storage"], clips.Pages);
        Assert.Equal(["Clips", "Sharing clips"], clips.Sections.Select(s => s.Title));
        var note = Assert.IsType<GuideNote>(clips.Sections[0].Blocks[1]);
        Assert.True(note.IsWarning);
        Assert.Equal("Careful: They take space.", GuideMarkdown.PlainText(note.Spans));
        Assert.Equal("#profiles", Assert.IsType<GuideParagraph>(clips.Sections[0].Blocks[0]).Spans.Single(s => s.Link is not null).Link);
        Assert.Same(clips, book.ForPage("Clips"));
        Assert.Null(book.ForPage("Home"));
        Assert.Equal("Sharing clips", book.Find("sharing-clips")!.Value.Section.Title);
    }

    [Fact]
    public void Search_NeedsEveryWord_AndPutsTitlesFirst()
    {
        var book = GuideBook.Parse(Small);
        Assert.Empty(book.Search("  "));
        Assert.Empty(book.Search("clips submarine"));
        Assert.Equal("Clips: Sharing clips", Assert.Single(book.Search("friend CHAT")).Title);
        Assert.Equal("Profiles", book.Search("profiles")[0].Title); // only linked to from Clips, which comes first in the guide
        Assert.Contains("chat", book.Search("chat")[0].Snippet);
    }

    [Fact]
    public void Snippet_IsCutBetweenWords_AroundTheMatch()
    {
        var filler = string.Join(" ", Enumerable.Repeat("filler", 60));
        var snippet = GuideBook.Parse($"## A\n\n{filler} needle {filler}").Search("needle")[0].Snippet;
        Assert.Matches("^… (filler )+needle( filler)+ …$", snippet);
        Assert.True(snippet.Length < 200);
        Assert.NotEmpty(GuideBook.Parse("## A\n\n" + new string('x', 500) + "needle").Search("needle")[0].Snippet);
    }

    [Theory]
    [InlineData("Ctrl+Alt+F10", "Ctrl|Alt|F10")]
    [InlineData("Space", "Space")]
    [InlineData("[", "[")]
    [InlineData("Library", null)]
    [InlineData("Home", null)]
    [InlineData("+ Audio track", null)]
    [InlineData("1×", null)]
    public void Keys_AreTold_FromOtherText(string text, string? expected) =>
        Assert.Equal(expected, GuideKeys.Of(text) is { } keys ? string.Join("|", keys) : null);

    [Fact]
    public void KeyCells_SplitIntoKeysAndWords()
    {
        Assert.Equal(["I", "O", "X"], GuideKeys.Split("I / O, then X").Where(p => p.Keys is not null).Select(p => p.Text));
        Assert.Equal("+ / − / \\", string.Concat(GuideKeys.Split("+ / − / \\").Select(p => p.Text)));
    }

    [Fact]
    public void Shortcuts_ShowWhatTheUserHas()
    {
        var mine = new HotkeySettings { SaveReplay = "End", Bookmark = "" };
        Assert.Equal("End", GuideKeys.Current("Alt+F10", mine));
        Assert.Equal("", GuideKeys.Current("Alt+F9", mine));
        Assert.Equal("Alt+F12", GuideKeys.Current("Alt+F12", mine));
        Assert.Equal("Ctrl+Z", GuideKeys.Current("Ctrl+Z", mine));
    }

    /// <summary>The real guide: every topic is complete, and every link and path leads somewhere that exists.</summary>
    [Fact]
    public void RealGuide_HasNoDeadEnds()
    {
        var root = Root();
        var markdown = File.ReadAllText(Path.Combine(root, "docs", "USER_GUIDE.md"));
        var book = GuideBook.Parse(markdown);
        var settings = CardTitle().Matches(File.ReadAllText(Path.Combine(root, "src", "ClipForge.App", "Views", "SettingsView.xaml"))).Select(m => m.Groups[1].Value).ToHashSet();
        var pages = PageEnum().Match(File.ReadAllText(Path.Combine(root, "src", "ClipForge.App", "ViewModels", "MainViewModel.cs"))).Groups[1].Value.Split(',', StringSplitOptions.TrimEntries).ToHashSet();

        Assert.True(book.Groups.Count >= 5 && settings.Count >= 10 && pages.Count >= 10);
        Assert.All(book.Topics, topic =>
        {
            Assert.NotEmpty(topic.Group);
            Assert.NotEmpty(topic.Summary);
            Assert.All(topic.Pages, path =>
            {
                var parts = path.Split('/');
                Assert.Contains(parts[0], pages);
                if (parts.Length > 1)
                    Assert.Contains(parts[1], settings);
            });
        });
        foreach (Match path in SettingsPath().Matches(markdown.ReplaceLineEndings(" ")))
            Assert.Contains(path.Groups[1].Value.Trim(), settings);
        foreach (Match link in Link().Matches(markdown))
            Assert.NotNull(book.Find(link.Groups[1].Value));
        // F1 has a topic for every page that isn't Settings, which has several, or Help itself.
        Assert.All(pages.Except(["Settings", "Guide", "Setup", "Credits"]), page => Assert.NotNull(book.ForPage(page)));
    }

    private static string Root()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder!.FullName, "docs", "USER_GUIDE.md")))
            folder = folder.Parent;
        return folder.FullName;
    }

    [GeneratedRegex("Text=\"([^\"]+)\" Style=\"\\{StaticResource CardTitle\\}\"")]
    private static partial Regex CardTitle();
    [GeneratedRegex(@"enum Page \{([^}]+)\}")]
    private static partial Regex PageEnum();
    [GeneratedRegex(@"\*\*Settings > ([^*>]+)")]
    private static partial Regex SettingsPath();
    [GeneratedRegex(@"\]\(#([^)]+)\)")]
    private static partial Regex Link();
}
