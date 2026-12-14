using System.Globalization;
using System.Xml.Linq;

namespace ClipForge.Tests;

/// <summary>
/// Checks the two color sets (full and simple layout) without starting WPF: the test project
/// doesn't reference the app, so the XAML is read as plain XML.
/// </summary>
public class ThemeTokenTests
{
    private const double TextContrast = 4.5;
    private const double EdgeContrast = 3.0;

    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void Tokens_FullAndSimple_DefineTheSameKeys()
    {
        // A key that only one file has would crash the other layout when a page loads.
        var full = Load("Tokens.xaml").Root!.Elements().Select(Key).Order().ToList();
        var simple = Load("TokensSimple.xaml").Root!.Elements().Select(Key).Order().ToList();

        Assert.Equal(full, simple);
    }

    [Theory]
    [InlineData("Tokens.xaml")]
    [InlineData("TokensSimple.xaml")]
    public void Tokens_TextOnSurfaces_MeetsContrast(string file)
    {
        var colors = Colors(file);

        foreach (var surface in new[] { "Background", "Surface", "SurfaceRaised", "Control" })
            foreach (var text in new[] { "Text", "TextMuted", "Accent", "Secondary", "Tertiary", "Success", "Warning", "Danger" })
                AssertContrast(colors, text, surface, TextContrast, file);
        AssertContrast(colors, "OnAccent", "Accent", TextContrast, file);
        AssertContrast(colors, "OnAccent", "AccentHover", TextContrast, file);
        AssertContrast(colors, "OnAccent", "AccentPressed", TextContrast, file);
        AssertContrast(colors, "OnDanger", "Danger", TextContrast, file);
        AssertContrast(colors, "OnSecondary", "Secondary", TextContrast, file);
        AssertContrast(colors, "OnWarning", "Warning", TextContrast, file);
    }

    [Theory]
    [InlineData("Tokens.xaml")]
    [InlineData("TokensSimple.xaml")]
    public void Tokens_OutlineAndFocus_MeetContrast(string file)
    {
        var colors = Colors(file);

        foreach (var surface in new[] { "Background", "Surface" })
        {
            AssertContrast(colors, "Outline", surface, EdgeContrast, file);
            AssertContrast(colors, "Accent", surface, EdgeContrast, file);
        }
    }

    private static void AssertContrast(Dictionary<string, double[]> colors, string front, string back, double minimum, string file)
    {
        var (a, b) = (Luminance(colors[front]), Luminance(colors[back]));
        var ratio = (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
        Assert.True(ratio >= minimum, $"{file}: {front} on {back} is {ratio:0.00}:1, needs {minimum}:1");
    }

    /// <summary>Relative luminance as WCAG defines it.</summary>
    private static double Luminance(double[] rgb)
    {
        var linear = rgb.Select(c => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4)).ToArray();
        return 0.2126 * linear[0] + 0.7152 * linear[1] + 0.0722 * linear[2];
    }

    /// <summary>The opaque colors, by name without "Color". See-through ones have no contrast of their own.</summary>
    private static Dictionary<string, double[]> Colors(string file) =>
        Load(file).Root!.Elements()
            .Where(e => e.Name.LocalName == "Color")
            .Select(e => (Name: Key(e), Hex: e.Value))
            .Where(e => e.Hex.Length == 7)
            .ToDictionary(e => e.Name[..^"Color".Length], e => Enumerable.Range(0, 3)
                .Select(i => int.Parse(e.Hex.AsSpan(1 + i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0).ToArray());

    private static string Key(XElement element) => (string)element.Attribute(X + "Key")!;

    internal static XDocument Load(string file)
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var path = Path.Combine(folder.FullName, "src", "ClipForge.App", "Themes", file);
            if (File.Exists(path))
                return XDocument.Load(path);
        }
        throw new FileNotFoundException($"{file} wasn't found above the test folder.");
    }
}
