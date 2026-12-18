using System.Globalization;

namespace ClipForge.Core.Settings;

/// <summary>
/// Where the status overlay goes and how it looks, worked out from <see cref="OverlaySettings"/>. Shared by the overlay
/// window and the preview in Settings, so the preview is exactly what appears over the game.
/// </summary>
public static class OverlayLayout
{
    public const double MinScale = 0.75;
    public const double MaxScale = 2.5;
    public const double MinOpacity = 0.3;

    public static double ScaleOf(OverlaySettings settings) => Math.Clamp(settings.Scale ?? settings.Size switch
    {
        OverlaySize.Small => 1.0,
        OverlaySize.Large => 1.8,
        _ => 1.35,
    }, MinScale, MaxScale);

    /// <summary>The position as fractions of the free space: (0, 0) top left, (1, 1) bottom right.</summary>
    public static (double X, double Y) AnchorOf(OverlaySettings settings)
    {
        if (settings.PositionX is { } x && settings.PositionY is { } y)
            return (Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1));
        return settings.Corner switch
        {
            OverlayCorner.TopLeft => (0, 0),
            OverlayCorner.BottomLeft => (0, 1),
            OverlayCorner.BottomRight => (1, 1),
            _ => (1, 0),
        };
    }

    /// <summary>
    /// The top-left corner for an overlay of this size. The anchor spreads over the room left once the overlay is
    /// placed, so it never hangs off the screen whatever size it grows to.
    /// </summary>
    public static (double Left, double Top) Place(double areaLeft, double areaTop, double areaWidth, double areaHeight,
        double width, double height, (double X, double Y) anchor) =>
        (areaLeft + Math.Max(0, areaWidth - width) * anchor.X, areaTop + Math.Max(0, areaHeight - height) * anchor.Y);

    /// <summary>Text lines up with the nearer side, so it grows away from the edge it's on.</summary>
    public static bool AlignsRight((double X, double Y) anchor) => anchor.X >= 0.5;

    /// <summary>Messages slide in from the nearer edge.</summary>
    public static bool NearTop((double X, double Y) anchor) => anchor.Y < 0.5;

    /// <summary>Reads "#RRGGBB" (the # is optional). False for empty text, which means the theme's color.</summary>
    public static bool TryParseColor(string? text, out byte red, out byte green, out byte blue)
    {
        red = green = blue = 0;
        var hex = text?.Trim().TrimStart('#') ?? "";
        if (hex.Length != 6 || !int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            return false;
        red = (byte)(value >> 16);
        green = (byte)(value >> 8);
        blue = (byte)value;
        return true;
    }

    /// <summary>The settings with every value inside its limits; bad colors become the theme's.</summary>
    public static OverlaySettings Valid(OverlaySettings settings) => settings with
    {
        Scale = settings.Scale is { } scale ? Math.Clamp(double.IsFinite(scale) ? scale : 1.35, MinScale, MaxScale) : null,
        PositionX = settings.PositionX is { } x && settings.PositionY is not null && double.IsFinite(x) ? Math.Clamp(x, 0, 1) : null,
        PositionY = settings.PositionY is { } y && settings.PositionX is not null && double.IsFinite(y) ? Math.Clamp(y, 0, 1) : null,
        Opacity = double.IsFinite(settings.Opacity) ? Math.Clamp(settings.Opacity, MinOpacity, 1) : 1,
        BackgroundColor = TryParseColor(settings.BackgroundColor, out _, out _, out _) ? settings.BackgroundColor.Trim() : "",
        TextColor = TryParseColor(settings.TextColor, out _, out _, out _) ? settings.TextColor.Trim() : "",
    };
}
