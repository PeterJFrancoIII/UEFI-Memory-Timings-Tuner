# Compiled Backend Hardware Qualification Plan (WO10)

Prior PowerShell prototype testing on `lenovo-legion-t5-28imb05-o4nkt1ea-v1` does **not** qualify the compiled C# binary's write/rollback path. Therefore, `v0.1.0-alpha.2` ships with compiled writes unconditionally disabled (`COMPILED_WRITE_DISABLED_ALPHA`).

## Minimal Acceptance Sequence for a Future Writable Release
Qualification applies strictly to exact profile `lenovo-legion-t5-28imb05-o4nkt1ea-v1` (`90NC00JBUS` / `LENOVO 3717` / `O4NKT1EA` / `2x8 GB M378A1K43DB2-CVF`) under a separate, explicitly operator-authorized maintenance window:

1. **Prerequisites:** Physical operator presence at chassis, acceptance of unproven board `3717` no-POST recovery risk, cleanly quiesced production workloads (e.g., WSL2/pool services), and verified external baseline backup.
2. **Read-Only & Dry-Run Gate:** Run `UEFIMemoryTuner.exe detect`, `capabilities`, `inspect`, `plan --no-reboot` (`LIVE_UNSUPPORTED`), and `apply --dry-run` (0 writes).
3. **Profile-Only Control Write (`memory_profile: 0 -> 1`):**
   - Mint local HMAC-signed `OwnerApprovalToken`, execute single-attempt compiled `SetFirmwareEnvironmentVariableExW` write, verify immediate exact SHA-256 readback, and confirm same-device backup + `journal.json` creation.
   - Coordinated physical reboot → verify clean POST, post-boot `verify` readback, `0` WHEA errors, and safe user-mode integrity test.
4. **Compiled Rollback Verification (`plan_rollback` → `rollback_approved_plan`):**
   - Stage rollback against observed post-boot state (including any firmware-owned mirror bytes such as `+0x024`), execute single-attempt rollback write, verify immediate readback matches exact saved baseline SHA-256, reboot, and confirm full restoration.
5. **Release Gate:** Only after steps 1–4 pass on real hardware with zero errors and verified rollback may the compiled write path be promoted from `LIVE_READ_ONLY` to `LIVE_WRITE_ROLLBACK` in `docs/SUPPORTED_HARDWARE.md`.
