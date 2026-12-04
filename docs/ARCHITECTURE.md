# Architecture

## Layered Design
`UEFI-Memory-Timings-Tuner` uses a single shared C# / .NET 10 LTS core (`UEFIMemoryTuner.Core`) consumed by both the CLI and local stdio MCP server (`UEFIMemoryTuner.Cli`).

```
+-------------------------------------------------------------+
|  CLI Commands (detect/inspect/plan/apply/verify/rollback)   |
|  Local Stdio MCP Server (JSON-RPC 2.0, logs -> stderr)      |
+-----------------------------+-------------------------------+
                              |
                              v
+-------------------------------------------------------------+
|  TuningEngine (UEFIMemoryTuner.Core)                        |
|  - ProfileRegistry (immutable versioned hardware profiles)  |
|  - OwnerApprovalToken (HMAC-SHA256 local owner consent)     |
|  - Stale-state SHA-256 guard & process mutex                |
|  - Same-device backup + transaction journal                 |
|  - Post-boot firmware-owned mirror normalization            |
+--------------+-------------------------------+--------------+
               |                               |
               v                               v
+-----------------------------+  +----------------------------+
| IRuntimeTimingBackend       |  | IPersistentFirmwareBackend |
| (Volatile / No-Reboot)      |  | (Win32 UEFI NVRAM API)     |
| Default: NullRuntimeBackend |  | Takes effect on next boot  |
| -> LIVE_UNSUPPORTED         |  | via firmware MRC training  |
+-----------------------------+  +----------------------------+
```

## Realtime-First Separation
- `IRuntimeTimingBackend` and `IPersistentFirmwareBackend` are strictly separated.
- Capability detection reports `LIVE`, `HYBRID`, or `PERSISTENT` per exact hardware/firmware/field.
- When `noRebootOnly` is requested and no qualified runtime provider exists, the engine returns `LIVE_UNSUPPORTED` rather than silently falling back to a reboot-required persistent write.
- A runtime provider is only considered qualified if it proves synchronized hardware transition, independent live IMC readback within the same boot session, reversibility, and integrity validation.

## Transaction & Approval Lifecycle
1. **Plan (`plan_tuning`):** Validates hardware identity, DIMM qualification, variable length/attributes, writable allowlist, range bounds, and SPD safety bounds. Produces a `TuningPlan` with semantic diff, byte diff, and SHA-256 hashes.
2. **Owner Consent (`OwnerApprovalToken`):** Bound via HMAC-SHA256 (using a local key file) to `PlanId`, `ProfileId`, `ExpectedBaselineSha256`, `TargetSha256`, `ExperimentalOutOfSpdOptIn`, `MaintenanceWindowConfirmed`, `PhysicalRecoveryRiskAccepted`, and `ExpiresUtc`.
3. **Apply (`apply_approved_plan`):** Defaults to `dryRun=true`. Enforces mutex lock, HMAC verification, expiry, live stale-state SHA-256 match, durable pre-write backup, single-attempt write, and immediate exact readback.
4. **Verify & Rollback:** `verify_tuning` records post-boot firmware-owned mirror updates (e.g., `SaSetup +0x024`). `plan_rollback` binds to the same-device journal backup, validates backup SHA-256, and includes expected firmware-owned mirror offsets in the restore diff.
