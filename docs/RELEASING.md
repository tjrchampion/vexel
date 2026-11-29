# Releasing Vexel (Windows)

This is for maintainers. Players just download `Vexel.exe` from the [releases page](../../../releases/latest).

## How a release works

1. **GitHub builds it.** Pushing a version tag runs [.github/workflows/release.yml](../.github/workflows/release.yml) on a free
   GitHub-hosted runner:
   - it builds the minimal FFmpeg and the patched WebRTC library, runs the tests and builds `Vexel.exe`
   - it would code-sign the exe through SignPath if that were set up (it isn't: see below, so Windows builds are unsigned)
   - it attaches the exe to a **draft** release, with the Mac build, the Windows installer and the Linux AppImage
     (`Vexel-x86_64.AppImage`, built by `scripts/publish-linux.sh` in an Ubuntu 22.04 container)
2. **You finish it.** `scripts/finish-release.sh <tag>` downloads that exact exe, signs `latest.json` for it with your
   release key (and `latest-mac.json` / `latest-linux.json` for the Mac zip and the AppImage), uploads them and
   publishes the release. The release key never goes to GitHub.

Draft releases are invisible to the auto-updater (it reads `releases/latest/download/latest.json`), so users only get
releases you've finished.

```bash
# 1. bump <Version> in src/XStream.App/XStream.App.csproj (keeps local builds in step), commit, then:
git tag v0.3.0 && git push origin v0.3.0
# 2. wait for the "Release" workflow to finish (Actions tab), then:
XSTREAM_RELEASE_NOTES="What changed" scripts/finish-release.sh v0.3.0
```

## One-time setup

- **GitHub CLI:** `brew install gh`, then `gh auth login`.
- **Release key:** an ECDSA P-256 key in `~/.xstream-release/update-signing-private.pem`, which signs every update manifest.
  Create it once with:
  ```bash
  openssl ecparam -name prime256v1 -genkey -noout -out update-signing-private.pem
  ```
  Its public half is built into the app (`src/XStream.Core/Update/UpdateManifest.cs`). **Back up the private key
  somewhere safe and never commit or share it.** Without it, existing installs can't be updated automatically.
- **Mac signing certificate (free, self-made):** Mac builds are signed with Vexel's own certificate so every build has
  the same identity. macOS ties a saved sign-in in the Keychain to the app's signature: with an ad-hoc signature (a new
  one every build) each update would have to ask for the password before reading it. It doesn't make Gatekeeper trust
  Vexel (that needs Apple's paid notarization), so the first launch still needs "Open Anyway".
  - It lives in `~/.xstream-release/mac-signing/` (`vexel-signing.p12`, `p12-password.txt`; the key and certificate as
    PEM too). **Back it up with the release key and never commit or share it.** If it's lost, the next build gets a new
    identity and everyone signs in again once.
  - `scripts/publish-macos.sh` uses it automatically (through `scripts/mac-signing-keychain.sh`, a keychain of its own).
  - For GitHub's build, add two repository secrets once:
    ```bash
    base64 -i ~/.xstream-release/mac-signing/vexel-signing.p12 | tr -d '\n' | gh secret set MAC_SIGNING_P12_BASE64
    tr -d '\n' < ~/.xstream-release/mac-signing/p12-password.txt | gh secret set MAC_SIGNING_P12_PASSWORD
    ```
    The workflow refuses to build the Mac app without them (`XS_MAC_SIGNING_REQUIRED`).
- **Flatpak repository signing key:** Vexel's own Flatpak repository (Linux, Steam Deck's Discover; see
  `packaging/flatpak/README.md`) is signed with a GPG key in `~/.xstream-release/flatpak-signing/`
  (`flatpak-signing-private.asc`). **Back it up with the release key and never commit or share it.** Its public half
  is `packaging/flatpak/vexel-repo.gpg` and is inside `site/vexel.flatpakref`. For GitHub's build, add it once:
  ```bash
  gh secret set FLATPAK_GPG_PRIVATE_KEY < ~/.xstream-release/flatpak-signing/flatpak-signing-private.asc
  ```
- **Windows code signing (not set up):** SignPath declined Vexel in November 2026 and there's no paid certificate, so
  Windows builds ship unsigned and the signing steps in the workflow are skipped. The steps are kept here in case that
  changes.
- **Code signing (SignPath, free for open source):**
  1. Apply at [signpath.org](https://signpath.org). The project's policy is in [CODE_SIGNING.md](CODE_SIGNING.md).
  2. Once approved, create the SignPath project `xstream` with signing policy `release-signing`, linked to this
     repository as a trusted build system.
  3. Add two artifact configurations to the SignPath project:
     - `natives`: a zip of DLLs and `vexel-ps.exe` (the PlayStation helper); sign every `*.dll` and `*.exe` inside it.
     - the default one, for `Vexel.exe`.
  4. In the GitHub repository settings, add the secret `SIGNPATH_API_TOKEN` and the variable
     `SIGNPATH_ORGANIZATION_ID`. The workflow's signing steps switch on by themselves.

  **Why the DLLs are signed too:** Windows 11's Smart App Control checks every binary Windows loads, not just the
  exe, and blocks unsigned ones with no "Run anyway" option. So the build signs the third-party DLLs Vexel ships
  before packing them into the exe: SDL2, the three FFmpeg DLLs, and Avalonia's `av_libglesv2.dll`
  (`scripts/prepare-natives.sh` gathers them). SkiaSharp and HarfBuzz are already signed by Microsoft.

## How updates are verified

- **What `latest.json` holds:** the version, download URL, SHA-256 and size of `Vexel.exe`, plus an ECDSA P-256 signature over those fields.
- **What the app checks:** it installs an update only if all of these hold:
  - the signature verifies against the public key built into it
  - the download is over HTTPS
  - the file matches the hash and size
- **Code signing is a separate check:** the SignPath (Authenticode) signature is what Windows SmartScreen checks. The manifest signature is what the updater checks.

## Building a release locally (no GitHub)

`./scripts/publish-windows.sh` builds `dist/Vexel.exe` on macOS, Linux or Git Bash. Optional environment variables:

- `XSTREAM_UPDATE_BASE_URL=https://…`: also writes a signed `dist/latest.json` for that download location.
- `SIGN_PFX=cert.pfx SIGN_PFX_PASSWORD=…`: Authenticode-signs the native DLLs and the exe with a certificate file (needs `osslsigncode`). For example, a Certum "Open Source Code Signing" certificate.
- `AZURE_SIGNING_ENDPOINT`, `AZURE_SIGNING_ACCOUNT`, `AZURE_SIGNING_PROFILE`: signs with Azure Artifact Signing instead (needs `jsign` and `az login`).

Run `./scripts/build-ffmpeg-windows.sh` first for the minimal FFmpeg. It needs MinGW-w64 and nasm: `brew install mingw-w64 nasm`, or `apt install mingw-w64 nasm`.

## Testing the Windows build without Windows

`tests/wine/run.sh` builds `tests/XStream.WinSmoke` and runs it under Wine in Docker with each renderer, checking that frames
are shown and the colour matches BT.709. It can't test AMD drivers or hardware decoding.
