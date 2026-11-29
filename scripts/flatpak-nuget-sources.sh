#!/usr/bin/env bash
# Writes packaging/flatpak/nuget-sources.json: every NuGet package a linux-x64 release publish of Vexel restores,
# with its download URL and sha512, for the Flatpak build (Flathub builds offline, so flatpak-builder downloads
# these first). Run it after changing a PackageReference. Works on macOS or Linux.
#
# Left out: the packs that come with the .NET 10 SDK extension the build uses (runtime packs, crossgen2, ILLink):
# their versions follow that extension's SDK, and it brings them in /usr/lib/sdk/dotnet10/nuget/packages.
set -euo pipefail
cd "$(dirname "$0")/.."
TMP="$(mktemp -d)"; trap 'rm -rf "$TMP"' EXIT
# A copy of the sources as the Flatpak builds them: the patched SIPSorcery, for net10.0 only (see the manifest).
[ -f third_party/sipsorcery/src/SIPSorcery/SIPSorcery.csproj ] || scripts/get-sipsorcery.sh
rsync -a --exclude .git --exclude 'bin/' --exclude 'obj/' --exclude .cache --exclude dist --exclude site --exclude docs ./ "$TMP/src/"
for f in third_party/sipsorcery/src/SIPSorcery/SIPSorcery.csproj third_party/sipsorcery/src/SIPSorceryMedia.Abstractions/SIPSorceryMedia.Abstractions.csproj; do
  sed -i.bak -E '/<TargetFrameworks>/s/(netcoreapp3\.1|net[5-9](\.0)?);//g' "$TMP/src/$f"
done
dotnet restore "$TMP/src/src/XStream.App/XStream.App.csproj" -r linux-x64 -p:SelfContained=true -p:XsTrim=true \
  --packages "$TMP/packages" > "$TMP/restore.log" 2>&1 || { tail -30 "$TMP/restore.log"; exit 1; }
python3 - "$TMP/packages" packaging/flatpak/nuget-sources.json <<'PY'
import base64, hashlib, json, os, re, sys
root, out = sys.argv[1], sys.argv[2]
skip = re.compile(r'^(microsoft\.netcore\.app\.|microsoft\.aspnetcore\.app\.|microsoft\.net\.illink\.tasks$)')
sources = []
for name in sorted(os.listdir(root)):
    if skip.match(name): continue
    for ver in sorted(os.listdir(os.path.join(root, name))):
        d = os.path.join(root, name, ver)
        nupkg = os.path.join(d, f"{name}.{ver}.nupkg")
        sha = os.path.join(d, f"{name}.{ver}.nupkg.sha512")
        if not os.path.exists(nupkg): continue
        digest = base64.b64decode(open(sha).read().strip()).hex() if os.path.exists(sha) else hashlib.sha512(open(nupkg,'rb').read()).hexdigest()
        sources.append({"type": "file",
                        "url": f"https://api.nuget.org/v3-flatcontainer/{name}/{ver}/{name}.{ver}.nupkg",
                        "sha512": digest, "dest": "nuget-sources", "dest-filename": f"{name}.{ver}.nupkg"})
json.dump(sources, open(out, "w"), indent=4); open(out, "a").write("\n")
print(f"{out}: {len(sources)} packages")
PY
