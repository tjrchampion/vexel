#!/usr/bin/env bash
# Merges Flatpak builds (one OSTree repository per architecture, from scripts/flatpak-build.sh) into the signed
# repository Vexel's website serves at https://tjrchampion.github.io/vexel/repo/, and makes Vexel.flatpak (x86_64,
# a single file to install by hand). Only the app goes in: not its debug symbols.
#
#   FLATPAK_GPG_PRIVATE_KEY="$(cat ~/.xstream-release/flatpak-signing/flatpak-signing-private.asc)" \
#     scripts/flatpak-publish-repo.sh <out-dir> <repo> [<repo> ...]
#
# Output: <out-dir>/Vexel-flatpak-repo.tar.gz (the repository; the website's workflow unpacks it into repo/) and
# <out-dir>/Vexel.flatpak. Needs flatpak, ostree and gpg.
set -euo pipefail
APP=io.github.tjrchampion.Vexel
BRANCH=stable
[ -n "${FLATPAK_GPG_PRIVATE_KEY:-}" ] || { echo "FLATPAK_GPG_PRIVATE_KEY isn't set (the repository's signing key)" >&2; exit 1; }
OUT="$(mkdir -p "$1" && cd "$1" && pwd)"; shift
WORK="$(mktemp -d)"; trap 'rm -rf "$WORK"' EXIT
export GNUPGHOME="$WORK/gnupg"; mkdir -m 700 "$GNUPGHOME"
printf '%s\n' "$FLATPAK_GPG_PRIVATE_KEY" | gpg --batch --quiet --import
KEY="$(gpg --list-secret-keys --with-colons | awk -F: '/^fpr/ {print $10; exit}')"

FINAL="$WORK/repo"
ostree init --mode=archive-z2 --repo="$FINAL"
for src in "$@"; do
  for ref in $(ostree refs --repo="$src" | grep "^app/$APP/"); do
    echo "Adding $ref"
    ostree pull-local --repo="$FINAL" "$src" "$ref"
    arch="$(echo "$ref" | cut -d/ -f3)"
    flatpak build-sign --arch="$arch" --gpg-sign="$KEY" --gpg-homedir="$GNUPGHOME" "$FINAL" "$APP" "$BRANCH"
  done
done
flatpak build-update-repo --title="Vexel" --default-branch="$BRANCH" --prune \
  --gpg-sign="$KEY" --gpg-homedir="$GNUPGHOME" "$FINAL"

tar -C "$FINAL" -czf "$OUT/Vexel-flatpak-repo.tar.gz" .
if ostree refs --repo="$FINAL" | grep -q "^app/$APP/x86_64/"; then
  flatpak build-bundle --arch=x86_64 --runtime-repo=https://dl.flathub.org/repo/flathub.flatpakrepo \
    "$FINAL" "$OUT/Vexel.flatpak" "$APP" "$BRANCH"
fi
ls -la "$OUT"
