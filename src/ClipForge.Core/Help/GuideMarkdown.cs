using System.Text;

namespace ClipForge.Core.Help;

/// <summary>A run of text inside a block, with its emphasis.</summary>
/// <param name="Link">Where it leads: "#topic-id" in the guide, or a web address. Null = not a link.</param>
public sealed record InlineSpan(string Text, bool Bold = false, bool Italic = false, bool Code = false, string? Link = null);

/// <summary>One block of the guide.</summary>
public abstract record GuideBlock;

/// <param name="Id">Stable anchor for the table of contents ("getting-started").</param>
public sealed record GuideHeading(int Level, string Text, string Id) : GuideBlock;
public sealed record GuideParagraph(IReadOnlyList<InlineSpan> Spans) : GuideBlock;
public sealed record GuideListItem(IReadOnlyList<InlineSpan> Spans, GuideList? Children);
public sealed record GuideList(bool Ordered, IReadOnlyList<GuideListItem> Items) : GuideBlock;
/// <summary>A boxed tip ("> ...") or, when it starts with **Careful:**, a warning.</summary>
public sealed record GuideNote(bool IsWarning, IReadOnlyList<InlineSpan> Spans) : GuideBlock;
/// <summary>An HTML comment with a name and a value, which tells <see cref="GuideBook"/> how to group the topics.</summary>
public sealed record GuideMark(string Name, string Value) : GuideBlock;
public sealed record GuideTable(IReadOnlyList<IReadOnlyList<InlineSpan>> Header, IReadOnlyList<IReadOnlyList<IReadOnlyList<InlineSpan>>> Rows) : GuideBlock;

/// <summary>
/// Parses the subset of Markdown the user guide uses into blocks the app
/// renders natively: #/##/### headings, paragraphs (hard-wrapped lines are
/// joined), "-" and "1." lists with indented continuation lines and one
/// level of nesting, pipe tables, "> " notes, and **bold**, *italic*, `code` and [links](#id) inline.
///
/// Deliberately small instead of a Markdown library: the guide is our own
/// file, offline, and this keeps the dependency list short. Anything it
/// doesn't recognise is shown as plain text, never dropped.
/// </summary>
public static class GuideMarkdown
{
    public static IReadOnlyList<GuideBlock> Parse(string markdown)
    {
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        var blocks = new List<GuideBlock>();
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var paragraph = new StringBuilder();

        void FlushParagraph()
        {
            if (paragraph.Length > 0)
                blocks.Add(new GuideParagraph(ParseInline(paragraph.ToString())));
            paragraph.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                FlushParagraph();
                continue;
            }
            if (HeadingLevel(trimmed) is var level and > 0)
            {
                FlushParagraph();
                var text = trimmed[level..].Trim();
                blocks.Add(new GuideHeading(level, text, UniqueId(text, usedIds)));
                continue;
            }
            if (trimmed.StartsWith("<!--", StringComparison.Ordinal) && trimmed.EndsWith("-->", StringComparison.Ordinal))
            {
                FlushParagraph();
                var mark = trimmed[4..^3].Split(':', 2, StringSplitOptions.TrimEntries);
                if (mark.Length == 2)
                    blocks.Add(new GuideMark(mark[0], mark[1]));
                continue;
            }
            if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                FlushParagraph();
                var note = new StringBuilder();
                for (; i < lines.Length && lines[i].TrimStart().StartsWith('>'); i++)
                    note.Append(note.Length > 0 ? " " : "").Append(lines[i].Trim()[1..].Trim());
                i--;
                var text = note.ToString();
                blocks.Add(new GuideNote(text.StartsWith("**Careful:**", StringComparison.Ordinal), ParseInline(text)));
                continue;
            }
            if (trimmed.StartsWith('|') && i + 1 < lines.Length && IsTableDivider(lines[i + 1]))
            {
                FlushParagraph();
                var header = Cells(trimmed);
                var rows = new List<IReadOnlyList<IReadOnlyList<InlineSpan>>>();
                i += 2;
                for (; i < lines.Length && lines[i].Trim().StartsWith('|'); i++)
                    rows.Add(Cells(lines[i].Trim()));
                i--;
                blocks.Add(new GuideTable(header, rows));
                continue;
            }
            if (ListMarker(line) is not null && Indent(line) == 0)
            {
                FlushParagraph();
                blocks.Add(ParseList(lines, ref i, 0));
                continue;
            }
            if (paragraph.Length > 0)
                paragraph.Append(' ');
            paragraph.Append(trimmed);
        }
        FlushParagraph();
        return blocks;
    }

    /// <summary>
    /// A list starting at <paramref name="i"/> with items at <paramref name="indent"/>.
    /// Lines indented deeper than the marker either start a nested list or
    /// continue the current item's text. Leaves <paramref name="i"/> on the list's last line.
    /// </summary>
    private static GuideList ParseList(string[] lines, ref int i, int indent)
    {
        var ordered = ListMarker(lines[i])!.Value.Ordered;
        var items = new List<GuideListItem>();
        var text = new StringBuilder();
        GuideList? children = null;

        void FlushItem()
        {
            if (text.Length > 0 || children is not null)
                items.Add(new GuideListItem(ParseInline(text.ToString()), children));
            text.Clear();
            children = null;
        }

        for (; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Trim().Length == 0)
            {
                // A blank line ends the list unless the next line carries on with it.
                if (i + 1 < lines.Length && (Indent(lines[i + 1]) > indent || (Indent(lines[i + 1]) == indent && ListMarker(lines[i + 1]) is not null)))
                    continue;
                break;
            }
            var lineIndent = Indent(line);
            var marker = ListMarker(line);
            if (lineIndent < indent || (lineIndent == indent && marker is null))
                break;
            if (lineIndent == indent && marker is { } m)
            {
                FlushItem();
                text.Append(line.Trim()[m.Length..].Trim());
                continue;
            }
            if (marker is not null) // deeper marker: a nested list under the current item
            {
                children = ParseList(lines, ref i, lineIndent);
                continue;
            }
            if (text.Length > 0)
                text.Append(' ');
            text.Append(line.Trim());
        }
        i--;
        FlushItem();
        return new GuideList(ordered, items);
    }

    private static (bool Ordered, int Length)? ListMarker(string line)
    {
        var t = line.TrimStart();
        if (t.StartsWith("- ", StringComparison.Ordinal) || t.StartsWith("* ", StringComparison.Ordinal))
            return (false, 2);
        var digits = 0;
        while (digits < t.Length && char.IsAsciiDigit(t[digits]))
            digits++;
        if (digits > 0 && digits + 1 < t.Length && t[digits] == '.' && t[digits + 1] == ' ')
            return (true, digits + 2);
        return null;
    }

    private static int Indent(string line) => line.Length - line.TrimStart(' ').Length;

    private static int HeadingLevel(string trimmed)
    {
        var level = 0;
        while (level < trimmed.Length && level < 6 && trimmed[level] == '#')
            level++;
        return level > 0 && level < trimmed.Length && trimmed[level] == ' ' ? level : 0;
    }

    private static bool IsTableDivider(string line)
    {
        var t = line.Trim();
        return t.StartsWith('|') && t.Contains('-') && t.All(c => c is '|' or '-' or ':' or ' ');
    }

    private static IReadOnlyList<IReadOnlyList<InlineSpan>> Cells(string row) =>
        row.Trim().Trim('|').Split('|').Select(c => ParseInline(c.Trim())).ToList();

    /// <summary>"Getting started" -> "getting-started"; repeats get "-2", "-3".</summary>
    private static string UniqueId(string text, HashSet<string> used)
    {
        var slug = new string(text.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
        while (slug.Contains("--", StringComparison.Ordinal))
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        slug = slug.Trim('-');
        var id = slug;
        for (var n = 2; !used.Add(id); n++)
            id = $"{slug}-{n}";
        return id;
    }

    /// <summary>**bold**, *italic* / _italic_ (not inside words), `code` and [text](link). Unmatched markers stay as text.</summary>
    public static IReadOnlyList<InlineSpan> ParseInline(string text)
    {
        var spans = new List<InlineSpan>();
        var plain = new StringBuilder();
        void Flush()
        {
            if (plain.Length > 0)
                spans.Add(new InlineSpan(plain.ToString()));
            plain.Clear();
        }

        for (var i = 0; i < text.Length;)
        {
            if (text[i] == '`' && text.IndexOf('`', i + 1) is var codeEnd and > 0)
            {
                Flush();
                spans.Add(new InlineSpan(text[(i + 1)..codeEnd], Code: true));
                i = codeEnd + 1;
                continue;
            }
            if (text[i] == '[' && text.IndexOf("](", i, StringComparison.Ordinal) is var labelEnd and > 0
                && text.IndexOf(')', labelEnd) is var linkEnd and > 0 && text.IndexOf(']', i) == labelEnd)
            {
                Flush();
                spans.Add(new InlineSpan(text[(i + 1)..labelEnd], Link: text[(labelEnd + 2)..linkEnd]));
                i = linkEnd + 1;
                continue;
            }
            if (text.AsSpan(i).StartsWith("**") && text.IndexOf("**", i + 2, StringComparison.Ordinal) is var boldEnd and > 0)
            {
                Flush();
                foreach (var inner in ParseInline(text[(i + 2)..boldEnd]))
                    spans.Add(inner with { Bold = true });
                i = boldEnd + 2;
                continue;
            }
            if (text[i] is '*' or '_' && (i == 0 || !char.IsLetterOrDigit(text[i - 1]))
                && i + 1 < text.Length && text[i + 1] != ' '
                && text.IndexOf(text[i], i + 1) is var italicEnd and > 0
                && (italicEnd + 1 >= text.Length || !char.IsLetterOrDigit(text[italicEnd + 1])))
            {
                Flush();
                foreach (var inner in ParseInline(text[(i + 1)..italicEnd]))
                    spans.Add(inner with { Italic = true });
                i = italicEnd + 1;
                continue;
            }
            plain.Append(text[i]);
            i++;
        }
        Flush();
        return spans;
    }

    /// <summary>Plain text of spans (search and the table of contents).</summary>
    public static string PlainText(IEnumerable<InlineSpan> spans) => string.Concat(spans.Select(s => s.Text));
}
