using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ClipForge.Core.Library;
using ClipForge.Core.Storage;

namespace ClipForge.App.Services;

/// <summary>
/// Runs once a minute: enforces the user's storage policy and protects
/// recordings when the drive gets critically full.
/// </summary>
/// <remarks>
/// SAFETY (see StoragePolicy for the selection rules):
///  * automatic deletion only happens if the user turned cleanup on;
///  * which files may go is decided, and checked again, by ClipLibrary;
///  * below <see cref="CriticalFreeBytes"/> a running session recording is
///    stopped (finalised) rather than deleting more files: protecting what's
///    already recorded beats squeezing out a few more minutes.
/// </remarks>
internal static class StorageGuard
{
    private const long CriticalFreeBytes = 1L * 1024 * 1024 * 1024;
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(30);
    private static DateTime _lastWarningUtc = DateTime.MinValue;
    private static int _running;

    public static async Task RunAsync(AppServices services, ClipActions actions)
    {
        if (System.Threading.Interlocked.Exchange(ref _running, 1) == 1)
            return; // previous pass still going
        try
        {
            var root = services.LibraryRoot;
            var free = FreeBytes(root);
            if (free is null)
                return;

            if (free < CriticalFreeBytes && actions.IsRecording)
            {
                await actions.ToggleRecordingAsync();
                services.Clips.LogActivity("storage", "Stopped the session recording because the drive is almost full.");
                Warn(actions, "Your drive is almost full, so the recording was stopped and saved.");
                return;
            }

            var settings = services.Settings.Storage;
            var plan = await Task.Run(() => services.Library.PlanCleanup(root, settings, free.Value, DateTime.UtcNow));
            if (plan.Deletions.Count == 0)
            {
                if (plan.Warning is { } warning)
                    Warn(actions, warning);
                return;
            }
            var moves = settings.ArchiveRoot.Length > 0;
            if (!settings.AutoCleanupEnabled)
            {
                Warn(actions, $"Storage is over your limits. Automatic cleanup is off, so nothing was {(moves ? "moved" : "deleted")}. {plan.Deletions.Count} old {(plan.Deletions.Count == 1 ? "clip" : "clips")} could be {(moves ? "moved" : "removed")}.");
                return;
            }

            var removed = await Task.Run(() => services.Library.CleanUp(plan, root, settings.ArchiveRoot));
            if (removed > 0)
            {
                services.NotifyLibraryChanged();
                var done = moves ? $"moved {removed} old {(removed == 1 ? "clip" : "clips")} to {settings.ArchiveRoot}" : $"removed {removed} old {(removed == 1 ? "clip" : "clips")}";
                Warn(actions, $"Storage cleanup {done}. See Diagnostics for the list.{(plan.Warning is null ? "" : " " + plan.Warning)}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            // Nobody awaits this, so without a log entry cleanup would just seem not to work. The next pass tries again.
            services.Clips.LogActivity("cleanup", "Storage check skipped: " + ex.Message);
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _running, 0);
        }
    }

    /// <summary>Dry run for the Settings screen: what would cleanup delete right now?</summary>
    public static StoragePlan Preview(AppServices services)
    {
        var root = services.LibraryRoot;
        return services.Library.PlanCleanup(root, services.Settings.Storage, FreeBytes(root) ?? long.MaxValue, DateTime.UtcNow);
    }

    /// <summary>Free space on the clips drive, or null if it can't be read (unplugged drive, bad path).</summary>
    public static long? FreeBytes(string root)
    {
        try
        {
            Directory.CreateDirectory(root);
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void Warn(ClipActions actions, string message)
    {
        if (DateTime.UtcNow - _lastWarningUtc < WarningInterval)
            return;
        _lastWarningUtc = DateTime.UtcNow;
        actions.Report(message, ToastKind.Warning);
    }
}
