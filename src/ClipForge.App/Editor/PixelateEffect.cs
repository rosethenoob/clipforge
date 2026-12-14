using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;

namespace ClipForge.App.Editor;

/// <summary>
/// Shows pixelated blurs live on the preview picture, with blocks of the size the export
/// makes (see Assets/Shaders/Pixelate.fx and <see cref="Core.Editing.BlurRegion.BlockFor"/>).
/// </summary>
public sealed class PixelateEffect : ShaderEffect
{
    private static readonly PixelShader Shader = new()
    {
        UriSource = new Uri("pack://application:,,,/ClipForge;component/Assets/Shaders/Pixelate.ps"),
    };

    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(PixelateEffect), 0);

    public static readonly DependencyProperty GridProperty = DependencyProperty.Register("Grid", typeof(Point4D), typeof(PixelateEffect),
        new UIPropertyMetadata(new Point4D(40, 24, 0, 0), PixelShaderConstantCallback(0)));

    public PixelateEffect()
    {
        PixelShader = Shader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(GridProperty);
    }

    public Brush Input
    {
        get => (Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    /// <summary>Sets how many blocks fit across and down the element.</summary>
    public void SetBlocks(double across, double down) => SetValue(GridProperty, new Point4D(Math.Max(1, across), Math.Max(1, down), 0, 0));
}
