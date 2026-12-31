using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Decision.Core.Connectors;
using Decision.Core.Models;

namespace Decision.Core.Engine;

public sealed partial class PipelineExecutionService
{
    private static readonly HttpClient DefaultConnectorHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private ConnectorCatalog? _connectors;

    /// <summary>Built-in connectors and the ones in the connectors folder beside pipelines.</summary>
    public ConnectorCatalog Connectors => _connectors ??= new ConnectorCatalog(() => ResolveDataPath(ConnectorCatalog.FolderName));

    /// <summary>Replaced by tests.</summary>
    public HttpClient ConnectorHttp { get; set; } = DefaultConnectorHttp;

    /// <summary>Pause between messages of a per-item notification; Slack accepts about one per second.</summary>
    public TimeSpan ConnectorMessageInterval { get; set; } = TimeSpan.FromSeconds(1.1);

    [GeneratedRegex(@"^\s*\{\{\s*([^{}]+?)\s*\}\}\s*$")]
    private static partial Regex SinglePlaceholderRegex();

    /// <summary>An empty setting stays empty; the renderer would answer an empty template with the whole record.</summary>
    private static string RenderSetting(string template, PipelineRecord record) =>
        string.IsNullOrWhiteSpace(template) ? string.Empty : RecordTemplateRenderer.Render(template, record);

    private static string Setting(ConnectorManifest manifest, PipelineConnectorConfig cfg, string name)
    {
        var value = cfg.Text(name);
        return string.IsNullOrWhiteSpace(value)
            ? manifest.Settings.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))?.Default ?? string.Empty
            : value;
    }

    // ---------------------------------------------------------------- input

    private async Task<(List<Dictionary<string, object?>>? Records, string? Error)> LoadConnectorRecordsAsync(
        PipelineInputConfig input,
        PipelinePreprocessConfig pre,
        ResolvedScriptEnv scriptEnv,
        int maxRecords,
        string mode,
        List<PipelineLogEntry> logs,
        CancellationToken cancellationToken)
    {
        var cfg = input.Connector;
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.Id)) return (null, "No input connector is selected.");
        var manifest = Connectors.Find(cfg.Id);
        if (manifest is null) return (null, $"Connector not found: {cfg.Id}");
        if (!manifest.Supports(ConnectorKinds.Input)) return (null, $"Connector '{cfg.Id}' cannot be used as an input.");
        if (MissingSetting(manifest, cfg, ConnectorKinds.Input) is { } missing) return (null, $"Connector '{cfg.Id}' needs the setting '{missing}'.");

        List<Dictionary<string, object?>> records;
        if (IsExcel(manifest))
        {
            // Excel only reads a local file, so Mock mode reads it too.
            var path = ResolveDataPath(Setting(manifest, cfg, "path"));
            records = ExcelWorkbook.ReadRows(path, Setting(manifest, cfg, "sheet"), HeaderRow(manifest, cfg), maxRecords);
            logs.Add(Log("info", "input", $"Loaded {records.Count} row(s) from {Path.GetFileName(path)}."));
        }
        else if (!string.Equals(mode, "live", StringComparison.OrdinalIgnoreCase))
        {
            var sample = Setting(manifest, cfg, "mockRecords");
            if (sample.Trim().Length == 0) sample = JsonSerializer.Serialize(manifest.MockRecords ?? []);
            else if (ConnectorProblem(manifest, cfg, ConnectorKinds.Input) is { } wrong) return (null, wrong);
            records = ScriptExecutionService.ParseRecordsFromJson(sample);
            logs.Add(Log(records.Count == 0 ? "warn" : "info", "input", records.Count == 0
                ? $"Connector '{cfg.Id}' was not called (Mock mode), and it has no mockRecords. Switch to Live to read the real data."
                : $"Mock mode: {records.Count} sample record(s) from connector '{cfg.Id}'."));
        }
        else if (ConnectorProblem(manifest, cfg, ConnectorKinds.Input) is { } problem)
        {
            return (null, problem);
        }
        else if (IsTracker(manifest))
        {
            var (items, error) = await ReadTrackerAsync(manifest, cfg, scriptEnv, maxRecords, pre.TimeoutSec, logs, cancellationToken);
            if (items is null) return (null, error);
            records = items;
        }
        else
        {
            var (env, secrets, error) = ConnectorEnvironment(manifest, cfg, ConnectorKinds.Input, scriptEnv);
            if (error is not null) return (null, error);
            env["CONNECTOR_MAX_RECORDS"] = maxRecords.ToString(CultureInfo.InvariantCulture);
            logs.Add(Log("info", "input", $"Running connector '{cfg.Id}'..."));
            var output = await _scriptService.RunPreprocessAsync(
                manifest.IsBuiltIn ? "powershell" : manifest.Engine, ConnectorCatalog.BuiltInScript(manifest) ?? ConnectorCatalog.ReadScript(manifest),
                null, null, null, pre.TimeoutSec, cancellationToken, env, secrets);
            AppendScriptLogs(logs, "input", output.Logs);
            if (!output.Success) return (null, (manifest.IsBuiltIn ? BuiltInError(output.ErrorMessage) : output.ErrorMessage) ?? $"Connector '{cfg.Id}' failed.");
            records = output.Records;
        }

        if (!pre.Enabled) return (records, null);
        var script = ResolveScriptText(pre.Script, pre.ScriptFile);
        if (string.IsNullOrWhiteSpace(script)) return (null, "Preprocess is enabled, but the script is empty.");
        var preOut = await _scriptService.RunPreprocessAsync(
            pre.Engine, script, null, null, records, pre.TimeoutSec, cancellationToken, scriptEnv.Env, scriptEnv.Secrets);
        AppendScriptLogs(logs, "preprocess", preOut.Logs);
        return preOut.Success ? (preOut.Records, null) : (null, preOut.ErrorMessage ?? "Preprocess script failed.");
    }

    private static int HeaderRow(ConnectorManifest manifest, PipelineConnectorConfig cfg) =>
        int.TryParse(Setting(manifest, cfg, "headerRow"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 1;

    private static string? MissingSetting(ConnectorManifest manifest, PipelineConnectorConfig cfg, string kind) =>
        manifest.SettingsFor(kind).FirstOrDefault(s => s.Required && string.IsNullOrWhiteSpace(Setting(manifest, cfg, s.Name)))?.Name;

    private static string? SecretValue(ResolvedScriptEnv? env, string name) =>
        env is not null && env.Env.TryGetValue(name.Trim(), out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    /// <summary>What a custom connector's script sees: CONNECTOR_SETTINGS (JSON), CONNECTOR_KIND and CONNECTOR_DIR.</summary>
    private static (Dictionary<string, string> Env, List<string> Secrets, string? Error) ConnectorEnvironment(
        ConnectorManifest manifest, PipelineConnectorConfig cfg, string kind, ResolvedScriptEnv? scriptEnv)
    {
        var env = new Dictionary<string, string>(scriptEnv?.Env ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        var secrets = new List<string>(scriptEnv?.Secrets ?? []);
        var settings = new JsonObject();
        foreach (var s in manifest.SettingsFor(kind))
        {
            var text = Setting(manifest, cfg, s.Name);
            if (s.IsSecret)
            {
                if (text.Length == 0) continue;
                if (SecretValue(scriptEnv, text) is not { } secret)
                    return (env, secrets, $"The secret variable '{text}' has no value. Set it in Environment variables.");
                settings[s.Name] = secret;
                secrets.Add(secret);
                continue;
            }
            settings[s.Name] = s.Type switch
            {
                "boolean" => string.Equals(text.Trim(), "true", StringComparison.OrdinalIgnoreCase),
                "number" => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null,
                _ => text
            };
        }
        env["CONNECTOR_SETTINGS"] = settings.ToJsonString();
        env["CONNECTOR_KIND"] = kind;
        env["CONNECTOR_DIR"] = manifest.Directory ?? string.Empty;
        return (env, secrets, null);
    }

    // ---------------------------------------------------------------- output

    private static bool IsExcel(ConnectorManifest manifest) => manifest.IsBuiltIn && manifest.Id == "excel";

    private static bool IsPerItem(PipelinePostActionDef action) =>
        string.Equals(action.ExecutionMode, "per-item", StringComparison.OrdinalIgnoreCase);

    /// <summary>Connector templates also read one answer by its question: {{_answer.category}}.</summary>
    private static PipelineRecord TemplateRecord(PipelineRecordResult rec)
    {
        var fields = ToScriptRecordPayload(rec);
        var answers = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in rec.Execution?.Answers ?? []) answers[a.Name] = a.Kind == "boolean" ? a.Probability : a.Kind == "score" ? a.Level ?? (object?)a.Score : a.Value;
        fields["_answer"] = answers;
        return new() { RecordId = rec.RecordId, Index = rec.Index, Source = rec.Source, Fields = fields };
    }

    /// <summary>For the settings form: the value to store for a workbook, and its sheets, columns and first rows.</summary>
    public (string Value, ExcelOverview Overview) DescribeWorkbook(string path, string? sheet, int headerRow)
    {
        var full = ResolveDataPath(path);
        return (Path.IsPathRooted(path.Trim().Trim('"')) ? ToAgentWorkFolderValue(full) : path.Trim(), ExcelWorkbook.Describe(full, sheet, headerRow));
    }

    /// <summary>Workbooks beside the pipelines folder, to pick from: relative, at most four folders deep.</summary>
    public List<string> FindWorkbooks()
    {
        var root = ResolveDataPath(".");
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", "profiles", "pipelines", "history", "src" };
        var found = new List<string>();
        void Walk(string dir, int depth)
        {
            try
            {
                var workbookEnumOptions = new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive };
                foreach (var file in Directory.EnumerateFiles(dir, "*.xls?", workbookEnumOptions))
                {
                    if (found.Count >= 200) return;
                    var fileName = Path.GetFileName(file);
                    if (Decision.Core.Portable.PortableConnectors.IsWorkbook(file)
                        && !fileName.StartsWith("~$", StringComparison.Ordinal)
                        && !MacMetadataFiles.IsMacMetadataFile(fileName))
                        found.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
                }
                if (depth == 4) return;
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (!name.StartsWith('.') && !skip.Contains(name)) Walk(sub, depth + 1);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Walk(root, 0);
        found.Sort(StringComparer.OrdinalIgnoreCase);
        return found;
    }

    private async Task<PipelinePostActionRunResult> RunConnectorPostActionAsync(
        PipelinePostActionDef action,
        List<PipelineRecordResult> records,
        string mode,
        bool allowUnconfirmed,
        List<PipelineLogEntry> logs,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var result = NewAiResult(action, records, "connector");
        var cfg = action.Connector;
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.Id)) return Fail(result, sw, "No connector is selected.");
        var manifest = Connectors.Find(cfg.Id);
        if (manifest is null) return Fail(result, sw, $"Connector not found: {cfg.Id}");
        if (!manifest.Supports(ConnectorKinds.Output)) return Fail(result, sw, $"Connector '{cfg.Id}' cannot be used as a post-action.");
        if (!HasExecutionMode(manifest)) result.ExecutionMode = "batch";
        if (MissingSetting(manifest, cfg, ConnectorKinds.Output) is { } missing)
            return Fail(result, sw, $"Connector '{cfg.Id}' needs the setting '{missing}'.");
        if (ConnectorProblem(manifest, cfg, ConnectorKinds.Output) is { } problem) return Fail(result, sw, problem);

        result.ScriptPreview = ConnectorPreview(action, manifest, records);
        if (action.RequireConfirmation && !allowUnconfirmed)
        {
            sw.Stop();
            logs.Add(Log("info", "post-action", $"Connector step '{action.Id}' requires user confirmation ({records.Count} record(s))."));
            result.Status = "pending_approval";
            result.DurationMs = sw.ElapsedMilliseconds;
            result.OutputPreview = $"Awaiting confirmation for {records.Count} record(s).";
            return result;
        }
        if (!string.Equals(mode, "live", StringComparison.OrdinalIgnoreCase))
        {
            sw.Stop();
            result.DurationMs = sw.ElapsedMilliseconds;
            result.OutputPreview = "[mock] Nothing was written or sent.";
            result.OutputText = result.ScriptPreview;
            return result;
        }

        try
        {
            var error = IsExcel(manifest) ? WriteExcel(manifest, cfg, records, result)
                : IsTracker(manifest) ? await WriteTrackerAsync(action, manifest, cfg, records, result, cancellationToken)
                : ConnectorCatalog.BuiltInScript(manifest) is { } script ? await RunBuiltInScriptAsync(script, action, manifest, cfg, records, result, cancellationToken)
                : manifest.IsBuiltIn ? await SendChatAsync(action, manifest, cfg, records, result, cancellationToken)
                : await RunCustomOutputAsync(action, manifest, cfg, records, result, cancellationToken);
            AppendScriptLogs(logs, "post-action", result.Logs);
            if (error is not null) return Fail(result, sw, error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return Fail(result, sw, ex.Message);
        }
        sw.Stop();
        result.DurationMs = sw.ElapsedMilliseconds;
        return result;
    }

    /// <summary>What a person approves: the settings (a secret shows as its variable name) and the exact content.</summary>
    private static string ConnectorPreview(PipelinePostActionDef action, ConnectorManifest manifest, List<PipelineRecordResult> records)
    {
        var cfg = action.Connector!;
        var sb = new StringBuilder().AppendLine($"# {manifest.Name} · {records.Count} record(s)");
        foreach (var s in manifest.SettingsFor(ConnectorKinds.Output))
        {
            var value = Setting(manifest, cfg, s.Name);
            if (value.Length > 0) sb.AppendLine($"# {s.Name}: {OneLine(value)}");
        }
        sb.AppendLine();
        if (IsExcel(manifest))
        {
            foreach (var rec in records.Take(20))
            {
                var values = TemplateValues(manifest, cfg, "columns", rec);
                sb.AppendLine($"{rec.Source}: {string.Join(", ", values.Select(v => $"{v.Key} = {OneLine(RecordTemplateRenderer.FormatValue(v.Value))}"))}");
            }
            if (records.Count > 20) sb.AppendLine($"… +{records.Count - 20}");
        }
        else if (IsTracker(manifest) || ConnectorCatalog.BuiltInScript(manifest) is not null)
        {
            AppendChanges(sb, manifest, cfg, records);
        }
        else if (manifest.IsBuiltIn)
        {
            var messages = ChatMessages(action, manifest, cfg, records);
            sb.Append(string.Join("\n---\n", messages.Take(20).Select(m => $"{m.Title}\n{m.Body}")));
            if (messages.Count > 20) sb.Append($"\n---\n… +{messages.Count - 20}");
        }
        else
        {
            sb.Append(ConnectorCatalog.ReadScript(manifest));
        }
        return sb.ToString();
    }

    /// <summary>The "name = template" lines of a setting, filled in for one record.</summary>
    private static Dictionary<string, object?> TemplateValues(ConnectorManifest manifest, PipelineConnectorConfig cfg, string setting, PipelineRecordResult rec)
    {
        var tpl = TemplateRecord(rec);
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (column, template) in TemplateLines(Setting(manifest, cfg, setting)))
        {
            // A lone {{field}} keeps its type, so a number stays a number.
            if (SinglePlaceholderRegex().Match(template) is { Success: true } m && RecordTemplateRenderer.TryResolveValue(tpl, m.Groups[1].Value, out var raw))
            {
                if (raw is JsonElement el) raw = RecordTemplateRenderer.UnwrapJsonElement(el);
                if (raw is null or bool or int or long or double or decimal)
                {
                    values[column] = raw;
                    continue;
                }
            }
            values[column] = RenderSetting(template, tpl);
        }
        return values;
    }

    private static List<(string Column, string Template)> TemplateLines(string text) => text.ReplaceLineEndings("\n").Split('\n')
        .Select(line => (Line: line, At: line.IndexOf('=')))
        .Where(x => x.At > 0 && x.Line[..x.At].Trim().Length > 0)
        .Select(x => (x.Line[..x.At].Trim(), x.Line[(x.At + 1)..].Trim()))
        .ToList();

    private string? WriteExcel(ConnectorManifest manifest, PipelineConnectorConfig cfg, List<PipelineRecordResult> records, PipelinePostActionRunResult result)
    {
        var source = ResolveDataPath(Setting(manifest, cfg, "path"));
        var overwrite = string.Equals(Setting(manifest, cfg, "overwriteSource"), "true", StringComparison.OrdinalIgnoreCase);
        var output = Setting(manifest, cfg, "outputPath");
        var target = overwrite ? source
            : string.IsNullOrWhiteSpace(output)
                ? Path.Combine(Path.GetDirectoryName(source)!, $"{Path.GetFileNameWithoutExtension(source)}-result-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}{Path.GetExtension(source)}")
                : ResolveDataPath(output);
        if (!overwrite && string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
            return "outputPath is the source workbook. Turn on overwriteSource to write into it.";
        if (!string.Equals(Path.GetExtension(source), Path.GetExtension(target), StringComparison.OrdinalIgnoreCase))
            return $"outputPath must end with {Path.GetExtension(source)}, like the source workbook.";

        var keyColumn = Setting(manifest, cfg, "keyColumn").Trim();
        var keyField = Setting(manifest, cfg, "keyField").Trim();
        if (keyField.Length == 0) keyField = keyColumn;
        var updates = records.Select(rec =>
        {
            var tpl = TemplateRecord(rec);
            string? Field(string name) => name.Length > 0 && RecordTemplateRenderer.TryResolveValue(tpl, name, out var v) && v is not null
                ? RecordTemplateRenderer.FormatValue(v) : null;
            return new ExcelRowUpdate(rec.RecordId,
                int.TryParse(Field("_row"), NumberStyles.None, CultureInfo.InvariantCulture, out var row) ? row : null,
                Field("_rowHash"), Field(keyField), TemplateValues(manifest, cfg, "columns", rec));
        }).ToList();

        var written = ExcelWorkbook.WriteRows(source, target, Setting(manifest, cfg, "sheet"), HeaderRow(manifest, cfg),
            keyColumn.Length == 0 ? null : keyColumn, updates, backup: overwrite);
        result.Logs.AddRange(written.Problems.Take(200));
        if (written.Updated == 0) return "No row was written. " + string.Join(" ", written.Problems.Take(3));
        result.OutputPreview = $"Updated {written.Updated} of {records.Count} row(s)."
            + (written.Problems.Count > 0 ? $" {written.Problems.Count} problem(s), see the log." : string.Empty)
            + Environment.NewLine + target;
        result.OutputText = result.OutputPreview;
        return null;
    }

    private static int MaxItems(ConnectorManifest manifest, PipelineConnectorConfig cfg) =>
        int.TryParse(Setting(manifest, cfg, "maxItems"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 0, 200) : 20;

    private static List<(string Title, string Body)> ChatMessages(
        PipelinePostActionDef action, ConnectorManifest manifest, PipelineConnectorConfig cfg, List<PipelineRecordResult> records)
    {
        var title = Setting(manifest, cfg, "title");
        var message = Setting(manifest, cfg, "message");
        var max = MaxItems(manifest, cfg);
        if (IsPerItem(action))
        {
            return records.Take(max).Select(TemplateRecord).Select(r => (RenderSetting(title, r), RenderSetting(message, r))).ToList();
        }

        var batch = new PipelineRecord
        {
            RecordId = action.Id,
            Source = action.Id,
            Fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["_count"] = records.Count }
        };
        var item = Setting(manifest, cfg, "item");
        var lines = new List<string> { RenderSetting(message, batch) };
        lines.AddRange(records.Take(max).Select(r => OneLine(RenderSetting(item, TemplateRecord(r)))));
        if (records.Count > max) lines.Add($"… +{records.Count - max}");
        return [(RenderSetting(title, batch), string.Join("\n", lines))];
    }

    private async Task<string?> SendChatAsync(PipelinePostActionDef action, ConnectorManifest manifest, PipelineConnectorConfig cfg,
        List<PipelineRecordResult> records, PipelinePostActionRunResult result, CancellationToken cancellationToken)
    {
        var name = Setting(manifest, cfg, "webhookUrl");
        if (SecretValue(ActiveScriptEnv.Value, name) is not { } url)
            return $"The secret variable '{name}' has no value. Set it in Environment variables.";
        if (ChatWebhook.CheckUrl(manifest.Id, url) is { } bad) return bad;

        var messages = ChatMessages(action, manifest, cfg, records);
        var timeout = TimeSpan.FromSeconds(ScriptExecutionService.ResolveTimeoutSec(action.TimeoutSec));
        for (var i = 0; i < messages.Count; i++)
        {
            if (i > 0) await Task.Delay(ConnectorMessageInterval, cancellationToken);
            var error = await ChatWebhook.SendAsync(ConnectorHttp, url, ChatWebhook.BuildPayload(manifest.Id, messages[i].Title, messages[i].Body), timeout, cancellationToken);
            if (error is null) continue;
            return messages.Count == 1 ? error : $"{error} {i} of {messages.Count} message(s) were sent before this; running the step again sends them again.";
        }
        var left = IsPerItem(action) ? records.Count - messages.Count : 0;
        result.OutputPreview = $"Sent {messages.Count} message(s) to {manifest.Name}." + (left > 0 ? $" {left} record(s) were over maxItems and not sent." : string.Empty);
        return null;
    }

    private async Task<string?> RunCustomOutputAsync(PipelinePostActionDef action, ConnectorManifest manifest, PipelineConnectorConfig cfg,
        List<PipelineRecordResult> records, PipelinePostActionRunResult result, CancellationToken cancellationToken)
    {
        var (env, secrets, error) = ConnectorEnvironment(manifest, cfg, ConnectorKinds.Output, ActiveScriptEnv.Value);
        if (error is not null) return error;
        var script = ConnectorCatalog.ReadScript(manifest);
        var payload = records.Select(ToScriptRecordPayload).ToList();
        var batches = IsPerItem(action) ? payload.Select(p => new List<Dictionary<string, object?>> { p }).ToList() : [payload];
        foreach (var batch in batches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var run = await _scriptService.RunPostActionAsync(manifest.Engine, script, batch, action.TimeoutSec, cancellationToken, env, secrets);
            result.Logs.AddRange(run.Logs);
            result.ExitCode = run.ExitCode;
            if (!run.Success) return run.ErrorMessage ?? $"Connector '{manifest.Id}' failed.";
        }
        result.OutputPreview = result.Logs.Count > 0 ? string.Join(Environment.NewLine, result.Logs.Take(10)) : $"Executed on {records.Count} record(s).";
        return null;
    }

    /// <summary>
    /// The new preview when a custom connector's script is no longer the one the person saw, else null.
    /// </summary>
    private string? ChangedConnectorPreview(PipelinePostActionDef action, string? seen, List<PipelineRecordResult> records)
    {
        if (action.Connector is not { } cfg || Connectors.Find(cfg.Id) is not { IsBuiltIn: false } manifest) return null;
        if (seen is null) return ConnectorPreview(action, manifest, records);
        return seen.EndsWith(ConnectorCatalog.ReadScript(manifest), StringComparison.Ordinal)
            ? null
            : ConnectorPreview(action, manifest, records);
    }

    // ---------------------------------------------------------------- validation

    /// <summary>Secret settings must name a variable. Returns an error when one looks like the secret itself.</summary>
    public string? FindInlineConnectorSecret(PipelineDefinition pipeline)
    {
        var uses = new List<PipelineConnectorConfig?> { pipeline.Input?.Connector };
        uses.AddRange(Decision.Core.Portable.PortablePipelineWalker.AllActions(pipeline).Select(a => a.Connector));
        foreach (var cfg in uses.OfType<PipelineConnectorConfig>())
        {
            foreach (var s in Connectors.Find(cfg.Id)?.Settings.Where(s => s.IsSecret) ?? [])
            {
                var value = cfg.Text(s.Name);
                if (value.Length > 0 && !PipelineEnvHelper.IsValidName(value))
                    return $"Connector setting '{s.Name}' must be the name of a secret variable declared in env, not the value itself.";
            }
        }
        return null;
    }

    private void ValidateConnector(PipelineConnectorConfig? cfg, string kind, string where, List<PipelineEnvVarDef>? env, List<string> warnings)
    {
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.Id))
        {
            warnings.Add($"{where} has no connector id.");
            return;
        }
        var manifest = Connectors.Find(cfg.Id);
        if (manifest is null)
        {
            warnings.Add($"{where} uses the unknown connector '{cfg.Id}'.");
            return;
        }
        if (!manifest.Supports(kind)) warnings.Add($"{where}: connector '{cfg.Id}' does not support {kind}.");
        if (MissingSetting(manifest, cfg, kind) is { } missing) warnings.Add($"{where}: connector '{cfg.Id}' needs the setting '{missing}'.");
        var settings = manifest.SettingsFor(kind).ToList();
        foreach (var name in (cfg.Settings ?? []).Select(p => p.Key).Where(k => !settings.Any(s => string.Equals(s.Name, k, StringComparison.Ordinal))))
        {
            warnings.Add($"{where}: connector '{cfg.Id}' has no {kind} setting '{name}'.");
        }
        foreach (var s in settings.Where(s => s.IsSecret && cfg.Text(s.Name).Length > 0))
        {
            var name = cfg.Text(s.Name);
            if (!PipelineEnvHelper.IsValidName(name))
                warnings.Add($"{where}: setting '{s.Name}' must be the name of a secret variable in env, not the value itself.");
            else if (!(env ?? []).Any(e => e is { Secret: true } && string.Equals(e.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase)))
                warnings.Add($"{where}: setting '{s.Name}' refers to '{name}', which is not declared in env with secret: true.");
        }
        if (ConnectorProblem(manifest, cfg, kind) is { } problem) warnings.Add($"{where}: {problem}");
    }

    /// <summary>The "_" fields a connector output template can read: TemplateRecord, ToScriptRecordPayload and the inputs.</summary>
    private static readonly HashSet<string> KnownTemplateFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "_source", "_index", "_recordId", "_json", "_status", "_count",
        "_route", "_routeLabel", "_primaryProbability", "_answers", "_answer",
        "_branch", "_branchLabel", "_profileKey", "_skippedAi",
        "_chained", "_chainedRoute", "_chainedRouteLabel", "_aiRoute", "_reviewComment",
        "_prevRoute", "_prevRouteLabel", "_prevProbability", "_prevProfileKey", "_prevBranch", "_prevBranchLabel", "_prevSkippedAi",
        "_row", "_rowHash", "_entryId", "_storeId"
    };

    /// <summary>An unknown {{_name}} renders as empty text. A script, a file or a custom connector may add its own, so those are not checked.</summary>
    private void WarnUnknownTemplateFields(PipelineDefinition pipeline, PipelinePostActionDef action, List<string> warnings)
    {
        var source = (pipeline.Input?.SourceType ?? "folder").Trim();
        if (!string.Equals(source, "connector", StringComparison.OrdinalIgnoreCase) || pipeline.Preprocess?.Enabled == true) return;
        if (Connectors.Find(pipeline.Input?.Connector?.Id) is not { IsBuiltIn: true }) return;
        if (action.Connector is not { } cfg || Connectors.Find(cfg.Id) is not { IsBuiltIn: true } manifest) return;
        foreach (var s in manifest.SettingsFor(ConnectorKinds.Output))
        {
            foreach (var name in RecordTemplateRenderer.Placeholders(cfg.Text(s.Name)).Select(p => p.Split('.')[0])
                .Where(n => n.StartsWith('_') && !KnownTemplateFields.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                warnings.Add($"Post-action '{action.Id}': setting '{s.Name}' uses {{{{{name}}}}}, which does not exist and renders empty.");
            }
        }
    }

    private void ValidateConnectors(PipelineDefinition pipeline, List<string> warnings)
    {
        if (string.Equals(pipeline.Input?.SourceType?.Trim(), "connector", StringComparison.OrdinalIgnoreCase))
            ValidateConnector(pipeline.Input!.Connector, ConnectorKinds.Input, "input", pipeline.Env, warnings);
        foreach (var act in Decision.Core.Portable.PortablePipelineWalker.AllActions(pipeline)
            .Where(a => a.Enabled && string.Equals(a.ActionType, "connector", StringComparison.OrdinalIgnoreCase)))
        {
            ValidateConnector(act.Connector, ConnectorKinds.Output, $"Post-action '{act.Id}'", pipeline.Env, warnings);
            WarnUnknownTemplateFields(pipeline, act, warnings);
            if (!act.RequireConfirmation) warnings.Add($"Post-action '{act.Id}' writes or sends without asking for confirmation, also in scheduled runs.");
        }
    }
}
