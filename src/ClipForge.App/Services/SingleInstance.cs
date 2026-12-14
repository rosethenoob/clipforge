using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace ClipForge.App.Services;

/// <summary>
/// Makes sure only one ClipForge runs per Windows session, and lets a second launch bring up the first one's window.
/// Two would fight over shortcuts, the capture hook and the database.
/// </summary>
/// <remarks>
/// Made with the Windows calls instead of .NET's Mutex because of administrator mode. Windows keeps normal programs from
/// touching what an administrator program made, so a normal launch couldn't see or signal a copy that runs as
/// administrator. The security settings here open exactly these two objects to the same user's normal programs. All
/// anyone can do with them is ask for the window.
/// </remarks>
internal sealed partial class SingleInstance : IDisposable
{
    private const string RunningName = @"Local\ClipForge.SingleInstance";
    private const string ShowName = @"Local\ClipForge.ShowWindow";
    private const int ErrorAlreadyExists = 183;
    private const uint SddlRevision = 1;
    private const uint Synchronize = 0x00100000;

    private readonly SafeWaitHandle _running;
    private readonly EventWaitHandle _show;

    private SingleInstance(SafeWaitHandle running, EventWaitHandle show) => (_running, _show) = (running, show);

    public static bool IsRunning
    {
        get
        {
            using var handle = OpenMutex(Synchronize, false, RunningName);
            return !handle.IsInvalid;
        }
    }

    /// <summary>Null if ClipForge is running already.</summary>
    public static SingleInstance? TryStart()
    {
        var user = WindowsIdentity.GetCurrent().User!.Value;
        // This user and Windows itself. The last part marks them as usable from medium integrity, where normal programs run.
        var sddl = $"D:(A;;GA;;;{user})(A;;GA;;;SY)S:(ML;;NW;;;ME)";
        if (!ConvertStringSecurityDescriptor(sddl, SddlRevision, out var descriptor, IntPtr.Zero))
            throw new Win32Exception();
        try
        {
            var security = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            var running = CreateMutex(ref security, false, RunningName);
            if (running.IsInvalid || Marshal.GetLastPInvokeError() == ErrorAlreadyExists)
            {
                running.Dispose();
                return null;
            }
            // Made right away: a second launch while this one is still starting leaves its request here until the window exists.
            var show = CreateEvent(ref security, false, false, ShowName);
            if (show.IsInvalid)
                throw new Win32Exception();
            return new SingleInstance(running, new EventWaitHandle(false, EventResetMode.AutoReset) { SafeWaitHandle = show });
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    /// <summary>Calls back on a pool thread every time another launch asks for the window.</summary>
    public void OnShowRequested(Action show) =>
        ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => show(), null, Timeout.Infinite, executeOnlyOnce: false);

    /// <summary>Second launch: hands over to the copy that's running.</summary>
    public static bool AskRunningCopyToShow()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(ShowName, out var show))
                return false;
            using (show)
            {
                // Windows lets only the app the user just started take the foreground; pass that on.
                NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
                return show.Set();
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _show.Dispose();
        _running.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        public int InheritHandle;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateMutexW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeWaitHandle CreateMutex(ref SecurityAttributes security, [MarshalAs(UnmanagedType.Bool)] bool initialOwner, string name);

    [LibraryImport("kernel32.dll", EntryPoint = "OpenMutexW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeWaitHandle OpenMutex(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, string name);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeWaitHandle CreateEvent(ref SecurityAttributes security, [MarshalAs(UnmanagedType.Bool)] bool manualReset,
        [MarshalAs(UnmanagedType.Bool)] bool initialState, string name);

    [LibraryImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertStringSecurityDescriptor(string text, uint revision, out IntPtr descriptor, IntPtr size);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr memory);
}
