# Vexel on Flathub

`io.github.tjrchampion.Vexel`: Vexel for Linux desktops and the Steam Deck (Discover, in Desktop Mode).

| File | What it is |
|---|---|
| `io.github.tjrchampion.Vexel.yml` | The manifest: SDL2, a minimal FFmpeg, vexel-ps and Vexel, all built from source, offline |
| `nuget-sources.json` | The NuGet packages Vexel needs (`scripts/flatpak-nuget-sources.sh` writes it) |
| `io.github.tjrchampion.Vexel.metainfo.xml` | The store listing: description, screenshots, releases |
| `io.github.tjrchampion.Vexel.desktop`, `vexel.sh`, `icon-512.png` | Menu entry, launcher, icon |

## Inside the Flatpak

- Vexel doesn't check for updates itself: Flathub delivers them (`Updater.Flatpak`).
- "Add to Steam" shortcuts start `flatpak run io.github.tjrchampion.Vexel ...`.
- Sign-ins are kept in the private file in `~/.var/app/io.github.tjrchampion.Vexel/.xstream` (the sandbox has no
  keyring tool). Settings and sign-ins don't carry over from the AppImage's `~/.xstream`.
- SteamOS is recognised from the host's `/run/host/os-release`.

## Each release

1. If a `PackageReference` changed: `scripts/flatpak-nuget-sources.sh`.
2. In the manifest: the new `tag:` (and add `commit:`), and `-p:Version=`. In the metainfo: a new `<release>` at the top.
3. CI (`.github/workflows/flatpak.yml`) builds and lints it.
4. Copy the manifest and `nuget-sources.json` to the Flathub repo (github.com/flathub/io.github.tjrchampion.Vexel
   once accepted) and open a PR there; Flathub builds it and publishes on merge.

## Trying it locally (Linux)

```sh
flatpak install -y flathub org.freedesktop.Sdk//25.08 org.freedesktop.Sdk.Extension.dotnet10//25.08
flatpak-builder --user --install --force-clean build-dir packaging/flatpak/io.github.tjrchampion.Vexel.yml
flatpak run io.github.tjrchampion.Vexel
```
