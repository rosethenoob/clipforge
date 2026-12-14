using System.Xml.Linq;
using ClipForge.Core.Help;

namespace ClipForge.Tests;

public sealed class ChangelogTests
{
    private const string Small = """
        # Changelog

        About this file.

        ## 1.10.0 (2027-02-03)

        A **big** one.

        ### New

        - First, over
          two lines.
        - Second

        ### Fixed

        - Third

        ## Something from the future

        - Not a release

        ## 1.9.0 (2027-01-02)

        - No heading above this
        """;

    [Fact]
    public void Parse_ReadsVersionsDatesAndGroups()
    {
        var releases = Changelog.Parse(Small);
        Assert.Equal(["1.10.0", "1.9.0"], releases.Select(r => r.VersionText));
        Assert.Equal(new DateOnly(2027, 2, 3), releases[0].Date);
        Assert.Equal("A big one.", GuideMarkdown.PlainText(releases[0].Summary));
        Assert.Equal(["New", "Fixed"], releases[0].Groups.Select(g => g.Title));
        Assert.Equal(["First, over two lines.", "Second"], releases[0].Groups[0].Changes.Select(GuideMarkdown.PlainText));
        Assert.Equal("No heading above this", GuideMarkdown.PlainText(Assert.Single(Assert.Single(releases[1].Groups).Changes)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("just text")]
    [InlineData("## 1.2 (2027-01-01)\n\n- two numbers")]
    [InlineData("## 1.2.3 (2027-13-01)\n\n- no such month")]
    public void Parse_SkipsWhatItDoesntUnderstand(string markdown) => Assert.Empty(Changelog.Parse(markdown));

    [Fact]
    public void Newest_KeepsWholeReleases()
    {
        Assert.StartsWith("## 1.10.0", Changelog.Newest(Small, 1), StringComparison.Ordinal);
        Assert.DoesNotContain("1.9.0", Changelog.Newest(Small, 1), StringComparison.Ordinal);
        Assert.Equal(2, Changelog.Parse(Changelog.Newest(Small, 5)).Count);
        Assert.Equal("", Changelog.Newest("nothing here", 5));
    }

    /// <summary>The page in the app, the release on GitHub and the version have to agree.</summary>
    [Fact]
    public void OurChangelog_StartsWithThisVersion_AndEveryReleaseSaysSomething()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "Directory.Build.props")))
            folder = folder.Parent ?? throw new DirectoryNotFoundException("The source folder wasn't found.");
        var version = XDocument.Load(Path.Combine(folder.FullName, "Directory.Build.props")).Descendants("Version").Single().Value;
        var markdown = File.ReadAllText(Path.Combine(folder.FullName, "CHANGELOG.md"));

        var releases = Changelog.Parse(markdown);
        Assert.Equal(markdown.Split('\n').Count(l => l.StartsWith("## ", StringComparison.Ordinal)), releases.Count); // none skipped for a typo
        Assert.Equal(version, releases[0].VersionText);
        Assert.Equal(releases.OrderByDescending(r => r.Version), releases);
        Assert.All(releases, r => Assert.NotEmpty(r.Groups));
        Assert.DoesNotContain(releases.SelectMany(r => r.Groups).SelectMany(g => g.Changes).SelectMany(c => c), s => s.Link is not null); // the page can't open links
    }
}
