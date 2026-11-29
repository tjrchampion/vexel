# Vexel's Flatpak

`io.github.tjrchampion.Vexel`: Vexel for Linux desktops and the Steam Deck (Discover, in Desktop Mode), from Vexel's
own Flatpak repository at https://tjrchampion.github.io/vexel/repo/. People install it with
https://tjrchampion.github.io/vexel/vexel.flatpakref (the website's "Install with Discover"), which also adds the
repository, so Discover updates it with every release.

Not on Flathub: Flathub doesn't accept manifests written with AI help, or AI-made submissions
(https://docs.flathub.org/docs/for-app-authors/requirements#generative-ai-policy). A Flathub submission would have to
be written and submitted by hand, with the AI-written parts of Vexel disclosed.

| File | What it is |
|---|---|
| `io.github.tjrchampion.Vexel.yml` | The manifest: SDL2, a minimal FFmpeg, vexel-ps and Vexel, all built from source, offline |
| `nuget-sources.json` | The NuGet packages Vexel needs (`scripts/flatpak-nuget-sources.sh` writes it) |
| `io.github.tjrchampion.Vexel.metainfo.xml` | The store listing: description, screenshots, releases |
| `io.github.tjrchampion.Vexel.desktop`, `vexel.sh`, `icon-512.png` | Menu entry, launcher, icon |
| `vexel-repo.gpg` | The repository's public signing key (also inside `site/vexel.flatpakref` and `site/vexel.flatpakrepo`) |

## Inside the Flatpak

- Vexel doesn't check for updates itself: Flathub delivers them (`Updater.Flatpak`).
- "Add to Steam" shortcuts start `flatpak run io.github.tjrchampion.Vexel ...`.
- Sign-ins are kept in the private file in `~/.var/app/io.github.tjrchampion.Vexel/.xstream` (the sandbox has no
  keyring tool). Settings and sign-ins don't carry over from the AppImage's `~/.xstream`.
- SteamOS is recognised from the host's `/run/host/os-release`.

## Each release

Pushing the tag does it: `.github/workflows/flatpak.yml` builds x86_64 and aarch64, `scripts/flatpak-publish-repo.sh`
signs them into the repository with the key in the `FLATPAK_GPG_PRIVATE_KEY` secret, and adds
`Vexel-flatpak-repo.tar.gz` and `Vexel.flatpak` to the release. When `finish-release.sh` publishes the release, the
website's workflow puts that repository at `/repo/`.

- If a `PackageReference` changed: `scripts/flatpak-nuget-sources.sh` first.
- Each release, add a `<release>` to the metainfo, and set the manifest's `tag:` and `-p:Version=` (used by builds
  from the manifest itself; Vexel's CI builds the checkout).
- To redo one release's Flatpak: Actions › Flatpak › Run workflow on main, with the tag.

The signing key is in `~/.xstream-release/flatpak-signing/` with the release key: **back it up and never commit or
share it.** If it's lost, everyone who installed the Flatpak has to install it again from a new `.flatpakref`.

## Trying it locally (Linux)

```sh
flatpak install -y flathub org.freedesktop.Sdk//25.08 org.freedesktop.Sdk.Extension.dotnet10//25.08
scripts/flatpak-build.sh repo      # this checkout, into ./repo
flatpak install --user --no-gpg-verify ./repo io.github.tjrchampion.Vexel   # (or flatpak-builder --install)
flatpak run io.github.tjrchampion.Vexel
```
