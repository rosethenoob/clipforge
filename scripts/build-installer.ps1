<#
.SYNOPSIS
    Builds the Windows installer, dist\ClipForge-Setup-<version>.exe, from dist\ClipForge.

.DESCRIPTION
    Run scripts\package.ps1 first. Needs Inno Setup 6.6 or newer: winget install JRSoftware.InnoSetup

.PARAMETER Trial
    Builds an installer with its own name and id, for trying it out next to a real install.
#>
param(
    [switch]$Trial,
    [string]$OutputDir = (Join-Path $PSScriptRoot '..\dist')
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$package = Join-Path $root 'dist\ClipForge'
if (-not (Test-Path (Join-Path $package 'ClipForge.exe'))) { throw 'dist\ClipForge is missing. Run scripts\package.ps1 first.' }

$compiler = "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $compiler) { throw 'Inno Setup is missing. Install it with: winget install JRSoftware.InnoSetup' }

$version = (Select-Xml -Path (Join-Path $root 'Directory.Build.props') -XPath '//Version').Node.InnerText
$packaged = (Get-Item (Join-Path $package 'ClipForge.exe')).VersionInfo.FileVersion
if ($packaged -ne "$version.0") { throw "dist\ClipForge is version $packaged, but the source is $version. Run scripts\package.ps1 again." }

New-Item -ItemType Directory -Force $OutputDir | Out-Null
$OutputDir = (Resolve-Path $OutputDir).Path
$name = if ($Trial) { "ClipForge-Trial-Setup-$version" } else { "ClipForge-Setup-$version" }
$arguments = @('/Qp', "/DAppVersion=$version", "/DPackageDir=$package", "/DOutputDir=$OutputDir", "/DOutputName=$name")
if ($Trial) { $arguments += '/DTrial' }
& $compiler @arguments (Join-Path $root 'installer\ClipForge.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed ($LASTEXITCODE)." }
$setup = Get-Item (Join-Path $OutputDir "$name.exe")
Write-Host "==> $($setup.FullName) ($([int]($setup.Length / 1MB)) MB)"
