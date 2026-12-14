namespace ClipForge.Core.Library;

/// <summary>
/// Keeps each row's Missing flag in step with the disk: a file deleted or
/// moved outside ClipForge is flagged Missing, and one that comes back (a
/// drive plugged in again, a file moved back) is Ready again.
/// </summary>
/// <remarks>
/// Only the status changes. Rows are never deleted here: a file that's
/// missing right now may be on a drive that's unplugged, and the user decides
/// whether to remove it from the library. Rows still being written
/// (Processing) are left alone.
/// </remarks>
public static class ClipPresence
{
    /// <summary>
    /// Updates rows whose file presence changed and returns the rows as they
    /// are now, in the same order.
    /// </summary>
    /// <param name="exists">File check; injectable for tests.</param>
    public static (IReadOnlyList<ClipRecord> Rows, int Missing, int Restored) Reconcile(
        IClipIndex index, IReadOnlyList<ClipRecord> rows, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        var result = new List<ClipRecord>(rows.Count);
        int missing = 0, restored = 0;
        foreach (var row in rows)
        {
            var now = row;
            var present = exists(row.FilePath);
            if (!present && row.Status is ClipStatus.Ready or ClipStatus.Recovered)
            {
                now = row with { Status = ClipStatus.Missing };
                missing++;
            }
            else if (present && row.Status == ClipStatus.Missing)
            {
                now = row with { Status = ClipStatus.Ready };
                restored++;
            }
            if (!ReferenceEquals(now, row))
                index.SetStatus(now.Id, now.Status);
            result.Add(now);
        }
        return (result, missing, restored);
    }
}
