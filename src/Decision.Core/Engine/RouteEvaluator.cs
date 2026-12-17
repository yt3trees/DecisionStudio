using Decision.Core.Models;

namespace Decision.Core.Engine;

public sealed record RouteEvaluationOutcome(
    string RouteId,
    string RouteLabel,
    string RouteColor,
    string? PrimaryQuestion,
    double? PrimaryProbability,
    double Threshold,
    double WarnThreshold);

public static class RouteEvaluator
{
    public static RouteEvaluationOutcome Evaluate(
        DecisionProfile profile,
        IReadOnlyList<DecisionAnswerDto> answers,
        double? thresholdOverride = null)
    {
        var threshold = Math.Clamp(thresholdOverride ?? profile.Threshold, 0.0, 1.0);
        var warnBand = Math.Clamp(profile.WarnBand, 0.0, 1.0);
        var warnThreshold = Math.Max(0.0, Math.Round(threshold - warnBand, 4));

        var answerMap = answers.ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);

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

            if (MatchesCondition(route.Condition, answerMap, threshold, warnThreshold))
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
            WarnThreshold: warnThreshold);
    }

    private static bool MatchesCondition(
        DecisionRouteCondition condition,
        IReadOnlyDictionary<string, DecisionAnswerDto> answers,
        double threshold,
        double warnThreshold,
        int depth = 0)
    {
        if (condition.IsCompound)
        {
            // Guard against pathological nesting in hand-written JSON.
            if (depth >= 16) return false;
            if (condition.All is { Count: > 0 } all
                && !all.All(c => MatchesCondition(c, answers, threshold, warnThreshold, depth + 1)))
            {
                return false;
            }
            if (condition.Any is { Count: > 0 } any
                && !any.Any(c => MatchesCondition(c, answers, threshold, warnThreshold, depth + 1)))
            {
                return false;
            }
            // A question on the same node is an extra AND term.
            return string.IsNullOrWhiteSpace(condition.Question)
                || MatchesLeaf(condition, answers, threshold, warnThreshold);
        }

        return MatchesLeaf(condition, answers, threshold, warnThreshold);
    }

    private static bool MatchesLeaf(
        DecisionRouteCondition condition,
        IReadOnlyDictionary<string, DecisionAnswerDto> answers,
        double threshold,
        double warnThreshold)
    {
        if (string.IsNullOrWhiteSpace(condition.Question) || !answers.TryGetValue(condition.Question, out var answer))
        {
            return false;
        }

        if (string.Equals(answer.Kind, "refused", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var op = (condition.Operator ?? "gte").ToLowerInvariant();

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

        var actualNum = ExtractNumericValue(answer);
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

    private static double? ExtractNumericValue(DecisionAnswerDto answer)
    {
        return answer.Kind.ToLowerInvariant() switch
        {
            "boolean" => answer.Probability,
            "score" => answer.Score ?? answer.Confidence,
            "choice" => answer.Confidence,
            _ => null
        };
    }
}
