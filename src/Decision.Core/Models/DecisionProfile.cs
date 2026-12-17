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

    [JsonPropertyName("condition")]
    public DecisionRouteCondition Condition { get; set; } = new();
}

public sealed class DecisionRouteCondition
{
    [JsonPropertyName("isDefault")]
    public bool IsDefault { get; set; }

    [JsonPropertyName("question")]
    public string? Question { get; set; }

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

    /// <summary>AND group: every sub-condition must match. Can be nested.</summary>
    [JsonPropertyName("all")]
    public List<DecisionRouteCondition>? All { get; set; }

    /// <summary>OR group: at least one sub-condition must match. Can be nested.</summary>
    [JsonPropertyName("any")]
    public List<DecisionRouteCondition>? Any { get; set; }

    [JsonIgnore]
    public bool IsCompound => All is { Count: > 0 } || Any is { Count: > 0 };

    /// <summary>Every question name referenced by this condition and its sub-conditions.</summary>
    public IEnumerable<string> ReferencedQuestions()
    {
        if (!string.IsNullOrWhiteSpace(Question)) yield return Question;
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
}
