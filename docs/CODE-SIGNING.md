# Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

## What is signed

Only the Winky setup (`Winky-Setup-<version>.exe`) published in the
[Winky-Releases](https://github.com/zyromay/Winky-Releases/releases) repository.
It is built from this repository's source by the GitHub Actions workflow
[`.github/workflows/release.yml`](../.github/workflows/release.yml); nothing built on a personal computer is signed.

## Team roles

| Role | Members |
|---|---|
| Committers and reviewers | [zyromay](https://github.com/zyromay) |
| Approvers | [zyromay](https://github.com/zyromay) |

Every signing request is approved by hand. All team members use multi-factor authentication on GitHub and SignPath.

## Privacy

Winky works offline. It only connects to the internet when you:

- download from a link (Download from link, through yt-dlp);
- check for updates (GitHub releases of Winky-Releases);
- leave **Share anonymous usage** on (Settings → Community): it sends the tool and the file kind (photo, video, audio) after a file is saved, never names or contents, plus an anonymous "online" signal every 30 seconds. You can turn it off any time.

The setup downloads FFmpeg and yt-dlp from their official releases and checks their SHA-256.
