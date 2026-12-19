using System.Text.Json.Serialization;

namespace Decision.Core.Models;

public sealed class PipelineDefinition
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("profileKey")]
    public string ProfileKey { get; set; } = string.Empty;

    /// <summary>
    /// Optional deterministic branches evaluated right after Step 2 (preprocess) without calling any AI model.
    /// When non-empty, each record takes the first enabled branch whose condition matches.
    /// Each branch may target its own decision profile or leave profileKey empty to skip AI completely.
    /// </summary>
    [JsonPropertyName("branches")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PipelineBranchDef>? Branches { get; set; }

    [JsonIgnore]
    public bool HasBranches => Branches is { Count: > 0 };

    [JsonPropertyName("input")]
    public PipelineInputConfig Input { get; set; } = new();

    [JsonPropertyName("preprocess")]
    public PipelinePreprocessConfig Preprocess { get; set; } = new();

    [JsonPropertyName("postActions")]
    public List<PipelinePostActionDef> PostActions { get; set; } = [];

    [JsonPropertyName("tableConfig")]
    public PipelineTableConfig TableConfig { get; set; } = new();

    [JsonPropertyName("schedule")]
    public PipelineScheduleConfig Schedule { get; set; } = new();

    /// <summary>
    /// How many records are judged at the same time (the decision step and chained profiles).
    /// Null uses <see cref="PipelineConcurrency.Default"/>; values are clamped to 1..<see cref="PipelineConcurrency.Max"/>.
    /// </summary>
    [JsonPropertyName("concurrency")]
    public int? Concurrency { get; set; }

    /// <summary>Free-text memos for the input, preprocess, decision and post-process steps. Never sent to a model.</summary>
    [JsonPropertyName("stepNotes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PipelineStepNotes? StepNotes { get; set; }
}

/// <summary>Memos people leave on the pipeline's fixed steps. Display only: the run ignores them.</summary>
public sealed class PipelineStepNotes
{
    [JsonPropertyName("input")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Input { get; set; }

    [JsonPropertyName("preprocess")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Preprocess { get; set; }

    [JsonPropertyName("decision")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Decision { get; set; }

    [JsonPropertyName("post")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Post { get; set; }
}

/// <summary>Bounds for judging pipeline records in parallel.</summary>
public static class PipelineConcurrency
{
    public const int Default = 4;
    public const int Max = 64;

    public static int Resolve(int? value) => Math.Clamp(value ?? Default, 1, Max);
}

public sealed class PipelineInputConfig
{
    [JsonPropertyName("sourceType")]
    public string SourceType { get; set; } = "folder";

    [JsonPropertyName("folderPath")]
    public string FolderPath { get; set; } = string.Empty;

    [JsonPropertyName("filePaths")]
    public List<string> FilePaths { get; set; } = [];

    [JsonPropertyName("previousRunId")]
    public string? PreviousRunId { get; set; }

    [JsonPropertyName("previousRouteFilter")]
    public string? PreviousRouteFilter { get; set; }

    [JsonPropertyName("searchPattern")]
    public string SearchPattern { get; set; } = "*.txt;*.md;*.json;*.log;*.csv";

    [JsonPropertyName("excludePattern")]
    public string? ExcludePattern { get; set; } = "*.bak;*.tmp;node_modules;bin;obj;.git";

    [JsonPropertyName("includeSubdirectories")]
    public bool IncludeSubdirectories { get; set; }

    [JsonPropertyName("expandStructuredFiles")]
    public bool ExpandStructuredFiles { get; set; } = true;

    [JsonPropertyName("minSizeBytes")]
    public long? MinSizeBytes { get; set; }

    [JsonPropertyName("maxSizeBytes")]
    public long? MaxSizeBytes { get; set; } = 5L * 1024 * 1024;

    [JsonPropertyName("modifiedWithinHours")]
    public double? ModifiedWithinHours { get; set; }

    [JsonPropertyName("contentContains")]
    public string? ContentContains { get; set; }

    [JsonPropertyName("maxRecords")]
    public int MaxRecords { get; set; } = 500;

    [JsonPropertyName("maxCharsPerRecord")]
    public int MaxCharsPerRecord { get; set; } = 32000;
}

public sealed class PipelinePreprocessConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("engine")]
    public string Engine { get; set; } = "powershell";

    [JsonPropertyName("script")]
    public string Script { get; set; } = string.Empty;

    [JsonPropertyName("scriptFile")]
    public string? ScriptFile { get; set; }

    [JsonPropertyName("timeoutSec")]
    public int TimeoutSec { get; set; } = 60;

    [JsonPropertyName("contextKind")]
    public string ContextKind { get; set; } = "text";

    [JsonPropertyName("contextTemplate")]
    public string ContextTemplate { get; set; } = string.Empty;
}

public sealed class PipelinePostActionDef
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("trigger")]
    public string Trigger { get; set; } = "route";

    [JsonPropertyName("routeId")]
    public string? RouteId { get; set; }

    [JsonPropertyName("actionType")]
    public string ActionType { get; set; } = "none";

    [JsonPropertyName("executionMode")]
    public string ExecutionMode { get; set; } = "batch";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("requireConfirmation")]
    public bool RequireConfirmation { get; set; } = true;

    [JsonPropertyName("targetProfileKey")]
    public string? TargetProfileKey { get; set; }

    [JsonPropertyName("contextTemplate")]
    public string? ContextTemplate { get; set; }

    [JsonPropertyName("scriptEngine")]
    public string ScriptEngine { get; set; } = "powershell";

    [JsonPropertyName("script")]
    public string? Script { get; set; }

    [JsonPropertyName("scriptFile")]
    public string? ScriptFile { get; set; }

    [JsonPropertyName("timeoutSec")]
    public int TimeoutSec { get; set; } = 60;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>Free-text memo shown on the flow. Display only: never run or sent to a model.</summary>
    [JsonPropertyName("note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }

    [JsonPropertyName("postActions")]
    public List<PipelinePostActionDef> PostActions { get; set; } = [];
}

public sealed class PipelineBranchDef
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("color")]
    public string Color { get; set; } = "info";

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    /// <summary>Free-text memo shown on the flow. Display only: never run or sent to a model.</summary>
    [JsonPropertyName("note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Deterministic condition evaluated against the preprocessed record fields (and JSON context if applicable).
    /// Supports input dot-paths, numeric/string operators, nested all/any, and isDefault. Never calls a model.
    /// </summary>
    [JsonPropertyName("condition")]
    public DecisionRouteCondition Condition { get; set; } = new();

    /// <summary>
    /// Decision profile for records matched by this branch.
    /// Leave null or empty to skip AI judgement completely and flow directly into this branch's postActions.
    /// </summary>
    [JsonPropertyName("profileKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileKey { get; set; }

    /// <summary>Optional contextKind override ("text" | "json") for this branch's profile.</summary>
    [JsonPropertyName("contextKind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContextKind { get; set; }

    /// <summary>Optional {{field}} template override for this branch's profile.</summary>
    [JsonPropertyName("contextTemplate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContextTemplate { get; set; }

    [JsonPropertyName("postActions")]
    public List<PipelinePostActionDef> PostActions { get; set; } = [];

    [JsonIgnore]
    public bool SkipsAi => string.IsNullOrWhiteSpace(ProfileKey);
}

public sealed class PipelineTableConfig
{
    [JsonPropertyName("hiddenColumns")]
    public List<string> HiddenColumns { get; set; } = [];

    [JsonPropertyName("columnOrder")]
    public List<string> ColumnOrder { get; set; } = [];
}

public sealed class PipelineScheduleConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("intervalMinutes")]
    public int IntervalMinutes { get; set; } = 60;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("allowAutoScripts")]
    public bool AllowAutoScripts { get; set; }
}

public sealed class StoredPipelineDocument
{
    [JsonPropertyName("pipelineKey")]
    public string PipelineKey { get; set; } = string.Empty;

    [JsonPropertyName("folderPath")]
    public string FolderPath { get; set; } = string.Empty;

    [JsonPropertyName("pipeline")]
    public PipelineDefinition Pipeline { get; set; } = new();
}

public sealed class PipelineRecord
{
    [JsonPropertyName("recordId")]
    public string RecordId { get; set; } = string.Empty;

    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    [JsonPropertyName("fields")]
    public Dictionary<string, object?> Fields { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("contextKind")]
    public string ContextKind { get; set; } = "text";

    [JsonPropertyName("contextText")]
    public string ContextText { get; set; } = string.Empty;

    [JsonPropertyName("contextPreview")]
    public string ContextPreview { get; set; } = string.Empty;

    [JsonPropertyName("truncated")]
    public bool Truncated { get; set; }

    [JsonPropertyName("branchId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchId { get; set; }

    [JsonPropertyName("branchLabel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchLabel { get; set; }

    [JsonPropertyName("branchColor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchColor { get; set; }

    [JsonPropertyName("branchProfileKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchProfileKey { get; set; }

    [JsonPropertyName("branchSkippedAi")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? BranchSkippedAi { get; set; }
}

public sealed class PipelineLogEntry
{
    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;

    [JsonPropertyName("level")]
    public string Level { get; set; } = "info";

    [JsonPropertyName("stage")]
    public string Stage { get; set; } = "input";

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}

public sealed class PipelinePreprocessResult
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("recordCount")]
    public int RecordCount { get; set; }

    [JsonPropertyName("columns")]
    public List<string> Columns { get; set; } = [];

    [JsonPropertyName("records")]
    public List<PipelineRecord> Records { get; set; } = [];

    [JsonPropertyName("logs")]
    public List<PipelineLogEntry> Logs { get; set; } = [];

    [JsonPropertyName("durationMs")]
    public long DurationMs { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("filteredOutCount")]
    public int FilteredOutCount { get; set; }

    [JsonPropertyName("skippedCount")]
    public int SkippedCount { get; set; }
}

public sealed class PipelineChainedResult
{
    [JsonPropertyName("actionId")]
    public string ActionId { get; set; } = string.Empty;

    [JsonPropertyName("targetProfileKey")]
    public string TargetProfileKey { get; set; } = string.Empty;

    [JsonPropertyName("targetProfileName")]
    public string? TargetProfileName { get; set; }

    [JsonPropertyName("execution")]
    public DecisionExecutionResult Execution { get; set; } = new();
}

public sealed class PipelineRecordResult
{
    [JsonPropertyName("recordId")]
    public string RecordId { get; set; } = string.Empty;

    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    [JsonPropertyName("fields")]
    public Dictionary<string, object?> Fields { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("contextKind")]
    public string ContextKind { get; set; } = "text";

    [JsonPropertyName("contextText")]
    public string ContextText { get; set; } = string.Empty;

    [JsonPropertyName("contextPreview")]
    public string ContextPreview { get; set; } = string.Empty;

    [JsonPropertyName("truncated")]
    public bool Truncated { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = "ok";

    [JsonPropertyName("note")]
    public string? Note { get; set; }

    [JsonPropertyName("branchId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchId { get; set; }

    [JsonPropertyName("branchLabel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchLabel { get; set; }

    [JsonPropertyName("branchColor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchColor { get; set; }

    [JsonPropertyName("profileKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileKey { get; set; }

    [JsonPropertyName("skippedAi")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SkippedAi { get; set; }

    [JsonPropertyName("execution")]
    public DecisionExecutionResult? Execution { get; set; }

    [JsonPropertyName("chainedResults")]
    public List<PipelineChainedResult> ChainedResults { get; set; } = [];
}

public sealed class PipelinePostActionRunResult
{
    [JsonPropertyName("actionId")]
    public string ActionId { get; set; } = string.Empty;

    [JsonPropertyName("branchId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchId { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("trigger")]
    public string Trigger { get; set; } = "route";

    [JsonPropertyName("routeId")]
    public string? RouteId { get; set; }

    [JsonPropertyName("actionType")]
    public string ActionType { get; set; } = "none";

    [JsonPropertyName("executionMode")]
    public string ExecutionMode { get; set; } = "batch";

    [JsonPropertyName("targetRecordCount")]
    public int TargetRecordCount { get; set; }

    [JsonPropertyName("targetRecordIds")]
    public List<string> TargetRecordIds { get; set; } = [];

    [JsonPropertyName("status")]
    public string Status { get; set; } = "ok";

    [JsonPropertyName("exitCode")]
    public int? ExitCode { get; set; }

    [JsonPropertyName("durationMs")]
    public long DurationMs { get; set; }

    [JsonPropertyName("outputPreview")]
    public string? OutputPreview { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("scriptPreview")]
    public string? ScriptPreview { get; set; }

    [JsonPropertyName("targetProfileKey")]
    public string? TargetProfileKey { get; set; }

    [JsonPropertyName("logs")]
    public List<string> Logs { get; set; } = [];
}

public sealed class PipelineInlineFile
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("relativePath")]
    public string RelativePath { get; set; } = string.Empty;

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("lastModifiedMs")]
    public long? LastModifiedMs { get; set; }
}

public sealed class PipelineRunRequest
{
    [JsonPropertyName("pipelineKey")]
    public string? PipelineKey { get; set; }

    [JsonPropertyName("pipeline")]
    public PipelineDefinition? Pipeline { get; set; }

    [JsonPropertyName("profile")]
    public DecisionProfile? Profile { get; set; }

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("thresholdOverride")]
    public double? ThresholdOverride { get; set; }

    [JsonPropertyName("dryRun")]
    public bool DryRun { get; set; }

    [JsonPropertyName("autoRunPostActions")]
    public bool AutoRunPostActions { get; set; } = true;

    [JsonPropertyName("allowAutoScripts")]
    public bool AllowAutoScripts { get; set; }

    [JsonPropertyName("approvedActionIds")]
    public List<string>? ApprovedActionIds { get; set; }

    [JsonPropertyName("preloadedRecords")]
    public List<PipelineRecord>? PreloadedRecords { get; set; }

    [JsonPropertyName("selectedRecordIds")]
    public List<string>? SelectedRecordIds { get; set; }

    [JsonPropertyName("inlineFiles")]
    public List<PipelineInlineFile>? InlineFiles { get; set; }
}

public sealed class PipelineQuestionColumn
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("instructions")]
    public string Instructions { get; set; } = string.Empty;
}

public sealed class PipelineRunResult
{
    [JsonPropertyName("runId")]
    public string RunId { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;

    [JsonPropertyName("pipelineKey")]
    public string PipelineKey { get; set; } = string.Empty;

    [JsonPropertyName("pipelineName")]
    public string PipelineName { get; set; } = string.Empty;

    [JsonPropertyName("profileKey")]
    public string ProfileKey { get; set; } = string.Empty;

    [JsonPropertyName("profileId")]
    public string ProfileId { get; set; } = string.Empty;

    [JsonPropertyName("profileName")]
    public string ProfileName { get; set; } = string.Empty;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("dryRun")]
    public bool DryRun { get; set; }

    [JsonPropertyName("threshold")]
    public double Threshold { get; set; }

    /// <summary>How many records were judged at the same time in this run.</summary>
    [JsonPropertyName("concurrency")]
    public int Concurrency { get; set; } = 1;

    [JsonPropertyName("durationMs")]
    public long DurationMs { get; set; }

    [JsonPropertyName("columns")]
    public List<string> Columns { get; set; } = [];

    [JsonPropertyName("questionColumns")]
    public List<PipelineQuestionColumn> QuestionColumns { get; set; } = [];

    [JsonPropertyName("totalRecords")]
    public int TotalRecords { get; set; }

    [JsonPropertyName("processedCount")]
    public int ProcessedCount { get; set; }

    [JsonPropertyName("skippedCount")]
    public int SkippedCount { get; set; }

    [JsonPropertyName("filteredOutCount")]
    public int FilteredOutCount { get; set; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; set; }

    [JsonPropertyName("routeCounts")]
    public Dictionary<string, int> RouteCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("records")]
    public List<PipelineRecordResult> Records { get; set; } = [];

    [JsonPropertyName("postActionResults")]
    public List<PipelinePostActionRunResult> PostActionResults { get; set; } = [];

    [JsonPropertyName("logs")]
    public List<PipelineLogEntry> Logs { get; set; } = [];

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("hasBranches")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasBranches { get; set; }

    [JsonPropertyName("unmatchedCount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int UnmatchedCount { get; set; }

    [JsonPropertyName("branchSummaries")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PipelineBranchRunSummary>? BranchSummaries { get; set; }
}

public sealed class PipelineBranchRunSummary
{
    [JsonPropertyName("branchId")]
    public string BranchId { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("color")]
    public string Color { get; set; } = "info";

    [JsonPropertyName("profileKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileKey { get; set; }

    [JsonPropertyName("profileName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileName { get; set; }

    [JsonPropertyName("skippedAi")]
    public bool SkippedAi { get; set; }

    [JsonPropertyName("threshold")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Threshold { get; set; }

    [JsonPropertyName("recordCount")]
    public int RecordCount { get; set; }

    [JsonPropertyName("processedCount")]
    public int ProcessedCount { get; set; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; set; }

    [JsonPropertyName("routeCounts")]
    public Dictionary<string, int> RouteCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("questionColumns")]
    public List<PipelineQuestionColumn> QuestionColumns { get; set; } = [];
}

public sealed class PipelineRunSummary
{
    [JsonPropertyName("runId")]
    public string RunId { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; set; }

    [JsonPropertyName("pipelineKey")]
    public string PipelineKey { get; set; } = string.Empty;

    [JsonPropertyName("pipelineName")]
    public string PipelineName { get; set; } = string.Empty;

    [JsonPropertyName("profileKey")]
    public string ProfileKey { get; set; } = string.Empty;

    [JsonPropertyName("profileName")]
    public string ProfileName { get; set; } = string.Empty;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("totalRecords")]
    public int TotalRecords { get; set; }

    [JsonPropertyName("processedCount")]
    public int ProcessedCount { get; set; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; set; }

    [JsonPropertyName("routeCounts")]
    public Dictionary<string, int> RouteCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("durationMs")]
    public long DurationMs { get; set; }

    [JsonPropertyName("hasBranches")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasBranches { get; set; }

    [JsonPropertyName("branchCount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int BranchCount { get; set; }
}

public sealed class PipelineRecordRerunRequest
{
    [JsonPropertyName("profileKey")]
    public string ProfileKey { get; set; } = string.Empty;

    [JsonPropertyName("profile")]
    public DecisionProfile? Profile { get; set; }

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("thresholdOverride")]
    public double? ThresholdOverride { get; set; }

    [JsonPropertyName("contextTemplate")]
    public string? ContextTemplate { get; set; }

    [JsonPropertyName("contextKind")]
    public string? ContextKind { get; set; }

    /// <summary>Records judged at the same time; null uses the default.</summary>
    [JsonPropertyName("concurrency")]
    public int? Concurrency { get; set; }

    [JsonPropertyName("records")]
    public List<PipelineRecord> Records { get; set; } = [];
}

public sealed class PipelinePostActionExecuteRequest
{
    [JsonPropertyName("action")]
    public PipelinePostActionDef Action { get; set; } = new();

    [JsonPropertyName("records")]
    public List<PipelineRecordResult> Records { get; set; } = [];

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("thresholdOverride")]
    public double? ThresholdOverride { get; set; }

    [JsonPropertyName("pipelineKey")]
    public string? PipelineKey { get; set; }

    /// <summary>Records judged at the same time by a chained profile; null uses the default.</summary>
    [JsonPropertyName("concurrency")]
    public int? Concurrency { get; set; }

    [JsonPropertyName("runId")]
    public string? RunId { get; set; }

    [JsonPropertyName("parentActionId")]
    public string? ParentActionId { get; set; }

    [JsonPropertyName("branchId")]
    public string? BranchId { get; set; }
}

public sealed class PipelinePreprocessRequest
{
    [JsonPropertyName("pipeline")]
    public PipelineDefinition Pipeline { get; set; } = new();

    [JsonPropertyName("inlineFiles")]
    public List<PipelineInlineFile>? InlineFiles { get; set; }
}

public sealed class PipelineXlsxExportRequest
{
    [JsonPropertyName("run")]
    public PipelineRunResult Run { get; set; } = new();

    [JsonPropertyName("visibleColumns")]
    public List<string>? VisibleColumns { get; set; }
}
