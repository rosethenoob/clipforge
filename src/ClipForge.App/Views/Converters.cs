using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace ClipForge.App.Views;

/// <summary>true → Visible; false/null/empty string → Collapsed. Parameter "invert" flips it.</summary>
public sealed class VisibleWhenConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var truthy = value switch
        {
            bool b => b,
            string s => s.Length > 0,
            int i => i > 0,
            null => false,
            _ => true,
        };
        if (parameter as string == "invert")
            truthy = !truthy;
        return truthy ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Binds a RadioButton to an enum value: IsChecked = (value == parameter).</summary>
public sealed class EnumEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value?.ToString() == parameter?.ToString();

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true && parameter is string name ? Enum.Parse(targetType, name) : Binding.DoNothing;
}

/// <summary>Visible when the value's text equals the parameter (e.g. one step of a wizard).</summary>
public sealed class VisibleWhenEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value?.ToString() == parameter?.ToString() ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Seconds → "m:ss".</summary>
public sealed class SecondsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var seconds = value is double d ? d : 0;
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss\.f", culture) : span.ToString(@"m\:ss\.f", culture);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Human labels for enums shown in combo boxes.</summary>
public sealed class EnumLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value?.ToString() switch
    {
        // Same enum name in two contexts (capture source vs. sort order).
        "Game" when parameter as string == "sort" => "Game",
        "Game" => "Game (recommended)",
        "Window" => "One window",
        // Transcription "Whose voice"; "Everything" alone is another enum's label below.
        "Microphone" when parameter as string == "voice" => "Just my mic (clearest)",
        "Everything" when parameter as string == "voice" => "Everything: game, mic and apps",
        // Library date filter; "Custom" alone is the quality preset below.
        "Custom" when parameter as string == "date" => "Pick dates",
        "AnyTime" => "Any time",
        "Last7Days" => "Last 7 days",
        "Last30Days" => "Last 30 days",
        "Monitor" => "Whole monitor (includes notifications and other windows)",
        "AskEachTime" => "On, and Windows asks each time",
        "WithoutAsking" => "On, without asking",
        "Cbr" => "Constant bitrate (predictable file size)",
        "Vbr" => "Variable bitrate",
        "Cqp" => "Constant quality",
        "Original" => "Original",
        "Vertical" => "Vertical 9:16",
        "Square" => "Square 1:1",
        "Crop" => "Crop to fill",
        "BlurredBackground" => "Fit with blurred background",
        "High" => "High",
        "Low" => "Low (smallest files)",
        "Max" => "Max (best picture, big files)",
        "Custom" => "Custom",
        "Medium" => "Medium",
        "Small" => "Small file",
        "Newest" => "Newest first",
        "Oldest" => "Oldest first",
        "Longest" => "Longest",
        "Shortest" => "Shortest",
        "Largest" => "Largest files",
        "Favorites" => "Favorites first",
        "Clips" => "Clips",
        "Screenshots" => "Screenshots",
        "Sessions" => "Sessions",
        "Everything" => "Everything",
        "TopLeft" => "Top left",
        "TopRight" => "Top right",
        "BottomLeft" => "Bottom left",
        "BottomRight" => "Bottom right",
        "Png" => "PNG (lossless)",
        "Jpg" => "JPG (smaller)",
        // Editor
        "Fit" => "Fit (black bars)",
        "Blur" => "Fit with blurred background",
        "Widescreen" => "16:9",
        "Portrait" => "4:5",
        "H264" => "H.264 (plays everywhere)",
        "Hevc" => "HEVC (smaller, newer devices)",
        "Auto" => "Automatic",
        "Hardware" => "Graphics card",
        "Cpu" => "Processor (slower, works everywhere)",
        "Sharpest" => "Sharpest (smooth edges)",
        "Balanced" => "Balanced",
        "Fastest" => "Fastest",
        "Head" => "First frame",
        "HeadAndTail" => "First and last frame",
        "Continuous" => "Filmstrip",
        var other => other ?? "",
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>bool → !bool, both ways (IsEnabled off a "can't" flag, a radio button for the false case).</summary>
public sealed class NotConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

/// <summary>"RRGGBB" → a brush of that colour (grey for anything else), for colour swatches.</summary>
public sealed class HexBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string hex && hex.Length == 6 && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
        {
            var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            brush.Freeze();
            return brush;
        }
        return System.Windows.Media.Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Timeline ticks (µs) as m:ss.f, for the caption list.</summary>
public sealed class CueTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is long ticks ? ClipForge.App.ViewModels.EditorViewModel.CueTime(ticks) : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
