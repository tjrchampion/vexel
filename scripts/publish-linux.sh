#!/usr/bin/env bash
# Builds Vexel for Linux x64 (desktop Linux and the Steam Deck): dist/Vexel-x86_64.AppImage, one file that runs
# without installing anything and that the self-updater replaces in place (latest-linux.json).
#
#   scripts/publish-linux.sh            on Debian/Ubuntu with the .NET 10 SDK and the packages --deps lists
#   scripts/publish-linux.sh --deps     installs those first (as root: a fresh container or CI), then builds
#
# Build on the oldest Linux it should run on: what it builds needs at least the build machine's glibc. The release
# workflow runs it in an Ubuntu 22.04 container (glibc 2.35; SteamOS 3.5+ and every current distribution are newer):
#   docker run --rm -v "$PWD":/w -w /w ubuntu:22.04 scripts/publish-linux.sh --deps
#
# Inside: the self-contained app (.NET runtime included), SDL2 (built here: video window, controllers, sound),
# a minimal LGPL FFmpeg with VA-API (scripts/build-ffmpeg-linux.sh) and libopus, all next to the executable, where
# Vexel looks first. A spare libva sits in usr/bin/fallback for systems without one (see NativeLibs).
set -euo pipefail
cd "$(dirname "$0")/.."

if [ "${1:-}" = "--deps" ]; then
  export DEBIAN_FRONTEND=noninteractive
  apt-get update -qq
  apt-get install -y -qq --no-install-recommends \
    ca-certificates curl git file xz-utils unzip build-essential cmake nasm pkg-config patchelf squashfs-tools python3 python3-pip \
    libva-dev libopus0 libicu-dev \
    libx11-dev libxext-dev libxrandr-dev libxcursor-dev libxfixes-dev libxi-dev libxss-dev libxkbcommon-dev \
    libwayland-dev wayland-protocols libdecor-0-dev libegl1-mesa-dev libgl1-mesa-dev libgles2-mesa-dev libdrm-dev libgbm-dev \
    libpulse-dev libasound2-dev libpipewire-0.3-dev libudev-dev libdbus-1-dev >/dev/null
  if ! command -v dotnet >/dev/null; then
    curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
    bash /tmp/dotnet-install.sh --channel 10.0 --install-dir /usr/share/dotnet >/dev/null
    ln -sf /usr/share/dotnet/dotnet /usr/local/bin/dotnet
  fi
  export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
fi

VERSION="${XS_VERSION:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/XStream.App/XStream.App.csproj | head -1)}"
CACHE=.cache/linux
APPDIR=dist/linux/Vexel.AppDir
BIN="$APPDIR/usr/bin"
mkdir -p "$CACHE"

# ---- Native libraries -------------------------------------------------------------------------------------------
# FFmpeg: H.264 only, VA-API for the Deck's GPU. Rebuilt when missing (CI caches .cache/linux).
ls "$CACHE"/ffmpeg-min/lib/libavcodec.so.* >/dev/null 2>&1 || scripts/build-ffmpeg-linux.sh

# vexel-ps, the PlayStation helper (a separate AGPL-3.0 program based on chiaki-ng, helpers/vexel-ps): static, glibc only.
# Set XS_SKIP_PS_HELPER=1 to leave it out (Vexel then says the PlayStation helper isn't installed).
if [ -z "${XS_SKIP_PS_HELPER:-}" ] && [ ! -x .cache/ps-helper/linux-x64/vexel-ps ]; then scripts/build-ps-helper.sh linux; fi

# SDL2 from source: the same release as Windows and the Mac. X11, Wayland, PulseAudio, PipeWire and ALSA are all
# built in but loaded only when used, so the library itself needs nothing but glibc.
SDL_VERSION=2.32.10
SDL_OUT="$CACHE/SDL2-$SDL_VERSION"
if [ ! -f "$SDL_OUT/libSDL2-2.0.so.0" ]; then
  echo "Building SDL2 $SDL_VERSION..."
  SDL_SRC="$CACHE/sdl-src"; rm -rf "$SDL_SRC" && mkdir -p "$SDL_SRC"
  curl -fsSL --retry 3 "https://github.com/libsdl-org/SDL/releases/download/release-$SDL_VERSION/SDL2-$SDL_VERSION.tar.gz" | tar -xz -C "$SDL_SRC"
  cmake -S "$SDL_SRC/SDL2-$SDL_VERSION" -B "$SDL_SRC/build" -DCMAKE_BUILD_TYPE=Release \
    -DSDL_SHARED=ON -DSDL_STATIC=OFF -DSDL_TEST=OFF -DSDL_RPATH=OFF > "$SDL_SRC/cmake.log" 2>&1 \
    || { tail -30 "$SDL_SRC/cmake.log"; exit 1; }
  cmake --build "$SDL_SRC/build" -j"$(getconf _NPROCESSORS_ONLN 2>/dev/null || echo 8)" > "$SDL_SRC/build.log" 2>&1 \
    || { tail -40 "$SDL_SRC/build.log"; exit 1; }
  mkdir -p "$SDL_OUT"
  cp -L "$SDL_SRC/build/libSDL2-2.0.so.0" "$SDL_OUT/"
  strip --strip-unneeded "$SDL_OUT/libSDL2-2.0.so.0"
  rm -rf "$SDL_SRC"
fi

# The system's own libopus and libva (small, stable, BSD / MIT) from the build machine.
syslib() { # soname -> path
  local p; p=$(ldconfig -p | awk -v n="$1" '$1 == n && /x86-64/ {print $NF; exit}')
  [ -n "$p" ] || { echo "Missing $1 on the build machine (see --deps)" >&2; exit 1; }
  echo "$p"
}

# ---- The app --------------------------------------------------------------------------------------------------
echo "Publishing Vexel $VERSION (self-contained linux-x64)..."
rm -rf dist/linux && mkdir -p "$BIN" "$BIN/fallback"
dotnet publish src/XStream.App/XStream.App.csproj -c Release -r linux-x64 --self-contained true \
  -p:DebugType=none -p:AllowedReferenceRelatedFileExtensions=none -p:XsTrim=true -p:Version="$VERSION" \
  -o "$BIN" | grep -E "error|->" || true
[ -f "$BIN/XStream" ] || { echo "Publish failed: no XStream executable"; exit 1; }

cp -L "$SDL_OUT/libSDL2-2.0.so.0" "$BIN/"
# The name .NET looks for next to the app first, so this SDL2 is used rather than the system's (a known version,
# with the Steam Deck's controller support, and not the older one Steam puts on LD_LIBRARY_PATH).
ln -sf libSDL2-2.0.so.0 "$BIN/libSDL2.so"
for f in "$CACHE"/ffmpeg-min/lib/lib{avcodec,avutil}.so.*; do
  # Only the soname files (libavcodec.so.62): the names the libraries ask each other for.
  if [[ "$(basename "$f")" =~ ^lib[a-z]+\.so\.[0-9]+$ ]]; then cp -L "$f" "$BIN/"; fi
done
cp -L "$(syslib libopus.so.0)" "$BIN/"
if [ -x .cache/ps-helper/linux-x64/vexel-ps ]; then cp .cache/ps-helper/linux-x64/vexel-ps "$BIN/vexel-ps" && chmod 755 "$BIN/vexel-ps"; fi
cp -L "$(syslib libva.so.2)" "$(syslib libva-drm.so.2)" "$BIN/fallback/"
chmod 755 "$BIN"/*.so* "$BIN"/fallback/*.so*

# Each library must only need what every desktop Linux has (glibc, and libva for FFmpeg).
for lib in "$BIN"/libSDL2-2.0.so.0 "$BIN"/libav*.so.* "$BIN"/libopus.so.0; do
  bad=$(objdump -p "$lib" | awk '/NEEDED/ {print $2}' | grep -v -E '^(libc|libm|libpthread|libdl|librt|libva|libva-drm|libavutil)\.so' || true)
  [ -z "$bad" ] || { echo "$lib depends on more than the system's basics: $bad"; exit 1; }
done

# ---- AppDir ---------------------------------------------------------------------------------------------------
cat > "$APPDIR/AppRun" <<'APPRUN'
#!/bin/sh
# Starts Vexel from inside the AppImage.
HERE="$(dirname "$(readlink -f "$0")")"
# Started from Steam (a non-Steam game): Steam's own runtime libraries are on LD_LIBRARY_PATH, and they're older
# than the system's. Vexel brings what it needs, so leave them out (the Steam overlay, LD_PRELOAD, still works).
if [ -n "${LD_LIBRARY_PATH:-}" ]; then
  LD_LIBRARY_PATH=$(printf '%s' "$LD_LIBRARY_PATH" | tr ':' '\n' | grep -v -e 'steam-runtime' -e 'ubuntu12_' | paste -sd: -)
  [ -n "$LD_LIBRARY_PATH" ] && export LD_LIBRARY_PATH || unset LD_LIBRARY_PATH
fi
# .NET uses the system's ICU for languages and dates. Without it, run with neutral formatting rather than not at all.
if ! ls /usr/lib/libicuuc.so.* /usr/lib64/libicuuc.so.* /usr/lib/*/libicuuc.so.* >/dev/null 2>&1; then
  export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
fi
exec "$HERE/usr/bin/XStream" "$@"
APPRUN
chmod 755 "$APPDIR/AppRun"

cat > "$APPDIR/vexel.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=Vexel
GenericName=Game launcher
Comment=Your installed games, consoles, cloud games and gaming PC in one launcher
Exec=XStream %U
StartupWMClass=Vexel
Icon=vexel
Terminal=false
Categories=Game;
Keywords=Xbox;Remote Play;Streaming;Cloud Gaming;PlayStation;PC;Moonlight;Sunshine;
X-AppImage-Version=$VERSION
DESKTOP
cp src/XStream.App/Assets/xstream.png "$APPDIR/vexel.png"
mkdir -p "$APPDIR/usr/share/icons/hicolor/256x256/apps" "$APPDIR/usr/share/applications"
cp src/XStream.App/Assets/xstream.png "$APPDIR/usr/share/icons/hicolor/256x256/apps/vexel.png"
cp "$APPDIR/vexel.desktop" "$APPDIR/usr/share/applications/vexel.desktop"
ln -sf vexel.png "$APPDIR/.DirIcon"

# ---- AppImage -------------------------------------------------------------------------------------------------
# An AppImage is the AppImage runtime (a small static program: it mounts or unpacks the rest and runs AppRun,
# and needs no libfuse2 on the user's machine) followed by the AppDir as a SquashFS image. Built directly with
# mksquashfs rather than appimagetool, which doesn't run under emulation (Docker on an Apple Silicon Mac).
RUNTIME="$CACHE/runtime-x86_64"
[ -s "$RUNTIME" ] || { curl -fsSL --retry 3 -o "$RUNTIME.part" "https://github.com/AppImage/type2-runtime/releases/download/continuous/runtime-x86_64" && mv "$RUNTIME.part" "$RUNTIME"; }
echo "AppImage runtime: $(sha256sum "$RUNTIME" | cut -c1-16)…"
mkdir -p dist
rm -f dist/Vexel-x86_64.AppImage "$CACHE/Vexel.squashfs"
mksquashfs "$APPDIR" "$CACHE/Vexel.squashfs" -root-owned -noappend -comp zstd -Xcompression-level 19 -b 1M -quiet >/dev/null
cat "$RUNTIME" "$CACHE/Vexel.squashfs" > dist/Vexel-x86_64.AppImage
rm -f "$CACHE/Vexel.squashfs"
chmod 755 dist/Vexel-x86_64.AppImage
echo "Built dist/Vexel-x86_64.AppImage ($(du -h dist/Vexel-x86_64.AppImage | cut -f1))"
