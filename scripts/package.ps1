<#
.SYNOPSIS
    Builds the app folder, dist\ClipForge\ (and optionally the portable .zip).

.DESCRIPTION
    Layout produced (everything ClipForge needs, nothing downloaded at runtime):

      dist\ClipForge\
        ClipForge.exe + .NET runtime (self-contained, no .NET install needed)
        flyleaf\                  FFmpeg libraries for the Library and Sessions player
        engine\bin\64bit\clipforge-engine.exe, obs.dll, obs-ffmpeg-mux.exe, ...
        engine\data\...           libobs effects, plugin data
        engine\core\<module>\     OBS modules we load (capture, audio, encoders)
        plugins\input-overlay\   presets and their credits
        tools\ffmpeg.exe, ffprobe.exe
        licenses\                 GPL texts and third-party notices
        README.txt

    Debug symbols (.pdb) are left out of the package; keep them from the
    build folders if you need to analyse a crash dump.

    Prerequisites: scripts\build-obs.ps1 and scripts\build-engine.ps1 have run,
    ffmpeg/ffprobe are on PATH (or pass -FfmpegDir).

.PARAMETER BuildOptions
    Extra options for dotnet publish. To try out updates: '-p:UpdateFeed=http://localhost:8123','-p:UpdateKey=C:\...\key.pem'

.PARAMETER Zip
    Also create dist\ClipForge-<version>-portable.zip (package-portable.ps1).
#>
param(
    [string]$FfmpegDir = '',
    [string[]]$BuildOptions = @(),
    [switch]$Zip
)

$ErrorActionPreference = 'Continue' # native tools write progress to stderr
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$dist = Join-Path $root 'dist'
$out = Join-Path $dist 'ClipForge'
$obsDist = Join-Path $root 'third_party\obs-dist'
$marker = Join-Path $out '.clipforge-dist'

function Fail($message) { Write-Host $message -ForegroundColor Red; exit 1 }

if (-not (Test-Path (Join-Path $obsDist 'bin\64bit\clipforge-engine.exe'))) { Fail 'Engine runtime missing. Run scripts\build-obs.ps1 and scripts\build-engine.ps1 first.' }
$overlay = Join-Path $root 'plugins\input-overlay'
if (-not (Test-Path (Join-Path $overlay 'presets'))) { Fail 'Input Overlay presets missing. Run scripts\sync-input-overlay.ps1 first.' }
# The app builds without these and falls back to Windows' player, so a forgotten build would go unnoticed.
$flyleaf = Join-Path $root 'third_party\flyleaf-ffmpeg'
if (-not (Test-Path (Join-Path $flyleaf 'avcodec-*.dll')) -or -not (Test-Path (Join-Path $flyleaf 'licenses\*.txt'))) { Fail "Flyleaf's FFmpeg is missing. Run scripts\build-flyleaf-ffmpeg.ps1 first." }
if (-not $FfmpegDir) {
    $ffmpeg = Get-Command ffmpeg -ErrorAction SilentlyContinue
    if (-not $ffmpeg) { Fail 'ffmpeg not found on PATH. Install it or pass -FfmpegDir.' }
    $FfmpegDir = Split-Path $ffmpeg.Source
}
foreach ($tool in 'ffmpeg.exe', 'ffprobe.exe') {
    if (-not (Test-Path (Join-Path $FfmpegDir $tool))) { Fail "$tool not found in $FfmpegDir" }
}
if (Get-Process ClipForge -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$out*" }) { Fail 'Close the packaged ClipForge first.' }

# Only ever wipe a folder this script created.
if (Test-Path $out) {
    if (-not (Test-Path $marker)) { Fail "$out exists but wasn't created by package.ps1; refusing to delete it." }
    Remove-Item $out -Recurse -Force
}
New-Item -ItemType Directory -Force $out | Out-Null
Set-Content $marker 'created by scripts\package.ps1'

Write-Host '==> Publishing the app (self-contained, win-x64)'
dotnet publish (Join-Path $root 'src\ClipForge.App\ClipForge.App.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishReadyToRun=true -p:DebugType=none @BuildOptions -o $out --nologo -v q
if ($LASTEXITCODE -ne 0) { Fail 'dotnet publish failed.' }
if (-not (Test-Path (Join-Path $out 'flyleaf\avcodec-*.dll'))) { Fail "Flyleaf's FFmpeg isn't in the published app." }

Write-Host '==> Copying the capture engine and OBS runtime'
foreach ($part in 'bin', 'data', 'core') {
    $source = Join-Path $obsDist $part
    $target = Join-Path $out "engine\$part"
    robocopy $source $target /E /XF *.pdb /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { Fail "Copying $part failed (robocopy $LASTEXITCODE)." }
}

Write-Host '==> Copying the Input Overlay presets'
robocopy $overlay (Join-Path $out 'plugins\input-overlay') /E /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { Fail "Copying the presets failed (robocopy $LASTEXITCODE)." }

Write-Host '==> Copying ffmpeg tools'
New-Item -ItemType Directory -Force (Join-Path $out 'tools') | Out-Null
Copy-Item (Join-Path $FfmpegDir 'ffmpeg.exe'), (Join-Path $FfmpegDir 'ffprobe.exe') (Join-Path $out 'tools')

# Optional transcription engine (scripts\build-whisper.ps1). No models: users opt in from Settings.
$whisperBin = Join-Path $root 'third_party\whisper-bin'
if (Test-Path (Join-Path $whisperBin 'whisper-cli.exe')) {
    Write-Host '==> Copying whisper-cli (transcription)'
    New-Item -ItemType Directory -Force (Join-Path $out 'tools\whisper') | Out-Null
    Copy-Item (Join-Path $whisperBin 'whisper-cli.exe'), (Join-Path $whisperBin 'VERSION.txt') (Join-Path $out 'tools\whisper')
} else {
    Write-Warning 'whisper-cli.exe not built (scripts\build-whisper.ps1); transcription will show as unavailable.'
}

# The engine, OBS and whisper-cli need Microsoft's C++ runtime, which a fresh Windows doesn't have. Microsoft allows
# shipping these files next to the programs. They come from the Visual Studio that built the engine: an older runtime
# can crash newer code.
Write-Host '==> Copying the Visual C++ runtime'
$redist = Get-ChildItem "$env:ProgramFiles\Microsoft Visual Studio\2022\*\VC\Redist\MSVC\14.*\x64" -Directory -ErrorAction SilentlyContinue |
    Sort-Object { [version]$_.Parent.Name } | Select-Object -Last 1
if (-not $redist) { Fail 'The Visual C++ runtime files are missing. Install "C++ 2022 Redistributable Update" with the Visual Studio Installer.' }
foreach ($folder in 'engine\bin\64bit', 'tools\whisper') {
    $folder = Join-Path $out $folder
    if (-not (Test-Path $folder)) { continue }
    # Only the ones a program in the package asks for, found by the names written in the files.
    $asking = if ($folder -like '*whisper') { $folder } else { Join-Path $out 'engine' }
    $names = Get-ChildItem $asking -Recurse -Include *.exe, *.dll | ForEach-Object {
        $text = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($_.FullName))
        [regex]::Matches($text, '(?i)\b(vcruntime|msvcp|concrt|vcomp)140\w*\.dll') | ForEach-Object { $_.Value.ToLowerInvariant() }
    } | Sort-Object -Unique
    foreach ($name in $names) {
        $file = Get-ChildItem $redist.FullName -Recurse -Filter $name | Select-Object -First 1
        if (-not $file) { Fail "$name is needed by the package but isn't in $($redist.FullName)." }
        Copy-Item $file.FullName $folder
    }
    Write-Host "    $($folder.Substring($out.Length + 1)): $($names -join ', ')"
}

Write-Host '==> Licences and notices'
$licenses = Join-Path $out 'licenses'
New-Item -ItemType Directory -Force $licenses | Out-Null
Copy-Item (Join-Path $root 'third_party\obs-src\COPYING') (Join-Path $licenses 'OBS-Studio-COPYING-GPL-2.0.txt')
Copy-Item (Join-Path $overlay 'LICENSE') (Join-Path $licenses 'Input-Overlay-LICENSE-GPL-2.0.txt')
Copy-Item (Join-Path $root 'third_party\sdl3\LICENSE.txt') (Join-Path $licenses 'SDL3-LICENSE-zlib.txt')
$ffmpegLicense = Join-Path (Split-Path $FfmpegDir) 'LICENSE'
if (Test-Path $ffmpegLicense) { Copy-Item $ffmpegLicense (Join-Path $licenses 'FFmpeg-LICENSE.txt') }
# LGPL-3.0 adds to GPL-3.0, so it's only complete together with that text (the FFmpeg-LICENSE.txt above).
if (-not (Test-Path $ffmpegLicense)) { Fail "The GPL-3.0 text is missing: $ffmpegLicense" }
Copy-Item (Join-Path $flyleaf 'licenses\*.txt') $licenses
Copy-Item (Join-Path $PSScriptRoot 'flyleaf-notices.txt') (Join-Path $licenses 'Flyleaf-dependencies-LICENSE-MIT.txt')
$ffmpegReadme = Join-Path (Split-Path $FfmpegDir) 'README.txt'
if (Test-Path $ffmpegReadme) { Copy-Item $ffmpegReadme (Join-Path $licenses 'FFmpeg-build-README.txt') }
if (Test-Path (Join-Path $whisperBin 'LICENSE.whisper.cpp.txt')) { Copy-Item (Join-Path $whisperBin 'LICENSE.whisper.cpp.txt') (Join-Path $licenses 'whisper.cpp-LICENSE-MIT.txt') }
Copy-Item (Join-Path $root 'docs\LICENSES.md') (Join-Path $licenses 'THIRD-PARTY-NOTICES.md') -ErrorAction SilentlyContinue
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $licenses 'ClipForge-LICENSE-GPL-3.0.txt') -ErrorAction Stop
Copy-Item (Join-Path $root 'LICENSE-GPL-2.0.txt') (Join-Path $licenses 'ClipForge-source-LICENSE-GPL-2.0.txt') -ErrorAction Stop
Copy-Item (Join-Path $root 'docs\USER_GUIDE.md') (Join-Path $out 'USER_GUIDE.md') -ErrorAction SilentlyContinue

@"
ClipForge $((Select-Xml -Path (Join-Path $root 'Directory.Build.props') -XPath '//Version').Node.InnerText)

Run ClipForge.exe. There's nothing to install, and it works without an internet connection.
Instant replay turns on by itself after a few seconds.

- Press Alt+F10 to save a clip, Alt+F11 to extend your last clip, and Alt+F12 to
  take a screenshot. You can change these in Settings > Shortcuts.
- Clips are saved to Videos\ClipForge unless you pick another folder in Settings.
- Settings, the library index and logs are kept in %LOCALAPPDATA%\ClipForge.
  To keep them in a "data" folder here instead, create an empty file named
  portable.txt next to ClipForge.exe.

USER_GUIDE.md explains everything else. The licenses folder has the open-source
licenses for OBS Studio, Input Overlay, SDL, FFmpeg, Flyleaf, whisper.cpp and the other included components.
"@ | Set-Content (Join-Path $out 'README.txt') -Encoding utf8

$sizeMb = [int]((Get-ChildItem $out -Recurse -File | Measure-Object Length -Sum).Sum / 1MB)
Write-Host "==> dist\ClipForge ready ($sizeMb MB)"

if ($Zip) {
    & (Join-Path $PSScriptRoot 'package-portable.ps1')
}
# robocopy's success codes (1-7) would otherwise leak out as this script's exit code.
exit 0
