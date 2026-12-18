using System.Text.RegularExpressions;
using ClipForge.Core.Settings;

namespace ClipForge.Core.Help;

/// <summary>Finds the keys in the guide's text, so the app can draw them as keys and show the user's own shortcuts.</summary>
public static partial class GuideKeys
{
    // "Home" and "End" are left out of the names on purpose where they could be something else: Home is also a page.
    private static readonly HashSet<string> Names = new(StringComparer.Ordinal)
    {
        "Ctrl", "Alt", "Shift", "Space", "Esc", "Enter", "Tab", "Delete", "Del", "End", "Insert", "PageUp", "PageDown",
        "plus", "minus", "←", "→", "↑", "↓", "+", "−", "-", "[", "]", "\\",
    };

    /// <summary>"Ctrl+Alt+F10" as its keys, or null if the text isn't a key or a key combination.</summary>
    public static IReadOnlyList<string>? Of(string text)
    {
        if (IsKey(text))
            return [text];
        var parts = text.Split('+');
        return parts.Length > 1 && parts[..^1].All(p => p is "Ctrl" or "Alt" or "Shift") && IsKey(parts[^1]) ? parts : null;
    }

    private static bool IsKey(string text) => Names.Contains(text) || SingleKey().IsMatch(text);

    /// <summary>A table cell such as "Ctrl+Z / Ctrl+Y" or "I / O, then X", cut into keys and the words between them.</summary>
    public static IReadOnlyList<(string Text, IReadOnlyList<string>? Keys)> Split(string cell) =>
        Between().Split(cell).Where(p => p.Length > 0).Select(p => (p, Of(p))).ToList();

    /// <summary>
    /// The guide is written with the shortcuts ClipForge starts with. This turns one of those into what the user has for
    /// the same action now: empty if they removed it, and the same text if it isn't one of ClipForge's shortcuts.
    /// </summary>
    public static string Current(string text, HotkeySettings mine)
    {
        var start = new HotkeySettings();
        foreach (var of in Actions)
        {
            if (of(start) == text)
                return of(mine);
        }
        return text;
    }

    private static readonly Func<HotkeySettings, string>[] Actions =
    [
        h => h.SaveReplay, h => h.ToggleReplay, h => h.ExtendReplay, h => h.Screenshot, h => h.Bookmark,
        h => h.ToggleRecording, h => h.ToggleOverlay, h => h.ToggleMic, h => h.ShareLastClip,
    ];

    [GeneratedRegex(@"^([A-Z0-9]|F([1-9]|1[0-9]|2[0-4]))$")]
    private static partial Regex SingleKey();

    // The capture group keeps the separators in the result.
    [GeneratedRegex(@"( / |, then |, | or )")]
    private static partial Regex Between();
}
