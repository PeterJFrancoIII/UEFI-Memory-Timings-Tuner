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
    private readonly IHostEnvironment _host;
    private readonly string _stateDir;
    private readonly string _authDir;
    private readonly Func<DateTimeOffset> _clock;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static readonly HashSet<string> BlockingJournalStatuses = new(StringComparer.Ordinal)
    {
        "PENDING_WRITE",
        "UNKNOWN_OUTCOME_RECONCILE_REQUIRED",
        "ROLLBACK_REQUIRED",
        "UNEXPECTED_POSTBOOT_DIFF"
    };

    public TuningEngine(
        IHardwareDetector detector,
        IPersistentFirmwareBackend persistent,
        IRuntimeTimingBackend runtime,
        IMemoryDiagnostics diagnostics,
        IHostEnvironment? hostEnvironment = null,
        string? stateDirectory = null,
        Func<DateTimeOffset>? clock = null)
    {
        _detector = detector;
        _persistent = persistent;
        _runtime = runtime;
        _diagnostics = diagnostics;
        _host = hostEnvironment ?? new SystemHostEnvironment();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _stateDir = stateDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "UEFIMemoryTuner");
        Directory.CreateDirectory(_stateDir);
        _authDir = _host.GetProtectedAuthDirectory();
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
            ? "Compiled persistent write path enabled (requires protected interactive owner approval token)."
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
        foreach (var (fieldName, newVal) in requestedChanges)
        {
            if (!profile.Fields.TryGetValue(fieldName, out var spec))
                return new EngineResponse<TuningPlan>(TuningStatus.FAILED, $"Unknown field '{fieldName}'.", null);
            if (!spec.Writable)
                return new EngineResponse<TuningPlan>(TuningStatus.FAILED, $"Field '{fieldName}' is read-only in profile {profile.ProfileId}.", null);
            if (newVal < spec.MinValue || newVal > spec.MaxValue)
                return new EngineResponse<TuningPlan>(TuningStatus.FAILED, $"Value {newVal} for '{fieldName}' is outside allowed range [{spec.MinValue}, {spec.MaxValue}].", null);

            WriteField(target, spec.Offset, spec.WidthBytes, newVal);
        }

        var evalErr = EvaluatePayloadDiffs(profile, read.Data, target, isRollback: false, out var semanticDiffs, out var byteDiffs, out var containsExperimental);
        if (evalErr is not null)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.FAILED, evalErr, null);
        }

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
            $"Plan {plan.PlanId} staged ({byteDiffs.Count} byte diff, mode={mode}). Interactive owner consent token required before apply.", plan);
    }

    /// <summary>
    /// Mints a local owner approval token bound to an exact plan and protected ACL key.
    /// Must only be invoked by a local interactive owner-consent ceremony (never from MCP or non-interactive CLI flags).
    /// </summary>
    public OwnerApprovalToken MintOwnerApprovalFromInteractiveConsent(
        TuningPlan plan,
        bool experimentalOutOfSpdOptIn,
        bool maintenanceWindowConfirmed,
        bool physicalRecoveryRiskAccepted,
        TimeSpan? ttl = null)
    {
        var secret = LoadOrCreateProtectedSecret();
        var expires = _clock().Add(ttl ?? TimeSpan.FromMinutes(15));
        var sig = ComputeApprovalHmac(
            secret,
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
        using var txLock = TryAcquireCrossProcessLock();
        if (txLock is null)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED,
                "CONTENTION: Another tuning transaction is already in progress across processes.", null);
        }

        // Defect (3): machine-unique fingerprint inside lock, fail closed if unavailable
        var fingerprint = ComputeMachineFingerprint(_detector.Detect(), out var id, out var fpErr);
        if (fingerprint is null)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED, fpErr!, null);
        }

        var profile = ProfileRegistry.Match(id);
        if (profile is null || profile.ProfileId != plan.ProfileId)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.UNSUPPORTED_PROFILE,
                "Current hardware does not match plan profile.", null);
        }

        // Defect (1): Block new forward writes if an unresolved transaction exists;
        // allow an explicit rollback transaction to resolve ROLLBACK_REQUIRED / UNEXPECTED_POSTBOOT_DIFF / UNKNOWN_OUTCOME.
        var journal = LoadJournal();
        var blocking = journal.FirstOrDefault(j => BlockingJournalStatuses.Contains(j.Status));
        if (blocking is not null)
        {
            var canResolveViaRollback = plan.IsRollback &&
                                        blocking.Status is "ROLLBACK_REQUIRED" or "UNEXPECTED_POSTBOOT_DIFF" or "UNKNOWN_OUTCOME_RECONCILE_REQUIRED" &&
                                        string.Equals(blocking.BaselineSha256, plan.TargetSha256, StringComparison.OrdinalIgnoreCase);
            if (!canResolveViaRollback)
            {
                return new EngineResponse<TransactionJournalEntry>(TuningStatus.ROLLBACK_REQUIRED,
                    $"UNRECONCILED_TRANSACTION: Transaction '{blocking.TransactionId}' is in state '{blocking.Status}'. Reconcile via verify_tuning or execute its rollback before any further mutation.", blocking);
            }
        }

        if (approval is null)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.NEEDS_APPROVAL,
                "Protected owner approval token is required.", null);
        }

        byte[] targetBytes;
        try
        {
            targetBytes = Convert.FromBase64String(plan.TargetBytesBase64);
        }
        catch (FormatException)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED, "Plan payload is not valid base64.", null);
        }

        if (targetBytes.Length != profile.ExpectedLengthBytes || Sha256Hex(targetBytes) != plan.TargetSha256)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED,
                "Plan payload corrupted (length or SHA-256 mismatch).", null);
        }

        // Defect (4): Stale-state read & validation strictly inside cross-process lock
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

        // Defect (5): Recompute diffs & experimental risk directly from live -> targetBytes at executor!
        var recomputeErr = EvaluatePayloadDiffs(profile, liveRead.Data, targetBytes, plan.IsRollback, out _, out var recomputedBytes, out var recomputedExperimental);
        if (recomputeErr is not null)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED, recomputeErr, null);
        }

        if (recomputedBytes.Count == 0)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.OK, "Target already equals live state (0-byte diff).", null);
        }

        var approvalErr = ValidateApproval(plan, approval, recomputedExperimental);
        if (approvalErr is not null)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.NEEDS_APPROVAL, approvalErr, null);
        }

        if (dryRun)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.OK,
                $"DRY_RUN_PASSED: All identity, approval, recomputed-diff, and stale-state guards passed for plan {plan.PlanId} ({recomputedBytes.Count} byte diff). Zero writes performed.", null);
        }

        if (plan.Mode == ExecutionMode.LIVE)
        {
            var changes = plan.SemanticDiffs.ToDictionary(d => d.Field, d => d.NewValue);
            var liveRes = _runtime.TryApplyVolatileTiming(profile, changes);
            return new EngineResponse<TransactionJournalEntry>(liveRes.Status, liveRes.Message, null);
        }

        // Alpha compile-time safety gate checked BEFORE creating any files
        if (!_persistent.IsWriteCompiledEnabled)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED,
                "COMPILED_WRITE_DISABLED_ALPHA: This v0.1.0-alpha.2 release is read-only/dry-run until the compiled EXE write/rollback path is separately hardware-qualified.", null);
        }

        // Defect (5): Consume one-time approval BEFORE mutation so replay is impossible even on error
        MarkApprovalConsumed(approval.PlanId);

        // Defect (1): Persist durable baseline + target + PENDING_WRITE atomic journal BEFORE mutation
        var txId = $"tx-{_clock():yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var backupPath = Path.Combine(_stateDir, $"backup_{txId}_{liveSha[..12]}.bin");
        var targetPath = Path.Combine(_stateDir, $"target_{txId}_{plan.TargetSha256[..12]}.bin");
        WriteDurableFile(backupPath, liveRead.Data);
        WriteDurableFile(targetPath, targetBytes);

        var bootId = _host.GetBootSessionId();
        var pending = new TransactionJournalEntry(
            txId,
            plan.PlanId,
            profile.ProfileId,
            fingerprint,
            liveSha,
            plan.TargetSha256,
            null,
            backupPath,
            targetPath,
            bootId,
            ClassifyBaselineRisk(profile, liveRead.Data),
            "PENDING_WRITE",
            _clock());
        SaveJournalEntryAtomic(pending);

        var writeRes = _persistent.WriteVariable(profile.VariableName, profile.VariableGuid, targetBytes, profile.ExpectedAttributes);
        if (!writeRes.Success)
        {
            var rejected = pending with { Status = "WRITE_REJECTED_NO_CHANGE" };
            SaveJournalEntryAtomic(rejected);
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED,
                writeRes.ErrorMessage ?? $"Firmware rejected write (code {writeRes.PlatformErrorCode}). Halting without retry.", rejected);
        }

        // Immediate readback verification; preserve UNKNOWN_OUTCOME on readback fail/mismatch
        var readback = _persistent.ReadVariable(profile.VariableName, profile.VariableGuid);
        if (!readback.Success)
        {
            var unknown = pending with { Status = "UNKNOWN_OUTCOME_RECONCILE_REQUIRED" };
            SaveJournalEntryAtomic(unknown);
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.ROLLBACK_REQUIRED,
                "Write succeeded but immediate readback failed. Journal preserved as UNKNOWN_OUTCOME_RECONCILE_REQUIRED.", unknown);
        }

        var rbSha = Sha256Hex(readback.Data);
        if (!string.Equals(rbSha, plan.TargetSha256, StringComparison.OrdinalIgnoreCase))
        {
            var mismatch = pending with { PostBootObservedSha256 = rbSha, Status = "UNKNOWN_OUTCOME_RECONCILE_REQUIRED" };
            SaveJournalEntryAtomic(mismatch);
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.ROLLBACK_REQUIRED,
                $"UNEXPECTED_READBACK: Expected {plan.TargetSha256}, observed {rbSha}. Further writes blocked until reconciled.", mismatch);
        }

        var written = pending with { Status = plan.IsRollback ? "ROLLBACK_WRITTEN_REBOOT_REQUIRED" : "WRITTEN_REBOOT_REQUIRED" };
        SaveJournalEntryAtomic(written);

        return new EngineResponse<TransactionJournalEntry>(
            TuningStatus.REBOOT_REQUIRED,
            $"Write and immediate readback verified ({rbSha[..12]}). Coordinated reboot required for MRC training.",
            written);
    }

    public EngineResponse<TransactionJournalEntry> VerifyTuning(string? transactionId = null)
    {
        using var txLock = TryAcquireCrossProcessLock();
        if (txLock is null)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED,
                "CONTENTION: Another transaction holds the lock.", null);
        }

        var fingerprint = ComputeMachineFingerprint(_detector.Detect(), out var id, out var fpErr);
        if (fingerprint is null)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED, fpErr!, null);
        }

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

        if (entry.DeviceIdentityFingerprint != fingerprint)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED,
                "DEVICE_MISMATCH: Transaction journal belongs to a different machine.", entry);
        }

        if (!File.Exists(entry.BaselineBackupPath) || !File.Exists(entry.TargetBackupPath))
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED,
                "BACKUP_OR_TARGET_MISSING: Required transaction artifacts are missing.", entry);
        }

        var baselineBytes = File.ReadAllBytes(entry.BaselineBackupPath);
        var targetBytes = File.ReadAllBytes(entry.TargetBackupPath);
        if (Sha256Hex(baselineBytes) != entry.BaselineSha256 || Sha256Hex(targetBytes) != entry.WrittenTargetSha256)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED,
                "BACKUP_OR_TARGET_CORRUPTED: Transaction binary SHA-256 verification failed.", entry);
        }

        var read = _persistent.ReadVariable(profile.VariableName, profile.VariableGuid);
        if (!read.Success)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED, read.ErrorMessage ?? "Read failed.", entry);
        }

        var headerErr = ValidateBufferHeader(profile, read.Data, read.Attributes);
        if (headerErr is not null)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED, headerErr, entry);
        }

        var liveSha = Sha256Hex(read.Data);
        var currentBoot = _host.GetBootSessionId();
        var isPostBoot = !string.Equals(currentBoot, entry.WriteBootSessionId, StringComparison.Ordinal);

        // Defect (2): Same-boot vs Post-boot distinction + exact target-vs-live mirror comparison
        if (!isPostBoot)
        {
            if (liveSha == entry.BaselineSha256 && entry.Status is "PENDING_WRITE" or "UNKNOWN_OUTCOME_RECONCILE_REQUIRED")
            {
                var reconciled = entry with { PostBootObservedSha256 = liveSha, Status = "RECONCILED_AT_BASELINE" };
                SaveJournalEntryAtomic(reconciled);
                return new EngineResponse<TransactionJournalEntry>(TuningStatus.OK,
                    "Reconciled pending/unknown transaction: live UEFI variable matches original baseline unchanged.", reconciled);
            }

            if (liveSha == entry.WrittenTargetSha256)
            {
                if (entry.Status is "PENDING_WRITE" or "UNKNOWN_OUTCOME_RECONCILE_REQUIRED")
                {
                    var reconciled = entry with { Status = "WRITTEN_REBOOT_REQUIRED" };
                    SaveJournalEntryAtomic(reconciled);
                    entry = reconciled;
                }
                return new EngineResponse<TransactionJournalEntry>(TuningStatus.REBOOT_REQUIRED,
                    "Still in write boot session (no reboot detected yet). Coordinated reboot required before post-boot verification.", entry);
            }

            var sameBootUnexpected = entry with { PostBootObservedSha256 = liveSha, Status = "UNKNOWN_OUTCOME_RECONCILE_REQUIRED" };
            SaveJournalEntryAtomic(sameBootUnexpected);
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.ROLLBACK_REQUIRED,
                "UNEXPECTED_SAME_BOOT_DIFF: Live variable matches neither baseline nor target on the write boot session.", sameBootUnexpected);
        }

        // Post-boot verification
        if (liveSha == entry.WrittenTargetSha256)
        {
            var postExact = entry with { PostBootObservedSha256 = liveSha, Status = "POSTBOOT_EXACT_MATCH" };
            SaveJournalEntryAtomic(postExact);
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.APPLIED_UNVERIFIED,
                $"Post-boot live state matches written target ({liveSha[..12]}). Confirm active timings with independent IMC diagnostic and integrity test.", postExact);
        }

        // Compare exact targetBytes against read.Data byte-for-byte
        var mirrorByOffset = profile.Fields.Values
            .Where(f => f.FirmwareOwnedMirror)
            .ToDictionary(f => f.Offset);

        var unexpectedDiffs = new List<string>();
        var validatedMirrors = new List<string>();
        for (var i = 0; i < targetBytes.Length; i++)
        {
            if (targetBytes[i] == read.Data[i]) continue;
            if (!mirrorByOffset.TryGetValue(i, out var mirrorSpec))
            {
                unexpectedDiffs.Add($"0x{i:x3}:target={targetBytes[i]}!=live={read.Data[i]}");
                continue;
            }

            var validMirrorValue = read.Data[i] == baselineBytes[i] ||
                (mirrorSpec.MirrorSourceOffset.HasValue && read.Data[i] == targetBytes[mirrorSpec.MirrorSourceOffset.Value]);
            if (!validMirrorValue)
            {
                unexpectedDiffs.Add($"mirror_0x{i:x3}:unexpected_live={read.Data[i]}");
            }
            else
            {
                validatedMirrors.Add($"0x{i:x3}={read.Data[i]}");
            }
        }

        if (unexpectedDiffs.Count > 0)
        {
            var bad = entry with { PostBootObservedSha256 = liveSha, Status = "UNEXPECTED_POSTBOOT_DIFF" };
            SaveJournalEntryAtomic(bad);
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.ROLLBACK_REQUIRED,
                $"UNEXPECTED_POSTBOOT_DIFF: Live variable diverged outside allowed firmware mirror values [{string.Join(", ", unexpectedDiffs)}].", bad);
        }

        var normalized = entry with { PostBootObservedSha256 = liveSha, Status = "POSTBOOT_VERIFIED_FIRMWARE_DERIVED" };
        SaveJournalEntryAtomic(normalized);
        return new EngineResponse<TransactionJournalEntry>(TuningStatus.APPLIED_UNVERIFIED,
            $"Post-boot firmware normalization verified ({liveSha[..12]}): allowed mirror updates [{string.Join(", ", validatedMirrors)}]. Firmware-derived evidence only; run integrity check and independent IMC readback.",
            normalized);
    }

    public EngineResponse<TuningPlan> PlanRollback(string? transactionId = null)
    {
        var fingerprint = ComputeMachineFingerprint(_detector.Detect(), out var id, out var fpErr);
        if (fingerprint is null)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.FAILED, fpErr!, null);
        }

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

        if (entry.DeviceIdentityFingerprint != fingerprint)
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
        if (liveSha == entry.BaselineSha256)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.VERIFIED, "System already matches saved baseline (0-byte diff).", null);
        }

        // Defect (6): Current live state MUST match the exact transaction's written target or observed/verified post-boot state!
        var matchesWrittenTarget = string.Equals(liveSha, entry.WrittenTargetSha256, StringComparison.OrdinalIgnoreCase);
        var matchesObservedState = entry.PostBootObservedSha256 is not null &&
                                   entry.Status is "POSTBOOT_VERIFIED_FIRMWARE_DERIVED" or "POSTBOOT_EXACT_MATCH" or "UNEXPECTED_POSTBOOT_DIFF" or "UNKNOWN_OUTCOME_RECONCILE_REQUIRED" &&
                                   string.Equals(liveSha, entry.PostBootObservedSha256, StringComparison.OrdinalIgnoreCase);

        if (!matchesWrittenTarget && !matchesObservedState)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.FAILED,
                $"UNRELATED_OR_STALE_STATE: Live hash ({liveSha}) does not match transaction target ({entry.WrittenTargetSha256}) or observed post-boot state ({entry.PostBootObservedSha256 ?? "none"}).", null);
        }

        var evalErr = EvaluatePayloadDiffs(profile, live.Data, backupBytes, isRollback: true, out _, out var diffs, out _);
        if (evalErr is not null)
        {
            return new EngineResponse<TuningPlan>(TuningStatus.FAILED, evalErr, null);
        }

        var riskNote = entry.BaselineRiskClass == "KNOWN_GOOD_STOCK_JEDEC"
            ? "Restores known-good JEDEC baseline."
            : "WARNING: Saved baseline itself uses Custom/Experimental timings (not stock JEDEC).";

        var plan = new TuningPlan(
            PlanId: $"rb-{Guid.NewGuid():N}"[..16],
            ProfileId: profile.ProfileId,
            Mode: ExecutionMode.PERSISTENT,
            ExpectedBaselineSha256: liveSha,
            TargetSha256: entry.BaselineSha256,
            IsRollback: true,
            RequiresReboot: true,
            ContainsExperimentalOutOfSpd: false,
            SemanticDiffs: [new SemanticDiff("rollback_to_baseline", 1, 0, false, entry.BaselineRiskClass, $"{riskNote} Target SHA-256: {entry.BaselineSha256[..12]}")],
            ByteDiffs: diffs,
            TargetBytesBase64: Convert.ToBase64String(backupBytes),
            CreatedUtc: _clock(),
            Warning: $"Rollback ({entry.BaselineRiskClass}): {riskNote} Coordinated reboot required.");

        return new EngineResponse<TuningPlan>(TuningStatus.NEEDS_APPROVAL,
            $"Rollback plan {plan.PlanId} ready ({diffs.Count} byte diff including firmware-owned mirrors, baseline={entry.BaselineRiskClass}).", plan);
    }

    public EngineResponse<IntegrityTestResult> RunIntegrityCheck(int maxSizeMb = 512)
    {
        if (maxSizeMb < SystemMemoryDiagnostics.MinIntegrityMb || maxSizeMb > SystemMemoryDiagnostics.MaxIntegrityMb)
        {
            return new EngineResponse<IntegrityTestResult>(TuningStatus.FAILED,
                $"Integrity allocation {maxSizeMb} MiB outside safe bounds [{SystemMemoryDiagnostics.MinIntegrityMb}, {SystemMemoryDiagnostics.MaxIntegrityMb}] MiB.", null);
        }

        var availMb = _host.GetAvailablePhysicalMemoryMb();
        var res = _diagnostics.RunIntegrityTest(maxSizeMb, availMb);
        return new EngineResponse<IntegrityTestResult>(
            res.Passed ? TuningStatus.VERIFIED : TuningStatus.ROLLBACK_REQUIRED,
            res.Passed
                ? $"Integrity test passed ({res.AllocatedMb} MiB allocated of {res.RequestedMb} MiB requested, {res.Passes} passes, 0 errors)."
                : $"Integrity test FAILED ({res.ErrorCount} errors) — rollback required.",
            res);
    }

    public EngineResponse<BenchmarkResult> RunBenchmark(int warmups = 2, int repetitions = 7)
    {
        var res = _diagnostics.RunBenchmark(warmups, repetitions);
        return new EngineResponse<BenchmarkResult>(TuningStatus.OK,
            $"Benchmark complete ({repetitions} reps, {warmups} warmups): median latency {res.LatencyNs.Median} ns, copy BW {res.BandwidthGbPerSec.Median} GB/s.",
            res);
    }

    private string? EvaluatePayloadDiffs(
        HardwareProfile profile,
        byte[] currentBytes,
        byte[] targetBytes,
        bool isRollback,
        out List<SemanticDiff> semanticDiffs,
        out List<ByteDiff> byteDiffs,
        out bool containsExperimentalOutOfSpd)
    {
        semanticDiffs = new List<SemanticDiff>();
        byteDiffs = ComputeByteDiffs(currentBytes, targetBytes);
        containsExperimentalOutOfSpd = false;

        var allowedBytes = new Dictionary<int, TimingFieldSpec>();
        foreach (var f in profile.Fields.Values)
        {
            var canChange = f.Writable || (isRollback && f.FirmwareOwnedMirror);
            if (!canChange) continue;
            for (var o = f.Offset; o < f.Offset + f.WidthBytes; o++) allowedBytes[o] = f;
        }

        var changedFields = new HashSet<TimingFieldSpec>();
        foreach (var bd in byteDiffs)
        {
            var off = Convert.ToInt32(bd.OffsetHex, 16);
            if (!allowedBytes.TryGetValue(off, out var spec))
            {
                return $"UNEXPECTED_OFFSET_MUTATION: Offset {bd.OffsetHex} is read-only or outside profile allowlist.";
            }
            changedFields.Add(spec);
        }

        foreach (var spec in changedFields)
        {
            var oldVal = ReadField(currentBytes, spec.Offset, spec.WidthBytes);
            var newVal = ReadField(targetBytes, spec.Offset, spec.WidthBytes);
            if (!isRollback && (newVal < spec.MinValue || newVal > spec.MaxValue))
            {
                return $"OUT_OF_RANGE: Value {newVal} for '{spec.Name}' exceeds [{spec.MinValue}, {spec.MaxValue}].";
            }

            var outOfSpd = !isRollback && spec.SpdSafeMin.HasValue && newVal < spec.SpdSafeMin.Value;
            if (outOfSpd) containsExperimentalOutOfSpd = true;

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

        return null;
    }

    private static string ClassifyBaselineRisk(HardwareProfile profile, byte[] baselineBytes)
    {
        if (profile.Fields.TryGetValue("memory_profile", out var mp) && baselineBytes[mp.Offset] != 0)
            return "CUSTOM_OR_EXPERIMENTAL_BASELINE";

        foreach (var f in profile.Fields.Values)
        {
            if (f.SpdSafeMin.HasValue && f.Writable)
            {
                var v = ReadField(baselineBytes, f.Offset, f.WidthBytes);
                if (v < f.SpdSafeMin.Value) return "CUSTOM_OR_EXPERIMENTAL_BASELINE";
            }
        }
        return "KNOWN_GOOD_STOCK_JEDEC";
    }

    private string? ValidateApproval(TuningPlan plan, OwnerApprovalToken a, bool actualContainsExperimental)
    {
        if (a.PlanId != plan.PlanId || a.ProfileId != plan.ProfileId ||
            a.ExpectedBaselineSha256 != plan.ExpectedBaselineSha256 || a.TargetSha256 != plan.TargetSha256)
            return "APPROVAL_BINDING_MISMATCH: Approval token does not match this exact plan/hashes.";
        if (_clock() > a.ExpiresUtc)
            return "APPROVAL_EXPIRED: Owner approval token has expired.";
        if (IsApprovalConsumed(a.PlanId))
            return "APPROVAL_REPLAY_REJECTED: This one-time owner approval token has already been used.";
        if (!a.MaintenanceWindowConfirmed || !a.PhysicalRecoveryRiskAccepted)
            return "APPROVAL_INCOMPLETE: Maintenance window and physical recovery risk must both be confirmed.";
        if (actualContainsExperimental && !a.ExperimentalOutOfSpdOptIn)
            return "EXPERIMENTAL_OPT_IN_REQUIRED: Recomputed diff contains out-of-SPD timings requiring explicit opt-in.";

        var secret = TryLoadProtectedSecret();
        if (secret is null)
            return "APPROVAL_KEY_UNAVAILABLE: Protected owner approval key is absent or inaccessible in current security context.";

        var expectedSig = ComputeApprovalHmac(
            secret,
            a.PlanId, a.ProfileId, a.ExpectedBaselineSha256, a.TargetSha256,
            a.ExperimentalOutOfSpdOptIn, a.MaintenanceWindowConfirmed, a.PhysicalRecoveryRiskAccepted, a.ExpiresUtc);

        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expectedSig),
                Encoding.UTF8.GetBytes(a.HmacSignatureHex ?? "")))
            return "APPROVAL_SIGNATURE_INVALID: Approval token signature verification failed (forged or tampered token rejected).";

        return null;
    }

    private static string ComputeApprovalHmac(
        byte[] secret,
        string planId, string profileId, string baseSha, string targetSha,
        bool expOptIn, bool maint, bool recovery, DateTimeOffset expires)
    {
        var payload = $"{planId}|{profileId}|{baseSha}|{targetSha}|{expOptIn}|{maint}|{recovery}|{expires.ToUnixTimeSeconds()}";
        using var hmac = new HMACSHA256(secret);
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }

    private string? ComputeMachineFingerprint(HardwareIdentity id, out HardwareIdentity resolvedId, out string? error)
    {
        resolvedId = id;
        var machineHash = _host.GetMachineUniqueIdHash();
        if (string.IsNullOrWhiteSpace(machineHash))
        {
            error = "MACHINE_IDENTITY_UNAVAILABLE: Machine-unique local identifier could not be resolved (failing closed).";
            return null;
        }
        error = null;
        return Sha256Hex(Encoding.UTF8.GetBytes($"{machineHash}|{id.SystemModel}|{id.BaseboardProduct}|{id.BiosVersion}"));
    }

    private IDisposable? TryAcquireCrossProcessLock()
    {
        var lockPath = Path.Combine(_stateDir, ".tx.lock");
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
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

    private string JournalPath => Path.Combine(_stateDir, "journal.json");
    private string ConsumedPath => Path.Combine(_authDir, "consumed_approvals.json");
    private string KeyPath => Path.Combine(_authDir, ".owner_consent.key");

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

    private void SaveJournalEntryAtomic(TransactionJournalEntry entry)
    {
        var list = LoadJournal();
        var idx = list.FindIndex(x => x.TransactionId == entry.TransactionId);
        if (idx >= 0) list[idx] = entry;
        else list.Add(entry);
        WriteDurableTextAtomic(JournalPath, JsonSerializer.Serialize(list, JsonOpts));
    }

    private bool IsApprovalConsumed(string planId)
    {
        if (!File.Exists(ConsumedPath)) return false;
        var set = JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(ConsumedPath)) ?? new();
        return set.Contains(planId);
    }

    private void MarkApprovalConsumed(string planId)
    {
        var set = File.Exists(ConsumedPath)
            ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(ConsumedPath)) ?? new()
            : new HashSet<string>();
        set.Add(planId);
        WriteDurableTextAtomic(ConsumedPath, JsonSerializer.Serialize(set, JsonOpts));
    }

    private byte[]? TryLoadProtectedSecret() => File.Exists(KeyPath) ? File.ReadAllBytes(KeyPath) : null;

    private byte[] LoadOrCreateProtectedSecret()
    {
        if (File.Exists(KeyPath)) return File.ReadAllBytes(KeyPath);
        var key = RandomNumberGenerator.GetBytes(32);
        WriteDurableFile(KeyPath, key);
        return key;
    }

    private static void WriteDurableFile(string path, byte[] data)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(data, 0, data.Length);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    private static void WriteDurableTextAtomic(string path, string content)
        => WriteDurableFile(path, Encoding.UTF8.GetBytes(content));
}
