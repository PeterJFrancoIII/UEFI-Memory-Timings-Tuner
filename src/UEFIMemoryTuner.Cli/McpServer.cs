using System.Text.Json;
using System.Text.Json.Nodes;
using UEFIMemoryTuner.Core;
using UEFIMemoryTuner.Core.Engine;

namespace UEFIMemoryTuner.Cli;

/// <summary>
/// Conformant local stdio JSON-RPC 2.0 Model Context Protocol (MCP) server.
/// Logs strictly to stderr; stdout is reserved for newline-delimited JSON-RPC frames.
/// No network listener, no shell tools, no approval minting, no raw offset/variable write tools.
/// </summary>
public sealed class McpServer
{
    private readonly TuningEngine _engine;
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly TextWriter _log;
    private readonly Dictionary<string, TuningPlan> _stagedPlans = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public McpServer(TuningEngine engine, TextReader input, TextWriter output, TextWriter? log = null)
    {
        _engine = engine;
        _input = input;
        _output = output;
        _log = log ?? Console.Error;
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        _log.WriteLine("[UEFIMemoryTuner MCP] Listening on local stdio (JSON-RPC 2.0).");
        while (!ct.IsCancellationRequested)
        {
            var line = await _input.ReadLineAsync(ct);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            var response = HandleLine(line);
            if (response is not null)
            {
                await _output.WriteLineAsync(response);
                await _output.FlushAsync(ct);
            }
        }
    }

    public string? HandleLine(string jsonLine)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonLine);
        }
        catch (JsonException ex)
        {
            return ErrorResponse(null, -32700, $"Parse error: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            var hasId = root.TryGetProperty("id", out var idEl);
            JsonNode? idNode = hasId ? JsonNode.Parse(idEl.GetRawText()) : null;

            if (!root.TryGetProperty("method", out var methodEl) || methodEl.ValueKind != JsonValueKind.String)
            {
                return ErrorResponse(idNode, -32600, "Invalid Request: missing string 'method'.");
            }

            var method = methodEl.GetString()!;
            if (method == "notifications/initialized")
            {
                return null;
            }

            return method switch
            {
                "initialize" => OkResponse(idNode, new
                {
                    protocolVersion = "2024-11-05",
                    capabilities = new { tools = new { listChanged = false } },
                    serverInfo = new { name = "uefi-memory-tuner", version = "0.1.0-alpha.2" }
                }),
                "tools/list" => OkResponse(idNode, new { tools = BuildToolList() }),
                "tools/call" => HandleToolCall(idNode, root),
                _ => ErrorResponse(idNode, -32601, $"Method not found: {method}")
            };
        }
    }

    private string HandleToolCall(JsonNode? idNode, JsonElement root)
    {
        if (!root.TryGetProperty("params", out var p) ||
            !p.TryGetProperty("name", out var nameEl) ||
            nameEl.ValueKind != JsonValueKind.String)
        {
            return ErrorResponse(idNode, -32602, "Invalid params: missing tool 'name'.");
        }

        var toolName = nameEl.GetString()!;
        var args = p.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;

        try
        {
            object result = toolName switch
            {
                "detect_hardware" => _engine.DetectHardware(),
                "get_memory_timings" => _engine.InspectTimings(),
                "get_tuning_capabilities" => _engine.GetCapabilities(),
                "plan_tuning" => HandlePlanTuning(args),
                "apply_approved_plan" => HandleApplyPlan(args, expectRollback: false),
                "verify_tuning" => _engine.VerifyTuning(GetOptionalString(args, "transactionId")),
                "run_integrity_test" => _engine.RunIntegrityCheck(GetOptionalInt(args, "maxSizeMb", 512)),
                "run_benchmark" => _engine.RunBenchmark(
                    GetOptionalInt(args, "warmups", 2),
                    GetOptionalInt(args, "repetitions", 7)),
                "plan_rollback" => HandlePlanRollback(args),
                "rollback_approved_plan" => HandleApplyPlan(args, expectRollback: true),
                _ => throw new KeyNotFoundException($"Unknown tool: {toolName}")
            };

            var text = JsonSerializer.Serialize(result, JsonOpts);
            return OkResponse(idNode, new
            {
                content = new[] { new { type = "text", text } },
                isError = false
            });
        }
        catch (KeyNotFoundException ex)
        {
            return ErrorResponse(idNode, -32602, ex.Message);
        }
        catch (ArgumentException ex)
        {
            return ErrorResponse(idNode, -32602, $"Invalid arguments: {ex.Message}");
        }
        catch (Exception ex)
        {
            _log.WriteLine($"[UEFIMemoryTuner MCP] Tool error ({toolName}): {ex.Message}");
            var errPayload = JsonSerializer.Serialize(new EngineResponse<object>(TuningStatus.FAILED, ex.Message, null), JsonOpts);
            return OkResponse(idNode, new
            {
                content = new[] { new { type = "text", text = errPayload } },
                isError = true
            });
        }
    }

    private EngineResponse<TuningPlan> HandlePlanTuning(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("changes", out var changesEl) || changesEl.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Required object parameter 'changes' (map of field -> int) is missing.");
        }

        var changes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in changesEl.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var val))
                throw new ArgumentException($"Field '{prop.Name}' must be an integer.");
            changes[prop.Name] = val;
        }

        var preferLive = !args.TryGetProperty("preferLive", out var pl) || pl.GetBoolean();
        var noRebootOnly = args.TryGetProperty("noRebootOnly", out var nr) && nr.GetBoolean();

        var res = _engine.PlanTuning(changes, preferLive, noRebootOnly);
        if (res.Data is not null) _stagedPlans[res.Data.PlanId] = res.Data;
        return res;
    }

    private EngineResponse<TuningPlan> HandlePlanRollback(JsonElement args)
    {
        var res = _engine.PlanRollback(GetOptionalString(args, "transactionId"));
        if (res.Data is not null) _stagedPlans[res.Data.PlanId] = res.Data;
        return res;
    }

    private EngineResponse<TransactionJournalEntry> HandleApplyPlan(JsonElement args, bool expectRollback)
    {
        var planId = GetOptionalString(args, "planId") ?? throw new ArgumentException("Missing 'planId'.");
        if (!_stagedPlans.TryGetValue(planId, out var plan))
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED, $"Plan '{planId}' not found in current session.", null);
        }

        if (plan.IsRollback != expectRollback)
        {
            return new EngineResponse<TransactionJournalEntry>(TuningStatus.FAILED,
                expectRollback ? "Plan is not a rollback plan." : "Use rollback_approved_plan for rollback plans.", null);
        }

        var dryRun = !args.TryGetProperty("dryRun", out var dr) || dr.GetBoolean();
        OwnerApprovalToken? token = null;
        if (args.TryGetProperty("approvalToken", out var tokEl) && tokEl.ValueKind == JsonValueKind.Object)
        {
            token = JsonSerializer.Deserialize<OwnerApprovalToken>(tokEl.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }

        return _engine.ApplyApprovedPlan(plan, token, dryRun);
    }

    private static string? GetOptionalString(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int GetOptionalInt(JsonElement args, string name, int def) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : def;

    private static object[] BuildToolList() =>
    [
        Tool("detect_hardware", "Detect system model, board, BIOS version, and DIMMs against validated profiles.", EmptySchema()),
        Tool("get_memory_timings", "Read UEFI memory timings (separating requested, firmware-derived, and independently observed values).", EmptySchema()),
        Tool("get_tuning_capabilities", "Inspect supported modes (LIVE/PERSISTENT), writable fields, SPD bounds, and qualification levels.", EmptySchema()),
        Tool("plan_tuning", "Stage a validated tuning plan with semantic/byte diff and hashes (never mutates hardware).", new
        {
            type = "object",
            properties = new
            {
                changes = new { type = "object", additionalProperties = new { type = "integer" } },
                preferLive = new { type = "boolean" },
                noRebootOnly = new { type = "boolean" }
            },
            required = new[] { "changes" }
        }),
        Tool("apply_approved_plan", "Apply a staged plan using an HMAC-signed local owner approval token (dryRun defaults to true).", ApplySchema()),
        Tool("verify_tuning", "Verify post-boot UEFI variable state and firmware-owned mirror normalization.", new
        {
            type = "object",
            properties = new { transactionId = new { type = "string" } }
        }),
        Tool("run_integrity_test", "Run bounded user-mode 4-pass memory integrity test (64..2048 MiB, <=50% free RAM; provisional only, not long-term proof).", new
        {
            type = "object",
            properties = new
            {
                maxSizeMb = new { type = "integer", minimum = 64, maximum = 2048 }
            }
        }),
        Tool("run_benchmark", "Run affinity-pinned memory latency and stream copy bandwidth benchmark with warmups and dispersion stats.", new
        {
            type = "object",
            properties = new
            {
                warmups = new { type = "integer", minimum = 0, maximum = 5 },
                repetitions = new { type = "integer", minimum = 1, maximum = 21 }
            }
        }),
        Tool("plan_rollback", "Stage an exact same-device rollback plan from the local baseline backup and transaction journal.", new
        {
            type = "object",
            properties = new { transactionId = new { type = "string" } }
        }),
        Tool("rollback_approved_plan", "Apply a staged rollback plan using an HMAC-signed local owner approval token (dryRun defaults to true).", ApplySchema())
    ];

    private static object Tool(string name, string description, object inputSchema) => new { name, description, inputSchema };
    private static object EmptySchema() => new { type = "object", properties = new { } };
    private static object ApplySchema() => new
    {
        type = "object",
        properties = new
        {
            planId = new { type = "string" },
            dryRun = new { type = "boolean" },
            approvalToken = new { type = "object" }
        },
        required = new[] { "planId" }
    };

    private static string OkResponse(JsonNode? id, object result) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, JsonOpts);

    private static string ErrorResponse(JsonNode? id, int code, string message) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }, JsonOpts);
}
