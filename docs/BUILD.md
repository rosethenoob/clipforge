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

# 2c. FFmpeg libraries for the Library and Sessions player (network, about 7 min, once, and after changing the FlyleafLib version).
#     Uses a portable compiler in C:\clipforge-ffmpeg-build (about 1.6 GB). You can delete that folder afterwards.
powershell -File scripts\build-flyleaf-ffmpeg.ps1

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

# 4d. For updates: the signed dist\ClipForge-update.json and dist\ClipForge-<version>-files.json. Last, because they describe the portable zip.
powershell -File scripts\make-update-file.ps1

# 5. End-to-end check against the package (uses your monitor; don't type while it runs)
powershell -File scripts\e2e.ps1 -AppDir dist\ClipForge
```

During development you can run `src\ClipForge.App\bin\Debug\net10.0-windows\ClipForge.exe` directly. It finds
the engine in `third_party\obs-dist` by walking up from its folder.

## The installer

`installer\ClipForge.iss` installs for the current Windows account, into `%LOCALAPPDATA%\Programs\ClipForge`.

- `build-installer.ps1 -Trial` builds one with its own name and id. Use it to try changes without touching a real install.
- Never change `AppId` in the script: it's how Setup finds the version to update.
- Before the files are deleted, the uninstaller runs `ClipForge.exe --uninstall`, which undoes Start with Windows and
  administrator mode (`AdministratorSetup.cs`).
- `package.ps1` puts the Visual C++ runtime in the package, because a fresh Windows doesn't have it.
- To change the icon, replace `assets\clipforge.png` and run `scripts\make-icon.ps1`.

## Releasing a new version

1. Change `Version` in `Directory.Build.props`. It needs three numbers. Write what changed at the top of `CHANGELOG.md`. It's the
   **What's new** page in the app and the text of the release, so write it for the people who use ClipForge.
2. Run steps 4, 4a, 4c and 4d, in that order.
3. Commit and push, then `gh release create v<version>` with the installer, the portable zip, the source zip and both
   `.json` files, and `--notes-file dist\release-notes.md`. The tag has to be `v` and the version. Don't make it a
   draft or a prerelease, because ClipForge doesn't see those. Upload everything in that one command: until the update files
   are there, ClipForge thinks there's no update.

ClipForge finds the new version within a day.

Updates only download files that differ, so don't change what doesn't need to: a new FFmpeg or OBS build makes the update a lot
bigger. Never replace the portable zip of a release that's out. The update files say where in it each file is.

### The signing key

ClipForge only installs what `ClipForge-update.json` describes, and only if it's signed with the private key that belongs to
`assets\update-key.pem`. The private key is `%USERPROFILE%\.clipforge\update-key.private.pem`, made once with
`make-update-file.ps1 -NewKey`.

> **Back it up** somewhere that isn't this PC. If it's lost, nobody who has ClipForge gets another update except by downloading it
> by hand. If somebody else gets it, they can sign updates too. Never put it in the repository, a package or a chat.

If you build your own version of ClipForge from this source, make your own key and change `UpdateFeed` in
`ClipForge.App.csproj` to your own releases page.

### Trying out updates

Build two versions that look for updates on your PC, with a key of their own:
`package.ps1 -BuildOptions '-p:UpdateFeed=http://localhost:8123/releases','-p:UpdateKey=<public key file>'`. Sign the newer one with
`scripts\update-file.cs`, and serve a folder laid out like GitHub: `releases\latest\download\ClipForge-update.json` and
`releases\download\v<version>\<files>`. The server has to support range requests, or ClipForge downloads the whole
zip. A trial install keeps its settings apart if you put a `portable.txt` in its folder.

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
