using System.Globalization;
using ClipForge.Core.Transcription;

namespace ClipForge.Data;

/// <summary>
/// Local transcripts, one per Library item. Rows go away with their clip
/// (ON DELETE CASCADE), so deleting a clip never leaves its words behind.
/// </summary>
public sealed class TranscriptRepository(Database database)
{
    public void Save(TranscriptRecord transcript)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO transcripts (clip_id, model, language, source, created_utc, text, segments_json)
            VALUES ($id, $model, $language, $source, $created, $text, $segments)
            ON CONFLICT(clip_id) DO UPDATE SET model = excluded.model, language = excluded.language,
                source = excluded.source, created_utc = excluded.created_utc, text = excluded.text,
                segments_json = excluded.segments_json
            """;
        command.Parameters.AddWithValue("$id", transcript.ClipId);
        command.Parameters.AddWithValue("$model", transcript.ModelId);
        command.Parameters.AddWithValue("$language", transcript.Language);
        command.Parameters.AddWithValue("$source", transcript.Source.ToString());
        command.Parameters.AddWithValue("$created", transcript.CreatedUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$text", transcript.Text);
        command.Parameters.AddWithValue("$segments", transcript.SegmentsJson);
        command.ExecuteNonQuery();
    }

    public TranscriptRecord? Get(string clipId)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT model, language, source, created_utc, segments_json FROM transcripts WHERE clip_id = $id";
        command.Parameters.AddWithValue("$id", clipId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        return new TranscriptRecord(
            clipId,
            reader.GetString(0),
            reader.GetString(1),
            Enum.TryParse<TranscriptionSource>(reader.GetString(2), out var source) ? source : TranscriptionSource.Everything,
            DateTime.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            TranscriptRecord.SegmentsFromJson(reader.GetString(4)));
    }

    public void Delete(string clipId)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM transcripts WHERE clip_id = $id";
        command.Parameters.AddWithValue("$id", clipId);
        command.ExecuteNonQuery();
    }

    /// <summary>Which of <paramref name="clipIds"/> have a transcript (for a small badge on cards).</summary>
    public HashSet<string> WithTranscript(IEnumerable<string> clipIds)
    {
        var wanted = clipIds.ToHashSet(StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (wanted.Count == 0)
            return found;
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT clip_id FROM transcripts";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            if (wanted.Contains(id))
                found.Add(id);
        }
        return found;
    }

    /// <summary>
    /// For a search: a short piece of transcript around the first match, per
    /// clip whose transcript contains <paramref name="search"/>. Lets the
    /// Library show "Said: …" so a hit that came from speech is never
    /// mistaken for a title or note match.
    /// </summary>
    public Dictionary<string, string> Snippets(string search, int radius = 40)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(search))
            return result;
        var needle = search.Trim();
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT clip_id, text FROM transcripts WHERE instr(lower(text), lower($q)) > 0";
        command.Parameters.AddWithValue("$q", needle);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var text = reader.GetString(1);
            var at = text.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
                continue;
            var start = Math.Max(0, at - radius);
            var end = Math.Min(text.Length, at + needle.Length + radius);
            result[reader.GetString(0)] = (start > 0 ? "…" : "") + text[start..end].Trim() + (end < text.Length ? "…" : "");
        }
        return result;
    }
}
