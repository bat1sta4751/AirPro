---
name: code-review
description: >-
  Review local changes, commits, or pull requests in AirPro (.NET 10 WPF +
  Direct3D 11 + Media Foundation + WASAPI AirPlay receiver). Use whenever the
  user asks for a code review, PR review, protocol/media audit, or pre-release
  check.
---

# AirPro Code Review

## 1. Gather Scope
- Local changes: `git status -sb` and `git diff` (plus `git diff --cached` if staged).
- GitHub PR: `gh pr view <NUMBER> --json title,body,files,statusCheckRollup` and `gh pr diff <NUMBER>`.

## 2. Project-Specific Checks
- **AirPlay / RAOP protocol:** Verify mDNS/Bonjour TXT records and `GET /info` plist stay consistent (e.g., `flags`, `pw=false`/`pw=true` matching `PinMode`).
- **Media & graphics lifetimes:** Audit Direct3D 11, DXGI Flip-Model SwapChain (`MaximumFrameLatency = 1`), Media Foundation, FFmpeg fallback, and WASAPI (`WasapiPlayer`) disposal, thread safety, and low-latency paths.
- **WPF UI thread:** Keep networking, decoding, audio I/O, and file logging off the UI thread; handle portrait/landscape resize & disconnect cleanup cleanly.
- **Security & hygiene:** Respect `SECURITY.md` (local key/log privacy, Private/Domain firewall rules), no secrets, no hardcoded local paths, no committed build outputs, and GPL-3.0 consistency.

## 3. Verify
```powershell
dotnet restore AirPro.sln
dotnet build AirPro.sln -c Release --no-restore
dotnet run --project tests/AirPro.Tests/AirPro.Tests.csproj -c Release --no-build
dotnet list AirPro.sln package --vulnerable --include-transitive
```
Report exact pass/fail evidence.

## 4. Output Format
Rank findings **Critical / High / Medium / Low** with file path, line number, impact, and concrete fix, followed by a verdict (**Approve / Request Changes / Needs Follow-up**).
