using System.Text.Json.Serialization;

namespace Decision.Core.Models;

/// <summary>One place where the input of a profile is not what its inputSchema says.</summary>
public sealed class InputProblem
{
    /// <summary>Dot path of the field ("lines[0].amount"). "$" is the input as a whole.</summary>
    [JsonPropertyName("path")]
    public string Path { get; set; } = "$";

    /// <summary>not_json, missing, type, enum or extra.</summary>
    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    /// <summary>The types or values that are allowed.</summary>
    [JsonPropertyName("expected")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Expected { get; set; }

    /// <summary>The type that arrived.</summary>
    [JsonPropertyName("actual")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Actual { get; set; }
}
