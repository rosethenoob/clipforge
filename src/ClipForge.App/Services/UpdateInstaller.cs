using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ClipForge.App.Themes;
using ClipForge.App.Views;
using ClipForge.Core;
using ClipForge.Core.Settings;
using ClipForge.Core.Updates;
using Microsoft.Win32;

namespace ClipForge.App.Services;

/// <summary>The copy of ClipForge that an update replaces.</summary>
/// <param name="CanUpdate">False for a build from the source code and for a folder ClipForge can't write to. The user downloads the new version then.</param>
/// <param name="Version">Its version. Newer than the running one if an administrator copy is running and it hasn't been updated yet.</param>
internal sealed record UpdateTarget(bool CanUpdate, string Folder, Version Version)
{
    public static Version RunningVersion { get; } = ThreeParts(typeof(UpdateTarget).Assembly.GetName().Version!);

    /// <summary>The user's own copy, also while the one in Program Files is running: that one is only ever a copy of it.</summary>
    public static UpdateTarget Find()
    {
        var executable = AdministratorSetup.UsersExecutable;
        var folder = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(executable)!);
        if (string.Equals(executable, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            return new UpdateTarget(!AdministratorSetup.IsProtectedCopy && IsReplaceable(folder), folder, RunningVersion);
        return new UpdateTarget(IsReplaceable(folder), folder, Version.TryParse(FileVersionInfo.GetVersionInfo(executable).FileVersion, out var version) ? ThreeParts(version) : RunningVersion);
    }

    private static Version ThreeParts(Version version) => new(version.Major, version.Minor, version.Build);

    private static bool IsReplaceable(string folder) => AdministratorSetup.IsCompletePackage(folder) && CanWrite(folder);

    /// <summary>The update runs with normal rights, so a folder that needs more is left alone.</summary>
    private static bool CanWrite(string folder)
    {
        if (new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.Windows }
            .Any(f => folder.StartsWith(Environment.GetFolderPath(f) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            return false;
        try
        {
            using var probe = new FileStream(Path.Combine(folder, $".write-test-{Environment.ProcessId}"), FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>
/// Starts the installation of a downloaded update, and does it.
/// </summary>
/// <remarks>
/// A program can't replace its own files while it runs. The new ClipForge does it, running from the place it was unpacked to: it
/// waits for this process to end, replaces the files (<see cref="FolderUpdate"/>) and opens ClipForge.
///
/// RIGHTS: it always runs with normal rights, even if ClipForge has administrator rights. Any program of this user can
/// change files in the folders involved, and must not be able to use an update to become administrator.
///
/// ONE TRY: the attempt is written down before it starts. A version that breaks on this PC would otherwise be installed
/// again at every start, and ClipForge would never open.
/// </remarks>
internal static class UpdateInstaller
{
    /// <summary>Followed by the id of the process to wait for, and the folder to update.</summary>
    private const string ApplySwitch = "--apply-update";
    /// <summary>ClipForge was opened by the program that just updated it, which may still be closing.</summary>
    public const string UpdatedSwitch = "--updated";
    /// <summary>Held while files are being replaced. installer\ClipForge.iss has the same name, so Setup waits too.</summary>
    private const string UpdatingName = @"Local\ClipForge.Updating";
    private static readonly TimeSpan QuitTimeout = TimeSpan.FromMinutes(1);
    private const string UninstallList = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    // ---- The ClipForge that's being replaced -------------------------------

    /// <summary>
    /// Keeps a ClipForge that's opened in the middle of an update from running, since its open files would break the
    /// update. Nobody has to open it again: the update does that when it's done.
    /// </summary>
    /// <returns>True if this process has to quit.</returns>
    public static bool IsInTheWay(string[] arguments)
    {
        if (arguments.Contains(UpdatedSwitch, StringComparer.OrdinalIgnoreCase) || !IsUpdating())
            return false;
        if (!AdministratorSetup.IsProtectedCopy)
            return true;
        // This copy's own files aren't touched. It was started by the updated one, and only has to let that finish.
        var giveUp = DateTime.UtcNow + QuitTimeout;
        while (IsUpdating() && DateTime.UtcNow < giveUp)
            Thread.Sleep(200);
        return false;
    }

    private static bool IsUpdating()
    {
        try
        {
            if (!Mutex.TryOpenExisting(UpdatingName, out var updating))
                return false;
            updating.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Installs an update that's waiting, before anything of ClipForge has started.</summary>
    /// <returns>True if the installation is running and this process has to quit.</returns>
    public static bool InstallWaiting(bool hidden)
    {
        if (AdministratorSetup.IsProtectedCopy || SingleInstance.IsRunning)
            return false;
        var paths = AppPaths.Resolve(AppContext.BaseDirectory);
        var store = new UpdateStateStore(paths.UpdateDirectory);
        var state = store.Load();
        if (state.ReadyVersion.Length == 0)
            return false; // nearly every start ends here, so it costs one small file
        try
        {
            var update = UpdateManifest.Read(state.Release, UpdateService.PublicKey);
            var mode = new SettingsStore(paths.SettingsFile).Load().Settings.Updates.Mode;
            return update.Version > UpdateTarget.RunningVersion && UpdatePolicy.MayInstall(mode, state, update.Version)
                && Start(paths, store, state, update, UpdateTarget.Find(), hidden);
        }
        catch (Exception ex) when (ex is UpdateException or IOException or UnauthorizedAccessException)
        {
            AppServices.Log(paths.LogDirectory, "The waiting update wasn't installed: " + ex);
            return false;
        }
    }

    /// <summary>Starts the installation. The caller quits; the installation waits for that.</summary>
    /// <returns>False if it didn't start. The state on disk then says why this update isn't ready anymore.</returns>
    public static bool Start(AppPaths paths, UpdateStateStore store, UpdateState state, UpdateManifest update, UpdateTarget target, bool hidden)
    {
        var program = Path.Combine(FolderUpdate.UnpackedFolder(target.Folder), "ClipForge.exe");
        var arguments = $"{ApplySwitch} {Environment.ProcessId} \"{target.Folder}\"{(hidden ? " " + StartupRegistration.HiddenSwitch : "")}";
        // It may have been downloaded days ago.
        var isIntact = target.CanUpdate && CanStart(target.Folder, update.VersionText);
        if (!isIntact)
        {
            AppServices.Log(paths.LogDirectory, $"The downloaded update {update.VersionText} is gone or changed, so it has to be downloaded again.");
            store.Save(state with { ReadyVersion = "", AskedFor = false });
            return false;
        }
        store.Save(state with { ReadyVersion = "", AskedFor = false, AttemptedVersion = update.VersionText });
        AppServices.Log(paths.LogDirectory, $"Updating to {update.VersionText}.");
        try
        {
            if (AdministratorSetup.IsElevated)
                ShellOpen.StartFromDesktop(program, arguments);
            else
                Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or COMException or InvalidOperationException or InvalidCastException or IOException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            AppServices.Log(paths.LogDirectory, "The update didn't start: " + ex.Message);
            return false;
        }
    }

    private static bool CanStart(string folder, string version)
    {
        try
        {
            return FolderUpdate.CanStart(folder, version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    // ---- The new ClipForge, running from the folder it was unpacked to -----

    public static bool IsHelper(string[] arguments) => arguments is [ApplySwitch, ..];

    /// <summary>Updates the folder and opens the ClipForge in it, the new one or, if that didn't work, the old one.</summary>
    public static async Task RunHelperAsync(string[] arguments)
    {
        if (arguments is not [ApplySwitch, var idText, var folder, ..] || !int.TryParse(idText, out var id))
            return;
        // Only the folder this copy was unpacked in. The switch must not be a way to write ClipForge over any folder.
        if (!string.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), Path.GetFullPath(FolderUpdate.UnpackedFolder(folder)), StringComparison.OrdinalIgnoreCase))
            return;
        var log = AppPaths.Resolve(folder).LogDirectory;
        var hidden = arguments.Contains(StartupRegistration.HiddenSwitch, StringComparer.OrdinalIgnoreCase);
        using var updating = new Mutex(false, UpdatingName);
        Window? window = null;
        if (!hidden)
        {
            ThemeManager.Apply(simple: false, Core.Appearance.Themes.Dark);
            window = new UpdateProgressWindow();
            window.Show();
        }
        try
        {
            await WaitForExitAsync(id);
            if (SingleInstance.IsRunning)
                throw new IOException("ClipForge is still running.");
            await Task.Run(() => FolderUpdate.Apply(folder));
            NoteInstalledVersion(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppServices.Log(log, "The update wasn't installed, and the old version was put back: " + ex);
        }
        window?.Close();
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(folder, "ClipForge.exe"), UpdatedSwitch + (hidden ? " " + StartupRegistration.HiddenSwitch : ""))
            {
                UseShellExecute = true,
                WorkingDirectory = folder, // not the unpacked folder, which gets deleted
            })?.Dispose();
        }
        catch (Win32Exception ex)
        {
            AppServices.Log(log, "ClipForge didn't open after the update: " + ex.Message);
        }
    }

    /// <summary>Windows' app list shows the version that Setup wrote there. Setup had no part in this update, so it would stay the old one.</summary>
    private static void NoteInstalledVersion(string folder)
    {
        try
        {
            using var list = Registry.CurrentUser.OpenSubKey(UninstallList);
            // Inno Setup's entries end like this. The folder tells this copy's from any other.
            foreach (var name in list?.GetSubKeyNames().Where(n => n.EndsWith("_is1", StringComparison.Ordinal)) ?? [])
            {
                using var entry = list!.OpenSubKey(name);
                if (entry?.GetValue("InstallLocation") is not string location
                    || !string.Equals(Path.TrimEndingDirectorySeparator(location), Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase))
                    continue;
                using var writable = Registry.CurrentUser.OpenSubKey($@"{UninstallList}\{name}", writable: true);
                var version = UpdateTarget.RunningVersion; // this process is the new version
                writable?.SetValue("DisplayVersion", version.ToString(3));
                writable?.SetValue("MajorVersion", version.Major, RegistryValueKind.DWord);
                writable?.SetValue("MinorVersion", version.Minor, RegistryValueKind.DWord);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            AppServices.Log(AppPaths.Resolve(folder).LogDirectory, "The version in Windows' app list wasn't changed: " + ex.Message);
        }
    }

    private static async Task WaitForExitAsync(int id)
    {
        try
        {
            using var previous = Process.GetProcessById(id);
            using var timeout = new CancellationTokenSource(QuitTimeout);
            await previous.WaitForExitAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or OperationCanceledException)
        {
            // Gone already, or not ours to look at. The check for a running ClipForge follows.
        }
    }
}
