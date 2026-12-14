<#
.SYNOPSIS
    Compiles the editor's pixel shaders (Assets\Shaders\*.fx) to the .ps files WPF loads.
.DESCRIPTION
    Needs fxc.exe from the Windows SDK. The compiled .ps files are committed, so a
    normal build doesn't need the SDK; run this only after editing a .fx file.
#>
$fxc = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin\*\x64\fxc.exe' -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending | Select-Object -First 1
if (-not $fxc) { Write-Host 'fxc.exe not found (install the Windows SDK).' -ForegroundColor Red; exit 1 }
$dir = Join-Path $PSScriptRoot '..\src\ClipForge.App\Assets\Shaders'
foreach ($fx in Get-ChildItem $dir -Filter *.fx) {
    $out = [IO.Path]::ChangeExtension($fx.FullName, '.ps')
    & $fxc.FullName /nologo /T ps_2_0 /E main /Fo $out $fx.FullName
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Write-Host "  $out"
}
