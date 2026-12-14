using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ClipForge.App.Editor;
using ClipForge.Core.Editing;

namespace ClipForge.App.Views;

/// <summary>
/// Editor viewer, stage 3: text items and captions drawn live, and the clip's
/// color look applied to the player with a pixel shader.
/// </summary>
/// <remarks>
/// Text uses <see cref="TextPictures.Draw"/>, the same drawing the export turns
/// into PNGs, scaled from canvas pixels to the viewer, so what's on screen is
/// what gets exported. Positions follow the renderer: the picture's centre sits
/// at (X, Y) of the frame, captions at (0.5, CaptionY), plus any slide offset.
/// Elements are reused per item id so a drag keeps its element across the
/// re-layout each edit triggers.
/// </remarks>
public partial class EditorView
{
    private readonly Dictionary<string, Image> _textImages = [];
    private readonly ColorAdjustEffect _colorEffect = new();

    // Text drag state.
    private string? _dragTextId;
    private Point _dragTextFrom;
    private (double X, double Y) _dragTextStart;
    private int _dragTextCount;

    private void LayoutTexts(double fw, double fh)
    {
        if (_vm?.Project is not { } project)
            return;
        var timeline = project.Timeline;
        var canvas = timeline.Canvas;
        var time = _vm.Playhead;
        var scale = fw / Math.Max(1, canvas.Width);

        // (id, text, style, cx, cy, opacity, animation, size, turn) for everything on screen now.
        var visible = new List<(string Id, string Text, TextStyle Style, double X, double Y, double Alpha, double Dx, double Dy, double Scale, double Rotation)>();
        if (!timeline.TextsHidden)
        {
            foreach (var t in timeline.Texts.Where(t => t.Start <= time && time < t.End).OrderBy(t => t.Track))
            {
                var (alpha, dx, dy) = ItemMotion.At(t.AnimateIn, t.AnimateOut, t.AnimationLength, t.Start, t.Duration, time);
                var local = time - t.Start;
                visible.Add((t.Id, t.Text, t.Style, t.ValueAt(AnimatedProperty.X, local), t.ValueAt(AnimatedProperty.Y, local),
                    alpha * Math.Clamp(t.ValueAt(AnimatedProperty.Opacity, local), 0, 1), dx, dy,
                    Math.Clamp(t.ValueAt(AnimatedProperty.Scale, local), 0.05, 8), t.ValueAt(AnimatedProperty.Rotation, local)));
            }
        }
        if (!timeline.CaptionsHidden && timeline.Captions.FirstOrDefault(c => c.Start <= time && time < c.End) is { } cue)
            visible.Add((cue.Id, cue.Text, timeline.CaptionStyle, 0.5, timeline.CaptionY, 1, 0, 0, 1, 0));
        visible.RemoveAll(v => v.Text.Trim().Length == 0 && !_vm.SelectedIds.Contains(v.Id));

        foreach (var stale in _textImages.Keys.Except(visible.Select(v => v.Id)).ToList())
        {
            TextLayer.Children.Remove(_textImages[stale]);
            _textImages.Remove(stale);
        }
        var z = 0;
        foreach (var v in visible)
        {
            if (!_textImages.TryGetValue(v.Id, out var image))
            {
                image = new Image { Stretch = Stretch.Fill, Tag = v.Id, Cursor = Cursors.SizeAll };
                image.MouseLeftButtonDown += OnTextMouseDown;
                _textImages[v.Id] = image;
                TextLayer.Children.Add(image);
            }
            Panel.SetZIndex(image, z++);
            var (drawing, size) = TextPictures.Draw(v.Text, v.Style, canvas);
            image.Source = new DrawingImage(drawing);
            // A keyed size scales the picture drawn at the style's size, as the export's scale filter does.
            image.Width = Math.Max(1, size.Width * scale * v.Scale);
            image.Height = Math.Max(1, size.Height * scale * v.Scale);
            image.RenderTransformOrigin = new Point(0.5, 0.5);
            image.RenderTransform = Math.Abs(v.Rotation) > 0.01 ? new RotateTransform(v.Rotation) : Transform.Identity;
            image.Opacity = v.Alpha;
            Canvas.SetLeft(image, v.X * fw - image.Width / 2 + v.Dx * fw);
            Canvas.SetTop(image, v.Y * fh - image.Height / 2 + v.Dy * fh);
            // Selected text gets a dashed outline, like a selected overlay.
            image.Effect = null;
            if (_vm.SelectedIds.Contains(v.Id))
                image.Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = Themes.Palette.Color("ViewerAccent"), ShadowDepth = 0, BlurRadius = 10, Opacity = 1 };
        }
    }

    /// <summary>The clip's color look on the player (and the blur backdrop that mirrors it).</summary>
    private void ApplyLook(TimelineClip? clip)
    {
        if (clip?.Color is { } look)
        {
            _colorEffect.Apply(look);
            PictureHost.Effect = _colorEffect;
        }
        else
        {
            PictureHost.Effect = null;
        }
    }

    private void OnTextMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null || sender is not Image { Tag: string id } || EyedropperButton.IsChecked == true)
            return;
        if (!_vm.SelectedIds.Contains(id))
            _vm.SelectClips([id]);
        // Captions sit at a fixed spot (Text tab → position); only text items move.
        if (_vm.Timeline.Texts.FirstOrDefault(t => t.Id == id) is not { } text || _vm.Timeline.TextsLocked)
        {
            e.Handled = true;
            return;
        }
        _vm.IsPlaying = false;
        _dragTextId = id;
        _dragTextFrom = e.GetPosition(TextLayer);
        // Start from where it is at the playhead (keyframed position or the fixed one).
        _dragTextStart = (text.ValueAt(AnimatedProperty.X, _vm.Playhead - text.Start), text.ValueAt(AnimatedProperty.Y, _vm.Playhead - text.Start));
        _dragTextCount++;
        TextLayer.CaptureMouse();
        e.Handled = true;
    }

    private void OnTextLayerMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragTextId is null || _vm is null || FrameCanvas.Width <= 0 || FrameCanvas.Height <= 0)
            return;
        var at = e.GetPosition(TextLayer);
        var x = Math.Clamp(_dragTextStart.X + (at.X - _dragTextFrom.X) / FrameCanvas.Width, 0, 1);
        var y = Math.Clamp(_dragTextStart.Y + (at.Y - _dragTextFrom.Y) / FrameCanvas.Height, 0, 1);
        // Snap to the centre lines: titles are usually centred.
        if (Math.Abs(x - 0.5) < 0.015)
            x = 0.5;
        if (Math.Abs(y - 0.5) < 0.015)
            y = 0.5;
        _vm.SetTextPosition(x, y, $"text-drag-{_dragTextCount}");
    }

    private void OnTextLayerMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragTextId is null)
            return;
        _dragTextId = null;
        TextLayer.ReleaseMouseCapture();
        e.Handled = true;
    }
}
