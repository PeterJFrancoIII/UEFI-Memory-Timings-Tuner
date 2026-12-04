namespace UEFIMemoryTuner.Core.Profiles;

public static class ProfileRegistry
{
    public const string LegionT5O4NKT1EAId = "lenovo-legion-t5-28imb05-o4nkt1ea-v1";

    private static readonly IReadOnlyList<HardwareProfile> Profiles =
    [
        new HardwareProfile(
            ProfileId: LegionT5O4NKT1EAId,
            Version: "1.0.0",
            DisplayName: "Lenovo Legion T5 28IMB05 (90NC00JBUS / Board 3717 / BIOS O4NKT1EA / i5-10400 / B460)",
            SystemModel: "90NC00JBUS",
            BaseboardProduct: "3717",
            BiosVersion: "O4NKT1EA",
            RequiredDimmPartForWrite: "M378A1K43DB2-CVF",
            VariableName: "SaSetup",
            VariableGuid: "{72c5e28c-7783-43a1-8767-fad73fccafa4}",
            ExpectedLengthBytes: 540,
            ExpectedAttributes: 0x7, // NV | BS | RT
            SupportedMode: ExecutionMode.PERSISTENT,
            LiveRuntimeSupported: false,
            LiveRuntimeReason: "No qualified runtime (no-reboot) timing interface exists on B460/i5-10400/O4NKT1EA. SaSetup +0x204 (Realtime Memory Timing) is 0 (Disabled) and O4NKT1EA exposes no OC_MAILBOX/XtuSmi runtime provider; Intel XTU is unsupported under VBS/B460.",
            Fields: new Dictionary<string, TimingFieldSpec>(StringComparer.OrdinalIgnoreCase)
            {
                ["memory_profile"] = new("memory_profile", 0x134, 1, 0, 1, 0, true, false, null, null, "enum(0=Default,1=Custom)", "DIMM timing profile selector", TestQualificationLevel.LIVE_READ_ONLY),
                ["tCL"] = new("tCL", 0x010, 1, 18, 22, 19, true, false, 0x024, null, "tCK", "CAS Latency (18 is below SPD 13.75ns tAAmin at 2666 MT/s; experimental opt-in required)", TestQualificationLevel.LIVE_READ_ONLY),
                ["tCL_firmware_mirror"] = new("tCL_firmware_mirror", 0x024, 1, 0, 31, null, false, true, null, 0x010, "tCK", "Firmware-populated running tCLDefault mirror updated by O4NKT1EA on boot", TestQualificationLevel.LIVE_READ_ONLY),
                ["tRCD_tRP"] = new("tRCD_tRP", 0x016, 1, 10, 63, 19, false, false, 0x02A, null, "tCK", "RAS to CAS / Row Precharge (read-only until separately qualified)", TestQualificationLevel.LIVE_READ_ONLY),
                ["tRAS"] = new("tRAS", 0x014, 2, 0, 90, 43, false, false, 0x028, null, "tCK", "Row Active Time (read-only until separately qualified)", TestQualificationLevel.LIVE_READ_ONLY),
                ["tCWL"] = new("tCWL", 0x011, 1, 0, 20, 18, false, false, 0x025, null, "tCK", "CAS Write Latency (read-only)", TestQualificationLevel.LIVE_READ_ONLY),
                ["tFAW"] = new("tFAW", 0x012, 2, 0, 127, 28, false, false, 0x026, null, "tCK", "Four Activate Window (read-only)", TestQualificationLevel.LIVE_READ_ONLY),
                ["tRFC"] = new("tRFC", 0x019, 2, 0, 1023, 467, false, false, 0x02D, null, "tCK", "Refresh Recovery Delay (read-only)", TestQualificationLevel.LIVE_READ_ONLY),
                ["tREFI"] = new("tREFI", 0x017, 2, 0, 65535, 10400, false, false, 0x02B, null, "tCK", "Refresh Interval (read-only)", TestQualificationLevel.LIVE_READ_ONLY),
                ["tRRD_L"] = new("tRRD_L", 0x01C, 1, 0, 31, 7, false, false, 0x030, null, "tCK", "Row-to-Row Delay Same Bank Group (read-only)", TestQualificationLevel.LIVE_READ_ONLY),
                ["tRRD_S"] = new("tRRD_S", 0x01D, 1, 0, 31, 4, false, false, 0x031, null, "tCK", "Row-to-Row Delay Different Bank Group (read-only)", TestQualificationLevel.LIVE_READ_ONLY),
                ["tRTP"] = new("tRTP", 0x01E, 1, 0, 15, 10, false, false, 0x032, null, "tCK", "Read to Precharge (read-only)", TestQualificationLevel.LIVE_READ_ONLY),
                ["tWR"] = new("tWR", 0x01F, 1, 0, 24, 20, false, false, 0x033, null, "tCK", "Write Recovery (read-only)", TestQualificationLevel.LIVE_READ_ONLY),
                ["tWTR_L"] = new("tWTR_L", 0x021, 1, 0, 60, 10, false, false, 0x035, null, "tCK", "Write to Read Same Bank Group (read-only)", TestQualificationLevel.LIVE_READ_ONLY),
                ["tWTR_S"] = new("tWTR_S", 0x022, 1, 0, 28, 4, false, false, 0x036, null, "tCK", "Write to Read Different Bank Group (read-only)", TestQualificationLevel.LIVE_READ_ONLY),
                ["NMode"] = new("NMode", 0x023, 1, 0, 2, 2, false, false, 0x037, null, "enum(0=Auto,1=1N,2=2N)", "Command Rate (read-only)", TestQualificationLevel.LIVE_READ_ONLY),
                ["memory_ratio"] = new("memory_ratio", 0x00E, 1, 10, 10, 10, false, false, null, null, "ratio(10=2666MT/s)", "Fixed at 2666 MT/s (frequency changes out of scope)", TestQualificationLevel.LIVE_READ_ONLY),
                ["memory_voltage_mv"] = new("memory_voltage_mv", 0x003, 2, 1200, 1200, 1200, false, false, null, null, "mV", "Fixed at 1200 mV (voltage changes out of scope)", TestQualificationLevel.LIVE_READ_ONLY),
                ["realtime_memory_timing"] = new("realtime_memory_timing", 0x204, 1, 0, 1, 0, false, false, null, null, "bool", "O4NKT1EA IFR option (0=Disabled; no supported B460 runtime provider)", TestQualificationLevel.LIVE_READ_ONLY),
                ["mrc_exit_on_failure"] = new("mrc_exit_on_failure", 0x1D0, 1, 0, 1, 1, false, false, null, null, "bool", "MRC Exit On Failure (read-only)", TestQualificationLevel.LIVE_READ_ONLY)
            })
    ];

    public static IReadOnlyList<HardwareProfile> All => Profiles;

    public static HardwareProfile? Match(HardwareIdentity id)
    {
        return Profiles.FirstOrDefault(p =>
            string.Equals(p.SystemModel, id.SystemModel, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(p.BaseboardProduct, id.BaseboardProduct, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(p.BiosVersion, id.BiosVersion, StringComparison.OrdinalIgnoreCase));
    }

    public static bool MatchesQualifiedDimms(HardwareProfile profile, HardwareIdentity id)
    {
        if (id.Dimms.Count == 0) return false;
        return id.Dimms.All(d =>
            string.Equals(d.PartNumber.Trim(), profile.RequiredDimmPartForWrite, StringComparison.OrdinalIgnoreCase));
    }
}
