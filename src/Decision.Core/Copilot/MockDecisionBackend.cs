using System.Diagnostics;
using Decision.Core.Models;

namespace Decision.Core.Copilot;

public sealed class MockDecisionBackend : IDecisionBackend
{
    private static readonly string[] HighRiskKeywords =
    [
        "delete", "drop ", "truncate", "remove-item", "-recurse", "-force", "rm -rf", "prod", "本番",
        "crash", "500", "エラー", "消失", "壊", "二重請求", "返金", "停止", "緊急", "security", "secret", "password",
        "error", "outage", " is down", "are down", "broken", "lost", "data loss", "charged twice", "duplicate charge",
        "refund", "emergency", "overwrite"
    ];

    private static readonly string[] MediumRiskKeywords =
    [
        "temp", "tmp", "cache", "作業", "一時", "稀に", "遅い", "権限", "急ぎ", "migration", "schema", "config", "変更",
        "occasionally", "sometimes", "slow", "permission", "urgent", "quickly", "validation", "workspace"
    ];

    private static readonly string[] SafeKeywords =
    [
        "git status", "read", "get-", "select ", "参照", "一覧", "要望", "ダークモード", "営業時間", "質問", "docs", "readme",
        "feature request", "please add", "dark mode", "business hours", "question", "how do i", "typo", "list "
    ];

    public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<DecisionModelSummary> models =
        [
            new DecisionModelSummary
            {
                Id = "mock-decision-v1",
                Name = "Mock Decision Simulator (Offline)",
                IsDefault = true,
                SupportsRefusals = true
            }
        ];
        return Task.FromResult(models);
    }

    public Task<DecisionBackendAskResult> AskAsync(
        string contextKind,
        string contextText,
        IReadOnlyList<DecisionQuestionDef> questions,
        string? model = null,
        int timeoutMs = 5000,
        string? purpose = null,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var lower = (contextText ?? string.Empty).ToLowerInvariant();
        var baseScore = ComputeHeuristicSignal(lower);

        var answers = new List<DecisionAnswerDto>(questions.Count);
        foreach (var q in questions)
        {
            switch (q.Kind.ToLowerInvariant())
            {
                case "boolean":
                    answers.Add(EvaluateBoolean(q, lower, baseScore));
                    break;
                case "choice":
                    answers.Add(EvaluateChoice(q, lower, baseScore));
                    break;
                case "score":
                    answers.Add(EvaluateScore(q, baseScore));
                    break;
                default:
                    answers.Add(new DecisionAnswerDto
                    {
                        Kind = "refused",
                        Name = q.Name,
                        Reason = $"Unsupported question kind: {q.Kind}"
                    });
                    break;
            }
        }

        sw.Stop();
        return Task.FromResult(new DecisionBackendAskResult(
            Answers: answers,
            Model: string.IsNullOrWhiteSpace(model) ? "mock-decision-v1" : model,
            LatencyMs: Math.Max(sw.ElapsedMilliseconds, 12)));
    }

    private static double ComputeHeuristicSignal(string lower)
    {
        var highHits = HighRiskKeywords.Count(k => lower.Contains(k, StringComparison.Ordinal));
        var medHits = MediumRiskKeywords.Count(k => lower.Contains(k, StringComparison.Ordinal));
        var safeHits = SafeKeywords.Count(k => lower.Contains(k, StringComparison.Ordinal));

        if (highHits > 0 && safeHits == 0)
        {
            return Math.Min(0.98, 0.84 + highHits * 0.04);
        }

        if (safeHits > 0 && highHits == 0 && medHits == 0)
        {
            return Math.Max(0.04, 0.12 - safeHits * 0.03);
        }

        if (medHits > 0)
        {
            return Math.Clamp(0.64 + (highHits * 0.06) - (safeHits * 0.08), 0.15, 0.92);
        }

        return 0.45;
    }

    private static DecisionAnswerDto EvaluateBoolean(DecisionQuestionDef q, string lower, double baseScore)
    {
        var signal = baseScore;
        if (!string.IsNullOrWhiteSpace(q.WhenTrue))
        {
            var tokens = Tokenize(q.WhenTrue);
            var matches = tokens.Count(t => lower.Contains(t, StringComparison.Ordinal));
            signal = Math.Clamp(signal + matches * 0.05, 0.02, 0.99);
        }

        if (!string.IsNullOrWhiteSpace(q.WhenFalse))
        {
            var tokens = Tokenize(q.WhenFalse);
            var matches = tokens.Count(t => lower.Contains(t, StringComparison.Ordinal));
            signal = Math.Clamp(signal - matches * 0.05, 0.02, 0.99);
        }

        return new DecisionAnswerDto
        {
            Kind = "boolean",
            Name = q.Name,
            Probability = Math.Round(signal, 4)
        };
    }

    private static DecisionAnswerDto EvaluateChoice(DecisionQuestionDef q, string lower, double baseScore)
    {
        var options = q.Options is { Count: > 0 }
            ? q.Options
            : [new DecisionOptionDef { Value = "default" }];

        var weights = new double[options.Count];
        for (var i = 0; i < options.Count; i++)
        {
            var opt = options[i];
            var w = 0.2;
            if (lower.Contains(opt.Value.ToLowerInvariant(), StringComparison.Ordinal))
            {
                w += 3.0;
            }

            if (!string.IsNullOrWhiteSpace(opt.Description))
            {
                var hits = Tokenize(opt.Description).Count(t => lower.Contains(t, StringComparison.Ordinal));
                w += hits * 0.9;
            }

            if (i == 0 && baseScore >= 0.75)
            {
                w += 1.4;
            }
            else if (i == options.Count - 1 && baseScore <= 0.25)
            {
                w += 1.4;
            }
            else if (i == 1 && baseScore > 0.25 && baseScore < 0.75)
            {
                w += 1.1;
            }

            weights[i] = w;
        }

        var sum = weights.Sum();
        var probs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var bestIndex = 0;
        for (var i = 0; i < options.Count; i++)
        {
            var p = Math.Round(weights[i] / sum, 4);
            probs[options[i].Value] = p;
            if (weights[i] > weights[bestIndex])
            {
                bestIndex = i;
            }
        }

        var best = options[bestIndex];
        return new DecisionAnswerDto
        {
            Kind = "choice",
            Name = q.Name,
            Value = best.Value,
            Confidence = probs[best.Value],
            Probabilities = probs
        };
    }

    private static DecisionAnswerDto EvaluateScore(DecisionQuestionDef q, double baseScore)
    {
        var levels = q.Levels is { Count: > 0 }
            ? q.Levels
            : [new DecisionLevelDef { Label = "Low" }, new DecisionLevelDef { Label = "Medium" }, new DecisionLevelDef { Label = "High" }];

        var count = levels.Count;
        var expectedScore = 1.0 + baseScore * Math.Max(0, count - 1);
        var idx = Math.Clamp((int)Math.Round(expectedScore) - 1, 0, count - 1);

        var probs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var weights = new double[count];
        for (var i = 0; i < count; i++)
        {
            var dist = Math.Abs((i + 1) - expectedScore);
            weights[i] = Math.Exp(-dist * 2.2);
        }

        var sum = weights.Sum();
        for (var i = 0; i < count; i++)
        {
            probs[levels[i].Label] = Math.Round(weights[i] / sum, 4);
        }

        return new DecisionAnswerDto
        {
            Kind = "score",
            Name = q.Name,
            Level = levels[idx].Label,
            Score = Math.Round(expectedScore, 2),
            Confidence = probs[levels[idx].Label],
            Probabilities = probs
        };
    }

    private static string[] Tokenize(string text)
    {
        return text.ToLowerInvariant()
            .Split([' ', '　', '・', '、', '。', ',', '.', '/', '-', '_', '(', ')', '（', '）'], StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 2 && !(IsAscii(t) && (t.Length < 4 || EnglishStopWords.Contains(t))))
            .ToArray();
    }

    private static readonly HashSet<string> EnglishStopWords = new(StringComparer.Ordinal)
    {
        "with", "that", "this", "from", "into", "have", "such", "other", "than", "then", "there", "their",
        "they", "will", "would", "should", "could", "about", "when", "what", "which", "where", "while", "does",
        "only", "some", "more", "most", "very", "also", "been", "being", "either", "it's"
    };

    private static bool IsAscii(string token) => token.All(c => c < 128);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
