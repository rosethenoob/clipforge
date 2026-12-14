using System.Windows;
using System.Windows.Media;

namespace ClipForge.App.Themes;

/// <summary>
/// Design tokens for code that draws itself (timeline, zoom bar, overlay).
/// </summary>
/// <remarks>
/// Callers should read these per instance, not into static fields: the simple
/// layout loads different tokens, and a static would keep the old ones.
/// </remarks>
public static class Palette
{
    /// <summary>The token's color, e.g. <c>Color("Accent")</c> for AccentColor.</summary>
    public static Color Color(string token) => (Color)Application.Current.FindResource(token + "Color");

    /// <summary>A frozen brush for the token. Frozen brushes are the cheap ones in OnRender.</summary>
    public static Brush Brush(string token)
    {
        var brush = new SolidColorBrush(Color(token));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// The layout's own color, whatever theme is on. For what's drawn over a game or the taskbar, where a light
    /// theme's dark text would disappear.
    /// </summary>
    public static Color DefaultColor(string token) => (Color)ThemeManager.DefaultTokens[token + "Color"];

    public static Brush DefaultBrush(string token)
    {
        var brush = new SolidColorBrush(DefaultColor(token));
        brush.Freeze();
        return brush;
    }

    public static Pen Pen(string token, double thickness, DashStyle? dash = null)
    {
        var pen = new Pen(Brush(token), thickness);
        if (dash is not null)
            pen.DashStyle = dash;
        pen.Freeze();
        return pen;
    }
}
