using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;

namespace ClipForge.App.Services;

/// <summary>
/// Opens files, folders and web pages in other programs.
/// </summary>
/// <remarks>
/// A program started by one that runs as administrator gets administrator rights too, and a browser or video player has no
/// business with those. So while ClipForge runs as administrator, it asks the desktop's own Explorer, which doesn't, to
/// start them. If Explorer can't be reached nothing is opened: starting them directly is what this is here to prevent.
/// </remarks>
internal static class ShellOpen
{
    private static readonly Guid ShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private const int DesktopWindow = 8; // SWC_DESKTOP
    private const int NeedDispatch = 1; // SWFO_NEEDDISPATCH
    private const int ShowNormal = 1;

    private static string Explorer => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
    private static string RunDll => Path.Combine(Environment.SystemDirectory, "rundll32.exe");

    /// <summary>A file in its usual app, a folder in Explorer, or a web address in the browser.</summary>
    public static void Open(string target) => Start(target, "");

    public static void ChooseApp(string file) => Start(RunDll, $"shell32.dll,OpenAs_RunDLL {file}");

    /// <summary>Opens the folder with the file selected, or just the folder if the file is gone.</summary>
    public static void Reveal(string path)
    {
        if (File.Exists(path))
            Start(Explorer, $"/select,\"{path}\"");
        else if (Directory.Exists(Path.GetDirectoryName(path)))
            Start(Explorer, $"\"{Path.GetDirectoryName(path)}\"");
    }

    private static void Start(string file, string arguments)
    {
        try
        {
            if (AdministratorSetup.IsElevated)
                StartFromDesktop(file, arguments);
            else
                Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is Win32Exception or COMException or InvalidOperationException or InvalidCastException or RuntimeBinderException or FileNotFoundException)
        {
            Dialogs.Tell("Windows couldn't open it", ex.Message);
        }
    }

    /// <summary>Starts a program with the rights Explorer has, i.e. the user's normal ones.</summary>
    public static void StartFromDesktop(string file, string arguments)
    {
        // The desktop is one of Explorer's windows, and its Application object lives in Explorer's process. A
        // Shell.Application made here would run in ours, with our rights.
        dynamic windows = Activator.CreateInstance(Type.GetTypeFromCLSID(ShellWindows, throwOnError: true)!)!;
        dynamic desktop = windows.FindWindowSW(0, 0, DesktopWindow, out int _, NeedDispatch)
            ?? throw new InvalidOperationException("Windows Explorer isn't running.");
        desktop.Document.Application.ShellExecute(file, arguments, "", "", ShowNormal);
    }
}
