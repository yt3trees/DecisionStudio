using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Decision.Core.Chat;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Core.Work;

namespace Decision.Core.Engine;

public sealed partial class PipelineExecutionService
{
    public const int MaxChainDepth = 5;

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".pdb", ".bin", ".zip", ".7z", ".gz", ".tar",
        ".ico", ".pdf", ".docx", ".xlsx", ".pptx", ".mp3", ".mp4", ".wav", ".avi"
    };

    private readonly DecisionProfileStore _profileStore;
    private readonly DecisionExecutionService _decisionService;
    private readonly PipelineStore _pipelineStore;
    private readonly PipelineRunStore _runStore;
    private readonly ScriptExecutionService _scriptService;
    private readonly ExecutionHistoryStore? _historyStore;
    private readonly IPipelineAiRunner _aiRunner;
    private readonly PipelineSecretStore _secretStore;

    private sealed record ResolvedScriptEnv(
        IReadOnlyDictionary<string, string> Env,
        IReadOnlyCollection<string> Secrets);

    private static readonly AsyncLocal<ResolvedScriptEnv?> ActiveScriptEnv = new();

    public PipelineExecutionService(
        DecisionProfileStore profileStore,
        DecisionExecutionService decisionService,
        PipelineStore pipelineStore,
        PipelineRunStore runStore,
        ScriptExecutionService scriptService,
        ExecutionHistoryStore? historyStore = null,
        IPipelineAiRunner? aiRunner = null,
        PipelineSecretStore? secretStore = null)
    {
        _aiRunner = aiRunner ?? new PipelineAiRunner();
        _profileStore = profileStore;
        _decisionService = decisionService;
        _pipelineStore = pipelineStore;
        _runStore = runStore;
        _scriptService = scriptService;
        _historyStore = historyStore;
        _secretStore = secretStore ?? new PipelineSecretStore();
        Reviews = new ReviewStore(() => DefinitionVersionStore.SiblingOfRuns(runStore.RootDirectory, "reviews"));
        Versions = DefinitionVersionStore.Attach(profileStore, pipelineStore, runStore);
    }

    public (IReadOnlyDictionary<string, string> Env, IReadOnlyCollection<string> Secrets) ResolveScriptEnvironmentForTest(
        List<PipelineEnvVarDef>? envDefs,
        string? pipelineKey)
    {
        var resolved = ResolveScriptEnvironment(envDefs, pipelineKey);
        return (resolved.Env, resolved.Secrets);
    }

    private ResolvedScriptEnv ResolveScriptEnvironment(List<PipelineEnvVarDef>? envDefs, string? pipelineKey)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var secrets = new List<string>();
        if (envDefs is not { Count: > 0 })
        {
            return new ResolvedScriptEnv(env, secrets);
        }

        Dictionary<string, string>? savedSecrets = null;
        if (!string.IsNullOrWhiteSpace(pipelineKey) && envDefs.Any(e => e is { Secret: true }))
        {
            savedSecrets = _secretStore.GetSecrets(pipelineKey);
        }

        foreach (var entry in envDefs)
        {
            if (entry is null) continue;
            var name = (entry.Name ?? string.Empty).Trim();
            if (!PipelineEnvHelper.IsValidName(name) || PipelineEnvHelper.IsReservedName(name)) continue;

            if (entry.Secret)
            {
                if (savedSecrets is not null && savedSecrets.TryGetValue(name, out var secretVal) && !string.IsNullOrEmpty(secretVal))
                {
                    env[name] = secretVal;
                    secrets.Add(secretVal);
                }
                else if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } osValue)
                {
                    // Portable bundles have no secret store: the recipient sets the declared variable in Windows.
                    env[name] = osValue;
                    secrets.Add(osValue);
                }
            }
            else
            {
                env[name] = entry.Value ?? string.Empty;
            }
        }

        return new ResolvedScriptEnv(env, secrets);
    }

    public Task<PipelinePreprocessResult> PreprocessAsync(
        PipelineDefinition pipeline,
        IReadOnlyList<PipelineInlineFile>? inlineFiles = null,
        CancellationToken cancellationToken = default,
        string mode = "mock",
        string? pipelineKey = null,
        string? draftProfileKey = null,
        DecisionProfile? draftProfile = null) =>
        PreprocessCoreAsync(pipeline, inlineFiles, cancellationToken, mode, pipelineKey, draftProfileKey, draftProfile, null);

    private async Task<PipelinePreprocessResult> PreprocessCoreAsync(
        PipelineDefinition pipeline,
        IReadOnlyList<PipelineInlineFile>? inlineFiles,
        CancellationToken cancellationToken,
        string mode,
        string? pipelineKey,
        string? draftProfileKey,
        DecisionProfile? draftProfile,
        NewOnlyPass? newOnly)
    {
        var sw = Stopwatch.StartNew();
        var logs = new List<PipelineLogEntry>();
        var input = pipeline.Input ?? new PipelineInputConfig();
        var pre = pipeline.Preprocess ?? new PipelinePreprocessConfig();
        var scriptEnv = ActiveScriptEnv.Value ?? ResolveScriptEnvironment(pipeline.Env, pipelineKey);
        var maxRecords = Math.Clamp(input.MaxRecords <= 0 ? 500 : input.MaxRecords, 1, 5000);
        var maxChars = Math.Clamp(input.MaxCharsPerRecord <= 0 ? 32000 : input.MaxCharsPerRecord, 500, 200000);
        var sourceType = (input.SourceType ?? "folder").Trim().ToLowerInvariant();
        var filteredOut = 0;
        var skipped = 0;
        // Input files a record's "source" may name, for telling items apart.
        IReadOnlySet<string> fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Remembered records must not use up maxRecords before the new ones are reached.
        var readLimit = newOnly is null ? maxRecords : Math.Max(maxRecords, NewOnlyReadLimit);
        var ocrWarning = new OcrWarningHolder();

        try
        {
            var rawRecords = new List<Dictionary<string, object?>>();

            if (sourceType == "script")
            {
                var scriptContent = ResolveScriptText(pre.Script, pre.ScriptFile);
                if (string.IsNullOrWhiteSpace(scriptContent))
                {
                    return FailPreprocess(sw, logs, "Preprocess script is empty.");
                }

                logs.Add(Log("info", "preprocess", $"Running {pre.Engine} generator script..."));
                var scriptOut = await _scriptService.RunPreprocessAsync(
                    pre.Engine,
                    scriptContent,
                    string.IsNullOrWhiteSpace(input.FolderPath) ? null : _pipelineStore.ResolveInputPath(input.FolderPath),
                    input.FilePaths,
                    null,
                    pre.TimeoutSec,
                    cancellationToken,
                    scriptEnv.Env,
                    scriptEnv.Secrets);

                AppendScriptLogs(logs, "preprocess", scriptOut.Logs);
                if (!scriptOut.Success)
                {
                    return FailPreprocess(sw, logs, scriptOut.ErrorMessage ?? "Preprocess script failed.");
                }

                rawRecords = scriptOut.Records;
            }
            else if (sourceType == "connector")
            {
                var (loaded, error) = await LoadConnectorRecordsAsync(input, pre, scriptEnv, readLimit, mode, logs, cancellationToken);
                if (loaded is null) return FailPreprocess(sw, logs, error ?? "The connector returned no records.");
                rawRecords = loaded;
            }
            else if (sourceType == "previous-run")
            {
                if (string.IsNullOrWhiteSpace(input.PreviousRunId))
                {
                    return FailPreprocess(sw, logs, "PreviousRunId is required for previous-run source.");
                }

                var prevRun = _runStore.GetRun(input.PreviousRunId)
                    ?? throw new FileNotFoundException($"Previous pipeline run not found: {input.PreviousRunId}");

                var routeFilter = string.IsNullOrWhiteSpace(input.PreviousRouteFilter)
                    ? null
                    : input.PreviousRouteFilter.Trim();

                foreach (var item in prevRun.Records)
                {
                    if (routeFilter is not null &&
                        !string.Equals(item.Execution?.Route, routeFilter, StringComparison.OrdinalIgnoreCase))
                    {
                        filteredOut++;
                        continue;
                    }

                    var dict = new Dictionary<string, object?>(item.Fields, StringComparer.OrdinalIgnoreCase)
                    {
                        ["_prevRoute"] = item.Execution?.Route ?? string.Empty,
                        ["_prevRouteLabel"] = item.Execution?.RouteLabel ?? string.Empty,
                        ["_prevProbability"] = item.Execution?.PrimaryProbability,
                        ["_prevProfileKey"] = !string.IsNullOrWhiteSpace(item.ProfileKey) ? item.ProfileKey : prevRun.ProfileKey
                    };
                    if (!string.IsNullOrWhiteSpace(item.BranchId))
                    {
                        dict["_prevBranch"] = item.BranchId;
                        dict["_prevBranchLabel"] = item.BranchLabel ?? item.BranchId;
                        dict["_prevSkippedAi"] = item.SkippedAi == true;
                    }
                    if (!dict.ContainsKey("source"))
                    {
                        dict["source"] = item.Source;
                    }

                    rawRecords.Add(dict);
                }

                logs.Add(Log("info", "input", $"Loaded {rawRecords.Count} record(s) from run {prevRun.RunId}" +
                    (routeFilter is null ? string.Empty : $" (route={routeFilter})")));

                if (pre.Enabled)
                {
                    var scriptContent = ResolveScriptText(pre.Script, pre.ScriptFile);
                    if (!string.IsNullOrWhiteSpace(scriptContent))
                    {
                        var scriptOut = await _scriptService.RunPreprocessAsync(
                            pre.Engine,
                            scriptContent,
                            null,
                            null,
                            rawRecords,
                            pre.TimeoutSec,
                            cancellationToken,
                            scriptEnv.Env,
                            scriptEnv.Secrets);
                        AppendScriptLogs(logs, "preprocess", scriptOut.Logs);
                        if (!scriptOut.Success)
                        {
                            return FailPreprocess(sw, logs, scriptOut.ErrorMessage ?? "Preprocess script failed.");
                        }

                        rawRecords = scriptOut.Records;
                    }
                }
            }
            else if (sourceType == "files")
            {
                var diskPaths = (input.FilePaths ?? [])
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(_pipelineStore.ResolveInputPath)
                    .ToList();
                fileNames = InputFileNames(null, diskPaths);

                var (inline, unreadDocuments) = await ReadInlineDocumentsAsync(inlineFiles ?? [], input, logs, ocrWarning, cancellationToken);
                skipped += unreadDocuments;

                if (pre.Enabled)
                {
                    var scriptContent = ResolveScriptText(pre.Script, pre.ScriptFile);
                    if (string.IsNullOrWhiteSpace(scriptContent))
                    {
                        return FailPreprocess(sw, logs, "Preprocess is enabled, but the script is empty.");
                    }

                    var scriptInputRecords = inlineFiles is { Count: > 0 }
                        ? inline.Select(x => new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["source"] = string.IsNullOrWhiteSpace(x.File.RelativePath) ? x.File.Name : x.File.RelativePath,
                            ["name"] = x.File.Name,
                            ["content"] = x.Document?.Text ?? x.File.Text
                        }).ToList()
                        : null;

                    var scriptOut = await _scriptService.RunPreprocessAsync(
                        pre.Engine,
                        scriptContent,
                        null,
                        diskPaths,
                        scriptInputRecords,
                        pre.TimeoutSec,
                        cancellationToken,
                        scriptEnv.Env,
                        scriptEnv.Secrets);

                    AppendScriptLogs(logs, "preprocess", scriptOut.Logs);
                    if (!scriptOut.Success)
                    {
                        return FailPreprocess(sw, logs, scriptOut.ErrorMessage ?? "Preprocess script failed.");
                    }

                    rawRecords = scriptOut.Records;
                }
                else
                {
                    foreach (var (f, document) in inline)
                    {
                        var rel = string.IsNullOrWhiteSpace(f.RelativePath) ? f.Name : f.RelativePath;
                        if (document is not null) AddDocumentRecord(rawRecords, rel, f.Name, f.SizeBytes, document);
                        else AppendTextContentRecords(rawRecords, rel, f.Name, Path.GetExtension(f.Name), f.SizeBytes, f.Text, input.ExpandStructuredFiles);
                    }

                    foreach (var filePath in diskPaths)
                    {
                        if (!File.Exists(filePath))
                        {
                            skipped++;
                            logs.Add(Log("warn", "input", $"File not found: {filePath}"));
                            continue;
                        }

                        var info = new FileInfo(filePath);
                        if (IsDocument(info.Extension, input))
                        {
                            if (await ReadInputDocumentAsync(filePath, info.Name, input, logs, cancellationToken, ocrWarning) is { } document) AddDocumentRecord(rawRecords, info.Name, info.Name, info.Length, document);
                            else skipped++;
                            continue;
                        }

                        if (BinaryExtensions.Contains(info.Extension) || await HasNulByteAsync(filePath, info.Length, cancellationToken))
                        {
                            skipped++;
                            logs.Add(Log("warn", "input", $"Skipped binary file: {info.Name}"));
                            continue;
                        }

                        var text = Chat.TextFileCodec.Decode(await File.ReadAllBytesAsync(filePath, cancellationToken)).Text;
                        AppendTextContentRecords(rawRecords, info.Name, info.Name, info.Extension, info.Length, text, input.ExpandStructuredFiles);
                    }
                }
            }
            else
            {
                // Default: folder
                if (string.IsNullOrWhiteSpace(input.FolderPath) && (inlineFiles is null || inlineFiles.Count == 0))
                {
                    return FailPreprocess(sw, logs, "Input folder path is required.");
                }

                // Files picked in the browser stand in for the folder and are read with the same settings.
                var fullFolder = inlineFiles is { Count: > 0 }
                    ? await StageInlineFilesAsync(pipeline, inlineFiles, cancellationToken)
                    : _pipelineStore.ResolveInputPath(input.FolderPath);
                if (!Directory.Exists(fullFolder))
                {
                    return FailPreprocess(sw, logs, $"Folder not found: {fullFolder}");
                }

                var matchedFiles = EnumerateFilteredFiles(fullFolder, input, cancellationToken, out filteredOut, out var icloudPlaceholders);
                logs.Add(Log("info", "input", $"Matched {matchedFiles.Count} file(s) in {fullFolder} (filtered out: {filteredOut})."));
                if (icloudPlaceholders.Count > 0)
                {
                    logs.Add(Log("warn", "input", MacMetadataFiles.FormatICloudWarning(icloudPlaceholders)));
                }
                fileNames = InputFileNames(fullFolder, matchedFiles);

                if (pre.Enabled)
                {
                    var scriptContent = ResolveScriptText(pre.Script, pre.ScriptFile);
                    if (string.IsNullOrWhiteSpace(scriptContent))
                    {
                        return FailPreprocess(sw, logs, "Preprocess is enabled, but the script is empty.");
                    }

                    logs.Add(Log("info", "preprocess", $"Running {pre.Engine} preprocess script..."));
                    var scriptOut = await _scriptService.RunPreprocessAsync(
                        pre.Engine,
                        scriptContent,
                        fullFolder,
                        matchedFiles,
                        null,
                        pre.TimeoutSec,
                        cancellationToken,
                        scriptEnv.Env,
                        scriptEnv.Secrets);

                    AppendScriptLogs(logs, "preprocess", scriptOut.Logs);
                    if (!scriptOut.Success)
                    {
                        return FailPreprocess(sw, logs, scriptOut.ErrorMessage ?? "Preprocess script failed.");
                    }

                    rawRecords = scriptOut.Records;
                }
                else
                {
                    var maxSize = input.MaxSizeBytes is > 0 ? input.MaxSizeBytes.Value : 5L * 1024 * 1024;
                    var keyword = string.IsNullOrWhiteSpace(input.ContentContains) ? null : input.ContentContains.Trim();
                    // Reading images and scanned PDFs can be slow: read a small window of files at once but keep the order.
                    var readConcurrency = ImageReadModes.Parse(input.ImageReadMode) == ImageReadMode.Ai ? 2 : 4;

                    for (var start = 0; start < matchedFiles.Count && rawRecords.Count < maxRecords; start += readConcurrency)
                    {
                        var batchCount = Math.Min(readConcurrency, matchedFiles.Count - start);
                        var batch = new string[batchCount];
                        var infos = new FileInfo[batchCount];
                        var relPaths = new string[batchCount];
                        var workbookFlags = new bool[batchCount];
                        var documentFlags = new bool[batchCount];
                        var reads = new DocumentTextResult?[batchCount];
                        for (var i = 0; i < batchCount; i++)
                        {
                            var filePath = matchedFiles[start + i];
                            batch[i] = filePath;
                            var info = new FileInfo(filePath);
                            infos[i] = info;
                            relPaths[i] = Path.GetRelativePath(fullFolder, filePath).Replace('\\', '/');
                            // A workbook is read only when the pipeline asks for workbooks by name: row by row, or as one document.
                            var named = DocumentText.IsWorkbook(info.Extension)
                                && (input.SearchPattern ?? string.Empty).Contains("*" + info.Extension, StringComparison.OrdinalIgnoreCase);
                            var workbook = named && input.ExpandStructuredFiles;
                            workbookFlags[i] = workbook;
                            documentFlags[i] = DocumentText.CanReadDocumentOrImage(info.Extension) || (named && !workbook);
                        }

                        await ForEachBoundedAsync(batchCount, readConcurrency, async (i, token) =>
                        {
                            if (!documentFlags[i] || infos[i].Length > maxSize) return;
                            token.ThrowIfCancellationRequested();
                            reads[i] = await ReadInputDocumentAsync(batch[i], relPaths[i], input, logs, token, ocrWarning);
                        }, cancellationToken);

                        for (var i = 0; i < batchCount; i++)
                        {
                            if (rawRecords.Count >= maxRecords)
                            {
                                break;
                            }

                            cancellationToken.ThrowIfCancellationRequested();
                            var filePath = batch[i];
                            var relPath = relPaths[i];
                            var info = infos[i];
                            var workbook = workbookFlags[i];
                            var isDocument = documentFlags[i];
                            if (!isDocument && !workbook && BinaryExtensions.Contains(info.Extension))
                            {
                                skipped++;
                                logs.Add(Log("warn", "input", $"Skipped binary extension: {relPath}"));
                                continue;
                            }

                            if (info.Length > maxSize)
                            {
                                skipped++;
                                logs.Add(Log("warn", "input", $"Skipped size limit: {relPath} ({info.Length:N0} bytes)"));
                                continue;
                            }

                            if (workbook)
                            {
                                try
                                {
                                    var first = rawRecords.Count;
                                    foreach (var row in TableReader.Read([filePath], null, null, readLimit, cancellationToken).Rows)
                                    {
                                        row.TryAdd("source", relPath); // As for the rows of a CSV file.
                                        rawRecords.Add(row);
                                    }

                                    newOnly?.Filter(rawRecords, first, fileNames);
                                }
                                // Each reader has its own exception types; one damaged workbook must not stop the others.
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    skipped++;
                                    logs.Add(Log("warn", "input", $"Skipped workbook: {relPath}: {ex.Message}"));
                                }

                                continue;
                            }

                            if (!isDocument && await HasNulByteAsync(filePath, info.Length, cancellationToken))
                            {
                                skipped++;
                                logs.Add(Log("warn", "input", $"Skipped binary NUL bytes: {relPath}"));
                                continue;
                            }

                            var document = isDocument ? reads[i] : null;
                            if (isDocument && document is null)
                            {
                                skipped++;
                                continue;
                            }

                            // Spreadsheets saved as CSV in Japan are Shift_JIS.
                            var rawText = document?.Text ?? Chat.TextFileCodec.Decode(await File.ReadAllBytesAsync(filePath, cancellationToken)).Text;
                            if (keyword is not null && !rawText.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                            {
                                filteredOut++;
                                continue;
                            }

                            var before = rawRecords.Count;
                            if (document is not null) AddDocumentRecord(rawRecords, relPath, info.Name, info.Length, document);
                            else AppendTextContentRecords(rawRecords, relPath, info.Name, info.Extension, info.Length, rawText, input.ExpandStructuredFiles);
                            // Filtered as it is read, so that reading stops once enough new records are in.
                            newOnly?.Filter(rawRecords, before, fileNames);
                        }
                    }
                }
            }

            if (newOnly is not null)
            {
                // Before maxRecords and before the LLM, so that neither is spent on records judged already.
                if (!newOnly.Applied) newOnly.Filter(rawRecords, 0, fileNames);
                logs.Add(Log("info", "input", newOnly.RecheckAll
                    ? "New-only: checking everything again, the remembered records too."
                    : $"New-only: skipped {newOnly.KnownCount} record(s) judged before."));
            }

            if (rawRecords.Count > maxRecords)
            {
                logs.Add(Log("warn", "preprocess", $"Trimmed {rawRecords.Count} records to maxRecords={maxRecords}."));
                rawRecords = rawRecords.Take(maxRecords).ToList();
            }

            double? llmCostUsd = null;
            var llmErrorCount = 0;
            if (pre.Llm is { Enabled: true } preLlm && newOnly is not { CountOnly: true })
            {
                var llmOut = await RunPreprocessLlmAsync(preLlm, rawRecords, mode, logs, cancellationToken);
                llmCostUsd = llmOut.CostUsd;
                llmErrorCount = llmOut.ErrorCount;
                if (!llmOut.Success)
                {
                    return FailPreprocess(sw, logs, llmOut.ErrorMessage ?? "Preprocess LLM extraction failed.");
                }
            }

            var contextKind = string.Equals(pre.ContextKind, "json", StringComparison.OrdinalIgnoreCase) ? "json" : "text";
            var template = pre.ContextTemplate;
            var pipelineRecords = new List<PipelineRecord>(rawRecords.Count);
            var judges = new Dictionary<string, DecisionProfile?>(StringComparer.OrdinalIgnoreCase);
            if (draftProfile is not null && !string.IsNullOrWhiteSpace(draftProfileKey)) judges[draftProfileKey] = draftProfile;

            for (var i = 0; i < rawRecords.Count; i++)
            {
                var fields = rawRecords[i];
                var source = ExtractSourceLabel(fields, i);
                var pRecord = new PipelineRecord
                {
                    RecordId = ExtractRecordId(fields, i),
                    Index = i + 1,
                    Source = source,
                    Fields = fields,
                    ContextKind = contextKind,
                    SplitAt = input.SplitLong ? maxChars : null
                };

                var rendered = RecordTemplateRenderer.Render(template, pRecord, contextKind);
                (rendered, pRecord.Truncated) = CutLong(rendered, maxChars, input.SplitLong);
                pRecord.ContextText = rendered;
                pRecord.ContextPreview = rendered.Length > 400 ? rendered[..400] : rendered;
                if (pipeline.HasBranches)
                {
                    var matchedBranch = RouteEvaluator.EvaluateBranch(pipeline.Branches, pRecord);
                    if (matchedBranch is not null)
                    {
                        var bIdx = pipeline.Branches!.IndexOf(matchedBranch);
                        var effId = string.IsNullOrWhiteSpace(matchedBranch.Id) ? $"branch-{bIdx + 1}" : matchedBranch.Id;
                        pRecord.BranchId = effId;
                        pRecord.BranchLabel = string.IsNullOrWhiteSpace(matchedBranch.Label) ? effId : matchedBranch.Label;
                        pRecord.BranchColor = string.IsNullOrWhiteSpace(matchedBranch.Color) ? "info" : matchedBranch.Color;
                        pRecord.BranchProfileKey = matchedBranch.SkipsAi ? null : matchedBranch.ProfileKey;
                        pRecord.BranchSkippedAi = matchedBranch.SkipsAi;

                        if (!string.IsNullOrWhiteSpace(matchedBranch.ContextTemplate) || !string.IsNullOrWhiteSpace(matchedBranch.ContextKind))
                        {
                            var bKind = !string.IsNullOrWhiteSpace(matchedBranch.ContextKind)
                                ? (string.Equals(matchedBranch.ContextKind, "json", StringComparison.OrdinalIgnoreCase) ? "json" : "text")
                                : pRecord.ContextKind;
                            var bRendered = !string.IsNullOrWhiteSpace(matchedBranch.ContextTemplate)
                                ? RecordTemplateRenderer.Render(matchedBranch.ContextTemplate, pRecord, bKind)
                                : RecordTemplateRenderer.Render(template, pRecord, bKind);
                            (bRendered, pRecord.Truncated) = CutLong(bRendered, maxChars, input.SplitLong);
                            pRecord.ContextKind = bKind;
                            pRecord.ContextText = bRendered;
                            pRecord.ContextPreview = bRendered.Length > 400 ? bRendered[..400] : bRendered;
                        }
                    }
                }

                var judgeKey = pipeline.HasBranches ? pRecord.BranchProfileKey : pipeline.ProfileKey;
                if (!string.IsNullOrWhiteSpace(judgeKey))
                {
                    if (!judges.TryGetValue(judgeKey, out var judge)) judges[judgeKey] = judge = _profileStore.GetProfile(judgeKey)?.Profile;
                    if (judge is not null && InputSchemaValidator.Resolve(judge, pRecord.ContextKind, pRecord.ContextText).Problems is { Count: > 0 } problems)
                    {
                        pRecord.InputProblems = problems;
                    }
                }

                pipelineRecords.Add(pRecord);
            }

            var columns = RecordTemplateRenderer.ExtractOrderedColumns(pipelineRecords);
            sw.Stop();
            logs.Add(Log("info", "preprocess", $"Prepared {pipelineRecords.Count} record(s) with {columns.Count} field(s) in {sw.ElapsedMilliseconds} ms."));

            return new PipelinePreprocessResult
            {
                Success = true,
                RecordCount = pipelineRecords.Count,
                Columns = columns,
                Records = pipelineRecords,
                Logs = logs,
                DurationMs = sw.ElapsedMilliseconds,
                FilteredOutCount = filteredOut,
                SkippedCount = skipped,
                LlmCostUsd = llmCostUsd,
                LlmErrorCount = llmErrorCount,
                OcrWarning = ocrWarning.Code
            };
        }
        catch (Exception ex)
        {
            return FailPreprocess(sw, logs, ex.Message);
        }
    }

    /// <summary>
    /// The preprocess of a streamed run. Until it ends there are no records to report, so the client gets a
    /// "preprocess" event every second with the elapsed time and the lines the script printed meanwhile:
    /// a long script (az over 90 days of logs, say) is visibly working instead of looking frozen.
    /// </summary>
    private async Task<PipelinePreprocessResult> PreprocessWithProgressAsync(
        PipelineDefinition pipeline,
        IReadOnlyList<PipelineInlineFile>? inlineFiles,
        CancellationToken cancellationToken,
        string mode,
        Func<string, object, Task>? onProgress,
        NewOnlyPass? newOnly)
    {
        if (onProgress is null)
        {
            return await PreprocessCoreAsync(pipeline, inlineFiles, cancellationToken, mode, null, null, null, newOnly);
        }

        var pc = pipeline.Preprocess;
        var inp = pipeline.Input;
        var inputDesc = (inp?.SourceType ?? "folder") switch
        {
            "folder" => $"folder: {inp?.FolderPath} ({inp?.SearchPattern})",
            "files" => $"files: {inp?.FilePaths.Count ?? 0}",
            "connector" => $"connector: {inp?.Connector?.Id}",
            var s => s
        };
        await onProgress("step", new
        {
            stage = "preprocess",
            state = "start",
            engine = pc?.Enabled == true ? pc.Engine : null,
            input = inputDesc,
            scriptFile = pc?.ScriptFile,
            scriptChars = pc?.Script?.Length ?? 0,
            timeoutSec = pc?.Enabled == true ? pc.TimeoutSec : 0,
            inlineFiles = inlineFiles?.Count ?? 0,
            mode
        });
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var clock = Stopwatch.StartNew();
        var timeoutSec = pipeline.Preprocess?.Enabled == true ? pipeline.Preprocess.TimeoutSec : 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        async Task SendAsync()
        {
            var batch = new List<string>();
            while (batch.Count < 200 && lines.TryDequeue(out var line))
            {
                batch.Add(line.Length > 500 ? line[..500] + "…" : line);
            }

            await onProgress("preprocess", new { elapsedMs = clock.ElapsedMilliseconds, timeoutSec, lines = batch });
        }

        var pump = Task.Run(async () =>
        {
            try
            {
                await SendAsync();
                while (!stop.IsCancellationRequested)
                {
                    await Task.Delay(1000, stop.Token);
                    await SendAsync();
                }
            }
            catch
            {
                // Stopped, or the client went away; the run itself decides what happens next.
            }
        });

        var previous = ScriptExecutionService.LiveOutput.Value;
        ScriptExecutionService.LiveOutput.Value = line =>
        {
            if (lines.Count < 5000) lines.Enqueue(line);
        };
        PipelinePreprocessResult pre;
        try
        {
            pre = await PreprocessCoreAsync(pipeline, inlineFiles, cancellationToken, mode, null, null, null, newOnly);
        }
        finally
        {
            ScriptExecutionService.LiveOutput.Value = previous;
            stop.Cancel();
            await pump;
        }

        if (!lines.IsEmpty && !cancellationToken.IsCancellationRequested)
        {
            try { await SendAsync(); } catch { /* client gone */ }
        }

        try { await onProgress("step", new { stage = "preprocess", state = pre.Success ? "done" : "failed", count = pre.Records?.Count ?? 0, columns = pre.Columns.Take(12).ToList(), columnCount = pre.Columns.Count, filteredOut = pre.FilteredOutCount, skipped = pre.SkippedCount, error = pre.Success ? null : pre.ErrorMessage, elapsedMs = clock.ElapsedMilliseconds }); } catch { /* client gone */ }
        return pre;
    }

    private int _activeRuns;
    public bool HasActiveRuns => Volatile.Read(ref _activeRuns) > 0;

    public async Task<PipelineRunResult> ExecutePipelineAsync(
        PipelineRunRequest request,
        CancellationToken cancellationToken = default,
        Func<string, object, Task>? onProgress = null)
    {
        Interlocked.Increment(ref _activeRuns);
        var prevEnv = ActiveScriptEnv.Value;
        try { return await ExecutePipelineCoreAsync(request, cancellationToken, onProgress); }
        finally
        {
            ActiveScriptEnv.Value = prevEnv;
            Interlocked.Decrement(ref _activeRuns);
        }
    }

    private async Task<PipelineRunResult> ExecutePipelineCoreAsync(
        PipelineRunRequest request, CancellationToken cancellationToken, Func<string, object, Task>? onProgress)
    {
        var sw = Stopwatch.StartNew();
        var logs = new List<PipelineLogEntry>();

        var storedPipeline = !string.IsNullOrWhiteSpace(request.PipelineKey)
            ? _pipelineStore.GetPipeline(request.PipelineKey)
            : null;

        var pipeline = request.Pipeline ?? storedPipeline?.Pipeline
            ?? throw new FileNotFoundException($"Pipeline not found: {request.PipelineKey}");

        var pipelineKey = !string.IsNullOrWhiteSpace(request.PipelineKey)
            ? request.PipelineKey
            : (storedPipeline?.PipelineKey ?? pipeline.Id);

        ActiveScriptEnv.Value = ResolveScriptEnvironment(pipeline.Env, storedPipeline?.PipelineKey ?? pipelineKey);

        // 実行時の AI エンジン指定は、定義の複製に反映する (保存済みの定義や呼び出し元のオブジェクトは変えない)
        pipeline = ApplyAiEngineOverride(pipeline, request.AiEngineOverride);

        var newOnly = OpenNewOnlyPass(pipeline, storedPipeline, request,
            string.Equals(request.Mode, "live", StringComparison.OrdinalIgnoreCase) ? "live" : "mock", logs);

        if (pipeline.HasBranches)
        {
            return await ExecuteBranchedPipelineAsync(
                pipeline,
                pipelineKey,
                request,
                sw,
                logs,
                cancellationToken,
                onProgress,
                newOnly);
        }

        StoredProfileDocument? storedProfile = null;
        if (!string.IsNullOrWhiteSpace(pipeline.ProfileKey))
        {
            storedProfile = _profileStore.GetProfile(pipeline.ProfileKey);
        }

        var profile = request.Profile ?? storedProfile?.Profile
            ?? throw new FileNotFoundException($"Decision profile not found: {pipeline.ProfileKey}");

        var profileKey = !string.IsNullOrWhiteSpace(pipeline.ProfileKey)
            ? (storedProfile?.ProfileKey ?? pipeline.ProfileKey)
            : profile.Id;

        var mode = string.Equals(request.Mode, "live", StringComparison.OrdinalIgnoreCase) ? "live" : "mock";
        var effectiveThreshold = Math.Clamp(request.ThresholdOverride ?? profile.Threshold, 0.0, 1.0);
        var runId = $"{DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..6]}";

        List<PipelineRecord> inputRecords;
        List<string> columns;
        var filteredOutCount = 0;
        var skippedCount = 0;
        string? ocrWarning = null;

        if (request.PreloadedRecords is { Count: > 0 })
        {
            inputRecords = request.PreloadedRecords;
            columns = RecordTemplateRenderer.ExtractOrderedColumns(inputRecords);
            logs.Add(Log("info", "input", $"Using {inputRecords.Count} preloaded record(s) from preview."));
        }
        else
        {
            var preResult = await PreprocessWithProgressAsync(pipeline, request.InlineFiles, cancellationToken, mode, onProgress, newOnly);
            logs.AddRange(preResult.Logs);
            filteredOutCount = preResult.FilteredOutCount;
            skippedCount = preResult.SkippedCount;
            ocrWarning = preResult.OcrWarning;

            if (!preResult.Success)
            {
                sw.Stop();
                return new PipelineRunResult
                {
                    RunId = runId,
                    Timestamp = DateTimeOffset.Now,
                    PipelineKey = pipelineKey,
                    PipelineName = pipeline.Name,
                    ProfileKey = profileKey,
                    ProfileId = profile.Id,
                    ProfileName = profile.Name,
                    Mode = mode,
                    DryRun = request.DryRun,
                    Threshold = effectiveThreshold,
                    DurationMs = sw.ElapsedMilliseconds,
                    FilteredOutCount = filteredOutCount,
                    SkippedCount = skippedCount,
                    OcrWarning = ocrWarning,
                    Logs = logs,
                    ErrorMessage = preResult.ErrorMessage
                };
            }

            inputRecords = preResult.Records;
            columns = preResult.Columns;
        }

        if (request.SelectedRecordIds is { Count: > 0 })
        {
            var selectedSet = new HashSet<string>(request.SelectedRecordIds, StringComparer.OrdinalIgnoreCase);
            inputRecords = inputRecords.Where(r => selectedSet.Contains(r.RecordId)).ToList();
        }

        var result = new PipelineRunResult
        {
            RunId = runId,
            Timestamp = DateTimeOffset.Now,
            PipelineKey = pipelineKey,
            PipelineName = string.IsNullOrWhiteSpace(pipeline.Name) ? pipeline.Id : pipeline.Name,
            ProfileKey = profileKey,
            ProfileId = profile.Id,
            ProfileName = string.IsNullOrWhiteSpace(profile.Name) ? profile.Id : profile.Name,
            Mode = mode,
            DryRun = request.DryRun,
            OneOff = IsOneOff(request, pipeline),
            Threshold = effectiveThreshold,
            Columns = columns,
            QuestionColumns = profile.Questions.Select(q => new PipelineQuestionColumn
            {
                Name = q.Name,
                Kind = q.Kind,
                Instructions = q.Instructions,
                Label = q.Label
            }).ToList(),
            TotalRecords = inputRecords.Count,
            FilteredOutCount = filteredOutCount,
            SkippedCount = skippedCount,
            OcrWarning = ocrWarning,
            Logs = logs
        };

        if (request.DryRun)
        {
            foreach (var rec in inputRecords)
            {
                result.ProcessedCount++;
                result.Records.Add(new PipelineRecordResult
                {
                    RecordId = rec.RecordId,
                    Index = rec.Index,
                    Source = rec.Source,
                    Fields = rec.Fields,
                    ContextKind = rec.ContextKind,
                    ContextText = rec.ContextText,
                    ContextPreview = rec.ContextPreview,
                    Truncated = rec.Truncated,
                    SplitAt = rec.SplitAt,
                    InputProblems = rec.InputProblems,
                    Status = "ready"
                });
            }

            sw.Stop();
            result.DurationMs = sw.ElapsedMilliseconds;
            return result;
        }

        logs.Add(Log("info", "decision", $"Evaluating {inputRecords.Count} record(s) with profile '{profileKey}' ({mode})..."));

        if (onProgress is not null)
        {
            await onProgress("start", new
            {
                runId,
                mode,
                totalRecords = inputRecords.Count,
                threshold = effectiveThreshold,
                columns = result.Columns,
                questionColumns = result.QuestionColumns,
                records = inputRecords.Select(r => new { recordId = r.RecordId, index = r.Index, source = r.Source })
            });
        }

        var concurrency = PipelineConcurrency.Resolve(pipeline.Concurrency);
        result.Concurrency = concurrency;
        var slots = new PipelineRecordResult?[inputRecords.Count];
        var stateLock = new object();
        // The progress callback writes to one response stream, so events go out one at a time.
        var progressGate = new SemaphoreSlim(1, 1);

        async Task ReportAsync(string kind, object payload, CancellationToken token)
        {
            if (onProgress is null)
            {
                return;
            }

            await progressGate.WaitAsync(token);
            try
            {
                await onProgress(kind, payload);
            }
            finally
            {
                progressGate.Release();
            }
        }

        await ForEachBoundedAsync(inputRecords.Count, concurrency, async (i, token) =>
        {
            var rec = inputRecords[i];
            await ReportAsync("working", new { recordId = rec.RecordId, index = rec.Index }, token);

            PipelineRecordResult recordResult;
            try
            {
                var exec = await _decisionService.ExecuteLoadedProfileAsync(
                    profileKey,
                    profile,
                    new DecisionExecutionRequest
                    {
                        ContextKind = rec.ContextKind,
                        ContextText = rec.ContextText,
                        Mode = mode,
                        SplitAt = rec.SplitAt,
                        ThresholdOverride = request.ThresholdOverride
                    },
                    token);

                TryRecordHistory(exec, rec.ContextKind, rec.ContextText, rec.Source, profile.Name);

                var failed = !string.IsNullOrEmpty(exec.ErrorKind);
                recordResult = new PipelineRecordResult
                {
                    RecordId = rec.RecordId,
                    Index = rec.Index,
                    Source = rec.Source,
                    Fields = rec.Fields,
                    ContextKind = rec.ContextKind,
                    ContextText = rec.ContextText,
                    ContextPreview = rec.ContextPreview,
                    Truncated = rec.Truncated,
                    SplitAt = rec.SplitAt,
                    Status = failed ? "error" : "ok",
                    Note = failed ? $"{exec.ErrorKind}: {exec.ErrorMessage}" : null,
                    Execution = exec
                };

                lock (stateLock)
                {
                    if (failed)
                    {
                        result.ErrorCount++;
                    }
                    else
                    {
                        result.ProcessedCount++;
                        result.RouteCounts[exec.Route] = result.RouteCounts.GetValueOrDefault(exec.Route) + 1;
                    }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                recordResult = new PipelineRecordResult
                {
                    RecordId = rec.RecordId,
                    Index = rec.Index,
                    Source = rec.Source,
                    Fields = rec.Fields,
                    ContextKind = rec.ContextKind,
                    ContextText = rec.ContextText,
                    ContextPreview = rec.ContextPreview,
                    Truncated = rec.Truncated,
                    SplitAt = rec.SplitAt,
                    Status = "error",
                    Note = ex.Message
                };
                lock (stateLock)
                {
                    result.ErrorCount++;
                }
            }

            slots[i] = recordResult;
            await ReportAsync("record", recordResult, token);
        }, cancellationToken);

        // Keep the input order in the saved run, whatever order the records finished in.
        result.Records.AddRange(slots.Where(r => r is not null)!);
        if (concurrency > 1)
        {
            logs.Add(Log("info", "decision", $"Judged up to {concurrency} record(s) at a time."));
        }

        // Nothing new or a trial run: no post-action runs.
        var nothingNew = newOnly is not null && inputRecords.Count == 0;
        if (request.AutoRunPostActions && !request.Trial && !nothingNew && pipeline.PostActions is { Count: > 0 })
        {
            if (onProgress is not null) await onProgress("step", new { stage = "post", state = "start", count = pipeline.PostActions.Count });
            var approvedSet = new HashSet<string>(request.ApprovedActionIds ?? [], StringComparer.OrdinalIgnoreCase);
            var visitedProfiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { profileKey };

            await RunPostActionTreeAsync(
                pipeline.PostActions,
                result.Records,
                parentActionId: null,
                mode,
                request.ThresholdOverride,
                request.AllowAutoScripts,
                approvedSet,
                visitedProfiles,
                chainDepth: 1,
                logs,
                result.PostActionResults,
                cancellationToken,
                concurrency);
        }

        sw.Stop();
        result.DurationMs = sw.ElapsedMilliseconds;
        logs.Add(Log("info", "decision", $"Pipeline completed in {result.DurationMs} ms (processed={result.ProcessedCount}, errors={result.ErrorCount})."));

        AppendRecordFieldColumns(result.Columns, result.Records);
        var judgedBy = new Dictionary<string, DecisionProfile> { [profileKey] = profile };
        if (newOnly is not null) ReportNewOnly(newOnly, result, judgedBy);
        if (nothingNew && request.Scheduled)
        {
            Remember(newOnly!, result);
            return result;
        }

        FinishRun(result, pipeline, request, judgedBy);
        try
        {
            _runStore.SaveRun(result);
        }
        catch
        {
            // Run persistence is best-effort.
        }

        if (newOnly is not null) Remember(newOnly, result);
        return result;
    }

    private async Task<PipelineRunResult> ExecuteBranchedPipelineAsync(
        PipelineDefinition pipeline,
        string pipelineKey,
        PipelineRunRequest request,
        Stopwatch sw,
        List<PipelineLogEntry> logs,
        CancellationToken cancellationToken,
        Func<string, object, Task>? onProgress,
        NewOnlyPass? newOnly)
    {
        var allBranches = pipeline.Branches ?? [];
        var enabledBranches = allBranches.Where(b => b.Enabled).ToList();
        var branchRuntimeIds = new Dictionary<PipelineBranchDef, string>(ReferenceEqualityComparer.Instance);
        var branchProfiles = new Dictionary<PipelineBranchDef, (string ProfileKey, DecisionProfile Profile)>(ReferenceEqualityComparer.Instance);

        for (var bi = 0; bi < allBranches.Count; bi++)
        {
            var branch = allBranches[bi];
            branchRuntimeIds[branch] = string.IsNullOrWhiteSpace(branch.Id) ? $"branch-{bi + 1}" : branch.Id;
        }

        foreach (var branch in enabledBranches)
        {
            if (branch.SkipsAi)
            {
                continue;
            }

            var targetKey = branch.ProfileKey!.Trim();
            var doc = _profileStore.GetProfile(targetKey)
                ?? throw new FileNotFoundException($"Decision profile not found for branch '{branchRuntimeIds[branch]}': {targetKey}");
            branchProfiles[branch] = (doc.ProfileKey, doc.Profile);
        }

        var mode = string.Equals(request.Mode, "live", StringComparison.OrdinalIgnoreCase) ? "live" : "mock";
        var runId = $"{DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..6]}";
        var rawMaxChars = pipeline.Input?.MaxCharsPerRecord ?? 0;
        var maxChars = Math.Clamp(rawMaxChars <= 0 ? 32000 : rawMaxChars, 500, 200000);

        List<PipelineRecord> inputRecords;
        List<string> columns;
        var filteredOutCount = 0;
        var skippedCount = 0;
        string? ocrWarning = null;

        if (request.PreloadedRecords is { Count: > 0 })
        {
            inputRecords = request.PreloadedRecords;
            columns = RecordTemplateRenderer.ExtractOrderedColumns(inputRecords);
            logs.Add(Log("info", "input", $"Using {inputRecords.Count} preloaded record(s) from preview."));
        }
        else
        {
            var preResult = await PreprocessWithProgressAsync(pipeline, request.InlineFiles, cancellationToken, mode, onProgress, newOnly);
            logs.AddRange(preResult.Logs);
            filteredOutCount = preResult.FilteredOutCount;
            skippedCount = preResult.SkippedCount;
            ocrWarning = preResult.OcrWarning;

            if (!preResult.Success)
            {
                sw.Stop();
                return new PipelineRunResult
                {
                    RunId = runId,
                    Timestamp = DateTimeOffset.Now,
                    PipelineKey = pipelineKey,
                    PipelineName = string.IsNullOrWhiteSpace(pipeline.Name) ? pipeline.Id : pipeline.Name,
                    HasBranches = true,
                    ProfileName = $"{enabledBranches.Count} branches",
                    Mode = mode,
                    DryRun = request.DryRun,
                    DurationMs = sw.ElapsedMilliseconds,
                    FilteredOutCount = filteredOutCount,
                    SkippedCount = skippedCount,
                    OcrWarning = ocrWarning,
                    Logs = logs,
                    ErrorMessage = preResult.ErrorMessage
                };
            }

            inputRecords = preResult.Records;
            columns = preResult.Columns;
        }

        if (request.SelectedRecordIds is { Count: > 0 })
        {
            var selectedSet = new HashSet<string>(request.SelectedRecordIds, StringComparer.OrdinalIgnoreCase);
            inputRecords = inputRecords.Where(r => selectedSet.Contains(r.RecordId)).ToList();
        }

        var branchSummaries = new List<PipelineBranchRunSummary>(enabledBranches.Count);
        var summaryByBranch = new Dictionary<PipelineBranchDef, PipelineBranchRunSummary>(ReferenceEqualityComparer.Instance);
        var mergedQuestions = new List<PipelineQuestionColumn>();
        var seenQuestions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var branch in enabledBranches)
        {
            var effId = branchRuntimeIds[branch];
            var hasProfile = branchProfiles.TryGetValue(branch, out var resolved);
            var qCols = hasProfile
                ? resolved.Profile.Questions.Select(q => new PipelineQuestionColumn
                {
                    Name = q.Name,
                    Kind = q.Kind,
                    Instructions = q.Instructions,
                    Label = q.Label
                }).ToList()
                : [];

            foreach (var q in qCols)
            {
                if (seenQuestions.Add(q.Name))
                {
                    mergedQuestions.Add(q);
                }
            }

            var summary = new PipelineBranchRunSummary
            {
                BranchId = effId,
                Label = string.IsNullOrWhiteSpace(branch.Label) ? effId : branch.Label,
                Color = string.IsNullOrWhiteSpace(branch.Color) ? "info" : branch.Color,
                ProfileKey = hasProfile ? resolved.ProfileKey : null,
                ProfileName = hasProfile
                    ? (string.IsNullOrWhiteSpace(resolved.Profile.Name) ? resolved.Profile.Id : resolved.Profile.Name)
                    : null,
                SkippedAi = branch.SkipsAi,
                Threshold = hasProfile ? Math.Clamp(request.ThresholdOverride ?? resolved.Profile.Threshold, 0.0, 1.0) : null,
                QuestionColumns = qCols
            };
            branchSummaries.Add(summary);
            summaryByBranch[branch] = summary;
        }

        var firstThreshold = branchSummaries.FirstOrDefault(s => s.Threshold.HasValue)?.Threshold ?? 0.75;
        var result = new PipelineRunResult
        {
            RunId = runId,
            Timestamp = DateTimeOffset.Now,
            PipelineKey = pipelineKey,
            PipelineName = string.IsNullOrWhiteSpace(pipeline.Name) ? pipeline.Id : pipeline.Name,
            ProfileKey = string.Empty,
            ProfileId = string.Empty,
            ProfileName = $"{enabledBranches.Count} branches",
            HasBranches = true,
            BranchSummaries = branchSummaries,
            Mode = mode,
            DryRun = request.DryRun,
            OneOff = IsOneOff(request, pipeline),
            Threshold = firstThreshold,
            Columns = columns,
            QuestionColumns = mergedQuestions,
            TotalRecords = inputRecords.Count,
            FilteredOutCount = filteredOutCount,
            SkippedCount = skippedCount,
            OcrWarning = ocrWarning,
            Logs = logs
        };

        // Deterministically evaluate branch assignments for all records (zero AI calls).
        var assignments = new PipelineBranchDef?[inputRecords.Count];
        for (var i = 0; i < inputRecords.Count; i++)
        {
            assignments[i] = RouteEvaluator.EvaluateBranch(allBranches, inputRecords[i]);
        }

        (string ContextKind, string ContextText, string ContextPreview, bool Truncated) ResolveBranchContext(PipelineRecord rec, PipelineBranchDef? branch)
        {
            if (branch is null || (string.IsNullOrWhiteSpace(branch.ContextTemplate) && string.IsNullOrWhiteSpace(branch.ContextKind)))
            {
                return (rec.ContextKind, rec.ContextText, rec.ContextPreview, rec.Truncated);
            }

            var kind = !string.IsNullOrWhiteSpace(branch.ContextKind)
                ? (string.Equals(branch.ContextKind, "json", StringComparison.OrdinalIgnoreCase) ? "json" : "text")
                : rec.ContextKind;
            var rendered = !string.IsNullOrWhiteSpace(branch.ContextTemplate)
                ? RecordTemplateRenderer.Render(branch.ContextTemplate, rec, kind)
                : RecordTemplateRenderer.Render(pipeline.Preprocess?.ContextTemplate, rec, kind);
            (rendered, var truncated) = CutLong(rendered, maxChars, pipeline.Input?.SplitLong == true);
            var preview = rendered.Length > 400 ? rendered[..400] : rendered;
            return (kind, rendered, preview, truncated);
        }

        if (request.DryRun)
        {
            for (var i = 0; i < inputRecords.Count; i++)
            {
                var rec = inputRecords[i];
                var branch = assignments[i];
                var ctx = ResolveBranchContext(rec, branch);

                if (branch is null)
                {
                    result.UnmatchedCount++;
                    result.SkippedCount++;
                    result.Records.Add(new PipelineRecordResult
                    {
                        RecordId = rec.RecordId,
                        Index = rec.Index,
                        Source = rec.Source,
                        Fields = rec.Fields,
                        ContextKind = ctx.ContextKind,
                        ContextText = ctx.ContextText,
                        ContextPreview = ctx.ContextPreview,
                        Truncated = ctx.Truncated,
                        SplitAt = rec.SplitAt,
                        Status = "unmatched",
                        Note = "No branch condition matched."
                    });
                }
                else
                {
                    var effId = branchRuntimeIds[branch];
                    var label = string.IsNullOrWhiteSpace(branch.Label) ? effId : branch.Label;
                    var color = string.IsNullOrWhiteSpace(branch.Color) ? "info" : branch.Color;
                    var resolvedKey = branchProfiles.TryGetValue(branch, out var bp) ? bp.ProfileKey : null;
                    if (summaryByBranch.TryGetValue(branch, out var summary))
                    {
                        summary.RecordCount++;
                    }
                    result.ProcessedCount++;
                    result.Records.Add(new PipelineRecordResult
                    {
                        RecordId = rec.RecordId,
                        Index = rec.Index,
                        Source = rec.Source,
                        Fields = rec.Fields,
                        ContextKind = ctx.ContextKind,
                        ContextText = ctx.ContextText,
                        ContextPreview = ctx.ContextPreview,
                        Truncated = ctx.Truncated,
                        SplitAt = rec.SplitAt,
                        Status = "ready",
                        BranchId = effId,
                        BranchLabel = label,
                        BranchColor = color,
                        ProfileKey = resolvedKey,
                        InputProblems = rec.InputProblems,
                        SkippedAi = branch.SkipsAi ? true : null
                    });
                }
            }

            sw.Stop();
            result.DurationMs = sw.ElapsedMilliseconds;
            return result;
        }

        logs.Add(Log("info", "decision", $"Routing {inputRecords.Count} record(s) deterministically across {enabledBranches.Count} branch(es) ({mode})..."));

        if (onProgress is not null)
        {
            await onProgress("start", new
            {
                runId,
                mode,
                hasBranches = true,
                branchSummaries = result.BranchSummaries,
                totalRecords = inputRecords.Count,
                threshold = firstThreshold,
                columns = result.Columns,
                questionColumns = result.QuestionColumns,
                records = inputRecords.Select((r, idx) => new
                {
                    recordId = r.RecordId,
                    index = r.Index,
                    source = r.Source,
                    branchId = assignments[idx]?.Id,
                    branchLabel = assignments[idx] is { } b ? (string.IsNullOrWhiteSpace(b.Label) ? b.Id : b.Label) : null
                })
            });
        }

        var concurrency = PipelineConcurrency.Resolve(pipeline.Concurrency);
        result.Concurrency = concurrency;
        var slots = new PipelineRecordResult?[inputRecords.Count];
        var stateLock = new object();
        var progressGate = new SemaphoreSlim(1, 1);

        async Task ReportAsync(string kind, object payload, CancellationToken token)
        {
            if (onProgress is null)
            {
                return;
            }

            await progressGate.WaitAsync(token);
            try
            {
                await onProgress(kind, payload);
            }
            finally
            {
                progressGate.Release();
            }
        }

        await ForEachBoundedAsync(inputRecords.Count, concurrency, async (i, token) =>
        {
            var rec = inputRecords[i];
            var branch = assignments[i];
            await ReportAsync("working", new { recordId = rec.RecordId, index = rec.Index, branchId = branch?.Id }, token);

            PipelineRecordResult recordResult;
            if (branch is null)
            {
                recordResult = new PipelineRecordResult
                {
                    RecordId = rec.RecordId,
                    Index = rec.Index,
                    Source = rec.Source,
                    Fields = rec.Fields,
                    ContextKind = rec.ContextKind,
                    ContextText = rec.ContextText,
                    ContextPreview = rec.ContextPreview,
                    Truncated = rec.Truncated,
                    SplitAt = rec.SplitAt,
                    Status = "unmatched",
                    Note = "No branch condition matched."
                };

                lock (stateLock)
                {
                    result.UnmatchedCount++;
                    result.SkippedCount++;
                }
            }
            else if (branch.SkipsAi)
            {
                var effId = branchRuntimeIds[branch];
                var label = string.IsNullOrWhiteSpace(branch.Label) ? effId : branch.Label;
                var color = string.IsNullOrWhiteSpace(branch.Color) ? "info" : branch.Color;
                var ctx = ResolveBranchContext(rec, branch);

                recordResult = new PipelineRecordResult
                {
                    RecordId = rec.RecordId,
                    Index = rec.Index,
                    Source = rec.Source,
                    Fields = rec.Fields,
                    ContextKind = ctx.ContextKind,
                    ContextText = ctx.ContextText,
                    ContextPreview = ctx.ContextPreview,
                    Truncated = ctx.Truncated,
                    SplitAt = rec.SplitAt,
                    Status = "ok",
                    BranchId = effId,
                    BranchLabel = label,
                    BranchColor = color,
                    SkippedAi = true
                };

                lock (stateLock)
                {
                    result.ProcessedCount++;
                    if (summaryByBranch.TryGetValue(branch, out var summary))
                    {
                        summary.RecordCount++;
                        summary.ProcessedCount++;
                    }
                }
            }
            else
            {
                var effId = branchRuntimeIds[branch];
                var label = string.IsNullOrWhiteSpace(branch.Label) ? effId : branch.Label;
                var color = string.IsNullOrWhiteSpace(branch.Color) ? "info" : branch.Color;
                var (resolvedKey, resolvedProfile) = branchProfiles[branch];
                var ctx = ResolveBranchContext(rec, branch);

                try
                {
                    var exec = await _decisionService.ExecuteLoadedProfileAsync(
                        resolvedKey,
                        resolvedProfile,
                        new DecisionExecutionRequest
                        {
                            ContextKind = ctx.ContextKind,
                            ContextText = ctx.ContextText,
                            Mode = mode,
                            SplitAt = rec.SplitAt,
                            ThresholdOverride = request.ThresholdOverride
                        },
                        token);

                    TryRecordHistory(exec, ctx.ContextKind, ctx.ContextText, rec.Source, resolvedProfile.Name);

                    var failed = !string.IsNullOrEmpty(exec.ErrorKind);
                    recordResult = new PipelineRecordResult
                    {
                        RecordId = rec.RecordId,
                        Index = rec.Index,
                        Source = rec.Source,
                        Fields = rec.Fields,
                        ContextKind = ctx.ContextKind,
                        ContextText = ctx.ContextText,
                        ContextPreview = ctx.ContextPreview,
                        Truncated = ctx.Truncated,
                        SplitAt = rec.SplitAt,
                        Status = failed ? "error" : "ok",
                        Note = failed ? $"{exec.ErrorKind}: {exec.ErrorMessage}" : null,
                        BranchId = effId,
                        BranchLabel = label,
                        BranchColor = color,
                        ProfileKey = resolvedKey,
                        Execution = exec
                    };

                    lock (stateLock)
                    {
                        if (summaryByBranch.TryGetValue(branch, out var summary))
                        {
                            summary.RecordCount++;
                            if (failed)
                            {
                                summary.ErrorCount++;
                            }
                            else
                            {
                                summary.ProcessedCount++;
                                summary.RouteCounts[exec.Route] = summary.RouteCounts.GetValueOrDefault(exec.Route) + 1;
                            }
                        }

                        if (failed)
                        {
                            result.ErrorCount++;
                        }
                        else
                        {
                            result.ProcessedCount++;
                            result.RouteCounts[exec.Route] = result.RouteCounts.GetValueOrDefault(exec.Route) + 1;
                        }
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    recordResult = new PipelineRecordResult
                    {
                        RecordId = rec.RecordId,
                        Index = rec.Index,
                        Source = rec.Source,
                        Fields = rec.Fields,
                        ContextKind = ctx.ContextKind,
                        ContextText = ctx.ContextText,
                        ContextPreview = ctx.ContextPreview,
                        Truncated = ctx.Truncated,
                        SplitAt = rec.SplitAt,
                        Status = "error",
                        Note = ex.Message,
                        BranchId = effId,
                        BranchLabel = label,
                        BranchColor = color,
                        ProfileKey = resolvedKey
                    };

                    lock (stateLock)
                    {
                        result.ErrorCount++;
                        if (summaryByBranch.TryGetValue(branch, out var summary))
                        {
                            summary.RecordCount++;
                            summary.ErrorCount++;
                        }
                    }
                }
            }

            slots[i] = recordResult;
            await ReportAsync("record", recordResult, token);
        }, cancellationToken);

        result.Records.AddRange(slots.Where(r => r is not null)!);

        var nothingNew = newOnly is not null && inputRecords.Count == 0;
        if (request.AutoRunPostActions && !request.Trial && !nothingNew)
        {
            if (onProgress is not null) await onProgress("step", new { stage = "post", state = "start", count = enabledBranches.Sum(b => b.PostActions?.Count ?? 0) + (pipeline.PostActions?.Count ?? 0) });
            var approvedSet = new HashSet<string>(request.ApprovedActionIds ?? [], StringComparer.OrdinalIgnoreCase);

            foreach (var branch in enabledBranches)
            {
                if (branch.PostActions is not { Count: > 0 })
                {
                    continue;
                }

                var branchRecords = new List<PipelineRecordResult>();
                for (var i = 0; i < inputRecords.Count; i++)
                {
                    if (ReferenceEquals(assignments[i], branch) && slots[i] is { } slotRec)
                    {
                        branchRecords.Add(slotRec);
                    }
                }

                var visitedProfiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (branchProfiles.TryGetValue(branch, out var bp))
                {
                    visitedProfiles.Add(bp.ProfileKey);
                }

                await RunPostActionTreeAsync(
                    branch.PostActions,
                    branchRecords,
                    parentActionId: null,
                    mode,
                    request.ThresholdOverride,
                    request.AllowAutoScripts,
                    approvedSet,
                    visitedProfiles,
                    chainDepth: 1,
                    logs,
                    result.PostActionResults,
                    cancellationToken,
                    concurrency,
                    branchId: branchRuntimeIds[branch],
                    isAiSkipBranch: branch.SkipsAi);
            }

            var globalCompleteActions = (pipeline.PostActions ?? [])
                .Where(a => string.Equals(a.Trigger, "complete", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (globalCompleteActions.Count > 0)
            {
                await RunPostActionTreeAsync(
                    globalCompleteActions,
                    result.Records,
                    parentActionId: null,
                    mode,
                    request.ThresholdOverride,
                    request.AllowAutoScripts,
                    approvedSet,
                    visitedProfiles: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    chainDepth: 1,
                    logs,
                    result.PostActionResults,
                    cancellationToken,
                    concurrency,
                    branchId: null,
                    isAiSkipBranch: false);
            }
        }

        sw.Stop();
        result.DurationMs = sw.ElapsedMilliseconds;
        logs.Add(Log("info", "decision", $"Branched pipeline completed in {result.DurationMs} ms (processed={result.ProcessedCount}, unmatched={result.UnmatchedCount}, errors={result.ErrorCount})."));

        AppendRecordFieldColumns(result.Columns, result.Records);
        var judgedBy = branchProfiles.Values.DistinctBy(p => p.ProfileKey, StringComparer.OrdinalIgnoreCase).ToDictionary(p => p.ProfileKey, p => p.Profile);
        if (newOnly is not null) ReportNewOnly(newOnly, result, judgedBy);
        if (nothingNew && request.Scheduled)
        {
            Remember(newOnly!, result);
            return result;
        }

        FinishRun(result, pipeline, request,
            judgedBy,
            allBranches.Select(b => branchRuntimeIds[b]).ToList());
        try
        {
            _runStore.SaveRun(result);
        }
        catch
        {
            // Run persistence is best-effort.
        }

        if (newOnly is not null) Remember(newOnly, result);
        return result;
    }

    public async Task<(PipelinePostActionRunResult ActionResult, List<PipelineRecordResult> UpdatedRecords, List<PipelinePostActionRunResult> ChildActionResults)> ExecutePostActionAsync(
        PipelinePostActionExecuteRequest request,
        CancellationToken cancellationToken = default)
    {
        var prevEnv = ActiveScriptEnv.Value;
        var storedPipeline = !string.IsNullOrWhiteSpace(request.PipelineKey)
            ? _pipelineStore.GetPipeline(request.PipelineKey)
            : null;
        var envDefs = request.Env ?? storedPipeline?.Pipeline.Env;
        ActiveScriptEnv.Value = ResolveScriptEnvironment(envDefs, storedPipeline?.PipelineKey ?? request.PipelineKey);
        try
        {
            return await ExecutePostActionCoreAsync(request, cancellationToken);
        }
        finally
        {
            ActiveScriptEnv.Value = prevEnv;
        }
    }

    private async Task<(PipelinePostActionRunResult ActionResult, List<PipelineRecordResult> UpdatedRecords, List<PipelinePostActionRunResult> ChildActionResults)> ExecutePostActionCoreAsync(
        PipelinePostActionExecuteRequest request,
        CancellationToken cancellationToken = default)
    {
        var logs = new List<PipelineLogEntry>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ApplyStoredReviews(request);
        var scopedRecords = !string.IsNullOrWhiteSpace(request.BranchId)
            ? request.Records.Where(r => string.Equals(r.BranchId, request.BranchId, StringComparison.OrdinalIgnoreCase)).ToList()
            : request.Records;
        var isAiSkipBranch = !string.IsNullOrWhiteSpace(request.BranchId)
            && scopedRecords.Any(r => r.SkippedAi == true)
            && scopedRecords.All(r => r.Execution is null);
        var matching = SelectMatchingRecords(request.Action, scopedRecords, request.ParentActionId, isAiSkipBranch);
        if (matching.Count == 0 && scopedRecords.Count > 0 && string.Equals(request.Action.Trigger, "complete", StringComparison.OrdinalIgnoreCase))
        {
            matching = scopedRecords
                .Where(r => string.Equals(r.Status, "ok", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        // Fallback for pre-filtered chained target records when caller did not pass parentActionId:
        if (matching.Count == 0 && scopedRecords.Count > 0 && string.IsNullOrWhiteSpace(request.ParentActionId) && !string.IsNullOrWhiteSpace(request.Action.RouteId))
        {
            matching = scopedRecords
                .Where(r =>
                {
                    var last = r.ChainedResults.LastOrDefault();
                    return last?.Execution is { } lastChained
                        && string.IsNullOrEmpty(lastChained.ErrorKind)
                        && string.Equals(RouteAt(r, last.ActionId, lastChained.Route), request.Action.RouteId, StringComparison.OrdinalIgnoreCase);
                })
                .ToList();
        }

        // For manual/ad-hoc execution on explicitly passed records, if route filter had 0 matches because caller passed pre-selected rows:
        if (matching.Count == 0
            && scopedRecords.Count > 0
            && string.IsNullOrWhiteSpace(request.Action.RouteId)
            && !string.Equals(request.Action.Trigger, "complete", StringComparison.OrdinalIgnoreCase))
        {
            matching = scopedRecords
                .Where(r => string.Equals(r.Status, "ok", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var mode = string.Equals(request.Mode, "live", StringComparison.OrdinalIgnoreCase) ? "live" : "mock";
        var concurrency = PipelineConcurrency.Resolve(request.Concurrency);
        if (matching.Count == 0)
        {
            if (request.ApprovesPending && scopedRecords.Any(r => r.Review is not null))
            {
                throw new ReviewConflictException("Every record was moved to another route in the review inbox.");
            }

            return (new PipelinePostActionRunResult
            {
                ActionId = request.Action.Id,
                ActionType = request.Action.ActionType,
                ExecutionMode = request.Action.ExecutionMode,
                RouteId = request.Action.RouteId,
                TargetRecordCount = 0,
                Status = "skipped",
                OutputPreview = "No matching records.",
                Logs = ["Skipped: no matching records."]
            }, [], []);
        }
        var approvalId = ClaimApprovalFromRun(request);
        var beforeSnapshots = approvalId is not null
            ? matching.ToDictionary(r => (r.RecordId, r.Index), SnapshotRecord)
            : null;
        PipelinePostActionRunResult actionResult;
        try
        {
            actionResult = await RunSinglePostActionInternalAsync(
                request.Action,
                matching,
                mode,
                request.ThresholdOverride,
                allowUnconfirmedScript: true,
                visited,
                chainDepth: 1,
                logs,
                cancellationToken,
                concurrency,
                branchId: request.BranchId);
        }
        catch (Exception ex) when (approvalId is not null)
        {
            CompleteApprovalFromRun(request.RunId!, approvalId, matching, [], ex.Message, beforeSnapshots);
            throw;
        }
        if (approvalId is not null) CompleteApprovalFromRun(request.RunId!, approvalId, matching, [actionResult], null, beforeSnapshots);

        var childResults = new List<PipelinePostActionRunResult>();
        if (string.Equals(actionResult.Status, "ok", StringComparison.OrdinalIgnoreCase)
            && string.Equals(request.Action.ActionType, "profile", StringComparison.OrdinalIgnoreCase)
            && request.Action.PostActions is { Count: > 0 })
        {
            await RunPostActionTreeAsync(
                request.Action.PostActions,
                matching,
                request.Action.Id,
                mode,
                request.ThresholdOverride,
                allowAutoScripts: false,
                approvedSet: [],
                visited,
                chainDepth: 2,
                logs,
                childResults,
                cancellationToken,
                concurrency,
                branchId: request.BranchId);
        }

        if (!string.IsNullOrWhiteSpace(request.RunId))
        {
            var savedRun = _runStore.GetRun(request.RunId);
            if (savedRun is not null)
            {
                var updatedMap = matching.ToDictionary(r => r.RecordId, StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < savedRun.Records.Count; i++)
                {
                    if (updatedMap.TryGetValue(savedRun.Records[i].RecordId, out var upd))
                    {
                        upd.Review ??= savedRun.Records[i].Review;
                        savedRun.Records[i] = upd;
                    }
                }

                foreach (var resItem in new[] { actionResult }.Concat(childResults))
                {
                    var existingIdx = savedRun.PostActionResults.FindIndex(p =>
                        string.Equals(p.ActionId, resItem.ActionId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(p.BranchId ?? string.Empty, resItem.BranchId ?? string.Empty, StringComparison.OrdinalIgnoreCase));
                    if (existingIdx >= 0)
                    {
                        savedRun.PostActionResults[existingIdx] = resItem;
                    }
                    else
                    {
                        savedRun.PostActionResults.Add(resItem);
                    }
                }

                AppendRecordFieldColumns(savedRun.Columns, savedRun.Records);
                _runStore.SaveRun(savedRun);
            }
        }

        return (actionResult, request.Records, childResults);
    }

    public async Task<List<PipelineRecordResult>> RerunRecordsAsync(
        PipelineRecordRerunRequest request,
        CancellationToken cancellationToken = default)
    {
        var doc = !string.IsNullOrWhiteSpace(request.ProfileKey)
            ? _profileStore.GetProfile(request.ProfileKey)
            : null;
        var profile = request.Profile ?? doc?.Profile
            ?? throw new FileNotFoundException($"Decision profile not found: {request.ProfileKey}");
        var profileKey = doc?.ProfileKey ?? (!string.IsNullOrWhiteSpace(request.ProfileKey) ? request.ProfileKey : profile.Id);
        var mode = string.Equals(request.Mode, "live", StringComparison.OrdinalIgnoreCase) ? "live" : "mock";
        var contextKind = string.IsNullOrWhiteSpace(request.ContextKind) ? profile.ContextKind : request.ContextKind;

        var slots = new PipelineRecordResult[request.Records.Count];
        await ForEachBoundedAsync(request.Records.Count, PipelineConcurrency.Resolve(request.Concurrency), async (i, token) =>
        {
            var rec = request.Records[i];
            var contextText = !string.IsNullOrWhiteSpace(request.ContextTemplate)
                ? RecordTemplateRenderer.Render(request.ContextTemplate, rec, contextKind)
                : rec.ContextText;

            var exec = await _decisionService.ExecuteLoadedProfileAsync(
                profileKey,
                profile,
                new DecisionExecutionRequest
                {
                    ContextKind = contextKind,
                    ContextText = contextText,
                    Mode = mode,
                    SplitAt = rec.SplitAt,
                    ThresholdOverride = request.ThresholdOverride
                },
                token);

            TryRecordHistory(exec, contextKind, contextText, rec.Source, profile.Name);

            slots[i] = new PipelineRecordResult
            {
                RecordId = rec.RecordId,
                Index = rec.Index,
                Source = rec.Source,
                Fields = rec.Fields,
                ContextKind = contextKind,
                ContextText = contextText,
                ContextPreview = contextText.Length > 400 ? contextText[..400] : contextText,
                Truncated = rec.Truncated,
                SplitAt = rec.SplitAt,
                Status = string.IsNullOrEmpty(exec.ErrorKind) ? "ok" : "error",
                Note = string.IsNullOrEmpty(exec.ErrorKind) ? null : $"{exec.ErrorKind}: {exec.ErrorMessage}",
                BranchId = rec.BranchId,
                BranchLabel = rec.BranchLabel,
                BranchColor = rec.BranchColor,
                ProfileKey = string.IsNullOrWhiteSpace(rec.BranchId) ? null : profileKey,
                Execution = exec
            };
        }, cancellationToken);

        var results = slots.ToList();
        return results;
    }

    /// <summary>Split later, a long text stays whole here. Only what is longer than all parts together is not judged.</summary>
    private static (string Text, bool Truncated) CutLong(string text, int maxChars, bool split) =>
        split ? (text, text.Length > Ask.AskService.MaxTextPerDocument) : text.Length > maxChars ? (text[..maxChars], true) : (text, false);

    public List<string> ValidatePipeline(PipelineDefinition pipeline)
    {
        var warnings = new List<string>();
        if (pipeline.Schedule is { } schedule)
        {
            if (schedule.IntervalMinutes is < 1 or > 10080)
                warnings.Add("schedule.intervalMinutes must be between 1 and 10080.");
            if (schedule.Mode is not ("mock" or "live"))
                warnings.Add("schedule.mode must be mock or live.");
        }
        if (pipeline.TableConfig?.AnswerTable is { Length: > 0 } table)
        {
            if (table is not ("marks" or "words"))
                warnings.Add("tableConfig.answerTable must be \"marks\" or \"words\". Leave it out for the usual list.");
            else if (pipeline.Branches is { Count: > 0 })
                warnings.Add("tableConfig.answerTable has no effect with branches: every record needs the same questions.");
        }
        if (string.IsNullOrWhiteSpace(pipeline.Id))
        {
            warnings.Add("Pipeline id is empty.");
        }

        warnings.AddRange(PipelineEnvHelper.Validate(pipeline.Env));

        var sourceType = (pipeline.Input?.SourceType ?? "folder").Trim().ToLowerInvariant();
        if (sourceType is "script" || (pipeline.Preprocess?.Enabled ?? false))
        {
            var script = ResolveScriptText(pipeline.Preprocess?.Script, pipeline.Preprocess?.ScriptFile);
            if (string.IsNullOrWhiteSpace(script))
            {
                warnings.Add("Preprocess script is enabled (or sourceType is 'script') but no script is provided.");
            }
        }

        ValidatePreprocessLlm(pipeline.Preprocess?.Llm, warnings);
        ValidateConnectors(pipeline, warnings);

        if (pipeline.Input?.SplitLong == true)
        {
            var keys = (pipeline.HasBranches ? pipeline.Branches!.Where(b => b.Enabled).Select(b => b.ProfileKey) : [pipeline.ProfileKey]);
            foreach (var key in keys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (_profileStore.GetProfile(key!)?.Profile is { } judge && judge.Routes.FirstOrDefault(r => r.Condition?.IsDefault == true) is { } rest && !AsksPerson(judge, rest))
                {
                    warnings.Add($"input.splitLong: when the parts of a long record disagree, the question has no answer and the record can end in the default route '{rest.Id}' of '{key}', which asks no person. Put a route before it that needs an answer to every question, and give the default route agentAction ask_human.");
                }
            }
        }

        if (sourceType == "folder" && string.IsNullOrWhiteSpace(pipeline.Input?.FolderPath))
        {
            warnings.Add("input.folderPath is empty.");
        }

        if (pipeline.HasBranches)
        {
            var branches = pipeline.Branches ?? [];
            var enabledBranches = branches.Where(b => b.Enabled).ToList();
            if (enabledBranches.Count == 0)
            {
                warnings.Add("branches has no enabled branch.");
            }

            var seenBranchIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenActionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var defaultBranchCount = 0;

            static bool IsBranchConditionEmpty(DecisionRouteCondition? c, int depth = 0)
            {
                if (c is null || depth >= 16) return true;
                if (c.IsDefault) return false;
                if (c.IsCompound)
                {
                    if (c.All is { Count: > 0 } && c.All.Any(child => IsBranchConditionEmpty(child, depth + 1))) return true;
                    if (c.Any is { Count: > 0 } && c.Any.Any(child => IsBranchConditionEmpty(child, depth + 1))) return true;
                    return false;
                }
                return string.IsNullOrWhiteSpace(c.Input) && string.IsNullOrWhiteSpace(c.Question);
            }

            foreach (var branch in branches)
            {
                if (string.IsNullOrWhiteSpace(branch.Id))
                {
                    warnings.Add("A branch has an empty id.");
                }
                else if (!seenBranchIds.Add(branch.Id))
                {
                    warnings.Add($"Duplicate branch id '{branch.Id}'.");
                }

                if (!branch.Enabled)
                {
                    continue;
                }

                var bLabel = string.IsNullOrWhiteSpace(branch.Id) ? "(unnamed)" : branch.Id;
                if (branch.Condition?.IsDefault == true)
                {
                    defaultBranchCount++;
                    if (defaultBranchCount > 1)
                    {
                        warnings.Add($"Branch '{bLabel}' is an extra default branch (only the first default branch is reachable).");
                    }
                }

                if (IsBranchConditionEmpty(branch.Condition))
                {
                    warnings.Add($"Branch '{bLabel}' has an empty condition.");
                }
                else if (branch.Condition is not null)
                {
                    var questionRefs = branch.Condition.ReferencedQuestions().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (questionRefs.Count > 0)
                    {
                        warnings.Add($"Branch '{bLabel}' condition references AI question(s) ({string.Join(", ", questionRefs)}); branch conditions can only read input fields.");
                    }
                }

                HashSet<string>? branchRouteIds = null;
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!branch.SkipsAi)
                {
                    var branchProfileDoc = _profileStore.GetProfile(branch.ProfileKey!);
                    if (branchProfileDoc is null)
                    {
                        warnings.Add($"Branch '{bLabel}' target decision profile '{branch.ProfileKey}' does not exist.");
                    }
                    else
                    {
                        branchRouteIds = new HashSet<string>(branchProfileDoc.Profile.Routes.Select(r => r.Id), StringComparer.OrdinalIgnoreCase);
                        visited.Add(branchProfileDoc.ProfileKey);
                    }
                }

                ValidatePostActions(branch.PostActions ?? [], branchRouteIds, visited, warnings, isAiSkipBranch: branch.SkipsAi, seenActionIds: seenActionIds);
            }

            foreach (var act in (pipeline.PostActions ?? []).Where(a => a.Enabled && !string.Equals(a.ActionType, "none", StringComparison.OrdinalIgnoreCase)))
            {
                if (!string.Equals(act.Trigger, "complete", StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add($"Top-level post-action '{act.Id}' uses trigger='{act.Trigger}'; when branches are configured, put route actions inside each branch and use top-level postActions only for trigger='complete'.");
                }
            }

            ValidatePostActions(
                (pipeline.PostActions ?? []).Where(a => string.Equals(a.Trigger, "complete", StringComparison.OrdinalIgnoreCase)),
                routeIds: null,
                visitedProfiles: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                warnings,
                seenActionIds: seenActionIds);

            return warnings;
        }

        if (string.IsNullOrWhiteSpace(pipeline.ProfileKey))
        {
            warnings.Add("profileKey is empty. Select a target decision profile.");
        }
        else if (_profileStore.GetProfile(pipeline.ProfileKey) is null)
        {
            warnings.Add($"Target decision profile '{pipeline.ProfileKey}' does not exist.");
        }

        var profileDoc = string.IsNullOrWhiteSpace(pipeline.ProfileKey) ? null : _profileStore.GetProfile(pipeline.ProfileKey);
        var routeIds = profileDoc is not null
            ? new HashSet<string>(profileDoc.Profile.Routes.Select(r => r.Id), StringComparer.OrdinalIgnoreCase)
            : null;
        var visitedForValidation = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(pipeline.ProfileKey))
        {
            visitedForValidation.Add(pipeline.ProfileKey);
        }

        ValidatePostActions(pipeline.PostActions ?? [], routeIds, visitedForValidation, warnings);

        return warnings;
    }

    private void ValidatePostActions(
        IEnumerable<PipelinePostActionDef> actions,
        HashSet<string>? routeIds,
        HashSet<string> visitedProfiles,
        List<string> warnings,
        bool isAiSkipBranch = false,
        HashSet<string>? seenActionIds = null)
    {
        foreach (var act in actions)
        {
            if (!act.Enabled || string.Equals(act.ActionType, "none", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (seenActionIds is not null && !string.IsNullOrWhiteSpace(act.Id) && !seenActionIds.Add(act.Id))
            {
                warnings.Add($"Duplicate post-action id '{act.Id}' across pipeline.");
            }

            if (string.Equals(act.Trigger, "route", StringComparison.OrdinalIgnoreCase))
            {
                if (isAiSkipBranch)
                {
                    if (!string.IsNullOrWhiteSpace(act.RouteId)
                        && !string.Equals(act.RouteId, "skipped", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(act.RouteId, "branch", StringComparison.OrdinalIgnoreCase))
                    {
                        warnings.Add($"Post-action '{act.Id}' is in an AI-skip branch but uses trigger='route' with routeId='{act.RouteId}'; use trigger='complete' instead.");
                    }
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(act.RouteId))
                    {
                        warnings.Add($"Post-action '{act.Id}' has trigger='route' but routeId is empty.");
                    }
                    else if (routeIds is not null && !routeIds.Contains(act.RouteId))
                    {
                        warnings.Add($"Post-action '{act.Id}' references unknown routeId '{act.RouteId}'.");
                    }
                }
            }

            if (string.Equals(act.ActionType, "profile", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(act.TargetProfileKey))
                {
                    warnings.Add($"Post-action '{act.Id}' has actionType='profile' but targetProfileKey is empty.");
                }
                else
                {
                    var targetDoc = _profileStore.GetProfile(act.TargetProfileKey);
                    if (targetDoc is null)
                    {
                        warnings.Add($"Post-action '{act.Id}' references unknown targetProfileKey '{act.TargetProfileKey}'.");
                    }
                    else
                    {
                        var branchVisited = new HashSet<string>(visitedProfiles, StringComparer.OrdinalIgnoreCase);
                        if (!branchVisited.Add(targetDoc.ProfileKey))
                        {
                            warnings.Add($"Post-action '{act.Id}' creates a cycle targeting '{targetDoc.ProfileKey}'.");
                        }
                        else if (act.PostActions is { Count: > 0 })
                        {
                            var childRouteIds = new HashSet<string>(
                                targetDoc.Profile.Routes.Select(r => r.Id),
                                StringComparer.OrdinalIgnoreCase);
                            ValidatePostActions(act.PostActions, childRouteIds, branchVisited, warnings, isAiSkipBranch: false, seenActionIds: seenActionIds);
                        }
                    }
                }
            }
            else if (string.Equals(act.ActionType, "script", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(ResolveScriptText(act.Script, act.ScriptFile)))
                {
                    warnings.Add($"Post-action '{act.Id}' has actionType='script' but script is empty.");
                }
            }
            else if (string.Equals(act.ActionType, "llm", StringComparison.OrdinalIgnoreCase))
            {
                ValidateLlmAction(act, warnings);
            }
            else if (string.Equals(act.ActionType, "agent", StringComparison.OrdinalIgnoreCase))
            {
                ValidateAgentAction(act, warnings);
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="body"/> for indexes 0..count-1 with at most <paramref name="concurrency"/> in flight.
    /// With a concurrency of 1 the indexes run one after another, in order.
    /// </summary>
    internal static async Task ForEachBoundedAsync(
        int count,
        int concurrency,
        Func<int, CancellationToken, Task> body,
        CancellationToken cancellationToken)
    {
        if (count <= 0)
        {
            return;
        }

        if (concurrency <= 1)
        {
            for (var i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await body(i, cancellationToken);
            }

            return;
        }

        await Parallel.ForEachAsync(
            Enumerable.Range(0, count),
            new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken },
            async (i, token) => await body(i, token));
    }

    private async Task RunPostActionTreeAsync(
        IEnumerable<PipelinePostActionDef> actions,
        List<PipelineRecordResult> candidateRecords,
        string? parentActionId,
        string mode,
        double? thresholdOverride,
        bool allowAutoScripts,
        HashSet<string> approvedSet,
        HashSet<string> visitedProfiles,
        int chainDepth,
        List<PipelineLogEntry> logs,
        List<PipelinePostActionRunResult> resultsCollector,
        CancellationToken cancellationToken,
        int concurrency = 1,
        string? branchId = null,
        bool isAiSkipBranch = false)
    {
        foreach (var action in actions.Where(a => a.Enabled && !string.Equals(a.ActionType, "none", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matching = SelectMatchingRecords(action, candidateRecords, parentActionId, isAiSkipBranch);
            if (matching.Count == 0)
            {
                resultsCollector.Add(new PipelinePostActionRunResult
                {
                    ActionId = action.Id,
                    BranchId = branchId,
                    Description = action.Description,
                    Trigger = action.Trigger,
                    RouteId = action.RouteId,
                    ActionType = action.ActionType,
                    ExecutionMode = action.ExecutionMode,
                    TargetRecordCount = 0,
                    Status = "skipped",
                    OutputPreview = "0 matching records."
                });
                continue;
            }

            var branchVisited = new HashSet<string>(visitedProfiles, StringComparer.OrdinalIgnoreCase);
            var actionRes = await RunSinglePostActionInternalAsync(
                action,
                matching,
                mode,
                thresholdOverride,
                // allowAutoScripts (scheduled runs) covers scripts only: agent and connector steps wait for a person.
                allowUnconfirmedScript: (allowAutoScripts && action.ActionType.Trim().ToLowerInvariant() is not ("agent" or "connector"))
                    || approvedSet.Contains(action.Id),
                branchVisited,
                chainDepth,
                logs,
                cancellationToken,
                concurrency,
                branchId: branchId);

            resultsCollector.Add(actionRes);

            if (string.Equals(actionRes.Status, "ok", StringComparison.OrdinalIgnoreCase)
                && string.Equals(action.ActionType, "profile", StringComparison.OrdinalIgnoreCase)
                && action.PostActions is { Count: > 0 })
            {
                await RunPostActionTreeAsync(
                    action.PostActions,
                    matching,
                    action.Id,
                    mode,
                    thresholdOverride,
                    allowAutoScripts,
                    approvedSet,
                    branchVisited,
                    chainDepth + 1,
                    logs,
                    resultsCollector,
                    cancellationToken,
                    concurrency,
                    branchId: branchId,
                    isAiSkipBranch: false);
            }
        }
    }

    private async Task<PipelinePostActionRunResult> RunSinglePostActionInternalAsync(
        PipelinePostActionDef action,
        List<PipelineRecordResult> matchingRecords,
        string mode,
        double? thresholdOverride,
        bool allowUnconfirmedScript,
        HashSet<string> visitedProfiles,
        int chainDepth,
        List<PipelineLogEntry> logs,
        CancellationToken cancellationToken,
        int concurrency = 1,
        string? branchId = null)
    {
        var result = await RunSinglePostActionCoreAsync(
            action,
            matchingRecords,
            mode,
            thresholdOverride,
            allowUnconfirmedScript,
            visitedProfiles,
            chainDepth,
            logs,
            cancellationToken,
            concurrency);
        result.BranchId = branchId;
        return result;
    }

    private async Task<PipelinePostActionRunResult> RunSinglePostActionCoreAsync(
        PipelinePostActionDef action,
        List<PipelineRecordResult> matchingRecords,
        string mode,
        double? thresholdOverride,
        bool allowUnconfirmedScript,
        HashSet<string> visitedProfiles,
        int chainDepth,
        List<PipelineLogEntry> logs,
        CancellationToken cancellationToken,
        int concurrency = 1)
    {
        var sw = Stopwatch.StartNew();
        var targetIds = matchingRecords.Select(r => r.RecordId).ToList();
        var actionType = (action.ActionType ?? "none").Trim().ToLowerInvariant();

        if (actionType == "profile")
        {
            if (chainDepth > MaxChainDepth)
            {
                sw.Stop();
                return new PipelinePostActionRunResult
                {
                    ActionId = action.Id,
                    Description = action.Description,
                    Trigger = action.Trigger,
                    RouteId = action.RouteId,
                    ActionType = actionType,
                    ExecutionMode = action.ExecutionMode,
                    TargetRecordCount = matchingRecords.Count,
                    TargetRecordIds = targetIds,
                    TargetProfileKey = action.TargetProfileKey,
                    Status = "error",
                    ErrorMessage = $"Profile chaining exceeded maximum depth of {MaxChainDepth}.",
                    DurationMs = sw.ElapsedMilliseconds
                };
            }

            if (string.IsNullOrWhiteSpace(action.TargetProfileKey))
            {
                sw.Stop();
                return new PipelinePostActionRunResult
                {
                    ActionId = action.Id,
                    Description = action.Description,
                    Trigger = action.Trigger,
                    RouteId = action.RouteId,
                    ActionType = actionType,
                    ExecutionMode = action.ExecutionMode,
                    TargetRecordCount = matchingRecords.Count,
                    TargetRecordIds = targetIds,
                    Status = "error",
                    ErrorMessage = "Target profile key is empty.",
                    DurationMs = sw.ElapsedMilliseconds
                };
            }

            var targetDoc = _profileStore.GetProfile(action.TargetProfileKey);
            if (targetDoc is null)
            {
                sw.Stop();
                return new PipelinePostActionRunResult
                {
                    ActionId = action.Id,
                    Description = action.Description,
                    Trigger = action.Trigger,
                    RouteId = action.RouteId,
                    ActionType = actionType,
                    ExecutionMode = action.ExecutionMode,
                    TargetRecordCount = matchingRecords.Count,
                    TargetRecordIds = targetIds,
                    TargetProfileKey = action.TargetProfileKey,
                    Status = "error",
                    ErrorMessage = $"Target profile not found: {action.TargetProfileKey}",
                    DurationMs = sw.ElapsedMilliseconds
                };
            }

            if (!visitedProfiles.Add(targetDoc.ProfileKey))
            {
                sw.Stop();
                return new PipelinePostActionRunResult
                {
                    ActionId = action.Id,
                    Description = action.Description,
                    Trigger = action.Trigger,
                    RouteId = action.RouteId,
                    ActionType = actionType,
                    ExecutionMode = action.ExecutionMode,
                    TargetRecordCount = matchingRecords.Count,
                    TargetRecordIds = targetIds,
                    TargetProfileKey = targetDoc.ProfileKey,
                    Status = "error",
                    ErrorMessage = $"Cycle detected: profile '{targetDoc.ProfileKey}' was already executed in this chain.",
                    DurationMs = sw.ElapsedMilliseconds
                };
            }

            var chainedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var countsLock = new object();
            await ForEachBoundedAsync(matchingRecords.Count, concurrency, async (i, token) =>
            {
                var rec = matchingRecords[i];
                var pRec = new PipelineRecord
                {
                    RecordId = rec.RecordId,
                    Index = rec.Index,
                    Source = rec.Source,
                    Fields = new Dictionary<string, object?>(rec.Fields, StringComparer.OrdinalIgnoreCase)
                    {
                        ["_prevRoute"] = rec.Execution?.Route ?? string.Empty,
                        ["_prevRouteLabel"] = rec.Execution?.RouteLabel ?? string.Empty,
                        ["_prevProbability"] = rec.Execution?.PrimaryProbability
                    }
                };
                var contextText = !string.IsNullOrWhiteSpace(action.ContextTemplate)
                    ? RecordTemplateRenderer.Render(action.ContextTemplate, pRec, targetDoc.Profile.ContextKind)
                    : rec.ContextText;

                var exec = await _decisionService.ExecuteLoadedProfileAsync(
                    targetDoc.ProfileKey,
                    targetDoc.Profile,
                    new DecisionExecutionRequest
                    {
                        ContextKind = targetDoc.Profile.ContextKind,
                        ContextText = contextText,
                        Mode = mode,
                        SplitAt = rec.SplitAt,
                        ThresholdOverride = thresholdOverride
                    },
                    token);

                TryRecordHistory(exec, targetDoc.Profile.ContextKind, contextText, rec.Source, targetDoc.Profile.Name);

                // Each record is handled by one worker, so its own list needs no lock.
                rec.ChainedResults.Add(new PipelineChainedResult
                {
                    ActionId = action.Id,
                    TargetProfileKey = targetDoc.ProfileKey,
                    TargetProfileName = targetDoc.Profile.Name,
                    Execution = exec
                });

                lock (countsLock)
                {
                    chainedCounts[exec.Route] = chainedCounts.GetValueOrDefault(exec.Route) + 1;
                }
            }, cancellationToken);

            sw.Stop();
            var summaryText = string.Join(", ", chainedCounts.Select(kv => $"{kv.Key}: {kv.Value}"));
            logs.Add(Log("info", "post-action", $"Chained profile '{targetDoc.ProfileKey}' on {matchingRecords.Count} record(s): {summaryText}"));

            return new PipelinePostActionRunResult
            {
                ActionId = action.Id,
                Description = action.Description,
                Trigger = action.Trigger,
                RouteId = action.RouteId,
                ActionType = actionType,
                ExecutionMode = action.ExecutionMode,
                TargetRecordCount = matchingRecords.Count,
                TargetRecordIds = targetIds,
                TargetProfileKey = targetDoc.ProfileKey,
                Status = "ok",
                DurationMs = sw.ElapsedMilliseconds,
                OutputPreview = summaryText
            };
        }

        if (actionType == "llm")
        {
            return await RunLlmPostActionAsync(action, matchingRecords, mode, logs, cancellationToken);
        }

        if (actionType == "agent")
        {
            return await RunAgentPostActionAsync(action, matchingRecords, mode, allowUnconfirmedScript, logs, cancellationToken);
        }

        if (actionType == "connector")
        {
            return await RunConnectorPostActionAsync(action, matchingRecords, mode, allowUnconfirmedScript, logs, cancellationToken);
        }

        if (actionType == "script")
        {
            var scriptText = ResolveScriptText(action.Script, action.ScriptFile);
            if (string.IsNullOrWhiteSpace(scriptText))
            {
                sw.Stop();
                return new PipelinePostActionRunResult
                {
                    ActionId = action.Id,
                    Description = action.Description,
                    Trigger = action.Trigger,
                    RouteId = action.RouteId,
                    ActionType = actionType,
                    ExecutionMode = action.ExecutionMode,
                    TargetRecordCount = matchingRecords.Count,
                    TargetRecordIds = targetIds,
                    Status = "error",
                    ErrorMessage = "Post-action script is empty.",
                    DurationMs = sw.ElapsedMilliseconds
                };
            }

            if (action.RequireConfirmation && !allowUnconfirmedScript)
            {
                sw.Stop();
                logs.Add(Log("info", "post-action", $"Post-action '{action.Id}' requires user confirmation ({matchingRecords.Count} record(s))."));
                return new PipelinePostActionRunResult
                {
                    ActionId = action.Id,
                    Description = action.Description,
                    Trigger = action.Trigger,
                    RouteId = action.RouteId,
                    ActionType = actionType,
                    ExecutionMode = action.ExecutionMode,
                    TargetRecordCount = matchingRecords.Count,
                    TargetRecordIds = targetIds,
                    Status = "pending_approval",
                    ScriptPreview = scriptText,
                    DurationMs = sw.ElapsedMilliseconds,
                    OutputPreview = $"Awaiting confirmation for {matchingRecords.Count} record(s)."
                };
            }

            var payloadList = matchingRecords.Select(ToScriptRecordPayload).ToList();
            var isPerItem = string.Equals(action.ExecutionMode, "per-item", StringComparison.OrdinalIgnoreCase);
            var combinedLogs = new List<string>();
            var lastExit = 0;
            var activeEnv = ActiveScriptEnv.Value;

            if (isPerItem)
            {
                foreach (var itemPayload in payloadList)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var outRes = await _scriptService.RunPostActionAsync(
                        action.ScriptEngine,
                        scriptText,
                        [itemPayload],
                        action.TimeoutSec,
                        cancellationToken,
                        activeEnv?.Env,
                        activeEnv?.Secrets);
                    combinedLogs.AddRange(outRes.Logs);
                    lastExit = outRes.ExitCode;
                    if (!outRes.Success)
                    {
                        sw.Stop();
                        AppendScriptLogs(logs, "post-action", outRes.Logs);
                        return new PipelinePostActionRunResult
                        {
                            ActionId = action.Id,
                            Description = action.Description,
                            Trigger = action.Trigger,
                            RouteId = action.RouteId,
                            ActionType = actionType,
                            ExecutionMode = action.ExecutionMode,
                            TargetRecordCount = matchingRecords.Count,
                            TargetRecordIds = targetIds,
                            Status = "error",
                            ExitCode = outRes.ExitCode,
                            DurationMs = sw.ElapsedMilliseconds,
                            ScriptPreview = scriptText,
                            ErrorMessage = outRes.ErrorMessage,
                            Logs = combinedLogs
                        };
                    }
                }
            }
            else
            {
                var outRes = await _scriptService.RunPostActionAsync(
                    action.ScriptEngine,
                    scriptText,
                    payloadList,
                    action.TimeoutSec,
                    cancellationToken,
                    activeEnv?.Env,
                    activeEnv?.Secrets);
                combinedLogs.AddRange(outRes.Logs);
                lastExit = outRes.ExitCode;
                if (!outRes.Success)
                {
                    sw.Stop();
                    AppendScriptLogs(logs, "post-action", outRes.Logs);
                    return new PipelinePostActionRunResult
                    {
                        ActionId = action.Id,
                        Description = action.Description,
                        Trigger = action.Trigger,
                        RouteId = action.RouteId,
                        ActionType = actionType,
                        ExecutionMode = action.ExecutionMode,
                        TargetRecordCount = matchingRecords.Count,
                        TargetRecordIds = targetIds,
                        Status = "error",
                        ExitCode = outRes.ExitCode,
                        DurationMs = sw.ElapsedMilliseconds,
                        ScriptPreview = scriptText,
                        ErrorMessage = outRes.ErrorMessage,
                        Logs = combinedLogs
                    };
                }
            }

            sw.Stop();
            AppendScriptLogs(logs, "post-action", combinedLogs);
            var preview = combinedLogs.Count > 0
                ? string.Join(Environment.NewLine, combinedLogs.Take(10))
                : $"Executed on {matchingRecords.Count} record(s).";

            return new PipelinePostActionRunResult
            {
                ActionId = action.Id,
                Description = action.Description,
                Trigger = action.Trigger,
                RouteId = action.RouteId,
                ActionType = actionType,
                ExecutionMode = action.ExecutionMode,
                TargetRecordCount = matchingRecords.Count,
                TargetRecordIds = targetIds,
                Status = "ok",
                ExitCode = lastExit,
                DurationMs = sw.ElapsedMilliseconds,
                ScriptPreview = scriptText,
                OutputPreview = preview,
                Logs = combinedLogs
            };
        }

        sw.Stop();
        return new PipelinePostActionRunResult
        {
            ActionId = action.Id,
            Description = action.Description,
            Trigger = action.Trigger,
            RouteId = action.RouteId,
            ActionType = actionType,
            ExecutionMode = action.ExecutionMode,
            TargetRecordCount = matchingRecords.Count,
            TargetRecordIds = targetIds,
            Status = "skipped",
            DurationMs = sw.ElapsedMilliseconds
        };
    }

    private static List<PipelineRecordResult> SelectMatchingRecords(
        PipelinePostActionDef action,
        List<PipelineRecordResult> records,
        string? parentActionId = null,
        bool isAiSkipBranch = false)
    {
        DecisionExecutionResult? ResolveExecution(PipelineRecordResult rec)
        {
            if (string.IsNullOrWhiteSpace(parentActionId))
            {
                return rec.Execution;
            }
            return rec.ChainedResults
                .LastOrDefault(c => string.Equals(c.ActionId, parentActionId, StringComparison.OrdinalIgnoreCase))
                ?.Execution;
        }

        if (string.Equals(action.Trigger, "complete", StringComparison.OrdinalIgnoreCase))
        {
            return records.Where(r =>
            {
                if (string.IsNullOrWhiteSpace(parentActionId) && r.SkippedAi == true)
                {
                    return string.Equals(r.Status, "ok", StringComparison.OrdinalIgnoreCase);
                }

                var exec = ResolveExecution(r);
                return exec is not null && string.IsNullOrEmpty(exec.ErrorKind);
            }).ToList();
        }

        if (isAiSkipBranch && string.IsNullOrWhiteSpace(parentActionId))
        {
            if (string.IsNullOrWhiteSpace(action.RouteId)
                || string.Equals(action.RouteId, "skipped", StringComparison.OrdinalIgnoreCase)
                || string.Equals(action.RouteId, "branch", StringComparison.OrdinalIgnoreCase))
            {
                return records
                    .Where(r => r.SkippedAi == true && string.Equals(r.Status, "ok", StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            return [];
        }

        if (string.IsNullOrWhiteSpace(action.RouteId))
        {
            return [];
        }

        return records
            .Where(r =>
            {
                var exec = ResolveExecution(r);
                // A person's decision in the review inbox replaces the AI's route at the level it was made for.
                var route = RouteAt(r, parentActionId, exec?.Route);
                return exec is not null
                    && string.IsNullOrEmpty(exec.ErrorKind)
                    && string.Equals(route, action.RouteId, StringComparison.OrdinalIgnoreCase);
            })
            .ToList();
    }

    private static Dictionary<string, object?> ToScriptRecordPayload(PipelineRecordResult rec)
    {
        var dict = new Dictionary<string, object?>(rec.Fields, StringComparer.OrdinalIgnoreCase)
        {
            ["_recordId"] = rec.RecordId,
            ["_index"] = rec.Index,
            ["_source"] = rec.Source,
            ["_status"] = rec.Status,
            ["_route"] = rec.Execution?.Route,
            ["_routeLabel"] = rec.Execution?.RouteLabel,
            ["_primaryProbability"] = rec.Execution?.PrimaryProbability,
            ["_answers"] = rec.Execution?.Answers
        };
        if (!string.IsNullOrWhiteSpace(rec.BranchId))
        {
            dict["_branch"] = rec.BranchId;
            dict["_branchLabel"] = rec.BranchLabel;
            dict["_profileKey"] = rec.ProfileKey;
            dict["_skippedAi"] = rec.SkippedAi == true;
        }
        if (rec.ChainedResults.Count > 0)
        {
            var last = rec.ChainedResults[^1];
            dict["_chainedRoute"] = last.Execution.Route;
            dict["_chainedRouteLabel"] = last.Execution.RouteLabel;
            dict["_chained"] = rec.ChainedResults.Select(c => new
            {
                c.ActionId,
                c.TargetProfileKey,
                route = c.Execution.Route,
                routeLabel = c.Execution.RouteLabel,
                primaryProbability = c.Execution.PrimaryProbability
            }).ToList();
        }
        if (rec.Review is { } review)
        {
            var chained = !string.IsNullOrWhiteSpace(review.ParentActionId);
            dict["_aiRoute"] = ReviewStore.ExecutionOf(rec, review.ParentActionId)?.Route;
            dict["_reviewComment"] = review.Comment;
            dict[chained ? "_chainedRoute" : "_route"] = review.Route;
            dict[chained ? "_chainedRouteLabel" : "_routeLabel"] = review.RouteLabel;
        }

        return dict;
    }

    private static void AppendTextContentRecords(
        List<Dictionary<string, object?>> target,
        string relativePath,
        string fileName,
        string extension,
        long sizeBytes,
        string rawText,
        bool expandStructured)
    {
        if (expandStructured && string.Equals(extension, ".csv", StringComparison.OrdinalIgnoreCase))
        {
            var csvRows = SimpleCsvParser.ParseToRecords(rawText, relativePath);
            foreach (var row in csvRows)
            {
                target.Add(row);
            }

            return;
        }

        if (expandStructured && string.Equals(extension, ".json", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = rawText.TrimStart();
            if (trimmed.StartsWith('['))
            {
                try
                {
                    var items = ScriptExecutionService.ParseRecordsFromJson(trimmed);
                    foreach (var item in items)
                    {
                        if (!item.ContainsKey("source"))
                        {
                            item["source"] = relativePath;
                        }

                        target.Add(item);
                    }

                    return;
                }
                catch
                {
                    // Fall back to single record if JSON parse fails.
                }
            }
            else if (trimmed.StartsWith('{'))
            {
                try
                {
                    var items = ScriptExecutionService.ParseRecordsFromJson(trimmed);
                    if (items.Count == 1)
                    {
                        if (!items[0].ContainsKey("source"))
                        {
                            items[0]["source"] = relativePath;
                        }

                        target.Add(items[0]);
                        return;
                    }
                }
                catch
                {
                    // Fall back to single record.
                }
            }
        }

        target.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["source"] = relativePath,
            ["fileName"] = fileName,
            ["sizeBytes"] = sizeBytes,
            ["content"] = rawText
        });
    }

    /// <summary>How many files a folder input would read now, without opening any of them. Exists is false when the folder is not there.</summary>
    public static (bool Exists, int Count) CountInputFiles(PipelineInputConfig input, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(input.FolderPath)) return (false, 0);
        var folder = NormalizeFolderPath(input.FolderPath);
        if (!Directory.Exists(folder)) return (false, 0);
        var count = EnumerateFilteredFiles(folder, input, cancellationToken, out _).Count;
        return (true, input.MaxRecords > 0 ? Math.Min(count, input.MaxRecords) : count);
    }

    private static List<string> EnumerateFilteredFiles(
        string fullFolder,
        PipelineInputConfig input,
        CancellationToken cancellationToken,
        out int filteredOutCount) =>
        EnumerateFilteredFiles(fullFolder, input, cancellationToken, out filteredOutCount, out _);

    private static List<string> EnumerateFilteredFiles(
        string fullFolder,
        PipelineInputConfig input,
        CancellationToken cancellationToken,
        out int filteredOutCount,
        out List<string> icloudPlaceholders)
    {
        var patterns = (input.SearchPattern ?? "*")
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (patterns.Length == 0)
        {
            patterns = ["*"];
        }

        var searchOption = input.IncludeSubdirectories
            ? SearchOption.AllDirectories
            : SearchOption.TopDirectoryOnly;
        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = input.IncludeSubdirectories,
            MatchCasing = MatchCasing.CaseInsensitive
        };

        var matchedSet = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var pattern in patterns)
        {
            if (pattern.Any(c => c > 0x7F))
            {
                var normPattern = pattern.Normalize(NormalizationForm.FormC);
                foreach (var file in Directory.EnumerateFiles(fullFolder, "*", enumOptions))
                {
                    if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(normPattern, Path.GetFileName(file).Normalize(NormalizationForm.FormC), ignoreCase: true))
                    {
                        matchedSet.Add(file);
                    }
                }
            }
            else
            {
                foreach (var file in Directory.EnumerateFiles(fullFolder, pattern, enumOptions))
                {
                    matchedSet.Add(file);
                }
            }
        }

        var excludeTokens = MacMetadataFiles.MergeWithDefaults(input.ExcludePattern);
        var minSize = input.MinSizeBytes is > 0 ? input.MinSizeBytes.Value : 0L;
        var modCutoff = input.ModifiedWithinHours is > 0
            ? DateTimeOffset.UtcNow.AddHours(-input.ModifiedWithinHours.Value)
            : (DateTimeOffset?)null;

        filteredOutCount = 0;
        icloudPlaceholders = [];
        var seenIcloud = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var results = new List<string>();
        foreach (var filePath in matchedSet.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relPath = Path.GetRelativePath(fullFolder, filePath).Replace('\\', '/');
            var info = new FileInfo(filePath);
            var lastModUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);

            if (MatchesExclude(relPath, info.Name, excludeTokens) ||
                info.Length < minSize ||
                (modCutoff.HasValue && lastModUtc < modCutoff.Value))
            {
                if (MacMetadataFiles.IsICloudPlaceholder(info.Name) && seenIcloud.Add(relPath))
                {
                    icloudPlaceholders.Add(relPath);
                }
                filteredOutCount++;
                continue;
            }

            results.Add(filePath);
        }

        // Also detect undownloaded iCloud placeholders (dot-prefixed hidden files on macOS) when SearchPattern did not match *.icloud.
        var icloudEnumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = input.IncludeSubdirectories,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System
        };
        foreach (var file in Directory.EnumerateFiles(fullFolder, "*", icloudEnumOptions))
        {
            var name = Path.GetFileName(file);
            if (!MacMetadataFiles.IsICloudPlaceholder(name)) continue;
            var rel = Path.GetRelativePath(fullFolder, file).Replace('\\', '/');
            if (seenIcloud.Add(rel))
            {
                icloudPlaceholders.Add(rel);
            }
        }

        return results;
    }

    private static bool MatchesExclude(string relativePath, string fileName, string[] excludeTokens)
    {
        if (excludeTokens.Length == 0)
        {
            return false;
        }

        var normFileName = fileName.Normalize(NormalizationForm.FormC);
        var normRelPath = relativePath.Normalize(NormalizationForm.FormC);
        var segments = normRelPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in excludeTokens)
        {
            var normToken = token.Normalize(NormalizationForm.FormC);
            if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(normToken, normFileName, ignoreCase: true) ||
                System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(normToken, normRelPath, ignoreCase: true) ||
                segments.Any(seg => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(normToken, seg, ignoreCase: true)))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> HasNulByteAsync(string filePath, long length, CancellationToken cancellationToken)
    {
        var probeLen = (int)Math.Min(4096, length);
        if (probeLen <= 0)
        {
            return false;
        }

        var probe = new byte[probeLen];
        await using var fs = File.OpenRead(filePath);
        var read = await fs.ReadAsync(probe.AsMemory(0, probeLen), cancellationToken);
        return probe.AsSpan(0, read).IndexOf((byte)0) >= 0;
    }

    private static string NormalizeFolderPath(string path)
    {
        var trimmed = path.Trim().Trim('"');
        return CrossPlatformPath.IsForeignWindowsRooted(trimmed)
            ? trimmed
            : Path.GetFullPath(CrossPlatformPath.NormalizeSeparatorsForOs(trimmed));
    }

    internal string? ResolveScriptText(string? inlineScript, string? scriptFile)
    {
        if (!string.IsNullOrWhiteSpace(inlineScript))
        {
            return inlineScript;
        }

        if (!string.IsNullOrWhiteSpace(scriptFile))
        {
            var dataRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(_pipelineStore.RootDirectory));
            var full = CrossPlatformPath.ResolvePath(scriptFile, dataRoot, fallbackToCurrentIfMissing: true);
            if (!CrossPlatformPath.IsForeignWindowsRooted(full) && File.Exists(full))
            {
                return TextFileCodec.Decode(File.ReadAllBytes(full)).Text;
            }
        }

        return null;
    }

    private static string ExtractSourceLabel(Dictionary<string, object?> fields, int index)
    {
        foreach (var key in new[] { "source", "file", "fileName", "path", "name", "id" })
        {
            if (fields.TryGetValue(key, out var val) && val is not null)
            {
                var str = RecordTemplateRenderer.FormatValue(val);
                if (!string.IsNullOrWhiteSpace(str))
                {
                    return str;
                }
            }
        }

        return $"record-{index + 1}";
    }

    private static string ExtractRecordId(Dictionary<string, object?> fields, int index)
    {
        if (fields.TryGetValue("id", out var idVal) && idVal is not null)
        {
            var idStr = RecordTemplateRenderer.FormatValue(idVal);
            if (!string.IsNullOrWhiteSpace(idStr))
            {
                return $"{index + 1}:{idStr}";
            }
        }

        return $"rec-{index + 1}";
    }

    private void TryRecordHistory(
        DecisionExecutionResult exec,
        string contextKind,
        string contextText,
        string sourceName,
        string? profileName)
    {
        if (_historyStore is null)
        {
            return;
        }

        try
        {
            _historyStore.Record(exec, contextKind, contextText, "pipeline", sourceName, profileName);
        }
        catch
        {
            // History is best-effort.
        }
    }

    private static void AppendScriptLogs(List<PipelineLogEntry> logs, string stage, IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            var level = line.StartsWith("[stderr]", StringComparison.Ordinal) ? "warn" : "info";
            logs.Add(Log(level, stage, line));
        }
    }

    private static PipelineLogEntry Log(string level, string stage, string message) => new()
    {
        Timestamp = DateTimeOffset.Now,
        Level = level,
        Stage = stage,
        Message = message
    };

    private static PipelinePreprocessResult FailPreprocess(Stopwatch sw, List<PipelineLogEntry> logs, string error)
    {
        sw.Stop();
        logs.Add(Log("error", "preprocess", error));
        return new PipelinePreprocessResult
        {
            Success = false,
            ErrorMessage = error,
            Logs = logs,
            DurationMs = sw.ElapsedMilliseconds
        };
    }
}
