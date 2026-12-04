# Supported Hardware & Capability Matrix

## Profile: `lenovo-legion-t5-28imb05-o4nkt1ea-v1`
- **System Model:** Lenovo Legion T5 28IMB05 (`90NC00JBUS`)
- **Baseboard:** `LENOVO 3717` (Intel B460)
- **BIOS Version:** `O4NKT1EA` (signed stock OEM release)
- **CPU:** Intel Core i5-10400 (6C/12T, official DDR4-2666 cap)
- **Qualified DIMMs (for write planning):** `2x8 GB` Samsung `M378A1K43DB2-CVF` (DDR4-2933 rated, configured `2666 MT/s` @ `1.20 V`)
- **UEFI Variable:** `SaSetup` (`GUID {72c5e28c-7783-43a1-8767-fad73fccafa4}`, `540 B`, `attrs=0x7 [NV|BS|RT]`)
- **Live Runtime (No-Reboot) Mode:** **UNAVAILABLE (`LIVE_UNSUPPORTED`)**

## Field Capability Matrix
| Field | Offset | Width | Writable | Live (No-Reboot) | Persistent (Next Boot) | Allowed Range | SPD Safe Min | Compiled EXE Test Level |
|---|---|---|---|---|---|---|---|---|
| `memory_profile` | `+0x134` | 1B | Yes (qualified DIMMs) | No | Yes | `0..1` | `0` | `LIVE_READ_ONLY` *(PowerShell prototype verified write+boot; compiled EXE write disabled in alpha)* |
| `tCL` | `+0x010` | 1B | Yes (experimental opt-in for `18`) | No | Yes | `18..22` | `19` (`13.75 ns`) | `LIVE_READ_ONLY` *(PowerShell prototype verified write+boot; compiled EXE write disabled in alpha)* |
| `tCL_firmware_mirror` | `+0x024` | 1B | No (firmware-owned) | No | Read-only mirror | `0..31` | — | `LIVE_READ_ONLY` |
| `tRCD_tRP`, `tRAS`, `tCWL`, `tFAW`, `tRFC`, `tREFI`, `tRRD_L/S`, `tRTP`, `tWR`, `tWTR_L/S`, `NMode` | `+0x011..+0x023` | 1–2B | Read-only | No | Read-only | IFR bounds | JEDEC 2666 | `LIVE_READ_ONLY` |
| `memory_ratio` | `+0x00E` | 1B | Read-only (fixed `10` = `2666 MT/s`) | No | Read-only | `10` | `10` | `LIVE_READ_ONLY` |
| `memory_voltage_mv` | `+0x003` | 2B | Read-only (fixed `1200 mV`) | No | Read-only | `1200` | `1200` | `LIVE_READ_ONLY` |
| `realtime_memory_timing` | `+0x204` | 1B | Read-only (`0`) | No | Read-only | `0..1` | `0` | `LIVE_READ_ONLY` |

*All other hardware returns `UNSUPPORTED_PROFILE` (inventory only).*
