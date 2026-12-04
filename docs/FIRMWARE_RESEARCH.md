# Firmware Research Findings (Lenovo Legion T5 28IMB05 / BIOS `O4NKT1EA`)

This document preserves the sanitized engineering research, both **failures** and **validated successes**, from characterizing `O4NKT1EA` on `90NC00JBUS` (`LENOVO 3717`, Intel Core i5-10400, B460).

## 1. Approaches Evaluated & Rejected
1. **Unsigned BIOS Menu-Unlock Flash Modification — `NO-GO`:**
   - Offline RSA-2048/SHA-256 verification of the AMI `FWCert` capsule signature proved that modifying the DXE volume (`Area[16]`, `Attr=0x20a = AMI_ROM_AREA_SIGNED`) invalidates the firmware signature. Zero firmware flashes were performed.
2. **Native `Ctrl + Z` Hidden Setup Hotkey — `BLOCKED ON STOCK HARDWARE`:**
   - Static disassembly of `O4NKT1EA` Setup DXE showed the hotkey gate reads ROM Hole #1 (`GUID 64709192-2f58-412a-9eb4-e54fb3bbcf0c`) payload `+0xFA` bit 24 (`0x01000000`). On stock `O4NKT1EA`, `+0xFA = 0x00006802` (bit 24 = `0`), so `Ctrl + Z` is never registered.
3. **OEM/Vendor Tuning Utilities (`Intel XTU`, `AMISCE/SCEWIN`, `MemTweakIt`) — `UNSUPPORTED / BLOCKED`:**
   - Intel XTU `7.14.2.66` fails on locked i5-10400/B460 under VBS (`BIOS unpatchable for undervolt protection`).
   - `O4NKT1EA` DXE contains zero `AMISCE`/`SCEWIN`/`HIIDB` runtime export interfaces, and AMI restricts `SCEWIN` under NDA.
4. **Realtime (No-Reboot) Memory Timing (`SaSetup +0x204`) — `LIVE_UNSUPPORTED`:**
   - `O4NKT1EA` IFR decodes `+0x204` (`Realtime Memory Timing = 0`) with help text *"allow performing realtime memory timing changes after MRC_DONE"*.
   - However, `O4NKT1EA` DXE/PEI contains zero `OC_MAILBOX`, `XtuSmi`, or `XtuDxe` runtime providers, and Intel XTU is unsupported on B460/i5-10400 under VBS. Public reference: [Intel XTU Feature Overview](https://www.intel.com/content/www/us/en/support/articles/000006636/processors.html).

## 2. Validated Persistent UEFI Variable Path (`SaSetup`)
- **IFR Decode:** Exact `O4NKT1EA` Setup IFR (`7,526` en-US HII strings) maps `SaSetup` (`GUID 72c5e28c-7783-43a1-8767-fad73fccafa4`, `540 B`, `NV|BS|RT`) memory timing fields (`+0x134` profile, `+0x010` `tCL`, `+0x024` firmware-populated running `tCLDefault`, etc.).
- **Variable Lock Audit (`NO LOCK ESTABLISHED`):** Disassembly of all 3 `O4NKT1EA` DXE PE modules co-referencing `EDKII_VARIABLE_LOCK_PROTOCOL` and `SaSetup` proved `RequestToLock` targets only `MemoryConfig`, `SaPegData`, `EPCBIOS`, `SOFTWAREGUARDSTATUS`, `SinitSvn`, and `S3MemoryVariable`, while all `SaSetup` callsites are `gRT->GetVariable`.
- **Standard OS API Reference:** [Microsoft `SetFirmwareEnvironmentVariableExW`](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-setfirmwareenvironmentvariableexw) (persistent NVRAM write; takes effect on next boot via MRC training).

## 3. Empirical Prototype Results (PowerShell Guarded Runner)
- **Baseline SPD & Trained State:** `2x8 GB` Samsung `M378A1K43DB2-CVF`, active `1329.0 MHz` (DDR4-2666, `1.20 V` configured), trained `19-19-19-43 2N`, `tRFC=467`, `tFAW=28`, `tRTP=10`, `tRRD_L=7`. SPD `tAAmin = 13.750 ns` (`CL18 = 13.50 ns` at `1333.3 MHz` is **below SPD minimum** — experimental overclock).
  - *Note on diagnostic discrepancies:* HWiNFO64 displayed `tRRD_S=18` and `tWR=21` on this Comet Lake IMC; these remain recorded as suspected reporting/derived-register discrepancies rather than copied into `SaSetup`.
- **Candidate A (Control, `+0x134: 0->1`):** Accepted by `SetFirmwareEnvironmentVariableExW`, clean POST, bit-for-bit persistence, `512 MiB` 2-pass integrity `0` errors.
- **Candidate B (`+0x134: 0->1`, `+0x010: 19->18`):** Accepted by `SetFirmwareEnvironmentVariableExW`, clean POST. Post-boot `SaSetup` differed from written Candidate B at **only 1 byte**: firmware updated `+0x024 (tCLDefault)` from `19 -> 18` (strong firmware-derived evidence of MRC training; independent live IMC controller readback remains distinct).
- **Post-Boot Validation (Provisional):**
  - `0` WHEA hardware error events since boot.
  - `2048 MiB` (`4x512 MiB`) 4-pass user-mode integrity test: `0` errors in `2.35 s` (**provisional only**, not proof of long-term stability).
  - Controlled 7-repetition pinned benchmark (Core 2, High priority, 2 warmups): Median `60.19 ns` (`IQR 1.41`, `StdDev 0.75 ns`), Stream Copy BW Median `24.45 GB/s` (`IQR 1.91`, `StdDev 1.10 GB/s`). Earlier 3-run unpinned baseline was `61.92 ns` / `22.94 GB/s` (different affinity/warmup methodology — no causal speedup claimed; theoretical CAS reduction is `0.75 ns`).
- **Recovery Caveat:** Physical CR2032 CMOS battery removal (behind the GPU on board `3717`) is **not proven** to clear SPI-backed NVRAM `SaSetup` or guarantee no-POST recovery.
