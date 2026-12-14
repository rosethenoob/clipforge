using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using ClipForge.App.Editor;
using ClipForge.Core.Editing;

namespace ClipForge.App.Views;

/// <summary>
/// Editor viewer, blurs: shows them live on the picture, draws new ones, and lets the selected one be moved and resized.
/// </summary>
/// <remarks>
/// Each blur is a copy of the whole picture (a VisualBrush of the player) that is pixelated, blurred or filled, with
/// everything outside the blur's area clipped away. WHY the whole picture and not only the area: the blocks then sit
/// where the export puts them, and a soft blur has real picture around it to mix in, so it doesn't fade at its edges.
///
/// The copies lie in PictureHost together with the player. The blurred background fill mirrors PictureHost, so it
/// never shows what a blur hides. The clip's color look is on PictureHost too, because the export blurs first.
/// </remarks>
public partial class EditorView
{
    private const double BlurHandleSize = 10;

    /// <summary>One blur on screen. Reused while the blur exists, so playback doesn't rebuild it for every frame.</summary>
    private sealed class BlurVisual
    {
        public required Canvas Host { get; init; }
        public required Rectangle Fill { get; init; }
        public VisualBrush? Brush { get; set; }
        public PixelateEffect? Pixelate { get; set; }
        public BlurEffect? Soft { get; set; }
    }

    private readonly Dictionary<string, BlurVisual> _blurVisuals = [];
    private readonly List<Rectangle> _blurHandles = [];
    private Rectangle? _blurOutline;
    private Rectangle? _blurRubberBand;
    /// <summary>Where the picture lies in the frame (frame coordinates), for turning mouse points into picture fractions.</summary>
    private Rect _picture;

    private enum BlurDrag { None, Draw, Move, Resize }

    private BlurDrag _blurDrag;
    private Point _blurDragFrom;
    private OverlayRect _blurDragStart = new(0, 0, 0, 0);
    /// <summary>The corner the blur's keyframes store (before the size multiplier), when the drag began.</summary>
    private Point _blurDragCorner;
    private (int X, int Y) _blurHandle;
    private int _blurDragCount;

    private void LayoutBlurs(TimelineClip? clip, MediaRef? media, double mediaWidth, double mediaHeight)
    {
        if (_vm?.Project is null)
            return;
        var sourceTime = clip is null ? 0 : TimelineLayout.SourceTimeAt(_vm.Timeline, _clipIndex, _vm.Playhead);
        var visible = clip?.Blurs.Where(b => b.IsActive(clip, media, sourceTime)).ToList() ?? [];
        foreach (var stale in _blurVisuals.Keys.Except(visible.Select(b => b.Id)).ToList())
        {
            BlurLayer.Children.Remove(_blurVisuals[stale].Host);
            _blurVisuals.Remove(stale);
        }

        Rect? selected = null;
        var z = 0;
        foreach (var blur in visible)
        {
            if (!_blurVisuals.TryGetValue(blur.Id, out var visual))
            {
                visual = CreateBlurVisual(blur.Id);
                _blurVisuals[blur.Id] = visual;
                BlurLayer.Children.Add(visual.Host);
            }
            Panel.SetZIndex(visual.Host, z++);
            var at = blur.RectAt(sourceTime);
            var area = new Rect(at.X * _picture.Width, at.Y * _picture.Height, Math.Max(1, at.Width * _picture.Width), Math.Max(1, at.Height * _picture.Height));
            visual.Host.Width = _picture.Width;
            visual.Host.Height = _picture.Height;
            visual.Host.Clip = blur.Shape == BlurShape.Oval ? new EllipseGeometry(area) : new RectangleGeometry(area);
            visual.Fill.Cursor = _vm.VideoLocked ? null : Cursors.SizeAll;
            ApplyBlurStyle(visual, blur, mediaWidth, mediaHeight);
            if (_vm.SelectedIds.Contains(blur.Id))
                selected = new Rect(_picture.X + area.X, _picture.Y + area.Y, area.Width, area.Height);
        }
        ShowBlurTools(selected);
    }

    private BlurVisual CreateBlurVisual(string id)
    {
        var fill = new Rectangle { Tag = id };
        fill.MouseLeftButtonDown += OnBlurMouseDown;
        return new BlurVisual { Fill = fill, Host = new Canvas { Children = { fill } } };
    }

    private void ApplyBlurStyle(BlurVisual visual, BlurRegion blur, double mediaWidth, double mediaHeight)
    {
        var shortSide = (int)Math.Min(mediaWidth, mediaHeight);
        // The soft blur mixes in what's around each point. Mirrored picture past the edges gives it something to mix,
        // where an edge would turn see-through.
        var margin = 0.0;
        switch (blur.Style)
        {
            case BlurStyle.Solid:
                visual.Fill.Effect = null;
                visual.Fill.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + blur.FillHex));
                break;
            case BlurStyle.Blur:
                // WPF's radius reaches about three times as far as the sigma ffmpeg takes.
                var radius = Math.Min(200, blur.SigmaFor(shortSide) * 3 * _picture.Width / Math.Max(1, mediaWidth));
                margin = radius;
                visual.Soft ??= new BlurEffect { RenderingBias = RenderingBias.Performance };
                visual.Soft.Radius = radius;
                visual.Fill.Effect = visual.Soft;
                visual.Fill.Fill = PictureBrush(visual, margin);
                break;
            default:
                var block = blur.BlockFor(shortSide);
                visual.Pixelate ??= new PixelateEffect();
                visual.Pixelate.SetBlocks(mediaWidth / block, mediaHeight / block);
                visual.Fill.Effect = visual.Pixelate;
                visual.Fill.Fill = PictureBrush(visual, 0);
                break;
        }
        visual.Fill.Width = _picture.Width + 2 * margin;
        visual.Fill.Height = _picture.Height + 2 * margin;
        Canvas.SetLeft(visual.Fill, -margin);
        Canvas.SetTop(visual.Fill, -margin);
    }

    private VisualBrush PictureBrush(BlurVisual visual, double margin)
    {
        visual.Brush ??= new VisualBrush(Player) { Stretch = Stretch.Fill, TileMode = TileMode.FlipXY, ViewportUnits = BrushMappingMode.Absolute };
        visual.Brush.Viewport = new Rect(margin, margin, Math.Max(1, _picture.Width), Math.Max(1, _picture.Height));
        return visual.Brush;
    }

    // ---- Selection, moving, resizing ---------------------------------------------

    private void ShowBlurTools(Rect? selected)
    {
        if (_blurOutline is null)
        {
            var accent = (Brush)FindResource("ViewerAccentBrush");
            _blurOutline = new Rectangle { Stroke = accent, StrokeThickness = 1.5, StrokeDashArray = [4, 3], IsHitTestVisible = false };
            _blurRubberBand = new Rectangle
            {
                Stroke = accent, StrokeThickness = 1.5, Fill = new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)), IsHitTestVisible = false, Visibility = Visibility.Collapsed,
            };
            BlurToolLayer.Children.Add(_blurOutline);
            BlurToolLayer.Children.Add(_blurRubberBand);
            foreach (var (x, y) in new[] { (-1, -1), (0, -1), (1, -1), (1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0) })
            {
                var handle = new Rectangle
                {
                    Width = BlurHandleSize, Height = BlurHandleSize, Fill = accent, Tag = (x, y), ToolTip = "Drag to resize",
                    Cursor = x == 0 ? Cursors.SizeNS : y == 0 ? Cursors.SizeWE : x == y ? Cursors.SizeNWSE : Cursors.SizeNESW,
                };
                handle.MouseLeftButtonDown += OnBlurHandleDown;
                _blurHandles.Add(handle);
                BlurToolLayer.Children.Add(handle);
            }
        }
        // While the tool is on, the layer takes the mouse so the drag can start anywhere on the picture.
        BlurToolLayer.Background = _vm!.IsDrawingBlur ? Brushes.Transparent : null;
        BlurToolLayer.Cursor = _vm.IsDrawingBlur ? Cursors.Cross : null;
        var show = selected is not null && !_vm.IsDrawingBlur && !_vm.IsPlaying;
        _blurOutline.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        // An animated size is one number, so the sides can't be pulled separately.
        var cornersOnly = _vm.SelectedBlur?.IsAnimated(AnimatedProperty.Scale) == true;
        foreach (var handle in _blurHandles)
        {
            var (x, y) = ((int, int))handle.Tag;
            handle.Visibility = show && !_vm.VideoLocked && !(cornersOnly && (x == 0 || y == 0)) ? Visibility.Visible : Visibility.Collapsed;
            if (selected is { } r)
            {
                Canvas.SetLeft(handle, r.X + (x + 1) / 2.0 * r.Width - BlurHandleSize / 2);
                Canvas.SetTop(handle, r.Y + (y + 1) / 2.0 * r.Height - BlurHandleSize / 2);
            }
        }
        if (selected is { } box)
        {
            _blurOutline.Width = box.Width;
            _blurOutline.Height = box.Height;
            Canvas.SetLeft(_blurOutline, box.X);
            Canvas.SetTop(_blurOutline, box.Y);
        }
    }

    private void OnBlurMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null || sender is not Rectangle { Tag: string id } || EyedropperButton.IsChecked == true)
            return;
        if (!_vm.SelectedIds.Contains(id) || _vm.SelectedIds.Count > 1)
            _vm.Inspect(id);
        BeginBlurDrag(BlurDrag.Move, e);
    }

    private void OnBlurHandleDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Rectangle { Tag: (int x, int y) })
            return;
        _blurHandle = (x, y);
        BeginBlurDrag(BlurDrag.Resize, e);
    }

    private void BeginBlurDrag(BlurDrag drag, MouseButtonEventArgs e)
    {
        if (_vm?.SelectedBlur is not { } blur || _vm.VideoLocked || _clipIndex < 0)
            return;
        _vm.IsPlaying = false;
        var sourceTime = TimelineLayout.SourceTimeAt(_vm.Timeline, _clipIndex, _vm.Playhead);
        _blurDrag = drag;
        _blurDragFrom = e.GetPosition(BlurToolLayer);
        _blurDragStart = blur.RectAt(sourceTime);
        _blurDragCorner = new Point(blur.ValueAt(AnimatedProperty.X, sourceTime), blur.ValueAt(AnimatedProperty.Y, sourceTime));
        _blurDragCount++;
        BlurToolLayer.CaptureMouse();
        e.Handled = true;
    }

    private void OnBlurLayerMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is not { IsDrawingBlur: true })
            return;
        _blurDrag = BlurDrag.Draw;
        _blurDragFrom = e.GetPosition(BlurToolLayer);
        BlurToolLayer.CaptureMouse();
        e.Handled = true;
    }

    private void OnBlurLayerMouseMove(object sender, MouseEventArgs e)
    {
        if (_vm is null || _blurDrag == BlurDrag.None || _picture.Width < 1 || _picture.Height < 1)
            return;
        var at = e.GetPosition(BlurToolLayer);
        var dx = (at.X - _blurDragFrom.X) / _picture.Width;
        var dy = (at.Y - _blurDragFrom.Y) / _picture.Height;
        // One merge key per drag, so the whole drag is one undo step.
        var key = $"blur-drag-{_blurDragCount}";
        switch (_blurDrag)
        {
            case BlurDrag.Draw:
                var band = new Rect(_blurDragFrom, at);
                band.Intersect(_picture);
                _blurRubberBand!.Visibility = band.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
                if (!band.IsEmpty)
                {
                    _blurRubberBand.Width = band.Width;
                    _blurRubberBand.Height = band.Height;
                    Canvas.SetLeft(_blurRubberBand, band.X);
                    Canvas.SetTop(_blurRubberBand, band.Y);
                }
                break;
            case BlurDrag.Move:
                _vm.MoveBlurTo(_blurDragCorner.X + dx, _blurDragCorner.Y + dy, key);
                break;
            case BlurDrag.Resize:
                _vm.ResizeBlurTo(ResizedArea(dx, dy), key);
                break;
        }
    }

    /// <summary>The dragged blur's new area: the grabbed sides follow the mouse, the others stay where they are.</summary>
    private OverlayRect ResizedArea(double dx, double dy)
    {
        const double min = TimelineEdits.MinBlurSize;
        var r = _blurDragStart;
        if (_vm!.SelectedBlur?.IsAnimated(AnimatedProperty.Scale) == true)
        {
            // Animated sizes grow around the center, so both sides move: twice the change.
            var w = Math.Max(min, r.Width + 2 * dx * _blurHandle.X);
            return new OverlayRect(r.X, r.Y, w, r.Height * w / Math.Max(min, r.Width));
        }
        double left = r.X, top = r.Y, right = r.X + r.Width, bottom = r.Y + r.Height;
        if (_blurHandle.X < 0)
            left = Math.Clamp(left + dx, 0, right - min);
        else if (_blurHandle.X > 0)
            right = Math.Clamp(right + dx, left + min, 1);
        if (_blurHandle.Y < 0)
            top = Math.Clamp(top + dy, 0, bottom - min);
        else if (_blurHandle.Y > 0)
            bottom = Math.Clamp(bottom + dy, top + min, 1);
        return new OverlayRect(left, top, right - left, bottom - top);
    }

    private void OnBlurLayerMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_blurDrag == BlurDrag.None)
            return;
        var drew = _blurDrag == BlurDrag.Draw;
        var at = e.GetPosition(BlurToolLayer);
        EndBlurDrag();
        e.Handled = true;
        if (!drew || _vm is null || _picture.Width < 1 || _picture.Height < 1)
            return;
        var band = new Rect(_blurDragFrom, at);
        // A click without a drag puts a medium blur there.
        if (band.Width < 6 && band.Height < 6)
            band = new Rect(at.X - _picture.Width * 0.1, at.Y - _picture.Height * 0.1, _picture.Width * 0.2, _picture.Height * 0.2);
        band.Intersect(_picture);
        if (band.IsEmpty)
            return;
        _vm.AddBlurAt(new OverlayRect((band.X - _picture.X) / _picture.Width, (band.Y - _picture.Y) / _picture.Height,
            band.Width / _picture.Width, band.Height / _picture.Height));
    }

    // Alt+Tab during a drag, for example: the drag ends where it is.
    private void OnBlurLayerLostCapture(object sender, MouseEventArgs e) => EndBlurDrag();

    private void EndBlurDrag()
    {
        _blurDrag = BlurDrag.None;
        if (_blurRubberBand is not null)
            _blurRubberBand.Visibility = Visibility.Collapsed;
        if (BlurToolLayer.IsMouseCaptured)
            BlurToolLayer.ReleaseMouseCapture();
    }
}
