# Profile Authoring Guide

Hardware profiles are immutable, versioned definitions in `src/UEFIMemoryTuner.Core/Profiles/ProfileRegistry.cs`.

## Required Qualification Steps for a New Profile
1. **Exact Identity Binding:** Record exact `SystemModel`, `BaseboardProduct`, `BiosVersion`, and `RequiredDimmPartForWrite`.
2. **Exact Version-Matched IFR Decode:** Extract the Setup IFR from the exact installed BIOS version to verify variable name, GUID, byte length, attributes, field offsets, widths, legal values, and firmware-owned mirror offsets.
3. **Variable-Lock Audit:** Verify via static DXE analysis whether `EDKII_VARIABLE_LOCK_PROTOCOL` or `VariablePolicy` locks the target variable.
4. **SPD & Trained Baseline:** Capture both DIMM SPD tables and trained IMC timings before marking any field writable.
5. **Control Test Before Tuning:** Qualify a profile-only control write (`Default -> Custom` with unchanged timings) before qualifying any timing tightening.
6. **Conservative Defaults:** Keep frequency, voltage, and unqualified secondary timings read-only until independently qualified.
