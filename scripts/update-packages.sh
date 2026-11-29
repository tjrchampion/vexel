#!/usr/bin/env bash
# Points the package manager files at a published release: the Scoop bucket (bucket/vexel.json), the Homebrew tap
# (Casks/vexel.rb) and a new winget manifest (packaging/winget/manifests/.../<version>/), with each download's SHA-256.
# finish-release.sh runs it; commit and push the result, then submit the winget folder to microsoft/winget-pkgs.
#
#   scripts/update-packages.sh v0.7.2
set -euo pipefail
cd "$(dirname "$0")/.."

TAG="${1:?usage: update-packages.sh <tag, e.g. v0.7.2>}"
VERSION="${TAG#v}"
REPO="${XSTREAM_REPO:-tjrchampion/vexel}"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

echo "Downloading the $TAG downloads to hash them..."
gh release download "$TAG" -R "$REPO" -D "$WORK" -p Vexel.exe -p Vexel-Setup.exe -p Vexel.dmg
sha() { shasum -a 256 "$1" | cut -d' ' -f1; }
EXE="$(sha "$WORK/Vexel.exe")"
SETUP="$(sha "$WORK/Vexel-Setup.exe")"
DMG="$(sha "$WORK/Vexel.dmg")"
DATE="$(gh release view "$TAG" -R "$REPO" --json publishedAt -q '.publishedAt[:10]')"

# Scoop
python3 - "$VERSION" "$EXE" <<'PY'
import json, sys
version, exe = sys.argv[1], sys.argv[2]
m = json.load(open("bucket/vexel.json"))
m["version"] = version
m["architecture"]["64bit"]["url"] = f"https://github.com/tjrchampion/vexel/releases/download/v{version}/Vexel.exe"
m["architecture"]["64bit"]["hash"] = exe
open("bucket/vexel.json", "w").write(json.dumps(m, indent=4) + "\n")
PY

# Homebrew
sed -i.bak -e "s/^  version \".*\"/  version \"$VERSION\"/" -e "s/^  sha256 \".*\"/  sha256 \"$DMG\"/" Casks/vexel.rb && rm Casks/vexel.rb.bak

# winget: copy the newest manifest folder to the new version, then set the version, URL, hash and date.
BASE=packaging/winget/manifests/t/tjrchampion/Vexel
LAST="$(ls "$BASE" | sort -V | tail -1)"
if [ "$LAST" != "$VERSION" ]; then
  cp -R "$BASE/$LAST" "$BASE/$VERSION"
  for f in "$BASE/$VERSION"/*.yaml; do
    sed -i.bak -e "s/^PackageVersion: .*/PackageVersion: $VERSION/" \
               -e "s#releases/download/v[0-9.]*/#releases/download/v$VERSION/#" \
               -e "s#releases/tag/v[0-9.]*#releases/tag/v$VERSION#" "$f" && rm "$f.bak"
  done
fi
SETUP_UPPER="$(echo "$SETUP" | tr '[:lower:]' '[:upper:]')"
sed -i.bak -e "s/^  InstallerSha256: .*/  InstallerSha256: $SETUP_UPPER/" -e "s/^ReleaseDate: .*/ReleaseDate: $DATE/" \
  "$BASE/$VERSION/tjrchampion.Vexel.installer.yaml" && rm "$BASE/$VERSION/tjrchampion.Vexel.installer.yaml.bak"

echo "Package files now point at $TAG:"
echo "  bucket/vexel.json ($EXE)"
echo "  Casks/vexel.rb ($DMG)"
echo "  $BASE/$VERSION ($SETUP)"
echo "Commit and push them; then submit $BASE/$VERSION to microsoft/winget-pkgs (see docs/PACKAGES.md)."
