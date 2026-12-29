using System.Text.Json.Serialization;

namespace Decision.Core.Models;

/// <summary>States of a review item or an approval in the inbox.</summary>
public static class ReviewStatus
{
    public const string Pending = "pending";
    /// <summary>Claimed by one caller whose follow-up steps are running. Never retried automatically.</summary>
    public const string Processing = "processing";
    public const string Resolved = "resolved";
    public const string Rejected = "rejected";
    public const string Failed = "failed";
    /// <summary>A newer run asked the same question about the same input.</summary>
    public const string Superseded = "superseded";
    /// <summary>A person already decided the same input judged by the same profile version.</summary>
    public const string Duplicate = "duplicate";
    /// <summary>A person took it out of the inbox without deciding. Nothing runs, and it can be put back.</summary>
    public const string Withdrawn = "withdrawn";

    public static bool IsOpen(string? status) => status is Pending or Processing or Failed;
    public static bool CanClaim(string? status) => status is Pending or Failed;
}

/// <summary>What a person decided about one record. The AI's own route stays on the execution.</summary>
public sealed class PipelineRecordReview
{
    /// <summary>The chained profile step whose route was reviewed; null for the main judgement.</summary>
    [JsonPropertyName("parentActionId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ParentActionId { get; set; }

    [JsonPropertyName("route")]
    public string Route { get; set; } = string.Empty;

    [JsonPropertyName("routeLabel")]
    public string RouteLabel { get; set; } = string.Empty;

    [JsonPropertyName("comment")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Comment { get; set; }

    [JsonPropertyName("reviewedAt")]
    public DateTimeOffset ReviewedAt { get; set; }
}

public sealed class ReviewRouteOption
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

    /// <summary>Post-actions that start when a person changes the route to this one.</summary>
    [JsonPropertyName("actions")]
    public List<ReviewActionInfo> Actions { get; set; } = [];
}

public sealed class ReviewActionInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("actionType")]
    public string ActionType { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    /// <summary>True when the step waits in the inbox for its own approval instead of starting right away.</summary>
    [JsonPropertyName("needsApproval")]
    public bool NeedsApproval { get; set; }
}

/// <summary>One record whose route asks for a person.</summary>
public sealed class ReviewItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>Position in the batch's records.</summary>
    [JsonPropertyName("recordIndex")]
    public int RecordIndex { get; set; }

    [JsonPropertyName("branchId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchId { get; set; }

    [JsonPropertyName("parentActionId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ParentActionId { get; set; }

    [JsonPropertyName("profileKey")]
    public string ProfileKey { get; set; } = string.Empty;

    [JsonPropertyName("profileName")]
    public string ProfileName { get; set; } = string.Empty;

    [JsonPropertyName("profileHash")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileHash { get; set; }

    /// <summary>Same pipeline, step, profile version and input give the same fingerprint.</summary>
    [JsonPropertyName("fingerprint")]
    public string Fingerprint { get; set; } = string.Empty;

    [JsonPropertyName("aiRoute")]
    public string AiRoute { get; set; } = string.Empty;

    [JsonPropertyName("aiRouteLabel")]
    public string AiRouteLabel { get; set; } = string.Empty;

    [JsonPropertyName("routes")]
    public List<ReviewRouteOption> Routes { get; set; } = [];

    [JsonPropertyName("status")]
    public string Status { get; set; } = ReviewStatus.Pending;

    [JsonPropertyName("finalRoute")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FinalRoute { get; set; }

    /// <summary>The status to go back to when a withdrawn entry is put back.</summary>
    [JsonPropertyName("withdrawnFrom")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WithdrawnFrom { get; set; }

    [JsonPropertyName("comment")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Comment { get; set; }

    [JsonPropertyName("resolvedAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ResolvedAt { get; set; }

    [JsonPropertyName("errorMessage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorMessage { get; set; }

    /// <summary>Post-actions that ran because of the decision.</summary>
    [JsonPropertyName("actionResults")]
    public List<PipelinePostActionRunResult> ActionResults { get; set; } = [];
}

/// <summary>One post-action that waits for a person before it runs.</summary>
public sealed class ReviewApproval
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("actionId")]
    public string ActionId { get; set; } = string.Empty;

    [JsonPropertyName("branchId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchId { get; set; }

    [JsonPropertyName("actionType")]
    public string ActionType { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    [JsonPropertyName("routeId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RouteId { get; set; }

    [JsonPropertyName("recordIndexes")]
    public List<int> RecordIndexes { get; set; } = [];

    /// <summary>The script or agent task the person is asked to approve.</summary>
    [JsonPropertyName("scriptPreview")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ScriptPreview { get; set; }

    /// <summary>Set when a 409 conflict refreshed <see cref="ScriptPreview"/>; requires an explicit matching preview on retry.</summary>
    [JsonPropertyName("scriptPreviewChanged")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ScriptPreviewChanged { get; set; }

    [JsonPropertyName("fingerprint")]
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>Set when the step was queued by a review decision, not by the run itself.</summary>
    [JsonPropertyName("fromReview")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FromReview { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = ReviewStatus.Pending;

    /// <summary>The status to go back to when a withdrawn entry is put back.</summary>
    [JsonPropertyName("withdrawnFrom")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WithdrawnFrom { get; set; }

    [JsonPropertyName("comment")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Comment { get; set; }

    [JsonPropertyName("resolvedAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ResolvedAt { get; set; }

    [JsonPropertyName("errorMessage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("actionResults")]
    public List<PipelinePostActionRunResult> ActionResults { get; set; } = [];
}

/// <summary>
/// Everything from one run that waits for a person. Self-contained: it holds its own copy of the records and of the
/// pipeline as it ran, so it outlives the run history and later edits of the definition.
/// </summary>
public sealed class ReviewBatch
{
    [JsonPropertyName("runId")]
    public string RunId { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; set; }

    [JsonPropertyName("pipelineKey")]
    public string PipelineKey { get; set; } = string.Empty;

    [JsonPropertyName("pipelineName")]
    public string PipelineName { get; set; } = string.Empty;

    [JsonPropertyName("pipelineHash")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PipelineHash { get; set; }

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("thresholdOverride")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ThresholdOverride { get; set; }

    [JsonPropertyName("pipeline")]
    public PipelineDefinition Pipeline { get; set; } = new();

    [JsonPropertyName("records")]
    public List<PipelineRecordResult> Records { get; set; } = [];

    [JsonPropertyName("items")]
    public List<ReviewItem> Items { get; set; } = [];

    [JsonPropertyName("approvals")]
    public List<ReviewApproval> Approvals { get; set; } = [];

    [JsonIgnore]
    public bool HasOpen => Items.Any(i => ReviewStatus.IsOpen(i.Status)) || Approvals.Any(a => ReviewStatus.IsOpen(a.Status));
}

/// <summary>One line of the inbox list: a review item or an approval, without record bodies.</summary>
public sealed class ReviewEntry
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "review";

    [JsonPropertyName("runId")]
    public string RunId { get; set; } = string.Empty;

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; set; }

    [JsonPropertyName("pipelineKey")]
    public string PipelineKey { get; set; } = string.Empty;

    [JsonPropertyName("pipelineName")]
    public string PipelineName { get; set; } = string.Empty;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("status")]
    public string Status { get; set; } = ReviewStatus.Pending;

    /// <summary>The record's source, or the step's description.</summary>
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("profileKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileKey { get; set; }

    [JsonPropertyName("aiRoute")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AiRoute { get; set; }

    [JsonPropertyName("aiRouteLabel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AiRouteLabel { get; set; }

    [JsonPropertyName("probability")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Probability { get; set; }

    [JsonPropertyName("finalRoute")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FinalRoute { get; set; }

    [JsonPropertyName("comment")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Comment { get; set; }

    [JsonPropertyName("actionType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActionType { get; set; }

    [JsonPropertyName("recordCount")]
    public int RecordCount { get; set; } = 1;
}

public sealed class ReviewResolveRequest
{
    [JsonPropertyName("runId")]
    public string RunId { get; set; } = string.Empty;

    [JsonPropertyName("itemId")]
    public string ItemId { get; set; } = string.Empty;

    /// <summary>The route the person chose. Blank keeps the AI's route.</summary>
    [JsonPropertyName("route")]
    public string? Route { get; set; }

    [JsonPropertyName("comment")]
    public string? Comment { get; set; }
}

public sealed class ReviewApproveRequest
{
    [JsonPropertyName("runId")]
    public string RunId { get; set; } = string.Empty;

    [JsonPropertyName("approvalId")]
    public string ApprovalId { get; set; } = string.Empty;

    [JsonPropertyName("approve")]
    public bool Approve { get; set; }

    [JsonPropertyName("comment")]
    public string? Comment { get; set; }

    /// <summary>The preview the person looked at. The step does not run when its script is different by now.</summary>
    [JsonPropertyName("scriptPreview")]
    public string? ScriptPreview { get; set; }
}

/// <summary>Entries to take out of the inbox, or to put back. One entry or many, across runs.</summary>
public sealed class ReviewWithdrawRequest
{
    [JsonPropertyName("entries")]
    public List<ReviewResetRequest> Entries { get; set; } = [];
}

/// <summary>Entries that could not be changed are counted, not thrown: someone else got to them first.</summary>
public sealed class ReviewWithdrawResult
{
    [JsonPropertyName("done")]
    public int Done { get; set; }

    [JsonPropertyName("skipped")]
    public int Skipped { get; set; }
}

public sealed class ReviewResetRequest
{
    [JsonPropertyName("runId")]
    public string RunId { get; set; } = string.Empty;

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;
}
