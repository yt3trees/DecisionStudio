using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Decision.Core.Connectors;

/// <summary>
/// Which connector a pipeline uses and its settings (input.connector, or postActions[].connector).
/// A setting of type "secret" holds the NAME of a secret variable in pipeline.env, never the value itself.
/// </summary>
public sealed class PipelineConnectorConfig
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("settings")]
    public JsonObject Settings { get; set; } = [];

    public string Text(string name)
    {
        if (Settings is null || !Settings.TryGetPropertyValue(name, out var node) || node is null) return string.Empty;
        return node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node.ToJsonString();
    }

    public bool Flag(string name) => string.Equals(Text(name).Trim(), "true", StringComparison.OrdinalIgnoreCase);

    public int Number(string name, int fallback) =>
        int.TryParse(Text(name).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : fallback;
}

public static class ConnectorKinds
{
    public const string Input = "input";
    public const string Output = "output";
}

/// <summary>connector.json. Built-in connectors describe themselves with the same shape.</summary>
public sealed class ConnectorManifest
{
    public const string BuiltIn = "builtin";

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("nameJa")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NameJa { get; set; }

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("descriptionJa")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DescriptionJa { get; set; }

    /// <summary>"input", "output", or both.</summary>
    [JsonPropertyName("kinds")]
    public List<string> Kinds { get; set; } = [];

    /// <summary>"powershell", "pwsh" or "python"; "builtin" for the connectors shipped with the app.</summary>
    [JsonPropertyName("engine")]
    public string Engine { get; set; } = "powershell";

    /// <summary>Script file name inside the connector's own folder.</summary>
    [JsonPropertyName("script")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Script { get; set; }

    [JsonPropertyName("settings")]
    public List<ConnectorSetting> Settings { get; set; } = [];

    /// <summary>Records an input connector returns in Mock mode, so nothing outside is contacted.</summary>
    [JsonPropertyName("mockRecords")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<JsonObject>? MockRecords { get; set; }

    /// <summary>Folder of a custom connector; null for built-in ones.</summary>
    [JsonIgnore]
    public string? Directory { get; set; }

    [JsonIgnore]
    public bool IsBuiltIn => string.Equals(Engine, BuiltIn, StringComparison.OrdinalIgnoreCase);

    public bool Supports(string kind) => Kinds.Contains(kind, StringComparer.OrdinalIgnoreCase);

    public IEnumerable<ConnectorSetting> SettingsFor(string kind) =>
        Settings.Where(s => string.IsNullOrWhiteSpace(s.For) || string.Equals(s.For, kind, StringComparison.OrdinalIgnoreCase));
}

public sealed class ConnectorSetting
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("labelJa")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LabelJa { get; set; }

    /// <summary>"text", "multiline", "number", "boolean", "select" or "secret".</summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = "text";

    /// <summary>"input" or "output" when the setting belongs to one side only; empty for both.</summary>
    [JsonPropertyName("for")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? For { get; set; }

    [JsonPropertyName("required")]
    public bool Required { get; set; }

    /// <summary>Used when the setting is empty.</summary>
    [JsonPropertyName("default")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Default { get; set; }

    [JsonPropertyName("options")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Options { get; set; }

    [JsonPropertyName("placeholder")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Placeholder { get; set; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    [JsonPropertyName("descriptionJa")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DescriptionJa { get; set; }

    [JsonIgnore]
    public bool IsSecret => string.Equals(Type, "secret", StringComparison.OrdinalIgnoreCase);
}

public sealed class ConnectorCatalogResult
{
    [JsonPropertyName("directory")]
    public string Directory { get; set; } = string.Empty;

    [JsonPropertyName("connectors")]
    public List<ConnectorManifest> Connectors { get; set; } = [];

    /// <summary>Folders whose connector.json cannot be used, with the reason.</summary>
    [JsonPropertyName("errors")]
    public List<string> Errors { get; set; } = [];
}
