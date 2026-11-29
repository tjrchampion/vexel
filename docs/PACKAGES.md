# Package managers

For maintainers. Vexel is offered through:

| | Where it lives | Users run |
|---|---|---|
| Scoop (Windows) | `bucket/vexel.json` in this repository | `scoop bucket add vexel https://github.com/tjrchampion/vexel` then `scoop install vexel/vexel` |
| Homebrew (Mac) | `Casks/vexel.rb` in this repository (a tap) | `brew tap tjrchampion/vexel https://github.com/tjrchampion/vexel`, `brew trust tjrchampion/vexel`, `brew install --cask vexel` |
| winget (Windows) | `packaging/winget/manifests/...` here; submitted to [microsoft/winget-pkgs](https://github.com/microsoft/winget-pkgs) | `winget install tjrchampion.Vexel` (once accepted) |

Scoop's main Extras bucket only takes apps that are already well known, and Homebrew's main cask repository turns away
apps Apple hasn't notarized, so both live here for now. Vexel updates itself, so the cask says `auto_updates true`.

## At each release

`scripts/finish-release.sh` runs `scripts/update-packages.sh <tag>`, which hashes the published downloads and updates all
three. Then:

1. Commit and push `bucket/`, `Casks/` and the new `packaging/winget/.../<version>/` folder. Scoop and Homebrew users get the
   new version on their next `scoop update` / `brew upgrade` (Vexel will usually have updated itself first).
2. Submit the winget folder: fork microsoft/winget-pkgs, copy `packaging/winget/manifests/t/tjrchampion/Vexel/<version>/`
   to the same path there, and open a pull request titled `New version: tjrchampion.Vexel version <version>` (the first
   one was `New package: ...`). Their bots install it in a sandbox; a moderator merges it.
