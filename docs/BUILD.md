# Building ClipForge

## Requirements

| Tool | Version used | Notes |
|---|---|---|
| Windows | 10 2004+ / 11 | x64 only |
| Visual Studio 2022 | 17.x, MSVC v143, Windows SDK 10.0.26100 | "Desktop development with C++". Adding the **ATL** component also enables Intel QSV and `win-dshow`. |
| CMake | 4.x (`winget install Kitware.CMake`) | |
| Git | any | used to clone the local OBS copy |
| .NET SDK | 10.0.404 (pinned by `global.json`) | |
| ffmpeg + ffprobe | 7.x (`winget install Gyan.FFmpeg`) | bundled into the package; used by tests |
| Inno Setup | 6.6 or newer (`winget install JRSoftware.InnoSetup`) | only for the installer. Free for non-commercial use; its author asks companies to buy a license. |
| Python 3 | 3.10+ | only for the engine smoke test and e2e DB checks |

## Steps

```powershell
cd "C:\OBS Studio Clipping Project\ClippingApp"

# 1. OBS runtime: one time, about 20 min. Downloads obs-deps into third_party\obs-build (network, once).
powershell -File scripts\build-obs.ps1

# 2. Input Overlay presets and SDL3, from Plugins\Input Overlay. Needed once, and after updating the plugin.
powershell -File scripts\sync-input-overlay.ps1

# 2a. Capture engine. Copies clipforge-engine.exe into third_party\obs-dist\bin\64bit.
powershell -File scripts\build-engine.ps1

# 2b. Optional transcription engine (whisper-cli.exe). Clones whisper.cpp v1.9.6 once (network), CPU build.
powershell -File scripts\build-whisper.ps1

# 3. App + tests
dotnet build ClipForge.sln
dotnet test tests\ClipForge.Tests

# 4. The app folder, dist\ClipForge\, and the portable version, dist\ClipForge-<version>-portable.zip
powershell -File scripts\package.ps1 -Zip

# 4a. Installer: dist\ClipForge-Setup-<version>.exe, from dist\ClipForge
powershell -File scripts\build-installer.ps1

# 4b. Only the portable zip again, from dist\ClipForge
powershell -File scripts\package-portable.ps1

# 4c. Source code to share next to it: dist\ClipForge-<version>-source.zip
powershell -File scripts\package-source.ps1

# 5. End-to-end check against the package (uses your monitor; don't type while it runs)
powershell -File scripts\e2e.ps1 -AppDir dist\ClipForge
```

During development you can run `src\ClipForge.App\bin\Debug\net10.0-windows\ClipForge.exe` directly. It finds
the engine in `third_party\obs-dist` by walking up from its folder.

## The installer

`installer\ClipForge.iss` installs for the current Windows account, into `%LOCALAPPDATA%\Programs\ClipForge`.

- `build-installer.ps1 -Trial` builds one with its own name and id. Use it to try changes without touching a real install.
- For a new version, change `Version` in `Directory.Build.props`, then run steps 4, 4a and 4c. Never change `AppId` in the script:
  it's how Setup finds the version to update.
- Before the files are deleted, the uninstaller runs `ClipForge.exe --uninstall`, which undoes Start with Windows and
  administrator mode (`AdministratorSetup.cs`).
- `package.ps1` puts the Visual C++ runtime in the package, because a fresh Windows doesn't have it.
- To change the icon, replace `assets\clipforge.png` and run `scripts\make-icon.ps1`.

## What `build-obs.ps1` does

1. Clones `OBS Studio\obs-studio` into `third_party\obs-src`, so the upstream tree is never touched, then checks
   out the submodules that OBS's CMake requires (obs-browser, obs-websocket, libdshowcapture).
2. Configures OBS with the frontend, browser, scripting, websocket, WebRTC, VLC, AJA, DeckLink, VST and virtualcam
   turned off, and with the service and compatibility update checks turned off.
3. Builds only `libobs`, `libobs-d3d11`, `libobs-winrt`, `obs-ffmpeg-mux`, the AMF/NVENC probe exes, and the
   modules ClipForge loads.
4. Stages `bin\64bit`, `data`, `core\<module>` and the obs-deps DLLs into `third_party\obs-dist`.

## Known machine quirks

- **LNK1104 `ucrtd.lib`**: the 64-bit registry value `KitsRoot10` on some machines points to a folder without the
  UCRT libraries. The scripts set `UCRTContentRoot=C:\Program Files (x86)\Windows Kits\10\` for the build.
  Don't edit the registry for this.
- **Windows PowerShell 5.1** treats native-tool stderr as errors under `-ErrorAction Stop`. The scripts use
  `Continue` and check `$LASTEXITCODE` instead.
- Without ATL, `obs-qsv11` is skipped, and the app uses AMF, NVENC or x264, whichever is available.
