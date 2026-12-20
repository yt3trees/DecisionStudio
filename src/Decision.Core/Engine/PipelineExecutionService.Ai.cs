using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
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
            var field = string.IsNullOrWhiteSpace(cfg.OutputField) ? DefaultLlmOutputField : cfg.OutputField.Trim();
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
                if (isMock)
                {
                    text = RecordTemplateRenderer.Render(string.IsNullOrWhiteSpace(cfg.MockOutput) ? "[mock] {{_routeLabel}} {{_source}}" : cfg.MockOutput, tplRec).Trim();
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
                        MaxTurns = 1,
                        TimeoutSec = action.TimeoutSec
                    }, token);
                    lock (gate)
                    {
                        if (r.CostUsd is { } c) { cost += c; anyCost = true; }
                        if (!r.Success) errors.Add($"{rec.Source}: {r.Error}");
                    }
                    if (!r.Success) return;
                    text = r.Text;
                }

                // Each record is handled by one worker, so its own fields need no lock.
                rec.Fields[field] = text;
                outputs[i] = text;
            }, cancellationToken);

            sw.Stop();
            var written = outputs.Count(o => o is not null);
            result.OutputField = field;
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

            logs.Add(Log(errors.Count > 0 ? "warn" : "info", "post-action",
                $"LLM step '{action.Id}' wrote '{field}' on {written}/{records.Count} record(s){(isMock ? " (mock)" : string.Empty)}."));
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
        string batchText;
        if (isMock)
        {
            batchText = RecordTemplateRenderer.Render(string.IsNullOrWhiteSpace(cfg.MockOutput) ? "[mock] {{_count}} record(s)" : cfg.MockOutput, batchRec).Trim();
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
                MaxTurns = 1,
                TimeoutSec = action.TimeoutSec
            }, cancellationToken);
            result.CostUsd = r.CostUsd;
            if (!r.Success)
            {
                logs.Add(Log("error", "post-action", $"LLM step '{action.Id}' failed: {r.Error}"));
                return Fail(result, sw, r.Error ?? "LLM call failed.");
            }
            batchText = r.Text;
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
        var runRel = Path.Combine(".decision-agent", $"{DateTime.Now:yyyyMMdd-HHmmss}-{SafeName(action.Id)}");
        var runDir = Path.Combine(workDir, runRel);
        var recordsRel = Path.Combine(runRel, "records.json").Replace('\\', '/');
        var tplRec = new PipelineRecord
        {
            RecordId = action.Id,
            Source = action.Id,
            Fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["_recordsFile"] = recordsRel,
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
            var mockText = RecordTemplateRenderer.Render(
                string.IsNullOrWhiteSpace(cfg.MockOutput) ? "[mock] The agent was not started. In Live mode it works on {{_count}} record(s) in {{_workDir}}." : cfg.MockOutput,
                tplRec).Trim();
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

        var system = string.IsNullOrWhiteSpace(cfg.SystemPrompt) ? AgentBaseSystemPrompt : AgentBaseSystemPrompt + "\n\n" + cfg.SystemPrompt;
        var r = await _aiRunner.RunAsync(cfg.Engine, new PipelineAiRequest
        {
            Prompt = task,
            SystemPrompt = system,
            Model = cfg.Model,
            Effort = cfg.Effort,
            WorkDirectory = workDir,
            Tools = tools,
            AllowedTools = allowed,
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
        if (!r.Success)
        {
            result.Status = "error";
            result.ErrorMessage = r.Error;
            logs.Add(Log("error", "post-action", $"Agent step '{action.Id}' failed: {r.Error}"));
            return result;
        }

        logs.Add(Log("info", "post-action", $"Agent step '{action.Id}' finished on {records.Count} record(s) in {result.DurationMs} ms (folder {runDir})."));
        return result;
    }

    /// <summary>Splits rules like "Write(out/**)" into the tool names to enable and the rules to allow, dropping code-running tools.</summary>
    public static (List<string> Tools, List<string> Allowed, List<string> Blocked) SplitAgentTools(IEnumerable<string>? rules)
    {
        var tools = new List<string>();
        var allowed = new List<string>();
        var blocked = new List<string>();
        foreach (var raw in rules ?? [])
        {
            var rule = (raw ?? string.Empty).Trim();
            if (rule.Length == 0) continue;
            var paren = rule.IndexOf('(');
            var name = (paren > 0 ? rule[..paren] : rule).Trim();
            if (PipelineAgentConfig.BlockedTools.Contains(name, StringComparer.OrdinalIgnoreCase) || name.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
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
        var s = new string((id ?? "agent").Select(c => invalid.Contains(c) ? '-' : c).ToArray());
        return string.IsNullOrWhiteSpace(s) ? "agent" : s;
    }

    private static string OneLine(string s) => s.Replace("\r", " ").Replace("\n", " ");

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
