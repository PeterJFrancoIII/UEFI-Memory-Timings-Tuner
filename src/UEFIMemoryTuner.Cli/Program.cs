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
            new WindowsUefiPersistentBackend(enableCompiledWrite: false), // v0.1.0-alpha.1 read-only/dry-run alpha
            new NullRuntimeTimingBackend(),
            new SystemMemoryDiagnostics());

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        var cmd = args[0].ToLowerInvariant();
        switch (cmd)
        {
            case "detect":
                Print(engine.DetectHardware());
                return 0;

            case "inspect":
                Print(engine.InspectTimings());
                return 0;

            case "capabilities":
                Print(engine.GetCapabilities());
                return 0;

            case "plan":
            {
                var changes = ParseFieldArgs(args.Skip(1));
                var noReboot = args.Contains("--no-reboot", StringComparer.OrdinalIgnoreCase);
                Print(engine.PlanTuning(changes, preferLive: true, noRebootOnly: noReboot));
                return 0;
            }

            case "apply":
            {
                var changes = ParseFieldArgs(args.Skip(1));
                var noReboot = args.Contains("--no-reboot", StringComparer.OrdinalIgnoreCase);
                var planRes = engine.PlanTuning(changes, preferLive: true, noRebootOnly: noReboot);
                if (planRes.Data is null) { Print(planRes); return 1; }
                var dryRun = !args.Contains("--execute", StringComparer.OrdinalIgnoreCase);
                var approval = engine.IssueLocalOwnerApproval(
                    planRes.Data,
                    experimentalOutOfSpdOptIn: args.Contains("--accept-experimental-spd", StringComparer.OrdinalIgnoreCase),
                    maintenanceWindowConfirmed: args.Contains("--confirm-maintenance", StringComparer.OrdinalIgnoreCase),
                    physicalRecoveryRiskAccepted: args.Contains("--accept-recovery-risk", StringComparer.OrdinalIgnoreCase));
                Print(engine.ApplyApprovedPlan(planRes.Data, approval, dryRun));
                return 0;
            }

            case "verify":
                Print(engine.VerifyTuning());
                return 0;

            case "benchmark":
            {
                var reps = 7;
                var warmups = 2;
                Print(engine.RunBenchmark(warmups, reps));
                return 0;
            }

            case "integrity":
                Print(engine.RunIntegrityCheck(512));
                return 0;

            case "rollback":
            {
                var rbPlan = engine.PlanRollback();
                Print(rbPlan);
                return rbPlan.Status is TuningStatus.NEEDS_APPROVAL or TuningStatus.VERIFIED ? 0 : 1;
            }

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

    private static Dictionary<string, int> ParseFieldArgs(IEnumerable<string> args)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in args)
        {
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
            UEFIMemoryTuner v0.1.0-alpha.1 (Read-Only / Dry-Run Alpha)
            Usage:
              UEFIMemoryTuner detect
              UEFIMemoryTuner capabilities
              UEFIMemoryTuner inspect
              UEFIMemoryTuner plan memory_profile=1 tCL=18 [--no-reboot]
              UEFIMemoryTuner apply memory_profile=1 [--dry-run] [--confirm-maintenance] [--accept-recovery-risk] [--accept-experimental-spd]
              UEFIMemoryTuner verify
              UEFIMemoryTuner benchmark
              UEFIMemoryTuner integrity
              UEFIMemoryTuner rollback
              UEFIMemoryTuner mcp
            """);
    }
}
