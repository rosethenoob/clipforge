using System.Globalization;
using System.Text.RegularExpressions;

namespace ClipForge.Core.Help;

/// <summary>Changes of one kind: "New", "Fixed".</summary>
public sealed record ChangelogGroup(string Title, IReadOnlyList<IReadOnlyList<InlineSpan>> Changes);

/// <param name="Summary">The sentence under the version. Can be empty.</param>
public sealed record ChangelogRelease(Version Version, DateOnly Date, IReadOnlyList<InlineSpan> Summary, IReadOnlyList<ChangelogGroup> Groups)
{
    public string VersionText => Version.ToString(3);
}

/// <summary>
/// Reads CHANGELOG.md. That one file is the What's new page, the notes of the GitHub release and, inside the signed update
/// file, what a newer version says about itself, so they can't tell different stories.
/// </summary>
/// <remarks>
/// The format: "## 0.2.0 (2026-12-14)", newest first, a sentence, then "### New" and the like with a list each. A heading that isn't a
/// version is skipped with what's below it. An older ClipForge reads the file of a newer one, so it mustn't fail on something new in there.
/// </remarks>
public static partial class Changelog
{
    public static IReadOnlyList<ChangelogRelease> Parse(string markdown)
    {
        var releases = new List<ChangelogRelease>();
        ChangelogRelease? release = null;
        var groups = new List<ChangelogGroup>();
        var title = "";

        void Close()
        {
            if (release is not null)
                releases.Add(release with { Groups = groups.ToList() });
            release = null;
            groups.Clear();
            title = "";
        }

        foreach (var block in GuideMarkdown.Parse(markdown))
        {
            switch (block)
            {
                case GuideHeading { Level: <= 2 } heading:
                    Close();
                    if (ReleaseHeading().Match(heading.Text) is { Success: true } match
                        && DateOnly.TryParseExact(match.Groups["date"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        release = new ChangelogRelease(Version.Parse(match.Groups["version"].Value), date, [], []);
                    break;
                case GuideHeading heading:
                    title = heading.Text;
                    break;
                case GuideParagraph paragraph when release is { Summary.Count: 0 } && title.Length == 0:
                    release = release with { Summary = paragraph.Spans };
                    break;
                case GuideList list when release is not null:
                    groups.Add(new ChangelogGroup(title, list.Items.Select(i => i.Spans).ToList()));
                    break;
            }
        }
        Close();
        return releases;
    }

    /// <summary>The Markdown of the newest releases, without the text above them.</summary>
    public static string Newest(string markdown, int count)
    {
        var text = markdown.ReplaceLineEndings("\n");
        var starts = ReleaseLine().Matches(text).Select(m => m.Index).ToList();
        if (starts.Count == 0)
            return "";
        return text[starts[0]..(starts.Count > count ? starts[count] : text.Length)].Trim() + "\n";
    }

    [GeneratedRegex(@"\A(?<version>[0-9]{1,5}(\.[0-9]{1,5}){2}) \((?<date>[0-9]{4}-[0-9]{2}-[0-9]{2})\)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseHeading();

    [GeneratedRegex(@"^## [0-9]", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseLine();
}
