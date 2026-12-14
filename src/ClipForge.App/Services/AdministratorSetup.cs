using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Threading.Tasks;
using ClipForge.Core.Elevation;
using ClipForge.Core.Updates;
using Microsoft.Win32;

namespace ClipForge.App.Services;

/// <summary>
/// "Run as administrator" in Settings, General.
/// </summary>
/// <remarks>
/// ASKING EACH TIME restarts ClipForge through the Windows prompt.
///
/// WITHOUT ASKING needs a scheduled task, the one way Windows has to start something as administrator without a prompt.
/// Whatever file such a task starts, any program that can replace that file gets administrator rights. ClipForge usually
/// sits in a folder every program can write to, so the task never points there. One approved prompt copies ClipForge to
/// Program Files, which only administrators can change, and makes the tasks for that copy. Every launch then hands over
/// to it. Nothing else is different: settings, clips and the library are the same ones.
///
/// The choice is kept in the user's registry and not in settings.json, for the same reasons as Start with Windows.
/// </remarks>
internal static partial class AdministratorSetup
{
    /// <summary>Started as administrator to do one thing and quit. Followed by the user's SID.</summary>
    private const string InstallSwitch = "--set-up-administrator";
    private const string RemoveSwitch = "--remove-administrator";
    /// <summary>Run by the uninstaller (installer\ClipForge.iss) while the files are still there.</summary>
    private const string UninstallSwitch = "--uninstall";
    /// <summary>Followed by the id of a process that has to be gone before this one starts.</summary>
    private const string WaitSwitch = "--wait-for";

    private const string SettingsKey = @"Software\ClipForge";
    private const string ModeValue = "RunAsAdministrator";
    private const string OriginValue = "StartedFrom";
    private const string ExecutableName = "ClipForge.exe";
    /// <summary>Marks the folder as one this class made. Nothing without it is ever replaced or deleted.</summary>
    private const string Marker = ".clipforge-administrator-copy";
    /// <summary>Set while the folder waits to be deleted. Choosing administrator mode again takes it away.</summary>
    private const string Leaving = ".remove";
    private const int PromptDeclined = 1223; // ERROR_CANCELLED

    private enum HelperResult { Done, OtherAccount, FolderTaken, CopyFailed, TaskFailed }

    public static bool IsElevated { get; } = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    private static string UserSid => WindowsIdentity.GetCurrent().User!.Value;

    private static string ProtectedFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ClipForge");
    private static string ProtectedExecutable => Path.Combine(ProtectedFolder, ExecutableName);
    private static string ApplicationFolder => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    public static bool IsProtectedCopy => string.Equals(ApplicationFolder, ProtectedFolder, StringComparison.OrdinalIgnoreCase);
    private static bool IsPortable => File.Exists(Path.Combine(ApplicationFolder, "portable.txt"));
    /// <summary>Everything is in this folder, so a copy of it works on its own. Not so for a build from the source code.</summary>
    private static bool IsComplete => IsCompletePackage(ApplicationFolder);

    public static bool IsCompletePackage(string folder) => File.Exists(Path.Combine(folder, "tools", "ffmpeg.exe")) && Directory.Exists(Path.Combine(folder, "engine"));

    /// <summary>Why a choice can't be picked, or "" if it can.</summary>
    public static string WhyNot(AdministratorMode mode)
    {
        if (mode == AdministratorMode.Off)
            return "";
        // With a split token the account is an administrator whose programs normally run without those rights. Windows
        // reports neither that nor elevation for a standard account, which would need somebody else's password.
        if (!IsElevated && !HasSplitToken())
            return "Your Windows account isn't an administrator.";
        if (mode == AdministratorMode.AskEachTime)
            return "";
        if (IsPortable)
            return "This doesn't work in portable mode, because it needs a copy of ClipForge in Program Files.";
        return IsComplete || IsProtectedCopy ? "" : "This only works in the packaged version of ClipForge.";
    }

    // ---- The saved choice --------------------------------------------------

    public static AdministratorMode Mode
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(SettingsKey);
                return Enum.TryParse<AdministratorMode>(key?.GetValue(ModeValue) as string, out var mode) && Enum.IsDefined(mode) ? mode : AdministratorMode.Off;
            }
            catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
            {
                return AdministratorMode.Off;
            }
        }
    }

    private static void SaveMode(AdministratorMode mode)
    {
        if (mode == AdministratorMode.Off && !IsProtectedCopy)
        {
            Registry.CurrentUser.DeleteSubKeyTree(SettingsKey, throwOnMissingSubKey: false);
            return;
        }
        // The copy in Program Files still needs to know where the user's own one is, to restart it.
        using var key = Registry.CurrentUser.CreateSubKey(SettingsKey);
        key.SetValue(ModeValue, mode.ToString());
        if (!IsProtectedCopy)
            key.SetValue(OriginValue, Environment.ProcessPath!);
    }

    /// <summary>
    /// The copy the user installed, also while the one in Program Files is running. Start with Windows points here, so
    /// turning administrator mode off doesn't leave it pointing at a deleted file.
    /// </summary>
    public static string UsersExecutable
    {
        get
        {
            if (!IsProtectedCopy)
                return Environment.ProcessPath!;
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKey);
            return key?.GetValue(OriginValue) is string origin && File.Exists(origin) ? origin : Environment.ProcessPath!;
        }
    }

    // ---- Changing it (Settings) --------------------------------------------

    /// <summary>Switches to another choice. Windows asks for permission where that's needed.</summary>
    /// <exception cref="IOException">It didn't work; the message is for the user, and nothing has changed.</exception>
    public static async Task ChangeAsync(AdministratorMode mode)
    {
        var before = Mode;
        if (mode == before)
            return;
        if (WhyNot(mode) is { Length: > 0 } reason)
            throw new IOException(reason);
        try
        {
            if (mode == AdministratorMode.WithoutAsking)
                await RunHelperAsync(InstallSwitch);
            else if (before == AdministratorMode.WithoutAsking)
                await RunHelperAsync(RemoveSwitch);
            SaveMode(mode);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            throw new IOException("Windows didn't allow the change.", ex);
        }
    }

    private static async Task RunHelperAsync(string action)
    {
        HelperResult result;
        if (IsElevated)
        {
            result = await Task.Run(() => Help(action, UserSid));
        }
        else
        {
            try
            {
                using var helper = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{action} {UserSid}") { UseShellExecute = true, Verb = "runas" })
                    ?? throw new IOException("Windows didn't start the setup.");
                await helper.WaitForExitAsync();
                result = Enum.IsDefined((HelperResult)helper.ExitCode) ? (HelperResult)helper.ExitCode : HelperResult.CopyFailed;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == PromptDeclined)
            {
                throw new IOException("You chose No in the Windows prompt, so nothing was changed.", ex);
            }
        }
        if (result != HelperResult.Done)
        {
            throw new IOException(result switch
            {
                HelperResult.OtherAccount => "The Windows prompt was approved with a different account. ClipForge can only do this for an account that's an administrator itself.",
                HelperResult.FolderTaken => $"{ProtectedFolder} already exists, and ClipForge didn't make it. Move or rename that folder first.",
                HelperResult.CopyFailed => $"Couldn't write to {ProtectedFolder}. Check that there's about 600 MB free and that no other ClipForge is running.",
                _ => "Windows Task Scheduler didn't accept the change.",
            });
        }
    }

    // ---- Uninstalling ------------------------------------------------------

    public static bool IsUninstalling(string[] arguments) => arguments is [UninstallSwitch];

    /// <summary>
    /// Undoes what this copy set up in Windows outside its own folder. Settings, clips and the library aren't touched.
    /// Whatever fails, the uninstaller goes on, so this only says what stays behind.
    /// </summary>
    public static async Task CleanUpForUninstallAsync()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKey);
            var cleanup = UninstallCleanup.For(Environment.ProcessPath!, key?.GetValue(OriginValue) as string, StartupRegistration.RegisteredExecutable());
            if (cleanup.StartWithWindows)
                StartupRegistration.Set(false);
            if (cleanup.AdministratorMode)
            {
                await ChangeAsync(AdministratorMode.Off);
                ForgetOrigin();
            }
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            // Windows' own message box: no window or theme is loaded here.
            System.Windows.MessageBox.Show($"{ex.Message}\n\nClipForge will still be uninstalled, but part of it may stay in {ProtectedFolder}. "
                + "To remove that too, install ClipForge again, then uninstall it and choose Yes when Windows asks for permission.",
                "ClipForge", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
    }

    // ---- The helper, running as administrator ------------------------------

    /// <summary>Runs the helper if that's what this process was started for.</summary>
    /// <returns>The exit code, or null for a normal start.</returns>
    public static int? RunHelper(string[] arguments)
    {
        if (arguments is not [InstallSwitch or RemoveSwitch, var sid])
            return null;
        return IsElevated ? (int)Help(arguments[0], sid) : (int)HelperResult.TaskFailed;
    }

    private static HelperResult Help(string action, string sid)
    {
        // Approved by another account, the tasks and the copy would belong to somebody else.
        if (!string.Equals(sid, UserSid, StringComparison.Ordinal))
            return HelperResult.OtherAccount;
        if (action == RemoveSwitch)
            return Remove();
        if (!IsProtectedCopy && CopyToProgramFiles() is var copied and not HelperResult.Done)
            return copied;
        File.Delete(Path.Combine(ProtectedFolder, Leaving));
        return CreateTasks() ? HelperResult.Done : HelperResult.TaskFailed;
    }

    private static HelperResult CopyToProgramFiles()
    {
        if (Directory.Exists(ProtectedFolder) && !File.Exists(Path.Combine(ProtectedFolder, Marker)))
            return HelperResult.FolderTaken;
        // Built next to the old copy and swapped in at the end, so a full disk or a cancelled copy leaves the old one working.
        var fresh = ProtectedFolder + ".new";
        var old = ProtectedFolder + ".old";
        try
        {
            DeleteFolder(fresh);
            DeleteFolder(old);
            Directory.CreateDirectory(fresh); // takes over the permissions of Program Files, and so does every file in it
            File.WriteAllText(Path.Combine(fresh, Marker), "Made by ClipForge (Settings, General, Run as administrator).");
            // An update that's waiting there (FolderUpdate) isn't part of ClipForge yet.
            var waiting = Path.Combine(ApplicationFolder, FolderUpdate.WorkFolder) + Path.DirectorySeparatorChar;
            foreach (var file in Directory.EnumerateFiles(ApplicationFolder, "*", SearchOption.AllDirectories).Where(f => !f.StartsWith(waiting, StringComparison.OrdinalIgnoreCase)))
            {
                var target = Path.Combine(fresh, Path.GetRelativePath(ApplicationFolder, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            if (Directory.Exists(ProtectedFolder))
                Directory.Move(ProtectedFolder, old); // fails while it's running, with everything still in place
            Directory.Move(fresh, ProtectedFolder);
            DeleteFolder(old);
            return HelperResult.Done;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (!Directory.Exists(ProtectedFolder) && Directory.Exists(old))
                    Directory.Move(old, ProtectedFolder);
                DeleteFolder(fresh);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // The next try starts by clearing these.
            }
            return HelperResult.CopyFailed;
        }
    }

    private static void DeleteFolder(string folder)
    {
        if (!Directory.Exists(folder) || !File.Exists(Path.Combine(folder, Marker)))
            return;
        // The marker goes last. If a file is in use and this stops halfway, the next try still knows the folder is ours.
        foreach (var inside in Directory.EnumerateDirectories(folder))
            Directory.Delete(inside, recursive: true);
        foreach (var file in Directory.EnumerateFiles(folder).Where(f => Path.GetFileName(f) != Marker))
            File.Delete(file);
        Directory.Delete(folder, recursive: true);
    }

    private static HelperResult Remove()
    {
        if (!DeleteTasks(out var othersUseIt))
            return HelperResult.TaskFailed;
        // The copy stays while another Windows account still starts it, or when it's the only ClipForge left.
        if (othersUseIt || !File.Exists(Path.Combine(ProtectedFolder, Marker)) || (IsProtectedCopy && UsersExecutable == Environment.ProcessPath))
            return HelperResult.Done;
        // The copy can't delete itself while it runs. Windows PowerShell waits for it to quit and then does. The command
        // is made of fixed text and the Program Files path only, since it runs as administrator.
        File.WriteAllText(Path.Combine(ProtectedFolder, Leaving), "");
        static string Quoted(string path) => "'" + path.Replace("'", "''", StringComparison.Ordinal) + "'";
        var command = $"Get-Process ClipForge -ErrorAction SilentlyContinue | Where-Object {{ $_.Path -eq {Quoted(ProtectedExecutable)} }} | Wait-Process; Start-Sleep -Seconds 2; "
            + $"if (Test-Path -LiteralPath {Quoted(Path.Combine(ProtectedFolder, Leaving))}) {{ Remove-Item -LiteralPath {Quoted(ProtectedFolder)} -Recurse -Force }}";
        Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), ["-NoProfile", "-NonInteractive", "-Command", command])
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory, // not the folder being deleted
        })?.Dispose();
        return HelperResult.Done;
    }

    // ---- Task Scheduler ----------------------------------------------------

    private const int CreateOrUpdate = 6;
    private const int InteractiveToken = 3;

    private static dynamic ConnectScheduler()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
        service.Connect();
        return service;
    }

    private static bool CreateTasks()
    {
        try
        {
            var service = ConnectScheduler();
            dynamic folder;
            try
            {
                folder = service.GetFolder("\\" + AdministratorStart.TaskFolder);
            }
            catch (Exception ex) when (ex is COMException or IOException)
            {
                folder = service.GetFolder("\\").CreateFolder(AdministratorStart.TaskFolder);
            }
            // Administrators may change the tasks, this account may only look at them and run them.
            var access = $"D:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;FRFX;;;{UserSid})";
            foreach (var hidden in new[] { false, true })
            {
                folder.RegisterTask(AdministratorStart.TaskName(UserSid, hidden),
                    AdministratorStart.TaskXml(ProtectedExecutable, hidden ? StartupRegistration.HiddenSwitch : "", UserSid),
                    CreateOrUpdate, null, null, InteractiveToken, access);
            }
            return true;
        }
        catch (Exception ex) when (IsSchedulerProblem(ex))
        {
            return false;
        }
    }

    private static bool DeleteTasks(out bool othersUseIt)
    {
        othersUseIt = false;
        try
        {
            var service = ConnectScheduler();
            dynamic folder;
            try
            {
                folder = service.GetFolder("\\" + AdministratorStart.TaskFolder);
            }
            catch (Exception ex) when (ex is COMException or IOException)
            {
                return true; // no folder, no tasks
            }
            foreach (var hidden in new[] { false, true })
            {
                try
                {
                    folder.DeleteTask(AdministratorStart.TaskName(UserSid, hidden), 0);
                }
                catch (Exception ex) when (ex is FileNotFoundException)
                {
                    // Removed by hand already.
                }
            }
            othersUseIt = folder.GetTasks(0).Count > 0;
            if (!othersUseIt)
                service.GetFolder("\\").DeleteFolder(AdministratorStart.TaskFolder, 0);
            return true;
        }
        catch (Exception ex) when (IsSchedulerProblem(ex))
        {
            return false;
        }
    }

    private static bool RunTask(bool hidden)
    {
        try
        {
            NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY); // or its window opens behind everything else
            ConnectScheduler().GetFolder("\\" + AdministratorStart.TaskFolder).GetTask(AdministratorStart.TaskName(UserSid, hidden)).Run(null);
            return true;
        }
        catch (Exception ex) when (IsSchedulerProblem(ex))
        {
            return false;
        }
    }

    // .NET turns some COM error codes into its own exceptions: not found, access denied, bad argument.
    private static bool IsSchedulerProblem(Exception ex) =>
        ex is COMException or IOException or UnauthorizedAccessException or ArgumentException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    // ---- Starting ----------------------------------------------------------

    /// <summary>Waits for the process named after <see cref="WaitSwitch"/> when ClipForge is restarting itself.</summary>
    public static void WaitForPrevious(string[] arguments)
    {
        var index = Array.IndexOf(arguments, WaitSwitch);
        if (index < 0 || index + 1 >= arguments.Length || !int.TryParse(arguments[index + 1], out var id))
            return;
        try
        {
            using var previous = Process.GetProcessById(id);
            previous.WaitForExit(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Gone already, or Windows doesn't let us look at it. The check for a running copy follows anyway.
        }
    }

    /// <summary>Hands this launch over to an administrator copy if that's what the user chose.</summary>
    /// <param name="problem">Why it couldn't, for the user; ClipForge then runs normally. Otherwise "".</param>
    /// <returns>True if this process is done.</returns>
    public static bool HandOver(bool startHidden, out string problem)
    {
        problem = "";
        var mode = Mode;
        if (mode == AdministratorMode.Off && !IsProtectedCopy)
            ForgetOrigin();
        var isReady = File.Exists(ProtectedExecutable) && File.Exists(Path.Combine(ProtectedFolder, Marker));
        var step = AdministratorStart.Decide(mode, IsElevated, SingleInstance.IsRunning, startHidden, isReady, isReady && !IsProtectedCopy && IsComplete && IsNewerThanProtected());
        switch (step)
        {
            case LaunchStep.AskWindows:
                try
                {
                    // The other switch because an update that started this one may not have closed yet (UpdateInstaller).
                    Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{UpdateInstaller.UpdatedSwitch} {(startHidden ? StartupRegistration.HiddenSwitch : "")}") { UseShellExecute = true, Verb = "runas" })?.Dispose();
                    return true;
                }
                catch (Win32Exception)
                {
                    problem = "Running without administrator rights this time.";
                    return false;
                }
            case LaunchStep.OfferUpdate:
                if (Dialogs.Confirm("Update the administrator copy?",
                        "ClipForge runs as administrator from a copy in Program Files, and that copy is older than the one you just opened. Windows will ask for permission.",
                        "Update", cancel: "Not now"))
                {
                    try
                    {
                        Task.Run(() => RunHelperAsync(InstallSwitch)).GetAwaiter().GetResult();
                    }
                    catch (IOException ex)
                    {
                        Dialogs.Tell("The copy wasn't updated", ex.Message);
                    }
                }
                goto case LaunchStep.RunTask;
            case LaunchStep.RunTask:
                if (RunTask(startHidden))
                    return true;
                problem = "Couldn't start as administrator. Choose it again under Settings > General.";
                return false;
            default:
                if (step == LaunchStep.StartHere && mode == AdministratorMode.WithoutAsking && !IsElevated)
                    problem = "The administrator copy is missing. Choose it again under Settings > General.";
                return false;
        }
    }

    /// <summary>Clears what <see cref="SaveMode"/> left for the copy in Program Files when that one turned this off.</summary>
    private static void ForgetOrigin()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(SettingsKey, throwOnMissingSubKey: false);
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            // One unused value stays behind.
        }
    }

    // Copying keeps a file's date, so the two are equal right after a copy.
    private static bool IsNewerThanProtected() =>
        File.GetLastWriteTimeUtc(Path.Combine(ApplicationFolder, "ClipForge.dll")) > File.GetLastWriteTimeUtc(Path.Combine(ProtectedFolder, "ClipForge.dll")).AddSeconds(2);

    /// <summary>Starts ClipForge again, with normal rights, once this process has quit. The caller quits.</summary>
    public static bool StartAgain()
    {
        try
        {
            var arguments = $"{WaitSwitch} {Environment.ProcessId}";
            if (IsElevated)
                ShellOpen.StartFromDesktop(UsersExecutable, arguments);
            else
                Process.Start(new ProcessStartInfo(UsersExecutable, arguments) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or COMException or InvalidOperationException or InvalidCastException or IOException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return false;
        }
    }

    // ---- The account -------------------------------------------------------

    private const int TokenElevationType = 18;
    private const int TokenElevationTypeLimited = 3;

    private static bool HasSplitToken()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return GetTokenInformation(identity.Token, TokenElevationType, out var type, sizeof(int), out _) && type == TokenElevationTypeLimited;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(IntPtr token, int kind, out int value, int size, out int needed);
}
