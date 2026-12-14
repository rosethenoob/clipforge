using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipForge.Core.Editing;

namespace ClipForge.App.Editor;

/// <summary>
/// Draws text items and captions. The live preview shows the drawing directly
/// and the export overlays a PNG of the very same drawing, so text looks
/// identical in both (no ffmpeg drawtext: no font files, escaping or emoji
/// surprises).
/// </summary>
/// <remarks>
/// Everything is drawn at canvas scale (font size = style size × canvas height);
/// the preview scales the picture down to the viewer. PNGs are cached under
/// <c>&lt;data&gt;\cache\text</c> by a hash of the text, style and canvas, so an
/// export only draws what changed. Must run on the UI thread (WPF rendering).
/// </remarks>
public static class TextPictures
{
    /// <summary>Text wraps at this fraction of the frame width.</summary>
    private const double WrapWidth = 0.9;

    private static readonly Dictionary<string, (Drawing Drawing, Size Size)> Drawings = [];

    /// <summary>The drawing for <paramref name="text"/> at canvas scale, and its size in canvas pixels.</summary>
    public static (Drawing Drawing, Size Size) Draw(string text, TextStyle style, CanvasSettings canvas)
    {
        var key = Key(text, style, canvas);
        if (Drawings.TryGetValue(key, out var cached))
            return cached;
        if (Drawings.Count > 400)
            Drawings.Clear(); // bounded: a long caption list edited for a while shouldn't grow forever

        var fontPx = Math.Max(4, style.Size * canvas.Height);
        var typeface = new Typeface(new FontFamily(style.Font), style.Italic ? FontStyles.Italic : FontStyles.Normal,
            style.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
        var formatted = new FormattedText(string.IsNullOrEmpty(text) ? " " : text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            typeface, fontPx, Brushes.White, 1.0)
        {
            MaxTextWidth = canvas.Width * WrapWidth,
            TextAlignment = style.Align switch { TextAlign.Left => TextAlignment.Left, TextAlign.Right => TextAlignment.Right, _ => TextAlignment.Center },
        };
        var geometry = formatted.BuildGeometry(new Point(0, 0));
        var glyphs = geometry.Bounds;
        double left = glyphs.IsEmpty ? 0 : glyphs.Left, right = glyphs.IsEmpty ? fontPx : glyphs.Right;
        // Vertical extent from the line layout, not the glyphs, so "ace" and "Ally" sit at the same height.
        double top = 0, bottom = formatted.Height;

        var outlinePx = style.Outline * fontPx;
        var boxPadX = style.Box ? fontPx * 0.35 : 0;
        var boxPadY = style.Box ? fontPx * 0.15 : 0;
        var marginX = Math.Ceiling(outlinePx + boxPadX + 2);
        var marginY = Math.Ceiling(outlinePx + boxPadY + 2);
        var area = new Rect(left - marginX, top - marginY, right - left + 2 * marginX, bottom - top + 2 * marginY);

        var group = new DrawingGroup { Transform = new TranslateTransform(-area.X, -area.Y) };
        if (style.Box)
        {
            var box = new RectangleGeometry(new Rect(left - boxPadX, top - boxPadY, right - left + 2 * boxPadX, bottom - top + 2 * boxPadY), fontPx * 0.25, fontPx * 0.25);
            group.Children.Add(new GeometryDrawing(Brush(style.BoxColor, style.BoxOpacity), null, box));
        }
        if (outlinePx > 0)
        {
            // Stroke twice the width under the fill: the inner half is covered, leaving an outline of outlinePx.
            var pen = new Pen(Brush(style.OutlineColor, 1), outlinePx * 2) { LineJoin = PenLineJoin.Round };
            group.Children.Add(new GeometryDrawing(null, pen, geometry));
        }
        group.Children.Add(new GeometryDrawing(Brush(style.Color, 1), null, geometry));
        // A transparent frame fixes the drawing's bounds to the padded area (DrawingImage sizes to its content).
        group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(area)));
        group.Freeze();

        var result = ((Drawing)group, new Size(Math.Ceiling(area.Width), Math.Ceiling(area.Height)));
        Drawings[key] = result;
        return result;
    }

    /// <summary>PNGs for every visible text item and caption, for <see cref="RenderOptions.TextImages"/>.</summary>
    public static IReadOnlyDictionary<string, TextImage> Prepare(Timeline timeline, string cacheDirectory)
    {
        Directory.CreateDirectory(cacheDirectory);
        var images = new Dictionary<string, TextImage>();
        var items = new List<(string Id, string Text, TextStyle Style)>();
        if (!timeline.TextsHidden)
            items.AddRange(timeline.Texts.Where(t => t.Text.Trim().Length > 0).Select(t => (t.Id, t.Text, t.Style)));
        if (!timeline.CaptionsHidden)
            items.AddRange(timeline.Captions.Where(c => c.Text.Trim().Length > 0).Select(c => (c.Id, c.Text, timeline.CaptionStyle)));
        foreach (var (id, text, style) in items)
        {
            var (drawing, size) = Draw(text, style, timeline.Canvas);
            var path = Path.Combine(cacheDirectory, Key(text, style, timeline.Canvas) + ".png");
            if (!File.Exists(path))
                SavePng(drawing, size, path);
            images[id] = new TextImage(path, (int)size.Width, (int)size.Height);
        }
        return images;
    }

    private static void SavePng(Drawing drawing, Size size, string path)
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
            context.DrawDrawing(drawing);
        var bitmap = new RenderTargetBitmap(Math.Max(1, (int)size.Width), Math.Max(1, (int)size.Height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        // Write then rename, so a half-written file never gets reused from the cache.
        var temporary = path + ".tmp";
        using (var stream = File.Create(temporary))
            encoder.Save(stream);
        File.Move(temporary, path, overwrite: true);
    }

    private static SolidColorBrush Brush(string hex, double opacity)
    {
        var color = Colors.White;
        if (hex is { Length: 6 } && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        color.A = (byte)Math.Round(Math.Clamp(opacity, 0, 1) * 255);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static string Key(string text, TextStyle style, CanvasSettings canvas)
    {
        var description = string.Create(CultureInfo.InvariantCulture, $"{canvas.Width}x{canvas.Height}|{style}|{text}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(description)))[..24].ToLowerInvariant();
    }
}
