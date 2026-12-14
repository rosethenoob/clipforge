using System;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace ClipForge.App.Services;

/// <summary>
/// "Start with Windows": a value under the current user's Run key. Needs no administrator rights and affects only
/// this Windows account.
/// </summary>
/// <remarks>
/// The registry is the only place this is stored. A copy in settings.json could disagree with it, and restoring a
/// backup on another PC would switch it on there unasked.
/// </remarks>
internal static class StartupRegistration
{
    /// <summary>Command-line switch: start in the notification area without opening the window.</summary>
    public const string HiddenSwitch = "--hidden";

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    /// <summary>Where Task Manager and Windows Settings keep their on/off switch for Run entries.</summary>
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "ClipForge";

    /// <param name="IsOn">Windows has an entry that starts ClipForge (this copy or another one).</param>
    /// <param name="Note">Something the user should know about it, or "".</param>
    public sealed record Status(bool IsOn, string Note);

    public static Status Read()
    {
        try
        {
            var registered = RegisteredExecutable();
            if (registered is null)
                return new Status(false, "");
            if (IsBlockedByWindows())
                return new Status(true, "Windows has this turned off. Turn ClipForge on under Startup apps in Task Manager.");
            return string.Equals(registered, AdministratorSetup.UsersExecutable, StringComparison.OrdinalIgnoreCase)
                ? new Status(true, "")
                : new Status(true, $"Windows starts another copy of ClipForge: {registered}. To start this one instead, turn this off and save, then turn it on again.");
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            return new Status(false, "");
        }
    }

    /// <exception cref="IOException">Windows refused the change (a company policy, for example).</exception>
    public static void Set(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on)
                key.SetValue(ValueName, Command());
            else
                key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            throw new IOException("Windows didn't allow the change.", ex);
        }
    }

    /// <summary>
    /// Points the entry at this copy if the one it names is gone, which happens when the ClipForge folder is moved.
    /// An entry for another copy that still exists is left alone.
    /// </summary>
    public static void RepairPath()
    {
        try
        {
            if (RegisteredExecutable() is { } registered && !File.Exists(registered))
                Set(true);
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            // It stays broken; Settings still shows it.
        }
    }

    private static string Command() => $"\"{AdministratorSetup.UsersExecutable}\" {HiddenSwitch}";

    /// <summary>The program in the entry, or null if there is none.</summary>
    public static string? RegisteredExecutable()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        if (key?.GetValue(ValueName) is not string command || command.Length == 0)
            return null;
        var end = command[0] == '"' ? command.IndexOf('"', 1) : -1;
        return end > 0 ? command[1..end] : command;
    }

    // Undocumented, so only read and never written: the first byte is even when the entry is allowed, odd when
    // the user turned it off.
    private static bool IsBlockedByWindows()
    {
        using var key = Registry.CurrentUser.OpenSubKey(ApprovedKey);
        return key?.GetValue(ValueName) is byte[] { Length: > 0 } state && (state[0] & 1) == 1;
    }
}
