using System.Globalization;
using System.Text;

namespace ClipForge.Core.Editing;

/// <summary>
/// The ffmpeg filters that hide a clip's <see cref="BlurRegion"/>s, for <see cref="TimelineRenderer"/>.
/// </summary>
/// <remarks>
/// For each blur the picture is copied: one copy stays as it is, one is pixelated, blurred or filled as a whole,
/// and the others become a black-and-white mask of the area. The mask goes into the changed copy as its
/// transparency, and that copy is laid over the original.
///
/// WHY a mask and not a cropped piece: crop can't change size from frame to frame, so a blur that grows would need
/// a second method. The mask is made from the same frames, so it can't get out of step with the picture.
///
/// This runs on the decoded video before anything else touches it. There, the filter's time plus the input's start
/// (<c>sourceAtZero</c>) is the media time the blur is stored in.
/// </remarks>
internal static class BlurFilters
{
    /// <summary>One pixel more on every side, so rounding never leaves a thin line uncovered.</summary>
    private const int Margin = 1;

    /// <summary>
    /// Adds the filters for every blur that shows in this clip. Returns the pad to continue from, or
    /// <paramref name="input"/> itself when there's nothing to hide.
    /// </summary>
    /// <param name="sourceAtZero">Media time of the input's first frame.</param>
    /// <param name="to">Last media time the render reads, transition frames included.</param>
    public static string Append(StringBuilder graph, string input, TimelineClip clip, MediaRef source, long sourceAtZero, long to, string label)
    {
        var still = Blurs.IsStill(clip, source);
        var number = 0;
        foreach (var blur in clip.Blurs)
        {
            if (!still && (blur.From >= to || blur.To <= sourceAtZero))
                continue;
            var output = $"{label}b{number++}";
            AppendOne(graph, input, output, blur, clip, source, still, sourceAtZero);
            input = output;
        }
        return input;
    }

    private static void AppendOne(StringBuilder graph, string input, string p, BlurRegion blur, TimelineClip clip, MediaRef source, bool still, long sourceAtZero)
    {
        var time = $"(t+{Seconds(sourceAtZero)})";
        // A still has one moment; its blur takes the values of that moment.
        string Value(AnimatedProperty property, Func<double, double> map) =>
            !still && blur.Keyframes?.Track(property) is { Keys.Count: > 0 } track
                ? $"({Keyframes.Expression(track, time, map)})"
                : F(map(blur.ValueAt(property, clip.SourceIn)));

        var width = Math.Max(2, source.Width);
        var height = Math.Max(2, source.Height);
        var scale = Value(AnimatedProperty.Scale, v => Math.Clamp(v, 0.05, 8));
        var shapeW = $"max(4,ceil({F(blur.Rect.Width * width)}*{scale})+{2 * Margin})";
        var shapeH = $"max(4,ceil({F(blur.Rect.Height * height)}*{scale})+{2 * Margin})";
        var centerX = $"main_w*({Value(AnimatedProperty.X, v => v)}+{F(blur.Rect.Width / 2)})";
        var centerY = $"main_h*({Value(AnimatedProperty.Y, v => v)}+{F(blur.Rect.Height / 2)})";

        graph.Append(CultureInfo.InvariantCulture, $"[{input}]format=yuv420p,split=4[{p}o][{p}e][{p}m][{p}s];");
        graph.Append(CultureInfo.InvariantCulture, $"[{p}e]{Effect(blur, Math.Min(width, height))}[{p}f];");
        graph.Append(CultureInfo.InvariantCulture, $"[{p}m]format=yuv444p,lutyuv=y=0:u=128:v=128[{p}k];");
        // The white shape is drawn small and stretched to size; the stretch also softens an oval's edge.
        var shape = blur.Shape == BlurShape.Oval
            ? "geq=lum='255*lte(hypot(X-127.5,Y-127.5),127.5)':cb=128:cr=128"
            : "lutyuv=y=255:u=128:v=128";
        graph.Append(CultureInfo.InvariantCulture,
            $"[{p}s]scale=w=256:h=256:flags=neighbor,format=yuv444p,{shape},scale=w='{shapeW}':h='{shapeH}':eval=frame:flags=bilinear[{p}w];");
        graph.Append(CultureInfo.InvariantCulture,
            $"[{p}k][{p}w]overlay=x='{centerX}-overlay_w/2':y='{centerY}-overlay_h/2':format=yuv444,extractplanes=y[{p}a];");
        graph.Append(CultureInfo.InvariantCulture, $"[{p}f][{p}a]alphamerge[{p}c];");
        graph.Append(CultureInfo.InvariantCulture, $"[{p}o][{p}c]overlay=x=0:y=0{Enable(blur, still, time, source.Fps)}[{p}];");
    }

    private static string Effect(BlurRegion blur, int shortSide)
    {
        switch (blur.Style)
        {
            case BlurStyle.Solid:
                return $"drawbox=x=0:y=0:w=iw:h=ih:color=0x{blur.FillHex}:t=fill";
            case BlurStyle.Blur:
                return $"gblur=sigma={F(blur.SigmaFor(shortSide))}:steps=2";
            default:
                var block = blur.BlockFor(shortSide);
                return $"pixelize=w={block}:h={block}:mode=avg";
        }
    }

    /// <summary>When the blur shows. Half a frame is added at both ends: covering one frame too many beats showing one.</summary>
    private static string Enable(BlurRegion blur, bool still, string time, double fps)
    {
        if (still || (blur.From <= 0 && blur.To is null))
            return "";
        var half = Ticks.Frame(fps > 0 ? fps : 60) / 2;
        var from = blur.From <= 0 ? "" : $"gte({time},{Seconds(Math.Max(0, blur.From - half))})";
        var to = blur.To is { } end ? $"lte({time},{Seconds(end + half)})" : "";
        return $":enable='{from}{(from.Length > 0 && to.Length > 0 ? "*" : "")}{to}'";
    }

    private static string Seconds(long ticks) => F(Ticks.ToSeconds(ticks));

    private static string F(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
