namespace UEFIMemoryTuner.Core.Backends;

public sealed record UefiVariableReadResult(
    bool Success,
    byte[] Data,
    uint Attributes,
    int PlatformErrorCode,
    string? ErrorMessage);

public sealed record UefiVariableWriteResult(
    bool Success,
    int PlatformErrorCode,
    string? ErrorMessage);

public interface IHardwareDetector
{
    HardwareIdentity Detect();
}

/// <summary>
/// Persistent UEFI NVRAM variable backend (e.g., Win32 Get/SetFirmwareEnvironmentVariableExW).
/// Changes take effect on next boot via firmware MRC training.
/// </summary>
public interface IPersistentFirmwareBackend
{
    bool IsWriteCompiledEnabled { get; }
    UefiVariableReadResult ReadVariable(string name, string guid, int maxBufferSize = 4096);
    UefiVariableWriteResult WriteVariable(string name, string guid, byte[] data, uint attributes);
}

/// <summary>
/// Separate runtime (no-reboot) memory timing backend.
/// Must NEVER silently fall back to persistent reboot-required writes.
/// </summary>
public interface IRuntimeTimingBackend
{
    string ProviderName { get; }
    bool IsAvailable(HardwareIdentity identity, HardwareProfile? profile, out string reason);
    EngineResponse<MemoryTimingSnapshot> TryApplyVolatileTiming(
        HardwareProfile profile,
        IReadOnlyDictionary<string, int> requestedChanges);
}

public interface IMemoryDiagnostics
{
    IntegrityTestResult RunIntegrityTest(int maxSizeMb = 512);
    BenchmarkResult RunBenchmark(int warmups = 2, int repetitions = 7);
}
