# Code signing policy

The current beta is unsigned. The planned signing workflow uses [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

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

Photos, video processing and AI models stay on your PC. Link previews and downloads contact the relevant sites. Winky checks GitHub for updates. Online services receive your IP address.

When sharing is enabled, a random session code counts active copies every 30 seconds and expires after 90 seconds of inactivity. Winky reports tool, file type and count after saves. Only aggregate counters are public. Recent counts are grouped in five-minute totals for 30 days and overall totals are kept indefinitely. No file names or content are sent for statistics. [Privacy notice](https://getwinky.me/privacy.html) · [Contact](mailto:privacy@getwinky.me)

The setup downloads FFmpeg and yt-dlp from their official releases and checks their SHA-256.
