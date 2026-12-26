namespace Decision.Core.Learn;

/// <summary>One measured row: what the person decided, and what the AI answered and how surely.</summary>
public sealed record LearnScore(string Truth, LearnAnswer Answer);

public sealed record LearnKindCount(string Label, int Auto, int Match, int Look);

/// <summary>What happens when the AI is trusted from this certainty up. Line above 1 trusts it with nothing.</summary>
public sealed record LearnLine(double Line, int Auto, int Match, int Look, List<LearnKindCount> Kinds);

public static class LearnMath
{
    public const double TrustNothing = 1.01;
    public const double RecommendedAccuracy = 0.95;
    public const int RecommendedMinimum = 10;
    private const double Eps = 1e-9;

    /// <summary>The same rule as the saved profile's first route: unsure, evenly split or unanswered goes to a person.</summary>
    public static bool Delegated(LearnAnswer answer, double line) =>
        answer.Label is not null && !answer.Tied && answer.Margin > Eps && answer.Confidence + Eps >= line;

    public static bool Same(string? a, string? b) => a is not null && b is not null && LearnTable.Fold(a) == LearnTable.Fold(b);

    /// <summary>Every line that changes a number, from the most careful to the one that trusts the most.</summary>
    public static List<LearnLine> Lines(IReadOnlyList<LearnScore> scores, IReadOnlyList<string> labels)
    {
        var lines = scores.Where(s => Delegated(s.Answer, 0))
            .Select(s => Math.Floor(s.Answer.Confidence * 100 + 1e-6) / 100)
            .Distinct().OrderDescending().Prepend(TrustNothing);
        return lines.Select(line =>
        {
            var kinds = labels.Select(label =>
            {
                var of = scores.Where(s => Same(s.Truth, label)).ToList();
                var auto = of.Where(s => Delegated(s.Answer, line)).ToList();
                return new LearnKindCount(label, auto.Count, auto.Count(s => Same(s.Answer.Label, s.Truth)), of.Count - auto.Count);
            }).ToList();
            var all = scores.Where(s => Delegated(s.Answer, line)).ToList();
            return new LearnLine(line, all.Count, all.Count(s => Same(s.Answer.Label, s.Truth)), scores.Count - all.Count, kinds);
        }).ToList();
    }

    /// <summary>The line that hands over the most while at least 95% of it matches. Null when no line with 10 rows or more does.</summary>
    public static int? Recommended(IReadOnlyList<LearnLine> lines)
    {
        int? best = null;
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (l.Auto < RecommendedMinimum || l.Match + Eps < l.Auto * RecommendedAccuracy) continue;
            if (best is null || l.Auto > lines[best.Value].Auto) best = i;
        }

        return best;
    }
}
