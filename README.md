![Winky for Windows · Ctrl + Shift + Space](docs/assets/winky/winky.png)

<p align="center">
  <a href="https://github.com/zyromay/Winky/releases/latest/download/Winky-Setup-1.0.0.exe"><b>Download for Windows</b></a> &nbsp; &middot; &nbsp;
  <a href="https://github.com/zyromay/Winky/releases/latest">Release notes &amp; checksum</a>
</p>

<p align="center">
  <a href="https://getwinky.me">Website</a>  &nbsp; &middot; &nbsp;  <a href="https://www.youtube.com/@winkytools">YouTube</a>  &nbsp; &middot; &nbsp;  <a href="https://www.instagram.com/winkytools/">Instagram</a>  &nbsp; &middot; &nbsp;  <a href="https://www.tiktok.com/@winkytools">TikTok</a>
</p>

## Keep your canvas open

Press **Ctrl + Shift + Space** to open Winky beside your pointer. Drop in a photo, remove its background and paste the result into your design. For a whole folder of exports, drop several files at once.

![Compress, save from a link, remove backgrounds, upscale and convert](docs/assets/winky/tools.png)

## What you can do

| Tool | What it does |
|---|---|
| **Compress** | Photos (JPG, PNG, WEBP, AVIF) and videos (MP4, MOV, WebM) with High / Medium / Low presets and a size estimate before you save. Keeps the file only if it got smaller. |
| **Download from link** | Paste a link, get MP4 video or MP3 audio (via yt-dlp). |
| **Remove background** | Transparent PNG with the BiRefNet-lite model, full image or subject only. Send it to Photoshop with an editable layer mask. |
| **Upscale** | ×2 or ×4 with the WinkyUpscaler models (Fast / Detailed), on the GPU through DirectML or on the CPU. |
| **Convert** | Photos to PNG, JPG, WEBP, AVIF, GIF, BMP, TIFF, ICO (SVG, HEIC, RAW, PSD and more as input); videos to MP4, MOV, WebM. |

Several files at once, mixed photos and videos, styles and glass effects you can tune in Settings, and a quick tour on first launch.

## Make it yours

- **Settings → General** lets you change the shortcut, enlarge the interface and turn on spoken feedback. The palette stays open across apps unless you enable **Hide when I switch away**.
- **Smart import (Beta)** is off by default. Select a web address in a supported app and press your shortcut to open the link panel. Winky reads the selection without changing your clipboard. Selected links take priority over files in Explorer, desktop files and visible images under the pointer. Press **F8** in Winky to select a screen area.
- **Settings → Community** controls usage sharing. On first use Winky shows its terms and privacy notice; accept to continue. Statistics are on by default: switch them off there or anytime here and select **Apply**.

## Privacy

Photos, video processing and AI models stay on your PC. Link previews and downloads contact the relevant sites. Winky checks GitHub for updates. Online services receive your IP address.

When sharing is enabled, a random session code counts active copies every 30 seconds and expires after 90 seconds of inactivity. Winky reports tool, file type and count after saves. Only aggregate counters are public. Recent counts are grouped in five-minute totals for 30 days and overall totals are kept indefinitely. No file names or content are sent for statistics. [Privacy notice](https://getwinky.me/privacy.html) · [Contact](mailto:privacy@getwinky.me)

## Install

1. Download `Winky-Setup-<version>.exe` from **[Releases](../../releases/latest)**.
2. This build is unsigned. Verify the installer against the release checksum before running it.
3. Pick your shortcut and options. The setup installs Winky for your user only (no admin rights) into `%LOCALAPPDATA%\Programs\Winky` and can download FFmpeg and yt-dlp from their official builds, verified by SHA-256.
4. At the end Winky opens with a short interactive tour.

### Photoshop plugin

To send a Remove background result to Photoshop as a layer with an editable mask, keep **Add the Photoshop plugin** ticked in the setup (it appears when Creative Cloud is installed), then open **Plugins → Winky** in Photoshop 25 or later. To add it later, double-click `Winky-Photoshop.ccx` in the install folder. See [PhotoshopPlugin/README.md](PhotoshopPlugin/README.md).

### Uninstall

Uninstall from **Settings → Apps → Winky** or with `Winky-Uninstall.exe` in the install folder. Your settings stay in `%LOCALAPPDATA%\Winky`.

### Requirements

- Windows 10 or 11, 64-bit. The setup includes .NET, nothing else to install.
- Any DirectX 12 GPU for fast AI tools (it falls back to the CPU automatically).
- FFmpeg for video, WebP, AVIF and compressed PNG; yt-dlp for Download from link. The setup can install both.

## Build from source

Needs Windows x64 and the [.NET 9 SDK](https://dotnet.microsoft.com/download). From the repository root:

```powershell
dotnet build -c Release                                        # the app, in bin\Release\net9.0-windows
powershell -ExecutionPolicy Bypass -File .\build-release.ps1   # the setup and its SHA-256, in release\
```

`build-release.ps1` publishes a self-contained build, packs it with the Photoshop plugin into `Winky-Setup-<version>.exe` and checks the package.

| Folder | Contents |
|---|---|
| `src/` | Windows app (WPF): palette, panels, settings, tour |
| `Core/` | Shared engines: upscaling, background removal, ONNX session, link download |
| `Setup/` | Setup and uninstaller (.NET Framework 4.8, ships with Windows) |
| `Models/` | ONNX models |
| `PhotoshopPlugin/` | UXP plugin that receives the background-removal result with its mask |
| `tools/` | Scripts used to export the BiRefNet model to ONNX |
| `docs/` | README artwork |

## Star history

If Winky saves you time, leave a ⭐

[![Star History Chart](https://api.star-history.com/svg?repos=zyromay/Winky&type=Date)](https://star-history.com/#zyromay/Winky&Date)

## License

The source code is under the [MIT License](LICENSE). The WinkyUpscaler models are under the [Apache License 2.0](Models/LICENSE-WinkyUpscaler.txt). Other models, libraries and external programs keep their own licenses: see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

See the [code signing policy](docs/CODE-SIGNING.md).
