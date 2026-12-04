using System.Text.Json;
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
            ("ApprovalForgeryExpiryAndReplay_Rejected", ApprovalForgeryExpiryAndReplay_Rejected),
            ("CallerTamperedPlanMetadata_RecomputedAndRejected", CallerTamperedPlanMetadata_RecomputedAndRejected),
            ("StaleStateGuard_BlocksWriteIfLiveBufferMutated", StaleStateGuard_BlocksWriteIfLiveBufferMutated),
            ("DeniedWrite_HaltsSingleAttempt_NoRetries", DeniedWrite_HaltsSingleAttempt_NoRetries),
            ("PreWriteDurableJournalAndReadbackFailure_BlocksUntilReconciled", PreWriteDurableJournalAndReadbackFailure_BlocksUntilReconciled),
            ("WrongDeviceSameProfile_FailsClosed", WrongDeviceSameProfile_FailsClosed),
            ("MissingMachineUniqueId_FailsClosed", MissingMachineUniqueId_FailsClosed),
            ("CrossProcessLockContention_BlocksSecondWriter", CrossProcessLockContention_BlocksSecondWriter),
            ("VerifyTuning_SameBootVsPostBoot_AndUnexpectedDiff", VerifyTuning_SameBootVsPostBoot_AndUnexpectedDiff),
            ("Rollback_RejectsUnrelatedState_ExecutesExactTarget", Rollback_RejectsUnrelatedState_ExecutesExactTarget),
            ("CorruptedBackupOrJournal_FailsClosed", CorruptedBackupOrJournal_FailsClosed),
            ("CliBoundary_RefusesPipedConsent_NonzeroFailureExitCodes", CliBoundary_RefusesPipedConsent_NonzeroFailureExitCodes),
            ("McpStdioServer_Initialize_ToolsList_IntegrityAndProtocolErrors", McpStdioServer_Initialize_ToolsList_IntegrityAndProtocolErrors),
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
                Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}\n{ex.StackTrace}");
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

    private static (TuningEngine engine, MockHardwareDetector det, MockPersistentBackend pers, MockHostEnvironment host, string dir, Action<TimeSpan> advance) Create(
        IPersistentFirmwareBackend? overrideBackend = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "uefi-tuner-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var now = new DateTimeOffset(2026, 12, 4, 8, 0, 0, TimeSpan.Zero);
        var det = new MockHardwareDetector();
        var pers = new MockPersistentBackend();
        var host = new MockHostEnvironment(Path.Combine(dir, "auth"));
        var engine = new TuningEngine(det, overrideBackend ?? pers, new NullRuntimeTimingBackend(), new MockDiagnostics(), host, Path.Combine(dir, "state"), () => now);
        return (engine, det, pers, host, dir, delta => now = now.Add(delta));
    }

    private static void UnsupportedIdentity_ReturnsUnsupportedProfile()
    {
        var (engine, det, _, _, dir, _) = Create();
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
        var (engine, _, pers, _, dir, _) = Create();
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
        var (engine, _, _, _, dir, _) = Create();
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
        var (engine, _, _, _, dir, _) = Create();
        try
        {
            var res = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }, preferLive: true, noRebootOnly: true);
            AssertEqual(TuningStatus.LIVE_UNSUPPORTED, res.Status);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void ApprovalForgeryExpiryAndReplay_Rejected()
    {
        var (engine, _, pers, _, dir, advance) = Create();
        try
        {
            var plan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1, ["tCL"] = 18 }).Data!;
            AssertTrue(plan.ContainsExperimentalOutOfSpd);

            // 1. Forged signature rejected
            var forged = new OwnerApprovalToken(plan.PlanId, plan.ProfileId, plan.ExpectedBaselineSha256, plan.TargetSha256,
                true, true, true, DateTimeOffset.UtcNow.AddMinutes(10), "DEADBEEF");
            AssertEqual(TuningStatus.NEEDS_APPROVAL, engine.ApplyApprovedPlan(plan, forged, dryRun: false).Status);

            // 2. Missing experimental opt-in rejected
            var noExp = engine.MintOwnerApprovalFromInteractiveConsent(plan, false, true, true);
            AssertEqual(TuningStatus.NEEDS_APPROVAL, engine.ApplyApprovedPlan(plan, noExp, dryRun: false).Status);

            // 3. Expired token rejected
            var expired = engine.MintOwnerApprovalFromInteractiveConsent(plan, true, true, true, TimeSpan.FromMinutes(2));
            advance(TimeSpan.FromMinutes(3));
            AssertEqual(TuningStatus.NEEDS_APPROVAL, engine.ApplyApprovedPlan(plan, expired, dryRun: false).Status);

            // 4. Replay of already-consumed one-time token rejected even if live buffer matches baseline
            var planA = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }).Data!;
            var tokenA = engine.MintOwnerApprovalFromInteractiveConsent(planA, false, true, true);
            AssertEqual(TuningStatus.REBOOT_REQUIRED, engine.ApplyApprovedPlan(planA, tokenA, dryRun: false).Status);
            pers.Buffer[0x134] = 0; // revert mock memory back to baseline so stale-state guard won't mask replay guard
            var replay = engine.ApplyApprovedPlan(planA, tokenA, dryRun: false);
            AssertEqual(TuningStatus.NEEDS_APPROVAL, replay.Status);
            AssertContains("APPROVAL_REPLAY_REJECTED", replay.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void CallerTamperedPlanMetadata_RecomputedAndRejected()
    {
        var (engine, _, _, _, dir, _) = Create();
        try
        {
            // Caller passes a plan claiming ContainsExperimentalOutOfSpd=false & harmless SemanticDiffs while payload sets tCL=18
            var realPlan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1, ["tCL"] = 18 }).Data!;
            var spoofedPlan = realPlan with { ContainsExperimentalOutOfSpd = false };
            var tokenWithoutExp = engine.MintOwnerApprovalFromInteractiveConsent(spoofedPlan, experimentalOutOfSpdOptIn: false, true, true);
            var res = engine.ApplyApprovedPlan(spoofedPlan, tokenWithoutExp, dryRun: false);
            AssertEqual(TuningStatus.NEEDS_APPROVAL, res.Status);
            AssertContains("EXPERIMENTAL_OPT_IN_REQUIRED", res.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void StaleStateGuard_BlocksWriteIfLiveBufferMutated()
    {
        var (engine, _, pers, _, dir, _) = Create();
        try
        {
            var plan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }).Data!;
            var token = engine.MintOwnerApprovalFromInteractiveConsent(plan, false, true, true);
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
        var (engine, _, pers, _, dir, _) = Create();
        try
        {
            pers.DenyWrites = true;
            var plan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }).Data!;
            var token = engine.MintOwnerApprovalFromInteractiveConsent(plan, false, true, true);
            var res = engine.ApplyApprovedPlan(plan, token, dryRun: false);
            AssertEqual(TuningStatus.FAILED, res.Status);
            AssertEqual(1, pers.WriteCallCount);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void PreWriteDurableJournalAndReadbackFailure_BlocksUntilReconciled()
    {
        var dir = Path.Combine(Path.GetTempPath(), "uefi-tuner-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var pers = new MockPersistentBackend { FailReadbackAfterWrite = true };
            var wrap = new FailReadbackWrapperBackend(pers);
            var det = new MockHardwareDetector();
            var host = new MockHostEnvironment(Path.Combine(dir, "auth"));
            var engine = new TuningEngine(det, wrap, new NullRuntimeTimingBackend(), new MockDiagnostics(), host, Path.Combine(dir, "state"));

            // Verify OnBeforeWrite sees PENDING_WRITE journal ALREADY persisted on disk!
            var seenPending = false;
            pers.OnBeforeWrite = () =>
            {
                var jText = File.ReadAllText(Path.Combine(dir, "state", "journal.json"));
                seenPending = jText.Contains("PENDING_WRITE", StringComparison.Ordinal);
            };

            var plan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }).Data!;
            var token = engine.MintOwnerApprovalFromInteractiveConsent(plan, false, true, true);
            var apply = engine.ApplyApprovedPlan(plan, token, dryRun: false);
            AssertTrue(seenPending, "Journal must persist PENDING_WRITE BEFORE hardware write!");
            AssertEqual(TuningStatus.ROLLBACK_REQUIRED, apply.Status);
            AssertContains("UNKNOWN_OUTCOME_RECONCILE_REQUIRED", apply.Message);

            // Clear simulated readback fault, verify second forward write is STILL blocked until reconciled
            pers.FailReadbackAfterWrite = false;
            var plan2 = engine.PlanTuning(new Dictionary<string, int> { ["tCL"] = 20 }).Data!;
            var tok2 = engine.MintOwnerApprovalFromInteractiveConsent(plan2, false, true, true);
            var blocked = engine.ApplyApprovedPlan(plan2, tok2, dryRun: false);
            AssertEqual(TuningStatus.ROLLBACK_REQUIRED, blocked.Status);
            AssertContains("UNRECONCILED_TRANSACTION", blocked.Message);

            // Reconcile via verify_tuning
            var rec = engine.VerifyTuning(apply.Data!.TransactionId);
            AssertEqual(TuningStatus.REBOOT_REQUIRED, rec.Status);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void WrongDeviceSameProfile_FailsClosed()
    {
        var (engine, _, _, host, dir, _) = Create();
        try
        {
            var plan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }).Data!;
            var token = engine.MintOwnerApprovalFromInteractiveConsent(plan, false, true, true);
            AssertEqual(TuningStatus.REBOOT_REQUIRED, engine.ApplyApprovedPlan(plan, token, dryRun: false).Status);

            // Same model/board/BIOS, DIFFERENT unique machine ID!
            host.MachineUniqueIdHash = "DIFFERENT_LEGION5_UNIT_HASH";
            AssertEqual(TuningStatus.FAILED, engine.VerifyTuning().Status);
            var rb = engine.PlanRollback();
            AssertEqual(TuningStatus.FAILED, rb.Status);
            AssertContains("DEVICE_MISMATCH", rb.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void MissingMachineUniqueId_FailsClosed()
    {
        var (engine, _, _, host, dir, _) = Create();
        try
        {
            host.MachineUniqueIdHash = null;
            var plan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }).Data!;
            var token = engine.MintOwnerApprovalFromInteractiveConsent(plan, false, true, true);
            var res = engine.ApplyApprovedPlan(plan, token, dryRun: true);
            AssertEqual(TuningStatus.FAILED, res.Status);
            AssertContains("MACHINE_IDENTITY_UNAVAILABLE", res.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void CrossProcessLockContention_BlocksSecondWriter()
    {
        var (engine1, _, pers, host, dir, _) = Create();
        try
        {
            var engine2 = new TuningEngine(new MockHardwareDetector(), pers, new NullRuntimeTimingBackend(), new MockDiagnostics(), host, Path.Combine(dir, "state"));
            var p1 = engine1.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }).Data!;
            var t1 = engine1.MintOwnerApprovalFromInteractiveConsent(p1, false, true, true);
            var p2 = engine2.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }).Data!;
            var t2 = engine2.MintOwnerApprovalFromInteractiveConsent(p2, false, true, true);

            TuningStatus? secondStatus = null;
            pers.OnBeforeWrite = () =>
            {
                // While engine1 holds the OS file lock inside ApplyApprovedPlan, engine2 must fail with contention
                secondStatus = engine2.ApplyApprovedPlan(p2, t2, dryRun: true).Status;
            };

            AssertEqual(TuningStatus.REBOOT_REQUIRED, engine1.ApplyApprovedPlan(p1, t1, dryRun: false).Status);
            AssertEqual(TuningStatus.FAILED, secondStatus);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void VerifyTuning_SameBootVsPostBoot_AndUnexpectedDiff()
    {
        var (engine, _, pers, host, dir, _) = Create();
        try
        {
            var plan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1, ["tCL"] = 18 }).Data!;
            var token = engine.MintOwnerApprovalFromInteractiveConsent(plan, true, true, true);
            var apply = engine.ApplyApprovedPlan(plan, token, dryRun: false);

            // Same boot -> still REBOOT_REQUIRED, NOT postboot verified
            var sameBoot = engine.VerifyTuning(apply.Data!.TransactionId);
            AssertEqual(TuningStatus.REBOOT_REQUIRED, sameBoot.Status);

            // Simulate reboot + unexpected firmware revert of tCL (+0x010 = 19 instead of 18!)
            host.BootSessionId = "boot-002";
            pers.Buffer[0x010] = 19;
            var badPost = engine.VerifyTuning(apply.Data!.TransactionId);
            AssertEqual(TuningStatus.ROLLBACK_REQUIRED, badPost.Status);
            AssertContains("UNEXPECTED_POSTBOOT_DIFF", badPost.Message);

            // Correct mirror update (+0x010 = 18, +0x024 = 18)
            pers.Buffer[0x010] = 18;
            pers.Buffer[0x024] = 18;
            var goodPost = engine.VerifyTuning(apply.Data!.TransactionId);
            AssertEqual(TuningStatus.APPLIED_UNVERIFIED, goodPost.Status);
            AssertContains("0x024=18", goodPost.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void Rollback_RejectsUnrelatedState_ExecutesExactTarget()
    {
        var (engine, _, pers, host, dir, _) = Create();
        try
        {
            var originalSha = TuningEngine.Sha256Hex(pers.Buffer);
            var plan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1, ["tCL"] = 18 }).Data!;
            var token = engine.MintOwnerApprovalFromInteractiveConsent(plan, true, true, true);
            var apply = engine.ApplyApprovedPlan(plan, token, dryRun: false);
            host.BootSessionId = "boot-002";
            pers.Buffer[0x024] = 18;
            AssertEqual(TuningStatus.APPLIED_UNVERIFIED, engine.VerifyTuning(apply.Data!.TransactionId).Status);

            // Unrelated mutation on writable byte must fail PlanRollback
            pers.Buffer[0x010] = 20;
            var badRb = engine.PlanRollback(apply.Data!.TransactionId);
            AssertEqual(TuningStatus.FAILED, badRb.Status);
            AssertContains("UNRELATED_OR_STALE_STATE", badRb.Message);

            // Restore observed postboot state and execute rollback
            pers.Buffer[0x010] = 18;
            var rbPlan = engine.PlanRollback(apply.Data!.TransactionId);
            AssertEqual(TuningStatus.NEEDS_APPROVAL, rbPlan.Status);
            AssertEqual(3, rbPlan.Data!.ByteDiffs.Count);
            AssertEqual(originalSha, rbPlan.Data.TargetSha256);

            var rbToken = engine.MintOwnerApprovalFromInteractiveConsent(rbPlan.Data, false, true, true);
            var rbApply = engine.ApplyApprovedPlan(rbPlan.Data, rbToken, dryRun: false);
            AssertEqual(TuningStatus.REBOOT_REQUIRED, rbApply.Status);
            AssertEqual(originalSha, TuningEngine.Sha256Hex(pers.Buffer));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void CorruptedBackupOrJournal_FailsClosed()
    {
        var (engine, _, _, _, dir, _) = Create();
        try
        {
            var plan = engine.PlanTuning(new Dictionary<string, int> { ["memory_profile"] = 1 }).Data!;
            var token = engine.MintOwnerApprovalFromInteractiveConsent(plan, false, true, true);
            var apply = engine.ApplyApprovedPlan(plan, token, dryRun: false);

            File.WriteAllBytes(apply.Data!.BaselineBackupPath, new byte[540]);
            var rb = engine.PlanRollback(apply.Data.TransactionId);
            AssertEqual(TuningStatus.FAILED, rb.Status);
            AssertContains("BACKUP_CORRUPTED", rb.Message);

            File.WriteAllText(Path.Combine(dir, "state", "journal.json"), "{ invalid json");
            var threw = false;
            try { engine.PlanRollback(); } catch (InvalidDataException) { threw = true; }
            AssertTrue(threw, "Expected InvalidDataException on corrupted journal");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void CliBoundary_RefusesPipedConsent_NonzeroFailureExitCodes()
    {
        var (engine, _, _, _, dir, _) = Create();
        try
        {
            var planPath = Path.Combine(dir, "plan.json");
            var authPath = Path.Combine(dir, "approval.json");

            // Plan succeeds (exit 0)
            var rcPlan = UEFIMemoryTuner.Cli.Program.RunWithEngineAsync(engine, ["plan", "--no-reboot", "memory_profile=1"]).Result;
            AssertEqual(1, rcPlan, "--no-reboot plan on unsupported live must return nonzero");

            rcPlan = UEFIMemoryTuner.Cli.Program.RunWithEngineAsync(engine, ["plan", "memory_profile=1", "--out", planPath]).Result;
            AssertEqual(0, rcPlan);

            // Piped / redirected 'authorize' must refuse (exit 1, no approval minted)
            var rcAuth = UEFIMemoryTuner.Cli.Program.RunWithEngineAsync(
                engine,
                ["authorize", "--plan-file", planPath, "--out", authPath, "--confirm-maintenance", "--accept-recovery-risk"],
                isInputRedirectedOverride: () => true).Result;
            AssertEqual(1, rcAuth);
            AssertTrue(!File.Exists(authPath));

            // Calling apply without approval must return nonzero (exit 1)
            var rcApplyNoTok = UEFIMemoryTuner.Cli.Program.RunWithEngineAsync(
                engine,
                ["apply", "--plan-file", planPath, "--execute"]).Result;
            AssertEqual(1, rcApplyNoTok);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void McpStdioServer_Initialize_ToolsList_IntegrityAndProtocolErrors()
    {
        var (engine, _, _, _, dir, _) = Create();
        try
        {
            var mcp = new McpServer(engine, TextReader.Null, TextWriter.Null, TextWriter.Null);
            var init = mcp.HandleLine("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""")!;
            AssertContains("uefi-memory-tuner", init);

            var list = mcp.HandleLine("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""")!;
            AssertContains("run_integrity_test", list);
            AssertContains("rollback_approved_plan", list);

            var integrity = mcp.HandleLine("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"run_integrity_test","arguments":{"maxSizeMb":128}}}""")!;
            AssertContains("VERIFIED", integrity);

            var badIntegrity = mcp.HandleLine("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"run_integrity_test","arguments":{"maxSizeMb":99999}}}""")!;
            AssertContains("FAILED", badIntegrity);

            var noRebootCall = mcp.HandleLine("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"plan_tuning","arguments":{"changes":{"memory_profile":1},"noRebootOnly":true}}}""")!;
            AssertContains("LIVE_UNSUPPORTED", noRebootCall);

            var badJson = mcp.HandleLine("{not-json")!;
            AssertContains("-32700", badJson);

            var badMethod = mcp.HandleLine("""{"jsonrpc":"2.0","id":6,"method":"unknown/method"}""")!;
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
