namespace ClipForge.Core.Hotkeys;

/// <summary>
/// Controller buttons, with the values XInput reports them as (XINPUT_GAMEPAD wButtons), so a reading needs no
/// translation. The triggers are analog in XInput; they get two spare bits and count as pressed past halfway.
/// The engine reads every kind of controller through SDL and reports them in this layout (A is Cross, and so on).
/// </summary>
[Flags]
public enum ControllerButtons
{
    None = 0,
    DPadUp = 0x0001,
    DPadDown = 0x0002,
    DPadLeft = 0x0004,
    DPadRight = 0x0008,
    Menu = 0x0010,
    View = 0x0020,
    LeftStick = 0x0040,
    RightStick = 0x0080,
    LB = 0x0100,
    RB = 0x0200,
    A = 0x1000,
    B = 0x2000,
    X = 0x4000,
    Y = 0x8000,
    LT = 0x10000,
    RT = 0x20000,
    /// <summary>The PlayStation touchpad, pressed as a button.</summary>
    Touchpad = 0x40000,
}

/// <summary>
/// A controller shortcut: one button or several held together, written like a keyboard shortcut ("View+RB").
/// </summary>
public static class ControllerGesture
{
    // The order buttons are written in: shoulder and menu buttons first, like modifiers on a keyboard. Each button
    // has its Xbox name and its PlayStation name; either is read back, so a shortcut shows the names of the pad it
    // was recorded on.
    private static readonly (ControllerButtons Button, string Xbox, string PlayStation)[] Names =
    [
        (ControllerButtons.View, "View", "Share"), (ControllerButtons.Menu, "Menu", "Options"),
        (ControllerButtons.LB, "LB", "L1"), (ControllerButtons.RB, "RB", "R1"), (ControllerButtons.LT, "LT", "L2"), (ControllerButtons.RT, "RT", "R2"),
        (ControllerButtons.LeftStick, "Left stick", "L3"), (ControllerButtons.RightStick, "Right stick", "R3"),
        (ControllerButtons.Touchpad, "Touchpad", "Touchpad"),
        (ControllerButtons.DPadUp, "Up", "Up"), (ControllerButtons.DPadDown, "Down", "Down"), (ControllerButtons.DPadLeft, "Left", "Left"), (ControllerButtons.DPadRight, "Right", "Right"),
        (ControllerButtons.A, "A", "Cross"), (ControllerButtons.B, "B", "Circle"), (ControllerButtons.X, "X", "Square"), (ControllerButtons.Y, "Y", "Triangle"),
    ];

    /// <summary>More than this many buttons at once is hard to press and easy to hit by accident while mashing.</summary>
    public const int MaxButtons = 3;

    public static string Format(ControllerButtons buttons, bool playStation = false) =>
        string.Join("+", Names.Where(n => buttons.HasFlag(n.Button)).Select(n => playStation ? n.PlayStation : n.Xbox));

    /// <summary>Reads "View+RB"; case and spaces around "+" don't matter. Empty text is no shortcut.</summary>
    public static bool TryParse(string? text, out ControllerButtons buttons)
    {
        buttons = ControllerButtons.None;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var parts = text.Split('+', StringSplitOptions.TrimEntries); // an empty part ("View+") is a typo, not a shortcut
        foreach (var part in parts)
        {
            var match = Names.FirstOrDefault(n => string.Equals(n.Xbox, part, StringComparison.OrdinalIgnoreCase) ||
                                                 string.Equals(n.PlayStation, part, StringComparison.OrdinalIgnoreCase));
            if (match.Xbox is null)
                return false;
            buttons |= match.Button;
        }
        return Count(buttons) is > 0 and <= MaxButtons;
    }

    public static int Count(ControllerButtons buttons) => System.Numerics.BitOperations.PopCount((uint)buttons);
}

/// <summary>
/// Fires once each time a controller shortcut is pressed. Fed the buttons held on each poll.
/// </summary>
/// <remarks>
/// Other buttons may be held too: someone holding RT to shoot must still be able to save with one press. The
/// shortcut fires when its last button goes down, and again only after it's been let go, so holding it saves once.
/// </remarks>
public sealed class ControllerChordDetector(ControllerButtons gesture)
{
    private bool _wasDown;

    public bool Update(ControllerButtons held)
    {
        var down = gesture != ControllerButtons.None && (held & gesture) == gesture;
        var fired = down && !_wasDown;
        _wasDown = down;
        return fired;
    }
}

/// <summary>
/// Records a controller shortcut the way the keyboard box does: hold the buttons, let go, and what was held together
/// is the shortcut. Pressing one button alone gives a one-button shortcut.
/// </summary>
public sealed class ControllerGestureRecorder
{
    private ControllerButtons _held;

    /// <summary>The finished shortcut once every button is released, otherwise null.</summary>
    public ControllerButtons? Update(ControllerButtons held)
    {
        if (held != ControllerButtons.None)
        {
            _held |= held;
            return null;
        }
        if (_held == ControllerButtons.None)
            return null;
        var result = _held;
        _held = ControllerButtons.None;
        return result;
    }
}
