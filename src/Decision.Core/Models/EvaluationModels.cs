using System.Text.Json.Serialization;

namespace Decision.Core.Models;

public sealed class DecisionAnswerDto
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("probability")]
    public double? Probability { get; set; }

    [JsonPropertyName("value")]
    public string? Value { get; set; }

    [JsonPropertyName("level")]
    public string? Level { get; set; }

    [JsonPropertyName("score")]
    public double? Score { get; set; }

    [JsonPropertyName("confidence")]
    public double? Confidence { get; set; }

    [JsonPropertyName("tied")]
    public bool Tied { get; set; }

    [JsonPropertyName("probabilities")]
    public Dictionary<string, double>? Probabilities { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }
}

public sealed class DecisionExecutionRequest
{
    [JsonPropertyName("contextKind")]
    public string ContextKind { get; set; } = "text";

    [JsonPropertyName("contextText")]
    public string ContextText { get; set; } = string.Empty;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "live";

    [JsonPropertyName("thresholdOverride")]
    public double? ThresholdOverride { get; set; }

    [JsonPropertyName("modelOverride")]
    public string? ModelOverride { get; set; }

    [JsonPropertyName("mockAnswers")]
    public List<DecisionAnswerDto>? MockAnswers { get; set; }

    [JsonPropertyName("mockEscalationAnswers")]
    public List<DecisionAnswerDto>? MockEscalationAnswers { get; set; }

    /// <summary>An input longer than this many characters is judged in parts (input.splitLong of a pipeline).</summary>
    [JsonIgnore]
    public int? SplitAt { get; set; }
}

public sealed class DecisionEscalationInfo
{
    /// <summary>True when the second model answered and its answers decided the route.</summary>
    [JsonPropertyName("escalated")]
    public bool Escalated { get; set; }

    [JsonPropertyName("initialModel")]
    public string? InitialModel { get; set; }

    [JsonPropertyName("initialRoute")]
    public string InitialRoute { get; set; } = string.Empty;

    [JsonPropertyName("initialAnswers")]
    public List<DecisionAnswerDto> InitialAnswers { get; set; } = [];

    /// <summary>Decision confidence of the first answers (what the escalation rule and calibration read).</summary>
    [JsonPropertyName("initialDecisionConfidence")]
    public double? InitialDecisionConfidence { get; set; }

    [JsonPropertyName("initialLatencyMs")]
    public long InitialLatencyMs { get; set; }

    [JsonPropertyName("escalationModel")]
    public string? EscalationModel { get; set; }

    /// <summary>Set when the escalation call failed; the first answers were kept.</summary>
    [JsonPropertyName("errorMessage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorMessage { get; set; }
}

public sealed class DecisionExecutionResult
{
    [JsonPropertyName("profileKey")]
    public string ProfileKey { get; set; } = string.Empty;

    [JsonPropertyName("profileId")]
    public string ProfileId { get; set; } = string.Empty;

    /// <summary>Version of the profile that judged the input (see DefinitionVersionStore).</summary>
    [JsonPropertyName("profileHash")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileHash { get; set; }

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "live";

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("latencyMs")]
    public long LatencyMs { get; set; }

    [JsonPropertyName("route")]
    public string Route { get; set; } = string.Empty;

    [JsonPropertyName("routeLabel")]
    public string RouteLabel { get; set; } = string.Empty;

    [JsonPropertyName("routeColor")]
    public string RouteColor { get; set; } = "info";

    /// <summary>The chosen route's description: the action written for people and agents.</summary>
    [JsonPropertyName("routeDescription")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RouteDescription { get; set; }

    /// <summary>
    /// What the calling agent should do next: proceed, ask_human or stop. From the route's agentAction,
    /// or the profile's onErrorAction (default stop) when the judgement failed. Null when the route sets none.
    /// </summary>
    [JsonPropertyName("agentAction")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentAction { get; set; }

    [JsonPropertyName("primaryQuestion")]
    public string? PrimaryQuestion { get; set; }

    [JsonPropertyName("primaryProbability")]
    public double? PrimaryProbability { get; set; }

    [JsonPropertyName("threshold")]
    public double Threshold { get; set; }

    [JsonPropertyName("warnThreshold")]
    public double WarnThreshold { get; set; }

    [JsonPropertyName("answers")]
    public List<DecisionAnswerDto> Answers { get; set; } = [];

    /// <summary>Certainty of the decision: the lowest confidence among the answers the routes read (0..1).</summary>
    [JsonPropertyName("decisionConfidence")]
    public double? DecisionConfidence { get; set; }

    /// <summary>Values of the input paths the routes read (so a gate preview can re-route without the input text).</summary>
    [JsonPropertyName("inputValues")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, System.Text.Json.JsonElement>? InputValues { get; set; }

    /// <summary>Present when the profile has an escalation rule and it fired.</summary>
    [JsonPropertyName("escalation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DecisionEscalationInfo? Escalation { get; set; }

    /// <summary>In how many parts a long input was judged. Null when it was judged at once.</summary>
    [JsonPropertyName("partCount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PartCount { get; set; }

    /// <summary>How the input was read (text or json) after applying the profile's contextKind.</summary>
    [JsonPropertyName("contextKind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContextKind { get; set; }

    /// <summary>Problems with the input: wrong format for the profile, or mismatches with its inputSchema. The judgement still ran.</summary>
    [JsonPropertyName("inputWarnings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? InputWarnings { get; set; }

    /// <summary>The fields that do not match the inputSchema, one by one, for screens that word them in their own language.</summary>
    [JsonPropertyName("inputProblems")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<InputProblem>? InputProblems { get; set; }

    [JsonPropertyName("errorKind")]
    public string? ErrorKind { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("retryAfterMs")]
    public int? RetryAfterMs { get; set; }
}

public sealed class DecisionTestCaseResult
{
    [JsonPropertyName("caseId")]
    public string CaseId { get; set; } = string.Empty;

    [JsonPropertyName("caseName")]
    public string CaseName { get; set; } = string.Empty;

    [JsonPropertyName("expectedRoute")]
    public string ExpectedRoute { get; set; } = string.Empty;

    [JsonPropertyName("actualRoute")]
    public string ActualRoute { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = "pass";

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("execution")]
    public DecisionExecutionResult Execution { get; set; } = new();
}

public sealed class DecisionTestSuiteResult
{
    [JsonPropertyName("profileKey")]
    public string ProfileKey { get; set; } = string.Empty;

    [JsonPropertyName("profileId")]
    public string ProfileId { get; set; } = string.Empty;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("threshold")]
    public double Threshold { get; set; }

    [JsonPropertyName("passed")]
    public int Passed { get; set; }

    [JsonPropertyName("warned")]
    public int Warned { get; set; }

    [JsonPropertyName("failed")]
    public int Failed { get; set; }

    [JsonPropertyName("errors")]
    public int Errors { get; set; }

    [JsonPropertyName("cases")]
    public List<DecisionTestCaseResult> Cases { get; set; } = [];

    /// <summary>How accuracy changes when only the most confident cases are automated.</summary>
    [JsonPropertyName("calibration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DecisionCalibrationReport? Calibration { get; set; }
}

public sealed class DecisionCalibrationPoint
{
    /// <summary>Share of cases automated (0..1): the top-k most confident cases.</summary>
    [JsonPropertyName("coverage")]
    public double Coverage { get; set; }

    /// <summary>Share of correct routes among those automated cases.</summary>
    [JsonPropertyName("accuracy")]
    public double Accuracy { get; set; }

    /// <summary>Confidence of the least confident automated case: automate when confidence ≥ this.</summary>
    [JsonPropertyName("cutoff")]
    public double Cutoff { get; set; }

    [JsonPropertyName("count")]
    public int Count { get; set; }
}

public sealed class DecisionCalibrationRecommendation
{
    [JsonPropertyName("targetAccuracy")]
    public double TargetAccuracy { get; set; }

    /// <summary>Lowest confidence that still keeps accuracy ≥ target; null when even the top case misses it.</summary>
    [JsonPropertyName("cutoff")]
    public double? Cutoff { get; set; }

    [JsonPropertyName("coverage")]
    public double Coverage { get; set; }

    [JsonPropertyName("accuracy")]
    public double Accuracy { get; set; }
}

public sealed class DecisionCalibrationReport
{
    /// <summary>Cases with a route and a confidence (errors excluded).</summary>
    [JsonPropertyName("sampleSize")]
    public int SampleSize { get; set; }

    [JsonPropertyName("overallAccuracy")]
    public double OverallAccuracy { get; set; }

    /// <summary>Accuracy among the most confident 80% (the "automate 80%" check).</summary>
    [JsonPropertyName("accuracyAtCoverage80")]
    public double? AccuracyAtCoverage80 { get; set; }

    [JsonPropertyName("points")]
    public List<DecisionCalibrationPoint> Points { get; set; } = [];

    [JsonPropertyName("recommendations")]
    public List<DecisionCalibrationRecommendation> Recommendations { get; set; } = [];

    /// <summary>Set when there are too few cases for the numbers to mean much.</summary>
    [JsonPropertyName("note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }
}

public sealed class FolderBatchRequest
{
    [JsonPropertyName("folderPath")]
    public string FolderPath { get; set; } = string.Empty;

    [JsonPropertyName("searchPattern")]
    public string SearchPattern { get; set; } = "*.txt;*.md;*.json;*.log;*.csv";

    [JsonPropertyName("excludePattern")]
    public string? ExcludePattern { get; set; } = Decision.Core.Engine.MacMetadataFiles.DefaultExcludePattern;

    [JsonPropertyName("includeSubdirectories")]
    public bool IncludeSubdirectories { get; set; }

    [JsonPropertyName("minSizeBytes")]
    public long? MinSizeBytes { get; set; }

    [JsonPropertyName("maxSizeBytes")]
    public long? MaxSizeBytes { get; set; }

    [JsonPropertyName("modifiedWithinHours")]
    public double? ModifiedWithinHours { get; set; }

    [JsonPropertyName("contentContains")]
    public string? ContentContains { get; set; }

    [JsonPropertyName("dryRun")]
    public bool DryRun { get; set; }

    [JsonPropertyName("maxFiles")]
    public int MaxFiles { get; set; } = 50;

    [JsonPropertyName("maxCharsPerFile")]
    public int MaxCharsPerFile { get; set; } = 32000;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("thresholdOverride")]
    public double? ThresholdOverride { get; set; }
}

public sealed class FolderBatchItemResult
{
    [JsonPropertyName("relativePath")]
    public string RelativePath { get; set; } = string.Empty;

    [JsonPropertyName("fullPath")]
    public string FullPath { get; set; } = string.Empty;

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("lastModifiedUtc")]
    public DateTimeOffset? LastModifiedUtc { get; set; }

    [JsonPropertyName("contextKind")]
    public string ContextKind { get; set; } = "text";

    [JsonPropertyName("contextPreview")]
    public string ContextPreview { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = "ok";

    [JsonPropertyName("truncated")]
    public bool Truncated { get; set; }

    [JsonPropertyName("skipReason")]
    public string? SkipReason { get; set; }

    [JsonPropertyName("execution")]
    public DecisionExecutionResult? Execution { get; set; }
}

public sealed class FolderBatchResult
{
    [JsonPropertyName("profileKey")]
    public string ProfileKey { get; set; } = string.Empty;

    [JsonPropertyName("profileId")]
    public string ProfileId { get; set; } = string.Empty;

    [JsonPropertyName("folderPath")]
    public string FolderPath { get; set; } = string.Empty;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("dryRun")]
    public bool DryRun { get; set; }

    [JsonPropertyName("threshold")]
    public double Threshold { get; set; }

    [JsonPropertyName("totalMatchedFiles")]
    public int TotalMatchedFiles { get; set; }

    [JsonPropertyName("filteredOutCount")]
    public int FilteredOutCount { get; set; }

    [JsonPropertyName("processedCount")]
    public int ProcessedCount { get; set; }

    [JsonPropertyName("skippedCount")]
    public int SkippedCount { get; set; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; set; }

    [JsonPropertyName("routeCounts")]
    public Dictionary<string, int> RouteCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("items")]
    public List<FolderBatchItemResult> Items { get; set; } = [];

    [JsonPropertyName("warnings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Warnings { get; set; }
}

public sealed class DecisionModelSummary
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("isDefault")]
    public bool IsDefault { get; set; }

    [JsonPropertyName("supportsRefusals")]
    public bool SupportsRefusals { get; set; }
}
