using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Decision.Core.Models;
using Decision.Core.Portable;
using Decision.Core.Storage;

namespace Decision.Core.Engine;

/// <summary>Judging only what is new or has changed since the last run (input.newOnly).</summary>
public sealed partial class PipelineExecutionService
{
    /// <summary>How much an input may be read to get past the records judged already.</summary>
    private const int NewOnlyReadLimit = 100_000;
    private const int NewOnlyChartDays = 14;

    private static readonly JsonSerializerOptions HashJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private NewOnlyStore? _newOnly;

    public NewOnlyStore NewOnly => _newOnly ??= new NewOnlyStore(() => DefinitionVersionStore.SiblingOfRuns(_runStore.RootDirectory, "new-only"));

    private sealed record NewOnlyMark(string Key, string Hash, bool Known, bool Changed);

    /// <summary>One run's look at the memory: which records it lets through, and what to remember about them afterwards.</summary>
    private sealed partial class NewOnlyPass(NewOnlyMemory memory, string? keyField, bool recheckAll)
    {
        private readonly Dictionary<string, int> _seen = new(StringComparer.Ordinal);
        private readonly Dictionary<Dictionary<string, object?>, NewOnlyMark> _marks = new(ReferenceEqualityComparer.Instance);

        public NewOnlyMemory Memory { get; } = memory;
        public bool RecheckAll { get; } = recheckAll;
        public string Rules { get; init; } = string.Empty;
        public string PipelineKey { get; init; } = string.Empty;

        /// <summary>A preview that only counts: no LLM is asked and nothing is remembered.</summary>
        public bool CountOnly { get; init; }

        /// <summary>The folder is filtered file by file as it is read; everything else in one go afterwards.</summary>
        public bool Applied { get; private set; }
        public int KnownCount { get; private set; }

        public bool RulesChanged => !RecheckAll && Memory.Items.Count > 0 && Memory.Rules is not null && Memory.Rules != Rules;

        public NewOnlyMark? MarkOf(Dictionary<string, object?> fields) => _marks.GetValueOrDefault(fields);

        /// <summary>Removes the known records from records[start..]. fileNames are the input files a record's "source" may name.</summary>
        public void Filter(List<Dictionary<string, object?>> records, int start, IReadOnlySet<string> fileNames)
        {
            Applied = true;
            var batch = records.GetRange(start, records.Count - start);
            var sources = batch.Select(f => SourceOf(f).Normalize(NormalizationForm.FormC)).Where(s => s.Length > 0)
                .GroupBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var candidates = batch.Select((fields, i) =>
            {
                var source = SourceOf(fields).Normalize(NormalizationForm.FormC);
                // "source" the reader added says where a record was found, not what it is: a row number or a file name.
                var fromReader = fileNames.Contains(source) || fields.ContainsKey("_row") && ExcelSourceRegex().IsMatch(source);
                var hash = ContentHash(fields, fromReader);
                var named = !string.IsNullOrWhiteSpace(keyField) && fields.TryGetValue(keyField.Trim(), out var value)
                    ? RecordTemplateRenderer.FormatValue(value).Trim().Normalize(NormalizationForm.FormC) : string.Empty;
                var isFile = fileNames.Contains(source) && sources[source] == 1 && !fields.ContainsKey("_row")
                    && (fields.ContainsKey("content") && fields.ContainsKey("sizeBytes") || Path.GetExtension(source).ToLowerInvariant() is not (".csv" or ".tsv" or ".xlsx" or ".xlsm"));
                var key = named.Length > 0 ? "k:" + named : isFile ? "s:" + source : "h:" + hash;
                return (fields, i, key, hash);
            }).ToList();

            // Records under one key are told apart by their order of content, so sorting the input differently changes nothing.
            var marks = new NewOnlyMark[candidates.Count];
            foreach (var c in candidates.OrderBy(c => c.key, StringComparer.Ordinal).ThenBy(c => c.hash, StringComparer.Ordinal))
            {
                var n = _seen[c.key] = _seen.GetValueOrDefault(c.key) + 1;
                var key = n == 1 ? c.key : $"{c.key}#{n}";
                var stored = Memory.Items.GetValueOrDefault(key);
                marks[c.i] = new NewOnlyMark(key, c.hash, stored?.ContentHash == c.hash, stored is not null && stored.ContentHash != c.hash);
            }

            records.RemoveRange(start, records.Count - start);
            for (var i = 0; i < batch.Count; i++)
            {
                if (marks[i].Known && !RecheckAll)
                {
                    KnownCount++;
                    continue;
                }

                _marks[batch[i]] = marks[i];
                records.Add(batch[i]);
            }
        }

        private static string SourceOf(Dictionary<string, object?> fields) =>
            fields.TryGetValue("source", out var value) ? RecordTemplateRenderer.FormatValue(value) : string.Empty;

        internal static string ContentHash(Dictionary<string, object?> fields, bool sourceFromReader)
        {
            var text = new StringBuilder();
            foreach (var (name, value) in fields.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (name.StartsWith('_') || name.Equals("sizeBytes", StringComparison.OrdinalIgnoreCase)
                    || sourceFromReader && name.Equals("source", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                text.Append(JsonSerializer.Serialize(name.ToLowerInvariant(), HashJson)).Append(':').Append(JsonSerializer.Serialize(NormalizeLineEndings(value), HashJson)).Append('\n');
            }

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
        }

        private static object? NormalizeLineEndings(object? value) => value switch
        {
            string s => s.ReplaceLineEndings("\n"),
            JsonElement el => NormalizeJsonElement(el),
            JsonNode node => NormalizeJsonNode(node),
            _ => value
        };

        private static object? NormalizeJsonElement(JsonElement el) => el.ValueKind switch
        {
            JsonValueKind.String => el.GetString()?.ReplaceLineEndings("\n"),
            JsonValueKind.Object or JsonValueKind.Array => NormalizeJsonNode(JsonNode.Parse(el.GetRawText())!),
            _ => el
        };

        private static JsonNode? NormalizeJsonNode(JsonNode? node) => node switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) => JsonValue.Create(s.ReplaceLineEndings("\n")),
            JsonObject obj => new JsonObject(obj.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, NormalizeJsonNode(kv.Value)))),
            JsonArray arr => new JsonArray(arr.Select(NormalizeJsonNode).ToArray()),
            _ => node?.DeepClone()
        };

        [GeneratedRegex(@"#.*!\d+$")]
        private static partial Regex ExcelSourceRegex();
    }

    internal static string ComputeNewOnlyContentHash(Dictionary<string, object?> fields, bool sourceFromReader) =>
        NewOnlyPass.ContentHash(fields, sourceFromReader);

    private static HashSet<string> InputFileNames(string? folder, IEnumerable<string> files)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            names.Add(Path.GetFileName(file).Normalize(NormalizationForm.FormC));
            names.Add(file.Normalize(NormalizationForm.FormC));
            if (folder is not null) names.Add(Path.GetRelativePath(folder, file).Replace('\\', '/').Normalize(NormalizationForm.FormC));
        }

        return names;
    }

    /// <summary>The memory to run with, or null when this run judges everything and remembers nothing.</summary>
    private NewOnlyPass? OpenNewOnlyPass(PipelineDefinition pipeline, StoredPipelineDocument? stored, PipelineRunRequest request, string mode, List<PipelineLogEntry> logs)
    {
        if (pipeline.Input?.NewOnly is not { Enabled: true } config) return null;
        var reason = mode != "live" ? "a Mock run"
            : request.DryRun ? "a dry run"
            : request.Trial ? "a trial"
            : IsOneOff(request, pipeline) ? "files handed over once"
            : request.SelectedRecordIds is { Count: > 0 } ? "selected records"
            : request.PreloadedRecords is { Count: > 0 } ? "records read beforehand"
            : stored is null ? "a pipeline that is not saved"
            : null;
        if (reason is not null)
        {
            logs.Add(Log("info", "input", $"New-only is not applied to {reason}: every record is judged and none is remembered."));
            return null;
        }

        return new NewOnlyPass(NewOnly.Load(stored!.PipelineKey), config.KeyField, request.RecheckAll)
        {
            PipelineKey = stored.PipelineKey,
            Rules = RulesFingerprint(pipeline, request.Profile)
        };
    }

    /// <summary>How many records a run would judge now, without asking any AI. For the question before a long run.</summary>
    public async Task<PipelinePreprocessResult> PreviewNewOnlyAsync(PipelineDefinition pipeline, string pipelineKey, CancellationToken cancellationToken = default)
    {
        var doc = _pipelineStore.GetPipeline(pipelineKey) ?? throw new FileNotFoundException($"Pipeline not found: {pipelineKey}");
        var pass = new NewOnlyPass(NewOnly.Load(doc.PipelineKey), pipeline.Input?.NewOnly?.KeyField, recheckAll: false) { PipelineKey = doc.PipelineKey, CountOnly = true };
        return await PreprocessCoreAsync(pipeline, null, cancellationToken, "live", doc.PipelineKey, null, null, pass);
    }

    /// <summary>
    /// Remembers the records that were judged, once the run is saved. A failed one is judged again next time, and so is
    /// everything in a run that was stopped: its records reached neither the steps that follow nor the review inbox.
    /// </summary>
    private void Remember(NewOnlyPass pass, PipelineRunResult result)
    {
        NewOnly.Update(pass.PipelineKey, memory =>
        {
            var now = DateTimeOffset.Now;
            if (memory.Items.Count == 0 || pass.RecheckAll) memory.Rules = pass.Rules;
            memory.LastRunAt = now;
            foreach (var record in result.Records)
            {
                if (pass.MarkOf(record.Fields) is not { } mark) continue;
                if (record.Status == "ok")
                {
                    memory.Items[mark.Key] = new NewOnlyItem { ContentHash = mark.Hash, At = now, RunId = result.RunId, Route = record.Execution?.Route ?? record.BranchId };
                }
                else if (memory.Items.GetValueOrDefault(mark.Key)?.ContentHash == mark.Hash)
                {
                    memory.Items.Remove(mark.Key);
                }
            }
        });
    }

    /// <summary>The counts of a run, and the mark on records judged again because their content changed.</summary>
    private void ReportNewOnly(NewOnlyPass pass, PipelineRunResult result, IReadOnlyDictionary<string, DecisionProfile> profiles)
    {
        var used = new Dictionary<string, DecisionProfile>(profiles, StringComparer.OrdinalIgnoreCase);
        foreach (var key in result.Records.SelectMany(r => r.ChainedResults).Select(c => c.TargetProfileKey).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!used.ContainsKey(key) && _profileStore.GetProfile(key) is { } doc) used[key] = doc.Profile;
        }

        var info = new PipelineNewOnlyRun { KnownCount = pass.KnownCount, RulesChanged = pass.RulesChanged, RecheckAll = pass.RecheckAll };
        foreach (var record in result.Records)
        {
            if (pass.MarkOf(record.Fields) is { } mark)
            {
                if (mark.Changed) { info.ChangedCount++; record.Changed = true; }
                else if (!mark.Known) info.NewCount++;
            }

            if (record.Status == "error" || WaitsForPerson(record, used)) info.SeenCount++;
        }

        result.NewOnly = info;
    }

    /// <summary>Everything that decides a result. Labels, colors and memos do not.</summary>
    private string RulesFingerprint(PipelineDefinition pipeline, DecisionProfile? draft = null)
    {
        var keys = new[] { pipeline.ProfileKey }
            .Concat((pipeline.Branches ?? []).Where(b => b.Enabled).Select(b => b.ProfileKey))
            .Concat(PortablePipelineWalker.AllActions(pipeline).Where(a => a.Enabled).Select(a => a.TargetProfileKey))
            .Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase);
        var profiles = keys.Select(key =>
        {
            var p = draft is not null && string.Equals(key, pipeline.ProfileKey, StringComparison.OrdinalIgnoreCase) ? draft : _profileStore.GetProfile(key)?.Profile;
            if (p is null) return (object)new { key };
            var questions = JsonSerializer.SerializeToNode(p.Questions, HashJson)!.AsArray();
            foreach (var q in questions.OfType<JsonObject>()) { q.Remove("note"); q.Remove("explainedBy"); q.Remove("label"); }
            return new
            {
                key,
                questions,
                routes = p.Routes.Select(r => new { r.Id, r.Condition, r.AgentAction }),
                p.Threshold, p.WarnBand, p.Model, p.PrimaryQuestion, p.ContextKind, p.InputSchema,
                escalation = p.Escalation is { } e ? new { e.Model, e.Condition } : null
            };
        }).ToList();
        var pre = pipeline.Preprocess;
        var llm = pre?.Llm is { Enabled: true } l ? new { l.Engine, l.Model, l.Prompt, l.SystemPrompt, l.OutputSchema, l.OutputField } : null;
        var json = JsonSerializer.Serialize(new
        {
            profiles,
            script = pre is { Enabled: true } || string.Equals(pipeline.Input?.SourceType, "script", StringComparison.OrdinalIgnoreCase)
                ? ResolveScriptText(pre?.Script, pre?.ScriptFile)?.ReplaceLineEndings("\n") : null,
            llm,
            pre?.ContextKind,
            pre?.ContextTemplate,
            branches = (pipeline.Branches ?? []).Where(b => b.Enabled).Select(b => new { b.Id, b.Condition, b.ProfileKey, b.ContextKind, b.ContextTemplate })
        }, HashJson);
        if (pipeline.Input?.SplitLong == true) json += "splitLong"; // Off adds nothing, so what is remembered already stays valid.
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant()[..16];
    }

    public PipelineNewOnlyStatus NewOnlyStatus(string pipelineKey)
    {
        var doc = _pipelineStore.GetPipeline(pipelineKey) ?? throw new FileNotFoundException($"Pipeline not found: {pipelineKey}");
        var memory = NewOnly.Load(doc.PipelineKey);
        var status = new PipelineNewOnlyStatus
        {
            Enabled = doc.Pipeline.Input?.NewOnly?.Enabled == true,
            Remembered = memory.Items.Count,
            LastRunAt = memory.LastRunAt,
            RulesChanged = memory.Items.Count > 0 && memory.Rules is not null && memory.Rules != RulesFingerprint(doc.Pipeline),
            MaxRecords = Math.Clamp(doc.Pipeline.Input?.MaxRecords is > 0 and var max ? max : 500, 1, 5000)
        };

        var today = DateTime.Now.Date;
        var runs = _runStore.ListSummaries(doc.PipelineKey, PipelineRunStore.MaxRuns)
            .Where(r => r.Mode == "live" && !r.OneOff && r.NewOnly is { RecheckAll: false }
                && r.Timestamp.LocalDateTime.Date > today.AddDays(-NewOnlyChartDays))
            .GroupBy(r => r.Timestamp.LocalDateTime.Date)
            .ToDictionary(g => g.Key, g => (Arrived: g.Sum(r => r.NewOnly!.NewCount + r.NewOnly.ChangedCount), Seen: g.Sum(r => r.NewOnly!.SeenCount)));
        for (var day = runs.Count > 0 ? runs.Keys.Min() : today.AddDays(1); day <= today; day = day.AddDays(1))
        {
            var (arrived, seen) = runs.GetValueOrDefault(day);
            status.Days.Add(new PipelineNewOnlyDay { Date = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), Arrived = arrived, Seen = seen });
        }

        return status;
    }

    /// <summary>"Start from what is new": the changed way of judging is accepted without judging the old records again.</summary>
    public void AcceptNewOnlyRules(string pipelineKey)
    {
        var doc = _pipelineStore.GetPipeline(pipelineKey) ?? throw new FileNotFoundException($"Pipeline not found: {pipelineKey}");
        var rules = RulesFingerprint(doc.Pipeline);
        NewOnly.Update(doc.PipelineKey, memory => memory.Rules = rules);
    }
}
