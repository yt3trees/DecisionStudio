using System.Globalization;
using System.Text.Json;
using Decision.Core.Models;

namespace Decision.Core.Engine;

public sealed record RouteEvaluationOutcome(
    string RouteId,
    string RouteLabel,
    string RouteColor,
    string? PrimaryQuestion,
    double? PrimaryProbability,
    double Threshold,
    double WarnThreshold,
    double? DecisionConfidence = null,
    string? RouteDescription = null,
    string? AgentAction = null);

public static class RouteEvaluator
{
    public static RouteEvaluationOutcome Evaluate(
        DecisionProfile profile,
        IReadOnlyList<DecisionAnswerDto> answers,
        double? thresholdOverride = null,
        IReadOnlyDictionary<string, JsonElement>? inputValues = null)
    {
        var threshold = Math.Clamp(thresholdOverride ?? profile.Threshold, 0.0, 1.0);
        var warnBand = Math.Clamp(profile.WarnBand, 0.0, 1.0);
        var warnThreshold = Math.Max(0.0, Math.Round(threshold - warnBand, 4));

        // First answer wins for duplicate names (e.g. a hand-written mockAnswers list), the same as Matches.
        var answerMap = answers
            .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var primaryQuestion = !string.IsNullOrWhiteSpace(profile.PrimaryQuestion)
            ? profile.PrimaryQuestion
            : profile.Questions.FirstOrDefault(q => string.Equals(q.Kind, "boolean", StringComparison.OrdinalIgnoreCase))?.Name
              ?? profile.Questions.FirstOrDefault()?.Name;

        double? primaryProbability = null;
        if (!string.IsNullOrWhiteSpace(primaryQuestion) && answerMap.TryGetValue(primaryQuestion, out var primaryAns))
        {
            primaryProbability = ExtractNumericValue(primaryAns);
        }

        DecisionRouteDef? matched = null;
        DecisionRouteDef? defaultRoute = null;

        foreach (var route in profile.Routes)
        {
            if (route.Condition.IsDefault)
            {
                defaultRoute ??= route;
                continue;
            }

            if (MatchesCondition(route.Condition, answerMap, threshold, warnThreshold, inputValues))
            {
                matched = route;
                break;
            }
        }

        var chosen = matched ?? defaultRoute ?? profile.Routes.LastOrDefault();
        return new RouteEvaluationOutcome(
            RouteId: chosen?.Id ?? "unknown",
            RouteLabel: chosen?.Label ?? "UNKNOWN",
            RouteColor: chosen?.Color ?? "info",
            PrimaryQuestion: primaryQuestion,
            PrimaryProbability: primaryProbability,
            Threshold: threshold,
            WarnThreshold: warnThreshold,
            DecisionConfidence: ComputeDecisionConfidence(profile, answerMap, primaryQuestion),
            RouteDescription: string.IsNullOrWhiteSpace(chosen?.Description) ? null : chosen.Description,
            AgentAction: AgentActions.Normalize(chosen?.AgentAction));
    }

    /// <summary>Evaluate one condition (e.g. an escalation rule) with the profile's thresholds.</summary>
    public static bool Matches(
        DecisionProfile profile,
        DecisionRouteCondition condition,
        IReadOnlyList<DecisionAnswerDto> answers,
        double? thresholdOverride = null,
        IReadOnlyDictionary<string, JsonElement>? inputValues = null)
    {
        if (condition.IsDefault)
        {
            return true;
        }

        var threshold = Math.Clamp(thresholdOverride ?? profile.Threshold, 0.0, 1.0);
        var warnThreshold = Math.Max(0.0, Math.Round(threshold - Math.Clamp(profile.WarnBand, 0.0, 1.0), 4));
        var answerMap = answers
            .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        return MatchesCondition(condition, answerMap, threshold, warnThreshold, inputValues);
    }

    /// <summary>
    /// Read the input paths the profile's routes and escalation rule reference from a JSON context.
    /// Returns null when nothing is referenced or the context is not JSON.
    /// </summary>
    public static Dictionary<string, JsonElement>? ExtractInputValues(DecisionProfile profile, string? contextKind, string? contextText)
    {
        var paths = profile.Routes.SelectMany(r => r.Condition.ReferencedInputs())
            .Concat(profile.Escalation?.Condition.ReferencedInputs() ?? [])
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (paths.Count == 0 || !string.Equals(contextKind, "json", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(contextText))
        {
            return null;
        }

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(contextText);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }

        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (TryResolvePath(root, path, out var value))
            {
                values[path] = value;
            }
        }

        return values;
    }

    /// <summary>
    /// Evaluate a deterministic input-only condition (such as a pipeline branch condition) without any AI answers.
    /// </summary>
    public static bool MatchesInputOnly(
        DecisionRouteCondition? condition,
        IReadOnlyDictionary<string, JsonElement>? inputValues)
    {
        if (condition is null)
        {
            return false;
        }

        if (condition.IsDefault)
        {
            return true;
        }

        return MatchesCondition(condition, EmptyAnswers, 0.0, 0.0, inputValues);
    }

    /// <summary>
    /// Select the first enabled pipeline branch whose deterministic condition matches the preprocessed record.
    /// Default branches (condition.isDefault) are tried only if no non-default branch matches.
    /// Returns null when no branch matches.
    /// </summary>
    public static PipelineBranchDef? EvaluateBranch(
        IReadOnlyList<PipelineBranchDef>? branches,
        PipelineRecord record)
    {
        if (branches is null || branches.Count == 0)
        {
            return null;
        }

        var enabled = branches.Where(b => b.Enabled).ToList();
        if (enabled.Count == 0)
        {
            return null;
        }

        var paths = enabled
            .Where(b => b.Condition is not null && !b.Condition.IsDefault)
            .SelectMany(b => b.Condition.ReferencedInputs())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var inputValues = paths.Count > 0 ? ExtractRecordInputValues(paths, record) : null;
        PipelineBranchDef? defaultBranch = null;

        foreach (var branch in enabled)
        {
            var cond = branch.Condition;
            if (cond is null)
            {
                continue;
            }

            if (cond.IsDefault)
            {
                defaultBranch ??= branch;
                continue;
            }

            if (MatchesInputOnly(cond, inputValues))
            {
                return branch;
            }
        }

        return defaultBranch;
    }

    /// <summary>
    /// Extract input values referenced by dot-paths from a preprocessed pipeline record.
    /// Resolves against record.Fields (plus _source / _recordId / _index) first, then falls back to JSON contextText.
    /// </summary>
    public static Dictionary<string, JsonElement> ExtractRecordInputValues(
        IEnumerable<string> paths,
        PipelineRecord record)
    {
        var pathList = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct(StringComparer.Ordinal).ToList();
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (pathList.Count == 0)
        {
            return values;
        }

        JsonElement? fieldsRoot = null;
        if (record.Fields is { Count: > 0 })
        {
            try
            {
                fieldsRoot = JsonSerializer.SerializeToElement(record.Fields);
            }
            catch
            {
                fieldsRoot = null;
            }
        }

        JsonElement? contextRoot = null;
        if (string.Equals(record.ContextKind, "json", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(record.ContextText))
        {
            try
            {
                using var doc = JsonDocument.Parse(record.ContextText);
                contextRoot = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                contextRoot = null;
            }
        }

        foreach (var path in pathList)
        {
            if (string.Equals(path, "_source", StringComparison.OrdinalIgnoreCase))
            {
                values[path] = JsonSerializer.SerializeToElement(record.Source);
                continue;
            }
            if (string.Equals(path, "_recordId", StringComparison.OrdinalIgnoreCase))
            {
                values[path] = JsonSerializer.SerializeToElement(record.RecordId);
                continue;
            }
            if (string.Equals(path, "_index", StringComparison.OrdinalIgnoreCase))
            {
                values[path] = JsonSerializer.SerializeToElement(record.Index);
                continue;
            }

            if (fieldsRoot.HasValue && TryResolvePathFlexible(fieldsRoot.Value, path, out var fromFields))
            {
                values[path] = fromFields;
                continue;
            }

            if (contextRoot.HasValue && TryResolvePathFlexible(contextRoot.Value, path, out var fromContext))
            {
                values[path] = fromContext;
            }
        }

        return values;
    }

    private static readonly IReadOnlyDictionary<string, DecisionAnswerDto> EmptyAnswers =
        new Dictionary<string, DecisionAnswerDto>(StringComparer.OrdinalIgnoreCase);

    private static bool TryResolvePathFlexible(JsonElement root, string path, out JsonElement value)
    {
        value = root;
        var trimmedPath = path.Trim();
        if (string.IsNullOrEmpty(trimmedPath))
        {
            return false;
        }

        // First try direct property lookup on root (handles CSV headers containing literal dots like "v1.0").
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty(trimmedPath, out var directExact))
            {
                value = directExact;
                return true;
            }
            if (trimmedPath.Contains('.'))
            {
                foreach (var prop in root.EnumerateObject())
                {
                    if (string.Equals(prop.Name, trimmedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        value = prop.Value;
                        return true;
                    }
                }
            }
        }

        var segments = trimmedPath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        foreach (var segment in segments)
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                var raw = value.GetString();
                if (!string.IsNullOrWhiteSpace(raw) && (raw.TrimStart().StartsWith('{') || raw.TrimStart().StartsWith('[')))
                {
                    try
                    {
                        using var parsed = JsonDocument.Parse(raw);
                        value = parsed.RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        return false;
                    }
                }
            }

            if (value.ValueKind == JsonValueKind.Object)
            {
                if (value.TryGetProperty(segment, out var exact))
                {
                    value = exact;
                    continue;
                }

                var found = false;
                foreach (var prop in value.EnumerateObject())
                {
                    if (string.Equals(prop.Name, segment, StringComparison.OrdinalIgnoreCase))
                    {
                        value = prop.Value;
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    return false;
                }
            }
            else if (value.ValueKind == JsonValueKind.Array
                     && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                     && index < value.GetArrayLength())
            {
                value = value[index];
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryResolvePath(JsonElement root, string path, out JsonElement value)
    {
        value = root;
        foreach (var segment in path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(segment, out var child))
            {
                value = child;
            }
            else if (value.ValueKind == JsonValueKind.Array
                     && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                     && index < value.GetArrayLength())
            {
                value = value[index];
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesInput(DecisionRouteCondition condition, IReadOnlyDictionary<string, JsonElement>? inputValues, double threshold, double warnThreshold)
    {
        if (inputValues is null || !inputValues.TryGetValue(condition.Input!.Trim(), out var value)
            || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return false; // unknown facts never match: a missing check must not approve or block by accident
        }

        var op = (condition.Operator ?? (condition.StringValue is not null ? "eq" : "gte")).ToLowerInvariant();
        if (condition.StringValue is not null)
        {
            if (op is "contains" or "not_contains" && string.IsNullOrEmpty(condition.StringValue))
            {
                return false;
            }
            if (op is "eq" or "neq"
                && value.ValueKind == JsonValueKind.Number
                && double.TryParse(condition.StringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var expectedNum)
                && double.IsFinite(expectedNum))
            {
                return Compare(value.GetDouble(), op, expectedNum);
            }
            var actual = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? string.Empty,
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => value.GetRawText()
            };
            return op switch
            {
                "eq" => string.Equals(actual, condition.StringValue, StringComparison.OrdinalIgnoreCase),
                "neq" => !string.Equals(actual, condition.StringValue, StringComparison.OrdinalIgnoreCase),
                "contains" => actual.Contains(condition.StringValue, StringComparison.OrdinalIgnoreCase),
                "not_contains" => !actual.Contains(condition.StringValue, StringComparison.OrdinalIgnoreCase),
                _ => false
            };
        }

        double? number = value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.True => 1,
            JsonValueKind.False => 0,
            JsonValueKind.Array => value.GetArrayLength(),
            JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) => d,
            _ => null
        };
        if (number is null) return false;
        var target = condition.UseProfileThreshold ? threshold
            : condition.UseProfileWarnThreshold ? warnThreshold
            : condition.Value ?? 0;
        return Compare(number.Value, op, target);
    }

    private static bool Compare(double actual, string op, double target)
    {
        const double eps = 1e-9;
        return op switch
        {
            "gte" => actual + eps >= target,
            "gt" => actual > target + eps,
            "lte" => actual <= target + eps,
            "lt" => actual + eps < target,
            "eq" => Math.Abs(actual - target) <= eps,
            "neq" => Math.Abs(actual - target) > eps,
            _ => false
        };
    }

    /// <summary>
    /// The lowest confidence among the answers the routes read (falls back to the primary question).
    /// A refused answer counts as 0: nothing about it is certain.
    /// </summary>
    private static double? ComputeDecisionConfidence(
        DecisionProfile profile,
        IReadOnlyDictionary<string, DecisionAnswerDto> answers,
        string? primaryQuestion)
    {
        var names = profile.Routes
            .Where(r => !r.Condition.IsDefault)
            .SelectMany(r => r.Condition.ReferencedQuestions())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (names.Count == 0 && !string.IsNullOrWhiteSpace(primaryQuestion))
        {
            names.Add(primaryQuestion);
        }

        double? lowest = null;
        foreach (var name in names)
        {
            if (!answers.TryGetValue(name, out var answer))
            {
                continue;
            }

            var c = AnswerMetrics.Confidence(answer) ?? 0.0;
            lowest = lowest is null ? c : Math.Min(lowest.Value, c);
        }

        return lowest is null ? null : Math.Round(lowest.Value, 4);
    }

    private static bool MatchesCondition(
        DecisionRouteCondition condition,
        IReadOnlyDictionary<string, DecisionAnswerDto> answers,
        double threshold,
        double warnThreshold,
        IReadOnlyDictionary<string, JsonElement>? inputValues = null,
        int depth = 0)
    {
        if (condition.IsCompound)
        {
            // Guard against pathological nesting in hand-written JSON.
            if (depth >= 16) return false;
            if (condition.All is { Count: > 0 } all
                && !all.All(c => MatchesCondition(c, answers, threshold, warnThreshold, inputValues, depth + 1)))
            {
                return false;
            }
            if (condition.Any is { Count: > 0 } any
                && !any.Any(c => MatchesCondition(c, answers, threshold, warnThreshold, inputValues, depth + 1)))
            {
                return false;
            }
            // A question (or input) on the same node is an extra AND term.
            return !condition.IsLeaf
                || MatchesLeaf(condition, answers, threshold, warnThreshold, inputValues);
        }

        return MatchesLeaf(condition, answers, threshold, warnThreshold, inputValues);
    }

    private static bool MatchesLeaf(
        DecisionRouteCondition condition,
        IReadOnlyDictionary<string, DecisionAnswerDto> answers,
        double threshold,
        double warnThreshold,
        IReadOnlyDictionary<string, JsonElement>? inputValues)
    {
        if (!string.IsNullOrWhiteSpace(condition.Input))
        {
            return MatchesInput(condition, inputValues, threshold, warnThreshold);
        }

        if (string.IsNullOrWhiteSpace(condition.Question) || !answers.TryGetValue(condition.Question, out var answer))
        {
            return false;
        }

        if (string.Equals(answer.Kind, "refused", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var op = (condition.Operator ?? (!string.IsNullOrEmpty(condition.StringValue) ? "eq" : "gte")).ToLowerInvariant();

        if (!string.IsNullOrEmpty(condition.StringValue))
        {
            var actualStr = answer.Value ?? answer.Level ?? string.Empty;
            return op switch
            {
                "eq" => string.Equals(actualStr, condition.StringValue, StringComparison.OrdinalIgnoreCase),
                "neq" => !string.Equals(actualStr, condition.StringValue, StringComparison.OrdinalIgnoreCase),
                _ => false
            };
        }

        var actualNum = AnswerMetrics.Get(answer, condition.Field);
        if (actualNum is null)
        {
            return false;
        }

        var target = condition.UseProfileThreshold
            ? threshold
            : condition.UseProfileWarnThreshold
                ? warnThreshold
                : condition.Value ?? threshold;

        const double eps = 1e-9;
        return op switch
        {
            "gte" => actualNum.Value + eps >= target,
            "gt" => actualNum.Value > target + eps,
            "lte" => actualNum.Value <= target + eps,
            "lt" => actualNum.Value + eps < target,
            "eq" => Math.Abs(actualNum.Value - target) <= eps,
            "neq" => Math.Abs(actualNum.Value - target) > eps,
            _ => false
        };
    }

    private static double? ExtractNumericValue(DecisionAnswerDto answer) => AnswerMetrics.Get(answer, null);
}

/// <summary>Numbers that can be read from one answer, for route conditions and calibration.</summary>
public static class AnswerMetrics
{
    public static readonly IReadOnlyList<string> Fields = ["value", "confidence", "margin", "tied"];

    public static bool IsKnownField(string? field) =>
        string.IsNullOrWhiteSpace(field) || Fields.Contains(field.Trim().ToLowerInvariant());

    public static double? Get(DecisionAnswerDto answer, string? field)
    {
        return (string.IsNullOrWhiteSpace(field) ? "value" : field.Trim().ToLowerInvariant()) switch
        {
            "value" => Value(answer),
            "confidence" => Confidence(answer),
            "margin" => Margin(answer),
            "tied" => Tied(answer),
            _ => null
        };
    }

    public static double? Value(DecisionAnswerDto answer)
    {
        return answer.Kind.ToLowerInvariant() switch
        {
            "boolean" => answer.Probability,
            "score" => answer.Score ?? answer.Confidence,
            "choice" => answer.Confidence,
            _ => null
        };
    }

    /// <summary>How sure the model is of its top answer: max(p, 1-p) for boolean, the top probability otherwise.</summary>
    public static double? Confidence(DecisionAnswerDto answer)
    {
        switch (answer.Kind.ToLowerInvariant())
        {
            case "boolean":
                return answer.Probability is { } p ? Math.Max(p, 1 - p) : null;
            case "choice":
            case "score":
                if (answer.Confidence is { } c) return c;
                return answer.Probabilities is { Count: > 0 } probs ? probs.Values.Max() : null;
            default:
                return null;
        }
    }

    /// <summary>Gap between the top two candidates (0 = a coin flip, 1 = unanimous).</summary>
    public static double? Margin(DecisionAnswerDto answer)
    {
        switch (answer.Kind.ToLowerInvariant())
        {
            case "boolean":
                return answer.Probability is { } p ? Math.Abs(2 * p - 1) : null;
            case "choice":
            case "score":
                if (answer.Probabilities is { Count: > 0 } probs)
                {
                    var ordered = probs.Values.OrderByDescending(v => v).ToList();
                    return ordered.Count == 1 ? ordered[0] : ordered[0] - ordered[1];
                }
                return answer.Tied ? 0.0 : null;
            default:
                return null;
        }
    }

    public static double? Tied(DecisionAnswerDto answer)
    {
        return answer.Kind.ToLowerInvariant() switch
        {
            "boolean" => answer.Probability is null ? null : 0.0,
            "choice" or "score" => answer.Tied ? 1.0 : 0.0,
            _ => null
        };
    }
}
