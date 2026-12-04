# Recovery & Safety

## Physical Recovery Caveat
**A Windows executable cannot repair a failed POST.** If an unstable memory timing causes a no-POST condition:
- Clearing CMOS via CR2032 battery removal or Clear CMOS jumper is a standard OEM recovery procedure, **but on Lenovo board `3717` (`90NC00JBUS`), CR2032 removal is NOT proven to clear SPI-backed UEFI NVRAM variables (`SaSetup`) or guarantee recovery from bad memory training.**
- Ensure physical access to the desktop chassis (and GPU removal access if the CR2032 battery sits behind the GPU) before any persistent timing change.

## Maintenance Window & Service Quiescence
- Before any reboot-required write, cleanly stop stateful workloads (databases, WSL2 daemons, mining/pool services) so a reboot or instability cannot corrupt application state.
- `UEFI Memory Tuner` never automatically stops services or initiates reboots.

## Backups, Journals & Rollback
- Before any write, the engine saves a same-device binary baseline backup and records its SHA-256 and device fingerprint in `%LOCALAPPDATA%\UEFIMemoryTuner\journal.json`.
- Rollback validates the device fingerprint, backup SHA-256, and live variable state (accounting for known firmware-owned mirror bytes such as `SaSetup +0x024`).
- If backup or journal corruption is detected, rollback fails closed.
