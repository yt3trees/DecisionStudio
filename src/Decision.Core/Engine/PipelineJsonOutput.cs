using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Decision.Core.Engine;

/// <summary>
/// JSON answers of llm and agent post-actions: finding the JSON in a reply, checking it against the
/// step's outputSchema (the same JSON Schema subset as a profile's inputSchema) and spreading it into record fields.
/// </summary>
public static class PipelineJsonOutput
{
    /// <summary>The JSON value in a reply: the whole text, a ```json fence, or the outermost {...} / [...].</summary>
    public static JsonNode? Extract(string? reply)
    {
        var text = (reply ?? string.Empty).Trim();
        if (text.Length == 0) return null;
        if (TryParse(text) is { } whole) return whole;

        var fence = text.IndexOf("```", StringComparison.Ordinal);
        if (fence >= 0)
        {
            var bodyStart = text.IndexOf('\n', fence);
            var close = bodyStart < 0 ? -1 : text.IndexOf("```", bodyStart, StringComparison.Ordinal);
            if (bodyStart >= 0 && close > bodyStart && TryParse(text[(bodyStart + 1)..close].Trim()) is { } fenced) return fenced;
        }

        foreach (var (open, end) in new[] { ('{', '}'), ('[', ']') })
        {
            var a = text.IndexOf(open);
            var b = text.LastIndexOf(end);
            if (a >= 0 && b > a && TryParse(text[a..(b + 1)]) is { } inner) return inner;
        }

        // Prose around the JSON can hold its own braces ("use {name} ..."): read the first complete value instead.
        return FirstCompleteValue(text);
    }

    private static JsonNode? FirstCompleteValue(string text)
    {
        char[] openers = ['{', '['];
        var start = text.IndexOfAny(openers);
        for (var attempts = 0; start >= 0 && attempts < 50; attempts++)
        {
            var bytes = Encoding.UTF8.GetBytes(text[start..]);
            var length = CompleteValueLength(bytes);
            if (length > 0 && TryParse(Encoding.UTF8.GetString(bytes, 0, length)) is { } node) return node;
            start = text.IndexOfAny(openers, start + 1);
        }

        return null;
    }

    private static int CompleteValueLength(byte[] bytes)
    {
        try
        {
            var reader = new Utf8JsonReader(bytes);
            return reader.Read() && reader.TrySkip() ? (int)reader.BytesConsumed : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    /// <summary>Problems found when comparing the answer with the schema; empty when it fits.</summary>
    public static List<string> Validate(string schemaJson, JsonNode? answer)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(schemaJson);
        }
        catch (JsonException ex)
        {
            return [$"outputSchema is not valid JSON: {ex.Message}"];
        }

        if (parsed is not JsonObject schema) return ["outputSchema is not a JSON object"];
        return InputSchemaValidator.Validate(schema, answer)
            .Select(w => w.StartsWith("Input schema: ", StringComparison.Ordinal) ? w["Input schema: ".Length..] : w)
            .ToList();
    }

    /// <summary>Writes each top-level property of an object answer into the fields (scalars as values, objects and arrays as JSON).</summary>
    public static List<string> SpreadInto(JsonNode? answer, IDictionary<string, object?> fields)
    {
        var written = new List<string>();
        if (answer is not JsonObject obj) return written;
        foreach (var (key, value) in obj)
        {
            if (string.IsNullOrWhiteSpace(key) || key.StartsWith('_')) continue;
            fields[key] = ToFieldValue(value);
            written.Add(key);
        }

        return written;
    }

    public static object? ToFieldValue(JsonNode? value) => value switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<long>(out var l) => l,
        JsonValue v when v.TryGetValue<double>(out var d) => d,
        _ => JsonSerializer.SerializeToElement(value)
    };

    /// <summary>The schema as compact JSON text, or null when none is set.</summary>
    public static string? SchemaText(JsonObject? schema) => schema is null || schema.Count == 0 ? null : schema.ToJsonString();

    /// <summary>Top-level property names the schema declares, in order (they become record fields).</summary>
    public static List<string> DeclaredFields(JsonObject? schema) =>
        schema?["properties"] is JsonObject props ? props.Select(p => p.Key).ToList() : [];

    private static JsonNode? TryParse(string text)
    {
        if (text.Length == 0 || (text[0] != '{' && text[0] != '[')) return null;
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
