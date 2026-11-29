#!/usr/bin/env bash
# Builds a minimal FFmpeg for Linux x64 (the AppImage, so the Steam Deck too) with only what Vexel uses: the H.264
# and HEVC decoders (HEVC: HDR streams from a gaming PC or a PS5), with VA-API hardware decoding (AMD and Intel graphics, including the Deck's). Software decoding is
# always there as well, for machines without VA-API.
#
# LGPL (no --enable-gpl / nonfree), shared libraries: libavcodec.so.NN and libavutil.so.NN. They find each other
# in their own folder ($ORIGIN), so the AppImage needs no LD_LIBRARY_PATH. Besides glibc they need only libva
# (libva.so.2, libva-drm.so.2), which publish-linux.sh also ships as a spare for systems without it.
# Needs: build-essential nasm pkg-config libva-dev patchelf (Debian/Ubuntu). publish-linux.sh --deps installs them.
# Output: .cache/linux/ffmpeg-min/lib/*.so.* (publish-linux.sh builds it when missing).
set -euo pipefail
cd "$(dirname "$0")/.."

VERSION="${FFMPEG_VERSION:-9.0}"
SRC=".cache/ffmpeg-src"
OUT="$PWD/.cache/linux/ffmpeg-min"
BUILD=".cache/linux/ffmpeg-build"
mkdir -p "$SRC"
[ -s "$SRC/ffmpeg-$VERSION.tar.xz" ] || curl -fL --retry 3 -o "$SRC/ffmpeg-$VERSION.tar.xz" "https://ffmpeg.org/releases/ffmpeg-$VERSION.tar.xz"
# Unpacked in its own folder, so the Windows build's source tree (same tarball) is left alone.
rm -rf "$BUILD" && mkdir -p "$BUILD" && tar -xf "$SRC/ffmpeg-$VERSION.tar.xz" -C "$BUILD"
cd "$BUILD/ffmpeg-$VERSION"

# --disable-autodetect: nothing is linked just because it happens to be installed on the build machine (X11,
# zlib, iconv ...): only VA-API, asked for by name, through the DRM render node (no X11 needed, so it works under
# Game Mode's gamescope as well as on the desktop).
./configure \
  --prefix="$OUT" --arch=x86_64 \
  --enable-shared --disable-static --disable-debug --disable-doc --disable-programs \
  --disable-avdevice --disable-avformat --disable-avfilter --disable-swscale --disable-swresample --disable-network \
  --disable-everything --disable-autodetect --enable-pthreads \
  --enable-decoder=h264,hevc --enable-parser=h264,hevc \
  --enable-vaapi --enable-hwaccel=h264_vaapi,hevc_vaapi \
  > configure.log 2>&1 || { tail -30 configure.log; tail -30 ffbuild/config.log 2>/dev/null; exit 1; }
grep -q '^#define CONFIG_H264_VAAPI_HWACCEL 1' config_components.h 2>/dev/null || grep -q 'CONFIG_H264_VAAPI_HWACCEL 1' config.h \
  || { echo "configure didn't enable VA-API (is libva-dev installed?)"; exit 1; }

make -j"$(getconf _NPROCESSORS_ONLN 2>/dev/null || echo 8)" > make.log 2>&1 || { tail -40 make.log; exit 1; }
rm -rf "$OUT" && make install > install.log 2>&1
cd - >/dev/null && rm -rf "$BUILD" # the build tree isn't needed again (and keeps CI's cache small)
strip --strip-unneeded "$OUT"/lib/lib*.so.*.*.*
for f in "$OUT"/lib/lib*.so.*.*.*; do patchelf --set-rpath '$ORIGIN' "$f"; done

echo "Built minimal FFmpeg $VERSION for Linux:"
ls -l "$OUT"/lib/lib*.so.*.*.* | awk '{printf "  %6.1f MB  %s\n", $5/1048576, $NF}'
# Every library must load on any desktop Linux: only glibc and libva as dependencies.
for f in "$OUT"/lib/lib*.so.*.*.*; do
  bad=$(objdump -p "$f" | awk '/NEEDED/ {print $2}' | grep -v -E '^(libc|libm|libpthread|libdl|libva|libva-drm|libavutil)\.so' || true)
  [ -z "$bad" ] || { echo "$(basename "$f") needs more than glibc and libva: $bad"; exit 1; }
  echo "  $(basename "$f") needs: $(objdump -p "$f" | awk '/NEEDED/ {printf "%s ", $2}')"
done
