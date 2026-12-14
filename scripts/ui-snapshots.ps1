<#
.SYNOPSIS
    Renders every ClipForge page to PNG for visual review.

.DESCRIPTION
    Runs the built app in portable mode with a throwaway data folder and a
    library seeded with a few generated clips (ffmpeg test patterns), passing
    --ui-snapshots so the app renders each page itself and then quits.
    Output: <OutDir>\00-Home.png, 01-Clips.png, ...

    Never touches %LOCALAPPDATA%\ClipForge or your Videos folder.
#>
param(
    [string]$AppDir = (Join-Path $PSScriptRoot '..\src\ClipForge.App\bin\Debug\net10.0-windows'),
    [string]$OutDir = (Join-Path $PSScriptRoot '..\build\ui-snapshots'),
    [string]$WorkDir = (Join-Path $env:TEMP 'clipforge-ui-snapshots'),
    [switch]$EmptyLibrary,
    # Only these scenes of UiSnapshots.Scenes.cs, separated by commas. Empty = everything, which takes several minutes.
    [string]$Only = ''
)

$ErrorActionPreference = 'Continue' # ffmpeg logs to stderr
$AppDir = (Resolve-Path $AppDir).Path
$exe = Join-Path $AppDir 'ClipForge.exe'
if (-not (Test-Path $exe)) { Write-Host "ClipForge.exe not found in $AppDir" -ForegroundColor Red; exit 1 }
# Without the checks the app would ignore the switch and start normally, recording this PC's screen.
$appCode = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes((Join-Path $AppDir 'ClipForge.dll')))
if (-not $appCode.Contains('--ui-snapshots'.ToCharArray() -join "`0")) { Write-Host 'This build has no UI checks. Use a Debug build, or publish with -p:UiChecks=true.' -ForegroundColor Red; exit 1 }
if (Get-Process ClipForge -ErrorAction SilentlyContinue) { Write-Host 'Close ClipForge first.' -ForegroundColor Red; exit 1 }

$dataDir = Join-Path $AppDir 'data'
$portableMarker = Join-Path $AppDir 'portable.txt'
$hadPortable = Test-Path $portableMarker
if (Test-Path $dataDir) {
    if (-not (Test-Path (Join-Path $dataDir '.e2e'))) { Write-Host "$dataDir exists and wasn't created by a test script; refusing to delete it." -ForegroundColor Red; exit 1 }
    Remove-Item $dataDir -Recurse -Force
}
if (Test-Path $WorkDir) { Remove-Item $WorkDir -Recurse -Force }
# The text files too: a skipped check would otherwise leave an old result that looks current.
if (Test-Path $OutDir) { Remove-Item (Join-Path $OutDir '*.png'), (Join-Path $OutDir '*.txt') -ErrorAction SilentlyContinue }
$library = Join-Path $WorkDir 'library'
New-Item -ItemType Directory -Force $dataDir, $library, $OutDir | Out-Null
Set-Content (Join-Path $dataDir '.e2e') 'created by scripts\ui-snapshots.ps1'
if (-not $hadPortable) { Set-Content $portableMarker 'portable' }
[IO.File]::WriteAllText((Join-Path $dataDir 'settings.json'), (@{ storage = @{ libraryRoot = $library }; general = @{ playSaveSound = $false } } | ConvertTo-Json))

# The seeded clips and the app both need ffmpeg. Without it the run "passes" with an empty library.
if (-not (Get-Command ffmpeg -ErrorAction SilentlyContinue)) {
    $bundled = Join-Path $PSScriptRoot '..\dist\ClipForge\tools'
    if (-not (Test-Path (Join-Path $bundled 'ffmpeg.exe'))) { Write-Host 'ffmpeg is not on PATH and there is no packaged copy in dist\ClipForge\tools.' -ForegroundColor Red; exit 1 }
    $env:PATH = (Resolve-Path $bundled).Path + ';' + $env:PATH
}

if (-not $EmptyLibrary) {
    # Realistic-looking library: a few games, a couple of dates, varied lengths.
    $seed = @(
        @{ Game = 'Apex Legends'; Date = '2026-12-09'; Time = '21-14-03'; Seconds = 30; Pattern = 'testsrc2' },
        @{ Game = 'Apex Legends'; Date = '2026-12-10'; Time = '19-02-41'; Seconds = 15; Pattern = 'smptehdbars' },
        @{ Game = 'Rocket League'; Date = '2026-12-10'; Time = '20-33-10'; Seconds = 60; Pattern = 'mandelbrot' },
        @{ Game = 'Desktop'; Date = '2026-12-10'; Time = '16-07-33'; Seconds = 10; Pattern = 'rgbtestsrc' }
    )
    foreach ($clip in $seed) {
        $dir = Join-Path $library "$($clip.Game)\$($clip.Date)"
        New-Item -ItemType Directory -Force $dir | Out-Null
        $file = Join-Path $dir "$($clip.Game) $($clip.Date) $($clip.Time).mp4"
        if ($clip.Game -eq 'Apex Legends' -and $clip.Seconds -eq 30) {
            # One clip as the split recording mode saves it: named tracks that look different, and an app that stayed silent.
            $game = '0.05*sin(2*PI*110*t)*abs(sin(t*0.7))'; $mic = '0.05*sin(2*PI*300*t)*gt(sin(t*1.9),0.3)'; $other = '0.03*sin(2*PI*660*t)*abs(sin(t*4))'
            ffmpeg -v error -y -f lavfi -i "$($clip.Pattern)=size=1280x720:rate=30" -f lavfi -i "aevalsrc='$game+$mic+$other'" `
                -f lavfi -i "aevalsrc='$game'" -f lavfi -i "aevalsrc='$mic'" -f lavfi -i "aevalsrc='$other'" -f lavfi -i 'anullsrc' `
                -map 0:v -map 1:a -map 2:a -map 3:a -map 4:a -map 5:a `
                -metadata:s:a:0 handler_name=Everything -metadata:s:a:1 handler_name=Game -metadata:s:a:2 handler_name=Microphone `
                -metadata:s:a:3 handler_name=Spotify -metadata:s:a:4 handler_name=Discord `
                -t $clip.Seconds -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac $file
            continue
        }
        # Four quiet audio tracks (mix, game, mic, app), shaped like a real saved clip.
        ffmpeg -v error -y -f lavfi -i "$($clip.Pattern)=size=1280x720:rate=30" -f lavfi -i "sine=frequency=440,volume=0.05" `
            -map 0:v -map 1:a -map 1:a -map 1:a -map 1:a `
            -t $clip.Seconds -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac -shortest $file
    }
    $shots = Join-Path $library 'Screenshots\Apex Legends'
    New-Item -ItemType Directory -Force $shots | Out-Null
    ffmpeg -v error -y -f lavfi -i 'testsrc2=size=1920x1080' -frames:v 1 (Join-Path $shots 'Apex Legends 2026-12-10 19-05-00.png')

    # Editor media outside the library (a logo, a GIF, music), like files a user adds from anywhere.
    $media = Join-Path $WorkDir 'media'
    New-Item -ItemType Directory -Force $media | Out-Null
    ffmpeg -v error -y -f lavfi -i 'color=c=0x00FF00:size=400x200,drawbox=x=40:y=40:w=320:h=120:color=0xE04A8A:t=fill' -frames:v 1 (Join-Path $media 'logo.png')
    ffmpeg -v error -y -f lavfi -i 'testsrc=size=160x120:rate=10' -t 2 (Join-Path $media 'spin.gif')
    ffmpeg -v error -y -f lavfi -i 'sine=frequency=220:duration=20,volume=0.3' -c:a libmp3lame (Join-Path $media 'music.mp3')
    $env:CLIPFORGE_SNAPSHOT_MEDIA = $media
}

$env:CLIPFORGE_SNAPSHOT_ONLY = $Only
Write-Host 'Rendering pages...'
$app = Start-Process $exe -ArgumentList '--ui-snapshots', "`"$OutDir`"" -PassThru
# The run records real test clips (setup test, profile switch), so a full one takes about ten minutes.
$finished = $app.WaitForExit(1200000)
if (-not $finished) { $app | Stop-Process -Force }
if (-not $hadPortable) { Remove-Item $portableMarker -ErrorAction SilentlyContinue }
Remove-Item $dataDir -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item $WorkDir -Recurse -Force -ErrorAction SilentlyContinue

$images = @(Get-ChildItem $OutDir -Filter *.png)
if (-not $finished -or $images.Count -eq 0) { Write-Host 'Snapshot run failed.' -ForegroundColor Red; exit 1 }
$images | ForEach-Object { Write-Host "  $($_.FullName)" }
exit 0
