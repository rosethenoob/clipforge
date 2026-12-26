<#
.SYNOPSIS
    Builds the FFmpeg libraries that Flyleaf, the Library and Sessions player, is made for.

.DESCRIPTION
    Into third_party\flyleaf-ffmpeg. Builds copy the DLLs to a "flyleaf" folder next to ClipForge.exe. Without them ClipForge
    still builds, and plays videos with Windows' own player.
    Needed once, and after changing the FlyleafLib version: each version needs its own FFmpeg. Takes about 7 minutes.

    Flyleaf's author offers a build too, but about 35 libraries are linked into it and their exact versions aren't
    published, so we couldn't pass on their source as the LGPL asks. This one has FFmpeg, from the author's commit, and dav1d.

    The sources go to third_party\flyleaf-sources, for package-source.ps1. The compiler is a portable MSYS2 in WorkDir.
    Nothing is installed, and WorkDir can be deleted afterwards.

.PARAMETER WorkDir
    Must not have spaces in it: FFmpeg can't be built there.
#>
param([string]$WorkDir = "$env:SystemDrive\clipforge-ffmpeg-build")

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue' # the progress bar makes the download many times slower
if ($WorkDir -match '\s') { throw "FFmpeg can't be built in a path with spaces: $WorkDir" }
$root = Split-Path $PSScriptRoot -Parent
$target = Join-Path $root 'third_party\flyleaf-ffmpeg'
$sources = Join-Path $root 'third_party\flyleaf-sources'
$bash = Join-Path $WorkDir 'msys64\usr\bin\bash.exe'
$repositories = @(
    @{ Name = 'ffmpeg'; Url = 'https://github.com/SuRGeoNix/FFmpeg'; Commit = '53b08558ea30c36e3fc83b85dc66863045daf221' }
    @{ Name = 'dav1d'; Url = 'https://code.videolan.org/videolan/dav1d.git'; Commit = '6c7bee685677fd997a431302be4fea8ea4017606' } # 1.5.5
    @{ Name = 'flyleaf'; Url = 'https://github.com/SuRGeoNix/Flyleaf'; Commit = '67849e5cd5e706406a1321da816e0055000b7ea8' } # 3.12.11, only to pass on
)

function Invoke-Tool([scriptblock]$command, [string]$what) {
    # Git and pacman write progress to stderr, which would count as an error here.
    $ErrorActionPreference = 'Continue'
    & $command 2>&1 | ForEach-Object { "$_" } | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$what failed ($LASTEXITCODE)." }
}

New-Item -ItemType Directory -Force $WorkDir, $target, $sources | Out-Null
foreach ($repository in $repositories) {
    $folder = Join-Path $WorkDir $repository.Name
    if (-not (Test-Path (Join-Path $folder '.git'))) {
        Write-Host "==> Getting $($repository.Name)"
        Invoke-Tool { git init -q $folder } 'git init'
    }
    Invoke-Tool { git -C $folder -c core.autocrlf=false fetch -q --depth 1 $repository.Url $repository.Commit } "Getting $($repository.Name)"
    Invoke-Tool { git -C $folder -c core.autocrlf=false -c advice.detachedHead=false checkout -q --force $repository.Commit } 'git checkout'
}

if (-not (Test-Path $bash)) {
    Write-Host '==> Getting MSYS2'
    $archive = Join-Path $WorkDir 'msys2.tar.xz'
    Invoke-WebRequest 'https://github.com/msys2/msys2-installer/releases/download/nightly-x86_64/msys2-base-x86_64-latest.tar.xz' -OutFile $archive -UseBasicParsing
    Invoke-Tool { & "$env:SystemRoot\System32\tar.exe" -xf $archive -C $WorkDir } 'Unpacking MSYS2'
}
$env:MSYSTEM = 'UCRT64'
Invoke-Tool { & $bash -lc 'pacman -Sy --noconfirm --needed make nasm diffutils mingw-w64-ucrt-x86_64-{gcc,meson,ninja,pkgconf}' } 'Getting the compiler'

$script = Join-Path $WorkDir 'build.sh' # a copy, because this folder's path may have spaces
Copy-Item (Join-Path $PSScriptRoot 'build-flyleaf-ffmpeg.sh') $script -Force
$unix = '/' + $WorkDir.Substring(0, 1).ToLowerInvariant() + $WorkDir.Substring(2).Replace('\', '/')
Invoke-Tool { & $bash -lc "bash '$unix/build.sh' '$unix'" } 'The build'

Write-Host '==> Copying the libraries, their licenses and their source'
Get-ChildItem $target -File | Remove-Item -Force
Copy-Item (Join-Path $WorkDir 'out\clipforge\bin\*.dll') $target
$licenses = Join-Path $target 'licenses'
New-Item -ItemType Directory -Force $licenses | Out-Null
$runtime = Join-Path $WorkDir 'msys64\ucrt64\share\licenses'
Copy-Item (Join-Path $WorkDir 'ffmpeg\COPYING.LGPLv3') (Join-Path $licenses 'Flyleaf-LICENSE-LGPL-3.0.txt')
Copy-Item (Join-Path $WorkDir 'ffmpeg\COPYING.LGPLv2.1') (Join-Path $licenses 'Flyleaf-FFmpeg-LICENSE-LGPL-2.1.txt')
Copy-Item (Join-Path $WorkDir 'dav1d\COPYING') (Join-Path $licenses 'dav1d-LICENSE-BSD-2-Clause.txt')
Copy-Item (Join-Path $runtime 'crt\COPYING.MinGW-w64-runtime.txt') (Join-Path $licenses 'MinGW-w64-runtime-LICENSE.txt')
Copy-Item (Join-Path $runtime 'winpthreads\COPYING') (Join-Path $licenses 'winpthreads-LICENSE-MIT.txt')
foreach ($repository in $repositories) {
    $zip = Join-Path $sources "$($repository.Name)-$($repository.Commit.Substring(0, 10)).zip"
    Invoke-Tool { git -C (Join-Path $WorkDir $repository.Name) archive --format=zip "--prefix=$($repository.Name)/" -o $zip $repository.Commit } 'git archive'
}
Write-Host "==> Flyleaf's FFmpeg is in $target"
