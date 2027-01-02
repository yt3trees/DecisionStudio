using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Decision.Core.Connectors;
using Decision.Core.Models;

namespace Decision.Core.Engine;

/// <summary>SQL Server, GitHub, Jira and Outlook.</summary>
public sealed partial class PipelineExecutionService
{
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex SqlParameterRegex();

    /// <summary>PowerShell adds the script position to an error; that means nothing for a script the user never sees.</summary>
    [GeneratedRegex(@"\r?\n[^\r\n]*[\\/]run\.ps1:\d+[\s\S]*$")]
    private static partial Regex ScriptPositionRegex();

    private static string? BuiltInError(string? message) => message is null ? null : ScriptPositionRegex().Replace(message, string.Empty).Trim();

    private static bool IsTracker(ConnectorManifest manifest) => manifest.IsBuiltIn && manifest.Id is "github" or "jira";

    /// <summary>Only chat and custom connectors choose between one call for all records and one per record.</summary>
    private static bool HasExecutionMode(ConnectorManifest manifest) => !manifest.IsBuiltIn || manifest.Id is "teams" or "slack";

    /// <summary>A setting that cannot work, found without connecting anywhere.</summary>
    private static string? ConnectorProblem(ConnectorManifest manifest, PipelineConnectorConfig cfg, string kind)
    {
        if (!manifest.IsBuiltIn) return null;
        string S(string name) => Setting(manifest, cfg, name).Trim();
        var output = kind == ConnectorKinds.Output;
        switch (manifest.Id)
        {
            case "excel":
                return output && TemplateLines(S("columns")).Count == 0 ? "'columns' needs at least one \"column = template\" line." : null;
            case "sqlserver" when !output:
                if (S("mockRecords") is not { Length: > 0 } mock) return null;
                try
                {
                    return JsonNode.Parse(mock) is JsonArray a && a.All(x => x is JsonObject) ? null : "'mockRecords' must be a JSON array of objects.";
                }
                catch (JsonException)
                {
                    return "'mockRecords' is not valid JSON.";
                }
            case "sqlserver":
                var statement = S("statement");
                // Text pasted into the statement could be run as SQL.
                if (statement.Contains("{{", StringComparison.Ordinal)) return "'statement' must not contain {{fields}}. Use @names and fill them in 'parameters'.";
                var names = TemplateLines(S("parameters")).Select(p => p.Column).ToList();
                if (names.Count == 0) return "'parameters' needs at least one \"name = template\" line.";
                if (names.FirstOrDefault(n => !SqlParameterRegex().IsMatch(n)) is { } bad) return $"'{bad}' is not a valid parameter name. Write it without @.";
                return names.FirstOrDefault(n => !Regex.IsMatch(statement, $"@{n}\\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) is { } unused
                    ? $"'statement' does not use @{unused}." : null;
            case "github":
                if (!GitHubIssues.IsRepository(S("repository"))) return "'repository' must look like owner/name.";
                return output ? S("token").Length == 0 ? "'token' is needed to write to GitHub." : TrackerProblem(S) : null;
            case "jira":
                if (output && S("action") == "create-issue" && S("project").Length == 0) return "'project' is needed to create an issue.";
                return output ? TrackerProblem(S) : null;
            case "outlook":
                return output && S("reply").Length + S("category").Length + S("moveTo").Length == 0 && S("markRead") != "true"
                    ? "Nothing to do: set reply, category, markRead or moveTo." : null;
            default:
                return null;
        }
    }

    private static string? TrackerProblem(Func<string, string> setting) => setting("action") switch
    {
        "create-issue" => setting("title").Length == 0 ? "'title' is needed to create an issue." : null,
        "comment" => setting("body").Length + setting("labels").Length + setting("transition").Length == 0 ? "Nothing to do: set body, labels or a status." : null,
        var other => $"Unknown action '{other}'."
    };

    // ---------------------------------------------------------------- GitHub and Jira

    private (TrackerClient? Client, string? Error) OpenTracker(ConnectorManifest manifest, PipelineConnectorConfig cfg, ResolvedScriptEnv? env)
    {
        var name = Setting(manifest, cfg, "token");
        var token = name.Length > 0 ? SecretValue(env, name) : null;
        if (name.Length > 0 && token is null) return (null, $"The secret variable '{name}' has no value. Set it in Environment variables.");
        var baseUrl = Setting(manifest, cfg, "baseUrl");
        return (manifest.Id == "github" ? GitHubIssues.Client(ConnectorHttp, baseUrl, token) : JiraIssues.Client(ConnectorHttp, baseUrl, Setting(manifest, cfg, "email"), token!), null);
    }

    private async Task<(List<Dictionary<string, object?>>? Records, string? Error)> ReadTrackerAsync(ConnectorManifest manifest, PipelineConnectorConfig cfg,
        ResolvedScriptEnv env, int maxRecords, int timeoutSec, List<PipelineLogEntry> logs, CancellationToken cancellationToken)
    {
        string S(string name) => Setting(manifest, cfg, name).Trim();
        var seconds = ScriptExecutionService.ResolveTimeoutSec(timeoutSec);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            var (client, error) = OpenTracker(manifest, cfg, env);
            if (client is null) return (null, error);
            var max = Math.Min(maxRecords, TrackerLimit(manifest, cfg));
            var notes = new List<string>();
            var records = manifest.Id == "github"
                ? await GitHubIssues.ReadAsync(client, S("repository"), S("kind"), S("state"), S("labels"), S("includeDiff") == "true", max, notes, limit.Token)
                : await JiraIssues.ReadAsync(client, S("email").Length > 0, S("jql"), S("extraFields"), max, limit.Token);
            logs.Add(Log("info", "input", $"Loaded {records.Count} item(s) from {manifest.Name}." + (records.Count == max ? " There may be more: maxItems was reached." : string.Empty)));
            logs.AddRange(notes.Select(n => Log("warn", "input", n)));
            return (records, null);
        }
        catch (TrackerException ex)
        {
            return (null, $"{manifest.Name}: {ex.Message}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, $"{manifest.Name} did not answer within {seconds} seconds.");
        }
    }

    private static int TrackerLimit(ConnectorManifest manifest, PipelineConnectorConfig cfg) =>
        int.TryParse(Setting(manifest, cfg, "maxItems"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 1, 1000) : 50;

    private static List<TrackerChange> TrackerChanges(ConnectorManifest manifest, PipelineConnectorConfig cfg, List<PipelineRecordResult> records)
    {
        var create = Setting(manifest, cfg, "action") == "create-issue";
        return records.Take(TrackerLimit(manifest, cfg)).Select(rec =>
        {
            var tpl = TemplateRecord(rec);
            string R(string name) => RenderSetting(Setting(manifest, cfg, name), tpl).Trim();
            return new TrackerChange(rec.Source, create ? string.Empty : R(manifest.Id == "github" ? "number" : "issueKey"),
                create ? OneLine(R("title")) : string.Empty, R("body"), ConnectorText.List(R("labels")), create ? string.Empty : R("transition"));
        }).ToList();
    }

    private async Task<string?> WriteTrackerAsync(PipelinePostActionDef action, ConnectorManifest manifest, PipelineConnectorConfig cfg,
        List<PipelineRecordResult> records, PipelinePostActionRunResult result, CancellationToken cancellationToken)
    {
        var changes = TrackerChanges(manifest, cfg, records);
        var create = Setting(manifest, cfg, "action") == "create-issue";
        // Checked for every record before the first one is written.
        foreach (var c in changes)
        {
            if (create && c.Title.Length == 0) return $"The title is empty for '{c.Source}'. Nothing was written.";
            if (!create && !(manifest.Id == "github" ? GitHubIssues.IsNumber(c.Target) : JiraIssues.IsKey(c.Target)))
                return $"'{c.Target}' is not an issue {(manifest.Id == "github" ? "number" : "key")} ({c.Source}). Nothing was written.";
        }

        var seconds = ScriptExecutionService.ResolveTimeoutSec(action.TimeoutSec);
        var done = 0;
        string Failed(string reason) => $"{manifest.Name}: {reason}" + (done > 0 ? $" {done} of {changes.Count} item(s) were written before this; running the step again writes them again." : string.Empty);
        try
        {
            var (client, error) = OpenTracker(manifest, cfg, ActiveScriptEnv.Value);
            if (client is null) return error;
            foreach (var change in changes)
            {
                if (done > 0) await Task.Delay(ConnectorMessageInterval, cancellationToken);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(TimeSpan.FromSeconds(seconds));
                try
                {
                    result.Logs.Add(manifest.Id == "github"
                        ? await GitHubIssues.WriteAsync(client, Setting(manifest, cfg, "repository").Trim(), change, limit.Token)
                        : await JiraIssues.WriteAsync(client, Setting(manifest, cfg, "project").Trim(), Setting(manifest, cfg, "issueType").Trim(), change, limit.Token));
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return Failed($"no answer within {seconds} seconds for '{change.Source}'. It may have been written.");
                }
                done++;
            }
        }
        catch (TrackerException ex)
        {
            return Failed(ex.Message);
        }
        var left = records.Count - changes.Count;
        result.OutputPreview = $"Wrote {done} item(s) to {manifest.Name}." + (left > 0 ? $" {left} record(s) were over maxItems and not written." : string.Empty);
        result.OutputText = string.Join(Environment.NewLine, result.Logs.Prepend(result.OutputPreview));
        return null;
    }

    // ---------------------------------------------------------------- SQL Server and Outlook

    /// <summary>What the script receives for each record: only the filled-in values, never the whole record.</summary>
    private static Dictionary<string, object?> ScriptValues(ConnectorManifest manifest, PipelineConnectorConfig cfg, PipelineRecordResult rec)
    {
        Dictionary<string, object?> values;
        if (manifest.Id == "sqlserver")
        {
            values = TemplateValues(manifest, cfg, "parameters", rec);
        }
        else
        {
            var tpl = TemplateRecord(rec);
            values = new(StringComparer.OrdinalIgnoreCase);
            foreach (var name in new[] { "reply", "category" }) values[name] = RenderSetting(Setting(manifest, cfg, name), tpl).Trim();
            foreach (var name in new[] { "_entryId", "_storeId" })
                values[name] = RecordTemplateRenderer.TryResolveValue(tpl, name, out var id) && id is not null ? RecordTemplateRenderer.FormatValue(id) : string.Empty;
        }
        values["__source"] = rec.Source;
        return values;
    }

    private async Task<string?> RunBuiltInScriptAsync(string script, PipelinePostActionDef action, ConnectorManifest manifest, PipelineConnectorConfig cfg,
        List<PipelineRecordResult> records, PipelinePostActionRunResult result, CancellationToken cancellationToken)
    {
        var (env, secrets, error) = ConnectorEnvironment(manifest, cfg, ConnectorKinds.Output, ActiveScriptEnv.Value);
        if (error is not null) return error;
        var payload = records.Select(r => ScriptValues(manifest, cfg, r)).ToList();
        if (manifest.Id == "outlook" && payload.FirstOrDefault(p => p["_entryId"] is "") is { } unknown)
            return $"'{unknown["__source"]}' has no _entryId. The records must come from the Outlook input. Nothing was changed.";
        var run = await _scriptService.RunPostActionAsync("powershell", script, payload, action.TimeoutSec, cancellationToken, env, secrets);
        result.Logs.AddRange(run.Logs);
        result.ExitCode = run.ExitCode;
        if (!run.Success) return BuiltInError(run.ErrorMessage) ?? $"Connector '{manifest.Id}' failed.";
        result.OutputPreview = string.Join(Environment.NewLine, result.Logs.TakeLast(10));
        return null;
    }

    /// <summary>The exact changes, for approval and for Mock mode.</summary>
    private static void AppendChanges(StringBuilder sb, ConnectorManifest manifest, PipelineConnectorConfig cfg, List<PipelineRecordResult> records)
    {
        const int Shown = 20;
        if (IsTracker(manifest))
        {
            var changes = TrackerChanges(manifest, cfg, records);
            foreach (var c in changes.Take(Shown))
            {
                sb.AppendLine(c.Target.Length == 0 ? $"+ {c.Title}" : $"{(manifest.Id == "github" ? "#" : string.Empty)}{c.Target} ({c.Source})");
                if (c.Labels.Count > 0) sb.AppendLine($"labels: {string.Join(", ", c.Labels)}");
                if (c.Transition.Length > 0) sb.AppendLine($"status: {c.Transition}");
                if (c.Body.Length > 0) sb.AppendLine(c.Body);
                sb.AppendLine("---");
            }
            if (changes.Count > Shown) sb.AppendLine($"… +{changes.Count - Shown}");
            if (records.Count > changes.Count) sb.AppendLine($"({records.Count - changes.Count} record(s) are over maxItems and are not written.)");
            return;
        }
        if (manifest.Id == "sqlserver") sb.AppendLine(Setting(manifest, cfg, "statement").Trim()).AppendLine();
        foreach (var rec in records.Take(Shown))
        {
            var values = ScriptValues(manifest, cfg, rec).Where(v => v.Key is not ("__source" or "_entryId" or "_storeId") && (manifest.Id == "sqlserver" || v.Value is not ""));
            sb.AppendLine($"{rec.Source}: {string.Join(", ", values.Select(v => $"{(manifest.Id == "sqlserver" ? "@" : string.Empty)}{v.Key} = {(v.Value is null ? "NULL" : RecordTemplateRenderer.FormatValue(v.Value))}"))}");
        }
        if (records.Count > Shown) sb.AppendLine($"… +{records.Count - Shown}");
    }
}
