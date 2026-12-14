namespace ClipForge.Core.Library;

/// <summary>
/// The mosaic used by the Blur tool, on a raw 4-bytes-a-pixel buffer.
/// </summary>
/// <remarks>
/// Each block is averaged once and filled with that one colour (the same
/// approach as PhotoCraft's Mosaic filter). Big uniform blocks are used
/// instead of a soft Gaussian blur on purpose: lightly blurred text can
/// sometimes be read back, a block average can't.
///
/// The buffer is expected premultiplied (WPF's Pbgra32): averaging
/// premultiplied channels is what keeps semi-transparent edges from turning
/// dark. Screenshots are opaque, so in practice alpha is 255 throughout.
///
/// Blocks are aligned to the area's own top-left corner, not the image grid,
/// so a block at the area edge is never partly outside it. Edge blocks are
/// smaller when the area isn't a multiple of the block size.
/// </remarks>
public static class Pixelate
{
    /// <summary>Pixelates the area in place. Pixels outside it are not touched.</summary>
    /// <param name="pixels">width × height × 4 bytes, rows packed (stride = width × 4).</param>
    public static void Apply(byte[] pixels, int width, int height, int left, int top, int areaWidth, int areaHeight, int block)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (pixels.Length < width * height * 4)
            throw new ArgumentException("The buffer is smaller than width × height × 4.", nameof(pixels));

        // Clip the area to the image so callers can pass a rectangle hanging off an edge.
        var x0 = Math.Clamp(left, 0, width);
        var y0 = Math.Clamp(top, 0, height);
        var x1 = Math.Clamp(left + areaWidth, 0, width);
        var y1 = Math.Clamp(top + areaHeight, 0, height);
        block = Math.Max(1, block);
        var stride = width * 4;

        for (var by = y0; by < y1; by += block)
        {
            var bh = Math.Min(block, y1 - by);
            for (var bx = x0; bx < x1; bx += block)
            {
                var bw = Math.Min(block, x1 - bx);
                long b = 0, g = 0, r = 0, a = 0;
                for (var y = by; y < by + bh; y++)
                {
                    var i = y * stride + bx * 4;
                    for (var x = 0; x < bw; x++, i += 4)
                    {
                        b += pixels[i];
                        g += pixels[i + 1];
                        r += pixels[i + 2];
                        a += pixels[i + 3];
                    }
                }
                var count = bw * bh;
                // Round to nearest so a uniform block keeps its exact colour.
                byte cb = (byte)((b + count / 2) / count), cg = (byte)((g + count / 2) / count),
                     cr = (byte)((r + count / 2) / count), ca = (byte)((a + count / 2) / count);
                for (var y = by; y < by + bh; y++)
                {
                    var i = y * stride + bx * 4;
                    for (var x = 0; x < bw; x++, i += 4)
                    {
                        pixels[i] = cb;
                        pixels[i + 1] = cg;
                        pixels[i + 2] = cr;
                        pixels[i + 3] = ca;
                    }
                }
            }
        }
    }

    /// <summary>A block size that hides text at any resolution: about 1/60 of the image height, at least 6 px.</summary>
    public static int BlockFor(int imageHeight, int strength) =>
        Math.Max(4, imageHeight / (strength switch { <= 1 => 90, 2 => 60, _ => 35 }));
}
