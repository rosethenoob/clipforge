using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using ClipForge.Core.Editing;

namespace ClipForge.App.Views;

/// <summary>
/// Editor viewer, V2 overlays: shows pictures and GIFs (first frame) and video
/// overlays (a thumbnail) at their rectangle, lets the selected one be dragged
/// or resized, and samples a colour for green screen with the eyedropper.
/// </summary>
/// <remarks>
/// Placement matches the export exactly: the picture is fitted inside its
/// rectangle and centred there (TimelineRenderer.AppendOverlay). Green screen
/// is not applied live; the Overlay panel says to render a preview for that.
/// Elements are reused per overlay id so a drag keeps its element across the
/// re-layout every edit triggers.
/// </remarks>
public partial class EditorView
{
    private const double HandleSize = 10;

    private readonly Dictionary<string, Image> _overlayImages = [];
    private readonly Dictionary<string, BitmapSource?> _stillCache = new(StringComparer.OrdinalIgnoreCase);
    private Rectangle? _selectionBox;
    private Rectangle? _resizeHandle;

    // Drag state: which overlay, move or resize, where it started.
    private string? _dragOverlayId;
    private bool _dragResize;
    private Point _dragFrom;
    // Where the overlay was at the playhead when the drag began: corner and shown width.
    private (double X, double Y, double Width) _dragStart;
    private int _dragCount;

    private void LayoutOverlays(double fw, double fh)
    {
        if (_vm?.Project is not { } project)
            return;
        var timeline = project.Timeline;
        var time = _vm.Playhead;
        var visible = timeline.OverlaysHidden
            ? []
            : timeline.Overlays.Where(o => o.Start <= time && time < o.End).ToList();

        foreach (var stale in _overlayImages.Keys.Except(visible.Select(o => o.Id)).ToList())
        {
            OverlayLayer.Children.Remove(_overlayImages[stale]);
            _overlayImages.Remove(stale);
        }

        Rect? selectedBounds = null;
        var z = 0;
        foreach (var overlay in visible)
        {
            if (!_overlayImages.TryGetValue(overlay.Id, out var image))
            {
                image = new Image { Stretch = Stretch.Uniform, Tag = overlay.Id, Cursor = Cursors.SizeAll };
                image.MouseLeftButtonDown += OnOverlayMouseDown;
                _overlayImages[overlay.Id] = image;
                OverlayLayer.Children.Add(image);
            }
            Panel.SetZIndex(image, z++);
            var source = OverlayPicture(overlay);
            image.Source = source;

            // Fit inside the box, centred on the box's centre, like the export's scale +
            // overlay offsets. Keyframes move the corner and scale/rotate around the centre.
            var local = time - overlay.Start;
            var scale = Math.Clamp(overlay.ValueAt(AnimatedProperty.Scale, local), 0.05, 8);
            var boxW = overlay.Rect.Width * fw;
            var boxH = overlay.Rect.Height * fh;
            var centreX = overlay.ValueAt(AnimatedProperty.X, local) * fw + boxW / 2;
            var centreY = overlay.ValueAt(AnimatedProperty.Y, local) * fh + boxH / 2;
            var aspect = source is { PixelWidth: > 0, PixelHeight: > 0 } ? (double)source.PixelWidth / source.PixelHeight : boxW / Math.Max(1, boxH);
            var w = Math.Min(boxW, boxH * aspect) * scale;
            var h = w / aspect;
            image.Width = Math.Max(1, w);
            image.Height = Math.Max(1, h);
            image.RenderTransformOrigin = new Point(0.5, 0.5);
            var rotation = overlay.ValueAt(AnimatedProperty.Rotation, local);
            image.RenderTransform = Math.Abs(rotation) > 0.01 ? new RotateTransform(rotation) : Transform.Identity;
            // Opacity and in/out animation, by the same ItemMotion rule the export follows.
            var (alpha, slideX, slideY) = ItemMotion.At(overlay.AnimateIn, overlay.AnimateOut, overlay.AnimationLength, overlay.Start, overlay.Duration, time);
            image.Opacity = Math.Clamp(overlay.ValueAt(AnimatedProperty.Opacity, local), 0, 1) * alpha;
            Canvas.SetLeft(image, centreX - w / 2 + slideX * fw);
            Canvas.SetTop(image, centreY - h / 2 + slideY * fh);
            if (_vm.SelectedIds.Contains(overlay.Id))
                selectedBounds = new Rect(centreX - boxW * scale / 2, centreY - boxH * scale / 2, boxW * scale, boxH * scale);
        }
        ShowSelection(selectedBounds, z);
    }

    /// <summary>The picture shown for an overlay: the file itself for stills and GIFs, a thumbnail for video.</summary>
    private BitmapSource? OverlayPicture(OverlayClip overlay)
    {
        if (_vm?.Project?.MediaById.GetValueOrDefault(overlay.MediaId) is not { } media)
            return null;
        if (media.Kind == MediaKind.Video)
            return _vm.Previews.Thumbnails(media)?.At(Ticks.ToSeconds(overlay.SourceIn));
        if (_stillCache.TryGetValue(media.Path, out var cached))
            return cached;
        BitmapSource? bitmap = null;
        try
        {
            if (File.Exists(media.Path))
            {
                // OnLoad + Freeze: the file isn't kept open (the user may edit it), and
                // decoding at preview size keeps big photos from costing hundreds of MB.
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 960;
                image.UriSource = new Uri(media.Path);
                image.EndInit();
                image.Freeze();
                bitmap = image;
            }
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException or ArgumentException)
        {
            bitmap = null; // unreadable picture: shown as nothing, the export reports the real error
        }
        _stillCache[media.Path] = bitmap;
        return bitmap;
    }

    private void ShowSelection(Rect? bounds, int z)
    {
        if (_selectionBox is null)
        {
            var accent = (Brush)FindResource("ViewerAccentBrush");
            _selectionBox = new Rectangle { Stroke = accent, StrokeThickness = 1.5, StrokeDashArray = [4, 3], IsHitTestVisible = false };
            _resizeHandle = new Rectangle { Width = HandleSize, Height = HandleSize, Fill = accent, Cursor = Cursors.SizeNWSE, ToolTip = "Drag to resize" };
            _resizeHandle.MouseLeftButtonDown += OnResizeHandleDown;
            OverlayLayer.Children.Add(_selectionBox);
            OverlayLayer.Children.Add(_resizeHandle);
        }
        var show = bounds is not null && !(_vm?.Timeline.OverlaysLocked ?? true);
        _selectionBox.Visibility = bounds is not null ? Visibility.Visible : Visibility.Collapsed;
        _resizeHandle!.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (bounds is not { } r)
            return;
        _selectionBox.Width = r.Width;
        _selectionBox.Height = r.Height;
        Canvas.SetLeft(_selectionBox, r.X);
        Canvas.SetTop(_selectionBox, r.Y);
        Canvas.SetLeft(_resizeHandle, r.Right - HandleSize / 2);
        Canvas.SetTop(_resizeHandle, r.Bottom - HandleSize / 2);
        Panel.SetZIndex(_selectionBox, z + 1);
        Panel.SetZIndex(_resizeHandle, z + 2);
    }

    private void OnOverlayMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null || sender is not Image { Tag: string id } || EyedropperButton.IsChecked == true)
            return;
        if (!_vm.SelectedIds.Contains(id))
            _vm.Inspect(id);
        BeginOverlayDrag(id, resize: false, e);
    }

    private void OnResizeHandleDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm?.SelectedOverlay is { } overlay)
            BeginOverlayDrag(overlay.Id, resize: true, e);
    }

    private void BeginOverlayDrag(string id, bool resize, MouseButtonEventArgs e)
    {
        if (_vm?.Timeline.Overlays.FirstOrDefault(o => o.Id == id) is not { } overlay || _vm.Timeline.OverlaysLocked)
            return;
        _vm.IsPlaying = false;
        _dragOverlayId = id;
        _dragResize = resize;
        _dragFrom = e.GetPosition(OverlayLayer);
        var local = _vm.Playhead - overlay.Start;
        _dragStart = (overlay.ValueAt(AnimatedProperty.X, local), overlay.ValueAt(AnimatedProperty.Y, local),
            overlay.Rect.Width * overlay.ValueAt(AnimatedProperty.Scale, local));
        _dragCount++;
        OverlayLayer.CaptureMouse();
        e.Handled = true;
    }

    private void OnOverlayMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragOverlayId is null || _vm is null || FrameCanvas.Width <= 0 || FrameCanvas.Height <= 0)
            return;
        var at = e.GetPosition(OverlayLayer);
        var dx = (at.X - _dragFrom.X) / FrameCanvas.Width;
        var dy = (at.Y - _dragFrom.Y) / FrameCanvas.Height;
        // One merge key per drag, so the whole drag is one undo step. The view
        // model decides between the fixed rectangle and a keyframe at the playhead.
        if (_dragResize)
            _vm.ResizeOverlayTo(Math.Max(0.02, _dragStart.Width + dx), $"overlay-drag-{_dragCount}");
        else
            _vm.MoveOverlayTo(_dragStart.X + dx, _dragStart.Y + dy, $"overlay-drag-{_dragCount}");
    }

    private void OnOverlayMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragOverlayId is null)
            return;
        _dragOverlayId = null;
        OverlayLayer.ReleaseMouseCapture();
        e.Handled = true;
    }

    /// <summary>Eyedropper: picks the colour under the click from what the viewer shows.</summary>
    private void OnFramePreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (EyedropperButton.IsChecked != true || _vm is null || Frame.ActualWidth < 1 || Frame.ActualHeight < 1)
            return;
        var at = e.GetPosition(Frame);
        var bitmap = new RenderTargetBitmap((int)Frame.ActualWidth, (int)Frame.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(Frame);
        var x = Math.Clamp((int)at.X, 0, bitmap.PixelWidth - 1);
        var y = Math.Clamp((int)at.Y, 0, bitmap.PixelHeight - 1);
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        _vm.PickChromaColor(pixel[2], pixel[1], pixel[0]); // BGRA
        EyedropperButton.IsChecked = false;
        e.Handled = true;
    }
}
