<#
.SYNOPSIS
    Packs the source code into dist\ClipForge-<version>-source.zip, to share next to the installer.

.DESCRIPTION
    ClipForge is GPL software, so whoever gets the program has to be able to get the source it was built from too:
    ClipForge's own, and the exact OBS Studio source. SOURCES.txt in the zip says where the rest comes from.

    Only the folders listed below go in. The script stops if a file mentions this PC's user name or a user folder.
#>
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$version = (Select-Xml -Path (Join-Path $root 'Directory.Build.props') -XPath '//Version').Node.InnerText
$obs = Join-Path $root 'third_party\obs-src'
$name = "ClipForge-$version-source"
$stage = Join-Path $root "build\$name"
$zip = Join-Path $root "dist\$name.zip"

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage, (Join-Path $stage 'third_party') | Out-Null
foreach ($folder in 'assets', 'docs', 'engine', 'installer', 'plugins', 'scripts', 'src', 'tests', 'third_party\sdl3') {
    robocopy (Join-Path $root $folder) (Join-Path $stage $folder) /E /XD bin obj build __pycache__ TestResults /XF *.user *.pyc /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copying $folder failed ($LASTEXITCODE)." }
}
Copy-Item (Join-Path $root 'ClipForge.sln'), (Join-Path $root 'Directory.Build.props'), (Join-Path $root 'global.json'), (Join-Path $root '.editorconfig'), (Join-Path $root 'LICENSE'), (Join-Path $root 'LICENSE-GPL-2.0.txt'), (Join-Path $root 'README.md'), (Join-Path $root 'CHANGELOG.md') $stage
# Working notes that aren't shared. .gitignore keeps the same files out of the GitHub repository.
foreach ($note in 'ARCHITECTURE', 'CONVENTIONS', 'DESIGN_SYSTEM', 'LIMITATIONS', 'OFFLINE', 'TESTING') {
    Remove-Item (Join-Path $stage "docs\$note.md") -ErrorAction SilentlyContinue
}

$personal = [regex]::Escape($env:USERNAME) + '|[a-z]:\\+Users\\+\w'
# SDL's own headers have a made-up user folder as an example.
$found = Get-ChildItem $stage -Recurse -File | Where-Object { $_.FullName -notlike "$stage\third_party\*" -and $_.Extension -notin '.png', '.ico', '.ps', '.dll', '.lib' } | Select-String -Pattern $personal
if ($found) { throw "These lines name a person or a user folder. Fix them first:`n$(($found | ForEach-Object { "$($_.Path):$($_.LineNumber)" }) -join "`n")" }

# The LGPL asks for the source of exactly these libraries, so it goes in the zip and isn't only linked to.
$flyleafSources = @(Get-ChildItem (Join-Path $root 'third_party\flyleaf-sources') -Filter *.zip -ErrorAction SilentlyContinue)
if ($flyleafSources.Count -ne 3) { throw 'The source of Flyleaf, its FFmpeg and dav1d is missing. Run scripts\build-flyleaf-ffmpeg.ps1 first.' }
$flyleafSources | Copy-Item -Destination (Join-Path $stage 'third_party')
$deps = [regex]::Match((Get-Content (Join-Path $obs 'CMakePresets.json') -Raw), '"prebuilt":\s*\{[^{}]*?"version":\s*"([\d-]+)"').Groups[1].Value
if (-not $deps) { throw "The obs-deps version isn't in OBS's CMakePresets.json." }
$commit = (git -C $obs rev-parse HEAD)
if ($LASTEXITCODE -ne 0) { throw 'The OBS source in third_party\obs-src is missing. Run scripts\build-obs.ps1 first.' }
if (git -C $obs status --porcelain --ignore-submodules) { throw 'The OBS source in third_party\obs-src has changes, so the commit alone would not describe it.' }
git -C $obs archive --format=zip -o (Join-Path $stage 'third_party\obs-studio-source.zip') HEAD
if ($LASTEXITCODE -ne 0) { throw "git archive failed ($LASTEXITCODE)." }

@"
ClipForge $version source code

ClipForge's own source code is licensed under the GNU GPL, version 2 (LICENSE-GPL-2.0.txt) or, at your option, any later version.
The packaged programs are distributed under version 3 (LICENSE), because of the libraries in them. See docs\LICENSES.md.

Included:
  src, engine, tests     ClipForge
  scripts, installer     how it's built, packaged and turned into an installer
  plugins                Input Overlay's layouts, unchanged
  third_party\sdl3       SDL 3.2.22, the files the engine is built with
  third_party\obs-studio-source.zip
                         OBS Studio, unchanged, commit $commit
  third_party\flyleaf-*.zip, ffmpeg-*.zip, dav1d-*.zip
                         FlyleafLib 3.12.11, the FFmpeg with its author's patches that it plays with, and dav1d 1.5.5, all
                         unchanged. scripts\build-flyleaf-ffmpeg.ps1 and .sh are how the last two are built.

Not included, with the exact versions used:
  OBS's dependencies     https://github.com/obsproject/obs-deps/tree/$deps
                         Contains FFmpeg, x264, librist, SRT, curl and zlib.
  FFmpeg tools 7.0.1     https://github.com/FFmpeg/FFmpeg/commit/af25a4bfd2
                         Windows build: https://www.gyan.dev/ffmpeg/builds/
  whisper.cpp v1.9.6     https://github.com/ggml-org/whisper.cpp/tree/v1.9.6
  Input Overlay 5.1.3    https://github.com/univrsal/input-overlay (commit c095e21)
  SDL 3.2.22             https://github.com/libsdl-org/SDL/tree/release-3.2.22
  NuGet packages         the versions are in the .csproj files

To build it:
  1. Put this folder inside another folder, for example C:\ClipForge\ClippingApp.
  2. Next to it, get OBS Studio, so you have C:\ClipForge\OBS Studio\obs-studio:
       git clone https://github.com/obsproject/obs-studio "C:\ClipForge\OBS Studio\obs-studio"
       git -C "C:\ClipForge\OBS Studio\obs-studio" checkout $commit
  3. Follow docs\BUILD.md. Skip sync-input-overlay.ps1: its files are already here.
"@ | Set-Content (Join-Path $stage 'SOURCES.txt') -Encoding utf8

if (Test-Path $zip) { Remove-Item $zip }
& "$env:SystemRoot\System32\tar.exe" -a -c -f $zip -C (Join-Path $root 'build') $name
if ($LASTEXITCODE -ne 0) { throw "Making the zip failed ($LASTEXITCODE)." }
Remove-Item $stage -Recurse -Force
Write-Host "==> $zip ($([int]((Get-Item $zip).Length / 1MB)) MB)"
exit 0 # robocopy's success codes (1-7) would leak out otherwise
