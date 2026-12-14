<#
.SYNOPSIS
    Turns assets\clipforge.png into assets\clipforge.ico.

.DESCRIPTION
    Windows picks a different size for the taskbar, the Start menu, Explorer and each display scaling, and blurs the
    picture if the size it wants is missing. So the .ico holds one picture per size. Run this again after changing
    the PNG. Use a square picture, at least 256 pixels wide, with a transparent background.
#>
param(
    [string]$Source = (Join-Path $PSScriptRoot '..\assets\clipforge.png'),
    [string]$Target = (Join-Path $PSScriptRoot '..\assets\clipforge.ico')
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$Source = (Resolve-Path $Source).Path
$Target = [IO.Path]::GetFullPath($Target)

$picture = [Drawing.Image]::FromFile($Source)
if ($picture.Width -ne $picture.Height -or $picture.Width -lt 256) { throw "Use a square picture of at least 256 pixels. This one is $($picture.Width) x $($picture.Height)." }

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pictures = foreach ($size in $sizes) {
    $bitmap = New-Object Drawing.Bitmap $size, $size
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $graphics.InterpolationMode = 'HighQualityBicubic'
    $graphics.PixelOffsetMode = 'HighQuality'
    $graphics.DrawImage($picture, 0, 0, $size, $size)
    $stream = New-Object IO.MemoryStream
    $bitmap.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
    $graphics.Dispose(); $bitmap.Dispose()
    , $stream.ToArray()
}
$picture.Dispose()

# The .ico format: a header, one 16-byte entry per picture, then the pictures themselves.
$writer = New-Object IO.BinaryWriter ([IO.File]::Create($Target))
$writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $writer.Write([byte]($sizes[$i] % 256)); $writer.Write([byte]($sizes[$i] % 256)) # 0 stands for 256
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]32)
    $writer.Write([uint32]$pictures[$i].Length); $writer.Write([uint32]$offset)
    $offset += $pictures[$i].Length
}
foreach ($bytes in $pictures) { $writer.Write([byte[]]$bytes) }
$writer.Dispose()
Write-Host "==> $Target ($([int]((Get-Item $Target).Length / 1KB)) KB, $($sizes.Count) sizes)"
