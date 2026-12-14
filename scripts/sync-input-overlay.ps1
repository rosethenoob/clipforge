<#
.SYNOPSIS
  Copies what ClipForge uses from the Input Overlay plugin into ClippingApp.

.DESCRIPTION
  Source: <project>\Plugins\Input Overlay (never changed by this script).
    Presets\         -> plugins\input-overlay\presets   (layouts, pictures, credits)
    LICENSE          -> plugins\input-overlay\LICENSE
    deps\sdl3        -> third_party\sdl3                (controller support for the engine)
  Run it once before build-engine.ps1, and again after updating the plugin.
#>
param([string]$Source = (Join-Path $PSScriptRoot '..\..\Plugins\Input Overlay'))

$ErrorActionPreference = 'Stop'
$appRoot = Split-Path -Parent $PSScriptRoot
$Source = (Resolve-Path $Source).Path
$plugin = Join-Path $Source 'input-overlay'
$presetSource = Join-Path $Source 'Presets'
$target = Join-Path $appRoot 'plugins\input-overlay'
$presetTarget = Join-Path $target 'presets'

# Editor projects (.xcf, .pdn, .kra, .ai), archives and the browser-based input history page aren't needed.
$wanted = '.json', '.png', '.md', '.txt'
if (Test-Path $presetTarget) { Remove-Item $presetTarget -Recurse -Force }
$copied = 0
foreach ($file in Get-ChildItem $presetSource -Recurse -File) {
    $relative = $file.FullName.Substring($presetSource.Length + 1)
    if ($wanted -notcontains $file.Extension.ToLowerInvariant() -or $relative -like 'input-history-windows\*') { continue }
    $destination = Join-Path $presetTarget $relative
    New-Item -ItemType Directory -Force (Split-Path $destination) | Out-Null
    Copy-Item -LiteralPath $file.FullName $destination
    $copied++
}
Copy-Item -LiteralPath (Join-Path $plugin 'LICENSE') (Join-Path $target 'LICENSE') -Force

$sdl = Join-Path $appRoot 'third_party\sdl3'
New-Item -ItemType Directory -Force (Join-Path $sdl 'include'), (Join-Path $sdl 'x64') | Out-Null
Copy-Item (Join-Path $plugin 'deps\sdl3\include\*') (Join-Path $sdl 'include') -Recurse -Force
Copy-Item (Join-Path $plugin 'deps\sdl3\bin\x64\SDL3.dll'), (Join-Path $plugin 'deps\sdl3\bin\x64\SDL3.lib') (Join-Path $sdl 'x64') -Force


# The plugin ships SDL3 without its license file, but every SDL header starts with the text.
$header = [IO.File]::ReadAllText((Get-ChildItem (Join-Path $sdl 'include') -Recurse -Filter 'SDL.h' | Select-Object -First 1).FullName)
$license = $header.Substring(0, $header.IndexOf('*/')).TrimStart('/', '*', "`r", "`n") -replace '(?m)^ {2}', ''
[IO.File]::WriteAllText((Join-Path $sdl 'LICENSE.txt'), $license.Trim() + "`r`n")

Write-Host "Copied $copied preset files and SDL3."
