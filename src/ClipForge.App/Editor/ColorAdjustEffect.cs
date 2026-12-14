using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;
using ClipForge.Core.Editing;

namespace ClipForge.App.Editor;

/// <summary>
/// Shows a clip's color look live on the preview player, using the same
/// formula as the export (see <see cref="ColorAdjust"/> and Assets/Shaders/ColorAdjust.fx).
/// </summary>
/// <remarks>
/// Runs on the GPU as part of WPF's composition, so it costs next to nothing
/// per frame. The parameters are four float4 registers: the three rows of the
/// saturation × temperature matrix, then (contrast, brightness).
/// </remarks>
public sealed class ColorAdjustEffect : ShaderEffect
{
    private static readonly PixelShader Shader = new()
    {
        UriSource = new Uri("pack://application:,,,/ClipForge;component/Assets/Shaders/ColorAdjust.ps"),
    };

    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(ColorAdjustEffect), 0);
    public static readonly DependencyProperty Row0Property = Register("Row0", 0);
    public static readonly DependencyProperty Row1Property = Register("Row1", 1);
    public static readonly DependencyProperty Row2Property = Register("Row2", 2);
    public static readonly DependencyProperty CurveProperty = Register("Curve", 3);

    public ColorAdjustEffect()
    {
        PixelShader = Shader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(Row0Property);
        UpdateShaderValue(Row1Property);
        UpdateShaderValue(Row2Property);
        UpdateShaderValue(CurveProperty);
    }

    public Brush Input
    {
        get => (Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    /// <summary>Loads a look's numbers into the shader registers.</summary>
    public void Apply(ColorAdjust look)
    {
        var m = look.Matrix();
        SetValue(Row0Property, new Point4D(m[0], m[1], m[2], 0));
        SetValue(Row1Property, new Point4D(m[3], m[4], m[5], 0));
        SetValue(Row2Property, new Point4D(m[6], m[7], m[8], 0));
        SetValue(CurveProperty, new Point4D(look.Contrast, look.Brightness, 0, 0));
    }

    private static DependencyProperty Register(string name, int register) =>
        DependencyProperty.Register(name, typeof(Point4D), typeof(ColorAdjustEffect),
            new UIPropertyMetadata(Identity(register), PixelShaderConstantCallback(register)));

    /// <summary>Defaults that leave the picture unchanged: identity matrix rows, contrast 1, brightness 0.</summary>
    private static Point4D Identity(int register) => register switch
    {
        0 => new Point4D(1, 0, 0, 0),
        1 => new Point4D(0, 1, 0, 0),
        2 => new Point4D(0, 0, 1, 0),
        _ => new Point4D(1, 0, 0, 0),
    };
}
