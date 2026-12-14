using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipForge.Core.Library;

namespace ClipForge.App.Editor;

/// <summary>
/// Draws a <see cref="ScreenshotDocument"/> as one WPF drawing in image
/// pixels. The markup window shows that drawing zoomed, and saving renders
/// the same drawing at full size, so the saved copy matches the screen.
/// </summary>
/// <remarks>
/// One renderer per window, used on the UI thread only. It caches:
/// - the BASE image (original turned and cropped) and its pixels, rebuilt
///   only when rotation or crop changes;
/// - each blur box's pixelated patch, keyed by mark id, rectangle and block
///   size, so moving another mark doesn't redo the mosaic.
///
/// BLUR pixelates the base image's ORIGINAL pixels under its box, so marks
/// drawn before a blur box are hidden by it too; that is what "hide this"
/// should mean.
/// </remarks>
internal sealed class AnnotationRenderer(BitmapSource original)
{
    private readonly BitmapSource _original = original;
    private (int Rotation, CropRect Crop)? _baseKey;
    private BitmapSource _base = original; // replaced on first Build
    private byte[] _basePixels = [];
    private readonly Dictionary<string, (Int32Rect Area, int Block, BitmapSource Patch)> _blurCache = [];

    private static readonly Brush ShadowBrush = Frozen(new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)));
    private static readonly Brush TextOutlineBrush = Frozen(new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)));
    private static readonly Brush CropShade = Frozen(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)));
    private static readonly DashStyle Dashes = Frozen(new DashStyle([4, 3], 0));

    /// <summary>The image with markup, plus on-screen extras (selection outline, crop preview).</summary>
    /// <param name="hiddenId">A mark not to draw, e.g. text being edited in place.</param>
    /// <param name="zoom">Current zoom, so outlines stay the same thickness on screen.</param>
    public DrawingGroup Build(ScreenshotDocument document, IEnumerable<Annotation> marks, string? selectedId = null,
        string? hiddenId = null, CropRect? cropPreview = null, double zoom = 1)
    {
        var image = BaseImage(document);
        double width = image.PixelWidth, height = image.PixelHeight;
        var group = new DrawingGroup { ClipGeometry = new RectangleGeometry(new Rect(0, 0, width, height)) };
        group.Children.Add(new ImageDrawing(image, new Rect(0, 0, width, height)));
        foreach (var mark in marks)
        {
            if (mark.Id != hiddenId && !mark.IsEmpty && Draw(mark, width, height) is { } drawing)
                group.Children.Add(drawing);
        }
        if (document.Find(selectedId) is { } selected && selected.Id != hiddenId)
            group.Children.Add(SelectionOutline(selected, width, height, zoom));
        if (cropPreview is { } crop)
            group.Children.Add(CropOverlay(crop, width, height, zoom));
        group.Freeze();
        return group;
    }

    /// <summary>The finished image at full size: marks only, no selection or crop preview.</summary>
    public BitmapSource Render(ScreenshotDocument document)
    {
        var drawing = Build(document, document.Marks);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
            context.DrawDrawing(drawing);
        var image = BaseImage(document);
        var bitmap = new RenderTargetBitmap(image.PixelWidth, image.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    // ---- Base image ---------------------------------------------------------

    private BitmapSource BaseImage(ScreenshotDocument document)
    {
        var key = (document.Rotation, document.Crop);
        if (_baseKey == key)
            return _base;

        BitmapSource image = _original;
        if (document.Rotation != 0)
            image = new TransformedBitmap(image, new RotateTransform(document.Rotation));
        if (!document.Crop.IsFull)
        {
            var c = document.Crop;
            var x = Math.Clamp((int)Math.Round(c.Left * image.PixelWidth), 0, image.PixelWidth - 1);
            var y = Math.Clamp((int)Math.Round(c.Top * image.PixelHeight), 0, image.PixelHeight - 1);
            var area = new Int32Rect(x, y,
                Math.Max(1, Math.Min(document.Width, image.PixelWidth - x)),
                Math.Max(1, Math.Min(document.Height, image.PixelHeight - y)));
            image = new CroppedBitmap(image, area);
        }
        // Pbgra32 once, here: blur patches copy from these pixels, and Pixelate expects premultiplied BGRA.
        var converted = new FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        var copy = BitmapSource.Create(converted.PixelWidth, converted.PixelHeight, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
        copy.Freeze();

        _base = copy;
        _basePixels = pixels;
        _baseKey = key;
        _blurCache.Clear(); // the patches were cut from the old base
        return _base;
    }

    // ---- Marks --------------------------------------------------------------

    private Drawing? Draw(Annotation mark, double width, double height)
    {
        var lineWidth = mark.LineWidth(height);
        var color = ParseColor(mark.Color);
        if (mark.Tool == AnnotationTool.Highlighter)
            color.A = 102; // 40 %: the picture shows through, like a real highlighter
        var brush = Frozen(new SolidColorBrush(color));
        var pen = Frozen(new Pen(brush, lineWidth)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round,
        });
        Point P(NormalizedPoint p) => new(p.X * width, p.Y * height);
        Rect Box()
        {
            var (l, t, w, h) = mark.Bounds();
            return new Rect(l * width, t * height, w * width, h * height);
        }

        switch (mark.Tool)
        {
            case AnnotationTool.Pen:
            case AnnotationTool.Highlighter:
            {
                // One geometry for the whole stroke, so a see-through highlighter
                // doesn't get darker where the stroke crosses itself.
                var geometry = new StreamGeometry();
                using (var context = geometry.Open())
                {
                    context.BeginFigure(P(mark.Points[0]), isFilled: false, isClosed: false);
                    context.PolyLineTo(mark.Points.Skip(1).Select(P).ToList(), isStroked: true, isSmoothJoin: true);
                }
                geometry.Freeze();
                return new GeometryDrawing(null, pen, geometry);
            }
            case AnnotationTool.Line:
                return new GeometryDrawing(null, pen, new LineGeometry(P(mark.Points[0]), P(mark.Points[^1])));
            case AnnotationTool.Arrow:
            {
                var from = P(mark.Points[0]);
                var to = P(mark.Points[^1]);
                var (left, right) = Annotation.ArrowWings((from.X, from.Y), (to.X, to.Y), lineWidth);
                var head = new StreamGeometry();
                using (var context = head.Open())
                {
                    context.BeginFigure(to, isFilled: true, isClosed: true);
                    context.PolyLineTo([new Point(left.X, left.Y), new Point(right.X, right.Y)], isStroked: true, isSmoothJoin: true);
                }
                head.Freeze();
                var arrow = new DrawingGroup();
                arrow.Children.Add(new GeometryDrawing(null, pen, new LineGeometry(from, to)));
                arrow.Children.Add(new GeometryDrawing(brush, pen, head));
                return arrow;
            }
            case AnnotationTool.Box:
                return new GeometryDrawing(null, pen, new RectangleGeometry(Box(), lineWidth, lineWidth));
            case AnnotationTool.Ellipse:
                return new GeometryDrawing(null, pen, new EllipseGeometry(Box()));
            case AnnotationTool.Text:
            {
                var text = FormatText(mark, height, brush);
                var geometry = text.BuildGeometry(P(mark.Points[0]));
                // A dark outline keeps text readable on any background.
                var outline = Frozen(new Pen(TextOutlineBrush, Math.Max(2, text.Height * 0.12)) { LineJoin = PenLineJoin.Round });
                var group = new DrawingGroup();
                group.Children.Add(new GeometryDrawing(null, outline, geometry));
                group.Children.Add(new GeometryDrawing(brush, null, geometry));
                return group;
            }
            case AnnotationTool.Blur:
                return Pixelated(mark, width, height);
            default:
                return null;
        }
    }

    public static FormattedText FormatText(Annotation mark, double imageHeight, Brush brush) =>
        new(mark.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, mark.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
            mark.FontSize(imageHeight), brush, 1.0);

    private ImageDrawing? Pixelated(Annotation mark, double width, double height)
    {
        var (l, t, w, h) = mark.Bounds();
        int x = (int)(l * width), y = (int)(t * height);
        var area = new Int32Rect(x, y,
            Math.Min((int)Math.Ceiling(w * width), (int)width - x),
            Math.Min((int)Math.Ceiling(h * height), (int)height - y));
        if (area.Width <= 0 || area.Height <= 0)
            return null;

        if (!_blurCache.TryGetValue(mark.Id, out var cached) || cached.Area != area || cached.Block != mark.BlockSize)
        {
            // Copy just the box out of the base pixels, pixelate the copy, and wrap it as a bitmap.
            var stride = area.Width * 4;
            var patch = new byte[stride * area.Height];
            var baseStride = (int)width * 4;
            for (var row = 0; row < area.Height; row++)
                Buffer.BlockCopy(_basePixels, (area.Y + row) * baseStride + area.X * 4, patch, row * stride, stride);
            Pixelate.Apply(patch, area.Width, area.Height, 0, 0, area.Width, area.Height, mark.BlockSize);
            var bitmap = BitmapSource.Create(area.Width, area.Height, 96, 96, PixelFormats.Pbgra32, null, patch, stride);
            bitmap.Freeze();
            cached = (area, mark.BlockSize, bitmap);
            _blurCache[mark.Id] = cached;
        }
        return new ImageDrawing(cached.Patch, new Rect(area.X, area.Y, area.Width, area.Height));
    }

    // ---- On-screen extras ---------------------------------------------------

    private static DrawingGroup SelectionOutline(Annotation mark, double width, double height, double zoom)
    {
        var (l, t, w, h) = mark.PixelBounds(width, height);
        var pad = (mark.Tool == AnnotationTool.Text ? 0 : mark.LineWidth(height) / 2) + 4 / zoom;
        var rect = new Rect(l - pad, t - pad, w + pad * 2, h + pad * 2);
        // Pens are divided by the zoom so the outline looks the same at any zoom.
        var shadow = Frozen(new Pen(ShadowBrush, 3 / zoom));
        var dashed = Frozen(new Pen(Brushes.White, 1 / zoom) { DashStyle = Dashes });
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(null, shadow, new RectangleGeometry(rect)));
        group.Children.Add(new GeometryDrawing(null, dashed, new RectangleGeometry(rect)));
        var handle = 6 / zoom;
        foreach (var corner in new[] { rect.TopLeft, rect.TopRight, rect.BottomLeft, rect.BottomRight })
            group.Children.Add(new GeometryDrawing(Brushes.White, shadow, new RectangleGeometry(new Rect(corner.X - handle / 2, corner.Y - handle / 2, handle, handle))));
        return group;
    }

    private static DrawingGroup CropOverlay(CropRect crop, double width, double height, double zoom)
    {
        var keep = new Rect(crop.Left * width, crop.Top * height, crop.Width * width, crop.Height * height);
        var shade = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(0, 0, width, height)), new RectangleGeometry(keep));
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(CropShade, null, shade));
        group.Children.Add(new GeometryDrawing(null, Frozen(new Pen(Brushes.White, 2 / zoom)), new RectangleGeometry(keep)));
        return group;
    }

    private static Color ParseColor(string hex) =>
        hex is { Length: 6 } && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)
            ? Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)
            : Colors.Red;

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
