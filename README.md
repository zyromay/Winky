<p align="center">
  <img src="Assets/Brand/winky-gloss-icon-512.png" alt="Winky icon" width="96">
</p>

<h1 align="center">Winky</h1>

<p align="center">Photo and video tools for Windows. Five tools, one keyboard shortcut.</p>

<p align="center">
  <a href="../../releases/latest"><b>Download</b></a> ·
  <a href="#what-you-can-do">Tools</a> ·
  <a href="#install">Install</a> ·
  <a href="#photoshop-plugin">Photoshop</a> ·
  <a href="#build-from-source">Build from source</a>
</p>

<p align="center">
  <img src="docs/assets/winky/winky-readme-screenshot.png" alt="The Winky palette with the Upscaling panel open on the Windows desktop." width="900">
</p>

Press **Ctrl + Shift + Space** anywhere and a compact palette opens next to your pointer. Drop in a file, pick a tool, save, and keep working in the app you already have open. Photo and video processing runs on your PC: no account, no upload. Only Download from link needs internet.

**Winky, in a blink.**

## What you can do

| Tool | What it does |
|---|---|
| **Compress** | Photos (JPG, PNG, WEBP, AVIF) and videos (MP4, MOV, WebM) with High / Medium / Low presets and a size estimate before you save. Keeps the file only if it got smaller. |
| **Download from link** | Paste a link, get MP4 video or MP3 audio (via yt-dlp). |
| **Remove background** | Transparent PNG with the BiRefNet-lite model, full image or subject only. Send it to Photoshop with an editable layer mask. |
| **Upscale** | ×2 or ×4 with the WinkyUpscaler models (Fast / Detailed), on the GPU through DirectML or on the CPU. |
| **Convert** | Photos to PNG, JPG, WEBP, AVIF, GIF, BMP, TIFF, ICO (SVG, HEIC, RAW, PSD and more as input); videos to MP4, MOV, WebM. |

Several files at once, mixed photos and videos, styles and glass effects you can tune in Settings, and a quick tour on first launch.

## Results

![Winky for Windows. The compact palette and Compress photo panel, opened with Ctrl + Shift + Space.](docs/assets/winky/winky-readme-hero.png)

![A red camera photographed on blue beside a transparent PNG of the same camera.](docs/assets/winky/winky-remove-background.png)

![A butterfly-wing crop at 224 pixels wide beside the same crop upscaled by Winky to 896 pixels, both shown at the same zoom.](docs/assets/winky/winky-upscale.png)

The examples use generated input images and actual Winky outputs. See [visual credits](docs/assets/winky/credits.md).

## Install

1. Download `Winky-Setup-<version>.exe` from **[Releases](../../releases/latest)**.
2. Windows SmartScreen may warn you because the setup isn't code-signed yet: click **More info → Run anyway**.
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

## License

The source code is under the [MIT License](LICENSE). The WinkyUpscaler models are under the [Apache License 2.0](Models/LICENSE-WinkyUpscaler.txt). Other models, libraries and external programs keep their own licenses: see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

Read the full [code signing policy](docs/CODE-SIGNING.md).
