<p align="center">
  <a href="https://getwinky.me"><img src="docs/assets/winky/banner.webp" alt="Winky: free photo and video tools for Windows" width="100%"></a>
</p>

<h3 align="center">Five tools. One shortcut. Your files stay on your PC.</h3>

<p align="center">
  Compress, convert, upscale, remove backgrounds and save from a link:<br>
  press <kbd>Ctrl</kbd> + <kbd>Shift</kbd> + <kbd>Space</kbd> anywhere on Windows.
</p>

<p align="center">
  <a href="https://github.com/zyromay/Winky/releases/latest/download/Winky-Setup-1.1.3.exe"><img src="docs/assets/winky/btn-download.png" alt="Download for Windows" width="340"></a>
</p>

<p align="center">
  <a href="https://github.com/zyromay/Winky/releases/latest"><img src="https://getwinky.me/download/downloads.svg?v=4" alt="Total downloads" width="260"></a>
</p>

<p align="center">
  <img src="docs/assets/winky/chips.png" alt="Open source, no account, no watermark, runs on your PC" width="580">
</p>

<p align="center">
  <a href="https://getwinky.me"><img src="docs/assets/winky/btn-website.png" alt="Website" width="112"></a>
  <a href="https://github.com/zyromay/Winky/releases/latest"><img src="docs/assets/winky/btn-releases.png" alt="Release notes and checksum" width="112"></a>
  <a href="https://www.youtube.com/@winkytools"><img src="docs/assets/winky/btn-youtube.png" alt="YouTube" width="112"></a>
  <a href="https://www.instagram.com/winkytools/"><img src="docs/assets/winky/btn-instagram.png" alt="Instagram" width="112"></a>
  <a href="https://www.tiktok.com/@winkytools"><img src="docs/assets/winky/btn-tiktok.png" alt="TikTok" width="112"></a>
  <a href="https://ko-fi.com/winkyupscale"><img src="docs/assets/winky/btn-kofi.png" alt="Support Winky on Ko-fi" width="112"></a>
  <a href="https://discord.gg/vNf93RhwEU"><img src="docs/assets/winky/btn-discord.png" alt="Join the Winky Discord" width="112"></a>
</p>

<p align="center"><img src="docs/assets/winky/head-action.png" alt="See it in action" width="100%"></p>

<p align="center">
  <img src="docs/assets/winky/demo-round.webp" alt="Winky removing a background, upscaling, compressing, converting and saving from a link" width="100%">
</p>

<br>

<p align="center">
  <img src="docs/assets/winky/features-full.webp" alt="What you can do. Make it lighter: compress photos and videos. Even the hair: background removal on your PC. Small in, sharp out: 4x upscaling with WinkyUpscaler V2. Any format out: convert and resize. Paste, save: video or audio from a link." width="100%">
</p>

<p align="center">
  Upscaling runs on <b>WinkyUpscaler 2</b>, our own open model.<br>
  <a href="https://github.com/zyromay/WinkyUpscaler-2">See the model, weights and benchmarks</a>
</p>

<p align="center">
  <a href="https://github.com/zyromay/Winky/releases/latest/download/Winky-Setup-1.1.3.exe"><img src="docs/assets/winky/btn-download.png" alt="Download for Windows" width="340"></a>
</p>

<p align="center"><img src="docs/assets/winky/head-more.png" alt="More" width="100%"></p>

<details>
<summary><b>What's new in 1.1.3</b></summary>
<br>

- **Much lighter on memory.** Uses up to 85% less RAM on 4K displays and far less memory and VRAM in the background, when opening the menu, and while tweaking Glass in Settings — while keeping shortcut opening instant.
- **Glass that rests when you do.** Stays smooth at 60+ fps over videos and scrolling pages, then slows to one check a second when the screen behind is still.
- **Faster start.** Checks your GPU in a separate quick step on first launch, runs What's new in its own window process, and only loads the video preview engine when you drop a video.
- **Small fixes.** Before & after now frees its images when closed, copied phone photos stay upright, area screenshots handle screen edges cleanly, and link retries start fresh.

New in 1.1.2: folder icon in the drop area, multi-monitor palette dragging, auto-clear list, and styles that save all glass sliders.

Full list in the [release notes](https://github.com/zyromay/Winky/releases/tag/v1.1.3).

</details>

<details>
<summary><b>Formats and details</b></summary>
<br>

| Tool | What it does |
|---|---|
| **Compress** | Photos (JPG, PNG, WEBP, AVIF) and videos (MP4, MOV, WebM) with High / Medium / Low presets and a size estimate before you save. Keeps the file only if it got smaller. |
| **Download from link** | Paste a link, get MP4 video or MP3 audio (via yt-dlp). |
| **Remove background** | Transparent PNG with the BiRefNet-lite model, full image or subject only. Send it to Photoshop with an editable layer mask. |
| **Upscale** | ×2 or ×4 with the [WinkyUpscaler V2](https://github.com/zyromay/WinkyUpscaler-2) models (Fast / Detailed), up to 500 megapixels, on the GPU or the CPU. Compare the result with the original before and after. |
| **Convert** | Photos to PNG, JPG, WEBP, AVIF, GIF, BMP, TIFF, ICO (SVG, HEIC, RAW, PSD and more as input); videos to MP4, MOV, WebM. |

- **Settings → Appearance** has ready-made styles, your own colors and six sliders for the glass: Glass, Tint, Edge, Shadow, Corners and Gradient. **Reset look** brings the original back.
- **Settings → General** lets you change the shortcut and the screenshot key, enlarge the interface and turn on spoken feedback. The palette stays open across apps unless you enable **Hide when I switch away**.
- **Smart import (Beta)** is off by default. Select a web address in a supported app and press your shortcut to open the link panel. Winky reads the selection without changing your clipboard. Selected links take priority over files in Explorer, desktop files and visible images under the pointer. Press **F8** (you can change it) in Winky to select a screen area.
- **Settings → Community** controls usage sharing. On first use Winky shows its terms and privacy notice; accept to continue. Statistics are on by default: switch them off anytime here and select **Apply**.

</details>

<details>
<summary><b>Install and uninstall</b></summary>
<br>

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

</details>

<details>
<summary><b>Privacy: files stay on your PC, usage statistics are on by default and can be switched off</b></summary>
<br>

Photos, video processing and AI models stay on your PC. Link previews and downloads contact the relevant sites. Winky checks GitHub for updates. Online services receive your IP address.

When sharing is enabled, a random session code counts active copies every 30 seconds and expires after 90 seconds of inactivity. Winky reports tool, file type and count after saves. Only aggregate counters are public. Recent counts are grouped in five-minute totals for 30 days and overall totals are kept indefinitely. No file names or content are sent for statistics. [Privacy notice](https://getwinky.me/privacy.html) · [Contact](mailto:privacy@getwinky.me)

</details>

<details>
<summary><b>Build from source</b></summary>
<br>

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
| `Native/` | DirectX 12 engines for upscaling and background removal |
| `PhotoshopPlugin/` | UXP plugin that receives the background-removal result with its mask |
| `tools/` | Scripts used to export the BiRefNet model to ONNX |
| `docs/` | README artwork |

</details>

<p align="center">Winky is made by one person and will always be free and open source.<br>If it saves you time, leave a ⭐ or <a href="https://ko-fi.com/winkyupscale">buy me a coffee</a></p>

<p align="center">
  <a href="https://github.com/zyromay/Winky"><img src="https://getwinky.me/download/stars.svg?v=4" alt="Star history of Winky since launch" width="100%"></a>
</p>

<p align="center"><img src="docs/assets/winky/head-license.png" alt="License" width="100%"></p>

The source code is under the [MIT License](LICENSE). The [WinkyUpscaler V2](https://github.com/zyromay/WinkyUpscaler-2) models are under the [Apache License 2.0](Models/LICENSE-WinkyUpscaler.txt). Other models, libraries and external programs keep their own licenses: see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

See the [code signing policy](docs/CODE-SIGNING.md).
