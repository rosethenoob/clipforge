using System.Windows;

namespace ClipForge.App.Themes;

/// <summary>Attached properties the shared control templates read.</summary>
public static class Ui
{
    /// <summary>
    /// Icon shown before a button's label, as one character of the icon font.
    /// </summary>
    /// <remarks>
    /// WHY a property and not a TextBlock inside the button: the template can
    /// then color, size and dim the icon with the label, and the label stays a
    /// plain string, which is what screen readers and UI Automation announce.
    /// </remarks>
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.RegisterAttached(
        "Glyph", typeof(string), typeof(Ui), new FrameworkPropertyMetadata(""));

    public static string GetGlyph(DependencyObject element) => (string)element.GetValue(GlyphProperty);
    public static void SetGlyph(DependencyObject element, string value) => element.SetValue(GlyphProperty, value);

    /// <summary>Hint shown in an empty text box. A hint only: the box still needs a label or an accessible name.</summary>
    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.RegisterAttached(
        "Placeholder", typeof(string), typeof(Ui), new FrameworkPropertyMetadata(""));

    public static string GetPlaceholder(DependencyObject element) => (string)element.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject element, string value) => element.SetValue(PlaceholderProperty, value);

    /// <summary>True on the navigation while it shows icons only. Inherited, so every nav button sees it.</summary>
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.RegisterAttached(
        "IsCompact", typeof(bool), typeof(Ui), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetIsCompact(DependencyObject element) => (bool)element.GetValue(IsCompactProperty);
    public static void SetIsCompact(DependencyObject element, bool value) => element.SetValue(IsCompactProperty, value);
}
