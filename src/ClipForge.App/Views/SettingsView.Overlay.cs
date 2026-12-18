using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipForge.App.Services;
using ClipForge.App.ViewModels;
using ClipForge.Core.Settings;

namespace ClipForge.App.Views;

// The overlay preview in Settings: a small picture of the screen with the overlay on it, drawn with the overlay's own
// colors and placed by the same layout code. Dragging it sets a free position.
public partial class SettingsView
{
    /// <summary>
    /// Bigger than true scale on purpose: at a fifth of the screen the text would be a few pixels tall. The place and
    /// the colors are exact; the size is shown relative to the slider.
    /// </summary>
    private const double SampleScale = 0.5;

    private SettingsViewModel? _overlayModel;
    private Point? _dragGrab;

    private void HookOverlayPreview()
    {
        DataContextChanged += (_, _) => WatchOverlay(DataContext as SettingsViewModel);
        OverlayCanvas.SizeChanged += (_, _) => DrawOverlaySample();
        OverlaySample.SizeChanged += (_, _) => DrawOverlaySample();
        WatchOverlay(DataContext as SettingsViewModel);
    }

    private void WatchOverlay(SettingsViewModel? model)
    {
        if (_overlayModel is not null)
            _overlayModel.PropertyChanged -= OnOverlayModelChanged;
        _overlayModel = model;
        if (model is not null)
            model.PropertyChanged += OnOverlayModelChanged;
        DrawOverlaySample();
    }

    private void OnOverlayModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.OverlayLook) or nameof(SettingsViewModel.OverlayAnchor) or null or "")
            DrawOverlaySample();
    }

    private void DrawOverlaySample()
    {
        if (_overlayModel is not { } model)
            return;
        var look = model.OverlayLook;
        OverlaySample.Background = OverlayBrushes.Plate(look);
        OverlaySample.BorderBrush = Themes.Palette.Brush("ControlBorder");
        OverlaySample.CornerRadius = (CornerRadius)FindResource("RadiusControl");
        OverlaySampleText.Foreground = OverlayBrushes.Text(look);
        OverlaySampleScale.ScaleX = OverlaySampleScale.ScaleY = OverlayLayout.ScaleOf(look) * SampleScale;
        var (left, top) = OverlayLayout.Place(0, 0, OverlayCanvas.ActualWidth, OverlayCanvas.ActualHeight,
            OverlaySample.ActualWidth, OverlaySample.ActualHeight, model.OverlayAnchor);
        Canvas.SetLeft(OverlaySample, left);
        Canvas.SetTop(OverlaySample, top);
    }

    private void OnOverlaySampleDown(object sender, MouseButtonEventArgs e)
    {
        _dragGrab = e.GetPosition(OverlaySample);
        OverlaySample.CaptureMouse();
        e.Handled = true;
    }

    private void OnOverlaySampleMove(object sender, MouseEventArgs e)
    {
        if (_dragGrab is not { } grab || _overlayModel is not { } model)
            return;
        // Back from a spot on the picture to the fractions the setting stores (see OverlayLayout.Place).
        var at = e.GetPosition(OverlayCanvas);
        var roomX = Math.Max(1, OverlayCanvas.ActualWidth - OverlaySample.ActualWidth);
        var roomY = Math.Max(1, OverlayCanvas.ActualHeight - OverlaySample.ActualHeight);
        // LayoutTransform scales the grab point too, so it's measured in the scaled size.
        var scale = OverlaySampleScale.ScaleX;
        model.SetOverlayPosition((at.X - grab.X * scale) / roomX, (at.Y - grab.Y * scale) / roomY);
    }

    private void OnOverlaySampleUp(object sender, MouseButtonEventArgs e)
    {
        _dragGrab = null;
        OverlaySample.ReleaseMouseCapture();
    }
}
