using System.Windows;
using System.Windows.Controls;

namespace ClipForge.App.Editor;

/// <summary>
/// Uses the glyph template only for plain-text content, so icon buttons keep
/// their icon font while buttons holding their own elements show them as-is.
/// </summary>
public sealed class GlyphTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Glyph { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) =>
        item is string ? Glyph : null;
}
