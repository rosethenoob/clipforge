namespace ClipForge.Core.Plugins;

/// <summary>
/// Where an overlay sits in the recorded picture, as fractions of it (0 to 1),
/// so it stays put when the resolution changes.
/// </summary>
/// <param name="CenterX">Center, as a share of the picture's width.</param>
/// <param name="CenterY">Center, as a share of the picture's height.</param>
/// <param name="Height">Height, as a share of the picture's height. The width follows from the preset's shape.</param>
public readonly record struct OverlayPlacement(double CenterX, double CenterY, double Height)
{
    public const double MinHeight = 0.03;
    public const double MaxHeight = 1.0;
    /// <summary>Gap to the edge for the nine ready-made positions.</summary>
    private const double EdgeMargin = 0.02;

    /// <summary>Width as a share of the picture's width. Aspects are width / height.</summary>
    public double WidthFor(double overlayAspect, double pictureAspect) => Height * overlayAspect / pictureAspect;

    /// <summary>Limits the size so the overlay fits the picture, and moves it back inside.</summary>
    public OverlayPlacement KeepInside(double overlayAspect, double pictureAspect)
    {
        var largest = Math.Min(MaxHeight, pictureAspect / overlayAspect);
        var height = Math.Clamp(Height, Math.Min(MinHeight, largest), largest);
        var halfHeight = height / 2;
        var halfWidth = height * overlayAspect / pictureAspect / 2;
        return new OverlayPlacement(ClampCenter(CenterX, halfWidth), ClampCenter(CenterY, halfHeight), height);
    }

    /// <summary>One of nine positions: column and row are -1 (left, top), 0 (middle) or 1 (right, bottom).</summary>
    public OverlayPlacement SnapTo(int column, int row, double overlayAspect, double pictureAspect)
    {
        var inside = KeepInside(overlayAspect, pictureAspect);
        var halfWidth = inside.WidthFor(overlayAspect, pictureAspect) / 2;
        // The same distance in pixels on both axes.
        return new OverlayPlacement(Edge(column, halfWidth, EdgeMargin / pictureAspect), Edge(row, inside.Height / 2, EdgeMargin), inside.Height)
            .KeepInside(overlayAspect, pictureAspect);
    }

    /// <summary>
    /// Another size in the same spot: an overlay in a corner or at an edge stays against it, and one in the
    /// middle grows from its center.
    /// </summary>
    /// <remarks>
    /// Call it on the placement the resizing STARTED from, with each new height. Resizing the last result instead
    /// would add up the corrections made at the picture's edge, and the overlay would drift.
    /// </remarks>
    public OverlayPlacement Resize(double height, double overlayAspect, double pictureAspect)
    {
        var inside = KeepInside(overlayAspect, pictureAspect);
        var resized = (inside with { Height = height }).KeepInside(overlayAspect, pictureAspect);
        var widthChange = resized.WidthFor(overlayAspect, pictureAspect) - inside.WidthFor(overlayAspect, pictureAspect);
        return new OverlayPlacement(
                inside.CenterX - Side(inside.CenterX, inside.WidthFor(overlayAspect, pictureAspect)) * widthChange / 2,
                inside.CenterY - Side(inside.CenterY, inside.Height) * (resized.Height - inside.Height) / 2,
                resized.Height)
            .KeepInside(overlayAspect, pictureAspect);
    }

    /// <summary>
    /// Drags one corner while the opposite one stays where it is. Stops at the picture's edge.
    /// </summary>
    /// <param name="column">-1 for a left corner, 1 for a right one.</param>
    /// <param name="row">-1 for a top corner, 1 for a bottom one.</param>
    /// <param name="dx">Movement as a share of the picture's width.</param>
    /// <param name="dy">Movement as a share of the picture's height.</param>
    public OverlayPlacement DragCorner(int column, int row, double dx, double dy, double overlayAspect, double pictureAspect)
    {
        var inside = KeepInside(overlayAspect, pictureAspect);
        var fixedX = inside.CenterX - column * inside.WidthFor(overlayAspect, pictureAspect) / 2;
        var fixedY = inside.CenterY - row * inside.Height / 2;

        // The shape is fixed, so only the part of the movement along the overlay's own diagonal counts.
        // Everything is in picture heights here, because the two axes have different units otherwise.
        var growth = (dx * pictureAspect * column * overlayAspect + dy * row) / (overlayAspect * overlayAspect + 1);
        var roomWide = (column > 0 ? 1 - fixedX : fixedX) * pictureAspect / overlayAspect;
        var roomHigh = row > 0 ? 1 - fixedY : fixedY;
        var largest = Math.Max(MinHeight, Math.Min(roomWide, roomHigh));
        var height = Math.Clamp(inside.Height + growth, MinHeight, largest);
        var sized = inside with { Height = height };
        return new OverlayPlacement(fixedX + column * sized.WidthFor(overlayAspect, pictureAspect) / 2, fixedY + row * height / 2, height)
            .KeepInside(overlayAspect, pictureAspect);
    }

    /// <summary>The edge an overlay sits at: -1 left or top, 1 right or bottom, 0 neither.</summary>
    /// <remarks>
    /// Goes by the free space on both sides and not by the center: the center of a big overlay is always near the
    /// middle of the picture, even when the overlay sits in a corner.
    /// </remarks>
    private static int Side(double center, double size)
    {
        var free = 1 - size;
        if (free < 0.001)
            return 0; // fills the picture
        var before = (center - size / 2) / free;
        return before < 1.0 / 3 ? -1 : before > 2.0 / 3 ? 1 : 0;
    }

    private static double Edge(int side, double half, double margin) => side switch
    {
        < 0 => margin + half,
        > 0 => 1 - margin - half,
        _ => 0.5,
    };

    // Rounding can leave the half a hair over 0.5, and Math.Clamp throws when min > max.
    private static double ClampCenter(double value, double half) => half >= 0.5 ? 0.5 : Math.Clamp(value, half, 1 - half);
}
