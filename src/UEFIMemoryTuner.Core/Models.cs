using System.Text.Json.Serialization;

namespace UEFIMemoryTuner.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TuningStatus
{
    OK,
    NEEDS_APPROVAL,
    UNSUPPORTED_PROFILE,
    LIVE_UNSUPPORTED,
    REBOOT_REQUIRED,
    APPLIED_UNVERIFIED,
    VERIFIED,
    FAILED,
    ROLLBACK_REQUIRED
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ExecutionMode
{
    LIVE,
    HYBRID,
    PERSISTENT
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TestQualificationLevel
{
    MOCK_ONLY,
    LIVE_READ_ONLY,
    LIVE_WRITE_ROLLBACK,
    LIVE_NO_REBOOT
}

public sealed record DimmInfo(
    string Slot,
    string PartNumber,
    int CapacityGb,
    int RatedSpeedMt,
    int ConfiguredSpeedMt,
    int ConfiguredVoltageMv);

public sealed record HardwareIdentity(
    string SystemModel,
    string BaseboardManufacturer,
    string BaseboardProduct,
    string BiosVersion,
    string CpuName,
    string ChipsetHint,
    IReadOnlyList<DimmInfo> Dimms);

public sealed record TimingFieldSpec(
    string Name,
    int Offset,
    int WidthBytes,
    int MinValue,
    int MaxValue,
    int? SpdSafeMin,
    bool Writable,
    bool FirmwareOwnedMirror,
    int? MirrorOffset,
    int? MirrorSourceOffset,
    string Unit,
    string Description,
    TestQualificationLevel QualificationLevel);

public sealed record HardwareProfile(
    string ProfileId,
    string Version,
    string DisplayName,
    string SystemModel,
    string BaseboardProduct,
    string BiosVersion,
    string RequiredDimmPartForWrite,
    string VariableName,
    string VariableGuid,
    int ExpectedLengthBytes,
    uint ExpectedAttributes,
    ExecutionMode SupportedMode,
    bool LiveRuntimeSupported,
    string LiveRuntimeReason,
    IReadOnlyDictionary<string, TimingFieldSpec> Fields);

public sealed record TimingValue(
    string Field,
    int? RequestedValue,
    int? FirmwareDerivedValue,
    int? IndependentlyObservedValue,
    string Unit,
    bool Writable,
    string Provenance);

public sealed record MemoryTimingSnapshot(
    string ProfileId,
    string VariableSha256,
    int LengthBytes,
    uint Attributes,
    IReadOnlyList<TimingValue> Timings,
    string ObservationCaveat);

public sealed record FieldCapability(
    string Field,
    bool Writable,
    bool LiveSupported,
    bool PersistentSupported,
    int MinValue,
    int MaxValue,
    int? SpdSafeMin,
    TestQualificationLevel QualificationLevel);

public sealed record TuningCapabilityReport(
    string ProfileId,
    bool Supported,
    ExecutionMode RecommendedMode,
    bool LiveRuntimeAvailable,
    string LiveRuntimeReason,
    bool CompiledWriteEnabled,
    string CompiledWriteNotice,
    IReadOnlyList<FieldCapability> Fields);

public sealed record ByteDiff(string OffsetHex, byte OldValue, byte NewValue);

public sealed record SemanticDiff(
    string Field,
    int OldValue,
    int NewValue,
    bool OutOfSpdSpec,
    string RiskTier,
    string Note);

public sealed record TuningPlan(
    string PlanId,
    string ProfileId,
    ExecutionMode Mode,
    string ExpectedBaselineSha256,
    string TargetSha256,
    bool IsRollback,
    bool RequiresReboot,
    bool ContainsExperimentalOutOfSpd,
    IReadOnlyList<SemanticDiff> SemanticDiffs,
    IReadOnlyList<ByteDiff> ByteDiffs,
    string TargetBytesBase64,
    DateTimeOffset CreatedUtc,
    string Warning);

public sealed record OwnerApprovalToken(
    string PlanId,
    string ProfileId,
    string ExpectedBaselineSha256,
    string TargetSha256,
    bool ExperimentalOutOfSpdOptIn,
    bool MaintenanceWindowConfirmed,
    bool PhysicalRecoveryRiskAccepted,
    DateTimeOffset ExpiresUtc,
    string HmacSignatureHex);

public sealed record TransactionJournalEntry(
    string TransactionId,
    string PlanId,
    string ProfileId,
    string DeviceIdentityFingerprint,
    string BaselineSha256,
    string WrittenTargetSha256,
    string? PostBootObservedSha256,
    string BaselineBackupPath,
    string TargetBackupPath,
    string WriteBootSessionId,
    string BaselineRiskClass,
    string Status,
    DateTimeOffset TimestampUtc);

public sealed record IntegrityTestResult(
    int RequestedMb,
    int AllocatedMb,
    int Passes,
    long ErrorCount,
    double ElapsedSeconds,
    bool Passed,
    string ScopeDisclaimer);

public sealed record BenchmarkSummary(
    double Median,
    double Mean,
    double Min,
    double Max,
    double Iqr,
    double StdDev);

public sealed record BenchmarkResult(
    int Warmups,
    int Repetitions,
    int WorkingSetLatencyMb,
    int WorkingSetBandwidthMb,
    string AffinityNote,
    IReadOnlyList<double> LatencyRunsNs,
    IReadOnlyList<double> BandwidthRunsGbPerSec,
    BenchmarkSummary LatencyNs,
    BenchmarkSummary BandwidthGbPerSec);

public sealed record EngineResponse<T>(
    TuningStatus Status,
    string Message,
    T? Data,
    IReadOnlyList<string>? Warnings = null);
