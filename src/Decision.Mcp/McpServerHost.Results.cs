using System.Text.Json;
using System.Text.Json.Nodes;
using Decision.Core.Engine;
using Decision.Core.Models;

namespace Decision.Mcp;

/// <summary>Short results for agents: what to act on first, and how to ask for the rest.</summary>
public sealed partial class McpServerHost
{
    private const int DefaultResultLimit = 20;

    private static JsonObject DetailSchema(string description) => new()
    {
        ["type"] = "string", ["enum"] = new JsonArray("summary", "full"), ["description"] = description
    };

    private static bool IsFull(JsonObject args) =>
        string.Equals(args["detail"]?.GetValue<string>(), "full", StringComparison.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions ShortJson = new(JsonOptions) { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static string ToolJson(JsonNode? id, object payload, bool isError = false) =>
        BuildToolTextSuccess(id, JsonSerializer.Serialize(payload, ShortJson), isError);

    /// <summary>The files and text handed over for this run, or null when the run uses the saved input.</summary>
    private async Task<List<QuickInputFile>?> HandedOverAsync(JsonObject args, string pipelineKey, CancellationToken cancellationToken)
    {
        var paths = args["inputFiles"] switch
        {
            JsonArray list => list.Select(n => n?.GetValue<string>() ?? string.Empty).ToList(),
            JsonValue one => [one.GetValue<string>()],
            _ => []
        };
        var text = args["inputText"]?.GetValue<string>();
        // An empty list or text is a mistake of the caller: running the saved input instead would judge the wrong data.
        if (args["inputFiles"] is not null && paths.Count == 0) throw new ArgumentException("inputFiles is empty.");
        if (paths.Count == 0 && text is null) return null;

        var pipeline = _pipelineStore.GetPipeline(pipelineKey)?.Pipeline ?? throw new FileNotFoundException($"Pipeline not found: {pipelineKey}");
        if (!_chatMode)
        {
            foreach (var p in paths)
            {
                EnsureAllowedExternalPath(p, "run_decision_pipeline inputFiles");
            }
        }
        var files = await PipelineExecutionService.LoadHandedOverFilesAsync(pipeline, paths, cancellationToken);
        if (text is not null) files.Add(PipelineExecutionService.HandedOverText(pipeline, text, args["inputTextName"]?.GetValue<string>()));
        return files;
    }

    private static object CompactRun(PipelineRunResult run, JsonObject args, bool trial = false, bool saved = true)
    {
        var limit = Math.Clamp(args["resultLimit"]?.GetValue<int>() ?? DefaultResultLimit, 0, 200);
        // Errors and records that stop or ask a person come first; the input order is kept within each group.
        var shown = run.Records.OrderBy(Urgency).Take(limit).ToList();
        var omitted = run.Records.Count - shown.Count;
        var waiting = run.PostActionResults.Any(a => a.Status == "pending_approval");
        var hints = new List<string>();
        if (waiting) hints.Add("Steps with status pending_approval wait for a person, who approves them in Decision Studio (Reviews). You cannot approve them.");
        if (saved && string.IsNullOrEmpty(run.ErrorMessage) && run.Records.Count > 0)
            hints.Add($"One record in full: list_pipeline_runs(runId='{run.RunId}', recordId=...).");
        if (omitted > 0)
        {
            hints.Add(saved
                ? "To see the omitted records, call list_pipeline_runs with this runId and a higher resultLimit. Do not run the pipeline again for that."
                : "Raise resultLimit to see the omitted records.");
        }

        return new
        {
            runId = saved && run.RunId.Length > 0 ? run.RunId : null,
            pipelineKey = run.PipelineKey,
            mode = run.Mode,
            dryRun = run.DryRun,
            trial = trial ? true : (bool?)null,
            oneOff = run.OneOff ? true : (bool?)null,
            errorMessage = run.ErrorMessage,
            totalRecords = run.TotalRecords,
            newOnly = run.NewOnly,
            processedCount = run.ProcessedCount,
            errorCount = run.ErrorCount,
            skippedCount = run.SkippedCount,
            filteredOutCount = run.FilteredOutCount,
            unmatchedCount = run.UnmatchedCount > 0 ? run.UnmatchedCount : (int?)null,
            durationMs = run.DurationMs,
            routeCounts = run.RouteCounts,
            branches = run.BranchSummaries?.Select(b => new { b.BranchId, b.Label, b.RecordCount, b.RouteCounts }),
            records = shown.Select(r => CompactRecord(r, run.DryRun)),
            omittedRecords = omitted > 0 ? omitted : (int?)null,
            postActions = run.PostActionResults.Count == 0 ? null : run.PostActionResults.Select(a => new
            {
                a.ActionId, a.BranchId, a.RouteId, a.ActionType, a.Status, a.TargetRecordCount, a.ErrorMessage,
                output = Clip(a.OutputText ?? a.OutputPreview, 1000)
            }),
            problems = run.Logs.Where(l => l.Level is "warn" or "error").Select(l => $"{l.Stage}: {Clip(l.Message, 300)}").Distinct().Take(20).ToList() is { Count: > 0 } p ? p : null,
            hints = hints.Count > 0 ? hints : null
        };
    }

    private static object CompactRecord(PipelineRecordResult r, bool dryRun)
    {
        var final = Final(r);
        return new
        {
            recordId = r.RecordId,
            source = r.Source,
            status = r.Status,
            note = r.Note,
            branch = r.BranchLabel ?? r.BranchId,
            preview = dryRun ? Clip(r.ContextPreview, 200) : null,
            inputProblems = dryRun ? r.InputProblems : null,
            result = final is null ? null : CompactExecution(final),
            // A chained profile judged last; this is what the first judgement said.
            firstRoute = final is not null && !ReferenceEquals(final, r.Execution) ? r.Execution?.Route : null
        };
    }

    private static object CompactFolder(FolderBatchResult run) => new
    {
        run.ProfileKey, run.FolderPath, run.Mode, run.DryRun, run.TotalMatchedFiles, run.FilteredOutCount,
        run.ProcessedCount, run.SkippedCount, run.ErrorCount, run.RouteCounts,
        items = run.Items.OrderBy(i => Urgency(i.Status, i.Execution)).Select(i => new
        {
            i.RelativePath,
            i.Status,
            i.SkipReason,
            sizeBytes = run.DryRun ? i.SizeBytes : (long?)null,
            truncated = i.Truncated ? true : (bool?)null,
            result = i.Execution is null ? null : CompactExecution(i.Execution)
        })
    };

    private static object CompactExecution(DecisionExecutionResult e) => new
    {
        e.Route,
        e.RouteLabel,
        e.RouteDescription,
        e.AgentAction,
        confidence = e.DecisionConfidence,
        answers = e.Answers.Count == 0 ? null : e.Answers.GroupBy(a => a.Name).ToDictionary(g => g.Key, g => (object?)(g.First() switch
        {
            { Value: { } value } => value,
            { Level: { } level } => level,
            var a => a.Probability is { } p ? Math.Round(p, 3) : null
        })),
        e.InputWarnings,
        e.ErrorKind,
        e.ErrorMessage
    };

    /// <summary>The judgement that counts: the last chained profile that answered, otherwise the first one (as in the review inbox).</summary>
    private static DecisionExecutionResult? Final(PipelineRecordResult r) =>
        r.ChainedResults.LastOrDefault(c => string.IsNullOrEmpty(c.Execution.ErrorKind))?.Execution ?? r.Execution;

    private static int Urgency(PipelineRecordResult r) => Urgency(r.Status, Final(r));

    private static int Urgency(string status, DecisionExecutionResult? e)
    {
        if (status == "error" || !string.IsNullOrEmpty(e?.ErrorKind)) return 0;
        return AgentActions.Normalize(e?.AgentAction) switch
        {
            AgentActions.Stop => 1,
            AgentActions.AskHuman => 2,
            AgentActions.Proceed => 3,
            // Profiles without agentAction: the route color says as much.
            _ => e?.RouteColor switch { "danger" => 1, "warn" => 2, _ => 3 }
        };
    }

    private static string? Clip(string? text, int max) =>
        string.IsNullOrEmpty(text) ? null : text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)] + "…";
}
