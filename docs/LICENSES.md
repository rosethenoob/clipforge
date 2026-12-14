# Licenses and third-party notices

## ClipForge

ClipForge links against libobs (OBS Studio), which is licensed under the GNU GPL v2 or later. The distributed
ClipForge application (UI and engine) is therefore licensed under the **GNU General Public License v2.0 or later**.
`LICENSE` is a verbatim copy of the GPL v2 text.

If you distribute ClipForge binaries, the GPL requires you to make the complete corresponding source code
available as well. That includes `ClippingApp\`, the build scripts and the exact OBS commit used (`d6101e1a8`,
OBS 33.0.1-60). The simplest way to comply is to ship the source archive with the binaries, or to include a
written offer. `scripts\package-source.ps1` makes that archive: share it together with the installer.

The app icon isn't covered by the GPL (see Artwork below).

## Bundled components

| Component | Version | License | Where | Notes |
|---|---|---|---|---|
| OBS Studio (libobs, libobs-d3d11, libobs-winrt, win-capture, win-wasapi, obs-ffmpeg, obs-x264, obs-nvenc, obs-filters, image-source, obs-ffmpeg-mux) | 33.0.1-60-gd6101e1a8 | GPL-2.0-or-later | `engine\` | https://github.com/obsproject/obs-studio. Unmodified source; built by `scripts\build-obs.ps1`. |
| Input Overlay (drawing code, changed for ClipForge) | 5.1.3, commit `c095e21` | **GPL-2.0 only** | built into `engine\bin\64bit\clipforge-engine.exe` | https://github.com/univrsal/input-overlay. Ported files are in `engine\src\plugins\input_overlay` and keep their notices. |
| Input Overlay presets | as above | Distributed with the plugin. Authors are credited in the readme and text files next to the presets. | `plugins\input-overlay\presets` | Copied unchanged by `scripts\sync-input-overlay.ps1`. |
| SDL3 (`SDL3.dll`) | 3.2.22 | zlib | `engine\bin\64bit` | https://github.com/libsdl-org/SDL. Reads controllers. License in `licenses\SDL3-LICENSE-zlib.txt`. |
| OBS dependencies package (FFmpeg libraries `av*.dll`/`sw*.dll`, x264, librist, SRT, libcurl, zlib, w32-pthreads) | as pinned by OBS's `buildspec.json` | FFmpeg: LGPL-2.1+/GPL depending on build configuration; x264: GPL-2.0+; librist: BSD-2-Clause; SRT: MPL-2.0; libcurl: curl license (MIT-like); zlib: zlib license; w32-pthreads: LGPL | `engine\bin\64bit` | Downloaded by OBS's CMake from https://github.com/obsproject/obs-deps. Source and licenses are there. |
| FFmpeg command-line tools (`ffmpeg.exe`, `ffprobe.exe`) | 7.0.1 "full" static build by gyan.dev | GPL-3.0 | `tools\` | Source: https://github.com/FFmpeg/FFmpeg/commit/af25a4bfd2. Build info in `licenses\FFmpeg-build-README.txt`. Run as separate processes, not linked. |
| whisper.cpp (`whisper-cli.exe`, includes ggml) | v1.9.6 | MIT | `tools\whisper\` | https://github.com/ggml-org/whisper.cpp. Built from the tag by `scripts\build-whisper.ps1`; license in `licenses\whisper.cpp-LICENSE-MIT.txt`. Optional transcription. |
| Whisper models (ggml conversions) | as listed in `WhisperModels.cs` | MIT (OpenAI Whisper) | Not bundled; the user downloads or adds them | https://huggingface.co/ggerganov/whisper.cpp, converted from https://github.com/openai/whisper. |
| Microsoft Visual C++ runtime (`msvcp140.dll`, `vcruntime140.dll`, `vcruntime140_1.dll`, `vcomp140.dll`) | 14.44 | Microsoft Visual Studio license, redistributable files | `engine\bin\64bit`, `tools\whisper` | Unmodified, copied from Visual Studio 2022 by `scripts\package.ps1`. |
| .NET runtime | 10.0 | MIT | app folder | https://github.com/dotnet/runtime |
| Microsoft.Data.Sqlite | 10.0.1 | MIT | app folder | |
| SQLitePCLRaw (bundle_e_sqlite3, lib.e_sqlite3) | 2.1.14 | Apache-2.0 | app folder | |
| SQLite | (bundled by SQLitePCLRaw) | Public domain | app folder | |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | app folder | |

### Artwork

The app icon (`assets\clipforge.png` and `clipforge.ico`) is from Flaticon and free to use with attribution:
[Stop button icons created by sonnycandra - Flaticon](https://www.flaticon.com/free-icons/stop-button). The Credits page in
the app says so too. Keep both if you share ClipForge.

### Installer

The installer is made with Inno Setup 6.7.3 (https://jrsoftware.org, Inno Setup License). Its own code is inside the
setup and uninstall programs.

### GPL compatibility note

The engine contains code from Input Overlay, which is GPL-2.0 only. `clipforge-engine.exe` therefore has to be
distributed under GPL-2.0, and can't be moved to GPL-3.0 while that code is in it. The UI is a separate program that
talks to the engine through a pipe, and stays GPL-2.0-or-later. Input Overlay's own keyboard library (libuiohook) is
listed by the plugin as GPL-3.0, so ClipForge doesn't use it.

The FFmpeg command-line tools run as separate programs (an "aggregate"), and their own license (GPL-3.0)
applies to them.

### Not included

ClipForge doesn't include or load OBS's browser source (CEF), obs-websocket, scripting (Lua and Python), VST,
NVIDIA Broadcast effects or any streaming-service integrations.

No proprietary codecs are bundled. Hardware encoders (NVENC, AMF, Quick Sync) are used through the GPU drivers
already installed on the user's PC.
