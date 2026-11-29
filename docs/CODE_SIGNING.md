# Code signing policy

> **Windows releases aren't code-signed at the moment.** SignPath's free open-source programme declined Vexel, and a
> paid certificate isn't in place, so Windows shows "Windows protected your PC" the first time (choose **More info ›
> Run anyway**). Every release is built from this repository by GitHub Actions, and Vexel only installs updates whose
> manifest is signed with the project's own release key. Mac builds are signed with Vexel's own certificate (see
> [RELEASING.md](RELEASING.md)). The policy below is what applies if Windows signing is set up later.

Windows releases of Vexel (`Vexel.exe` on the [releases page](../../../releases)) would be code-signed so that Windows can
verify they come from this project and haven't been changed.

## What gets signed

- **What:** only `Vexel.exe` built by this repository's [release workflow](../.github/workflows/release.yml) from a
  version tag, on a GitHub-hosted runner, from the source code in this repository.
- **Third-party libraries** packed inside it (FFmpeg, SDL2) are built from their published sources by
  `scripts/build-ffmpeg-windows.sh` or downloaded from their official releases by `scripts/publish-windows.sh`. They are not
  signed by this project.

## Team roles

- **Committers and reviewers:** [members of this repository](../../../graphs/contributors)
- **Approvers:** [@tjrchampion](https://github.com/tjrchampion)

Every signing request is approved manually by an approver.

## Privacy policy

Vexel does not send any information to other networked systems unless the user asks for it.

When you sign in and stream, Vexel connects to:

- **Microsoft and Xbox services**, which provide sign-in, your console list, game streaming, your recently played games and what's playing now
- **the Microsoft Store image service**, for game art
- **public STUN servers (Google, Cloudflare)**, which see only your internet address. That lets Vexel connect to your console when you're away from home.
- **this project's GitHub releases**, to check for updates (this can be turned off in Settings)
- **the Discord app on your own computer**, only if it's running and "Show on Discord" is on

Your sign-in, settings, session logs and cached game art are stored only on your device, in `~/.xstream`. Vexel sends no
analytics or crash reports. The diagnostics zip (**Settings → Export diagnostics**) is saved on your device and only leaves
it if you send it yourself.
