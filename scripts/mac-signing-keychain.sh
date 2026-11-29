#!/usr/bin/env bash
# Puts Vexel's Mac signing certificate (a self-made "Vexel" code-signing certificate, see docs/RELEASING.md) in a keychain
# of its own and prints the SHA-1 to pass to codesign. Signing every build with the same certificate keeps Vexel's
# identity the same across updates, so macOS lets each new build read the sign-in the last one saved, without asking.
#
#   scripts/mac-signing-keychain.sh <keychain path> <p12 file> <p12 password> <keychain password>
#
# codesign only finds identities in keychains on the search list, so publish-macos.sh adds this one just while it
# signs and puts the list back afterwards. It runs this script (from ~/.xstream-release/mac-signing locally, from repository secrets on GitHub).
set -euo pipefail
KC="$1" P12="$2" P12_PASS="$3" KC_PASS="$4"

if [ ! -f "$KC" ]; then
  security create-keychain -p "$KC_PASS" "$KC"
  security set-keychain-settings "$KC"   # no auto-lock
fi
security unlock-keychain -p "$KC_PASS" "$KC"
if ! security find-certificate -c Vexel "$KC" >/dev/null 2>&1; then
  security import "$P12" -k "$KC" -P "$P12_PASS" -T /usr/bin/codesign >/dev/null
  # Let codesign use the key without a prompt.
  security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "$KC_PASS" "$KC" >/dev/null
fi
# The certificate is self-made, so it isn't "valid" to find-identity's -v; list every identity and take ours.
security find-identity -p codesigning "$KC" | awk '/"Vexel"/ {print $2; exit}'
