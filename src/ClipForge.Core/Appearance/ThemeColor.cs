using System.Globalization;

namespace ClipForge.Core.Appearance;

/// <summary>An opaque color, each part from 0 to 1.</summary>
public readonly record struct ThemeColor(double R, double G, double B)
{
    public static readonly ThemeColor White = new(1, 1, 1);
    public static readonly ThemeColor Black = new(0, 0, 0);

    /// <summary>"#RRGGBB", or false. Accepts what people paste: no #, lower case, spaces around it and the short "#RGB".</summary>
    public static bool TryParse(string? text, out ThemeColor color)
    {
        color = default;
        var hex = (text ?? "").Trim().TrimStart('#');
        if (hex.Length == 3)
            hex = string.Concat(hex.Select(c => new string(c, 2)));
        if (hex.Length != 6 || !int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
            return false;
        color = new ThemeColor((value >> 16) / 255.0, (value >> 8 & 0xFF) / 255.0, (value & 0xFF) / 255.0);
        return true;
    }

    public static ThemeColor Parse(string text) => TryParse(text, out var color) ? color : throw new FormatException($"\"{text}\" isn't a color.");

    public string ToHex() => string.Create(CultureInfo.InvariantCulture, $"#{Byte(R):X2}{Byte(G):X2}{Byte(B):X2}");

    /// <summary>"#AARRGGBB", for tints laid over other colors.</summary>
    public string ToHex(double opacity) => string.Create(CultureInfo.InvariantCulture, $"#{Byte(opacity):X2}{ToHex()[1..]}");

    /// <param name="share">0 = this color, 1 = the other one.</param>
    public ThemeColor Mix(ThemeColor other, double share) =>
        new(R + (other.R - R) * share, G + (other.G - G) * share, B + (other.B - B) * share);

    /// <summary>Relative luminance as WCAG defines it.</summary>
    public double Luminance
    {
        get
        {
            static double Linear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            return 0.2126 * Linear(R) + 0.7152 * Linear(G) + 0.0722 * Linear(B);
        }
    }

    /// <summary>1 (the same) to 21 (black on white).</summary>
    public double Contrast(ThemeColor other)
    {
        var (a, b) = (Luminance, other.Luminance);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    /// <summary>Hue in degrees, saturation and brightness from 0 to 1: the three sliders of the color editor.</summary>
    public (double Hue, double Saturation, double Brightness) ToHsv()
    {
        var (max, min) = (Math.Max(R, Math.Max(G, B)), Math.Min(R, Math.Min(G, B)));
        var range = max - min;
        var hue = range == 0 ? 0
            : max == R ? 60 * ((G - B) / range % 6)
            : max == G ? 60 * ((B - R) / range + 2)
            : 60 * ((R - G) / range + 4);
        return (hue < 0 ? hue + 360 : hue, max == 0 ? 0 : range / max, max);
    }

    public static ThemeColor FromHsv(double hue, double saturation, double brightness)
    {
        double Part(double offset)
        {
            var k = (offset + hue / 60) % 6;
            return brightness - brightness * saturation * Math.Clamp(Math.Min(k, 4 - k), 0, 1);
        }
        return new ThemeColor(Part(5), Part(3), Part(1));
    }

    private static int Byte(double part) => (int)Math.Round(Math.Clamp(part, 0, 1) * 255);
}
