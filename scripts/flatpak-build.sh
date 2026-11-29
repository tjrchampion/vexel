#!/usr/bin/env bash
# Builds this checkout's Flatpak (packaging/flatpak) into an OSTree repository, for this machine's architecture
# (x86_64 or aarch64), on the "stable" branch. Linux, with flatpak and flatpak-builder installed; the runtime, SDK
# and .NET extension come from Flathub automatically. In a container it needs --privileged (bubblewrap).
#
#   scripts/flatpak-build.sh <repo-dir> [build-dir]
#
# The manifest names a release tag as Vexel's source; this builds the files here instead (the same as CI).
# scripts/flatpak-publish-repo.sh then merges architectures into the signed repository Vexel's website serves.
set -euo pipefail
cd "$(dirname "$0")/.."
ROOT="$PWD"
REPO="$(mkdir -p "$1" && cd "$1" && pwd)"
BUILD="${2:-$ROOT/.cache/flatpak/build}"
STATE="$ROOT/.cache/flatpak/state"
mkdir -p "$STATE" "$(dirname "$BUILD")"
flatpak remote-add --if-not-exists --user flathub https://dl.flathub.org/repo/flathub.flatpakrepo 2>/dev/null \
  || flatpak remote-add --if-not-exists flathub https://dl.flathub.org/repo/flathub.flatpakrepo

# A clean copy of this checkout (no build output, caches or the local SIPSorcery checkout: the manifest fetches it).
SRC="$ROOT/.cache/flatpak/src"
rm -rf "$SRC" && mkdir -p "$SRC"
rsync -a --exclude .git --exclude /.cache --exclude /dist --exclude /third_party --exclude /site --exclude /docs \
  --exclude 'bin/' --exclude 'obj/' "$ROOT/" "$SRC/"

# The manifest, with Vexel's source pointed at that copy.
MANIFEST="$ROOT/packaging/flatpak/.build.yml"
trap 'rm -f "$MANIFEST"' EXIT
python3 - "$ROOT" "$MANIFEST" "$SRC" <<'PY'
import sys
root, out, src = sys.argv[1], sys.argv[2], sys.argv[3]
s = open(f"{root}/packaging/flatpak/io.github.tjrchampion.Vexel.yml").read()
old = "type: git\n        url: https://github.com/tjrchampion/vexel.git\n"
i = s.index(old); j = s.index("\n", s.index("tag:", i))
s = s[:i] + f"type: dir\n        path: {src}" + s[j:]
open(out, "w").write(s)
PY

flatpak-builder --disable-rofiles-fuse --force-clean --default-branch=stable --install-deps-from=flathub \
  --state-dir="$STATE" --repo="$REPO" "$BUILD" "$MANIFEST"
echo "Built $(uname -m) into $REPO"
