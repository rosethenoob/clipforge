namespace ClipForge.Core.Hotkeys;

[Flags]
public enum HotkeyModifiers
{
    None = 0,
    Alt = 0x0001,     // MOD_ALT
    Control = 0x0002, // MOD_CONTROL
    Shift = 0x0004,   // MOD_SHIFT
    Windows = 0x0008, // MOD_WIN
}

/// <summary>
/// A global shortcut like "Ctrl+Alt+F10", stored as text in settings and
/// converted to RegisterHotKey's (modifiers, virtual-key) pair.
/// </summary>
/// <remarks>
/// Modifier values are the Win32 MOD_* constants so they can be passed to
/// RegisterHotKey unchanged. A gesture must have a non-modifier key.
/// A key on its own (e.g. "End") is allowed because some players want a
/// one-key clip button, but <see cref="Warning"/> explains the cost:
/// RegisterHotKey swallows the key system-wide, so games and other apps
/// stop receiving it while ClipForge runs.
/// </remarks>
public sealed record HotkeyGesture(HotkeyModifiers Modifiers, int VirtualKey)
{
    private static readonly Dictionary<string, int> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Space"] = 0x20, ["PageUp"] = 0x21, ["PageDown"] = 0x22, ["End"] = 0x23, ["Home"] = 0x24,
        ["Insert"] = 0x2D, ["Delete"] = 0x2E, ["PrintScreen"] = 0x2C, ["Pause"] = 0x13, ["ScrollLock"] = 0x91,
        ["Num0"] = 0x60, ["Num1"] = 0x61, ["Num2"] = 0x62, ["Num3"] = 0x63, ["Num4"] = 0x64,
        ["Num5"] = 0x65, ["Num6"] = 0x66, ["Num7"] = 0x67, ["Num8"] = 0x68, ["Num9"] = 0x69,
    };

    public static bool TryParse(string? text, out HotkeyGesture? gesture, out string? error)
    {
        gesture = null;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Shortcut is empty.";
            return false;
        }

        var modifiers = HotkeyModifiers.None;
        int? key = null;
        foreach (var rawPart in text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (rawPart.ToLowerInvariant())
            {
                case "ctrl" or "control": modifiers |= HotkeyModifiers.Control; continue;
                case "alt": modifiers |= HotkeyModifiers.Alt; continue;
                case "shift": modifiers |= HotkeyModifiers.Shift; continue;
                case "win" or "windows": modifiers |= HotkeyModifiers.Windows; continue;
            }
            if (key is not null)
            {
                error = "A shortcut can only have one main key.";
                return false;
            }
            key = ParseKey(rawPart);
            if (key is null)
            {
                error = $"\"{rawPart}\" isn't a key ClipForge recognises.";
                return false;
            }
        }

        if (key is null)
        {
            error = "Add a main key, not just Ctrl/Alt/Shift.";
            return false;
        }
        gesture = new HotkeyGesture(modifiers, key.Value);
        return true;
    }

    /// <summary>
    /// A heads-up for a key with no Ctrl/Alt/Shift/Win, or null. Not an error:
    /// the user may really want it (the shortcut still works), they just need
    /// to know the key stops reaching everything else.
    /// </summary>
    public string? Warning
    {
        get
        {
            if (Modifiers != HotkeyModifiers.None)
                return null;
            var name = KeyName(VirtualKey);
            return VirtualKey is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A or 0x20
                ? $"{name} on its own works, but you won't be able to type {name} anywhere while ClipForge is running. Add Ctrl, Alt or Shift if you need it."
                : $"{name} on its own works, but games and other apps won't get {name} while ClipForge is running. Add Ctrl, Alt or Shift if you need it elsewhere.";
        }
    }

    public override string ToString()
    {
        var parts = new List<string>(5);
        if (Modifiers.HasFlag(HotkeyModifiers.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(HotkeyModifiers.Windows)) parts.Add("Win");
        parts.Add(KeyName(VirtualKey));
        return string.Join('+', parts);
    }

    public static string KeyName(int virtualKey)
    {
        if (virtualKey is >= 0x70 and <= 0x87)
            return "F" + (virtualKey - 0x6F);
        if (virtualKey is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A)
            return ((char)virtualKey).ToString();
        foreach (var (name, code) in NamedKeys)
        {
            if (code == virtualKey)
                return name;
        }
        return $"Key{virtualKey:X2}";
    }

    private static int? ParseKey(string part)
    {
        if (part.Length == 1 && char.IsAsciiLetterOrDigit(part[0]))
            return char.ToUpperInvariant(part[0]);
        if (part.Length is 2 or 3 && (part[0] is 'F' or 'f') && int.TryParse(part.AsSpan(1), out var number) && number is >= 1 and <= 24)
            return 0x6F + number;
        if (NamedKeys.TryGetValue(part, out var named))
            return named;
        if (part.StartsWith("Key", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(part.AsSpan(3), System.Globalization.NumberStyles.HexNumber, null, out var raw))
            return raw;
        return null;
    }
}
