// Live-preview version of the pixelate blur (the export uses ffmpeg's pixelize filter,
// see ClipForge.Core.Editing.BlurFilters): the picture is cut into blocks and every
// block shows its average color.
// The average comes from 16 points per block. ps_2_0 allows 32 texture reads, and this
// has to stay ps_2_0: WPF can't run newer shaders without a graphics card.
// Compile: scripts\compile-shaders.ps1 (fxc /T ps_2_0), output committed next to this file.

sampler2D input : register(s0);
float4 grid : register(c0); // x, y = how many blocks fit across and down (may be fractions)

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 corner = floor(uv * grid.xy);
    float4 sum = 0;
    for (int y = 0; y < 4; y++)
    {
        for (int x = 0; x < 4; x++)
            sum += tex2D(input, (corner + float2(x * 0.25 + 0.125, y * 0.25 + 0.125)) / grid.xy);
    }
    return sum / 16;
}
