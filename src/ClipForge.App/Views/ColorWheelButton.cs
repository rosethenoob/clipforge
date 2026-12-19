using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace ClipForge.App.Views;

/// <summary>
/// A small button that opens a color wheel, for anyone who'd rather pick a color than type a hex code. It sits next to a
/// hex box and writes the same text into <see cref="Hex"/>: "#RRGGBB", or "RRGGBB" with <see cref="WithHash"/> off.
/// </summary>
/// <remarks>
/// The wheel holds hue (around) and saturation (out from the middle); the slider under it is brightness. Changes are
/// written while dragging, so whatever shows the color (a preview, the overlay) follows along.
/// </remarks>
public sealed class ColorWheelButton : Button
{
    private const int WheelSize = 180;
    private static readonly BitmapSource Wheel = DrawWheel(WheelSize);

    public static readonly DependencyProperty HexProperty = DependencyProperty.Register(
        nameof(Hex), typeof(string), typeof(ColorWheelButton),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((ColorWheelButton)d).ShowHex()));

    public static readonly DependencyProperty WithHashProperty = DependencyProperty.Register(
        nameof(WithHash), typeof(bool), typeof(ColorWheelButton), new PropertyMetadata(true));

    public string Hex
    {
        get => (string)GetValue(HexProperty);
        set => SetValue(HexProperty, value);
    }

    /// <summary>Whether <see cref="Hex"/> is written with a leading "#".</summary>
    public bool WithHash
    {
        get => (bool)GetValue(WithHashProperty);
        set => SetValue(WithHashProperty, value);
    }

    private readonly Popup _popup;
    private readonly Ellipse _marker = new() { Width = 12, Height = 12, Stroke = Brushes.White, StrokeThickness = 2, IsHitTestVisible = false };
    private readonly Ellipse _shade = new() { Width = WheelSize, Height = WheelSize, Fill = Brushes.Black, IsHitTestVisible = false };
    private readonly Slider _brightness = new() { Minimum = 0, Maximum = 1, SmallChange = 0.02, LargeChange = 0.1, Margin = new Thickness(0, 10, 0, 0) };
    private readonly Border _swatch = new() { Width = 28, Height = 28, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), BorderBrush = Brushes.Gray };
    private readonly TextBlock _code = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private double _hue, _saturation, _value = 1;
    private bool _writing;

    public ColorWheelButton()
    {
        Width = 30;
        Height = 30;
        MinHeight = 0;
        Padding = new Thickness(3);
        ToolTip = "Pick a color on a color wheel";
        Content = new Image { Source = Wheel, Stretch = Stretch.Uniform };
        System.Windows.Automation.AutomationProperties.SetName(this, "Color wheel");

        var canvas = new Canvas { Width = WheelSize, Height = WheelSize, Cursor = Cursors.Cross, Background = Brushes.Transparent };
        canvas.Children.Add(new Image { Source = Wheel, Width = WheelSize, Height = WheelSize });
        canvas.Children.Add(_shade);
        canvas.Children.Add(_marker);
        canvas.MouseLeftButtonDown += (_, e) => { canvas.CaptureMouse(); PickAt(e.GetPosition(canvas)); };
        canvas.MouseMove += (_, e) => { if (canvas.IsMouseCaptured) PickAt(e.GetPosition(canvas)); };
        canvas.MouseLeftButtonUp += (_, _) => canvas.ReleaseMouseCapture();
        System.Windows.Automation.AutomationProperties.SetName(_brightness, "Brightness");
        _brightness.ValueChanged += (_, e) =>
        {
            if (_writing)
                return;
            _value = e.NewValue;
            Write();
        };

        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(canvas);
        panel.Children.Add(new TextBlock { Text = "Brightness", Margin = new Thickness(0, 10, 0, 0) });
        panel.Children.Add(_brightness);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        row.Children.Add(_swatch);
        row.Children.Add(_code);
        panel.Children.Add(row);
        var frame = new Border { Child = panel, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8) };
        frame.SetResourceReference(Border.BackgroundProperty, "SurfaceRaisedBrush");
        frame.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        // A popup is its own window: it doesn't inherit the page's text color.
        frame.SetResourceReference(TextElement.ForegroundProperty, "TextBrush");
        _code.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        _popup = new Popup { Child = frame, PlacementTarget = this, Placement = PlacementMode.Bottom, StaysOpen = false, AllowsTransparency = true };
        Click += (_, _) =>
        {
            ShowHex();
            _popup.IsOpen = true;
        };
    }

    /// <summary>Moves the marker and the slider to the color in <see cref="Hex"/>. Empty (the theme's color) shows white.</summary>
    private void ShowHex()
    {
        if (_writing)
            return;
        var color = Parse(Hex) ?? Colors.White;
        (_hue, _saturation, _value) = ToHsv(color);
        _writing = true;
        _brightness.Value = _value;
        _writing = false;
        ShowPicked(color);
    }

    private void PickAt(Point at)
    {
        var center = WheelSize / 2.0;
        var (dx, dy) = (at.X - center, at.Y - center);
        _saturation = Math.Min(1, Math.Sqrt(dx * dx + dy * dy) / center);
        _hue = (Math.Atan2(dy, dx) * 180 / Math.PI + 360) % 360;
        // Picking on a black wheel would change nothing anyone can see: brighten it to full first.
        if (_value < 0.05)
        {
            _value = 1;
            _writing = true;
            _brightness.Value = 1;
            _writing = false;
        }
        Write();
    }

    private void Write()
    {
        var color = FromHsv(_hue, _saturation, _value);
        ShowPicked(color);
        _writing = true;
        Hex = (WithHash ? "#" : "") + $"{color.R:X2}{color.G:X2}{color.B:X2}";
        _writing = false;
    }

    private void ShowPicked(Color color)
    {
        var radius = _saturation * WheelSize / 2;
        var angle = _hue * Math.PI / 180;
        Canvas.SetLeft(_marker, WheelSize / 2.0 + radius * Math.Cos(angle) - _marker.Width / 2);
        Canvas.SetTop(_marker, WheelSize / 2.0 + radius * Math.Sin(angle) - _marker.Height / 2);
        _marker.Stroke = _value > 0.6 && _saturation < 0.4 ? Brushes.Black : Brushes.White;
        _shade.Opacity = 1 - _value;
        _swatch.Background = new SolidColorBrush(color);
        _code.Text = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    private static Color? Parse(string? text)
    {
        var hex = text?.Trim().TrimStart('#') ?? "";
        return hex.Length == 6 && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)
            ? Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)
            : null;
    }

    private static (double Hue, double Saturation, double Value) ToHsv(Color color)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), delta = max - min;
        var hue = delta == 0 ? 0
            : max == r ? 60 * ((g - b) / delta % 6)
            : max == g ? 60 * ((b - r) / delta + 2)
            : 60 * ((r - g) / delta + 4);
        return ((hue + 360) % 360, max == 0 ? 0 : delta / max, max);
    }

    internal static Color FromHsv(double hue, double saturation, double value)
    {
        var c = value * saturation;
        var x = c * (1 - Math.Abs(hue / 60 % 2 - 1));
        var m = value - c;
        var (r, g, b) = (int)(hue / 60) switch
        {
            0 => (c, x, 0.0),
            1 => (x, c, 0.0),
            2 => (0.0, c, x),
            3 => (0.0, x, c),
            4 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }

    /// <summary>Full brightness: hue around, white in the middle. Drawn once; the shade on top does brightness.</summary>
    private static BitmapSource DrawWheel(int size)
    {
        var pixels = new byte[size * size * 4];
        var center = (size - 1) / 2.0;
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var (dx, dy) = (x - center, y - center);
            var distance = Math.Sqrt(dx * dx + dy * dy) / center;
            if (distance > 1)
                continue;
            var color = FromHsv((Math.Atan2(dy, dx) * 180 / Math.PI + 360) % 360, distance, 1);
            var i = (y * size + x) * 4;
            // Soft edge: one pixel of fade so the circle isn't jagged.
            var alpha = (byte)Math.Round(255 * Math.Clamp((1 - distance) * center, 0, 1));
            pixels[i] = (byte)(color.B * alpha / 255);
            pixels[i + 1] = (byte)(color.G * alpha / 255);
            pixels[i + 2] = (byte)(color.R * alpha / 255);
            pixels[i + 3] = alpha;
        }
        var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Pbgra32, null, pixels, size * 4);
        bitmap.Freeze();
        return bitmap;
    }
}
