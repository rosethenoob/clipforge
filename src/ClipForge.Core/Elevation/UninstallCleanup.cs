namespace ClipForge.Core.Elevation;

/// <summary>What ClipForge has to undo in Windows before its files are deleted.</summary>
/// <param name="AdministratorMode">Turn "run as administrator" off: the copy in Program Files and its scheduled tasks.</param>
/// <param name="StartWithWindows">Remove the entry that starts ClipForge at sign-in.</param>
public readonly record struct UninstallCleanup(bool AdministratorMode, bool StartWithWindows)
{
    /// <summary>
    /// Only what belongs to the copy being uninstalled. A portable ClipForge in another folder uses the same places in
    /// the registry, and has to keep working.
    /// </summary>
    /// <param name="startedFrom">The copy that turned administrator mode on, or null.</param>
    /// <param name="startsWithWindows">The program Windows starts at sign-in, or null.</param>
    public static UninstallCleanup For(string executable, string? startedFrom, string? startsWithWindows) =>
        new(IsSame(executable, startedFrom), IsSame(executable, startsWithWindows));

    private static bool IsSame(string executable, string? other) => string.Equals(executable, other, StringComparison.OrdinalIgnoreCase);
}
