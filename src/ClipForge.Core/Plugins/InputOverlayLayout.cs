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
/// Key codes of layouts older than version 508 (keyboard scan codes) to the
/// current ones. Same table as the plugin's own conversion, without media keys:
/// the engine doesn't read those.
/// </summary>
internal static class LegacyKeyCodes
{
    private static readonly Dictionary<int, int> Codes = Build();

    public static int Convert(int code) => Codes.GetValueOrDefault(code);

    private static Dictionary<int, int> Build()
    {
        var codes = new Dictionary<int, int>
        {
            [0x01] = 1, [0x57] = 12, [0x58] = 13, [0x29] = 32, [0x0C] = 43, [0x0D] = 44, [0x0E] = 45, [0x0F] = 46, [0x3A] = 47,
            [0x1A] = 74, [0x1B] = 75, [0x2B] = 76, [0x27] = 77, [0x28] = 78, [0x1C] = 79, [0x33] = 80, [0x34] = 81, [0x35] = 82,
            [0x39] = 83, [0x0E46] = 84, [0x0E37] = 96, [0x46] = 97, [0x0E45] = 98, [0x0E52] = 101, [0x0E53] = 102, [0x0E47] = 103,
            [0x0E4F] = 104, [0x0E49] = 105, [0x0E51] = 106, [0xE048] = 107, [0xE04B] = 108, [0xE04D] = 109, [0xE050] = 110,
            [0x45] = 112, [0x52] = 122, [0x0E35] = 124, [0x37] = 125, [0x4A] = 126, [0x4E] = 128, [0x0E1C] = 129, [0x53] = 130,
            [0x2A] = 144, [0x36] = 145, [0x1D] = 146, [0x0E1D] = 147, [0x38] = 148, [0x0E38] = 149, [0x0E5B] = 150, [0x0E5C] = 151,
            [0x0E5D] = 152,
        };
        AddRun(codes, 2, 0x3B, 0x3C, 0x3D, 0x3E, 0x3F, 0x40, 0x41, 0x42, 0x43, 0x44); // F1 to F10
        AddRun(codes, 14, 0x5B, 0x5C, 0x5D, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6A, 0x6B); // F13 to F24
        AddRun(codes, 33, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B); // 1 to 0
        AddRun(codes, 48, 0x1E, 0x30, 0x2E, 0x20, 0x12, 0x21, 0x22, 0x23, 0x17, 0x24, 0x25, 0x26, 0x32, // A to M
            0x31, 0x18, 0x19, 0x10, 0x13, 0x1F, 0x14, 0x16, 0x2F, 0x11, 0x2D, 0x15, 0x2C); // N to Z
        AddRun(codes, 113, 0x4F, 0x50, 0x51, 0x4B, 0x4C, 0x4D, 0x47, 0x48, 0x49); // keypad 1 to 9
        return codes;
    }

    private static void AddRun(Dictionary<int, int> codes, int first, params int[] old)
    {
        for (var i = 0; i < old.Length; i++)
            codes[old[i]] = first + i;
    }
}
