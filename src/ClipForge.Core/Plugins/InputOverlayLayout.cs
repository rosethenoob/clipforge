using System.Text.Json;

namespace ClipForge.Core.Plugins;

/// <summary>Values of "type" in an Input Overlay layout file.</summary>
public enum OverlayElementType
{
    Texture = 0,
    Key = 1,
    GamepadButton = 2,
    MouseButton = 3,
    MouseWheel = 4,
    AnalogStick = 5,
    Trigger = 6,
    GamepadId = 7,
    Dpad = 8,
    MouseMovement = 9,
}

/// <summary>One part of an overlay: where it goes (X, Y) and its rectangle in the preset's image (U, V, Width, Height).</summary>
public sealed record OverlayElement(
    OverlayElementType Type, double X, double Y, int U, int V, int Width, int Height,
    int Code = 0, int Side = 0, int Radius = 0, int Direction = 0, bool TriggerIsButton = false, bool MouseArrow = false);

/// <summary>
/// A layout file of the Input Overlay plugin, read from JSON.
/// </summary>
/// <remarks>
/// The app reads these files, not the engine: it needs them anyway to list
/// presets and draw thumbnails, and libobs's JSON reader drops arrays of plain
/// numbers, which "pos" and "mapping" are.
/// </remarks>
public sealed record InputOverlayLayout(int Width, int Height, IReadOnlyList<OverlayElement> Elements)
{
    private const int CurrentVersion = 508;
    private const int MaxSize = 8192;
    // Old controller codes are this number plus the button, and the button numbers never changed.
    private const int LegacyGamepadMask = 0xEC00;

    /// <summary>Presets this small are pixel art, which smoothing would turn to mush when enlarged.</summary>
    private const int PixelArtMaxSize = 160;

    public bool UsesGamepad => Elements.Any(e => e.Type is OverlayElementType.GamepadButton or OverlayElementType.AnalogStick
        or OverlayElementType.Trigger or OverlayElementType.GamepadId or OverlayElementType.Dpad);

    public bool UsesMouse => Elements.Any(e => e.Type is OverlayElementType.MouseButton or OverlayElementType.MouseWheel
        or OverlayElementType.MouseMovement);

    public bool UsesMouseMovement => Elements.Any(e => e.Type == OverlayElementType.MouseMovement);

    public bool UsesKeyboard => Elements.Any(e => e.Type == OverlayElementType.Key);

    public bool IsPixelArt => Math.Max(Width, Height) <= PixelArtMaxSize;

    // The plugin's layout editor rounds up: two of its own presets reach one pixel past their image.
    private const int ImageSizeTolerance = 2;

    /// <summary>The smallest image that contains every element's normal (not pressed) picture.</summary>
    public (int Width, int Height) RequiredImageSize =>
        (Elements.Max(e => e.U + e.Width) - ImageSizeTolerance, Elements.Max(e => e.V + e.Height) - ImageSizeTolerance);

    /// <exception cref="FormatException">The file isn't a usable layout.</exception>
    public static InputOverlayLayout Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = document.RootElement;
            var width = Int(root, "overlay_width");
            var height = Int(root, "overlay_height");
            if (width is < 1 or > MaxSize || height is < 1 or > MaxSize)
                throw new FormatException($"The layout's size ({width} × {height}) isn't usable.");
            var isOld = Int(root, "version") < CurrentVersion;
            var elements = root.TryGetProperty("elements", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(item => ParseElement(item, isOld)).OfType<OverlayElement>().ToList()
                : [];
            if (elements.Count == 0)
                throw new FormatException("The layout has no elements.");
            return new InputOverlayLayout(width, height, elements);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or OverflowException)
        {
            throw new FormatException("This isn't an Input Overlay layout file.", ex);
        }
    }

    /// <summary>Returns null for parts that can't be drawn: unknown types, missing or negative rectangles.</summary>
    private static OverlayElement? ParseElement(JsonElement item, bool isOld)
    {
        var type = Int(item, "type", -1);
        if (!Enum.IsDefined((OverlayElementType)type) || Numbers(item, "pos", 2) is not { } position || Numbers(item, "mapping", 4) is not { } mapping)
            return null;
        if (mapping.Any(n => n is < 0 or > MaxSize) || mapping[2] < 1 || mapping[3] < 1)
            return null;

        var code = Int(item, "code");
        if (type == (int)OverlayElementType.Key && isOld)
            code = LegacyKeyCodes.Convert(code);
        else if (type == (int)OverlayElementType.GamepadButton && (code & 0xFF00) == LegacyGamepadMask)
            code &= 0xFF;

        return new OverlayElement((OverlayElementType)type, position[0], position[1],
            (int)mapping[0], (int)mapping[1], (int)mapping[2], (int)mapping[3],
            code, Int(item, "side"),
            type == (int)OverlayElementType.MouseMovement ? Int(item, "mouse_radius") : Int(item, "stick_radius"),
            Int(item, "direction"), Bool(item, "trigger_mode"), Int(item, "mouse_type") == 1);
    }

    private static int Int(JsonElement item, string name, int fallback = 0) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? (int)value.GetDouble() : fallback;

    private static bool Bool(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static double[]? Numbers(JsonElement item, string name, int count)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < count)
            return null;
        return value.EnumerateArray().Take(count).Select(n => n.GetDouble()).ToArray();
    }
}

/// <summary>
/// Keyboard codes of layouts older than version 508 to the current ones. The old
/// ones are PC scan codes (set 1), and keys of the extended block have a prefix.
/// Media keys are left out: the engine doesn't read them.
/// </summary>
internal static class LegacyKeyCodes
{
    private const int Extended = 0x0E00;
    // The arrow keys were stored with a prefix of their own.
    private const int ExtendedArrow = 0xE000;

    private static readonly Dictionary<int, int> Codes = Build();

    /// <summary>0, which no key uses, for a code that isn't known.</summary>
    public static int Convert(int code) => Codes.GetValueOrDefault(code);

    // Scan codes follow the rows of the keyboard, so each line is the first key's scan code and then the
    // current code of every key from there on.
    private static Dictionary<int, int> Build()
    {
        var codes = new Dictionary<int, int>();
        void Row(int firstScanCode, params int[] current)
        {
            for (var i = 0; i < current.Length; i++)
                codes[firstScanCode + i] = current[i];
        }

        Row(0x01, 1); // Esc
        Row(0x02, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45); // 1 to 0, minus, equals, Backspace
        Row(0x0F, 46, 64, 70, 52, 65, 67, 72, 68, 56, 62, 63, 74, 75, 79); // Tab, Q to P, brackets, Enter
        Row(0x1D, 146, 48, 66, 51, 53, 54, 55, 57, 58, 59, 77, 78, 32); // left Ctrl, A to L, semicolon, quote, backtick
        Row(0x2A, 144, 76, 73, 71, 50, 69, 49, 61, 60, 80, 81, 82, 145); // left Shift, backslash, Z to M, comma, period, slash, right Shift
        Row(0x37, 125, 148, 83, 47); // keypad multiply, left Alt, Space, Caps Lock
        Row(0x3B, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11); // F1 to F10
        Row(0x45, 112, 97); // Num Lock, Scroll Lock
        Row(0x47, 119, 120, 121, 126, 116, 117, 118, 128, 113, 114, 115, 122, 130); // keypad, from 7 to the decimal point
        Row(0x57, 12, 13); // F11, F12
        Row(0x5B, 14, 15, 16); // F13 to F15
        Row(0x63, 17, 18, 19, 20, 21, 22, 23, 24, 25); // F16 to F24

        Row(Extended + 0x1C, 129, 147); // keypad Enter, right Ctrl
        Row(Extended + 0x35, 124); // keypad divide
        Row(Extended + 0x37, 96, 149); // Print Screen, right Alt
        Row(Extended + 0x45, 98, 84, 103); // Pause, the extra key on ISO keyboards, Home
        Row(Extended + 0x49, 105); // Page Up
        Row(Extended + 0x4F, 104); // End
        Row(Extended + 0x51, 106, 101, 102); // Page Down, Insert, Delete
        Row(Extended + 0x5B, 150, 151, 152); // left Windows, right Windows, Menu

        Row(ExtendedArrow + 0x48, 107); // up
        Row(ExtendedArrow + 0x4B, 108); // left
        Row(ExtendedArrow + 0x4D, 109); // right
        Row(ExtendedArrow + 0x50, 110); // down
        return codes;
    }
}
