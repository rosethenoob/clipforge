using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;

namespace ClipForge.App.ViewModels;

/// <summary>A color in a picker: a name, its "#RRGGBB" ("" = the theme's own), and a swatch to show.</summary>
public sealed record ColorChoice(string Label, string Hex)
{
    public Brush Swatch { get; } = Hex.Length == 0 ? Brushes.Transparent : Frozen(new SolidColorBrush((Color)ColorConverter.ConvertFromString(Hex)));

    // Picked to stay readable over a game: dark plates, light text, and one strong color of each.
    public static IReadOnlyList<ColorChoice> Backgrounds { get; } =
    [
        new("Theme", ""), new("Black", "#000000"), new("Charcoal", "#1E1F24"), new("Navy", "#0F1C3A"),
        new("Plum", "#2A1433"), new("White", "#FFFFFF"), new("Orange", "#E8702A"),
    ];

    public static IReadOnlyList<ColorChoice> Texts { get; } =
    [
        new("Theme", ""), new("White", "#FFFFFF"), new("Light gray", "#C9CCD3"), new("Yellow", "#FFD84A"),
        new("Green", "#5BE38A"), new("Cyan", "#5FD7F2"), new("Black", "#000000"),
    ];

    /// <summary>The choice with this color, or a new "Custom" one for a color typed into the settings file.</summary>
    public static ColorChoice Find(IReadOnlyList<ColorChoice> choices, string hex) =>
        choices.FirstOrDefault(c => string.Equals(c.Hex, hex.Trim(), System.StringComparison.OrdinalIgnoreCase))
        ?? (Core.Settings.OverlayLayout.TryParseColor(hex, out _, out _, out _) ? new ColorChoice("Custom", "#" + hex.Trim().TrimStart('#')) : choices[0]);

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}
