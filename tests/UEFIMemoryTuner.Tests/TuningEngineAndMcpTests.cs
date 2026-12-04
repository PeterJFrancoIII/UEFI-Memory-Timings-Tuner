using UEFIMemoryTuner.Cli;
using UEFIMemoryTuner.Core;
using UEFIMemoryTuner.Core.Backends;
using UEFIMemoryTuner.Core.Engine;

namespace UEFIMemoryTuner.Tests;

public static class Program
{
    public static int Main()
    {
        var tests = new (string Name, Action Run)[]
        {
            ("UnsupportedIdentity_ReturnsUnsupportedProfile", UnsupportedIdentity_ReturnsUnsupportedProfile),
            ("AttributesOrLengthMismatch_FailsInspectAndPlan", AttributesOrLengthMismatch_FailsInspectAndPlan),
            ("OutOfRangeOrReadOnlyField_Rejected", OutOfRangeOrReadOnlyField_Rejected),
            ("NoRebootOnly_ReturnsLiveUnsupported_NeverSilentlyFallsBack", NoRebootOnly_ReturnsLiveUnsupported_NeverSilentlyFallsBack),
            ("ApprovalForgeryAndExpiry_Rejected", ApprovalForgeryAndExpiry_Rejected),
            ("StaleStateGuard_BlocksWriteIfLiveBufferMutated", StaleStateGuard_BlocksWriteIfLiveBufferMutated),
            ("DeniedWrite_HaltsSingleAttempt_NoRetries", DeniedWrite_HaltsSingleAttempt_NoRetries),
            ("UnexpectedReadback_ReturnsRollbackRequired", UnexpectedReadback_ReturnsRollbackRequired),
            ("FullLifecycle_Apply_PostBootFirmwareNormalization_AndRollback", FullLifecycle_Apply_PostBootFirmwareNormalization_AndRollback),
            ("CorruptedBackupOrJournal_FailsClosed", CorruptedBackupOrJournal_FailsClosed),
            ("McpStdioServer_Initialize_ToolsList_PlanAndProtocolErrors", McpStdioServer_Initialize_ToolsList_PlanAndProtocolErrors),
            ("ShippedWindowsBackend_UnconditionallyDisablesWritesInAlpha", ShippedWindowsBackend_UnconditionallyDisablesWritesInAlpha)
        };

        var passed = 0;
        var failed = 0;
        foreach (var (name, run) in tests)
        {
            try
            {
                run();
                Console.WriteLine($"[PASS] {name}");
                passed++;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}");
                failed++;
            }
        }

        Console.WriteLine($"\nTOTAL: {passed} passed, {failed} failed.");
        return failed == 0 ? 0 : 1;
    }

    private static void AssertEqual<T>(T expected, T actual, string msg = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"Expected '{expected}', got '{actual}'. {msg}");
    }

    private static void AssertTrue(bool cond, string msg = "")
    {
        if (!cond) throw new Exception($"Expected true. {msg}");
    }

    private static void AssertContains(string sub, string text)
    {
        if (!text.Contains(sub, StringComparison.Ordinal))
            throw new Exception($"Expected '{text}' to contain '{sub}'.");
    }

    private static (TuningEngine engine, MockHardwareDetector det, MockPersistentBackend pers, string dir, Action<TimeSpan> advance) Create()
    {
        var dir = Path.Combine(Path.GetTempPath(), "uefi-tuner-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var now = new DateTimeOffset(2026, 12, 4, 8, 0, 0, TimeSpan.Zero);
        var det = new MockHardwareDetector();
        var pers = new MockPersistentBackend();
        var engine = new TuningEngine(det, pers, new NullRuntimeTimingBackend(), new MockDiagnostics(), dir, clock: () => now);
        return (engine, det, pers, dir, delta => now = now.Add(delta));
    }

    private static void UnsupportedIdentity_ReturnsUnsupportedProfile()
    {
        var (engine, det, _, dir, _) = Create();
        try
        {
            det.Identity = det.Identity with { BiosVersion = "UNKNOWN_BIOS" };
            AssertEqual(TuningStatus.UNSUPPORTED_PROFILE, engine.DetectHardware().Status);
            AssertEqual(TuningStatus.UNSUPPORTED_PROFILE, engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }).Status);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void AttributesOrLengthMismatch_FailsInspectAndPlan()
    {
        var (engine, _, pers, dir, _) = Create();
        try
        {
            pers.Attributes = 0x3;
            AssertEqual(TuningStatus.FAILED, engine.InspectTimings().Status);
            pers.Attributes = 0x7;
            pers.Buffer = new byte[539];
            AssertEqual(TuningStatus.FAILED, engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }).Status);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void OutOfRangeOrReadOnlyField_Rejected()
    {
        var (engine, _, _, dir, _) = Create();
        try
        {
            AssertEqual(TuningStatus.FAILED, engine.PlanTuning(new Dictionary<string, int> { ["tCL"] = 12 }).Status);
            AssertEqual(TuningStatus.FAILED, engine.PlanTuning(new Dictionary<string, int> { ["memory_voltage_mv"] = 1350 }).Status);
            AssertEqual(TuningStatus.FAILED, engine.PlanTuning(new Dictionary<string, int> { ["memory_ratio"] = 11 }).Status);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void NoRebootOnly_ReturnsLiveUnsupported_NeverSilentlyFallsBack()
    {
        var (engine, _, _, dir, _) = Create();
        try
        {
            var res = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }, preferLive: true, noRebootOnly: true);
            AssertEqual(TuningStatus.LIVE_UNSUPPORTED, res.Status);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void ApprovalForgeryAndExpiry_Rejected()
    {
        var (engine, _, _, dir, advance) = Create();
        try
        {
            var plan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1, ["tCL"] = 18 }).Data!;
            AssertTrue(plan.ContainsExperimentalOutOfSpd);

            var forged = new OwnerApprovalToken(plan.PlanId, plan.ProfileId, plan.ExpectedBaselineSha256, plan.TargetSha256,
                true, true, true, DateTimeOffset.UtcNow.AddMinutes(10), "DEADBEEF");
            AssertEqual(TuningStatus.NEEDS_APPROVAL, engine.ApplyApprovedPlan(plan, forged, dryRun: false).Status);

            var noExp = engine.IssueLocalOwnerApproval(plan, false, true, true);
            AssertEqual(TuningStatus.NEEDS_APPROVAL, engine.ApplyApprovedPlan(plan, noExp, dryRun: false).Status);

            var valid = engine.IssueLocalOwnerApproval(plan, true, true, true, TimeSpan.FromMinutes(5));
            advance(TimeSpan.FromMinutes(6));
            AssertEqual(TuningStatus.NEEDS_APPROVAL, engine.ApplyApprovedPlan(plan, valid, dryRun: false).Status);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void StaleStateGuard_BlocksWriteIfLiveBufferMutated()
    {
        var (engine, _, pers, dir, _) = Create();
        try
        {
            var plan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }).Data!;
            var token = engine.IssueLocalOwnerApproval(plan, false, true, true);
            pers.Buffer[0x050] ^= 0xFF;
            var res = engine.ApplyApprovedPlan(plan, token, dryRun: false);
            AssertEqual(TuningStatus.FAILED, res.Status);
            AssertContains("STALE_STATE_GUARD", res.Message);
            AssertEqual(0, pers.WriteCallCount);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void DeniedWrite_HaltsSingleAttempt_NoRetries()
    {
        var (engine, _, pers, dir, _) = Create();
        try
        {
            pers.DenyWrites = true;
            var plan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }).Data!;
            var token = engine.IssueLocalOwnerApproval(plan, false, true, true);
            var res = engine.ApplyApprovedPlan(plan, token, dryRun: false);
            AssertEqual(TuningStatus.FAILED, res.Status);
            AssertEqual(1, pers.WriteCallCount);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void UnexpectedReadback_ReturnsRollbackRequired()
    {
        var (engine, _, pers, dir, _) = Create();
        try
        {
            pers.CorruptReadbackAfterWrite = true;
            var plan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }).Data!;
            var token = engine.IssueLocalOwnerApproval(plan, false, true, true);
            var res = engine.ApplyApprovedPlan(plan, token, dryRun: false);
            AssertEqual(TuningStatus.ROLLBACK_REQUIRED, res.Status);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void FullLifecycle_Apply_PostBootFirmwareNormalization_AndRollback()
    {
        var (engine, _, pers, dir, _) = Create();
        try
        {
            var originalSha = TuningEngine.Sha256Hex(pers.Buffer);
            var plan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1, ["tCL"] = 18 }).Data!;
            var token = engine.IssueLocalOwnerApproval(plan, true, true, true);

            AssertEqual(TuningStatus.OK, engine.ApplyApprovedPlan(plan, token, dryRun: true).Status);
            AssertEqual(0, pers.WriteCallCount);

            var apply = engine.ApplyApprovedPlan(plan, token, dryRun: false);
            AssertEqual(TuningStatus.REBOOT_REQUIRED, apply.Status);
            AssertEqual(1, pers.WriteCallCount);

            pers.Buffer[0x024] = 18;
            var verify = engine.VerifyTuning(apply.Data!.TransactionId);
            AssertEqual(TuningStatus.APPLIED_UNVERIFIED, verify.Status);
            AssertContains("0x024=18", verify.Message);

            var rbPlan = engine.PlanRollback(apply.Data!.TransactionId);
            AssertEqual(TuningStatus.NEEDS_APPROVAL, rbPlan.Status);
            AssertEqual(3, rbPlan.Data!.ByteDiffs.Count);
            AssertEqual(originalSha, rbPlan.Data.TargetSha256);

            var rbToken = engine.IssueLocalOwnerApproval(rbPlan.Data, false, true, true);
            var rbApply = engine.ApplyApprovedPlan(rbPlan.Data, rbToken, dryRun: false);
            AssertEqual(TuningStatus.REBOOT_REQUIRED, rbApply.Status);
            AssertEqual(originalSha, TuningEngine.Sha256Hex(pers.Buffer));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void CorruptedBackupOrJournal_FailsClosed()
    {
        var (engine, _, _, dir, _) = Create();
        try
        {
            var plan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }).Data!;
            var token = engine.IssueLocalOwnerApproval(plan, false, true, true);
            var apply = engine.ApplyApprovedPlan(plan, token, dryRun: false);

            File.WriteAllBytes(apply.Data!.BaselineBackupPath, new byte[540]);
            var rb = engine.PlanRollback(apply.Data.TransactionId);
            AssertEqual(TuningStatus.FAILED, rb.Status);
            AssertContains("BACKUP_CORRUPTED", rb.Message);

            File.WriteAllText(Path.Combine(dir, "journal.json"), "{ invalid json");
            var threw = false;
            try { engine.PlanRollback(); } catch (InvalidDataException) { threw = true; }
            AssertTrue(threw, "Expected InvalidDataException on corrupted journal");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void McpStdioServer_Initialize_ToolsList_PlanAndProtocolErrors()
    {
        var (engine, _, _, dir, _) = Create();
        try
        {
            var mcp = new McpServer(engine, TextReader.Null, TextWriter.Null, TextWriter.Null);
            var init = mcp.HandleLine("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""")!;
            AssertContains("uefi-memory-tuner", init);

            var list = mcp.HandleLine("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""")!;
            AssertContains("detect_hardware", list);
            AssertContains("plan_tuning", list);
            AssertContains("rollback_approved_plan", list);

            var noRebootCall = mcp.HandleLine("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"plan_tuning","arguments":{"changes":{"memory_profile":1},"noRebootOnly":true}}}""")!;
            AssertContains("LIVE_UNSUPPORTED", noRebootCall);

            var badJson = mcp.HandleLine("{not-json")!;
            AssertContains("-32700", badJson);

            var badMethod = mcp.HandleLine("""{"jsonrpc":"2.0","id":4,"method":"unknown/method"}""")!;
            AssertContains("-32601", badMethod);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void ShippedWindowsBackend_UnconditionallyDisablesWritesInAlpha()
    {
        var shipped = new WindowsUefiPersistentBackend();
        AssertTrue(!shipped.IsWriteCompiledEnabled, "Shipped alpha backend must unconditionally disable writes.");
        var res = shipped.WriteVariable("SaSetup", "{72c5e28c-7783-43a1-8767-fad73fccafa4}", new byte[540], 0x7);
        AssertTrue(!res.Success, "Shipped alpha write must fail closed.");
        AssertContains("COMPILED_WRITE_DISABLED_ALPHA", res.ErrorMessage ?? "");
    }
}
