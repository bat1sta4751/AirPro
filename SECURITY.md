# Security Policy

## Supported Versions

| Version | Supported          |
| ------- | ------------------ |
| 1.1.x   | :white_check_mark: |
| 1.0.x   | :white_check_mark: |
| < 1.0   | :x:                |

## Reporting a Vulnerability

Please **do not** open a public GitHub issue for security vulnerabilities.

Instead, report vulnerabilities privately using **GitHub Security Advisories**:
- https://github.com/bat1sta4751/AirPro/security/advisories/new

Please include:
- A clear description of the issue and its potential impact.
- Step-by-step reproduction instructions or a minimal proof-of-concept.
- The AirPro version and Windows / .NET runtime version affected.

You can expect an initial acknowledgment within **72 hours** and a status update as a fix is prepared and released.

---

## Threat Model & Safe Usage

AirPro is designed strictly for **trusted local Wi-Fi / LAN networks** (such as your home or private office network):

- **Network Exposure**: AirPro binds RTSP (`7000/TCP`), Mirror Video (`7100/TCP`), Audio (`6000-6001/UDP`), Timing (`6002/UDP`), and mDNS (`5353/UDP`) on local interfaces. Windows Firewall rules created by AirPro's installer and Settings UI are restricted to **Private** and **Domain** network profiles — never Public networks.
- **Stream Binding & Bounds**: Incoming mirror video TCP connections are validated against the active RTSP session's peer IP address, RTSP headers/bodies and Binary Plist (`bplist00`) payloads are strictly size- and depth-bounded, and concurrent RTSP connections are capped.
- **Encryption**: AirPlay pairing and media streams use per-session X25519 ECDH, Ed25519 identity keys, FairPlay SAP v3, and AES-128-CTR / AES-128-CBC decryption, with session keys zeroed on disconnect.
- **No Background Telemetry**: AirPro makes **zero** background outbound internet connections, analytics calls, or automatic update checks. The **only** outbound HTTPS connection is an optional, strictly user-triggered FFmpeg codec download from [`BtbN/FFmpeg-Builds`](https://github.com/BtbN/FFmpeg-Builds) (during setup or from **Settings → Audio → Codecs**), which is SHA-256 verified against `checksums.sha256` and extracts only `avcodec-*.dll`, `avutil-*.dll`, `swresample-*.dll`, and license text.
- **Optional Native DLLs**: If you install or place FFmpeg (`avcodec-*.dll` / `avutil-*.dll` / `swresample-*.dll`) or Bonjour (`dnssd.dll`) DLLs on your system, AirPro loads them only from the application directory, `libs\`, `%AppData%\AirPro\libs\` (or `Data\libs\` in portable mode), `System32`, or `Program Files` — never from arbitrary working directories.

### Protecting Your Local Secrets & Privacy

- `settings.json` (stored in `%AppData%\AirPro\` or `Data\` in portable mode) contains your locally generated `Ed25519SeedBase64` identity seed, MAC address, and device UUID. **Never share `settings.json` publicly.**
- `airpro.log` may contain your local PC hostname, LAN IP addresses, and connected device names. **Redact personal details before sharing logs in bug reports.**

### Verifying Release Downloads

Always verify downloaded binaries from [GitHub Releases](https://github.com/bat1sta4751/AirPro/releases) against the published `SHA256SUMS.txt` file:

```powershell
Get-FileHash .\AirPro-Setup-1.1.0.exe -Algorithm SHA256
Get-FileHash .\AirPro-1.1.0-win-x64-portable.zip -Algorithm SHA256
```
