// Live-preview version of ClipForge.Core.Editing.ColorAdjust (keep in step with
// ColorAdjust.Matrix/Apply and TimelineRenderer.ColorFilter):
//   rgb = M * rgb                      (saturation x temperature, rows in c0..c2)
//   rgb = (rgb - 0.5) * contrast + 0.5 + brightness   (c3.x, c3.y)
// WPF hands shaders premultiplied colour, so un-premultiply first; video is
// opaque, but the guard keeps transparent edges from dividing by zero.
// Compile: scripts\compile-shaders.ps1 (fxc /T ps_2_0), output committed next to this file.

sampler2D input : register(s0);
float4 row0 : register(c0);
float4 row1 : register(c1);
float4 row2 : register(c2);
float4 curve : register(c3);

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float4 c = tex2D(input, uv);
    float3 rgb = c.rgb / max(c.a, 0.0001);
    float3 mixed = float3(dot(row0.rgb, rgb), dot(row1.rgb, rgb), dot(row2.rgb, rgb));
    float3 graded = saturate((mixed - 0.5) * curve.x + 0.5 + curve.y);
    return float4(graded * c.a, c.a);
}
