using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Decision.Core.Models;

public sealed class DecisionProfile
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("timeoutMs")]
    public int TimeoutMs { get; set; } = 5000;

    [JsonPropertyName("purpose")]
    public string? Purpose { get; set; }

    [JsonPropertyName("contextKind")]
    public string ContextKind { get; set; } = "text";

    /// <summary>
    /// Optional JSON Schema (subset: type, required, properties, additionalProperties: false, items, enum, description)
    /// of the JSON input this profile reads. Agents read it from list/get to build the input;
    /// a run compares JSON input with it and reports mismatches as inputWarnings.
    /// </summary>
    [JsonPropertyName("inputSchema")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? InputSchema { get; set; }

    [JsonPropertyName("primaryQuestion")]
    public string? PrimaryQuestion { get; set; }

    [JsonPropertyName("threshold")]
    public double Threshold { get; set; } = 0.75;

    [JsonPropertyName("warnBand")]
    public double WarnBand { get; set; } = 0.15;

    [JsonPropertyName("questions")]
    public List<DecisionQuestionDef> Questions { get; set; } = [];

    [JsonPropertyName("routes")]
    public List<DecisionRouteDef> Routes { get; set; } = [];

    /// <summary>
    /// Optional cascade: when the first answers match <see cref="DecisionEscalationDef.Condition"/>,
    /// ask again with <see cref="DecisionEscalationDef.Model"/> and route on the second answers.
    /// </summary>
    [JsonPropertyName("escalation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DecisionEscalationDef? Escalation { get; set; }

    /// <summary>
    /// agentAction returned when the judgement itself fails (errorKind set): proceed, ask_human or stop.
    /// Null means <see cref="AgentActions.DefaultOnError"/> (stop).
    /// </summary>
    [JsonPropertyName("onErrorAction")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OnErrorAction { get; set; }
}

public sealed class DecisionEscalationDef
{
    /// <summary>Model to re-ask with (a Copilot decision model or a Jev model such as jev-latest). Null keeps the profile model.</summary>
    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    /// <summary>Same syntax as a route condition, evaluated on the first answers.</summary>
    [JsonPropertyName("condition")]
    public DecisionRouteCondition Condition { get; set; } = new();
}

public sealed class DecisionQuestionDef
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "boolean";

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("instructions")]
    public string Instructions { get; set; } = string.Empty;

    [JsonPropertyName("whenTrue")]
    public string? WhenTrue { get; set; }

    [JsonPropertyName("whenFalse")]
    public string? WhenFalse { get; set; }

    [JsonPropertyName("options")]
    public List<DecisionOptionDef>? Options { get; set; }

    [JsonPropertyName("levels")]
    public List<DecisionLevelDef>? Levels { get; set; }

    /// <summary>
    /// For a boolean: the choice or score question whose answer says what the "yes" is about ("vague explanation").
    /// The screens tell that answer as the reason instead of whenTrue. It is not sent to a model and does not change a route.
    /// </summary>
    [JsonPropertyName("explainedBy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExplainedBy { get; set; }

    /// <summary>A short name for column headings ("Error handling"), shown instead of the question ID. Not sent to a model and does not change a route.</summary>
    [JsonPropertyName("label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; set; }

    /// <summary>Free-text memo for people editing the profile. Never sent to a model or returned on results.</summary>
    [JsonPropertyName("note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }
}

public sealed class DecisionOptionDef
{
    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }
}

public sealed class DecisionLevelDef
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }
}

public sealed class DecisionRouteDef
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("color")]
    public string Color { get; set; } = "info";

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// What a calling agent should do when this route is chosen: proceed, ask_human or stop
    /// (<see cref="AgentActions"/>). Returned as agentAction on the result. Null leaves it to the caller.
    /// </summary>
    [JsonPropertyName("agentAction")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentAction { get; set; }

    [JsonPropertyName("condition")]
    public DecisionRouteCondition Condition { get; set; } = new();

    /// <summary>Free-text memo for people editing the profile. Never sent to a model or returned on results.</summary>
    [JsonPropertyName("note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }
}

/// <summary>The actions a route can tell a calling agent to take.</summary>
public static class AgentActions
{
    public const string Proceed = "proceed";
    public const string AskHuman = "ask_human";
    public const string Stop = "stop";

    /// <summary>Used when the judgement fails and the profile sets no onErrorAction: fail closed.</summary>
    public const string DefaultOnError = Stop;

    public static readonly IReadOnlyList<string> All = [Proceed, AskHuman, Stop];

    /// <summary>The known action in canonical form, or null for blank or unknown values.</summary>
    public static string? Normalize(string? value)
    {
        var v = value?.Trim().ToLowerInvariant().Replace('-', '_');
        return v is Proceed or AskHuman or Stop ? v : null;
    }

    public static bool IsKnownOrBlank(string? value) => string.IsNullOrWhiteSpace(value) || Normalize(value) is not null;
}

public sealed class DecisionRouteCondition
{
    [JsonPropertyName("isDefault")]
    public bool IsDefault { get; set; }

    [JsonPropertyName("question")]
    public string? Question { get; set; }

    /// <summary>
    /// Dot path into a JSON input (e.g. "checks.bankMatchesMaster", "items.0.amount") to compare instead of an answer.
    /// For deterministic facts computed by preprocessing: no model is involved, so the result is certain.
    /// Booleans compare as "true"/"false" strings or 1/0, arrays as their length, missing / null never match.
    /// </summary>
    [JsonPropertyName("input")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Input { get; set; }

    [JsonPropertyName("operator")]
    public string? Operator { get; set; }

    [JsonPropertyName("value")]
    public double? Value { get; set; }

    [JsonPropertyName("stringValue")]
    public string? StringValue { get; set; }

    [JsonPropertyName("useProfileThreshold")]
    public bool UseProfileThreshold { get; set; }

    [JsonPropertyName("useProfileWarnThreshold")]
    public bool UseProfileWarnThreshold { get; set; }

    /// <summary>
    /// Which number of the answer to compare: "value" (default: boolean probability / score value / choice confidence),
    /// "confidence" (certainty of the top answer: max(p, 1-p) for boolean), "margin" (top-1 minus top-2 probability,
    /// |2p-1| for boolean) or "tied" (1 when the model reports a tie, else 0).
    /// </summary>
    [JsonPropertyName("field")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Field { get; set; }

    /// <summary>AND group: every sub-condition must match. Can be nested.</summary>
    [JsonPropertyName("all")]
    public List<DecisionRouteCondition>? All { get; set; }

    /// <summary>OR group: at least one sub-condition must match. Can be nested.</summary>
    [JsonPropertyName("any")]
    public List<DecisionRouteCondition>? Any { get; set; }

    [JsonIgnore]
    public bool IsCompound => All is { Count: > 0 } || Any is { Count: > 0 };

    /// <summary>True for a leaf that reads the input JSON or an answer.</summary>
    [JsonIgnore]
    public bool IsLeaf => !string.IsNullOrWhiteSpace(Input) || !string.IsNullOrWhiteSpace(Question);

    /// <summary>Every input path referenced by this condition and its sub-conditions.</summary>
    public IEnumerable<string> ReferencedInputs()
    {
        if (!string.IsNullOrWhiteSpace(Input)) yield return Input.Trim();
        foreach (var child in (All ?? []).Concat(Any ?? []))
        {
            foreach (var path in child.ReferencedInputs()) yield return path;
        }
    }

    /// <summary>Every question name referenced by this condition and its sub-conditions.</summary>
    public IEnumerable<string> ReferencedQuestions()
    {
        if (string.IsNullOrWhiteSpace(Input) && !string.IsNullOrWhiteSpace(Question)) yield return Question;
        foreach (var child in (All ?? []).Concat(Any ?? []))
        {
            foreach (var name in child.ReferencedQuestions()) yield return name;
        }
    }
}

public sealed class DecisionTestSuite
{
    [JsonPropertyName("profileId")]
    public string ProfileId { get; set; } = string.Empty;

    [JsonPropertyName("cases")]
    public List<DecisionTestCase> Cases { get; set; } = [];
}

public sealed class DecisionTestCase
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("caller")]
    public string? Caller { get; set; }

    [JsonPropertyName("contextKind")]
    public string ContextKind { get; set; } = "text";

    [JsonPropertyName("contextText")]
    public string ContextText { get; set; } = string.Empty;

    [JsonPropertyName("expectedRoute")]
    public string ExpectedRoute { get; set; } = string.Empty;

    [JsonPropertyName("minProbability")]
    public double? MinProbability { get; set; }

    [JsonPropertyName("maxProbability")]
    public double? MaxProbability { get; set; }

    [JsonPropertyName("mockAnswers")]
    public List<DecisionAnswerDto>? MockAnswers { get; set; }

    /// <summary>Mock-mode answers returned by the escalation model when the profile escalates this case.</summary>
    [JsonPropertyName("mockEscalationAnswers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DecisionAnswerDto>? MockEscalationAnswers { get; set; }
}
