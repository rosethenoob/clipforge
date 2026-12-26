#!/bin/bash
# Run by build-flyleaf-ffmpeg.ps1, inside MSYS2 (UCRT64). Builds dav1d and FFmpeg from the sources next to msys64.
#   $1: folder with the sources, in MSYS2's notation. The files end up in $1/out/bin.
set -euo pipefail
work=$1
jobs=$(( $(nproc) * 2 / 3 + 1 )) # leaves some processor for whoever uses the PC meanwhile
rm -rf "$work/deps" "$work/out" "$work/dav1d-build" "$work/ffmpeg-build"

echo '==> dav1d'
meson setup "$work/dav1d-build" "$work/dav1d" --prefix="$(cygpath -m "$work/deps")" --libdir=lib --buildtype=release \
  --default-library=static -Denable_tools=false -Denable_tests=false > "$work/dav1d.log"
ninja -C "$work/dav1d-build" -j "$jobs" install >> "$work/dav1d.log"

echo '==> FFmpeg'
mkdir -p "$work/ffmpeg-build"
cd "$work/ffmpeg-build"
export PKG_CONFIG_PATH="$(cygpath -m "$work/deps")/lib/pkgconfig"
# Only what playing local files takes. No autodetect, so nothing from the toolchain slips in unnoticed: every library in
# here needs its notice and its source. Network access is off, because clips are files.
# avdevice stays, empty: Flyleaf loads all seven libraries.
"$work/ffmpeg/configure" --prefix=/clipforge --arch=x86_64 --target-os=mingw64 --pkg-config-flags=--static \
  --enable-shared --disable-static --disable-programs --disable-doc --disable-debug --disable-autodetect --disable-network \
  --disable-encoders --disable-muxers --disable-devices --disable-filters --enable-filter=atempo,aformat,aresample,anull \
  --enable-w32threads --enable-d3d11va --enable-libdav1d \
  --extra-ldflags=-static-libgcc --extra-libs="-Wl,-Bstatic -lwinpthread -Wl,-Bdynamic" --extra-version=clipforge > "$work/ffmpeg.log"
make -j "$jobs" >> "$work/ffmpeg.log" 2>&1 || { tail -30 "$work/ffmpeg.log"; exit 1; }
make install DESTDIR="$work/out" >> "$work/ffmpeg.log" 2>&1
strip "$work"/out/clipforge/bin/*.dll

# A DLL of the toolchain would be missing on everyone else's PC.
if objdump -p "$work"/out/clipforge/bin/*.dll | grep -E 'DLL Name: (lib|zlib)'; then echo 'These DLLs should have been linked in.'; exit 1; fi
