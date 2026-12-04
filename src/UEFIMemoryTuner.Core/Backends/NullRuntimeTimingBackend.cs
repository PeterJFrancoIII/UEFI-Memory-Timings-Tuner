namespace UEFIMemoryTuner.Core.Backends;

/// <summary>
/// Explicit null runtime backend used when no qualified, supported, non-bypassing
/// OS runtime (no-reboot) timing interface exists for the detected platform.
/// </summary>
public sealed class NullRuntimeTimingBackend : IRuntimeTimingBackend
{
    public string ProviderName => "None (LIVE_UNSUPPORTED)";

    public bool IsAvailable(HardwareIdentity identity, HardwareProfile? profile, out string reason)
    {
        reason = profile is not null
            ? profile.LiveRuntimeReason
            : "No qualified runtime (no-reboot) memory timing provider is available for this platform.";
        return false;
    }

    public EngineResponse<MemoryTimingSnapshot> TryApplyVolatileTiming(
        HardwareProfile profile,
        IReadOnlyDictionary<string, int> requestedChanges)
    {
        return new EngineResponse<MemoryTimingSnapshot>(
            TuningStatus.LIVE_UNSUPPORTED,
            profile.LiveRuntimeReason,
            null);
    }
}
