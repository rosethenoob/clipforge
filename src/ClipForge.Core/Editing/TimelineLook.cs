using System.Text.Json.Serialization;

namespace ClipForge.Core.Editing;

/// <summary>
/// Per-clip color adjustment (editor stage 3).
/// </summary>
/// <remarks>
/// ONE FORMULA, TWO IMPLEMENTATIONS: the export applies it with ffmpeg
/// (<c>colorchannelmixer</c> for saturation + temperature, then <c>lutrgb</c>
/// for contrast + brightness) and the live preview with a WPF pixel shader
/// (Assets/Shaders/ColorAdjust.fx). Both work on gamma-encoded RGB in 0..1:
/// <code>
///   l   = dot(rgb, Rec709)                    // luma
///   rgb = l + (rgb - l) * Saturation          // saturation
///   rgb *= (1 + 0.1*T, 1, 1 - 0.1*T)           // temperature (T = Temperature)
///   rgb = (rgb - 0.5) * Contrast + 0.5 + Brightness
/// </code>
/// Keep <see cref="Matrix"/>, TimelineRenderer.ColorFilter and the shader in step.
/// </remarks>
public sealed record ColorAdjust
{
    public const double MinBrightness = -0.5, MaxBrightness = 0.5;
    public const double MinContrast = 0.5, MaxContrast = 2;
    public const double MinSaturation = 0, MaxSaturation = 2.5;
    public const double MinTemperature = -1, MaxTemperature = 1;

    /// <summary>How much one unit of temperature scales red up and blue down.</summary>
    public const double TemperatureStrength = 0.1;

    public double Brightness { get; init; }
    public double Contrast { get; init; } = 1;
    public double Saturation { get; init; } = 1;
    public double Temperature { get; init; }

    public static ColorAdjust Neutral { get; } = new();

    [JsonIgnore]
    public bool IsNeutral => this == Neutral;

    public ColorAdjust Clamped() => new()
    {
        Brightness = Math.Clamp(Brightness, MinBrightness, MaxBrightness),
        Contrast = Math.Clamp(Contrast, MinContrast, MaxContrast),
        Saturation = Math.Clamp(Saturation, MinSaturation, MaxSaturation),
        Temperature = Math.Clamp(Temperature, MinTemperature, MaxTemperature),
    };

    /// <summary>
    /// Row-major 3×3 matrix for saturation then temperature (out = M · rgb), the
    /// part of the formula that mixes channels.
    /// </summary>
    public double[] Matrix()
    {
        const double lr = 0.2126, lg = 0.7152, lb = 0.0722;
        var s = Saturation;
        double[] sat =
        [
            lr + (1 - lr) * s, lg - lg * s, lb - lb * s,
            lr - lr * s, lg + (1 - lg) * s, lb - lb * s,
            lr - lr * s, lg - lg * s, lb + (1 - lb) * s,
        ];
        double[] gain = [1 + TemperatureStrength * Temperature, 1, 1 - TemperatureStrength * Temperature];
        var m = new double[9];
        for (var row = 0; row < 3; row++)
            for (var col = 0; col < 3; col++)
                m[row * 3 + col] = sat[row * 3 + col] * gain[row];
        return m;
    }

    /// <summary>Applies the whole formula to one colour (0..1); the reference for tests and the shader.</summary>
    public (double R, double G, double B) Apply(double r, double g, double b)
    {
        var m = Matrix();
        double Out(int row, double v0, double v1, double v2)
        {
            var mixed = m[row * 3] * v0 + m[row * 3 + 1] * v1 + m[row * 3 + 2] * v2;
            return Math.Clamp((mixed - 0.5) * Contrast + 0.5 + Brightness, 0, 1);
        }
        return (Out(0, r, g, b), Out(1, r, g, b), Out(2, r, g, b));
    }
}

/// <summary>Named looks: each just sets the four color sliders.</summary>
public static class ColorPresets
{
    public static IReadOnlyList<(string Name, ColorAdjust Look)> All { get; } =
    [
        ("Original", ColorAdjust.Neutral),
        ("Vivid", new ColorAdjust { Saturation = 1.35, Contrast = 1.1 }),
        ("Warm", new ColorAdjust { Temperature = 0.6, Saturation = 1.05 }),
        ("Cool", new ColorAdjust { Temperature = -0.6 }),
        ("Black and white", new ColorAdjust { Saturation = 0, Contrast = 1.1 }),
        ("Faded", new ColorAdjust { Contrast = 0.85, Brightness = 0.04, Saturation = 0.8 }),
        ("Punchy", new ColorAdjust { Contrast = 1.25, Saturation = 1.2, Brightness = -0.02 }),
        ("Night", new ColorAdjust { Temperature = -0.8, Brightness = -0.08, Saturation = 0.85 }),
    ];
}

/// <summary>How an overlay or text comes in and goes out.</summary>
public enum ItemAnimation
{
    None,
    Fade,
    SlideLeft,
    SlideRight,
    SlideUp,
    SlideDown,
}

/// <summary>
/// Opacity and in/out animation of a free-placed picture item, as numbers both
/// the preview and the renderer use.
/// </summary>
/// <remarks>
/// Fades are linear (ffmpeg's <c>fade</c> filter); slides move
/// <see cref="SlideDistance"/> of the frame with smoothstep easing and also fade,
/// so a slide never pops in. "SlideLeft" moves leftward: it comes in from the right.
/// </remarks>
public static class ItemMotion
{
    public static readonly long DefaultLength = Ticks.PerSecond * 2 / 5;
    public const double SlideDistance = 0.15;

    /// <summary>Opacity multiplier (0..1) and offset (fractions of the frame) at <paramref name="time"/>.</summary>
    public static (double Alpha, double Dx, double Dy) At(ItemAnimation animateIn, ItemAnimation animateOut, long length, long start, long duration, long time)
    {
        var alpha = 1.0;
        double dx = 0, dy = 0;
        if (length <= 0)
            return (alpha, dx, dy);
        var len = Math.Min(length, duration / 2.0);
        if (animateIn != ItemAnimation.None)
        {
            var p = Math.Clamp((time - start) / len, 0, 1);
            alpha *= p;
            var (ox, oy) = Offset(animateIn, inbound: true);
            var remaining = 1 - Smooth(p);
            dx += ox * remaining;
            dy += oy * remaining;
        }
        if (animateOut != ItemAnimation.None)
        {
            var p = Math.Clamp((start + duration - time) / len, 0, 1);
            alpha *= p;
            var (ox, oy) = Offset(animateOut, inbound: false);
            var gone = 1 - Smooth(p);
            dx += ox * gone;
            dy += oy * gone;
        }
        return (alpha, dx, dy);
    }

    public static double Smooth(double p) => p * p * (3 - 2 * p);

    /// <summary>Where the item sits at the far end of the animation, relative to its place.</summary>
    public static (double X, double Y) Offset(ItemAnimation animation, bool inbound)
    {
        var sign = inbound ? -1 : 1;
        return animation switch
        {
            // Moving left: starts to the right (+x) when coming in, ends to the left (-x) going out.
            ItemAnimation.SlideLeft => (-SlideDistance * sign, 0),
            ItemAnimation.SlideRight => (SlideDistance * sign, 0),
            ItemAnimation.SlideUp => (0, -SlideDistance * sign),
            ItemAnimation.SlideDown => (0, SlideDistance * sign),
            _ => (0, 0),
        };
    }
}

/// <summary>How text looks. Sizes are fractions of the frame height so a style works on any canvas.</summary>
public sealed record TextStyle
{
    public string Font { get; init; } = "Segoe UI";
    /// <summary>Line height as a fraction of the frame height.</summary>
    public double Size { get; init; } = 0.07;
    public bool Bold { get; init; } = true;
    public bool Italic { get; init; }
    /// <summary>RRGGBB.</summary>
    public string Color { get; init; } = "FFFFFF";
    /// <summary>Outline width as a fraction of the text size (0 = none).</summary>
    public double Outline { get; init; } = 0.08;
    public string OutlineColor { get; init; } = "000000";
    /// <summary>Draws a rounded box behind the text.</summary>
    public bool Box { get; init; }
    public string BoxColor { get; init; } = "000000";
    public double BoxOpacity { get; init; } = 0.6;
    public TextAlign Align { get; init; } = TextAlign.Center;

    public static TextStyle Title { get; } = new();
    public static TextStyle Caption { get; } = new() { Size = 0.055, Outline = 0, Box = true, Bold = false };
}

public enum TextAlign { Left, Center, Right }

/// <summary>A text item on a text track (T1, T2…).</summary>
public sealed record TextClip : IAnimatedItem
{
    public required string Id { get; init; }
    public long Start { get; init; }
    public required long Duration { get; init; }
    /// <summary>0 = T1. Items on one track never overlap; a new item takes the first free track.</summary>
    public int Track { get; init; }
    public string Text { get; init; } = "";
    public TextStyle Style { get; init; } = TextStyle.Title;
    /// <summary>Centre of the text, as fractions of the frame.</summary>
    public double X { get; init; } = 0.5;
    public double Y { get; init; } = 0.2;
    public double Opacity { get; init; } = 1;
    public ItemAnimation AnimateIn { get; init; } = ItemAnimation.Fade;
    public ItemAnimation AnimateOut { get; init; } = ItemAnimation.Fade;
    public long AnimationLength { get; init; } = ItemMotion.DefaultLength;
    /// <summary>Degrees clockwise, around the text's centre.</summary>
    public double Rotation { get; init; }
    /// <summary>Animated position (centre), size (a multiplier of the style's size), rotation and opacity.</summary>
    public Keyframes? Keyframes { get; init; }

    public long End => Start + Duration;

    public double BaseValue(AnimatedProperty property) => property switch
    {
        AnimatedProperty.X => X,
        AnimatedProperty.Y => Y,
        AnimatedProperty.Scale => 1,
        AnimatedProperty.Rotation => Rotation,
        AnimatedProperty.Opacity => Opacity,
        _ => 0,
    };

    public bool Supports(AnimatedProperty property) => property is AnimatedProperty.X or AnimatedProperty.Y or
        AnimatedProperty.Scale or AnimatedProperty.Rotation or AnimatedProperty.Opacity;
}

/// <summary>One timed caption (subtitle). All captions share <see cref="Timeline.CaptionStyle"/>.</summary>
public sealed record CaptionCue
{
    public required string Id { get; init; }
    public long Start { get; init; }
    public required long Duration { get; init; }
    public string Text { get; init; } = "";

    public long End => Start + Duration;
}
