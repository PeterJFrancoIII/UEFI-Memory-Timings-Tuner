# Security Policy

## Core Security Principles
1. **No Access-Control Circumvention:** `UEFI Memory Tuner` uses only documented, standard OS APIs (`GetFirmwareEnvironmentVariableExW` / `SetFirmwareEnvironmentVariableExW` with `SeSystemEnvironmentPrivilege`). If firmware rejects a write (e.g., via `EDKII_VARIABLE_LOCK_PROTOCOL` or SMM variable policy), the tool halts immediately with zero bypass attempts and zero automatic retries.
2. **No Unsigned or Vulnerable Kernel Drivers:** No raw physical memory (`\Device\PhysicalMemory`), PCI config-space, or `MCHBAR` register pokes.
3. **No OS Security Weakening:** Never disable Secure Boot, VBS, HVCI, TPM, or BitLocker to use this tool.
4. **No Arbitrary Offset or Variable Writes:** Only explicitly qualified, range-bounded fields in a versioned hardware profile can be planned.
5. **No Network Listener / No Shell Execution in MCP Mode:** MCP mode runs strictly over local stdio (JSON-RPC 2.0) and exposes only typed memory-tuning tools.
6. **Unsigned Prerelease Disclosure:** `v0.1.0-alpha.1` binaries built via GitHub Actions are **unsigned**. Verify `SHA256SUMS.txt` against the GitHub Actions build log before running. Never disable Windows Defender or SmartScreen globally.

## Reporting a Vulnerability
Please open a GitHub Security Advisory on `PeterJFrancoIII/UEFI-Memory-Timings-Tuner`. Do not include UEFI variable dumps, serial numbers, or credentials in public issues.
