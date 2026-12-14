<#
.SYNOPSIS
    Builds whisper-cli.exe (whisper.cpp) for ClipForge's optional transcription.

.DESCRIPTION
    Clones a pinned whisper.cpp release into third_party\whisper.cpp-src (the
    only network step; skipped when the folder already exists), builds the
    CPU version with CMake + Visual Studio 2022, and copies whisper-cli.exe
    and the licence to third_party\whisper-bin. package.ps1 bundles that
    folder as dist\ClipForge\tools\whisper.

    CPU only: GGML_NATIVE is off so the exe runs on any x64 CPU with AVX2,
    not just this one. A GPU (Vulkan) build needs the Vulkan SDK, which this
    machine doesn't have; see docs/LIMITATIONS.md.

    Models are NOT part of the build. Users opt in and get them from the app.
#>
param(
    [string]$Tag = 'v1.9.6'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$src = Join-Path $root 'third_party\whisper.cpp-src'
$build = Join-Path $root 'build\whisper'
$bin = Join-Path $root 'third_party\whisper-bin'

if (-not (Test-Path $src)) {
    Write-Host "==> Cloning whisper.cpp $Tag"
    git clone --depth 1 --branch $Tag https://github.com/ggml-org/whisper.cpp.git $src
    if ($LASTEXITCODE -ne 0) { throw 'git clone failed' }
}

$cmakeCommand = Get-Command cmake -ErrorAction SilentlyContinue
$cmake = if ($cmakeCommand) { $cmakeCommand.Source } else { 'C:\Program Files\CMake\bin\cmake.exe' }

# Same Windows SDK registry workaround as build-obs.ps1 / build-engine.ps1:
# without it CMake's compiler probe can't find the UCRT and reports no compiler.
$kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\'
if (-not $env:UCRTContentRoot -and (Test-Path (Join-Path $kitsRoot 'Lib'))) { $env:UCRTContentRoot = $kitsRoot }
Remove-Item (Join-Path $build 'CMakeCache.txt') -ErrorAction SilentlyContinue # a failed probe is cached

Write-Host '==> Configuring'
& $cmake -S $src -B $build -G 'Visual Studio 17 2022' -A x64 -T v143 -DCMAKE_SYSTEM_VERSION=10.0.26100.0 `
    -DBUILD_SHARED_LIBS=OFF -DGGML_NATIVE=OFF -DGGML_AVX=ON -DGGML_AVX2=ON -DGGML_FMA=ON -DGGML_F16C=ON `
    -DWHISPER_BUILD_TESTS=OFF -DWHISPER_BUILD_SERVER=OFF -DWHISPER_SDL2=OFF -DWHISPER_CURL=OFF
if ($LASTEXITCODE -ne 0) { throw 'cmake configure failed' }

Write-Host '==> Building'
& $cmake --build $build --config Release --target whisper-cli -- /m
if ($LASTEXITCODE -ne 0) { throw 'cmake build failed' }

$exe = Get-ChildItem -Path $build -Recurse -Filter 'whisper-cli.exe' | Where-Object { $_.FullName -match 'Release' } | Select-Object -First 1
if (-not $exe) { throw 'whisper-cli.exe not found after build' }
New-Item -ItemType Directory -Force $bin | Out-Null
Copy-Item $exe.FullName (Join-Path $bin 'whisper-cli.exe') -Force
Copy-Item (Join-Path $src 'LICENSE') (Join-Path $bin 'LICENSE.whisper.cpp.txt') -Force
Set-Content -Path (Join-Path $bin 'VERSION.txt') -Value "whisper.cpp $Tag (CPU, AVX2)" -Encoding utf8
Write-Host "==> $bin\whisper-cli.exe ready"
