<p align="center">
  <img src="Assets/Brand/winky-gloss-icon-512.png" width="96" alt="Winky icon">
</p>

<h1 align="center">Winky</h1>
<p align="center"><b>In a blink.</b> Photo and video tools for Windows, one shortcut away.</p>

Press **Ctrl + Shift + Space** anywhere and a small palette opens next to your pointer. Drop files on it, pick a tool, save. Everything runs on your PC: no account, no upload, no API.

| Tool | What it does |
|---|---|
| **Compress** | Photos (JPG, PNG, WEBP, AVIF) and videos (MP4, MOV, WebM) with High / Medium / Low presets and a size estimate before you save. Keeps the file only if it got smaller. |
| **Download from link** | Paste a link, get MP4 video or MP3 audio (via yt-dlp). |
| **Remove background** | Transparent PNG with the BiRefNet-lite model, full image or subject only. Copy to Photoshop with an editable layer mask. |
| **Upscale** | ×2 or ×4 with the WinkyUpscaler models (Fast / Detailed), on the GPU through DirectML or on the CPU. |
| **Convert** | Photos to PNG, JPG, WEBP, AVIF, GIF, BMP, TIFF, ICO (SVG, HEIC, RAW, PSD and more as input); videos to MP4, MOV, WebM. |

Several files at once, mixed photos and videos, styles and glass effects you can tune in Settings, and a quick tour on first launch.

## Install

1. Download `Winky-Setup-<version>.exe` from **Releases**.
2. Windows SmartScreen may warn you because the setup isn't code-signed yet: click **More info → Run anyway**.
3. Pick your shortcut and options. The setup installs Winky for your user only (no admin rights) into `%LOCALAPPDATA%\Programs\Winky` and can download FFmpeg and yt-dlp from their official builds, verified by SHA-256.
4. At the end Winky opens with a short interactive tour.

### Photoshop plugin

To send a Remove background result to Photoshop as a layer with an editable mask, double-click `Winky-Photoshop.ccx` in the install folder and open **Plugins → Winky** in Photoshop 25 or later. See [PhotoshopPlugin/README.md](PhotoshopPlugin/README.md).

### Uninstall

Uninstall from **Settings → Apps → Winky** or with `Winky-Uninstall.exe` in the install folder. Your settings stay in `%LOCALAPPDATA%\Winky`.

### Requirements

- Windows 10 or 11, 64-bit. The setup includes .NET, nothing else to install.
- Any DirectX 12 GPU for fast AI tools (it falls back to the CPU automatically).
- FFmpeg for video, WebP, AVIF and compressed PNG; yt-dlp for Download from link. The setup can install both.

## Build from source

Needs the [.NET 9 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet build -c Release                                   # the app, in bin\Release\net9.0-windows
powershell -ExecutionPolicy Bypass -File .\build-release.ps1   # the setup, in release\
```

`build-release.ps1` publishes a self-contained build, packs it into `Winky-Setup-<version>.exe` and checks the package.

| Folder | Contents |
|---|---|
| `src/` | Windows app (WPF): palette, panels, settings, tour |
| `Core/` | Shared engines: upscaling, background removal, ONNX session, link download |
| `Setup/` | Setup and uninstaller (.NET Framework 4.8, ships with Windows) |
| `Models/` | ONNX models |
| `PhotoshopPlugin/` | UXP plugin that receives the background-removal result with its mask |
| `tools/` | Scripts used to export the BiRefNet model to ONNX |

The internal project and executable are still called `LucaUtils`; the product name is Winky.

## License

Winky is released under the [MIT License](LICENSE). Models, libraries and external programs keep their own licenses: see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
