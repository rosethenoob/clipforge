using System.Xml.Linq;
using ClipForge.Core.Appearance;
using ClipForge.Core.Settings;

namespace ClipForge.Tests;

public class ThemeColorTests
{
    [Theory]
    [InlineData("#FF7A33", "#FF7A33")]
    [InlineData("ff7a33", "#FF7A33")]
    [InlineData("  #f73 ", "#FF7733")]
    public void TryParse_TakesWhatPeoplePaste(string text, string expected)
    {
        Assert.True(ThemeColor.TryParse(text, out var color));
        Assert.Equal(expected, color.ToHex());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("#12345")]
    [InlineData("#GG0000")]
    [InlineData("#-12345")]
    [InlineData("orange")]
    public void TryParse_RefusesTheRest(string? text) => Assert.False(ThemeColor.TryParse(text, out _));

    [Fact]
    public void Hsv_RoundTrips()
    {
        var random = new Random(7);
        for (var i = 0; i < 500; i++)
        {
            var color = RandomColor(random);
            var (hue, saturation, brightness) = color.ToHsv();
            Assert.InRange(hue, 0, 360);
            Assert.Equal(color.ToHex(), ThemeColor.FromHsv(hue, saturation, brightness).ToHex());
        }
    }

    internal static ThemeColor RandomColor(Random random) => ThemeColor.Parse($"#{random.Next(0x1000000):X6}");
}

public class ThemePaletteTests
{
    private static readonly string[] Surfaces = ["Background", "Surface", "SurfaceRaised", "Control"];

    public static TheoryData<string> BuiltIn => new(Themes.All.Select(t => t.Id));

    [Theory]
    [MemberData(nameof(BuiltIn))]
    public void EveryTheme_IsReadable(string id) => AssertReadable(Themes.All.First(t => t.Id == id));

    [Theory]
    [MemberData(nameof(BuiltIn))]
    public void EveryTheme_KeepsTheColorsItWasGiven(string id)
    {
        // The safety net is for people's own colors. A theme of ours that needs it was picked badly.
        var theme = Themes.All.First(t => t.Id == id);
        var made = ThemePalette.Create(theme);
        Assert.Equal((theme.Background, theme.Primary, theme.Secondary, theme.Tertiary), (made["Background"], made["Accent"], made["Secondary"], made["Tertiary"]));
    }

    [Fact]
    public void AnyFourColors_GiveAReadableTheme()
    {
        var random = new Random(42);
        for (var i = 0; i < 1000; i++)
            AssertReadable(new Theme("x", "x", Hex(), Hex(), Hex(), Hex()));
        // The worst cases: everything the same, and backgrounds right between light and dark.
        foreach (var gray in new[] { "#000000", "#FFFFFF", "#757575", "#767676", "#777777", "#808080", "#00FF00", "#FF0000" })
            AssertReadable(new Theme("x", "x", gray, gray, gray, gray));

        string Hex() => ThemeColorTests.RandomColor(random).ToHex();
    }

    [Fact]
    public void EveryColor_HasATokenInBothFiles()
    {
        // A name without a token would be a color nobody uses, or a typo.
        foreach (var file in new[] { "Tokens.xaml", "TokensSimple.xaml" })
        {
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            var keys = ThemeTokenTests.Load(file).Root!.Elements().Select(e => (string)e.Attribute(x + "Key")!).ToHashSet();
            Assert.All(ThemePalette.Create(Themes.Dark).Keys, name =>
            {
                Assert.Contains(name + "Color", keys);
                Assert.Contains(name + "Brush", keys);
            });
        }
    }

    private static void AssertReadable(Theme theme)
    {
        var made = ThemePalette.Create(theme);
        void Check(string front, string back, double minimum)
        {
            var ratio = ThemeColor.Parse(made[front]).Contrast(ThemeColor.Parse(made[back]));
            Assert.True(ratio >= minimum, $"{theme}: {front} {made[front]} on {back} {made[back]} is {ratio:0.00}:1, needs {minimum}:1");
        }
        foreach (var surface in Surfaces)
        {
            foreach (var text in new[] { "Text", "TextMuted", "Accent", "Secondary", "Tertiary", "Success", "Warning", "Danger" })
                Check(text, surface, ThemePalette.TextContrast);
            Check("Outline", surface, ThemePalette.EdgeContrast);
        }
        foreach (var fill in new[] { "Accent", "Secondary", "Warning", "Danger" })
            Check("On" + fill, fill, ThemePalette.TextContrast);
        Check("OnAccent", "AccentHover", ThemePalette.TextContrast);
        Check("OnAccent", "AccentPressed", ThemePalette.TextContrast);
        Assert.True(ThemeColor.Parse(made["ViewerAccent"]).Contrast(ThemeColor.Black) >= ThemePalette.TextContrast);
    }
}

public class AppearanceSettingsTests
{
    private static Theme Custom(string id, string name = "Mine", string background = "#102030") => new(id, name, background, "#FF0000", "#00FF00", "#0000FF");

    private static AppearanceSettings Validate(AppearanceSettings appearance) =>
        SettingsValidator.Validate(new AppSettings { Appearance = appearance }).Settings.Appearance;

    [Fact]
    public void Ids_AreUnique_AndTheThreeThatMustStayAreThere()
    {
        Assert.Equal(Themes.All.Count, Themes.All.Select(t => t.Id).Distinct().Count());
        Assert.All(new[] { "Dark Mode", "Light Mode", "Cyberpunk 2077" }, name => Assert.Contains(Themes.All, t => t.Name == name));
        Assert.Equal(Theme.DarkId, new AppSettings().Appearance.Current.Id);
    }

    [Fact]
    public void Validate_RepairsCustomThemes_InsteadOfDroppingThem()
    {
        var fixedUp = Validate(new AppearanceSettings
        {
            ThemeId = "a",
            CustomThemes = [Custom("a", "  ", "not a color"), Custom("a", new string('x', 200)), Custom("dark"), null!],
        });
        Assert.Equal(3, fixedUp.CustomThemes.Count);
        Assert.Equal(("My theme", Themes.Dark.Background, "#FF0000"), (fixedUp.CustomThemes[0].Name, fixedUp.CustomThemes[0].Background, fixedUp.CustomThemes[0].Primary));
        Assert.Equal(AppearanceSettings.MaxNameLength, fixedUp.CustomThemes[1].Name.Length);
        Assert.Equal(3, fixedUp.CustomThemes.Select(t => t.Id).Distinct().Count());
        Assert.NotEqual(Theme.DarkId, fixedUp.CustomThemes[2].Id); // a built-in theme can't be replaced by a file
        Assert.Equal("a", fixedUp.ThemeId);
    }

    [Fact]
    public void Validate_UnknownTheme_GoesBackToDark_AndTheLimitHolds()
    {
        var fixedUp = Validate(new AppearanceSettings { ThemeId = "gone", CustomThemes = Enumerable.Range(0, 30).Select(i => Custom($"c{i}")).ToList() });
        Assert.Equal(Theme.DarkId, fixedUp.ThemeId);
        Assert.Equal(AppearanceSettings.MaxCustomThemes, fixedUp.CustomThemes.Count);
    }

    [Fact]
    public void Settings_SaveAndLoad_KeepTheThemes()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory("clipforge-theme").FullName, "settings.json");
        var store = new SettingsStore(file);
        var settings = SettingsValidator.Validate(new AppSettings { Appearance = new() { ThemeId = "mine", CustomThemes = [Custom("mine") with { Corners = ThemeCorners.Round }] } }).Settings;
        store.Save(settings);
        Assert.Equal(settings.Appearance, store.Load().Settings.Appearance);
        Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
    }
}
