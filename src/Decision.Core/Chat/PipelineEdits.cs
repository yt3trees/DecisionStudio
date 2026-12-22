using System.Text.Json.Nodes;

namespace Decision.Core.Chat;

/// <summary>
/// Applies small field-level edits to a definition (a pipeline, or a profile with its tests) so the chat does not have to
/// write all of it again for a one-line change. Edits run in order on a copy; any failure rejects them all.
/// <list type="bullet">
/// <item><c>{ "path": "preprocess.script", "oldText": "...", "newText": "..." }</c> replaces text inside a string field (oldText must occur exactly once).</item>
/// <item><c>{ "path": "branches[id=review].label", "value": ... }</c> sets a field to any JSON value (missing object keys are created).</item>
/// <item><c>{ "path": "postActions[id=old]", "remove": true }</c> deletes a field or array item.</item>
/// </list>
/// A path is dot separated from the root; an array step is <c>[n]</c> (index), <c>[id=x]</c> / <c>[name=x]</c> (the item whose
/// id / name is x; any text field works) or <c>[+]</c> (append, last step of a value edit only). Object keys match case-insensitively.
/// </summary>
public static class PipelineEdits
{
    public const int MaxEdits = 64;

    public static (JsonObject? Pipeline, string? Error) Apply(JsonObject basePipeline, JsonArray edits)
    {
        if (edits.Count == 0) return (null, "edits is empty.");
        if (edits.Count > MaxEdits) return (null, $"Too many edits ({edits.Count}); send at most {MaxEdits} or the complete definition.");
        var root = (JsonObject)basePipeline.DeepClone();
        for (var i = 0; i < edits.Count; i++)
        {
            var error = edits[i] is JsonObject edit ? ApplyOne(root, edit) : "each edit must be an object";
            if (error is not null) return (null, $"edits[{i}]: {error}");
        }
        return (root, null);
    }

    private sealed record Step(string? Key, int? Index, string? Field, string? Match, bool Append);

    private static string? ApplyOne(JsonObject root, JsonObject edit)
    {
        var path = edit["path"] is JsonValue pv && pv.TryGetValue<string>(out var p) ? p.Trim() : null;
        if (string.IsNullOrEmpty(path)) return "path is required";
        var hasValue = edit.ContainsKey("value");
        var hasText = edit.ContainsKey("oldText") || edit.ContainsKey("newText");
        var remove = edit["remove"] is JsonValue rv && rv.TryGetValue<bool>(out var r) && r;
        if ((hasValue ? 1 : 0) + (hasText ? 1 : 0) + (remove ? 1 : 0) != 1)
            return "use exactly one of value, oldText/newText or remove";
        var (steps, parseError) = Parse(path);
        if (steps is null) return parseError;
        if (steps.Take(steps.Count - 1).Any(s => s.Append) || (steps[^1].Append && !hasValue))
            return "[+] is only allowed as the last step of a value edit";

        // Walk to the parent of the last step. Value edits create missing object keys on the way.
        JsonNode current = root;
        for (var i = 0; i < steps.Count - 1; i++)
        {
            var next = Child(current, steps[i], out var error);
            if (error is not null) return $"{path}: {error}";
            if (next is null)
            {
                if (!hasValue || steps[i].Key is null || current is not JsonObject obj) return $"{path}: '{Describe(steps, i)}' does not exist";
                next = new JsonObject();
                obj[steps[i].Key!] = next;
            }
            current = next;
        }

        var last = steps[^1];
        if (remove)
        {
            if (current is JsonObject obj && last.Key is not null)
            {
                var key = FindKey(obj, last.Key);
                return key is null ? $"{path}: does not exist" : obj.Remove(key) ? null : $"{path}: could not be removed";
            }
            if (current is JsonArray arr)
            {
                var index = IndexOf(arr, last, out var error);
                if (index < 0) return $"{path}: {error}";
                arr.RemoveAt(index);
                return null;
            }
            return $"{path}: parent is not an object or array";
        }

        if (hasValue)
        {
            var value = edit["value"]?.DeepClone();
            if (current is JsonObject obj && last.Key is not null)
            {
                obj[FindKey(obj, last.Key) ?? last.Key] = value;
                return null;
            }
            if (current is JsonArray arr)
            {
                if (last.Append) { arr.Add(value); return null; }
                var index = IndexOf(arr, last, out var error);
                if (index < 0) return $"{path}: {error}";
                arr[index] = value;
                return null;
            }
            return $"{path}: parent is not an object or array";
        }

        // Text replacement inside a string field.
        var target = Child(current, last, out var childError);
        if (childError is not null) return $"{path}: {childError}";
        if (target is not JsonValue tv || !tv.TryGetValue<string>(out var text)) return $"{path}: is not a string field";
        var oldText = edit["oldText"] is JsonValue ov && ov.TryGetValue<string>(out var o) ? o : null;
        var newText = edit["newText"] is JsonValue nv && nv.TryGetValue<string>(out var n) ? n : null;
        if (string.IsNullOrEmpty(oldText) || newText is null) return "oldText (not empty) and newText are required";
        var replaced = ReplaceOnce(text, oldText, newText, out var replaceError);
        if (replaced is null) return $"{path}: {replaceError}";
        var parentObj = current as JsonObject;
        var parentArr = current as JsonArray;
        if (parentObj is not null) parentObj[FindKey(parentObj, last.Key!)!] = replaced;
        else if (parentArr is not null) parentArr[IndexOf(parentArr, last, out _)] = replaced;
        return null;
    }

    /// <summary>
    /// Replaces the single occurrence of oldText. Line breaks are matched as written first, then as CRLF/LF of the field.
    /// The new text takes the line breaks of the text it replaces, or of the field when that is a single line.
    /// </summary>
    private static string? ReplaceOnce(string text, string oldText, string newText, out string? error)
    {
        foreach (var (from, to) in Variants(text, oldText, newText))
        {
            var first = text.IndexOf(from, StringComparison.Ordinal);
            if (first < 0) continue;
            if (text.IndexOf(from, first + 1, StringComparison.Ordinal) >= 0)
            {
                error = "oldText occurs more than once; include more surrounding text";
                return null;
            }
            error = null;
            return string.Concat(text.AsSpan(0, first), WithLineBreaksOf(from.Contains('\n') ? from : text, to), text.AsSpan(first + from.Length));
        }
        error = "oldText was not found (edits apply to the current editor draft, not to proposals that were not applied)";
        return null;
    }

    private static string WithLineBreaksOf(string sample, string value)
    {
        if (!sample.Contains('\n')) return value;
        var lf = value.Replace("\r\n", "\n");
        return sample.Contains("\r\n") ? lf.Replace("\n", "\r\n") : lf;
    }

    private static IEnumerable<(string, string)> Variants(string text, string oldText, string newText)
    {
        yield return (oldText, newText);
        static string Lf(string s) => s.Replace("\r\n", "\n");
        if (text.Contains("\r\n") && !oldText.Contains("\r\n") && oldText.Contains('\n'))
            yield return (Lf(oldText).Replace("\n", "\r\n"), Lf(newText).Replace("\n", "\r\n"));
        else if (!text.Contains("\r\n") && oldText.Contains("\r\n"))
            yield return (Lf(oldText), Lf(newText));
    }

    private static JsonNode? Child(JsonNode current, Step step, out string? error)
    {
        error = null;
        if (step.Key is not null)
        {
            if (current is not JsonObject obj) { error = $"'{step.Key}' is not inside an object"; return null; }
            var key = FindKey(obj, step.Key);
            return key is null ? null : obj[key];
        }
        if (current is not JsonArray arr) { error = "an array step was used on a value that is not an array"; return null; }
        var index = IndexOf(arr, step, out error);
        return index < 0 ? null : arr[index];
    }

    private static int IndexOf(JsonArray arr, Step step, out string? error)
    {
        error = null;
        if (step.Index is { } i)
        {
            if (i >= 0 && i < arr.Count) return i;
            error = $"index {i} is out of range (count {arr.Count})";
            return -1;
        }
        if (step.Field is { } field)
        {
            var found = -1;
            for (var k = 0; k < arr.Count; k++)
            {
                if (arr[k] is not JsonObject item || item[FindKey(item, field) ?? field] is not JsonValue v || !v.TryGetValue<string>(out var s) || s != step.Match) continue;
                if (found >= 0) { error = $"more than one item with {field} '{step.Match}'; use [n]"; return -1; }
                found = k;
            }
            if (found < 0) error = $"no item with {field} '{step.Match}'";
            return found;
        }
        error = "a key step was used on an array";
        return -1;
    }

    private static string? FindKey(JsonObject obj, string key)
    {
        if (obj.ContainsKey(key)) return key;
        foreach (var (k, _) in obj)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return k;
        return null;
    }

    private static string Describe(List<Step> steps, int upTo) =>
        string.Concat(steps.Take(upTo + 1).Select((s, i) =>
            s.Key is not null ? (i == 0 ? s.Key : "." + s.Key) : s.Append ? "[+]" : s.Field is not null ? $"[{s.Field}={s.Match}]" : $"[{s.Index}]"));

    private static (List<Step>? Steps, string? Error) Parse(string path)
    {
        var steps = new List<Step>();
        var i = 0;
        while (i < path.Length)
        {
            if (path[i] == '.')
            {
                if (steps.Count == 0 || i + 1 >= path.Length) return (null, $"invalid path '{path}'");
                i++;
            }
            if (path[i] == '[')
            {
                if (steps.Count == 0) return (null, $"path '{path}' must start with a field name");
                var close = path.IndexOf(']', i);
                if (close < 0) return (null, $"missing ] in path '{path}'");
                var inner = path[(i + 1)..close].Trim();
                if (inner == "+") steps.Add(new Step(null, null, null, null, true));
                else if (int.TryParse(inner, out var index)) steps.Add(new Step(null, index, null, null, false));
                else if (inner.IndexOf('=') is > 0 and var eq && eq < inner.Length - 1 && inner[..eq].Trim().All(char.IsAsciiLetterOrDigit))
                    steps.Add(new Step(null, null, inner[..eq].Trim(), inner[(eq + 1)..].Trim().Trim('"', '\''), false));
                else return (null, $"invalid array step [{inner}] in path '{path}'; use [n], [id=x], [name=x] or [+]");
                i = close + 1;
                continue;
            }
            var end = i;
            while (end < path.Length && path[end] != '.' && path[end] != '[') end++;
            var key = path[i..end].Trim();
            if (key.Length == 0) return (null, $"invalid path '{path}'");
            steps.Add(new Step(key, null, null, null, false));
            i = end;
        }
        return steps.Count == 0 ? (null, "path is required") : (steps, null);
    }
}
