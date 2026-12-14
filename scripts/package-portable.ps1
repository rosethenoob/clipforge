<#
.SYNOPSIS
    Packs dist\ClipForge into dist\ClipForge-<version>-portable.zip.

.DESCRIPTION
    Run scripts\package.ps1 first. The zip has portable.txt in it, so ClipForge keeps its settings, library index and logs
    in a "data" folder next to itself (AppPaths.cs). dist\ClipForge doesn't get that file and isn't changed.
#>
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$package = Join-Path $root 'dist\ClipForge'
if (-not (Test-Path (Join-Path $package 'ClipForge.exe'))) { throw 'dist\ClipForge is missing. Run scripts\package.ps1 first.' }
$version = (Select-Xml -Path (Join-Path $root 'Directory.Build.props') -XPath '//Version').Node.InnerText
$packaged = (Get-Item (Join-Path $package 'ClipForge.exe')).VersionInfo.FileVersion
if ($packaged -ne "$version.0") { throw "dist\ClipForge is version $packaged, but the source is $version. Run scripts\package.ps1 again." }

$stage = Join-Path $root 'build\portable'
$zip = Join-Path $root "dist\ClipForge-$version-portable.zip"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
# "data" would be someone's own settings and library, if this folder was ever used as a portable ClipForge. ".update" is
# what an update leaves for a moment (FolderUpdate.cs).
robocopy $package (Join-Path $stage 'ClipForge') /E /XD (Join-Path $package 'data') (Join-Path $package '.update') /XF .clipforge-dist portable.txt README.txt /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "Copying dist\ClipForge failed ($LASTEXITCODE)." }

Set-Content (Join-Path $stage 'ClipForge\portable.txt') 'This file tells ClipForge to keep its settings and library in the "data" folder here. Keep it next to ClipForge.exe.' -Encoding ascii
@"
ClipForge $version, portable version

Unzip the whole folder somewhere you can save files, then run ClipForge.exe. There's nothing to install, and it
works without an internet connection. Instant replay turns on by itself after a few seconds.

- Press Alt+F10 to save a clip, Alt+F11 to extend your last clip, and Alt+F12 to
  take a screenshot. You can change these in Settings > Shortcuts.
- Clips are saved to Videos\ClipForge unless you pick another folder in Settings.
- Settings, the library index and logs are kept in the "data" folder here. Keep portable.txt: without it, ClipForge
  uses %LOCALAPPDATA%\ClipForge instead.
- ClipForge checks GitHub once a day for a new version, and Settings > Updates can install it for you. You can also quit
  ClipForge and unzip the new version over this folder. Your "data" folder stays either way.

USER_GUIDE.md explains everything else. The licenses folder has the open-source
licenses for OBS Studio, Input Overlay, SDL, FFmpeg, whisper.cpp and the other included components.
"@ | Set-Content (Join-Path $stage 'ClipForge\README.txt') -Encoding utf8

if (Test-Path $zip) { Remove-Item $zip }
& "$env:SystemRoot\System32\tar.exe" -a -c -f $zip -C $stage ClipForge
if ($LASTEXITCODE -ne 0) { throw "Making the zip failed ($LASTEXITCODE)." }
Remove-Item $stage -Recurse -Force
Write-Host "==> $zip ($([int]((Get-Item $zip).Length / 1MB)) MB)"
exit 0 # robocopy's success codes (1-7) would leak out otherwise
