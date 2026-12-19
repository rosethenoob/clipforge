using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ClipForge.App.Themes;
using ClipForge.Core.Settings;

namespace ClipForge.App.Services;

public enum ToastKind { Info, Success, Warning, Error }

/// <summary>
/// Small always-on-top status/toast panel shown over games.
/// </summary>
/// <remarks>
/// This is NOT an injected in-game overlay: it's an ordinary top-most window,
/// so it needs no game hooks and can't trip anti-cheat. Consequences:
///  * it shows over borderless/windowed games, but not over exclusive
///    fullscreen (Windows doesn't compose other windows there);
///  * WDA_EXCLUDEFROMCAPTURE keeps it out of our own (and other) captures,
///    so it never appears in saved clips;
///  * WS_EX_TRANSPARENT + NOACTIVATE make it click-through and focus-neutral,
///    so it can't steal input from the game.
/// </remarks>
public sealed class OverlayWindow : Window
{
    private readonly TextBlock _status = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _statusIcon = new() { FontSize = 9, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock _toast = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap, MaxWidth = 320, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _toastIcon = new() { FontSize = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 10, 0) };
    private const double ToastSlide = 10;
    private bool _live;
    private ToastKind _toastKind;
    private readonly Border _toastBorder;
    private readonly Border _statusBorder;
    private readonly DispatcherTimer _hideToast = new();
    private (double X, double Y) _anchor = (1, 0);
    private OverlaySettings _look = new();
    // Scales the whole panel; text stays crisp because WPF lays out at the
    // scaled size rather than stretching a bitmap.
    private readonly ScaleTransform _scale = new(1.35, 1.35);
    private bool _showToasts = true;

    public OverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;

        _statusBorder = Pill(_statusIcon, _status);
        _toastBorder = Pill(_toastIcon, _toast);
        _toastBorder.Visibility = Visibility.Collapsed;
        _toastBorder.Margin = new Thickness(0, 6, 0, 0);

        Content = new StackPanel
        {
            Children = { _statusBorder, _toastBorder },
            Margin = new Thickness(16),
            LayoutTransform = _scale,
        };
        _hideToast.Tick += (_, _) =>
        {
            _hideToast.Stop();
            UiMotion.PlayExit(_toastBorder, () =>
            {
                // A new message may have arrived during the fade; it has restarted the timer.
                if (_hideToast.IsEnabled)
                    return;
                _toastBorder.Visibility = Visibility.Collapsed;
                Reposition();
            });
        };
        SizeChanged += (_, _) => Reposition();
        ApplyPalette();
    }

    /// <summary>
    /// Reads the design tokens. Called again when the layout changes, because
    /// this window lives as long as the app and isn't rebuilt with the pages.
    /// </summary>
    public void ApplyPalette()
    {
        var icons = (FontFamily)FindResource("IconFont");
        var text = OverlayBrushes.Text(_look);
        var plate = OverlayBrushes.Plate(_look);
        foreach (var border in new[] { _statusBorder, _toastBorder })
        {
            // Nearly opaque by default: the text has to stay readable over snow and explosions.
            border.Background = plate;
            border.BorderBrush = Palette.Brush("ControlBorder");
            border.CornerRadius = (CornerRadius)FindResource("RadiusControl");
        }
        _status.Foreground = _toast.Foreground = text;
        _statusIcon.FontFamily = _toastIcon.FontFamily = icons;
        ShowLive();
        ShowToastKind();
    }

    private static Border Pill(TextBlock icon, TextBlock text) => new()
    {
        Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, text } },
        BorderThickness = new Thickness(1),
        Padding = new Thickness(12, 7, 12, 7),
        HorizontalAlignment = HorizontalAlignment.Right,
    };

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        var style = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE).ToInt64();
        style |= NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        NativeMethods.SetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE, new IntPtr(style));
        // Best effort: fails on Windows versions before 10 2004; the overlay
        // then works but could appear in monitor captures.
        NativeMethods.SetWindowDisplayAffinity(handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
    }

    public void ApplySettings(OverlaySettings settings)
    {
        _look = settings;
        _anchor = OverlayLayout.AnchorOf(settings);
        _showToasts = settings.ShowToasts;
        _scale.ScaleX = _scale.ScaleY = OverlayLayout.ScaleOf(settings);
        var alignRight = OverlayLayout.AlignsRight(_anchor);
        ApplyPalette();
        _statusBorder.HorizontalAlignment = _toastBorder.HorizontalAlignment = alignRight ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        if (settings.Enabled)
            Show();
        else
            Hide();
        Reposition();
    }

    /// <summary>Sets the status line; empty text hides it (only toasts then appear).</summary>
    public void SetStatus(string text, bool live)
    {
        _status.Text = text;
        _statusBorder.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _live = live;
        ShowLive();
    }

    /// <summary>Filled dot while something is being kept or recorded, hollow ring when not.</summary>
    private void ShowLive()
    {
        _statusIcon.Text = _live ? "\uEA3B" : "\uEA3A";
        _statusIcon.Foreground = Palette.Brush(_live ? "Success" : "TextMuted");
    }

    private void ShowToastKind()
    {
        var (glyph, token) = _toastKind switch
        {
            ToastKind.Success => ("\uE73E", "Success"),
            ToastKind.Warning => ("\uE7BA", "Warning"),
            ToastKind.Error => ("\uEA39", "Danger"),
            _ => ("\uE946", "TextMuted"),
        };
        _toastIcon.Text = glyph;
        _toastIcon.Foreground = Palette.Brush(token);
    }

    public void ShowToast(string text, ToastKind kind, TimeSpan duration)
    {
        if (!_showToasts)
            return;
        _toast.Text = text;
        _toastKind = kind;
        ShowToastKind();
        _toastBorder.Visibility = Visibility.Visible;
        _hideToast.Interval = duration;
        _hideToast.Stop();
        _hideToast.Start();
        Reposition();
        // Played for every message, so two alike in a row still read as two. Comes from the edge the overlay sits on.
        UiMotion.PlayEnter(_toastBorder, OverlayLayout.NearTop(_anchor) ? -ToastSlide : ToastSlide);
    }

    private void Reposition()
    {
        var area = SystemParameters.WorkArea;
        var width = ActualWidth > 0 ? ActualWidth : 360;
        var height = ActualHeight > 0 ? ActualHeight : 80;
        (Left, Top) = OverlayLayout.Place(area.Left, area.Top, area.Width, area.Height, width, height, _anchor);
    }
}

/// <summary>The overlay's colors: the user's own, or the theme's, with the background as solid as they chose.</summary>
/// <remarks>
/// The theme's colors are the ones in use now (a panel's background and the text on it), so the overlay matches the
/// app. Settings calls ApplyPalette again when the theme changes.
/// </remarks>
public static class OverlayBrushes
{
    /// <summary>The theme's panels, nearly opaque: the text has to stay readable over snow and explosions.</summary>
    private const byte ThemeAlpha = 0xE6;

    public static Brush Plate(OverlaySettings settings)
    {
        Brush brush = OverlayLayout.TryParseColor(settings.BackgroundColor, out var r, out var g, out var b)
            ? new SolidColorBrush(Color.FromRgb(r, g, b))
            : new SolidColorBrush(Palette.Color("SurfaceRaised") with { A = ThemeAlpha });
        // Opacity on the brush, not the panel, so the text stays fully visible.
        brush.Opacity *= settings.Opacity;
        brush.Freeze();
        return brush;
    }

    public static Brush Text(OverlaySettings settings) =>
        OverlayLayout.TryParseColor(settings.TextColor, out var r, out var g, out var b)
            ? Frozen(new SolidColorBrush(Color.FromRgb(r, g, b)))
            : Palette.Brush("Text");

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}
