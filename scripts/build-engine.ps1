<#
.SYNOPSIS
  Builds clipforge-engine.exe and drops it into the staged OBS runtime
  (third_party\obs-dist\bin\64bit), next to obs.dll and obs-ffmpeg-mux.exe.

.DESCRIPTION
  The engine MUST live beside obs.dll: libobs resolves shaders relative to the
  working directory and obs-ffmpeg locates obs-ffmpeg-mux.exe next to the
  running executable. Run scripts\build-obs.ps1 once before this.
#>
[CmdletBinding()]
param(
    [ValidateSet('RelWithDebInfo', 'Release', 'Debug')]
    [string]$Configuration = 'RelWithDebInfo'
)

$ErrorActionPreference = 'Continue'
$appRoot = Split-Path -Parent $PSScriptRoot
$engineDir = Join-Path $appRoot 'engine'
$buildDir = Join-Path $appRoot 'build\engine'
$runtimeBin = Join-Path $appRoot 'third_party\obs-dist\bin\64bit'
$cmakeCommand = Get-Command cmake -ErrorAction SilentlyContinue
$cmake = if ($cmakeCommand) { $cmakeCommand.Source } else { 'C:\Program Files\CMake\bin\cmake.exe' }

# Same Windows SDK registry workaround as build-obs.ps1.
$kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\'
if (-not $env:UCRTContentRoot -and (Test-Path (Join-Path $kitsRoot 'Lib'))) { $env:UCRTContentRoot = $kitsRoot }

if (-not (Test-Path (Join-Path $runtimeBin 'obs.dll'))) { throw "OBS runtime not staged. Run scripts\build-obs.ps1 first." }

& $cmake -S $engineDir -B $buildDir -G 'Visual Studio 17 2022' -A x64 -T v143 -DCMAKE_SYSTEM_VERSION=10.0.26100.0
if ($LASTEXITCODE -ne 0) { throw "Engine configure failed" }
& $cmake --build $buildDir --config $Configuration --parallel
if ($LASTEXITCODE -ne 0) { throw "Engine build failed" }

Copy-Item (Join-Path $buildDir "$Configuration\clipforge-engine.exe") $runtimeBin -Force
$pdb = Join-Path $buildDir "$Configuration\clipforge-engine.pdb"
if (Test-Path $pdb) { Copy-Item $pdb $runtimeBin -Force }
Copy-Item (Join-Path $appRoot 'third_party\sdl3\x64\SDL3.dll') $runtimeBin -Force # controllers in input overlays
Write-Host "Engine copied to $runtimeBin"
