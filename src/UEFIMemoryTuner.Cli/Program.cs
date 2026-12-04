using System.Text.Json;
using UEFIMemoryTuner.Core;
using UEFIMemoryTuner.Core.Backends;
using UEFIMemoryTuner.Core.Engine;

namespace UEFIMemoryTuner.Cli;

public static class Program
{
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        var engine = new TuningEngine(
            new WindowsHardwareDetector(),
            new WindowsUefiPersistentBackend(), // v0.1.0-alpha.2: compiled writes unconditionally disabled
            new NullRuntimeTimingBackend(),
            new SystemMemoryDiagnostics(),
            new SystemHostEnvironment());

        return await RunWithEngineAsync(engine, args);
    }

    /// <summary>
    /// Testable CLI entrypoint supporting exact exit-code assertions and interactive consent boundary checks.
    /// </summary>
    public static async Task<int> RunWithEngineAsync(
        TuningEngine engine,
        string[] args,
        Func<bool>? isInputRedirectedOverride = null,
        TextReader? interactiveInput = null)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        var cmd = args[0].ToLowerInvariant();
        switch (cmd)
        {
            case "detect":
                return PrintAndExit(engine.DetectHardware());

            case "inspect":
                return PrintAndExit(engine.InspectTimings());

            case "capabilities":
                return PrintAndExit(engine.GetCapabilities());

            case "plan":
            {
                var changes = ParseFieldArgs(args.Skip(1));
                var noReboot = HasFlag(args, "--no-reboot");
                var outPath = GetOptionValue(args, "--out");
                var res = engine.PlanTuning(changes, preferLive: true, noRebootOnly: noReboot);
                if (res.Data is not null && outPath is not null)
                {
                    File.WriteAllText(outPath, JsonSerializer.Serialize(res.Data, PrettyJson));
                }
                return PrintPlanAndExit(res);
            }

            case "authorize":
            {
                // Defect (5): Interactive owner-only consent boundary — rejects piped/non-interactive stdin!
                var redirected = isInputRedirectedOverride?.Invoke() ?? Console.IsInputRedirected;
                if (redirected)
                {
                    Print(new EngineResponse<object>(TuningStatus.NEEDS_APPROVAL,
                        "INTERACTIVE_CONSOLE_REQUIRED: 'authorize' refuses non-interactive/piped input. Owner must confirm at an interactive console.", null));
                    return 1;
                }

                var planFile = GetOptionValue(args, "--plan-file");
                var outFile = GetOptionValue(args, "--out");
                if (string.IsNullOrWhiteSpace(planFile) || !File.Exists(planFile) || string.IsNullOrWhiteSpace(outFile))
                {
                    Print(new EngineResponse<object>(TuningStatus.FAILED,
                        "Usage: UEFIMemoryTuner authorize --plan-file <plan.json> --out <approval.json> [--confirm-maintenance] [--accept-recovery-risk] [--accept-experimental-spd]", null));
                    return 1;
                }

                var plan = JsonSerializer.Deserialize<TuningPlan>(File.ReadAllText(planFile), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (plan is null)
                {
                    Print(new EngineResponse<object>(TuningStatus.FAILED, "Could not deserialize plan file.", null));
                    return 1;
                }

                var maint = HasFlag(args, "--confirm-maintenance");
                var recovery = HasFlag(args, "--accept-recovery-risk");
                var expOptIn = HasFlag(args, "--accept-experimental-spd");
                if (!maint || !recovery)
                {
                    Print(new EngineResponse<object>(TuningStatus.NEEDS_APPROVAL,
                        "Both --confirm-maintenance and --accept-recovery-risk flags must be explicitly affirmed alongside interactive typing confirmation.", null));
                    return 1;
                }

                Console.Error.WriteLine($"[OWNER CONSENT] Plan={plan.PlanId} | Profile={plan.ProfileId} | Baseline={plan.ExpectedBaselineSha256[..12]} -> Target={plan.TargetSha256[..12]} | Rollback={plan.IsRollback}");
                Console.Error.WriteLine($"[OWNER CONSENT] Warning: {plan.Warning}");
                Console.Error.Write($"Type 'APPROVE {plan.PlanId}' to mint one-time local consent token: ");
                var typed = (interactiveInput ?? Console.In).ReadLine()?.Trim();
                if (!string.Equals(typed, $"APPROVE {plan.PlanId}", StringComparison.Ordinal))
                {
                    Print(new EngineResponse<object>(TuningStatus.NEEDS_APPROVAL, "Owner confirmation aborted (mismatch).", null));
                    return 1;
                }

                var token = engine.MintOwnerApprovalFromInteractiveConsent(plan, expOptIn, maint, recovery);
                File.WriteAllText(outFile, JsonSerializer.Serialize(token, PrettyJson));
                Print(new EngineResponse<OwnerApprovalToken>(TuningStatus.OK, $"One-time approval token saved to {outFile}.", token));
                return 0;
            }

            case "apply":
            case "rollback":
            {
                var isRollbackCmd = cmd == "rollback";
                var execute = HasFlag(args, "--execute");
                var planFile = GetOptionValue(args, "--plan-file");
                var approvalFile = GetOptionValue(args, "--approval-file");
                var outPath = GetOptionValue(args, "--out");

                // Defect (5) & (6): Never mint consent from CLI flags! Require explicit --plan-file + --approval-file to execute.
                if (isRollbackCmd && planFile is null && !execute)
                {
                    var rbRes = engine.PlanRollback(GetOptionValue(args, "--tx"));
                    if (rbRes.Data is not null && outPath is not null)
                    {
                        File.WriteAllText(outPath, JsonSerializer.Serialize(rbRes.Data, PrettyJson));
                    }
                    return PrintPlanAndExit(rbRes);
                }

                if (string.IsNullOrWhiteSpace(planFile) || !File.Exists(planFile))
                {
                    Print(new EngineResponse<object>(TuningStatus.FAILED,
                        isRollbackCmd
                            ? "To plan rollback: 'rollback [--tx <id>] --out rollback_plan.json'. To execute: 'rollback --plan-file rollback_plan.json --approval-file approval.json [--execute]'."
                            : "Missing --plan-file <plan.json>. CLI flags cannot mint consent; stage via 'plan --out plan.json' then run interactive 'authorize'.", null));
                    return 1;
                }

                var plan = JsonSerializer.Deserialize<TuningPlan>(File.ReadAllText(planFile), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (plan is null)
                {
                    Print(new EngineResponse<object>(TuningStatus.FAILED, "Could not deserialize plan file.", null));
                    return 1;
                }

                if (plan.IsRollback != isRollbackCmd)
                {
                    Print(new EngineResponse<object>(TuningStatus.FAILED,
                        isRollbackCmd ? "Provided plan is not a rollback plan." : "Provided plan is a rollback plan; use 'rollback'.", null));
                    return 1;
                }

                OwnerApprovalToken? token = null;
                if (!string.IsNullOrWhiteSpace(approvalFile))
                {
                    if (!File.Exists(approvalFile))
                    {
                        Print(new EngineResponse<object>(TuningStatus.FAILED, $"Approval file not found: {approvalFile}", null));
                        return 1;
                    }
                    token = JsonSerializer.Deserialize<OwnerApprovalToken>(File.ReadAllText(approvalFile), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }

                var applyRes = engine.ApplyApprovedPlan(plan, token, dryRun: !execute);
                return PrintAndExit(applyRes);
            }

            case "verify":
                return PrintAndExit(engine.VerifyTuning(GetOptionValue(args, "--tx")));

            case "integrity":
            {
                var sizeStr = GetOptionValue(args, "--size-mb");
                var sizeMb = int.TryParse(sizeStr, out var s) ? s : 512;
                return PrintAndExit(engine.RunIntegrityCheck(sizeMb));
            }

            case "benchmark":
                return PrintAndExit(engine.RunBenchmark(warmups: 2, repetitions: 7));

            case "mcp":
            {
                var server = new McpServer(engine, Console.In, Console.Out, Console.Error);
                await server.RunAsync();
                return 0;
            }

            default:
                Console.Error.WriteLine($"Unknown command: {cmd}");
                PrintUsage();
                return 2;
        }
    }

    private static int PrintPlanAndExit<T>(EngineResponse<T> res)
    {
        Print(res);
        return res.Status is TuningStatus.OK or TuningStatus.VERIFIED or TuningStatus.NEEDS_APPROVAL ? 0 : 1;
    }

    private static int PrintAndExit<T>(EngineResponse<T> res)
    {
        Print(res);
        return res.Status is TuningStatus.OK or TuningStatus.VERIFIED or TuningStatus.REBOOT_REQUIRED or TuningStatus.APPLIED_UNVERIFIED ? 0 : 1;
    }

    private static bool HasFlag(string[] args, string flag) =>
        args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    private static string? GetOptionValue(string[] args, string optionName)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], optionName, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static Dictionary<string, int> ParseFieldArgs(IEnumerable<string> args)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var list = args.ToList();
        var valueOpts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "--out", "--plan-file", "--approval-file", "--tx", "--size-mb" };
        for (var i = 0; i < list.Count; i++)
        {
            var a = list[i];
            if (valueOpts.Contains(a)) { i++; continue; }
            if (a.StartsWith("--")) continue;
            var eq = a.IndexOf('=');
            if (eq > 0 && int.TryParse(a[(eq + 1)..], out var v))
            {
                map[a[..eq]] = v;
            }
        }
        return map;
    }

    private static void Print<T>(T obj) => Console.WriteLine(JsonSerializer.Serialize(obj, PrettyJson));

    private static void PrintUsage()
    {
        Console.WriteLine("""
            UEFIMemoryTuner v0.1.0-alpha.2 (Read-Only / Dry-Run Alpha)
            Usage:
              UEFIMemoryTuner detect
              UEFIMemoryTuner capabilities
              UEFIMemoryTuner inspect
              UEFIMemoryTuner plan memory_profile=1 tCL=18 [--no-reboot] [--out plan.json]
              UEFIMemoryTuner authorize --plan-file plan.json --out approval.json --confirm-maintenance --accept-recovery-risk [--accept-experimental-spd]
              UEFIMemoryTuner apply --plan-file plan.json --approval-file approval.json [--execute]
              UEFIMemoryTuner verify [--tx <id>]
              UEFIMemoryTuner integrity [--size-mb 512]
              UEFIMemoryTuner benchmark
              UEFIMemoryTuner rollback [--tx <id>] [--out rollback_plan.json]
              UEFIMemoryTuner rollback --plan-file rollback_plan.json --approval-file approval.json [--execute]
              UEFIMemoryTuner mcp
            """);
    }
}
