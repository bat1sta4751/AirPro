# AirPro — High-Performance AirPlay Mirroring Receiver for Windows

**AirPro** is a native Windows (.NET 10 WPF + Direct3D 11 + Media Foundation + WASAPI) AirPlay screen mirroring and audio receiver built for smooth, low-latency iPhone-to-PC mirroring.

## Key Features
- **Auto-Connect & Exact Device Sizing**: Runs quietly in your Windows system tray; the moment your iPhone connects via AirPlay Screen Mirroring, the mirror window opens automatically sized to your iPhone's exact aspect ratio with zero black bars.
- **Instant Portrait ↔ Landscape Auto-Detection**: Rotating your iPhone dynamically resizes the mirror window around its center point while staying within your monitor bounds.
- **Auto-Close on Disconnect**: Stopping Screen Mirroring on your iPhone automatically closes the mirror window while keeping the AirPro server ready in the tray.
- **Smooth High-Bitrate Video**: Supports **H.265 (HEVC)** and **H.264**, up to **4K UHD** and **30 / 60 / 120 FPS** (ProMotion), backed by **Direct3D 11 Hardware Decoding** (`CODECAPI_AVLowLatencyMode`), **DXGI Flip-Model SwapChain** (`MaximumFrameLatency = 1`), and seamless FFmpeg fallback.
- **Real-Time Audio**: Low-latency Windows **WASAPI** audio output with AAC-ELD / AAC-LC / ALAC / PCM support and live iPhone volume sync.
- **System Tray & Polished Settings UI**:
  - Start with Windows (`HKCU\...\Run`)
  - One-click **Restart AirPlay Server**
  - Quality / Resolution presets (`720p`, `1080p`, `1440p`, `4K Ultra`, `Custom`), FPS (`30 / 60 / 120`), Codec (`HEVC / H.264`), VSync, Low-Latency, Window Scale %, Always on Top, Keep Display Awake
  - One-click **Audio Codecs & Dependencies** manager (Install / Repair / Uninstall SHA-256-verified FFmpeg audio codecs directly in **Settings → Audio**)
  - One-click **Windows Firewall** status check, rule setup/repair (Private & Domain profiles), and removal, plus live diagnostic telemetry/log viewer

## Installation (Recommended)

Download the latest release from [**GitHub Releases**](https://github.com/bat1sta4751/AirPro/releases):

- **Installer (`AirPro-Setup-1.1.0.exe`)**: Standard Windows setup wizard with Start Menu/Desktop shortcuts, optional autostart, optional SHA-256-verified FFmpeg audio codec download, Private/Domain Windows Firewall rules, and clean uninstaller.
- **Portable (`AirPro-1.1.0-win-x64-portable.zip`)**: Extract and run `AirPro.exe` with no installation. Because `portable.txt` is present beside `AirPro.exe`, all settings, logs, and downloaded codecs are stored locally inside `Data\`.

Verify your download against `SHA256SUMS.txt`:
```powershell
Get-FileHash .\AirPro-Setup-1.1.0.exe -Algorithm SHA256
Get-FileHash .\AirPro-1.1.0-win-x64-portable.zip -Algorithm SHA256
```

### Prerequisites
- **Windows 10 (1809+) / Windows 11 (x64)**
- **.NET 10 Desktop Runtime (x64)** — [Download from Microsoft](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
- **Optional (for AAC-ELD / ALAC audio & software HEVC fallback)**: Select the FFmpeg option in the installer, click **Install Codecs** in **Settings → Audio**, or place FFmpeg `avcodec-62.dll` + `avutil-60.dll` + `swresample-6.dll` (or 59/60/61) in the app folder, `libs\`, or `%AppData%\AirPro\libs\`.

## Quick Start
1. Launch **AirPro**.
2. Ensure your PC and iPhone are on the same **trusted local Wi-Fi network**.
3. If your iPhone doesn't see AirPro immediately, open **Settings → Server & Network → Allow in Firewall**.
4. On your iPhone, swipe down **Control Center → Screen Mirroring** and select your **AirPro** receiver name.

## Keyboard Shortcuts (Mirror Window)
| Shortcut | Action |
|---|---|
| `F11` or Double-Click | Toggle Fullscreen |
| `Esc` | Exit Fullscreen |
| `Ctrl + I` | Toggle Live Performance Stats (FPS / Bitrate / Dropped) |
| `M` | Mute / Unmute Audio |
| `R` | Manual 90° Rotation |
| `S` | Save Crisp PNG Screenshot |
| `T` | Toggle Always on Top |

## Project Layout
- `src\` — Solution source code (`AirPro.App`, `AirPro.Core`, `AirPro.Media`)
- `tests\` — Automated verification test suite (`AirPro.Tests`)
- `installer\` — Inno Setup 6 script (`AirPro.iss`)
- `.github\` — CI build/test workflow, Dependabot, and issue template

## Building from Source
```powershell
dotnet build AirPro.sln -c Release
dotnet run --project tests/AirPro.Tests/AirPro.Tests.csproj -c Release

# Publish portable single-file executable
dotnet publish src\AirPro.App\AirPro.App.csproj -c Release -r win-x64 -p:SelfContained=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o Release\Portable

# Compile Inno Setup installer (requires Inno Setup 6)
& "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" installer\AirPro.iss
```

## Security & Privacy
See [SECURITY.md](SECURITY.md) for the threat model, safe-usage guidelines, local key/log privacy notes, and how to privately report vulnerabilities.

## License
AirPro is licensed under the **GNU General Public License v3.0 (GPL-3.0)**. See [LICENSE](LICENSE) for the full text.

## Legal & Trademark Disclaimer
AirPro is an independent open-source project and is **not affiliated with, endorsed by, or sponsored by Apple Inc.** Apple, AirPlay, iPhone, iPad, Apple TV, and Bonjour are trademarks of Apple Inc., registered in the U.S. and other countries.
