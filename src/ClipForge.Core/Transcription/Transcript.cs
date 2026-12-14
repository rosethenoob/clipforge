using System.Text;
using System.Text.Json;

namespace ClipForge.Core.Transcription;

/// <summary>One line of speech, with its time in the clip.</summary>
public sealed record TranscriptSegment(long StartMs, long EndMs, string Text);

/// <summary>Whose voice was transcribed: the mic track, or the full mix.</summary>
public enum TranscriptionSource { Microphone, Everything }

/// <summary>
/// A finished transcript of one Library item (clip or session recording),
/// stored apart from user-written metadata so the UI can always say "this
/// came from transcription".
/// </summary>
public sealed record TranscriptRecord(
    string ClipId,
    string ModelId,
    string Language,
    TranscriptionSource Source,
    DateTime CreatedUtc,
    IReadOnlyList<TranscriptSegment> Segments)
{
    /// <summary>All text in one string (what search looks in).</summary>
    public string Text => string.Join(" ", Segments.Select(s => s.Text));

    public string SegmentsJson => JsonSerializer.Serialize(Segments);

    public static IReadOnlyList<TranscriptSegment> SegmentsFromJson(string json) =>
        string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<List<TranscriptSegment>>(json) ?? [];
}

/// <summary>
/// Reads whisper-cli's <c>-oj</c> JSON: <c>result.language</c> and a
/// <c>transcription</c> array whose items have <c>offsets.from/to</c> (ms)
/// and <c>text</c>. Empty and bracketed non-speech segments ("[MUSIC]",
/// "(laughs)", "[BLANK_AUDIO]") are dropped: they'd clutter search and the
/// list without being anything someone said.
/// </summary>
public static class WhisperOutput
{
    public static (string Language, IReadOnlyList<TranscriptSegment> Segments) Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var language = root.TryGetProperty("result", out var result) && result.TryGetProperty("language", out var lang)
            ? lang.GetString() ?? "" : "";
        var segments = new List<TranscriptSegment>();
        if (root.TryGetProperty("transcription", out var items))
        {
            foreach (var item in items.EnumerateArray())
            {
                var text = item.TryGetProperty("text", out var t) ? (t.GetString() ?? "").Trim() : "";
                if (text.Length == 0 || IsNonSpeech(text))
                    continue;
                long from = 0, to = 0;
                if (item.TryGetProperty("offsets", out var offsets))
                {
                    from = offsets.TryGetProperty("from", out var f) ? f.GetInt64() : 0;
                    to = offsets.TryGetProperty("to", out var e) ? e.GetInt64() : from;
                }
                segments.Add(new TranscriptSegment(from, Math.Max(from, to), text));
            }
        }
        return (language, segments);
    }

    private static bool IsNonSpeech(string text) =>
        (text.StartsWith('[') && text.EndsWith(']')) || (text.StartsWith('(') && text.EndsWith(')'));

    /// <summary>Plain text with a timestamp per line, for Copy text.</summary>
    public static string ToPlainText(IEnumerable<TranscriptSegment> segments)
    {
        var builder = new StringBuilder();
        foreach (var segment in segments)
            builder.Append('[').Append(TimeSpan.FromMilliseconds(segment.StartMs).ToString(@"m\:ss")).Append("] ").AppendLine(segment.Text);
        return builder.ToString();
    }
}
