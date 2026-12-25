# Winky · Third-party notices

Winky runs entirely on your PC. It is built on the projects below. Thank you to their authors.
This file is copied next to `Winky.exe`. The same list is in **Settings → About & credits**.

## AI models

| Component | Used for | Copyright | License |
|---|---|---|---|
| **BiRefNet Lite (General)**, re-exported to ONNX with FP16 weights | Remove background | © 2024 Zheng Peng et al. | MIT · https://github.com/ZhengPeng7/BiRefNet |
| **WinkyUpscaler V2** (`WinkyUpscaler-Fast_x4.onnx`, `WinkyUpscaler-Fast_x4_fp16.onnx`, `WinkyUpscaler-Detailed_x4.onnx`, `WinkyUpscaler-Detailed_x4_fp16.onnx`) | Upscaling | Made by the Winky team (WinkyNet architecture) | © 2026 Winky contributors · Apache License 2.0 (`Models/LICENSE-WinkyUpscaler.txt`) |

## Libraries shipped with Winky

| Component | Used for | Copyright | License |
|---|---|---|---|
| **ONNX Runtime** 1.24.4 | Running the AI models | © Microsoft Corporation | MIT · https://github.com/microsoft/onnxruntime |
| **DirectML** 1.15.4 | GPU acceleration (DirectX 12) | © Microsoft Corporation | Microsoft DirectML license · https://github.com/microsoft/DirectML |
| **SharpVectors.Wpf** 1.8.6 | Reading SVG files in Convert | © Elinam LLC | BSD 3-Clause · https://github.com/ElinamLLC/SharpVectors |
| **.NET 9, WPF, Windows Forms** | App framework | © .NET Foundation and contributors | MIT · https://github.com/dotnet |

## External programs (not bundled: the setup can download them from the official builds)

| Program | Used for | License |
|---|---|---|
| **FFmpeg** and **ffprobe** (gyan.dev "essentials" build, verified by SHA-256) | Video, WebP, AVIF and PNG encoding; reading video info | GPL 3 for this build · https://ffmpeg.org/legal.html · https://www.gyan.dev/ffmpeg/builds/ |
| **yt-dlp** (official release, verified by SHA-256) | Download from link | The Unlicense · https://github.com/yt-dlp/yt-dlp |

## Sample photos

| Photo | Used for | License |
|---|---|---|
| **Baita Segantini** by Fabrizio Lunardi | Quick tour sample (`Assets/sample-photo.jpg`) | CC0 1.0 |
| **Close up eye** by Liam Welch | What's new (`Assets/news-before.jpg`, `Assets/news-after.jpg`) | CC0 1.0 |

## Typefaces

| Typeface | Used for | License |
|---|---|---|
| **Space Grotesk** © Florian Karsten | Winky wordmark | SIL Open Font License 1.1 · https://github.com/floriankarsten/space-grotesk |
| **Segoe UI** © Microsoft | Interface text (system font, not bundled) | Part of Windows |

## Trademarks

Adobe and Photoshop are trademarks of Adobe Inc. Windows, DirectX and DirectML are trademarks of Microsoft Corporation. Winky is not affiliated with or endorsed by them.
