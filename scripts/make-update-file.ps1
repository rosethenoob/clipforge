<#
.SYNOPSIS
    Writes dist\ClipForge-update.json, the signed file that tells ClipForge about a new version, and
    dist\ClipForge-<version>-files.json, the list it uses to download only the files that changed.

.DESCRIPTION
    Run it after package-portable.ps1, and upload the two files it makes with the release. ClipForge only installs what
    this file describes.

    -NewKey makes the signing key, once. BACK IT UP, somewhere that isn't this PC: without it, nobody who has ClipForge
    can get another update except by downloading it by hand. It must never be in the repository or in a package.

.PARAMETER KeyDir
    The folder with update-key.private.pem. Default: .clipforge in your user folder.

.PARAMETER NewKey
    Makes the key instead. Refuses if there is one.
#>
param(
    [string]$KeyDir = (Join-Path $env:USERPROFILE '.clipforge'),
    [switch]$NewKey
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$private = Join-Path $KeyDir 'update-key.private.pem'
$public = Join-Path $root 'assets\update-key.pem'
$tool = Join-Path $PSScriptRoot 'update-file.cs'

if ($NewKey) {
    dotnet run $tool -- new-key $private $public
    if ($LASTEXITCODE -ne 0) { throw 'No key was made.' }
    Write-Host "==> Made the signing key: $private" -ForegroundColor Yellow
    Write-Host '    Back it up somewhere that is not this PC. Without it, existing copies of ClipForge can never be updated again.' -ForegroundColor Yellow
    exit 0
}
if (-not (Test-Path $private)) { throw "The signing key is missing: $private. Copy it back from your backup. Only if there has never been one, make it with -NewKey." }

$version = (Select-Xml -Path (Join-Path $root 'Directory.Build.props') -XPath '//Version').Node.InnerText
$portable = Join-Path $root "dist\ClipForge-$version-portable.zip"
if (-not (Test-Path $portable)) { throw "$portable is missing. Run package-portable.ps1 first." }
$output = Join-Path $root 'dist\ClipForge-update.json'
dotnet run $tool -- sign $private $public $version $portable (Join-Path $root 'CHANGELOG.md') $output
if ($LASTEXITCODE -ne 0) { throw 'Signing failed.' }
Write-Host "==> $output (version $version)"

# The text of the GitHub release: this version's part of the changelog, and which file to download.
$part = [regex]::Match([IO.File]::ReadAllText((Join-Path $root 'CHANGELOG.md')), "(?ms)^## $([regex]::Escape($version)) [^\n]*\n(.*?)(?=^## |\z)").Groups[1].Value.Trim()
$notes = Join-Path $root 'dist\release-notes.md'
[IO.File]::WriteAllText($notes, @"
$part

### Which file do I need?

- ``ClipForge-Setup-$version.exe``: the installer, for most people.
- ``ClipForge-$version-portable.zip``: runs without installing. Unzip it anywhere and start ``ClipForge.exe``.
- ``ClipForge-$version-source.zip``: the source code, including the OBS Studio source it was built from. GitHub's own "Source code" downloads don't include OBS.
- The two ``.json`` files are for ClipForge, which uses them to update itself. You don't need them.

You need 64-bit Windows 11, or Windows 10 version 2004 or newer. Windows may say **Windows protected your PC**, because the installer isn't signed. If you trust it, click **More info**, then **Run anyway**.
"@)
Write-Host "==> $notes"
