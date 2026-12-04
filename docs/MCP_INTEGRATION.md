# MCP Agent Integration

`UEFIMemoryTuner.exe mcp` exposes a conformant local stdio **JSON-RPC 2.0 Model Context Protocol (MCP)** server. All diagnostic logs are written strictly to `stderr`; `stdout` carries only JSON-RPC frames.

## Example Agent Configuration
```json
{
  "mcpServers": {
    "uefi-memory-tuner": {
      "command": "UEFIMemoryTuner.exe",
      "args": ["mcp"]
    }
  }
}
```

## Available Tools (9)
| Tool | Mutating? | Description |
|---|---|---|
| `detect_hardware` | Read-only | Detect system identity and matched profile (`UNSUPPORTED_PROFILE` if unknown) |
| `get_memory_timings` | Read-only | Read requested & firmware-derived UEFI timings (separates independent IMC readback) |
| `get_tuning_capabilities` | Read-only | Report `LIVE` vs `PERSISTENT` support, writable fields, SPD bounds, qualification level |
| `plan_tuning` | Read-only | Stage semantic/byte diff & hashes; supports `noRebootOnly=true` (`LIVE_UNSUPPORTED` if unavailable) |
| `apply_approved_plan` | Guarded | Requires HMAC-signed local owner approval token (`dryRun` defaults to `true`) |
| `verify_tuning` | Read-only | Verify post-boot UEFI variable state & firmware-owned mirror normalization |
| `run_integrity_test` | Read-only | Bounded 4-pass user-mode memory integrity check (`64..2048` MiB, <=50% free RAM; provisional only) |
| `run_benchmark` | Read-only | Run affinity-pinned warmup + N-rep latency and stream copy BW benchmark |
| `plan_rollback` | Read-only | Stage exact same-device rollback from local backup & journal |
| `rollback_approved_plan` | Guarded | Apply staged rollback with signed local owner approval (`dryRun` defaults to `true`) |

## Approval & Bounded Optimization Sessions
- Approval tokens are HMAC-SHA256 signed with a local machine secret and bind `planId`, `profileId`, `expectedBaselineSha256`, `targetSha256`, `experimentalOutOfSpdOptIn`, `maintenanceWindowConfirmed`, `physicalRecoveryRiskAccepted`, and `expiresUtc`.
- An MCP client **cannot forge or mint** valid approval tokens via tool arguments.
- No shell execution, raw offset writes, or network listeners are exposed.
