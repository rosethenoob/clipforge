using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using ClipForge.Core.Hotkeys;

namespace ClipForge.App.Services;

public enum HotkeyAction
{
    SaveReplay,
    SaveReplaySecond,
    ToggleReplay,
    ExtendReplay,
    Screenshot,
    Bookmark,
    ToggleRecording,
    ToggleOverlay,
    ToggleMic,
    ShareLastClip,
}

public sealed record HotkeyRegistrationProblem(HotkeyAction Action, string Gesture, string Message);

/// <summary>
/// System-wide shortcuts via RegisterHotKey on a hidden message-only window.
/// </summary>
/// <remarks>
/// WHY RegisterHotKey (not a low-level keyboard hook): it fires while a game
/// has focus, it never sees or swallows any other keystroke, and Windows
/// refuses duplicates so conflicts with other apps are detectable
/// (ERROR_HOTKEY_ALREADY_REGISTERED). It's also anti-cheat friendly: no hook
/// DLL, no input injection.
///
/// Auto-repeat is suppressed with MOD_NOREPEAT, plus a short per-action
/// debounce in case a keyboard sends separate presses very quickly.
///
/// THREADING: must be created on the UI thread; Pressed fires on it.
/// </remarks>
public sealed class HotkeyManager : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(400);

    private readonly HwndSource _window;
    private readonly Dictionary<int, HotkeyAction> _registered = [];
    private readonly Dictionary<HotkeyAction, DateTime> _lastFired = [];
    private int _nextId = 0x5100;

    public event Action<HotkeyAction>? Pressed;

    /// <summary>Shortcuts that are on right now (none while a shortcut box has focus).</summary>
    public int RegisteredCount => _registered.Count;

    public HotkeyManager()
    {
        // HWND_MESSAGE (-3) parent = message-only window: invisible, no taskbar entry.
        var parameters = new HwndSourceParameters("ClipForgeHotkeys") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0 };
        _window = new HwndSource(parameters);
        _window.AddHook(WndProc);
    }

    /// <summary>Replaces all registrations. Returns one entry per shortcut that couldn't be registered.</summary>
    public IReadOnlyList<HotkeyRegistrationProblem> Apply(IReadOnlyDictionary<HotkeyAction, string> bindings)
    {
        UnregisterAll();
        var problems = new List<HotkeyRegistrationProblem>();
        var seen = new Dictionary<HotkeyGesture, HotkeyAction>();

        foreach (var (action, text) in bindings)
        {
            if (string.IsNullOrWhiteSpace(text))
                continue; // unbound on purpose
            if (!HotkeyGesture.TryParse(text, out var gesture, out var error))
            {
                problems.Add(new HotkeyRegistrationProblem(action, text, error!));
                continue;
            }
            if (seen.TryGetValue(gesture!, out var other))
            {
                problems.Add(new HotkeyRegistrationProblem(action, text, $"Already used for {Describe(other)}."));
                continue;
            }
            seen[gesture!] = action;

            var id = _nextId++;
            if (NativeMethods.RegisterHotKey(_window.Handle, id, (uint)gesture!.Modifiers | NativeMethods.MOD_NOREPEAT, (uint)gesture.VirtualKey))
            {
                _registered[id] = action;
                continue;
            }
            var win32 = Marshal.GetLastWin32Error();
            problems.Add(new HotkeyRegistrationProblem(action, text, win32 == NativeMethods.ERROR_HOTKEY_ALREADY_REGISTERED
                ? "Another app is already using this shortcut."
                : "Windows didn't accept this shortcut."));
        }
        return problems;
    }

    public static string Describe(HotkeyAction action) => action switch
    {
        HotkeyAction.SaveReplay => "Save clip",
        HotkeyAction.SaveReplaySecond => "Save clip, second length",
        HotkeyAction.ToggleReplay => "Turn instant replay on/off",
        HotkeyAction.ExtendReplay => "Extend last clip",
        HotkeyAction.Screenshot => "Screenshot",
        HotkeyAction.Bookmark => "Bookmark",
        HotkeyAction.ToggleRecording => "Start/stop session recording",
        HotkeyAction.ToggleOverlay => "Show/hide overlay",
        HotkeyAction.ToggleMic => "Mute/unmute mic",
        HotkeyAction.ShareLastClip => "Copy last clip to share",
        _ => action.ToString(),
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != NativeMethods.WM_HOTKEY || !_registered.TryGetValue(wParam.ToInt32(), out var action))
            return IntPtr.Zero;
        handled = true;
        var now = DateTime.UtcNow;
        if (_lastFired.TryGetValue(action, out var last) && now - last < Debounce)
            return IntPtr.Zero;
        _lastFired[action] = now;
        Pressed?.Invoke(action);
        return IntPtr.Zero;
    }

    private void UnregisterAll()
    {
        foreach (var id in _registered.Keys)
            NativeMethods.UnregisterHotKey(_window.Handle, id);
        _registered.Clear();
    }

    public void Dispose()
    {
        UnregisterAll();
        _window.RemoveHook(WndProc);
        _window.Dispose();
    }
}
