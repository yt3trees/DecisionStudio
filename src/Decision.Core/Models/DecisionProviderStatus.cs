using System.Text.Json.Serialization;

namespace Decision.Core.Models;

public sealed class DecisionProviderStatus
{
    [JsonPropertyName("provider")]
    public string Provider { get; set; } = string.Empty;

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("errorKind")]
    public string? ErrorKind { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("models")]
    public List<DecisionModelSummary> Models { get; set; } = [];

    [JsonPropertyName("latencyMs")]
    public long LatencyMs { get; set; }

    [JsonPropertyName("checkedAt")]
    public DateTimeOffset CheckedAt { get; set; }
}
