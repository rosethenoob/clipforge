<#
.SYNOPSIS
  Builds libobs + the capture/encode plugins ClipForge needs from the OBS source.

.DESCRIPTION
  WHY a separate clone: OBS's Windows CMake downloads prebuilt deps into
  "<source>/.deps". To keep the user's upstream checkout at
  "..\..\OBS Studio\obs-studio" untouched, we build from a local git clone in
  third_party\obs-src (same commit). Network is needed ONCE, for the obs-deps
  download; afterwards everything builds offline.

  The frontend (Qt UI), browser (CEF), scripting and pro-video plugins are
  disabled: ClipForge never shows OBS's UI and must not pull in network or
  heavyweight runtime components.

  Output: third_party\obs-dist\ (bin\64bit, data, obs-plugins\64bit) â€” the
  runtime layout libobs expects, copied into dist\ by package.ps1.
#>
[CmdletBinding()]
param(
    [ValidateSet('RelWithDebInfo', 'Release', 'Debug')]
    [string]$Configuration = 'RelWithDebInfo',
    [switch]$SkipConfigure
)

# 'Continue', not 'Stop': Windows PowerShell 5.1 turns any native stderr line
# (CMake prints author warnings there) into a terminating error. Failures are
# detected through $LASTEXITCODE after each native call instead.
$ErrorActionPreference = 'Continue'
$appRoot = Split-Path -Parent $PSScriptRoot
$upstream = Join-Path (Split-Path -Parent $appRoot) 'OBS Studio\obs-studio'
$source = Join-Path $appRoot 'third_party\obs-src'
$buildDir = Join-Path $appRoot 'third_party\obs-build'
$installDir = Join-Path $appRoot 'third_party\obs-dist'
$cmakeCommand = Get-Command cmake -ErrorAction SilentlyContinue
$cmake = if ($cmakeCommand) { $cmakeCommand.Source } else { 'C:\Program Files\CMake\bin\cmake.exe' }
if (-not (Test-Path $cmake)) { throw "CMake not found. Install it with: winget install Kitware.CMake" }

# WORKAROUND (this machine): the 64-bit registry value
# HKLM\SOFTWARE\Microsoft\Windows Kits\Installed Roots\KitsRoot10 points at
# "C:\Program Files\Windows Kits\10\" (no UCRT libs), so MSBuild fails with
# LNK1104 'ucrtd.lib'. MSBuild only reads the registry when UCRTContentRoot is
# unset, so pinning it here avoids editing the system registry.
$kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\'
if (-not $env:UCRTContentRoot -and (Test-Path (Join-Path $kitsRoot 'Lib'))) {
    $env:UCRTContentRoot = $kitsRoot
}

if (-not (Test-Path (Join-Path $source '.git'))) {
    Write-Host "Cloning upstream OBS source (local, read-only use of upstream) ..."
    git clone --local --no-hardlinks $upstream $source
    if ($LASTEXITCODE -ne 0) { throw "git clone failed" }
}

# plugins/CMakeLists.txt aborts if obs-browser/obs-websocket are absent even
# when disabled (checked out, never built). win-dshow (webcam support, a
# mandatory core module) needs libdshowcapture and its nested submodule.
if (-not (Test-Path (Join-Path $source 'deps\libdshowcapture\src\external\capture-device-support\.git'))) {
    git -C $source submodule update --init plugins/obs-browser plugins/obs-websocket
    if ($LASTEXITCODE -ne 0) { throw "git submodule update failed" }
    git -C $source submodule update --init --recursive deps/libdshowcapture/src
    if ($LASTEXITCODE -ne 0) { throw "git submodule update (libdshowcapture) failed" }
}

if (-not $SkipConfigure) {
    # Toolset v143/14.44 matches what upstream's CMakePresets.json pins.
    $configureArgs = @(
        '-S', $source, '-B', $buildDir,
        '-G', 'Visual Studio 17 2022', '-A', 'x64', '-T', 'v143',
        '-DCMAKE_SYSTEM_VERSION=10.0.26100.0',
        '-DENABLE_FRONTEND=OFF',
        '-DENABLE_BROWSER=OFF',
        '-DENABLE_SCRIPTING=OFF',
        '-DENABLE_WEBSOCKET=OFF',
        '-DENABLE_WEBRTC=OFF',
        '-DENABLE_VLC=OFF',
        '-DENABLE_AJA=OFF',
        '-DENABLE_DECKLINK=OFF',
        '-DENABLE_VST=OFF',
        '-DENABLE_VST3=OFF',
        '-DENABLE_VIRTUALCAM=OFF',
        '-DENABLE_NVAFX=OFF',
        '-DENABLE_NVVFX=OFF',
        # Offline-first: never phone home for service/compat lists at runtime.
        '-DENABLE_SERVICE_UPDATES=OFF',
        '-DENABLE_COMPAT_UPDATES=OFF',
        '-DENABLE_CCACHE=OFF',
        '-DCMAKE_COMPILE_WARNING_AS_ERROR=OFF',
        "-DCMAKE_INSTALL_PREFIX=$installDir"
    )
    & $cmake @configureArgs
    if ($LASTEXITCODE -ne 0) { throw "CMake configure failed ($LASTEXITCODE)" }
}

# Build ONLY what the engine loads. A full build also compiles Qt UI plugins
# (frontend-tools, asio-output-ui) that ignore ENABLE_FRONTEND=OFF, and
# obs-qsv11 / win-dshow, which need the Visual Studio ATL component. The
# engine loads its modules explicitly (engine/src/module_loader.cpp), so the
# rest of the upstream core-module list is irrelevant to us.
$engineModules = @('obs-ffmpeg', 'obs-x264', 'obs-nvenc', 'win-capture', 'win-wasapi', 'obs-filters', 'image-source')
$atlInstalled = [bool](Get-ChildItem 'C:\Program Files\Microsoft Visual Studio\*\*\VC\Tools\MSVC\*\atlmfc\include\atlbase.h' -ErrorAction SilentlyContinue)
if ($atlInstalled) {
    # Intel Quick Sync encoder; only buildable with the VS "C++ ATL" component.
    $engineModules += 'obs-qsv11'
} else {
    Write-Warning "Visual Studio C++ ATL component not installed: building without Intel Quick Sync (obs-qsv11)."
}
# obs-amf-test / obs-nvenc-test are tiny probe executables the encoder plugins
# spawn (from the running exe's folder) to check for hardware support without
# risking a driver crash in-process. Without them AMF/NVENC never register.
$targets = @('libobs', 'libobs-d3d11', 'libobs-winrt', 'obs-ffmpeg-mux', 'obs-amf-test', 'obs-nvenc-test') + $engineModules

& $cmake --build $buildDir --config $Configuration --parallel --target @targets
if ($LASTEXITCODE -ne 0) { throw "OBS build failed ($LASTEXITCODE)" }

# ---- Stage a minimal runtime into third_party\obs-dist ---------------------
# Layout mirrors OBS's own rundir so libobs' relative lookups keep working:
#   bin\64bit\   obs.dll, graphics modules, obs-ffmpeg-mux.exe, FFmpeg DLLs
#                (the engine exe is placed here too, see build-engine.ps1)
#   data\libobs\ shaders/effects
#   core\<module>\<module>.dll + data\
$rundir = Join-Path $buildDir "rundir\$Configuration"
if (Test-Path $installDir) { Remove-Item -Recurse -Force $installDir }
New-Item -ItemType Directory -Force (Join-Path $installDir 'bin\64bit'), (Join-Path $installDir 'core') | Out-Null

Copy-Item (Join-Path $rundir 'bin\64bit\*') (Join-Path $installDir 'bin\64bit') -Recurse -Exclude 'obs-frontend-api.*'
Copy-Item (Join-Path $rundir 'data') $installDir -Recurse
foreach ($module in $engineModules) {
    Copy-Item (Join-Path $rundir "core\$module") (Join-Path $installDir 'core') -Recurse
}

# FFmpeg/x264/SRT/RIST runtime DLLs from obs-deps. lua51 (scripting) and
# datachannel (WebRTC) belong to disabled features and are left out.
$depsBin = Get-ChildItem (Join-Path $source '.deps') -Directory -Filter 'obs-deps-*-x64' |
    Where-Object { $_.Name -notlike '*qt6*' } | Select-Object -First 1
Get-ChildItem (Join-Path $depsBin.FullName 'bin') -Filter *.dll |
    Where-Object { $_.Name -notin @('lua51.dll', 'datachannel.dll') } |
    Copy-Item -Destination (Join-Path $installDir 'bin\64bit')

Write-Host "OBS runtime staged to $installDir (modules: $($engineModules -join ', '))"

