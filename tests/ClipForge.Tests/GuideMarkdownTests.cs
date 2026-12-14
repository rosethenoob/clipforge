using ClipForge.Core.Help;

namespace ClipForge.Tests;

public sealed class GuideMarkdownTests
{
    [Fact]
    public void Headings_GetLevelsAndUniqueIds()
    {
        var blocks = GuideMarkdown.Parse("# Guide\n\n## Getting started\n\n### Audio\n\n## Audio");
        var headings = blocks.OfType<GuideHeading>().ToList();
        Assert.Equal([1, 2, 3, 2], headings.Select(h => h.Level));
        Assert.Equal(["guide", "getting-started", "audio", "audio-2"], headings.Select(h => h.Id));
    }

    [Fact]
    public void WrappedLines_JoinIntoOneParagraph()
    {
        var paragraph = Assert.IsType<GuideParagraph>(Assert.Single(GuideMarkdown.Parse("Clips are saved\nas ordinary files.\n")));
        Assert.Equal("Clips are saved as ordinary files.", GuideMarkdown.PlainText(paragraph.Spans));
    }

    [Fact]
    public void Inline_BoldItalicCode_AndUnmatchedMarkersStay()
    {
        var spans = GuideMarkdown.ParseInline("Press **Alt+F10** to save to `Videos\\ClipForge`, *Just my mic* or snake_case 2*3");
        Assert.Contains(new InlineSpan("Alt+F10", Bold: true), spans);
        Assert.Contains(new InlineSpan("Videos\\ClipForge", Code: true), spans);
        Assert.Contains(new InlineSpan("Just my mic", Italic: true), spans);
        Assert.EndsWith("or snake_case 2*3", GuideMarkdown.PlainText(spans));
        Assert.Equal("a **b", GuideMarkdown.PlainText(GuideMarkdown.ParseInline("a **b")));
    }

    [Fact]
    public void Lists_WithContinuationLines_AndNesting()
    {
        const string text = """
            1. Tick the box.
            2. Get a model. Each one is a single file
               you only need once:
               - **Download**: from Hugging Face. It asks
                 first.
               - **Add a file**: pick one.
            3. Save.

            After the list.
            """;
        var blocks = GuideMarkdown.Parse(text);
        var list = Assert.IsType<GuideList>(blocks[0]);
        Assert.True(list.Ordered);
        Assert.Equal(3, list.Items.Count);
        Assert.Equal("Get a model. Each one is a single file you only need once:", GuideMarkdown.PlainText(list.Items[1].Spans));
        var nested = list.Items[1].Children!;
        Assert.False(nested.Ordered);
        Assert.Equal(["Download: from Hugging Face. It asks first.", "Add a file: pick one."], nested.Items.Select(i => GuideMarkdown.PlainText(i.Spans)));
        Assert.Equal("Save.", GuideMarkdown.PlainText(list.Items[2].Spans));
        Assert.IsType<GuideParagraph>(blocks[1]);
    }

    [Fact]
    public void Tables_ParseHeaderAndRows()
    {
        var table = Assert.IsType<GuideTable>(Assert.Single(GuideMarkdown.Parse("| Key | Does |\n|---|---|\n| **Alt+F10** | Save |\n| **F1** | Help |\n")));
        Assert.Equal(["Key", "Does"], table.Header.Select(GuideMarkdown.PlainText));
        Assert.Equal(2, table.Rows.Count);
        Assert.True(table.Rows[0][0][0].Bold);
    }

    /// <summary>The real guide the app shows: every heading and table row survives, and no Markdown markers leak into text.</summary>
    [Fact]
    public void RealUserGuide_ParsesCompletely()
    {
        var path = FindGuide();
        var markdown = File.ReadAllText(path);
        var blocks = GuideMarkdown.Parse(markdown);
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');

        Assert.Equal(lines.Count(l => l.StartsWith('#')), blocks.OfType<GuideHeading>().Count());
        var tableLines = lines.Count(l => l.TrimStart().StartsWith('|'));
        var tables = blocks.OfType<GuideTable>().ToList();
        Assert.Equal(tableLines, tables.Sum(t => t.Rows.Count + 2));

        var allText = string.Join("\n", blocks.SelectMany(TextOf));
        Assert.DoesNotContain("**", allText);
        Assert.DoesNotContain("\n- ", allText);
    }

    private static IEnumerable<string> TextOf(GuideBlock block) => block switch
    {
        GuideHeading h => [h.Text],
        GuideParagraph p => [GuideMarkdown.PlainText(p.Spans)],
        GuideList l => l.Items.SelectMany(ItemText),
        GuideTable t => t.Rows.SelectMany(r => r.Select(GuideMarkdown.PlainText)),
        _ => [],
    };

    private static IEnumerable<string> ItemText(GuideListItem item) =>
        new[] { GuideMarkdown.PlainText(item.Spans) }.Concat(item.Children?.Items.SelectMany(ItemText) ?? []);

    private static string FindGuide()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "docs", "USER_GUIDE.md");
            if (File.Exists(candidate))
                return candidate;
        }
        throw new FileNotFoundException("docs/USER_GUIDE.md");
    }
}
