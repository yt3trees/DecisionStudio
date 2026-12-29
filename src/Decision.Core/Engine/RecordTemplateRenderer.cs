using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Decision.Core.Models;

namespace Decision.Core.Engine;

public static partial class RecordTemplateRenderer
{
    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [GeneratedRegex(@"\{\{\s*([^{}]+?)\s*\}\}", RegexOptions.Compiled)]
    private static partial Regex PlaceholderRegex();

    /// <summary>Fields the Excel connector uses to find a row again. They are not data, so the model and the table do not get them.</summary>
    private static bool IsBookkeeping(string key) => key is "_row" or "_rowHash" or "_entryId" or "_storeId";

    /// <summary>The placeholder paths in a template, e.g. "_routeLabel" or "_answer.category".</summary>
    public static IEnumerable<string> Placeholders(string? template) =>
        PlaceholderRegex().Matches(template ?? string.Empty).Select(m => m.Groups[1].Value.Trim());

    private static IEnumerable<KeyValuePair<string, object?>> DataFields(PipelineRecord record) =>
        record.Fields.Where(f => !IsBookkeeping(f.Key));

    private static string FieldsJson(PipelineRecord record) =>
        JsonSerializer.Serialize(DataFields(record).ToDictionary(f => f.Key, f => f.Value), PrettyJsonOptions);

    public static string Render(string? template, PipelineRecord record, string contextKind = "text")
    {
        if (!string.IsNullOrWhiteSpace(template))
        {
            return PlaceholderRegex().Replace(template, match =>
            {
                var key = match.Groups[1].Value.Trim();
                if (TryResolveValue(record, key, out var val))
                {
                    return FormatValue(val);
                }

                return string.Empty;
            });
        }

        if (string.Equals(contextKind, "json", StringComparison.OrdinalIgnoreCase))
        {
            return FieldsJson(record);
        }

        foreach (var preferredKey in new[] { "content", "text", "body" })
        {
            if (TryGetIgnoreCase(record.Fields, preferredKey, out var val) && val is not null)
            {
                var formatted = FormatValue(val);
                if (!string.IsNullOrEmpty(formatted))
                {
                    return formatted;
                }
            }
        }

        var sb = new StringBuilder();
        foreach (var kvp in DataFields(record))
        {
            if (kvp.Value is null)
            {
                continue;
            }

            var str = FormatValue(kvp.Value);
            if (string.IsNullOrEmpty(str))
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.AppendLine();
            }

            sb.Append(kvp.Key).Append(": ").Append(str);
        }

        return sb.Length > 0 ? sb.ToString() : record.Source;
    }

    public static List<string> ExtractOrderedColumns(IEnumerable<PipelineRecord> records)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var columns = new List<string>();

        foreach (var record in records)
        {
            foreach (var key in DataFields(record).Select(f => f.Key))
            {
                if (seen.Add(key))
                {
                    columns.Add(key);
                }
            }
        }

        if (columns.Count > 1)
        {
            var idx = columns.FindIndex(c => string.Equals(c, "content", StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && idx < columns.Count - 1)
            {
                var contentCol = columns[idx];
                columns.RemoveAt(idx);
                columns.Add(contentCol);
            }
        }

        return columns;
    }

    public static bool TryResolveValue(PipelineRecord record, string path, out object? value)
    {
        if (string.Equals(path, "_source", StringComparison.OrdinalIgnoreCase))
        {
            value = record.Source;
            return true;
        }

        if (string.Equals(path, "_index", StringComparison.OrdinalIgnoreCase))
        {
            value = record.Index;
            return true;
        }

        if (string.Equals(path, "_recordId", StringComparison.OrdinalIgnoreCase))
        {
            value = record.RecordId;
            return true;
        }

        // "{{_value.name}}" is the field as a JSON value, for a template that builds JSON from chosen fields only.
        // Always read directly from record.Fields so a field named "_json" or "_source" can never expand synthetic keys
        // and leak excluded columns.
        if (path.StartsWith("_value.", StringComparison.OrdinalIgnoreCase))
        {
            TryResolveField(record.Fields, path["_value.".Length..], out var raw);
            value = JsonSerializer.Serialize(raw, PrettyJsonOptions);
            return true;
        }

        if (string.Equals(path, "_json", StringComparison.OrdinalIgnoreCase))
        {
            value = FieldsJson(record);
            return true;
        }

        return TryResolveField(record.Fields, path, out value);
    }

    private static bool TryResolveField(IDictionary<string, object?> fields, string path, out object? value)
    {
        if (TryGetIgnoreCase(fields, path, out value))
        {
            return true;
        }

        var parts = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 1)
        {
            value = null;
            return false;
        }

        if (!TryGetIgnoreCase(fields, parts[0], out var current) || current is null)
        {
            value = null;
            return false;
        }

        for (var i = 1; i < parts.Length; i++)
        {
            var seg = parts[i];
            if (current is IDictionary<string, object?> dict)
            {
                if (!TryGetIgnoreCase(dict, seg, out current))
                {
                    value = null;
                    return false;
                }
            }
            else if (current is JsonElement je && je.ValueKind == JsonValueKind.Object)
            {
                JsonElement? found = null;
                foreach (var prop in je.EnumerateObject())
                {
                    if (string.Equals(prop.Name, seg, StringComparison.OrdinalIgnoreCase))
                    {
                        found = prop.Value;
                        break;
                    }
                }

                if (!found.HasValue)
                {
                    value = null;
                    return false;
                }

                current = UnwrapJsonElement(found.Value);
            }
            else if (current is JsonElement arrEl && arrEl.ValueKind == JsonValueKind.Array
                     && int.TryParse(seg, NumberStyles.None, CultureInfo.InvariantCulture, out var elIndex)
                     && elIndex < arrEl.GetArrayLength())
            {
                current = UnwrapJsonElement(arrEl[elIndex]); // "lines.0.amount", the same paths route conditions read
            }
            else if (current is System.Collections.IList list && current is not string
                     && int.TryParse(seg, NumberStyles.None, CultureInfo.InvariantCulture, out var listIndex)
                     && listIndex < list.Count)
            {
                current = list[listIndex];
            }
            else
            {
                value = null;
                return false;
            }
        }

        value = current;
        return true;
    }

    public static string FormatValue(object? val)
    {
        if (val is null)
        {
            return string.Empty;
        }

        if (val is JsonElement je)
        {
            return FormatValue(UnwrapJsonElement(je));
        }

        return val switch
        {
            string s => s,
            bool b => b ? "true" : "false",
            int i => i.ToString(CultureInfo.InvariantCulture),
            long l => l.ToString(CultureInfo.InvariantCulture),
            double d => d.ToString(CultureInfo.InvariantCulture),
            decimal m => m.ToString(CultureInfo.InvariantCulture),
            _ => JsonSerializer.Serialize(val)
        };
    }

    public static object? UnwrapJsonElement(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                return el.GetString();
            case JsonValueKind.Number:
                if (el.TryGetInt64(out var l))
                {
                    return l;
                }

                if (el.TryGetDouble(out var d))
                {
                    return d;
                }

                return el.GetRawText();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            case JsonValueKind.Object:
            {
                var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in el.EnumerateObject())
                {
                    dict[prop.Name] = UnwrapJsonElement(prop.Value);
                }

                return dict;
            }
            case JsonValueKind.Array:
                return el.EnumerateArray().Select(UnwrapJsonElement).ToList();
            default:
                return el.GetRawText();
        }
    }

    private static bool TryGetIgnoreCase(IDictionary<string, object?> dict, string key, out object? value)
    {
        if (dict.TryGetValue(key, out value))
        {
            return true;
        }

        foreach (var kvp in dict)
        {
            if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = kvp.Value;
                return true;
            }
        }

        value = null;
        return false;
    }
}
