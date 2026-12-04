# UEFI Memory Tuner

> **Status: `v0.1.0-alpha.2` (Read-Only / Dry-Run Alpha, Unsigned Windows x64 Binary)**  
> Guarded, profile-driven UEFI memory timing inspection, planning, verification, benchmarking, and local stdio **MCP (Model Context Protocol)** server for OEM desktops with hidden UEFI Setup forms.

## Overview
Many OEM desktops (such as the Lenovo Legion T5 28IMB05 / B460) ship Intel Reference Code UEFI Setup variables (`SaSetup`) whose memory timing fields are hidden from the `F1` Setup UI. **UEFI Memory Tuner** provides a strict, auditable, non-bypassing engineering workflow built on standard OS UEFI APIs (`GetFirmwareEnvironmentVariableExW` / `SetFirmwareEnvironmentVariableExW`) — with **zero** BIOS flashing, **zero** unsigned kernel drivers, **zero** security weakening, and **zero** arbitrary offset writes.

### Key Safety Guarantees
- **Immutable Versioned Profiles:** Unknown hardware returns `UNSUPPORTED_PROFILE` (read-only inventory only).
- **Dry-Run Default & HMAC-Signed Local Owner Approvals:** No agent or MCP client can mint or forge an approval token.
- **Realtime-First Separation (`IRuntimeTimingBackend` vs `IPersistentFirmwareBackend`):** Never silently falls back from a no-reboot live request to a persistent reboot-required write (`--no-reboot` returns `LIVE_UNSUPPORTED` when no qualified live runtime provider exists).
- **Compiled Alpha Write Gate:** In `v0.1.0-alpha.2`, the compiled `UEFIMemoryTuner.exe` ships with writes disabled (`COMPILED_WRITE_DISABLED_ALPHA`) until the compiled binary write/rollback path is separately hardware-qualified.
- **Strict Provenance Separation:** Always distinguishes *requested* UEFI values, *firmware-derived* post-boot mirror bytes, and *independently observed* IMC timings.

## Quickstart (Windows x64)
```powershell
# 1. Detect hardware and matched profile
.\UEFIMemoryTuner.exe detect

# 2. Inspect capability matrix (live vs persistent, writable fields, SPD bounds)
.\UEFIMemoryTuner.exe capabilities

# 3. Read current UEFI SaSetup timings (run from elevated Administrator prompt)
.\UEFIMemoryTuner.exe inspect

# 4. Stage a dry-run tuning plan to a file (never mutates hardware)
.\UEFIMemoryTuner.exe plan memory_profile=1 tCL=18 --out plan.json

# 5. Authorize interactively at a physical console (optional for dry-run verification)
.\UEFIMemoryTuner.exe authorize --plan-file plan.json --out approval.json --confirm-maintenance --accept-recovery-risk --accept-experimental-spd
.\UEFIMemoryTuner.exe apply --plan-file plan.json --approval-file approval.json --dry-run

# 6. Run affinity-pinned 7-repetition memory benchmark
.\UEFIMemoryTuner.exe benchmark

# 7. Start local stdio MCP server (logs to stderr only)
.\UEFIMemoryTuner.exe mcp
```

## Documentation
- [Architecture](docs/ARCHITECTURE.md)
- [Supported Hardware & Capability Matrix](docs/SUPPORTED_HARDWARE.md)
- [Firmware Research Findings (Lenovo Legion T5 28IMB05 / O4NKT1EA)](docs/FIRMWARE_RESEARCH.md)
- [Recovery & Safety](docs/RECOVERY_AND_SAFETY.md)
- [Profile Authoring Guide](docs/PROFILE_AUTHORING.md)
- [MCP Agent Integration](docs/MCP_INTEGRATION.md)
- [Security Policy](SECURITY.md)

## License
MIT — see [LICENSE](LICENSE).
