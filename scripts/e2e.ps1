<#
.SYNOPSIS
    End-to-end test of the primary user journey against a BUILT ClipForge.

.DESCRIPTION
    Runs the real app (real engine, real GPU encoder, real monitor capture) in
    portable mode with a throwaway data folder and library, then:
      1. waits for "Instant replay is on" (read via UI Automation);
      2. double-taps the save hotkey  -> expects exactly ONE clip;
      3. presses it again later       -> expects a second clip;
      4. presses extend               -> expects a longer copy, original intact;
      5. presses screenshot           -> expects an image;
      6. checks every clip with ffprobe (duration, 4 audio tracks) and that a
         frame is not black, and that thumbnails + database rows exist;
      7. closes the window (graceful exit), checks the engine exited;
      8. relaunches and checks the library is still there.

    Uses synthetic key presses (keybd_event), so don't type during the run.
    Never touches %LOCALAPPDATA%\ClipForge or your Videos folder.

.PARAMETER AppDir
    Folder containing ClipForge.exe (a build output or dist\ClipForge).
#>
param(
    [string]$AppDir = (Join-Path $PSScriptRoot '..\src\ClipForge.App\bin\Debug\net10.0-windows'),
    [string]$WorkDir = (Join-Path $env:TEMP 'clipforge-e2e'),
    [int]$ClipSeconds = 10
)

$ErrorActionPreference = 'Stop'
$AppDir = (Resolve-Path $AppDir).Path
$exe = Join-Path $AppDir 'ClipForge.exe'
if (-not (Test-Path $exe)) { throw "ClipForge.exe not found in $AppDir" }
if (Get-Process ClipForge -ErrorAction SilentlyContinue) { throw 'Close ClipForge before running the end-to-end test.' }

$failures = [System.Collections.Generic.List[string]]::new()
function Check([bool]$ok, [string]$what) {
    if ($ok) { Write-Host "  PASS  $what" -ForegroundColor Green }
    else { Write-Host "  FAIL  $what" -ForegroundColor Red; $failures.Add($what) }
}

# --- isolated portable setup -------------------------------------------------
$library = Join-Path $WorkDir 'library'
$dataDir = Join-Path $AppDir 'data'
$portableMarker = Join-Path $AppDir 'portable.txt'
$hadPortable = Test-Path $portableMarker
if (Test-Path $dataDir) {
    # Only ever remove a data folder this script created (marker file inside).
    if (-not (Test-Path (Join-Path $dataDir '.e2e'))) { throw "$dataDir exists and wasn't created by this test; refusing to delete it." }
    Remove-Item $dataDir -Recurse -Force
}
if (Test-Path $WorkDir) { Remove-Item $WorkDir -Recurse -Force }
New-Item -ItemType Directory -Force $dataDir, $library | Out-Null
Set-Content (Join-Path $dataDir '.e2e') 'created by scripts\e2e.ps1'
if (-not $hadPortable) { Set-Content $portableMarker 'portable' }
$settings = @{
    replay  = @{ clipSeconds = $ClipSeconds; extensionWindowSeconds = 30; startReplayOnLaunch = $true }
    storage = @{ libraryRoot = $library }
    general = @{ minimizeToTray = $false }
} | ConvertTo-Json -Depth 4
[IO.File]::WriteAllText((Join-Path $dataDir 'settings.json'), $settings)

# --- helpers -------------------------------------------------------------------
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type -Namespace E2E -Name Keys -MemberDefinition '[DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);'
function Press([byte[]]$keys) {
    foreach ($k in $keys) { [E2E.Keys]::keybd_event($k, 0, 0, [UIntPtr]::Zero) }
    Start-Sleep -Milliseconds 50
    [array]::Reverse($keys)
    foreach ($k in $keys) { [E2E.Keys]::keybd_event($k, 0, 2, [UIntPtr]::Zero) }
}
$VK_ALT = 0x12; $VK_F10 = 0x79; $VK_F11 = 0x7A; $VK_F12 = 0x7B

function UiTexts {
    $p = Get-Process ClipForge -ErrorAction SilentlyContinue
    if (-not $p -or $p.MainWindowHandle -eq 0) { return @() }
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
    return $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond) | ForEach-Object { $_.Current.Name }
}
function WaitForText([string]$text, [int]$seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        try { if ((UiTexts) -contains $text) { return $true } } catch { }
        Start-Sleep -Milliseconds 500
    }
    return $false
}
function Clips { @(Get-ChildItem $library -Recurse -Filter *.mp4 -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike '*.partial.*' } | Sort-Object LastWriteTime) }
function Duration($path) { [double](ffprobe -v error -show_entries format=duration -of csv=p=0 $path) }
function AudioStreams($path) { @(ffprobe -v error -select_streams a -show_entries stream=index -of csv=p=0 $path).Count }
function Luma($path, $at) {
    # PS 5.1 turns native stderr into errors under 'Stop'; ffmpeg logs to stderr.
    $ErrorActionPreference = 'Continue'
    $out = ffmpeg -v info -ss $at -i $path -frames:v 1 -vf 'signalstats,metadata=print:key=lavfi.signalstats.YAVG' -f null - 2>&1 | Out-String
    if ($out -match 'YAVG=([\d.]+)') { [double]$Matches[1] } else { -1 }
}
function DbCount([string]$sql) {
    [int](python -I -c "import sqlite3,sys; print(sqlite3.connect(sys.argv[1]).execute(sys.argv[2]).fetchone()[0])" (Join-Path $dataDir 'library.db') $sql)
}

try {
    Write-Host "Launching $exe"
    $app = Start-Process $exe -PassThru
    Check (WaitForText 'Instant replay is on' 45) 'instant replay turns on after launch'

    $buffer = $ClipSeconds + 4
    Write-Host "Letting the replay buffer fill for $buffer s..."
    Start-Sleep -Seconds $buffer

    # 2. double-tap -> one clip
    $saveStart = Get-Date
    Press @($VK_ALT, $VK_F10); Start-Sleep -Milliseconds 300; Press @($VK_ALT, $VK_F10)
    $deadline = (Get-Date).AddSeconds(30)
    while ((Clips).Count -lt 1 -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
    $latency = ((Get-Date) - $saveStart).TotalSeconds
    Start-Sleep -Seconds 3
    Check ((Clips).Count -eq 1) "double-tap produced exactly one clip (got $((Clips).Count)); save latency ~$([math]::Round($latency,1)) s"

    # 3. second save without restarting
    Start-Sleep -Seconds 3
    Press @($VK_ALT, $VK_F10)
    $deadline = (Get-Date).AddSeconds(30)
    while ((Clips).Count -lt 2 -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
    Check ((Clips).Count -eq 2) 'second save produced a second clip'

    # 4. extend
    Start-Sleep -Seconds 2
    Press @($VK_ALT, $VK_F11)
    $deadline = (Get-Date).AddSeconds(30)
    while ((Clips).Count -lt 3 -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
    $extended = Clips | Where-Object Name -like '*extended*' | Select-Object -First 1
    Check ($null -ne $extended) 'extend produced an extended copy'

    # 5. screenshot
    Press @($VK_ALT, $VK_F12)
    Start-Sleep -Seconds 4
    $shots = @(Get-ChildItem (Join-Path $library 'Screenshots') -Recurse -Include *.png, *.jpg -ErrorAction SilentlyContinue)
    Check ($shots.Count -eq 1) 'screenshot saved'

    # 6. media checks
    foreach ($clip in Clips) {
        $d = Duration $clip.FullName
        $isExtended = $clip.Name -like '*extended*'
        $min = if ($isExtended) { $ClipSeconds + 5 } else { $ClipSeconds - 1.5 }
        $max = if ($isExtended) { 32 } else { $ClipSeconds + 1.5 }
        Check ($d -ge $min -and $d -le $max) "$($clip.Name): duration $d s within [$min, $max]"
        Check ((AudioStreams $clip.FullName) -eq 4) "$($clip.Name): 4 audio tracks"
        $y = Luma $clip.FullName ([math]::Floor($d / 2))
        Check ($y -gt 18) "$($clip.Name): picture is not black (mean luma $y)"
    }
    $original = (Clips | Where-Object { $_.Name -notlike '*extended*' } | Select-Object -Last 1)
    Check ((Test-Path $original.FullName)) 'original clip still exists after extend'
    Check (@(Get-ChildItem (Join-Path $dataDir 'thumbnails') -Filter *.jpg).Count -ge 3) 'thumbnails generated'
    Check ((DbCount "select count(*) from clips where status='Ready'") -eq 4) 'database has 4 ready rows (3 clips + 1 screenshot)'
    Check ((UiTexts) -contains 'Desktop') 'Home "Recent" shows saved items'

    # 7. graceful close
    $p = Get-Process ClipForge
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
    $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    $closed = $p.WaitForExit(30000)
    Start-Sleep -Seconds 2
    Check $closed 'app exits when the window is closed'
    Check (-not (Get-Process clipforge-engine -ErrorAction SilentlyContinue)) 'capture engine exited with the app'

    # 8. persistence
    $app = Start-Process $exe -PassThru
    Check (WaitForText 'Instant replay is on' 45) 'replay turns on again after relaunch'
    Check ((UiTexts) -contains 'Desktop') 'library persists across restarts'
    Check ((DbCount 'select count(*) from clips') -eq 4) 'database rows persisted'
}
finally {
    $p = Get-Process ClipForge -ErrorAction SilentlyContinue
    if ($p) {
        try {
            $window = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
            $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
            $null = $p.WaitForExit(30000)
        } catch { $p | Stop-Process -Force }
    }
    if (-not $hadPortable) { Remove-Item $portableMarker -ErrorAction SilentlyContinue }
}

Write-Host ''
if ($failures.Count -eq 0) {
    # Leave the app folder as it was (a dist folder must not ship test data).
    Remove-Item $dataDir -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host 'END-TO-END: ALL CHECKS PASSED' -ForegroundColor Green
    exit 0
}
Write-Host "END-TO-END: $($failures.Count) CHECK(S) FAILED" -ForegroundColor Red
$failures | ForEach-Object { Write-Host "  - $_" }
Write-Host "Logs: $(Join-Path $dataDir 'logs')"
exit 1
