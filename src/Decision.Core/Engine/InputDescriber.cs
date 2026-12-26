using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Decision.Core.Models;

namespace Decision.Core.Engine;

/// <summary>
/// Hands the descriptions of an inputSchema to the judging model, next to the data they describe.
/// Only fields that arrived are described, so the model is not told about values it cannot see.
/// </summary>
public static class InputDescriber
{
    /// <summary>The key the descriptions are sent under. Nothing is added when the input already uses it.</summary>
    public const string Key = "_fieldDescriptions";

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Describe(DecisionProfile profile, string contextKind, string contextText)
    {
        if (profile.InputSchema is not { } schema || !string.Equals(contextKind, "json", StringComparison.OrdinalIgnoreCase)) return contextText;
        try
        {
            if (JsonNode.Parse(contextText) is not JsonObject input || input.ContainsKey(Key)) return contextText;
            var told = new JsonObject();
            Collect(schema, input, "", told);
            if (told.Count == 0) return contextText;

            var sent = new JsonObject { [Key] = told };
            foreach (var (name, value) in input) sent[name] = value?.DeepClone();
            return sent.ToJsonString(Relaxed);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // Broken JSON or a schema with an unexpected shape: the backend gets the input as it came.
            return contextText;
        }
    }

    private static void Collect(JsonObject schema, JsonNode? value, string at, JsonObject told)
    {
        if (at.Length > 0 && schema["description"] is JsonValue d && d.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
        {
            told[at] = Regex.Replace(text.Trim(), @"\s+", " ");
        }

        if (value is JsonObject obj && schema["properties"] is JsonObject properties)
        {
            foreach (var (name, child) in properties)
            {
                if (child is JsonObject childSchema && obj.TryGetPropertyValue(name, out var v)) Collect(childSchema, v, at.Length == 0 ? name : $"{at}.{name}", told);
            }
        }
        else if (value is JsonArray items && schema["items"] is JsonObject itemSchema)
        {
            // Every item has the same fields: describe them once.
            foreach (var item in items) Collect(itemSchema, item, at + "[]", told);
        }
    }
}
