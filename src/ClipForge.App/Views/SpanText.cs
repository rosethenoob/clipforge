using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using ClipForge.Core.Help;

namespace ClipForge.App.Views;

/// <summary>Puts text with **bold** and `code` from a Markdown file into a TextBlock. Links show as plain text.</summary>
public static class SpanText
{
    public static readonly DependencyProperty SpansProperty = DependencyProperty.RegisterAttached(
        "Spans", typeof(IReadOnlyList<InlineSpan>), typeof(SpanText), new PropertyMetadata(null, OnChanged));

    public static IReadOnlyList<InlineSpan>? GetSpans(DependencyObject element) => (IReadOnlyList<InlineSpan>?)element.GetValue(SpansProperty);

    public static void SetSpans(DependencyObject element, IReadOnlyList<InlineSpan>? value) => element.SetValue(SpansProperty, value);

    private static void OnChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not TextBlock text)
            return;
        text.Inlines.Clear();
        foreach (var span in (IReadOnlyList<InlineSpan>?)e.NewValue ?? [])
        {
            var run = new Run(span.Text);
            if (span.Bold)
                run.FontWeight = FontWeights.SemiBold;
            if (span.Italic)
                run.FontStyle = FontStyles.Italic;
            if (span.Code)
                run.FontFamily = (FontFamily)text.FindResource("MonoFont");
            text.Inlines.Add(run);
        }
    }
}
