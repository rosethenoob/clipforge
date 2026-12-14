namespace ClipForge.Core.Library;

// SCREENSHOT MARKUP: MARKS
//
// Marks drawn over a screenshot are kept as data, not pixels, so each one can
// be selected, moved, recoloured or undone until the copy is saved. Points
// are fractions (0..1) of the CURRENT image (after any rotation and crop, see
// ScreenshotDocument), and line widths are fractions of the current image
// height, so the same marks draw correctly at any zoom and at full size.

public enum AnnotationTool { Pen, Highlighter, Arrow, Line, Box, Ellipse, Text, Blur }

/// <summary>A point as a fraction of the image's width and height.</summary>
public readonly record struct NormalizedPoint(double X, double Y)
{
    public NormalizedPoint Clamped() => new(Math.Clamp(X, 0, 1), Math.Clamp(Y, 0, 1));
}

/// <param name="Points">Pen/Highlighter: the stroke. Arrow/Line/Box/Ellipse/Blur: start and end. Text: its top-left corner.</param>
/// <param name="Color">"RRGGBB".</param>
/// <param name="Size">Line width (text: see <see cref="TextScale"/>) as a fraction of the image height.</param>
public sealed record Annotation(AnnotationTool Tool, IReadOnlyList<NormalizedPoint> Points, string Color, double Size, string Text = "")
{
    public const double MinSize = 0.001;
    public const double MaxSize = 0.08;

    /// <summary>Text height is <c>Size × TextScale</c> of the image height, so the one size slider suits text too.</summary>
    public const double TextScale = 8;

    /// <summary>The highlighter is a pen this many times wider, drawn see-through.</summary>
    public const double HighlighterScale = 4;

    /// <summary>Stable identity for selection; survives moves and recolouring (records copy it).</summary>
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public bool Bold { get; init; } = true;

    /// <summary>Blur only: the pixel block size, in image pixels.</summary>
    public int BlockSize { get; init; } = 12;

    /// <summary>Too small to keep: a click without a drag, or empty text.</summary>
    public bool IsEmpty => Tool switch
    {
        AnnotationTool.Text => Text.Trim().Length == 0 || Points.Count == 0,
        AnnotationTool.Pen or AnnotationTool.Highlighter => Points.Count < 2,
        _ => Points.Count < 2 || (Math.Abs(Points[0].X - Points[^1].X) < 0.003 && Math.Abs(Points[0].Y - Points[^1].Y) < 0.003),
    };

    /// <summary>Stroke width in pixels for an image <paramref name="imageHeight"/> pixels tall.</summary>
    public double LineWidth(double imageHeight) =>
        Math.Max(1, Size * imageHeight) * (Tool == AnnotationTool.Highlighter ? HighlighterScale : 1);

    /// <summary>Text height in pixels for an image <paramref name="imageHeight"/> pixels tall.</summary>
    public double FontSize(double imageHeight) => Math.Max(8, Size * imageHeight * TextScale);

    /// <summary>Box/Blur/Ellipse bounds as (left, top, width, height) in 0..1, clamped to the image.</summary>
    public (double Left, double Top, double Width, double Height) Bounds()
    {
        var a = Points[0].Clamped();
        var b = Points[^1].Clamped();
        return (Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
    }

    /// <summary>
    /// The area the mark covers, in pixels, for selection outlines and hit
    /// testing. Text width is estimated (about 0.6 em a character for bold
    /// Segoe UI) because Core has no font metrics; it only needs to be close
    /// enough to click on.
    /// </summary>
    public (double Left, double Top, double Width, double Height) PixelBounds(double width, double height)
    {
        if (Tool == AnnotationTool.Text)
        {
            var font = FontSize(height);
            return (Points[0].X * width, Points[0].Y * height, Math.Max(font, Text.Length * font * 0.6), font * 1.35);
        }
        var minX = Points.Min(p => p.X) * width;
        var maxX = Points.Max(p => p.X) * width;
        var minY = Points.Min(p => p.Y) * height;
        var maxY = Points.Max(p => p.Y) * height;
        return (minX, minY, maxX - minX, maxY - minY);
    }

    /// <summary>
    /// The arrow head's two wing points, in pixels, for an arrow from
    /// <paramref name="from"/> to <paramref name="to"/>. Wings are 30° off the
    /// shaft and scale with the line width so thick arrows stay readable.
    /// </summary>
    public static ((double X, double Y) Left, (double X, double Y) Right) ArrowWings(
        (double X, double Y) from, (double X, double Y) to, double lineWidth)
    {
        var angle = Math.Atan2(to.Y - from.Y, to.X - from.X);
        var length = Math.Max(lineWidth * 4, 10);
        const double spread = Math.PI / 6;
        return ((to.X - length * Math.Cos(angle - spread), to.Y - length * Math.Sin(angle - spread)),
                (to.X - length * Math.Cos(angle + spread), to.Y - length * Math.Sin(angle + spread)));
    }

    /// <summary>
    /// Shift-drag for lines and arrows: moves <paramref name="to"/> so the
    /// line from <paramref name="from"/> sits on the nearest 45° step. Works
    /// in pixels, because 45° in 0..1 space isn't 45° on a wide image.
    /// </summary>
    public static (double X, double Y) SnapAngle((double X, double Y) from, (double X, double Y) to)
    {
        double dx = to.X - from.X, dy = to.Y - from.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length == 0)
            return to;
        const double step = Math.PI / 4;
        var angle = Math.Round(Math.Atan2(dy, dx) / step) * step;
        return (from.X + length * Math.Cos(angle), from.Y + length * Math.Sin(angle));
    }

    /// <summary>
    /// Where a copy of <paramref name="originalPath"/> with markup goes:
    /// next to it, "&lt;name&gt; (annotated).&lt;ext&gt;", numbered if taken.
    /// </summary>
    public static string CopyPath(string originalPath, Func<string, bool>? exists = null)
    {
        var directory = Path.GetDirectoryName(originalPath) ?? "";
        var name = Path.GetFileNameWithoutExtension(originalPath);
        var extension = Path.GetExtension(originalPath);
        if (extension.Length == 0)
            extension = ".png";
        return ClipPathBuilder.MakeUnique(Path.Combine(directory, $"{name} (annotated){extension}"), exists);
    }
}
