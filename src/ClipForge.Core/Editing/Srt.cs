using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ClipForge.Core.Editing;

/// <summary>
/// Reads and writes SubRip (.srt) captions.
/// </summary>
/// <remarks>
/// Lenient on input, because SRT files from different tools vary: a missing or
/// wrong cue number, "," or "." before the milliseconds, extra blank lines, a
/// UTF-8 BOM, CRLF or LF, and simple formatting tags (&lt;i&gt;, &lt;b&gt;,
/// {\an8}) are all accepted; tags are dropped because captions use one style.
/// Output is the strict common form (numbered, "," milliseconds, CRLF).
/// </remarks>
public static partial class Srt
{
    public static IReadOnlyList<(long Start, long End, string Text)> Parse(string content)
    {
        var cues = new List<(long, long, string)>();
        var lines = content.TrimStart('﻿').Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var timing = TimingLine().Match(lines[i]);
            if (!timing.Success)
                continue;
            var start = ToTicks(timing.Groups[1].Value);
            var end = ToTicks(timing.Groups[2].Value);
            var text = new List<string>();
            while (i + 1 < lines.Length && lines[i + 1].Trim().Length > 0 && !TimingLine().IsMatch(lines[i + 1]))
                text.Add(lines[++i].Trim());
            // No blank line before the next cue: its number got read as text. Drop it.
            if (text.Count > 0 && i + 1 < lines.Length && TimingLine().IsMatch(lines[i + 1]) && text[^1].All(char.IsDigit))
                text.RemoveAt(text.Count - 1);
            var body = CleanTags(string.Join('\n', text));
            if (end > start)
                cues.Add((start, end, body));
        }
        return cues;
    }

    public static string Write(IEnumerable<CaptionCue> cues)
    {
        var output = new StringBuilder();
        var n = 1;
        foreach (var cue in cues.OrderBy(c => c.Start))
        {
            output.Append(n++.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            output.Append(Stamp(cue.Start)).Append(" --> ").Append(Stamp(cue.End)).Append("\r\n");
            output.Append(cue.Text.Replace("\r\n", "\n").Replace("\n", "\r\n")).Append("\r\n\r\n");
        }
        return output.ToString();
    }

    private static long ToTicks(string stamp)
    {
        var parts = stamp.Replace(',', '.').Split(':');
        var hours = long.Parse(parts[0], CultureInfo.InvariantCulture);
        var minutes = long.Parse(parts[1], CultureInfo.InvariantCulture);
        var seconds = decimal.Parse(parts[2], CultureInfo.InvariantCulture);
        return (hours * 3600 + minutes * 60) * Ticks.PerSecond + (long)Math.Round(seconds * Ticks.PerSecond);
    }

    private static string Stamp(long ticks)
    {
        var ms = (long)Math.Round(ticks / 1000.0);
        return string.Create(CultureInfo.InvariantCulture, $"{ms / 3_600_000:00}:{ms / 60_000 % 60:00}:{ms / 1000 % 60:00},{ms % 1000:000}");
    }

    private static string CleanTags(string text) => Tags().Replace(text, "").Trim();

    [GeneratedRegex(@"^\s*(\d+:\d{1,2}:\d{1,2}(?:[.,]\d{1,3})?)\s*-->\s*(\d+:\d{1,2}:\d{1,2}(?:[.,]\d{1,3})?)")]
    private static partial Regex TimingLine();

    [GeneratedRegex(@"</?[a-zA-Z][^>]*>|\{\\[^}]*\}")]
    private static partial Regex Tags();
}
