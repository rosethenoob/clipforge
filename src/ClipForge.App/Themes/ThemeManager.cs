using System;
using System.Windows;
using System.Windows.Media;
using ClipForge.Core.Appearance;

namespace ClipForge.App.Themes;

/// <summary>
/// Loads the design tokens and shared control styles into the application,
/// and swaps layouts and color themes while it runs.
/// </summary>
/// <remarks>
/// WHY it's done in code and not in App.xaml: Controls.xaml looks tokens up
/// with StaticResource, which is resolved once, when the file loads. Switching
/// therefore means loading the tokens first and then a FRESH copy of
/// Controls.xaml. Views resolve the same way when they are created, so the
/// caller rebuilds the shell afterward (see MainWindow.RebuildShell). That is
/// cheaper than making every lookup in the app a DynamicResource for a
/// setting most people touch once.
///
/// A theme only replaces colors and corners. The simple layout keeps its own,
/// so there it's ignored.
///
/// Page state survives because it lives in the view models.
/// </remarks>
public static class ThemeManager
{
    private const string Folder = "pack://application:,,,/ClipForge;component/Themes/";

    private static Theme? s_theme;

    /// <summary>True while the simple layout is loaded. Null until the first <see cref="Apply"/>.</summary>
    public static bool? IsSimple { get; private set; }

    /// <summary>The layout's tokens as they are in the file, without the theme. See <see cref="Palette.DefaultColor"/>.</summary>
    internal static ResourceDictionary DefaultTokens { get; private set; } = [];

    /// <summary>Loads the layout and theme. Returns false if nothing would change, so callers can skip the rebuild.</summary>
    public static bool Apply(bool simple, Theme theme)
    {
        // The simple layout looks the same in every theme.
        if (IsSimple == simple && (simple || s_theme?.SameLook(theme) == true))
            return false;
        IsSimple = simple;
        s_theme = theme;

        var file = simple ? "TokensSimple.xaml" : "Tokens.xaml";
        DefaultTokens = Load(file);
        var tokens = Load(file);
        if (!simple && theme.Id != Theme.DarkId)
            Recolor(tokens, theme);
        // Windows' "Animation effects" switch. Setting the token before Controls.xaml loads covers every animation in it.
        if (!SystemParameters.ClientAreaAnimation)
            tokens["MotionFast"] = tokens["MotionEnter"] = new Duration(TimeSpan.Zero);

        var dictionaries = Application.Current.Resources.MergedDictionaries;
        dictionaries.Clear();
        dictionaries.Add(tokens); // must be in place before Controls.xaml is parsed
        dictionaries.Add(Load("Controls.xaml"));
        return true;
    }

    /// <summary>Puts a theme's colors and corners over a set of tokens. The theme editor uses it for its sample too.</summary>
    internal static void Recolor(ResourceDictionary tokens, Theme theme)
    {
        foreach (var (name, hex) in ThemePalette.Create(theme))
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            // Both: the brushes in the file took their color from it when it loaded, and don't follow a new one.
            tokens[name + "Color"] = color;
            tokens[name + "Brush"] = brush;
        }
        var (small, control, panel) = theme.Corners switch
        {
            ThemeCorners.Square => (0, 0, 0),
            ThemeCorners.Round => (5, 12, 18), // more would turn check boxes into circles, which mean "pick one"
            _ => (4, 6, 10),
        };
        tokens["RadiusSmall"] = new CornerRadius(small);
        tokens["RadiusControl"] = new CornerRadius(control);
        tokens["RadiusPanel"] = new CornerRadius(panel);
        var picture = Math.Max(0, control - 1); // inside the card's 1 px border
        tokens["RadiusCardPicture"] = new CornerRadius(picture, picture, 0, 0);
    }

    private static ResourceDictionary Load(string file) => new() { Source = new Uri(Folder + file) };
}
