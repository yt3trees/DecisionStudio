using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Decision.Core.Models;

namespace Decision.Core.Engine;

/// <summary>
/// The llm and agent post-actions. Both write text, never pick a route: an llm step writes per record into a field
/// (or once for the batch), an agent step runs Claude Code over records.json in a work folder.
/// </summary>
public sealed partial class PipelineExecutionService
{
    public const string DefaultLlmOutputField = "llmOutput";

    private static readonly JsonSerializerOptions AiJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private const string AgentBaseSystemPrompt =
        "You are running unattended as one step of a Decision Studio pipeline. Nobody can answer questions. " +
        "Work only inside the current working directory. When you finish, reply with a short summary of what you did " +
        "and list the files you created or changed.";

    private async Task<PipelinePostActionRunResult> RunLlmPostActionAsync(
        PipelinePostActionDef action,
        List<PipelineRecordResult> records,
        string mode,
        List<PipelineLogEntry> logs,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var cfg = action.Llm ?? new PipelineLlmConfig();
        var result = NewAiResult(action, records, "llm");
        if (string.IsNullOrWhiteSpace(cfg.Prompt))
        {
            return Fail(result, sw, "LLM prompt is empty.");
        }

        var isMock = !string.Equals(mode, "live", StringComparison.OrdinalIgnoreCase);
        var workDir = Path.Combine(Path.GetTempPath(), "decision-studio", "llm");
        var perItem = string.Equals(action.ExecutionMode, "per-item", StringComparison.OrdinalIgnoreCase);

        if (perItem)
        {
            var schema = PipelineJsonOutput.SchemaText(cfg.OutputSchema);
            // With a schema the answer's properties become the fields; the raw JSON goes to outputField only when it is set.
            string? field = schema is not null && string.IsNullOrWhiteSpace(cfg.OutputField)
                ? null
                : string.IsNullOrWhiteSpace(cfg.OutputField) ? DefaultLlmOutputField : cfg.OutputField.Trim();
            var concurrency = Math.Clamp(cfg.Concurrency ?? PipelineLlmConfig.DefaultConcurrency, 1, PipelineLlmConfig.MaxConcurrency);
            var outputs = new string?[records.Count];
            var errors = new List<string>();
            var gate = new object();
            double cost = 0;
            var anyCost = false;

            await ForEachBoundedAsync(records.Count, concurrency, async (i, token) =>
            {
                var rec = records[i];
                var tplRec = new PipelineRecord { RecordId = rec.RecordId, Index = rec.Index, Source = rec.Source, Fields = ToScriptRecordPayload(rec) };
                var prompt = RecordTemplateRenderer.Render(cfg.Prompt, tplRec);
                string text;
                string? json = null;
                if (isMock)
                {
                    text = MockText(cfg.MockOutput, "[mock] {{_routeLabel}} {{_source}}", cfg.OutputSchema, tplRec);
                    if (schema is not null) json = PipelineJsonOutput.Extract(text)?.ToJsonString();
                }
                else
                {
                    var r = await _aiRunner.RunAsync(cfg.Engine, new PipelineAiRequest
                    {
                        Prompt = prompt,
                        SystemPrompt = cfg.SystemPrompt,
                        Model = cfg.Model,
                        Effort = cfg.Effort,
                        WorkDirectory = workDir,
                        // Claude Code answers a --json-schema request through one extra internal turn.
                        MaxTurns = schema is null ? 1 : 3,
                        TimeoutSec = action.TimeoutSec,
                        OutputSchema = schema
                    }, token);
                    string? problem = r.Success ? null : r.Error;
                    if (r.Success && schema is not null)
                    {
                        problem = CheckAnswer(r, schema, out json);
                    }
                    lock (gate)
                    {
                        if (r.CostUsd is { } c) { cost += c; anyCost = true; }
                        if (problem is not null) errors.Add($"{rec.Source}: {problem}");
                    }
                    if (problem is not null) return;
                    text = json ?? r.Text;
                }

                // Each record is handled by one worker, so its own fields need no lock.
                if (json is not null) PipelineJsonOutput.SpreadInto(JsonNode.Parse(json), rec.Fields);
                if (field is not null) rec.Fields[field] = text;
                outputs[i] = text;
            }, cancellationToken);

            sw.Stop();
            var written = outputs.Count(o => o is not null);
            result.OutputField = field ?? string.Join(", ", PipelineJsonOutput.DeclaredFields(cfg.OutputSchema));
            result.CostUsd = anyCost ? Math.Round(cost, 6) : null;
            result.DurationMs = sw.ElapsedMilliseconds;
            result.OutputPreview = string.Join(Environment.NewLine, records
                .Select((r, i) => (r, o: outputs[i]))
                .Where(x => x.o is not null)
                .Take(5)
                .Select(x => $"{x.r.Source}: {Clip(OneLine(x.o!), 160)}"));
            result.Logs = errors.ToList();
            if (errors.Count > 0)
            {
                result.Status = "error";
                result.ErrorMessage = $"{errors.Count} of {records.Count} record(s) failed. " + Clip(errors[0], 600);
            }

            result.RecordFields = PipelineJsonOutput.DeclaredFields(cfg.OutputSchema).Prepend(field)
                .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var target = string.Join(", ", result.RecordFields);
            logs.Add(Log(errors.Count > 0 ? "warn" : "info", "post-action",
                $"LLM step '{action.Id}' wrote '{target}' on {written}/{records.Count} record(s){(isMock ? " (mock)" : string.Empty)}."));
            return result;
        }

        var batchRec = new PipelineRecord
        {
            RecordId = action.Id,
            Source = action.Id,
            Fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["_records"] = JsonSerializer.Serialize(records.Select(ToScriptRecordPayload), AiJson),
                ["_count"] = records.Count
            }
        };
        var batchPrompt = RecordTemplateRenderer.Render(cfg.Prompt, batchRec);
        var batchSchema = PipelineJsonOutput.SchemaText(cfg.OutputSchema);
        string batchText;
        if (isMock)
        {
            batchText = MockText(cfg.MockOutput, "[mock] {{_count}} record(s)", cfg.OutputSchema, batchRec);
        }
        else
        {
            var r = await _aiRunner.RunAsync(cfg.Engine, new PipelineAiRequest
            {
                Prompt = batchPrompt,
                SystemPrompt = cfg.SystemPrompt,
                Model = cfg.Model,
                Effort = cfg.Effort,
                WorkDirectory = workDir,
                MaxTurns = batchSchema is null ? 1 : 3,
                TimeoutSec = action.TimeoutSec,
                OutputSchema = batchSchema
            }, cancellationToken);
            result.CostUsd = r.CostUsd;
            string? json = null;
            var problem = r.Success ? (batchSchema is null ? null : CheckAnswer(r, batchSchema, out json)) : r.Error;
            if (problem is not null)
            {
                logs.Add(Log("error", "post-action", $"LLM step '{action.Id}' failed: {problem}"));
                return Fail(result, sw, problem);
            }
            batchText = json ?? r.Text;
        }

        if (batchSchema is not null && PipelineJsonOutput.Extract(batchText) is { } batchJson)
        {
            batchText = batchJson.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = AiJson.Encoder });
            var merged = MergePerRecord(batchJson, records, result.RecordFields = []);
            if (merged > 0) result.Logs.Add($"per-record results merged into {merged} record(s)");
        }

        sw.Stop();
        result.DurationMs = sw.ElapsedMilliseconds;
        result.OutputText = batchText;
        result.OutputPreview = Clip(batchText, 2000);
        logs.Add(Log("info", "post-action", $"LLM step '{action.Id}' summarized {records.Count} record(s){(isMock ? " (mock)" : string.Empty)}."));
        return result;
    }

    private async Task<PipelinePostActionRunResult> RunAgentPostActionAsync(
        PipelinePostActionDef action,
        List<PipelineRecordResult> records,
        string mode,
        bool allowUnconfirmed,
        List<PipelineLogEntry> logs,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var cfg = action.Agent ?? new PipelineAgentConfig();
        var result = NewAiResult(action, records, "agent");
        if (string.IsNullOrWhiteSpace(cfg.Task))
        {
            return Fail(result, sw, "Agent task is empty.");
        }
        if (string.IsNullOrWhiteSpace(cfg.WorkDirectory))
        {
            return Fail(result, sw, "Agent workDirectory is empty.");
        }

        var agentSchema = PipelineJsonOutput.SchemaText(cfg.OutputSchema);
        var outField = string.IsNullOrWhiteSpace(cfg.OutputField) ? DefaultAgentOutputField : cfg.OutputField.Trim();
        var (tools, allowed, blocked) = SplitAgentTools(cfg.AllowedTools);
        var preview = new StringBuilder()
            .AppendLine($"# {cfg.Engine} agent · {records.Count} record(s)")
            .AppendLine($"# workDirectory: {cfg.WorkDirectory}")
            .AppendLine($"# allowedTools: {(allowed.Count > 0 ? string.Join(", ", allowed) : "(none)")}")
            .AppendLine($"# maxTurns: {cfg.MaxTurns ?? PipelineAgentConfig.DefaultMaxTurns}")
            .AppendLine()
            .Append(cfg.Task)
            .ToString();

        if (action.RequireConfirmation && !allowUnconfirmed)
        {
            sw.Stop();
            logs.Add(Log("info", "post-action", $"Agent step '{action.Id}' requires user confirmation ({records.Count} record(s))."));
            result.Status = "pending_approval";
            result.ScriptPreview = preview;
            result.DurationMs = sw.ElapsedMilliseconds;
            result.OutputPreview = $"Awaiting confirmation for {records.Count} record(s).";
            return result;
        }

        var workDir = ResolveDataPath(cfg.WorkDirectory);
        var runRel = Path.Combine(".decision-agent", $"{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{SafeName(action.Id)}");
        var runDir = Path.Combine(workDir, runRel);
        var recordsRel = Path.Combine(runRel, "records.json").Replace('\\', '/');
        var resultsRel = Path.Combine(runRel, "results.json").Replace('\\', '/');
        var tplRec = new PipelineRecord
        {
            RecordId = action.Id,
            Source = action.Id,
            Fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["_recordsFile"] = recordsRel,
                ["_resultsFile"] = resultsRel,
                ["_runDir"] = runRel.Replace('\\', '/'),
                ["_workDir"] = workDir,
                ["_count"] = records.Count
            }
        };
        var task = RecordTemplateRenderer.Render(cfg.Task, tplRec);
        result.ScriptPreview = preview;
        if (blocked.Count > 0)
        {
            result.Logs.Add("Refused tools (they run commands or code): " + string.Join(", ", blocked));
        }

        if (!string.Equals(mode, "live", StringComparison.OrdinalIgnoreCase))
        {
            sw.Stop();
            var mockText = MockText(cfg.MockOutput, "[mock] The agent was not started. In Live mode it works on {{_count}} record(s) in {{_workDir}}.", cfg.OutputSchema, tplRec);
            WriteAgentOutput(records, outField, mockText, agentSchema is null ? null : PipelineJsonOutput.Extract(mockText));
            result.OutputField = outField;
            result.OutputText = mockText;
            result.OutputPreview = mockText;
            result.DurationMs = sw.ElapsedMilliseconds;
            logs.Add(Log("info", "post-action", $"Agent step '{action.Id}' skipped in mock mode ({records.Count} record(s))."));
            return result;
        }

        try
        {
            Directory.CreateDirectory(runDir);
            await File.WriteAllTextAsync(
                Path.Combine(runDir, "records.json"),
                JsonSerializer.Serialize(records.Select(ToScriptRecordPayload), AiJson),
                new UTF8Encoding(false),
                cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(result, sw, $"Could not prepare the work folder {runDir}: {ex.Message}");
        }

        var system = AgentBaseSystemPrompt
            + $"\nThe matching records are in {recordsRel}. To hand per-record results back to the pipeline, write {resultsRel}: "
            + "a JSON array of objects, each with the record's _recordId and the fields to add (field names without a leading underscore)."
            + (string.IsNullOrWhiteSpace(cfg.SystemPrompt) ? string.Empty : "\n\n" + cfg.SystemPrompt);
        // The results file is always writable, whatever the tool list says.
        var (runTools, runAllowed, _) = SplitAgentTools(cfg.AllowedTools.Append($"Write({resultsRel})"));
        var r = await _aiRunner.RunAsync(cfg.Engine, new PipelineAiRequest
        {
            Prompt = task,
            SystemPrompt = system,
            Model = cfg.Model,
            Effort = cfg.Effort,
            WorkDirectory = workDir,
            Tools = runTools,
            AllowedTools = runAllowed,
            OutputSchema = agentSchema,
            MaxTurns = cfg.MaxTurns ?? PipelineAgentConfig.DefaultMaxTurns,
            MaxBudgetUsd = cfg.MaxBudgetUsd,
            TimeoutSec = action.TimeoutSec
        }, cancellationToken);

        sw.Stop();
        result.DurationMs = sw.ElapsedMilliseconds;
        result.WorkDirectory = runDir;
        result.CostUsd = r.CostUsd;
        result.OutputText = r.Text;
        result.OutputPreview = Clip(r.Text, 2000);
        if (r.Command is not null) result.Logs.Add("command: " + r.Command);
        if (r.Turns is not null) result.Logs.Add($"turns: {r.Turns}");
        if (r.PermissionDenials.Count > 0) result.Logs.Add("denied tool calls: " + string.Join(", ", r.PermissionDenials.Distinct()));
        result.Logs.AddRange(r.ToolCalls.Select(t => "tool: " + t));
        string? agentJson = null;
        var agentProblem = r.Success ? (agentSchema is null ? null : CheckAnswer(r, agentSchema, out agentJson)) : r.Error;
        if (agentProblem is not null)
        {
            result.Status = "error";
            result.ErrorMessage = agentProblem;
            logs.Add(Log("error", "post-action", $"Agent step '{action.Id}' failed: {agentProblem}"));
            return result;
        }

        var finalText = agentJson ?? r.Text;
        WriteAgentOutput(records, outField, finalText, agentJson is null ? null : JsonNode.Parse(agentJson));
        result.OutputField = outField;
        result.OutputText = finalText;
        var resultsPath = Path.Combine(workDir, resultsRel);
        if (File.Exists(resultsPath))
        {
            try
            {
                var merged = MergePerRecord(JsonNode.Parse(await File.ReadAllTextAsync(resultsPath, cancellationToken)), records, result.RecordFields = []);
                result.Logs.Add($"results.json merged into {merged} record(s)");
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                result.Logs.Add("results.json could not be read: " + ex.Message);
            }
        }

        logs.Add(Log("info", "post-action", $"Agent step '{action.Id}' finished on {records.Count} record(s) in {result.DurationMs} ms (folder {runDir})."));
        return result;
    }

    public const string DefaultAgentOutputField = "agentOutput";

    /// <summary>
    /// engine が "claude" / "copilot" のとき、全 llm / agent 後続処理のエンジンをそれに差し替えた複製を返す。
    /// 空なら定義をそのまま返す。未知のエンジンは ArgumentException。
    /// </summary>
    public static PipelineDefinition ApplyAiEngineOverride(PipelineDefinition pipeline, string? engine)
    {
        if (string.IsNullOrWhiteSpace(engine)) return pipeline;
        var name = engine.Trim().ToLowerInvariant();
        if (!PipelineAiEngines.IsKnown(name))
        {
            throw new ArgumentException($"Unknown AI engine '{engine}'. Use \"claude\" or \"copilot\".", nameof(engine));
        }

        var copy = Storage.PipelineStore.CloneDefinition(pipeline);
        if (copy.Preprocess?.Llm is { } preLlm && !string.Equals(preLlm.Engine, name, StringComparison.OrdinalIgnoreCase))
        {
            preLlm.Engine = name;
            preLlm.Model = null;
        }
        foreach (var action in Portable.PortablePipelineWalker.AllActions(copy))
        {
            // モデル名はエンジンごとに意味が違う (Claude の別名 haiku は Copilot では通らない) ため、
            // エンジンを差し替えたステップはモデル指定を外し、差し替え先の既定モデルを使う
            if (action.Llm is not null && !string.Equals(action.Llm.Engine, name, StringComparison.OrdinalIgnoreCase))
            {
                action.Llm.Engine = name;
                action.Llm.Model = null;
            }
            if (action.Agent is not null && !string.Equals(action.Agent.Engine, name, StringComparison.OrdinalIgnoreCase))
            {
                action.Agent.Engine = name;
                action.Agent.Model = null;
            }
        }
        return copy;
    }

    /// <summary>Checks a schema answer: Claude's structured_output, or the JSON found in the reply text.</summary>
    private static string? CheckAnswer(PipelineAiResult r, string schema, out string? json)
    {
        json = null;
        var node = r.StructuredJson is not null ? JsonNode.Parse(r.StructuredJson) : PipelineJsonOutput.Extract(r.Text);
        if (node is null) return "the reply holds no JSON value for the output schema";
        var problems = PipelineJsonOutput.Validate(schema, node);
        if (problems.Count > 0) return "the reply does not match the output schema: " + string.Join("; ", problems.Take(5));
        json = node.ToJsonString();
        return null;
    }

    /// <summary>Mock text: mockOutput rendered, or (with a schema and no mockOutput) a placeholder JSON object of the declared shape.</summary>
    private static string MockText(string? mockOutput, string fallback, JsonObject? schema, PipelineRecord tplRec)
    {
        if (!string.IsNullOrWhiteSpace(mockOutput)) return RecordTemplateRenderer.Render(mockOutput, tplRec).Trim();
        if (schema is not null && schema.Count > 0) return MockFromSchema(schema)?.ToJsonString() ?? "{}";
        return RecordTemplateRenderer.Render(fallback, tplRec).Trim();
    }

    public static JsonNode? MockFromSchema(JsonObject schema, string name = "value")
    {
        if (schema["enum"] is JsonArray en && en.Count > 0) return en[0]?.DeepClone();
        var type = schema["type"] switch
        {
            JsonValue v when v.TryGetValue<string>(out var t) => t,
            JsonArray a => a.Select(x => x?.GetValue<string>()).FirstOrDefault(x => x is not null && x != "null"),
            _ => schema["properties"] is JsonObject ? "object" : "string"
        };
        switch (type)
        {
            case "object":
                var obj = new JsonObject();
                if (schema["properties"] is JsonObject props)
                {
                    foreach (var (k, v) in props) obj[k] = v is JsonObject ps ? MockFromSchema(ps, k) : null;
                }
                return obj;
            case "array":
                return schema["items"] is JsonObject items ? new JsonArray(MockFromSchema(items, name)) : new JsonArray();
            case "integer":
            case "number":
                return 0;
            case "boolean":
                return false;
            case "null":
                return null;
            default:
                return $"[mock] {name}";
        }
    }

    private static void WriteAgentOutput(List<PipelineRecordResult> records, string field, string text, JsonNode? json)
    {
        foreach (var rec in records)
        {
            rec.Fields[field] = text;
            if (json is not null) PipelineJsonOutput.SpreadInto(json, rec.Fields);
        }
    }

    /// <summary>
    /// Per-record results: a JSON array (or an object whose "records" or "results" property is one) of objects with
    /// _recordId (or _index); their other properties are written to the matching records. Returns the records changed.
    /// </summary>
    public static int MergePerRecord(JsonNode? node, List<PipelineRecordResult> records, List<string>? writtenFields = null)
    {
        var items = node as JsonArray ?? (node as JsonObject)?["records"] as JsonArray ?? (node as JsonObject)?["results"] as JsonArray;
        if (items is null) return 0;
        var changed = new HashSet<PipelineRecordResult>();
        foreach (var item in items.OfType<JsonObject>())
        {
            var id = item["_recordId"]?.ToString();
            PipelineRecordResult? rec = null;
            if (!string.IsNullOrEmpty(id)) rec = records.FirstOrDefault(r => string.Equals(r.RecordId, id, StringComparison.OrdinalIgnoreCase));
            if (rec is null && item["_index"] is JsonValue iv && iv.TryGetValue<int>(out var idx)) rec = records.FirstOrDefault(r => r.Index == idx);
            if (rec is null) continue;
            var written = PipelineJsonOutput.SpreadInto(item, rec.Fields);
            if (written.Count > 0) changed.Add(rec);
            writtenFields?.AddRange(written.Except(writtenFields, StringComparer.OrdinalIgnoreCase).ToList());
        }
        return changed.Count;
    }

    /// <summary>Splits rules like "Write(out/**)" into the tool names to enable and the rules to allow, dropping code-running tools.</summary>
    private static readonly System.Text.RegularExpressions.Regex AgentToolRule = new(@"^([A-Za-z_]+)(\([^(),]*\))?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static (List<string> Tools, List<string> Allowed, List<string> Blocked) SplitAgentTools(IEnumerable<string>? rules)
    {
        var tools = new List<string>();
        var allowed = new List<string>();
        var blocked = new List<string>();
        foreach (var raw in rules ?? [])
        {
            var rule = (raw ?? string.Empty).Trim();
            if (rule.Length == 0) continue;
            if (rule is "*" || rule.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                // Every file tool inside the work folder; commands, web and MCP stay refused.
                foreach (var t in PipelineAgentConfig.AllFileTools)
                {
                    if (!tools.Contains(t, StringComparer.OrdinalIgnoreCase)) tools.Add(t);
                    if (!allowed.Contains(t, StringComparer.OrdinalIgnoreCase)) allowed.Add(t);
                }
                continue;
            }
            // Only file tools pass, as one rule each: "Read,Bash" or "Read Bash" would otherwise reach the CLI as two tools.
            var match = AgentToolRule.Match(rule);
            var name = match.Success ? match.Groups[1].Value : rule;
            if (!match.Success || !PipelineAgentConfig.FileToolNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                blocked.Add(rule);
                continue;
            }
            if (!tools.Contains(name, StringComparer.OrdinalIgnoreCase)) tools.Add(name);
            allowed.Add(rule);
        }
        return (tools, allowed, blocked);
    }

    private void ValidateLlmAction(PipelinePostActionDef act, List<string> warnings)
    {
        var cfg = act.Llm;
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.Prompt))
        {
            warnings.Add($"Post-action '{act.Id}' has actionType='llm' but llm.prompt is empty.");
            return;
        }
        if (!PipelineAiEngines.IsKnown(cfg.Engine))
        {
            warnings.Add($"Post-action '{act.Id}' uses llm.engine='{cfg.Engine}'; use \"claude\" or \"copilot\".");
        }
        var perItem = string.Equals(act.ExecutionMode, "per-item", StringComparison.OrdinalIgnoreCase);
        if (perItem && cfg.OutputField?.TrimStart().StartsWith('_') == true)
        {
            warnings.Add($"Post-action '{act.Id}' writes llm.outputField '{cfg.OutputField}'; names starting with '_' are reserved.");
        }
        if (!perItem && !string.IsNullOrWhiteSpace(cfg.OutputField))
        {
            warnings.Add($"Post-action '{act.Id}' sets llm.outputField but runs in batch mode; the text goes to the post-action result only.");
        }
        ValidateOutputSchema(act.Id, "llm", cfg.OutputSchema, warnings);
    }

    private static void ValidateAgentAction(PipelinePostActionDef act, List<string> warnings)
    {
        var cfg = act.Agent;
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.Task))
        {
            warnings.Add($"Post-action '{act.Id}' has actionType='agent' but agent.task is empty.");
            return;
        }
        if (string.IsNullOrWhiteSpace(cfg.WorkDirectory))
        {
            warnings.Add($"Post-action '{act.Id}' has actionType='agent' but agent.workDirectory is empty.");
        }
        if (!PipelineAiEngines.IsKnown(cfg.Engine))
        {
            warnings.Add($"Post-action '{act.Id}' uses agent.engine='{cfg.Engine}'; use \"claude\" or \"copilot\".");
        }
        if (string.Equals(act.ExecutionMode, "per-item", StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add($"Post-action '{act.Id}' is an agent step; it always runs once over all matching records (batch).");
        }
        var (_, _, blocked) = SplitAgentTools(cfg.AllowedTools);
        if (blocked.Count > 0)
        {
            warnings.Add($"Post-action '{act.Id}' lists tools the agent step never allows: {string.Join(", ", blocked)}.");
        }
        if (!act.RequireConfirmation)
        {
            warnings.Add($"Post-action '{act.Id}' runs an agent without asking for confirmation.");
        }
        if (cfg.OutputField?.TrimStart().StartsWith('_') == true)
        {
            warnings.Add($"Post-action '{act.Id}' writes agent.outputField '{cfg.OutputField}'; names starting with '_' are reserved.");
        }
        ValidateOutputSchema(act.Id, "agent", cfg.OutputSchema, warnings);
    }

    private async Task<(bool Success, string? ErrorMessage, double? CostUsd, int ErrorCount)> RunPreprocessLlmAsync(
        PipelinePreprocessLlmConfig cfg,
        List<Dictionary<string, object?>> rawRecords,
        string mode,
        List<PipelineLogEntry> logs,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(cfg.Prompt))
        {
            return (false, "Preprocess LLM extraction is enabled, but prompt is empty.", null, 0);
        }

        if (rawRecords.Count == 0)
        {
            return (true, null, null, 0);
        }

        var isMock = !string.Equals(mode, "live", StringComparison.OrdinalIgnoreCase);
        var workDir = Path.Combine(Path.GetTempPath(), "decision-studio", "llm");
        var schema = PipelineJsonOutput.SchemaText(cfg.OutputSchema);
        string? field = schema is not null && string.IsNullOrWhiteSpace(cfg.OutputField)
            ? null
            : string.IsNullOrWhiteSpace(cfg.OutputField) ? DefaultLlmOutputField : cfg.OutputField.Trim();
        var concurrency = Math.Clamp(cfg.Concurrency ?? PipelineLlmConfig.DefaultConcurrency, 1, PipelineLlmConfig.MaxConcurrency);
        var timeoutSec = Math.Clamp(cfg.TimeoutSec <= 0 ? 90 : cfg.TimeoutSec, 5, 1800);
        var writtenCount = 0;
        var errors = new List<string>();
        var gate = new object();
        double cost = 0;
        var anyCost = false;

        await ForEachBoundedAsync(rawRecords.Count, concurrency, async (i, token) =>
        {
            var fields = rawRecords[i];
            var source = ExtractSourceLabel(fields, i);
            var tplRec = new PipelineRecord
            {
                RecordId = ExtractRecordId(fields, i),
                Index = i + 1,
                Source = source,
                Fields = fields
            };
            var prompt = RecordTemplateRenderer.Render(cfg.Prompt, tplRec);
            string text;
            string? json = null;
            if (isMock)
            {
                text = MockText(cfg.MockOutput, "[mock] {{_source}}", cfg.OutputSchema, tplRec);
                if (schema is not null) json = PipelineJsonOutput.Extract(text)?.ToJsonString();
            }
            else
            {
                var r = await _aiRunner.RunAsync(cfg.Engine, new PipelineAiRequest
                {
                    Prompt = prompt,
                    SystemPrompt = cfg.SystemPrompt,
                    Model = cfg.Model,
                    Effort = cfg.Effort,
                    WorkDirectory = workDir,
                    MaxTurns = schema is null ? 1 : 3,
                    TimeoutSec = timeoutSec,
                    OutputSchema = schema
                }, token);
                string? problem = r.Success ? null : r.Error;
                if (r.Success && schema is not null)
                {
                    problem = CheckAnswer(r, schema, out json);
                }
                lock (gate)
                {
                    if (r.CostUsd is { } c) { cost += c; anyCost = true; }
                    if (problem is not null) errors.Add($"{source}: {problem}");
                }
                if (problem is not null) return;
                text = json ?? r.Text;
            }

            if (json is not null) PipelineJsonOutput.SpreadInto(JsonNode.Parse(json), fields);
            if (field is not null) fields[field] = text;
            Interlocked.Increment(ref writtenCount);
        }, cancellationToken);

        var target = string.Join(", ", new[] { field }.Concat(PipelineJsonOutput.DeclaredFields(cfg.OutputSchema)).Where(f => !string.IsNullOrEmpty(f)));
        var totalCost = anyCost ? Math.Round(cost, 6) : (double?)null;
        if (errors.Count > 0)
        {
            foreach (var err in errors.Take(10))
            {
                logs.Add(Log("warn", "preprocess", $"Preprocess LLM error: {Clip(err, 400)}"));
            }
        }
        logs.Add(Log(errors.Count > 0 ? "warn" : "info", "preprocess",
            $"Preprocess LLM ({cfg.Engine}) extracted '{target}' on {writtenCount}/{rawRecords.Count} record(s){(isMock ? " (mock)" : string.Empty)}."));

        if (writtenCount == 0 && errors.Count > 0)
        {
            return (false, $"Preprocess LLM failed on all {rawRecords.Count} record(s). {Clip(errors[0], 600)}", totalCost, errors.Count);
        }

        return (true, null, totalCost, errors.Count);
    }

    private static void ValidatePreprocessLlm(PipelinePreprocessLlmConfig? cfg, List<string> warnings)
    {
        if (cfg is null || !cfg.Enabled) return;
        if (string.IsNullOrWhiteSpace(cfg.Prompt))
        {
            warnings.Add("Preprocess LLM extraction is enabled, but preprocess.llm.prompt is empty.");
            return;
        }
        if (!PipelineAiEngines.IsKnown(cfg.Engine))
        {
            warnings.Add($"Preprocess LLM uses preprocess.llm.engine='{cfg.Engine}'; use \"claude\" or \"copilot\".");
        }
        if (cfg.OutputField?.TrimStart().StartsWith('_') == true)
        {
            warnings.Add($"Preprocess LLM writes preprocess.llm.outputField '{cfg.OutputField}'; names starting with '_' are reserved.");
        }
        if (cfg.OutputSchema is not null)
        {
            foreach (var p in InputSchemaValidator.CheckSchemaShape(cfg.OutputSchema))
            {
                warnings.Add($"Preprocess LLM outputSchema: {p.Replace("inputSchema", "outputSchema")}");
            }
            var type = cfg.OutputSchema["type"]?.ToString();
            if (type is not null && type != "object")
            {
                warnings.Add("Preprocess LLM outputSchema is not an object; only an object's properties become record fields.");
            }
            foreach (var key in PipelineJsonOutput.DeclaredFields(cfg.OutputSchema).Where(k => k.StartsWith('_')))
            {
                warnings.Add($"Preprocess LLM outputSchema declares '{key}'; properties starting with '_' are not written to records.");
            }
        }
    }

    private static void ValidateOutputSchema(string actionId, string group, JsonObject? schema, List<string> warnings)
    {
        if (schema is null) return;
        foreach (var p in InputSchemaValidator.CheckSchemaShape(schema))
        {
            warnings.Add($"Post-action '{actionId}' {group}.outputSchema: {p.Replace("inputSchema", "outputSchema")}");
        }
        var type = schema["type"]?.ToString();
        if (type is not null && type != "object" && group == "agent")
        {
            warnings.Add($"Post-action '{actionId}' {group}.outputSchema is not an object; only an object's properties become record fields.");
        }
        foreach (var key in PipelineJsonOutput.DeclaredFields(schema).Where(k => k.StartsWith('_')))
        {
            warnings.Add($"Post-action '{actionId}' {group}.outputSchema declares '{key}'; properties starting with '_' are not written to records.");
        }
    }

    /// <summary>Adds record fields that post-actions created (such as an llm outputField) to the run's columns.</summary>
    public static void AppendRecordFieldColumns(List<string> columns, IEnumerable<PipelineRecordResult> records)
    {
        var seen = new HashSet<string>(columns, StringComparer.OrdinalIgnoreCase);
        foreach (var rec in records)
        {
            foreach (var key in rec.Fields.Keys)
            {
                if (!key.StartsWith('_') && seen.Add(key)) columns.Add(key);
            }
        }
    }

    /// <summary>
    /// For the agent work-folder field: the folder relative paths are resolved against, where <paramref name="path"/>
    /// points and whether it exists, and up to 200 existing subfolders (relative, three levels deep) to pick from.
    /// </summary>
    public AgentWorkFolderInfo DescribeAgentWorkFolder(string? path)
    {
        var root = ResolveDataPath(".");
        var info = new AgentWorkFolderInfo { Root = root };
        if (!string.IsNullOrWhiteSpace(path))
        {
            info.Resolved = ResolveDataPath(path);
            info.Exists = Directory.Exists(info.Resolved);
        }

        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", "profiles", "pipelines", "history", "src" };
        void Walk(string dir, int depth)
        {
            if (depth > 3 || info.Folders.Count >= 200) return;
            IEnumerable<string> subs;
            try { subs = Directory.EnumerateDirectories(dir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            foreach (var sub in subs)
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith('.') || (depth == 1 && skip.Contains(name)) || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
                if (info.Folders.Count >= 200) return;
                info.Folders.Add(Path.GetRelativePath(root, sub).Replace('\\', '/'));
                Walk(sub, depth + 1);
            }
        }
        Walk(root, 1);
        return info;
    }

    /// <summary>A picked absolute folder as the path to store: relative to the data folder when inside it.</summary>
    public string ToAgentWorkFolderValue(string absolute)
    {
        var root = ResolveDataPath(".").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(absolute);
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? Path.GetRelativePath(root, full).Replace('\\', '/') : full;
    }

    private string ResolveDataPath(string path)
    {
        var trimmed = path.Trim().Trim('"');
        if (Path.IsPathRooted(trimmed)) return Path.GetFullPath(trimmed);
        var root = _pipelineStore.RootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var baseDir = Path.GetDirectoryName(root);
        return Path.GetFullPath(Path.Combine(string.IsNullOrEmpty(baseDir) ? Directory.GetCurrentDirectory() : baseDir, trimmed));
    }

    private static PipelinePostActionRunResult NewAiResult(PipelinePostActionDef action, List<PipelineRecordResult> records, string actionType) => new()
    {
        ActionId = action.Id,
        Description = action.Description,
        Trigger = action.Trigger,
        RouteId = action.RouteId,
        ActionType = actionType,
        ExecutionMode = actionType == "agent" ? "batch" : action.ExecutionMode,
        TargetRecordCount = records.Count,
        TargetRecordIds = records.Select(r => r.RecordId).ToList(),
        Status = "ok"
    };

    private static PipelinePostActionRunResult Fail(PipelinePostActionRunResult result, Stopwatch sw, string message)
    {
        sw.Stop();
        result.Status = "error";
        result.ErrorMessage = message;
        result.DurationMs = sw.ElapsedMilliseconds;
        return result;
    }

    private static string SafeName(string id)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var s = new string((id ?? "agent").Select(c => invalid.Contains(c) || c is '(' or ')' or ',' ? '-' : c).ToArray());
        return string.IsNullOrWhiteSpace(s) ? "agent" : s;
    }

    private static string OneLine(string s) => s.Replace("\r", " ").Replace("\n", " ");

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}

public sealed class AgentWorkFolderInfo
{
    [System.Text.Json.Serialization.JsonPropertyName("root")] public string Root { get; set; } = string.Empty;
    [System.Text.Json.Serialization.JsonPropertyName("resolved")] public string? Resolved { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("exists")] public bool Exists { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("folders")] public List<string> Folders { get; set; } = [];
}
