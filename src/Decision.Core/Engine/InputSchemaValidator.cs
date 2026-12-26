using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Decision.Core.Models;

namespace Decision.Core.Engine;

/// <summary>
/// Checks the input handed to a profile before it is judged: picks the context kind
/// (the profile's own when the caller did not say) and compares JSON input with the
/// profile's <see cref="DecisionProfile.InputSchema"/>. Problems become warnings on the
/// result; the judgement still runs.
/// </summary>
public static class InputSchemaValidator
{
    private const int MaxWarnings = 20;
    private const int MaxProblems = 50;

    public sealed record ResolvedInput(string ContextKind, List<string> Warnings, List<InputProblem> Problems);

    private sealed record Finding(InputProblem Problem, string Message);

    /// <summary>
    /// Decides how to read <paramref name="contextText"/>. A blank <paramref name="requestedKind"/>
    /// takes the profile's contextKind. Text that is valid JSON given to a JSON profile is read as JSON,
    /// so input conditions and the schema still apply.
    /// </summary>
    public static ResolvedInput Resolve(DecisionProfile profile, string? requestedKind, string? contextText)
    {
        var warnings = new List<string>();
        var problems = new List<InputProblem>();
        var profileKind = IsJson(profile.ContextKind) ? "json" : "text";
        var kind = string.IsNullOrWhiteSpace(requestedKind) ? profileKind : (IsJson(requestedKind) ? "json" : "text");

        JsonNode? parsed = null;
        var parsedOk = false;
        if (!string.IsNullOrWhiteSpace(contextText))
        {
            parsedOk = TryParse(contextText, out parsed);
        }

        var hasText = !string.IsNullOrWhiteSpace(contextText);
        if (kind == "json" && hasText && !parsedOk)
        {
            // Unparsable input is passed on as text so the model still sees it.
            kind = "text";
            warnings.Add(profileKind == "json"
                ? "This profile expects JSON input (contextKind: json), but the input is not valid JSON. It was read as text: input conditions do not match and the schema was not checked."
                : "The input was given as JSON, but it does not parse. It was read as text.");
            problems.Add(new InputProblem { Code = "not_json" });
        }
        else if (profileKind == "json" && kind == "text" && hasText)
        {
            if (parsedOk && parsed is JsonObject or JsonArray)
            {
                kind = "json";
                warnings.Add("The input was given as text, but this profile expects JSON (contextKind: json). It was valid JSON, so it was read as JSON.");
            }
            else
            {
                warnings.Add("This profile expects JSON input (contextKind: json), but the input is not valid JSON. It was read as text: input conditions do not match and the schema was not checked.");
                problems.Add(new InputProblem { Code = "not_json" });
            }
        }

        if (kind == "json" && parsedOk && profile.InputSchema is { } schema)
        {
            var found = Find(schema, parsed);
            warnings.AddRange(Messages(found));
            problems.AddRange(found.Take(MaxProblems).Select(f => f.Problem));
        }

        return new ResolvedInput(kind, warnings, problems);
    }

    /// <summary>Compares <paramref name="input"/> with a JSON Schema subset: type, required, properties, additionalProperties: false, items, enum.</summary>
    public static List<string> Validate(JsonObject schema, JsonNode? input)
    {
        return Messages(Find(schema, input));
    }

    private static List<Finding> Find(JsonObject schema, JsonNode? input)
    {
        var found = new List<Finding>();
        Check(schema, input, "$", found);
        return found;
    }

    private static List<string> Messages(List<Finding> found)
    {
        var warnings = found.Select(f => f.Message).ToList();
        if (warnings.Count > MaxWarnings)
        {
            var extra = warnings.Count - MaxWarnings;
            warnings = warnings.Take(MaxWarnings).ToList();
            warnings.Add($"...and {extra} more input schema problems.");
        }

        return warnings.Select(w => "Input schema: " + w).ToList();
    }

    /// <summary>True when the schema declares the dot-separated <paramref name="path"/> (or does not restrict its parent).</summary>
    public static bool DeclaresPath(JsonObject schema, string path)
    {
        JsonObject current = schema;
        foreach (var segment in path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (current["items"] is JsonObject items && current["properties"] is null)
            {
                current = items;
                if (int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                {
                    continue; // "lines.0.amount": an array index selects an item
                }
            }

            if (current["properties"] is not JsonObject props)
            {
                return false;
            }

            if (props[segment] is not JsonObject child)
            {
                return false;
            }

            current = child;
        }

        return true;
    }

    /// <summary>Problems in the schema itself, for save-time warnings.</summary>
    public static List<string> CheckSchemaShape(JsonObject schema)
    {
        var problems = new List<string>();
        CheckShape(schema, "inputSchema", problems);
        return problems;
    }

    private static void CheckShape(JsonObject node, string at, List<string> problems)
    {
        if (node["type"] is JsonNode typeNode)
        {
            foreach (var t in TypeNames(typeNode))
            {
                if (t is not ("object" or "array" or "string" or "number" or "integer" or "boolean" or "null"))
                {
                    problems.Add($"{at}.type '{t}' is not a JSON Schema type (object, array, string, number, integer, boolean, null).");
                }
            }
        }

        if (node["required"] is JsonNode req && req is not JsonArray)
        {
            problems.Add($"{at}.required must be an array of property names.");
        }

        if (node["properties"] is JsonNode propsNode)
        {
            if (propsNode is not JsonObject props)
            {
                problems.Add($"{at}.properties must be an object.");
            }
            else
            {
                foreach (var (name, child) in props)
                {
                    if (child is JsonObject childObj)
                    {
                        CheckShape(childObj, $"{at}.properties.{name}", problems);
                    }
                    else
                    {
                        problems.Add($"{at}.properties.{name} must be a schema object.");
                    }
                }

                if (node["required"] is JsonArray reqArr)
                {
                    foreach (var r in reqArr)
                    {
                        var name = r?.GetValueKind() == JsonValueKind.String ? r.GetValue<string>() : null;
                        if (name is not null && !props.ContainsKey(name))
                        {
                            problems.Add($"{at}.required lists '{name}', which is not in properties.");
                        }
                    }
                }
            }
        }

        if (node["items"] is JsonNode itemsNode)
        {
            if (itemsNode is JsonObject items)
            {
                CheckShape(items, $"{at}.items", problems);
            }
            else
            {
                problems.Add($"{at}.items must be a schema object.");
            }
        }
    }

    private static void Check(JsonObject schema, JsonNode? value, string at, List<Finding> found)
    {
        // Every problem is collected so the "...and N more" count is exact; Validate keeps the first MaxWarnings.
        if (schema["type"] is JsonNode typeNode)
        {
            var allowed = TypeNames(typeNode).ToList();
            if (allowed.Count > 0 && !allowed.Any(t => MatchesType(t, value)))
            {
                found.Add(new(new InputProblem { Path = at, Code = "type", Expected = allowed, Actual = TypeOf(value) },
                    $"{at} should be {string.Join(" or ", allowed)}, but is {Describe(value)}."));
                return;
            }
        }

        if (schema["enum"] is JsonArray options && options.Count > 0
            && !options.Any(o => JsonNode.DeepEquals(o, value)))
        {
            var list = string.Join(", ", options.Select(o => o?.ToJsonString() ?? "null"));
            found.Add(new(new InputProblem { Path = at, Code = "enum", Expected = options.Select(o => o?.ToString() ?? "null").ToList(), Actual = TypeOf(value) },
                $"{at} should be one of {list}, but is {value?.ToJsonString() ?? "null"}."));
        }

        if (value is JsonObject obj)
        {
            if (schema["required"] is JsonArray required)
            {
                foreach (var r in required)
                {
                    if (r?.GetValueKind() == JsonValueKind.String && !obj.ContainsKey(r.GetValue<string>()))
                    {
                        var path = Join(at, r.GetValue<string>());
                        found.Add(new(new InputProblem { Path = path, Code = "missing" }, $"{path} is required but missing."));
                    }
                }
            }

            var props = schema["properties"] as JsonObject;
            foreach (var (name, child) in obj)
            {
                if (props?[name] is JsonObject childSchema)
                {
                    Check(childSchema, child, Join(at, name), found);
                }
                else if (schema["additionalProperties"] is JsonValue ap && ap.GetValueKind() == JsonValueKind.False)
                {
                    found.Add(new(new InputProblem { Path = Join(at, name), Code = "extra" }, $"{Join(at, name)} is not declared in the schema."));
                }
            }
        }
        else if (value is JsonArray arr && schema["items"] is JsonObject itemSchema)
        {
            for (var i = 0; i < arr.Count; i++)
            {
                Check(itemSchema, arr[i], $"{at}[{i}]", found);
            }
        }
    }

    private static string Join(string at, string name) => at == "$" ? name : $"{at}.{name}";

    private static IEnumerable<string> TypeNames(JsonNode typeNode) => typeNode switch
    {
        JsonArray arr => arr.Where(x => x?.GetValueKind() == JsonValueKind.String).Select(x => x!.GetValue<string>()),
        JsonValue v when v.GetValueKind() == JsonValueKind.String => [v.GetValue<string>()],
        _ => []
    };

    private static bool MatchesType(string type, JsonNode? value)
    {
        var kind = value?.GetValueKind() ?? JsonValueKind.Null;
        return type switch
        {
            "object" => kind == JsonValueKind.Object,
            "array" => kind == JsonValueKind.Array,
            "string" => kind == JsonValueKind.String,
            "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
            "null" => kind == JsonValueKind.Null,
            "number" => kind == JsonValueKind.Number,
            "integer" => kind == JsonValueKind.Number && IsInteger(value!),
            _ => true
        };
    }

    private static bool IsInteger(JsonNode value)
    {
        var raw = value.ToJsonString();
        return decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d == decimal.Truncate(d);
    }

    private static string TypeOf(JsonNode? value) => (value?.GetValueKind() ?? JsonValueKind.Null) switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        _ => "null"
    };

    private static string Describe(JsonNode? value) => (value?.GetValueKind() ?? JsonValueKind.Null) switch
    {
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "an array",
        JsonValueKind.String => "a string",
        JsonValueKind.Number => $"the number {value!.ToJsonString()}",
        JsonValueKind.True or JsonValueKind.False => $"the boolean {value!.ToJsonString()}",
        _ => "null"
    };

    private static bool IsJson(string? kind) => string.Equals(kind?.Trim(), "json", StringComparison.OrdinalIgnoreCase);

    private static bool TryParse(string text, out JsonNode? node)
    {
        try
        {
            node = JsonNode.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            node = null;
            return false;
        }
    }
}
