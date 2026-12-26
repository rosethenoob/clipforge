# Licenses and third-party notices

## ClipForge

The packaged ClipForge (the UI and the engine, in the installer and the portable zip) is distributed under the **GNU General Public
License, version 3**. `LICENSE` has its text. The [compatibility note](#gpl-compatibility-note) says why it's version 3.

ClipForge's own source code is licensed under the **GNU General Public License, version 2 or, at your option, any later version**.
`LICENSE-GPL-2.0.txt` has the text of version 2. Versions up to 0.3.1 were released under the terms that came with them.

If you distribute ClipForge binaries, the GPL requires you to make the complete corresponding source code
available as well. That includes `ClippingApp\`, the build scripts and the exact OBS commit used (`d6101e1a8`,
OBS 33.0.1-60). The simplest way to comply is to ship the source archive with the binaries, or to include a
written offer. `scripts\package-source.ps1` makes that archive: share it together with the installer.

The app icon isn't covered by the GPL (see Artwork below).

## Bundled components

| Component | Version | License | Where | Notes |
|---|---|---|---|---|
| OBS Studio (libobs, libobs-d3d11, libobs-winrt, win-capture, win-wasapi, obs-ffmpeg, obs-x264, obs-nvenc, obs-filters, image-source, obs-ffmpeg-mux) | 33.0.1-60-gd6101e1a8 | GPL-2.0-or-later | `engine\` | https://github.com/obsproject/obs-studio. Unmodified source; built by `scripts\build-obs.ps1`. |
| Flyleaf (`FlyleafLib.dll`) | 3.12.11, commit `67849e5` | LGPL-3.0-or-later | app folder | https://github.com/SuRGeoNix/Flyleaf. Unmodified, from NuGet. Plays videos in the Library and Sessions. License in `licenses\Flyleaf-LICENSE-LGPL-3.0.txt`. |
| FFmpeg libraries for Flyleaf | commit `53b08558ea`, with the patches of Flyleaf's author | LGPL-2.1-or-later | `flyleaf\` | https://github.com/SuRGeoNix/FFmpeg. Built by `scripts\build-flyleaf-ffmpeg.ps1`, without GPL parts. You can replace the DLLs with your own build. License in `licenses\Flyleaf-FFmpeg-LICENSE-LGPL-2.1.txt`. |
| dav1d | 1.5.5 | BSD-2-Clause | inside `flyleaf\avcodec-63.dll` | https://code.videolan.org/videolan/dav1d. License in `licenses\dav1d-LICENSE-BSD-2-Clause.txt`. |
| MinGW-w64 runtime and winpthreads | 14.0.0 | Permissive, see the files | inside the DLLs in `flyleaf\` | Come with the compiler. Licenses in `licenses\MinGW-w64-runtime-LICENSE.txt` and `licenses\winpthreads-LICENSE-MIT.txt`. |
| Flyleaf.FFmpeg.ABI, Vortice, SharpGen | 9.0.0, 3.8.3 (Mathematics 2.1.1), 2.4.2-beta | MIT | app folder | Used by Flyleaf. Notices in `licenses\Flyleaf-dependencies-LICENSE-MIT.txt`. |
| Input Overlay presets | 5.1.3, commit `c095e21` | Distributed with the plugin. Authors are credited in the readme and text files next to the presets. | `plugins\input-overlay\presets` | https://github.com/univrsal/input-overlay. Copied unchanged by `scripts\sync-input-overlay.ps1`. |
| SDL3 (`SDL3.dll`) | 3.2.22 | zlib | `engine\bin\64bit` | https://github.com/libsdl-org/SDL. Reads controllers. License in `licenses\SDL3-LICENSE-zlib.txt`. |
| OBS dependencies package (FFmpeg libraries `av*.dll`/`sw*.dll`, x264, librist, SRT, libcurl, zlib, w32-pthreads) | 2026-10-23, as pinned by OBS's `CMakePresets.json` | FFmpeg: GPL-3.0-or-later (built with `--enable-gpl --enable-version3`); x264: GPL-2.0+; librist: BSD-2-Clause; SRT: MPL-2.0; libcurl: curl license (MIT-like); zlib: zlib license; w32-pthreads: LGPL | `engine\bin\64bit` | Downloaded by OBS's CMake from https://github.com/obsproject/obs-deps. Source and licenses are there. |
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

ClipForge's own source code is GPL-2.0-or-later. Some libraries it's combined with need version 3:

- The engine loads OBS's FFmpeg libraries, which are GPL-3.0-or-later.
- The UI uses Flyleaf (LGPL-3.0-or-later) and SQLitePCLRaw (Apache-2.0). The FSF considers both compatible with GPL-3.0, but not with
  GPL-2.0.

"Or later" allows that combination. The engine and the UI are separate programs that talk through a pipe.

Versions up to 0.3.1 also had drawing code from Input Overlay in the engine. It's GPL-2.0 only and doesn't fit with GPL-3.0
libraries. ClipForge now has its own drawing code. The layouts and pictures are data files that the engine reads.

The FFmpeg command-line tools run as separate programs (an "aggregate"), and their own license (GPL-3.0)
applies to them.

### Not included

ClipForge doesn't include or load OBS's browser source (CEF), obs-websocket, scripting (Lua and Python), VST,
NVIDIA Broadcast effects or any streaming-service integrations.

No proprietary codecs are bundled. Hardware encoders (NVENC, AMF, Quick Sync) are used through the GPU drivers
already installed on the user's PC.
