using System.Collections.Immutable;

namespace ClipForge.Core.Library;

/// <summary>A crop as fractions (0..1) of the rotated original image.</summary>
public readonly record struct CropRect(double Left, double Top, double Width, double Height)
{
    public static CropRect Full { get; } = new(0, 0, 1, 1);
    public bool IsFull => Left == 0 && Top == 0 && Width == 1 && Height == 1;
}

/// <summary>
/// One screenshot being marked up: how the original is turned and cropped,
/// and the marks on top. Immutable; every edit returns a new document, which
/// is what undo stores (see <see cref="Editing.EditHistory{T}"/>).
/// </summary>
/// <remarks>
/// ORDER OF OPERATIONS: the original is rotated first, then cropped
/// (<see cref="Crop"/> is in rotated space), and marks live in the result's
/// 0..1 space. Rotating after a crop therefore rotates the crop rectangle as
/// well, and both rotate and crop re-map the marks so they stay on the same
/// pixels. Mark sizes are rescaled too, because they are fractions of the
/// image height and the height changes.
///
/// The original file is never part of this: the document only describes how
/// to draw a new image from it.
/// </remarks>
public sealed record ScreenshotDocument(int SourceWidth, int SourceHeight, int Rotation, CropRect Crop, ImmutableList<Annotation> Marks)
{
    public static ScreenshotDocument Create(int width, int height) =>
        new(Math.Max(1, width), Math.Max(1, height), 0, CropRect.Full, []);

    private bool Sideways => Rotation is 90 or 270;
    private double ExactWidth => (Sideways ? SourceHeight : SourceWidth) * Crop.Width;
    private double ExactHeight => (Sideways ? SourceWidth : SourceHeight) * Crop.Height;

    /// <summary>The finished image's size in pixels.</summary>
    public int Width => Math.Max(1, (int)Math.Round(ExactWidth));
    public int Height => Math.Max(1, (int)Math.Round(ExactHeight));

    public Annotation? Find(string? id) => id is null ? null : Marks.FirstOrDefault(m => m.Id == id);

    public ScreenshotDocument Add(Annotation mark) => this with { Marks = Marks.Add(mark) };

    public ScreenshotDocument Replace(Annotation mark)
    {
        var index = Marks.FindIndex(m => m.Id == mark.Id);
        return index < 0 ? this : this with { Marks = Marks.SetItem(index, mark) };
    }

    public ScreenshotDocument Remove(string id)
    {
        var index = Marks.FindIndex(m => m.Id == id);
        return index < 0 ? this : this with { Marks = Marks.RemoveAt(index) };
    }

    /// <summary>Shifts a mark by a 0..1 offset. Marks may hang off the edge; drawing clips them.</summary>
    public ScreenshotDocument Move(string id, double dx, double dy) =>
        Find(id) is { } mark
            ? Replace(mark with { Points = mark.Points.Select(p => new NormalizedPoint(p.X + dx, p.Y + dy)).ToList() })
            : this;

    /// <summary>Turns the image a quarter clockwise (<paramref name="quarters"/> = 1) or anticlockwise (-1).</summary>
    public ScreenshotDocument Rotate(int quarters)
    {
        var result = this;
        var turns = ((quarters % 4) + 4) % 4; // anticlockwise once = clockwise three times
        for (var i = 0; i < turns; i++)
            result = result.RotateClockwise();
        return result;
    }

    private ScreenshotDocument RotateClockwise()
    {
        // Clockwise: (x, y) -> (1 - y, x). Width and height swap, so a mark's
        // size (a fraction of the height) scales by oldHeight / newHeight.
        var scale = ExactHeight / ExactWidth;
        var crop = new CropRect(1 - (Crop.Top + Crop.Height), Crop.Left, Crop.Height, Crop.Width);
        var marks = Marks.Select(m => m with
        {
            Points = m.Points.Select(p => new NormalizedPoint(1 - p.Y, p.X)).ToList(),
            Size = m.Size * scale,
        }).ToImmutableList();
        return this with { Rotation = (Rotation + 90) % 360, Crop = crop, Marks = marks };
    }

    /// <summary>
    /// Crops to <paramref name="area"/> (0..1 of the current image). Marks
    /// keep their place on the picture; marks left entirely outside the new
    /// edges are dropped, since nothing of them would show.
    /// </summary>
    public ScreenshotDocument CropTo(CropRect area)
    {
        var left = Math.Clamp(area.Left, 0, 1);
        var top = Math.Clamp(area.Top, 0, 1);
        var width = Math.Clamp(area.Width, 0, 1 - left);
        var height = Math.Clamp(area.Height, 0, 1 - top);
        // Under a pixel or two the result would be useless; treat it as a slip of the mouse.
        if (width * ExactWidth < 4 || height * ExactHeight < 4)
            return this;

        var crop = new CropRect(Crop.Left + left * Crop.Width, Crop.Top + top * Crop.Height, width * Crop.Width, height * Crop.Height);
        var marks = Marks
            .Select(m => m with
            {
                Points = m.Points.Select(p => new NormalizedPoint((p.X - left) / width, (p.Y - top) / height)).ToList(),
                Size = m.Size / height,
            })
            .Where(m => Overlaps(m, ExactWidth * width, ExactHeight * height))
            .ToImmutableList();
        return this with { Crop = crop, Marks = marks };
    }

    private static bool Overlaps(Annotation mark, double width, double height)
    {
        var (l, t, w, h) = mark.PixelBounds(width, height);
        var pad = mark.Tool == AnnotationTool.Text ? 0 : mark.LineWidth(height) / 2;
        return l - pad < width && t - pad < height && l + w + pad > 0 && t + h + pad > 0;
    }

    /// <summary>
    /// The top-most mark under <paramref name="point"/>, or null.
    /// <paramref name="tolerance"/> is in image pixels; the caller divides
    /// its on-screen slop by the zoom so clicking feels the same at any zoom.
    /// Lines, outlines and strokes are hit near their line; Blur and Text
    /// anywhere inside, since they are filled areas.
    /// </summary>
    public string? HitTest(NormalizedPoint point, double tolerance)
    {
        double w = ExactWidth, h = ExactHeight;
        var (px, py) = (point.X * w, point.Y * h);
        for (var i = Marks.Count - 1; i >= 0; i--)
        {
            var mark = Marks[i];
            var reach = tolerance + mark.LineWidth(h) / 2;
            var hit = mark.Tool switch
            {
                AnnotationTool.Pen or AnnotationTool.Highlighter => StrokeDistance(mark.Points, w, h, px, py) <= reach,
                AnnotationTool.Arrow or AnnotationTool.Line =>
                    SegmentDistance(px, py, mark.Points[0].X * w, mark.Points[0].Y * h, mark.Points[^1].X * w, mark.Points[^1].Y * h) <= reach,
                AnnotationTool.Box => BoxEdgeDistance(mark.PixelBounds(w, h), px, py) <= reach,
                AnnotationTool.Ellipse => EllipseEdgeDistance(mark.PixelBounds(w, h), px, py) <= reach,
                _ => Inside(mark.PixelBounds(w, h), px, py, tolerance),
            };
            if (hit)
                return mark.Id;
        }
        return null;
    }

    private static double StrokeDistance(IReadOnlyList<NormalizedPoint> points, double w, double h, double px, double py)
    {
        var best = double.MaxValue;
        for (var i = 1; i < points.Count; i++)
            best = Math.Min(best, SegmentDistance(px, py, points[i - 1].X * w, points[i - 1].Y * h, points[i].X * w, points[i].Y * h));
        return best;
    }

    private static double SegmentDistance(double px, double py, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay;
        var lengthSquared = dx * dx + dy * dy;
        var t = lengthSquared == 0 ? 0 : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / lengthSquared, 0, 1);
        double cx = ax + t * dx - px, cy = ay + t * dy - py;
        return Math.Sqrt(cx * cx + cy * cy);
    }

    private static double BoxEdgeDistance((double L, double T, double W, double H) b, double px, double py)
    {
        double r = b.L + b.W, bottom = b.T + b.H;
        return Math.Min(
            Math.Min(SegmentDistance(px, py, b.L, b.T, r, b.T), SegmentDistance(px, py, b.L, bottom, r, bottom)),
            Math.Min(SegmentDistance(px, py, b.L, b.T, b.L, bottom), SegmentDistance(px, py, r, b.T, r, bottom)));
    }

    /// <summary>
    /// Approximate distance to an ellipse outline: how far the point is from
    /// radius 1 in the ellipse's own scaled space, times the smaller radius.
    /// Exact distance needs a quartic; this is plenty for a click.
    /// </summary>
    private static double EllipseEdgeDistance((double L, double T, double W, double H) b, double px, double py)
    {
        double rx = Math.Max(b.W / 2, 0.5), ry = Math.Max(b.H / 2, 0.5);
        double nx = (px - (b.L + rx)) / rx, ny = (py - (b.T + ry)) / ry;
        return Math.Abs(Math.Sqrt(nx * nx + ny * ny) - 1) * Math.Min(rx, ry);
    }

    private static bool Inside((double L, double T, double W, double H) b, double px, double py, double slop) =>
        px >= b.L - slop && px <= b.L + b.W + slop && py >= b.T - slop && py <= b.T + b.H + slop;
}
