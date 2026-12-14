using ClipForge.Core.Settings;

namespace ClipForge.Core.Storage;

/// <summary>What the policy knows about one library file.</summary>
/// <param name="IsBusy">In use or still needed, by an edit for example.</param>
/// <param name="IsLeftAlone">Not known to be ClipForge's own, and the user hasn't handed it over.</param>
public sealed record StorageCandidate(
    string Id,
    string Path,
    long SizeBytes,
    DateTime CreatedUtc,
    bool IsProtected,
    bool IsFavorite,
    bool IsBusy,
    bool IsLeftAlone = false);

public sealed record PlannedDeletion(StorageCandidate Candidate, string Reason);

public sealed record StoragePlan(
    IReadOnlyList<PlannedDeletion> Deletions,
    long BytesFreed,
    bool CanSatisfyPolicy,
    string? Warning);

/// <summary>
/// Decides which clips automatic cleanup may remove. Pure function: it never
/// touches the disk, so the same code produces the "dry run" preview shown to
/// the user and the real cleanup.
/// </summary>
/// <remarks>
/// SAFETY RULES (from the product spec, enforced here and unit-tested):
///  * protected (pinned) and favourite clips are never eligible;
///  * a file being recorded, finalised or edited (IsBusy) is never eligible;
///  * a file that may be the user's own (IsLeftAlone) is never eligible and
///    doesn't count toward the size limit. Counting it would be worse than
///    useless: 300 GB of someone's videos under a 100 GB limit would make
///    cleanup delete every clip it can and still be over;
///  * only files the database knows about are candidates: an unknown file is
///    not proof of anything, so it's left alone;
///  * oldest first, and only as much as needed to meet the limits.
/// </remarks>
public static class StoragePolicy
{
    private const long BytesPerGigabyte = 1024L * 1024 * 1024;

    public static StoragePlan Plan(
        IEnumerable<StorageCandidate> library,
        StorageSettings settings,
        long freeBytesOnLibraryDrive,
        DateTime nowUtc)
    {
        var all = library.ToList();
        var eligible = all
            .Where(MayDelete)
            .OrderBy(c => c.CreatedUtc)
            .ToList();
        var deletions = new List<PlannedDeletion>();
        var chosen = new HashSet<string>();

        void Delete(StorageCandidate candidate, string reason)
        {
            if (chosen.Add(candidate.Id))
                deletions.Add(new PlannedDeletion(candidate, reason));
        }

        // 1) Retention period.
        if (settings.RetentionDays > 0)
        {
            var cutoff = nowUtc.AddDays(-settings.RetentionDays);
            foreach (var candidate in eligible.Where(c => c.CreatedUtc < cutoff))
                Delete(candidate, $"Older than {settings.RetentionDays} days");
        }

        // 2) Library size cap.
        var librarySize = all.Where(c => !c.IsLeftAlone).Sum(c => c.SizeBytes) - deletions.Sum(d => d.Candidate.SizeBytes);
        var maxLibraryBytes = settings.MaxLibraryGigabytes * BytesPerGigabyte;
        if (maxLibraryBytes > 0)
        {
            foreach (var candidate in eligible)
            {
                if (librarySize <= maxLibraryBytes)
                    break;
                if (chosen.Contains(candidate.Id))
                    continue;
                Delete(candidate, $"Library is over {settings.MaxLibraryGigabytes} GB");
                librarySize -= candidate.SizeBytes;
            }
        }

        // 3) Minimum free space on the drive.
        var freed = deletions.Sum(d => d.Candidate.SizeBytes);
        var minFreeBytes = settings.MinFreeSpaceGigabytes * BytesPerGigabyte;
        foreach (var candidate in eligible)
        {
            if (freeBytesOnLibraryDrive + freed >= minFreeBytes)
                break;
            if (chosen.Contains(candidate.Id))
                continue;
            Delete(candidate, $"Less than {settings.MinFreeSpaceGigabytes} GB free");
            freed += candidate.SizeBytes;
        }

        var satisfied = freeBytesOnLibraryDrive + freed >= minFreeBytes &&
                        (maxLibraryBytes == 0 || librarySize <= maxLibraryBytes);
        return new StoragePlan(deletions, freed, satisfied, satisfied ? null : Warning(all.Count(c => c.IsLeftAlone)));
    }

    /// <summary>Whether cleanup may take this file at all. Asked when planning, and again right before deleting.</summary>
    public static bool MayDelete(StorageCandidate candidate) =>
        candidate is { IsProtected: false, IsFavorite: false, IsBusy: false, IsLeftAlone: false };

    private static string Warning(int leftAlone) =>
        "Cleanup can't free enough space without deleting clips you're keeping. Free up some space yourself or change the storage limits."
        + leftAlone switch
        {
            0 => "",
            1 => " It also leaves 1 file alone because ClipForge may not have made it. To let cleanup remove it, right-click it in the Library.",
            _ => $" It also leaves {leftAlone} files alone because ClipForge may not have made them. To let cleanup remove them, right-click them in the Library.",
        };
}
