#!/usr/bin/env bash
# Builds vexel-ps, the PlayStation Remote Play helper (helpers/vexel-ps: a separate AGPL-3.0 program based on
# chiaki-ng; Vexel itself stays MIT and only talks to it over a pipe, see docs/PS-HELPER-PROTOCOL.md).
#
#   scripts/build-ps-helper.sh [mac|linux|win|all]     default: this machine's own platform
#
#   mac    macOS arm64 (on a Mac): Homebrew openssl@3, linked statically (brew install openssl@3)
#   linux  Linux x64 (on Linux): OpenSSL built from source, static
#   win    Windows x64 (cross-compiled with MinGW-w64 from macOS or Linux): OpenSSL built from source, static
#
# Fetches, all into .cache (nothing is installed on the system):
#   chiaki-ng at the commit pinned in helpers/vexel-ps/CHIAKI_COMMIT, with the submodules it needs (nanopb,
#   jerasure, gf-complete): .cache/chiaki-ng
#   protoc (a release binary from github.com/protocolbuffers/protobuf) and Python's protobuf package (for nanopb's
#   code generator): .cache/ps-helper-tools
#   OpenSSL source (github.com/openssl/openssl releases) when it's built here: .cache/ps-helper-src
# Output: .cache/ps-helper/<rid>/vexel-ps[.exe] (osx-arm64, linux-x64, win-x64). The publish scripts copy it next
# to Vexel; without it, Vexel says the PlayStation helper isn't installed. Each binary needs only the OS itself.
set -euo pipefail
cd "$(dirname "$0")/.."
ROOT="$PWD"

CHIAKI_REPO="https://github.com/streetpea/chiaki-ng.git"
CHIAKI_COMMIT="$(tr -d '[:space:]' < helpers/vexel-ps/CHIAKI_COMMIT)"
PROTOC_VERSION=28.3          # protoc 28.x pairs with Python protobuf 5.28.x
PY_PROTOBUF_VERSION=5.28.3
OPENSSL_VERSION=3.0.15       # LTS
HELPER_VERSION="${VEXEL_PS_VERSION:-0.2.0}"

CHIAKI="$ROOT/.cache/chiaki-ng"
TOOLS="$ROOT/.cache/ps-helper-tools"
SRC="$ROOT/.cache/ps-helper-src"
OUT="$ROOT/.cache/ps-helper"
JOBS="$(getconf _NPROCESSORS_ONLN 2>/dev/null || echo 8)"
mkdir -p "$TOOLS" "$SRC" "$OUT"

# ---- chiaki-ng at the pinned commit ------------------------------------------------------------------------
fetch_chiaki() {
  if [ ! -d "$CHIAKI/.git" ]; then
    echo "Fetching chiaki-ng..."
    git clone --quiet --filter=blob:none "$CHIAKI_REPO" "$CHIAKI"
  fi
  if [ "$(git -C "$CHIAKI" rev-parse HEAD)" != "$CHIAKI_COMMIT" ]; then
    git -C "$CHIAKI" fetch --quiet origin "$CHIAKI_COMMIT" 2>/dev/null || git -C "$CHIAKI" fetch --quiet origin
    git -C "$CHIAKI" checkout --quiet "$CHIAKI_COMMIT"
  fi
  git -C "$CHIAKI" submodule update --init --quiet third-party/nanopb third-party/jerasure third-party/gf-complete
  echo "chiaki-ng $(git -C "$CHIAKI" rev-parse --short HEAD) ($(git -C "$CHIAKI" describe --tags 2>/dev/null || echo untagged))"
}

# ---- protoc and Python protobuf (nanopb's generator) -------------------------------------------------------
PROTOC=""
PYTHON_WRAPPER="$TOOLS/python"
fetch_tools() {
  local plat
  case "$(uname -s)-$(uname -m)" in
    Darwin-*) plat=osx-universal_binary ;;
    Linux-x86_64) plat=linux-x86_64 ;;
    Linux-aarch64) plat=linux-aarch_64 ;;
    *) echo "No protoc download for $(uname -s)-$(uname -m)" >&2; exit 1 ;;
  esac
  local dir="$TOOLS/protoc-$PROTOC_VERSION-$plat"
  if [ ! -x "$dir/bin/protoc" ]; then
    echo "Fetching protoc $PROTOC_VERSION..."
    rm -rf "$dir" && mkdir -p "$dir"
    curl -fsSL --retry 3 -o "$dir.zip" "https://github.com/protocolbuffers/protobuf/releases/download/v$PROTOC_VERSION/protoc-$PROTOC_VERSION-$plat.zip"
    unzip -q -o "$dir.zip" -d "$dir" && rm -f "$dir.zip"
  fi
  PROTOC="$dir/bin/protoc"

  # A Python 3 with google.protobuf at the pinned version: as it is, or with the package added to .cache. An older
  # system copy (Ubuntu's python3-protobuf) doesn't do: nanopb's generated code needs protobuf 5's runtime_version.
  local pylib="$TOOLS/pylib-$PY_PROTOBUF_VERSION" py=""
  local check="import google.protobuf as p, sys; sys.exit(p.__version__ != '$PY_PROTOBUF_VERSION')"
  for cand in python3 /usr/bin/python3 python; do
    command -v "$cand" >/dev/null 2>&1 || continue
    if PYTHONPATH="$pylib" "$cand" -c "$check" 2>/dev/null; then py="$cand"; break; fi
  done
  if [ -z "$py" ]; then
    for cand in python3 /usr/bin/python3; do
      command -v "$cand" >/dev/null 2>&1 || continue
      echo "Adding Python protobuf $PY_PROTOBUF_VERSION to $pylib..."
      # (--target installs into .cache only; --break-system-packages just gets past PEP 668's guard for that.)
      if { "$cand" -m pip install --quiet --disable-pip-version-check --target "$pylib" "protobuf==$PY_PROTOBUF_VERSION" 2>/dev/null \
           || "$cand" -m pip install --quiet --disable-pip-version-check --break-system-packages --target "$pylib" "protobuf==$PY_PROTOBUF_VERSION" 2>/dev/null; } \
         && PYTHONPATH="$pylib" "$cand" -c "$check" 2>/dev/null; then py="$cand"; break; fi
    done
  fi
  [ -n "$py" ] || { echo "Need Python 3 with pip (for nanopb's generator)." >&2; exit 1; }
  py="$(command -v "$py")"
  # nanopb's generator runs protoc itself (from PATH) for its own options file.
  printf '#!/bin/sh\nPATH="%s:$PATH" PYTHONPATH="%s${PYTHONPATH:+:$PYTHONPATH}" PROTOCOL_BUFFERS_PYTHON_IMPLEMENTATION=python exec "%s" "$@"\n' \
    "$dir/bin" "$pylib" "$py" > "$PYTHON_WRAPPER"
  chmod +x "$PYTHON_WRAPPER"
}

# ---- OpenSSL (libcrypto only) from source ------------------------------------------------------------------
build_openssl() { # target-name configure-target [cross-prefix] -> prints install dir
  local name="$1" target="$2" cross="${3:-}"
  local prefix="$OUT/openssl-$OPENSSL_VERSION-$name"
  if [ ! -f "$prefix/lib64/libcrypto.a" ] && [ ! -f "$prefix/lib/libcrypto.a" ]; then
    local tarball="$SRC/openssl-$OPENSSL_VERSION.tar.gz"
    [ -s "$tarball" ] || curl -fsSL --retry 3 -o "$tarball" "https://github.com/openssl/openssl/releases/download/openssl-$OPENSSL_VERSION/openssl-$OPENSSL_VERSION.tar.gz"
    local b="$SRC/openssl-build-$name"
    rm -rf "$b" && mkdir -p "$b" && tar -xzf "$tarball" -C "$b" --strip-components=1
    echo "Building OpenSSL $OPENSSL_VERSION ($name, a few minutes)..." >&2
    (cd "$b" && ./Configure "$target" ${cross:+--cross-compile-prefix=$cross} --prefix="$prefix" --libdir=lib \
        no-shared no-tests no-ssl no-dtls no-engine no-module no-legacy no-comp no-dso > configure.log 2>&1 \
      && make -j"$JOBS" build_libs > make.log 2>&1 && make install_dev > install.log 2>&1) \
      || { tail -30 "$b"/*.log >&2; exit 1; }
    rm -rf "$b"
  fi
  echo "$prefix"
}

# ---- the helper ----------------------------------------------------------------------------------------------
configure_and_build() { # rid build-dir extra-cmake-args...
  local rid="$1" bdir="$2"; shift 2
  rm -rf "$bdir"
  cmake -S helpers/vexel-ps -B "$bdir" -DCMAKE_BUILD_TYPE=Release -DCHIAKI_DIR="$CHIAKI" \
    -DPROTOC="$PROTOC" -DPYTHON="$PYTHON_WRAPPER" -DVEXEL_PS_VERSION="$HELPER_VERSION" "$@" > "$bdir.cmake.log" 2>&1 \
    || { tail -30 "$bdir.cmake.log"; exit 1; }
  cmake --build "$bdir" -j"$JOBS" > "$bdir.build.log" 2>&1 || { grep -E "error|Error" "$bdir.build.log" | head -30; tail -20 "$bdir.build.log"; exit 1; }
  mkdir -p "$OUT/$rid"
}

build_mac() {
  local brew; brew="$(brew --prefix openssl@3 2>/dev/null || echo /opt/homebrew/opt/openssl@3)"
  [ -f "$brew/lib/libcrypto.a" ] || { echo "Missing $brew/lib/libcrypto.a (brew install openssl@3)" >&2; exit 1; }
  local b="$OUT/build-osx-arm64"
  configure_and_build osx-arm64 "$b" -DCMAKE_OSX_ARCHITECTURES=arm64 -DCMAKE_OSX_DEPLOYMENT_TARGET=13.0 \
    -DOPENSSL_ROOT_DIR="$brew" -DOPENSSL_CRYPTO_LIBRARY="$brew/lib/libcrypto.a" -DOPENSSL_INCLUDE_DIR="$brew/include"
  cp "$b/vexel-ps" "$OUT/osx-arm64/vexel-ps"
  strip -x "$OUT/osx-arm64/vexel-ps"
  codesign --force --sign - "$OUT/osx-arm64/vexel-ps" >/dev/null 2>&1 || true
  # Only macOS itself: no Homebrew paths.
  if otool -L "$OUT/osx-arm64/vexel-ps" | tail -n +2 | grep -v -E "^\s+(/usr/lib/|/System/)" | grep -q .; then
    echo "vexel-ps depends on non-system libraries:"; otool -L "$OUT/osx-arm64/vexel-ps"; exit 1
  fi
  "$OUT/osx-arm64/vexel-ps" --self-test
  report osx-arm64 vexel-ps
}

build_linux() {
  local ssl; ssl="$(build_openssl linux-x64 linux-x86_64)"
  local b="$OUT/build-linux-x64"
  configure_and_build linux-x64 "$b" -DOPENSSL_ROOT_DIR="$ssl" -DOPENSSL_USE_STATIC_LIBS=TRUE
  cp "$b/vexel-ps" "$OUT/linux-x64/vexel-ps"
  strip --strip-unneeded "$OUT/linux-x64/vexel-ps"
  local bad; bad=$(objdump -p "$OUT/linux-x64/vexel-ps" | awk '/NEEDED/ {print $2}' | grep -v -E '^(libc|libm|libpthread|libdl|librt)\.so' || true)
  [ -z "$bad" ] || { echo "vexel-ps needs more than glibc: $bad"; exit 1; }
  "$OUT/linux-x64/vexel-ps" --self-test
  report linux-x64 vexel-ps
}

build_win() {
  command -v x86_64-w64-mingw32-gcc >/dev/null || { echo "Need the MinGW-w64 cross compiler (x86_64-w64-mingw32-gcc)" >&2; exit 1; }
  local ssl; ssl="$(build_openssl win-x64 mingw64 x86_64-w64-mingw32-)"
  local tc="$OUT/mingw-toolchain.cmake"
  cat > "$tc" <<TC
set(CMAKE_SYSTEM_NAME Windows)
set(CMAKE_SYSTEM_PROCESSOR x86_64)
set(CMAKE_C_COMPILER x86_64-w64-mingw32-gcc)
set(CMAKE_RC_COMPILER x86_64-w64-mingw32-windres)
set(CMAKE_FIND_ROOT_PATH "$ssl")
set(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)
set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)
TC
  local b="$OUT/build-win-x64"
  configure_and_build win-x64 "$b" -DCMAKE_TOOLCHAIN_FILE="$tc" -DOPENSSL_ROOT_DIR="$ssl" -DOPENSSL_USE_STATIC_LIBS=TRUE \
    -DOPENSSL_CRYPTO_LIBRARY="$ssl/lib/libcrypto.a" -DOPENSSL_INCLUDE_DIR="$ssl/include"
  cp "$b/vexel-ps.exe" "$OUT/win-x64/vexel-ps.exe"
  x86_64-w64-mingw32-strip "$OUT/win-x64/vexel-ps.exe"
  # Only DLLs every Windows has.
  local bad; bad=$(x86_64-w64-mingw32-objdump -p "$OUT/win-x64/vexel-ps.exe" | awk '/DLL Name/ {print $3}' \
    | grep -v -i -E '^(kernel32|user32|advapi32|ws2_32|wsock32|bcrypt|iphlpapi|crypt32|msvcrt|ucrtbase|api-ms-win-.*|ntdll|shell32|ole32)\.dll$' || true)
  [ -z "$bad" ] || { echo "vexel-ps.exe needs non-system DLLs: $bad"; exit 1; }
  if command -v wine >/dev/null 2>&1; then wine "$OUT/win-x64/vexel-ps.exe" --self-test || true; fi
  report win-x64 vexel-ps.exe
}

report() { # rid file
  echo "Built .cache/ps-helper/$1/$2 ($(du -h "$OUT/$1/$2" | cut -f1)), chiaki-ng ${CHIAKI_COMMIT:0:10}"
}

what="${1:-}"
if [ -z "$what" ]; then case "$(uname -s)" in Darwin) what=mac ;; Linux) what=linux ;; *) what=win ;; esac; fi
fetch_chiaki
fetch_tools
case "$what" in
  mac) build_mac ;;
  linux) build_linux ;;
  win) build_win ;;
  all) if [ "$(uname -s)" = Darwin ]; then build_mac; else build_linux; fi; build_win ;;
  *) echo "usage: scripts/build-ps-helper.sh [mac|linux|win|all]" >&2; exit 2 ;;
esac
