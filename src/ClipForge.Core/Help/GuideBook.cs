namespace ClipForge.Core.Help;

/// <summary>A heading inside a topic and what follows it. A topic's first section is its introduction and has the topic's own title.</summary>
/// <param name="Text">The plain text, for search.</param>
public sealed record GuideSection(string Id, string Title, IReadOnlyList<GuideBlock> Blocks, string Text);

/// <summary>One page of the help center: everything under one ## heading.</summary>
/// <param name="Glyph">A Segoe Fluent Icons character.</param>
/// <param name="Pages">The app pages it explains. F1 on one of those opens it, and it gets a button that goes there.</param>
public sealed record GuideTopic(string Id, string Title, string Group, string Glyph, string Summary, IReadOnlyList<string> Pages, IReadOnlyList<GuideSection> Sections);

public sealed record GuideGroup(string Name, IReadOnlyList<GuideTopic> Topics);

/// <summary>A section that mentions every word searched for.</summary>
public sealed record GuideHit(GuideTopic Topic, GuideSection Section, string Snippet)
{
    public string Title => Section == Topic.Sections[0] ? Topic.Title : $"{Topic.Title}: {Section.Title}";
}

/// <summary>
/// The user guide cut into the topics the help center shows. The grouping, icons and short descriptions come from two
/// kinds of comment in the Markdown file, so the guide stays one file that also reads normally anywhere else:
/// <code>
/// &lt;!-- group: Recording --&gt;
/// ## Preview
/// &lt;!-- topic: E7F4 | Preview | See exactly what goes into your clips --&gt;
/// </code>
/// </summary>
public sealed class GuideBook
{
    private const int SnippetLength = 130;
    private const string DefaultGlyph = "\uE897"; // a question mark

    public string Introduction { get; }
    public IReadOnlyList<GuideGroup> Groups { get; }
    /// <summary>Every topic in reading order.</summary>
    public IReadOnlyList<GuideTopic> Topics { get; }

    private GuideBook(string introduction, IReadOnlyList<GuideTopic> topics)
    {
        Introduction = introduction;
        Topics = topics;
        Groups = topics.GroupBy(t => t.Group).Select(g => new GuideGroup(g.Key, g.ToList())).ToList();
    }

    public static GuideBook Parse(string markdown)
    {
        var topics = new List<GuideTopic>();
        var introduction = "";
        var group = "";
        GuideTopic? topic = null;
        GuideHeading? heading = null;
        var sections = new List<GuideSection>();
        var blocks = new List<GuideBlock>();

        void CloseSection()
        {
            if (heading is not null)
                sections.Add(new GuideSection(heading.Id, heading.Text, blocks.ToList(), string.Join(" ", blocks.Select(TextOf))));
            else
                introduction = string.Join(" ", blocks.Select(TextOf)); // what's above the first topic
            blocks.Clear();
        }
        void CloseTopic()
        {
            CloseSection();
            if (topic is not null)
                topics.Add(topic with { Sections = sections.ToList() });
            sections.Clear();
        }

        foreach (var block in GuideMarkdown.Parse(markdown))
        {
            switch (block)
            {
                case GuideHeading { Level: 1 }:
                    break; // the document's own title
                case GuideHeading { Level: 2 } next:
                    CloseTopic();
                    heading = next;
                    topic = new GuideTopic(next.Id, next.Text, group, DefaultGlyph, "", [], []);
                    break;
                case GuideHeading next:
                    CloseSection();
                    heading = next;
                    break;
                case GuideMark { Name: "group" } mark:
                    group = mark.Value; // counts from the next ## heading on
                    break;
                case GuideMark { Name: "topic" } mark when topic is not null:
                    var parts = mark.Value.Split('|', StringSplitOptions.TrimEntries);
                    if (parts.Length == 3 && int.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, null, out var glyph))
                        topic = topic with { Glyph = ((char)glyph).ToString(), Pages = parts[1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), Summary = parts[2] };
                    break;
                case GuideMark:
                    break;
                default:
                    blocks.Add(block);
                    break;
            }
        }
        CloseTopic();
        return new GuideBook(introduction, topics);
    }

    /// <summary>A topic or a section by its id.</summary>
    public (GuideTopic Topic, GuideSection Section)? Find(string id)
    {
        foreach (var topic in Topics)
        {
            if (topic.Sections.FirstOrDefault(s => s.Id == id) is { } section)
                return (topic, section);
        }
        return null;
    }

    public GuideTopic? ForPage(string page) => Topics.FirstOrDefault(t => t.Pages.Contains(page));

    /// <summary>Sections that mention every word. Ones with a word in their title come first, the rest stay in reading order.</summary>
    public IReadOnlyList<GuideHit> Search(string text)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return [];
        return Topics.SelectMany(t => t.Sections.Select(s => (Topic: t, Section: s)))
            .Where(p => words.All(w => Has(p.Section.Title, w) || Has(p.Section.Text, w) || (p.Section == p.Topic.Sections[0] && Has(p.Topic.Summary, w))))
            .OrderByDescending(p => words.Count(w => Has(p.Section.Title, w)))
            .Select(p => new GuideHit(p.Topic, p.Section, Snippet(p.Section.Text, words)))
            .ToList();
    }

    private static bool Has(string text, string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);

    /// <summary>The text around the first word found, cut between words.</summary>
    private static string Snippet(string text, string[] words)
    {
        var found = words.Select(w => text.IndexOf(w, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        var start = found <= 40 ? 0 : text.IndexOf(' ', found - 40) + 1;
        if (start > found)
            start = found; // one very long word
        if (text.Length - start <= SnippetLength)
            return (start > 0 ? "… " : "") + text[start..];
        var end = text.LastIndexOf(' ', start + SnippetLength, SnippetLength);
        return (start > 0 ? "… " : "") + text[start..(end > start ? end : start + SnippetLength)] + " …";
    }

    private static string TextOf(GuideBlock block) => block switch
    {
        GuideParagraph p => GuideMarkdown.PlainText(p.Spans),
        GuideNote n => GuideMarkdown.PlainText(n.Spans),
        GuideList l => string.Join(" ", l.Items.Select(TextOf)),
        GuideTable t => string.Join(" ", t.Header.Concat(t.Rows.SelectMany(r => r)).Select(GuideMarkdown.PlainText)),
        _ => "",
    };

    private static string TextOf(GuideListItem item) =>
        GuideMarkdown.PlainText(item.Spans) + (item.Children is { } children ? " " + string.Join(" ", children.Items.Select(TextOf)) : "");
}
