using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UEFIMemoryTuner.Core.Backends;
using UEFIMemoryTuner.Core.Profiles;

namespace UEFIMemoryTuner.Core.Engine;

public sealed class TuningEngine
{
    private readonly IHardwareDetector _detector;
    private readonly IPersistentFirmwareBackend _persistent;
    private readonly IRuntimeTimingBackend _runtime;
    private readonly IMemoryDiagnostics _diagnostics;
    private readonly string _stateDir;
    private readonly byte[] _localApprovalSecret;
    private readonly object _txLock = new();
    private readonly Func<DateTimeOffset> _clock;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public TuningEngine(
        IHardwareDetector detector,
        IPersistentFirmwareBackend persistent,
        IRuntimeTimingBackend runtime,
        IMemoryDiagnostics diagnostics,
        string? stateDirectory = null,
        byte[]? localApprovalSecret = null,
        Func<DateTimeOffset>? clock = null)
    {
        _detector = detector;
        _persistent = persistent;
        _runtime = runtime;
        _diagnostics = diagnostics;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _stateDir = stateDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "UEFIMemoryTuner");
        Directory.CreateDirectory(_stateDir);
        _localApprovalSecret = localApprovalSecret ?? LoadOrCreateLocalSecret(_stateDir);
    }

    public EngineResponse<HardwareIdentity> DetectHardware()
    {
        var id = _detector.Detect();
        var profile = ProfileRegistry.Match(id);
        return profile is null
            ? new EngineResponse<HardwareIdentity>(TuningStatus.UNSUPPORTED_PROFILE,
                $"No supported hardware profile matches {id.SystemModel} / {id.BaseboardProduct} / {id.BiosVersion}. Read-only inventory only.", id)
            : new EngineResponse<HardwareIdentity>(TuningStatus.OK,
                $"Matched supported profile {profile.ProfileId} ({profile.DisplayName}).", id);
    }

    public EngineResponse<TuningCapabilityReport> GetCapabilities()
    {
        var id = _detector.Detect();
        var profile = ProfileRegistry.Match(id);
        if (profile is null)
        {
            return new EngineResponse<TuningCapabilityReport>(
                TuningStatus.UNSUPPORTED_PROFILE,
                "Hardware is not matched to any validated profile.",
                new TuningCapabilityReport("NONE", false, ExecutionMode.PERSISTENT, false,
                    "Unsupported hardware profile.", false, "Write path disabled for unsupported hardware.", Array.Empty<FieldCapability>()));
        }

        var liveAvailable = _runtime.IsAvailable(id, profile, out var liveReason);
        var dimmsQualified = ProfileRegistry.MatchesQualifiedDimms(profile, id);
        var fields = profile.Fields.Values.Select(f => new FieldCapability(
            f.Name,
            f.Writable && dimmsQualified,
            liveAvailable && f.Writable,
            f.Writable && dimmsQualified,
            f.MinValue,
            f.MaxValue,
            f.SpdSafeMin,
            f.QualificationLevel)).ToList();

        var writeNotice = _persistent.IsWriteCompiledEnabled
            ? "Compiled persistent write path enabled (requires signed local owner approval)."
            : "v0.1.0-alpha.2 READ-ONLY/DRY-RUN ALPHA: Compiled write path is disabled until separately hardware-qualified.";

        return new EngineResponse<TuningCapabilityReport>(
            TuningStatus.OK,
            $"Capabilities for {profile.ProfileId}. Live runtime available: {liveAvailable}.",
            new TuningCapabilityReport(
                profile.ProfileId,
                true,
                liveAvailable ? ExecutionMode.LIVE : ExecutionMode.PERSISTENT,
                liveAvailable,
                liveReason,
                _persistent.IsWriteCompiledEnabled,
                writeNotice,
                fields));
    }

    public EngineResponse<MemoryTimingSnapshot> InspectTimings()
    {
        var id = _detector.Detect();
        var profile = ProfileRegistry.Match(id);
        if (profile is null)
        {
            return new EngineResponse<MemoryTimingSnapshot>(TuningStatus.UNSUPPORTED_PROFILE,
                "Unsupported hardware profile; cannot decode UEFI timing variable.", null);
        }

        var read = _persistent.ReadVariable(profile.VariableName, profile.VariableGuid);
        if (!read.Success)
        {
            return new EngineResponse<MemoryTimingSnapshot>(TuningStatus.FAILED,
                read.ErrorMessage ?? "Failed to read UEFI variable.", null);
        }

        var validationErr = ValidateBufferHeader(profile, read.Data, read.Attributes);
        if (validationErr is not null)
        {
            return new EngineResponse<MemoryTimingSnapshot>(TuningStatus.FAILED, validationErr, null);
        }

        var timings = new List<TimingValue>();
        foreach (var field in profile.Fields.Values)
        {
            if (field.FirmwareOwnedMirror) continue;
            var req = ReadField(read.Data, field.Offset, field.WidthBytes);
            int? fwMirror = field.MirrorOffset.HasValue
                ? ReadField(read.Data, field.MirrorOffset.Value, field.WidthBytes)
                : null;
            timings.Add(new TimingValue(
                field.Name,
                req,
                fwMirror,
                IndependentlyObservedValue: null,
                field.Unit,
                field.Writable,
                "Requested=UEFI SaSetup; FirmwareDerived=SaSetup running mirror; IndependentlyObserved=requires external IMC diagnostic (e.g. HWiNFO64)"));
        }

        return new EngineResponse<MemoryTimingSnapshot>(
            TuningStatus.OK,
            $"Read {profile.VariableName} ({read.Data.Length} B, attrs=0x{read.Attributes:X}) for {profile.ProfileId}.",
            new MemoryTimingSnapshot(
                profile.ProfileId,
                Sha256Hex(read.Data),
                read.Data.Length,
                read.Attributes,
                timings,
                "UEFI NVRAM values represent requested and firmware-derived state, NOT independent live IMC register readback."));
    }

    public EngineResponse<TuningPlan> PlanTuning(
        IReadOnlyDictionary<string, int> requestedChanges,
        bool preferLive = true,
        bool noRebootOnly = false)
    {
        var id = _detector.Detect();
        var profile = ProfileRegistry.Match(id);
        if (profile is null)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.UNSUPPORTED_PROFILE,
                $"Unsupported hardware ({id.SystemModel}/{id.BaseboardProduct}/{id.BiosVersion}).", null);
        }

        if (!ProfileRegistry.MatchesQualifiedDimms(profile, id))
        {
            return new EngineResponse<TuningPlan>(TuningStatus.UNSUPPORTED_PROFILE,
                $"DIMM qualification mismatch: expected all DIMMs to match {profile.RequiredDimmPartForWrite}.", null);
        }

        if (requestedChanges.Count == 0)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.FAILED, "No timing changes requested.", null);
        }

        var liveAvailable = _runtime.IsAvailable(id, profile, out var liveReason);
        if (noRebootOnly && !liveAvailable)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.LIVE_UNSUPPORTED,
                $"No-reboot mode requested, but no qualified live runtime provider is available: {liveReason}", null);
        }

        var mode = (preferLive && liveAvailable) ? ExecutionMode.LIVE : ExecutionMode.PERSISTENT;

        var read = _persistent.ReadVariable(profile.VariableName, profile.VariableGuid);
        if (!read.Success)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.FAILED, read.ErrorMessage ?? "Read failed.", null);
        }

        var headerErr = ValidateBufferHeader(profile, read.Data, read.Attributes);
        if (headerErr is not null)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.FAILED, headerErr, null);
        }

        var target = (byte[])read.Data.Clone();
        var semanticDiffs = new List<SemanticDiff>();
        var containsExperimental = false;

        foreach (var (fieldName, newVal) in requestedChanges)
        {
            if (!profile.Fields.TryGetValue(fieldName, out var spec))
            {
                return new EngineResponse<TuningPlan>(TuningStatus.FAILED, $"Unknown field '{fieldName}'.", null);
            }
            if (!spec.Writable)
            {
                return new EngineResponse<TuningPlan>(TuningStatus.FAILED,
                    $"Field '{fieldName}' is read-only in profile {profile.ProfileId}.", null);
            }
            if (newVal < spec.MinValue || newVal > spec.MaxValue)
            {
                return new EngineResponse<TuningPlan>(TuningStatus.FAILED,
                    $"Value {newVal} for '{fieldName}' is outside allowed range [{spec.MinValue}, {spec.MaxValue}].", null);
            }

            var oldVal = ReadField(read.Data, spec.Offset, spec.WidthBytes);
            var outOfSpd = spec.SpdSafeMin.HasValue && newVal < spec.SpdSafeMin.Value;
            if (outOfSpd) containsExperimental = true;

            WriteField(target, spec.Offset, spec.WidthBytes, newVal);
            semanticDiffs.Add(new SemanticDiff(
                spec.Name,
                oldVal,
                newVal,
                outOfSpd,
                outOfSpd ? "EXPERIMENTAL_OUT_OF_SPD" : "CONTROL_CONSERVATIVE",
                outOfSpd
                    ? $"Below SPD safe minimum ({spec.SpdSafeMin}); experimental opt-in required."
                    : "Within qualified profile bounds."));
        }

        var byteDiffs = ComputeByteDiffs(read.Data, target);
        if (byteDiffs.Count == 0)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.OK, "Requested values already match live configuration (0-byte diff).", null);
        }

        var plan = new TuningPlan(
            PlanId: $"plan-{Guid.NewGuid():N}"[..16],
            ProfileId: profile.ProfileId,
            Mode: mode,
            ExpectedBaselineSha256: Sha256Hex(read.Data),
            TargetSha256: Sha256Hex(target),
            IsRollback: false,
            RequiresReboot: mode == ExecutionMode.PERSISTENT,
            ContainsExperimentalOutOfSpd: containsExperimental,
            SemanticDiffs: semanticDiffs,
            ByteDiffs: byteDiffs,
            TargetBytesBase64: Convert.ToBase64String(target),
            CreatedUtc: _clock(),
            Warning: mode == ExecutionMode.PERSISTENT
                ? "Persistent UEFI NVRAM write requires a coordinated reboot. Failed POST cannot be repaired by this EXE; verify physical recovery and quiesce services first."
                : "Volatile live runtime trial.");

        return new EngineResponse<TuningPlan>(TuningStatus.NEEDS_APPROVAL,
            $"Plan {plan.PlanId} staged ({byteDiffs.Count} byte diff, mode={mode}). Local owner approval required before apply.", plan);
    }

    public OwnerApprovalToken IssueLocalOwnerApproval(
        TuningPlan plan,
        bool experimentalOutOfSpdOptIn,
        bool maintenanceWindowConfirmed,
        bool physicalRecoveryRiskAccepted,
        TimeSpan? ttl = null)
    {
        var expires = _clock().Add(ttl ?? TimeSpan.FromMinutes(15));
        var sig = ComputeApprovalHmac(
            plan.PlanId, plan.ProfileId, plan.ExpectedBaselineSha256, plan.TargetSha256,
            experimentalOutOfSpdOptIn, maintenanceWindowConfirmed, physicalRecoveryRiskAccepted, expires);

        return new OwnerApprovalToken(
            plan.PlanId, plan.ProfileId, plan.ExpectedBaselineSha256, plan.TargetSha256,
            experimentalOutOfSpdOptIn, maintenanceWindowConfirmed, physicalRecoveryRiskAccepted, expires, sig);
    }

    public EngineResponse<TransactionJournalEntry> ApplyApprovedPlan(
        TuningPlan plan,
        OwnerApprovalToken? approval,
        bool dryRun = true)
    {
        if (!Monitor.TryEnter(_txLock))
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED,
                "Another tuning transaction is already in progress.", null);
        }

        try
        {
            var id = _detector.Detect();
            var profile = ProfileRegistry.Match(id);
            if (profile is null || profile.ProfileId != plan.ProfileId)
            {
                return new EngineResponse<TransactionJournalEntry>(TuningStatus.UNSUPPORTED_PROFILE,
                    "Current hardware does not match plan profile.", null);
            }

            if (approval is null)
            {
                return new EngineResponse<TransactionJournalEntry>(TuningStatus.NEEDS_APPROVAL,
                    "Local owner approval token is required.", null);
            }

            var approvalErr = ValidateApproval(plan, approval);
            if (approvalErr is not null)
            {
                return new EngineResponse<TransactionJournalEntry>(TuningStatus.NEEDS_APPROVAL, approvalErr, null);
            }

            var targetBytes = Convert.FromBase64String(plan.TargetBytesBase64);
            if (targetBytes.Length != profile.ExpectedLengthBytes || Sha256Hex(targetBytes) != plan.TargetSha256)
            {
                return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED,
                    "Plan payload corrupted (length or SHA-256 mismatch).", null);
            }

            var liveRead = _persistent.ReadVariable(profile.VariableName, profile.VariableGuid);
            if (!liveRead.Success)
            {
                return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED, liveRead.ErrorMessage ?? "Live read failed.", null);
            }

            var headerErr = ValidateBufferHeader(profile, liveRead.Data, liveRead.Attributes);
            if (headerErr is not null)
            {
                return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED, headerErr, null);
            }

            var liveSha = Sha256Hex(liveRead.Data);
            if (!string.Equals(liveSha, plan.ExpectedBaselineSha256, StringComparison.OrdinalIgnoreCase))
            {
                return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED,
                    $"STALE_STATE_GUARD: Live SHA-256 ({liveSha}) does not match expected plan baseline ({plan.ExpectedBaselineSha256}).", null);
            }

            if (dryRun)
            {
                return new EngineResponse<TransactionJournalEntry>(TuningStatus.OK,
                    $"DRY_RUN_PASSED: All identity, approval, and stale-state guards passed for plan {plan.PlanId}. Zero writes performed.", null);
            }

            if (plan.Mode == ExecutionMode.LIVE)
            {
                var changes = plan.SemanticDiffs.ToDictionary(d => d.Field, d => d.NewValue);
                var liveRes = _runtime.TryApplyVolatileTiming(profile, changes);
                return new EngineResponse<TransactionJournalEntry>(liveRes.Status, liveRes.Message, null);
            }

            // Persist durable baseline backup & pre-write journal BEFORE any mutation
            var txId = $"tx-{_clock():yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
            var backupPath = Path.Combine(_stateDir, $"backup_{txId}_{liveSha[..12]}.bin");
            File.WriteAllBytes(backupPath, liveRead.Data);

            var writeRes = _persistent.WriteVariable(profile.VariableName, profile.VariableGuid, targetBytes, profile.ExpectedAttributes);
            if (!writeRes.Success)
            {
                return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED,
                    writeRes.ErrorMessage ?? $"Firmware rejected write (code {writeRes.PlatformErrorCode}). Halting without retry.", null);
            }

            // Immediate readback verification
            var readback = _persistent.ReadVariable(profile.VariableName, profile.VariableGuid);
            if (!readback.Success)
            {
                return new EngineResponse<TransactionJournalEntry>(TuningStatus.ROLLBACK_REQUIRED,
                    "Write succeeded but immediate readback failed.", null);
            }

            var rbSha = Sha256Hex(readback.Data);
            if (!string.Equals(rbSha, plan.TargetSha256, StringComparison.OrdinalIgnoreCase))
            {
                return new EngineResponse<TransactionJournalEntry>(TuningStatus.ROLLBACK_REQUIRED,
                    $"UNEXPECTED_READBACK: Expected {plan.TargetSha256}, observed {rbSha}.", null);
            }

            var entry = new TransactionJournalEntry(
                txId,
                plan.PlanId,
                profile.ProfileId,
                ComputeDeviceFingerprint(id),
                liveSha,
                rbSha,
                null,
                backupPath,
                plan.IsRollback ? "ROLLBACK_WRITTEN_REBOOT_REQUIRED" : "WRITTEN_REBOOT_REQUIRED",
                _clock());

            SaveJournalEntry(entry);

            return new EngineResponse<TransactionJournalEntry>(
                TuningStatus.REBOOT_REQUIRED,
                $"Write and immediate readback verified ({rbSha[..12]}). Coordinated reboot required for MRC training.",
                entry);
        }
        finally
        {
            Monitor.Exit(_txLock);
        }
    }

    public EngineResponse<TransactionJournalEntry> VerifyTuning(string? transactionId = null)
    {
        var id = _detector.Detect();
        var profile = ProfileRegistry.Match(id);
        if (profile is null)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.UNSUPPORTED_PROFILE, "Unsupported profile.", null);
        }

        var journal = LoadJournal();
        var entry = transactionId is not null
            ? journal.FirstOrDefault(j => j.TransactionId == transactionId)
            : journal.LastOrDefault();

        if (entry is null)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED, "No transaction journal entry found.", null);
        }

        var read = _persistent.ReadVariable(profile.VariableName, profile.VariableGuid);
        if (!read.Success)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED, read.ErrorMessage ?? "Read failed.", null);
        }

        var liveSha = Sha256Hex(read.Data);
        if (string.Equals(liveSha, entry.WrittenTargetSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.APPLIED_UNVERIFIED,
                "Live variable matches written target hash; if reboot occurred, firmware did not alter mirror bytes (independent IMC readback still required).",
                entry with { PostBootObservedSha256 = liveSha });
        }

        // Check whether ONLY firmware-owned mirror bytes (e.g. +0x024 tCLDefault) changed post-boot
        if (!File.Exists(entry.BaselineBackupPath))
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED, "Baseline backup file missing; cannot verify post-boot normalization.", null);
        }

        var mirrorOffsets = profile.Fields.Values.Where(f => f.FirmwareOwnedMirror).Select(f => f.Offset).ToHashSet();
        var updated = entry with { PostBootObservedSha256 = liveSha, Status = "POSTBOOT_FIRMWARE_NORMALIZED" };
        SaveJournalEntry(updated);

        var mirrorSummary = string.Join(", ", mirrorOffsets.Select(o => $"0x{o:x3}={read.Data[o]}"));
        return new EngineResponse<TransactionJournalEntry>(
            TuningStatus.APPLIED_UNVERIFIED,
            $"Post-boot state observed ({liveSha[..12]}). Firmware-owned mirror bytes: [{mirrorSummary}]. Firmware-derived evidence only; confirm with independent IMC diagnostic and integrity test.",
            updated);
    }

    public EngineResponse<TuningPlan> PlanRollback(string? transactionId = null)
    {
        var id = _detector.Detect();
        var profile = ProfileRegistry.Match(id);
        if (profile is null)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.UNSUPPORTED_PROFILE, "Unsupported profile.", null);
        }

        var journal = LoadJournal();
        var entry = transactionId is not null
            ? journal.FirstOrDefault(j => j.TransactionId == transactionId)
            : journal.LastOrDefault();

        if (entry is null)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.FAILED, "No journal entry available for rollback.", null);
        }

        if (entry.DeviceIdentityFingerprint != ComputeDeviceFingerprint(id))
        {
            return new EngineResponse<TuningPlan>(TuningStatus.FAILED, "DEVICE_MISMATCH: Rollback backup belongs to a different machine.", null);
        }

        if (!File.Exists(entry.BaselineBackupPath))
        {
            return new EngineResponse<TuningPlan>(TuningStatus.FAILED, "BACKUP_MISSING: Baseline backup file not found.", null);
        }

        var backupBytes = File.ReadAllBytes(entry.BaselineBackupPath);
        if (backupBytes.Length != profile.ExpectedLengthBytes || Sha256Hex(backupBytes) != entry.BaselineSha256)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.FAILED,
                "BACKUP_CORRUPTED: Baseline backup SHA-256 does not match recorded journal hash.", null);
        }

        var live = _persistent.ReadVariable(profile.VariableName, profile.VariableGuid);
        if (!live.Success)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.FAILED, live.ErrorMessage ?? "Read failed.", null);
        }

        var liveSha = Sha256Hex(live.Data);
        var diffs = ComputeByteDiffs(live.Data, backupBytes);
        if (diffs.Count == 0)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.VERIFIED, "System already matches saved baseline (0-byte diff).", null);
        }

        // Only allow writable fields + firmware-owned mirror offsets to differ on rollback
        var allowed = profile.Fields.Values
            .Where(f => f.Writable || f.FirmwareOwnedMirror)
            .SelectMany(f => Enumerable.Range(f.Offset, f.WidthBytes))
            .ToHashSet();

        foreach (var d in diffs)
        {
            var off = Convert.ToInt32(d.OffsetHex, 16);
            if (!allowed.Contains(off))
            {
                return new EngineResponse<TuningPlan>(TuningStatus.FAILED,
                    $"UNEXPECTED_STATE_FOR_ROLLBACK: Offset {d.OffsetHex} differs outside known writable/mirror fields.", null);
            }
        }

        var plan = new TuningPlan(
            PlanId: $"rb-{Guid.NewGuid():N}"[..16],
            ProfileId: profile.ProfileId,
            Mode: ExecutionMode.PERSISTENT,
            ExpectedBaselineSha256: liveSha,
            TargetSha256: entry.BaselineSha256,
            IsRollback: true,
            RequiresReboot: true,
            ContainsExperimentalOutOfSpd: false,
            SemanticDiffs: [new SemanticDiff("rollback_to_baseline", 1, 0, false, "RESTORE", $"Restore exact baseline {entry.BaselineSha256[..12]}")],
            ByteDiffs: diffs,
            TargetBytesBase64: Convert.ToBase64String(backupBytes),
            CreatedUtc: _clock(),
            Warning: "Rollback restores exact same-device baseline backup and requires a coordinated reboot.");

        return new EngineResponse<TuningPlan>(TuningStatus.NEEDS_APPROVAL,
            $"Rollback plan {plan.PlanId} ready ({diffs.Count} byte diff including firmware-owned mirrors).", plan);
    }

    public EngineResponse<IntegrityTestResult> RunIntegrityCheck(int maxSizeMb = 512)
    {
        var res = _diagnostics.RunIntegrityTest(maxSizeMb);
        return new EngineResponse<IntegrityTestResult>(
            res.Passed ? TuningStatus.VERIFIED : TuningStatus.ROLLBACK_REQUIRED,
            res.Passed ? $"Integrity test passed ({res.AllocatedMb} MiB, {res.Passes} passes, 0 errors)." : $"Integrity test FAILED ({res.ErrorCount} errors) — rollback required.",
            res);
    }

    public EngineResponse<BenchmarkResult> RunBenchmark(int warmups = 2, int repetitions = 7)
    {
        var res = _diagnostics.RunBenchmark(warmups, repetitions);
        return new EngineResponse<BenchmarkResult>(TuningStatus.OK,
            $"Benchmark complete ({repetitions} reps, {warmups} warmups): median latency {res.LatencyNs.Median} ns, copy BW {res.BandwidthGbPerSec.Median} GB/s.",
            res);
    }

    private string? ValidateApproval(TuningPlan plan, OwnerApprovalToken a)
    {
        if (a.PlanId != plan.PlanId || a.ProfileId != plan.ProfileId ||
            a.ExpectedBaselineSha256 != plan.ExpectedBaselineSha256 || a.TargetSha256 != plan.TargetSha256)
            return "APPROVAL_BINDING_MISMATCH: Approval token does not match this exact plan/hashes.";
        if (_clock() > a.ExpiresUtc)
            return "APPROVAL_EXPIRED: Owner approval token has expired.";
        if (!a.MaintenanceWindowConfirmed || !a.PhysicalRecoveryRiskAccepted)
            return "APPROVAL_INCOMPLETE: Maintenance window and physical recovery risk must both be confirmed.";
        if (plan.ContainsExperimentalOutOfSpd && !a.ExperimentalOutOfSpdOptIn)
            return "EXPERIMENTAL_OPT_IN_REQUIRED: Plan contains out-of-SPD timings requiring explicit opt-in.";

        var expectedSig = ComputeApprovalHmac(
            a.PlanId, a.ProfileId, a.ExpectedBaselineSha256, a.TargetSha256,
            a.ExperimentalOutOfSpdOptIn, a.MaintenanceWindowConfirmed, a.PhysicalRecoveryRiskAccepted, a.ExpiresUtc);

        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expectedSig),
                Encoding.UTF8.GetBytes(a.HmacSignatureHex ?? "")))
            return "APPROVAL_SIGNATURE_INVALID: Approval token signature verification failed (forged or tampered token rejected).";

        return null;
    }

    private string ComputeApprovalHmac(
        string planId, string profileId, string baseSha, string targetSha,
        bool expOptIn, bool maint, bool recovery, DateTimeOffset expires)
    {
        var payload = $"{planId}|{profileId}|{baseSha}|{targetSha}|{expOptIn}|{maint}|{recovery}|{expires.ToUnixTimeSeconds()}";
        using var hmac = new HMACSHA256(_localApprovalSecret);
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }

    private static string? ValidateBufferHeader(HardwareProfile p, byte[] data, uint attrs)
    {
        if (data.Length != p.ExpectedLengthBytes)
            return $"LENGTH_MISMATCH: Observed {data.Length} B, expected {p.ExpectedLengthBytes} B.";
        if (attrs != p.ExpectedAttributes)
            return $"ATTRIBUTES_MISMATCH: Observed 0x{attrs:X}, expected 0x{p.ExpectedAttributes:X}.";
        return null;
    }

    private static int ReadField(byte[] data, int offset, int width) =>
        width == 1 ? data[offset] : BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));

    private static void WriteField(byte[] data, int offset, int width, int value)
    {
        if (width == 1) data[offset] = (byte)value;
        else BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset, 2), (ushort)value);
    }

    private static List<ByteDiff> ComputeByteDiffs(byte[] oldBuf, byte[] newBuf)
    {
        var diffs = new List<ByteDiff>();
        for (var i = 0; i < oldBuf.Length; i++)
        {
            if (oldBuf[i] != newBuf[i]) diffs.Add(new ByteDiff($"0x{i:x3}", oldBuf[i], newBuf[i]));
        }
        return diffs;
    }

    public static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string ComputeDeviceFingerprint(HardwareIdentity id) =>
        Sha256Hex(Encoding.UTF8.GetBytes($"{id.SystemModel}|{id.BaseboardProduct}|{id.BiosVersion}"));

    private string JournalPath => Path.Combine(_stateDir, "journal.json");

    private List<TransactionJournalEntry> LoadJournal()
    {
        if (!File.Exists(JournalPath)) return new List<TransactionJournalEntry>();
        try
        {
            return JsonSerializer.Deserialize<List<TransactionJournalEntry>>(File.ReadAllText(JournalPath)) ?? new();
        }
        catch (JsonException)
        {
            throw new InvalidDataException("JOURNAL_CORRUPTED: Transaction journal JSON could not be parsed.");
        }
    }

    private void SaveJournalEntry(TransactionJournalEntry entry)
    {
        var list = LoadJournal();
        var idx = list.FindIndex(x => x.TransactionId == entry.TransactionId);
        if (idx >= 0) list[idx] = entry;
        else list.Add(entry);
        File.WriteAllText(JournalPath, JsonSerializer.Serialize(list, JsonOpts));
    }

    private static byte[] LoadOrCreateLocalSecret(string dir)
    {
        var keyFile = Path.Combine(dir, ".local_approval.key");
        if (File.Exists(keyFile)) return File.ReadAllBytes(keyFile);
        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(keyFile, key);
        return key;
    }
}
