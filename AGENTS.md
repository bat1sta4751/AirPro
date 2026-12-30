# AirPro — Workspace Rules

Native Windows (`.NET 10 WPF` + Direct3D 11 + Media Foundation + WASAPI) AirPlay screen mirroring and audio receiver licensed under **GPL-3.0**.

## Orientation
- Read `README.md`, `SECURITY.md`, and `AirPro.sln` before making changes.
- Use `.agents/skills/code-review/SKILL.md` for code reviews and PR audits.

## Verification Commands
```powershell
dotnet restore AirPro.sln
dotnet build AirPro.sln -c Release --no-restore
dotnet run --project tests/AirPro.Tests/AirPro.Tests.csproj -c Release --no-build
dotnet list AirPro.sln package --vulnerable --include-transitive
```

## Rules
- Preserve **GPL-3.0** license consistency.
- Follow `SECURITY.md` notes on local key/log privacy and Windows Firewall profile scoping (Private & Domain).
- Never commit build outputs (`bin/`, `obj/`, `dist/`), secrets, or hardcoded local machine paths.
- **Local Handoff (Private / Never Commit):** If a local `HANDOFF.md` exists in the repo root (git-excluded via `.git/info/exclude`), keep it updated after major code changes, PR merges, or releases — and **never** stage or commit `HANDOFF.md` to this public repository.
