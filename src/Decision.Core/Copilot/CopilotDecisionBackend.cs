using System.Diagnostics;
using System.Text.Json;
using Decision.Core.Models;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Decision.Core.Copilot;

public sealed class CopilotDecisionBackend : IDecisionBackend
{
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private CopilotClient? _client;
    private bool _disposed;

    private async Task<CopilotClient> EnsureStartedAsync(CancellationToken cancellationToken)
    {
        if (_client is not null)
        {
            return _client;
        }

        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_client is not null)
            {
                return _client;
            }

            var client = new CopilotClient(new CopilotClientOptions
            {
                Mode = CopilotClientMode.CodingAgent
            });
            await client.StartAsync(cancellationToken);
            _client = client;
            return _client;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var client = await EnsureStartedAsync(cancellationToken);
            var models = await client.ListDecisionModelsAsync(cancellationToken);
            return models.Select(m => new DecisionModelSummary
            {
                Id = m.Id,
                Name = m.Name,
                IsDefault = m.IsDefault,
                SupportsRefusals = m.SupportsRefusals
            }).ToList();
        }
        catch (DecisionException ex)
        {
            throw ToBackendException(ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new DecisionBackendException("unavailable", ex.Message, innerException: ex);
        }
    }

    public async Task<DecisionBackendAskResult> AskAsync(
        string contextKind,
        string contextText,
        IReadOnlyList<DecisionQuestionDef> questions,
        string? model = null,
        int timeoutMs = 5000,
        string? purpose = null,
        CancellationToken cancellationToken = default)
    {
        if (questions.Count == 0)
        {
            throw new DecisionBackendException("invalidRequest", "At least one question is required.");
        }

        var sdkContext = BuildContext(contextKind, contextText);
        var sdkQuestions = questions.Select(BuildQuestion).ToList();
        var clampedTimeout = Math.Clamp(timeoutMs <= 0 ? 5000 : timeoutMs, 250, 30000);

        const int maxRetries = 2;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var client = await EnsureStartedAsync(cancellationToken);
                var sw = Stopwatch.StartNew();
                var result = await client.Decisions.AskAsync(
                    sdkContext,
                    sdkQuestions,
                    selectionId: null,
                    gitHubToken: null,
                    model: string.IsNullOrWhiteSpace(model) ? null : model,
                    timeoutMs: clampedTimeout,
                    purpose: string.IsNullOrWhiteSpace(purpose) ? "decision-studio" : purpose,
                    cancellationToken: cancellationToken);
                sw.Stop();

                var answers = result.Answers.Select(a => RestoreChoiceValues(MapAnswer(a), questions)).ToList();
                return new DecisionBackendAskResult(
                    Answers: answers,
                    Model: string.IsNullOrWhiteSpace(model) ? "default" : model,
                    LatencyMs: sw.ElapsedMilliseconds);
            }
            catch (DecisionException ex) when (ex.Kind == DecisionErrorKind.RateLimited && attempt < maxRetries)
            {
                var delayMs = ex.ErrorData.RetryAfterMs is not null
                    ? Math.Clamp(Convert.ToInt32(ex.ErrorData.RetryAfterMs), 200, 3000)
                    : 500 * (attempt + 1);
                await Task.Delay(delayMs, cancellationToken);
            }
            catch (DecisionException ex)
            {
                throw ToBackendException(ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new DecisionBackendException("unavailable", ex.Message, innerException: ex);
            }
        }
    }

    private static DecisionContext BuildContext(string contextKind, string contextText)
    {
        if (string.Equals(contextKind, "json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var doc = JsonDocument.Parse(contextText);
                return new DecisionContextJson { Value = doc.RootElement.Clone() };
            }
            catch (JsonException ex)
            {
                throw new DecisionBackendException("invalidRequest", $"Context JSON is invalid: {ex.Message}", innerException: ex);
            }
        }

        return new DecisionContextText { Text = contextText ?? string.Empty };
    }

    private static DecisionQuestion BuildQuestion(DecisionQuestionDef def)
    {
        return def.Kind.ToLowerInvariant() switch
        {
            "boolean" => new DecisionQuestionBoolean
            {
                Name = def.Name,
                Instructions = def.Instructions,
                WhenTrue = string.IsNullOrWhiteSpace(def.WhenTrue) ? null : def.WhenTrue,
                WhenFalse = string.IsNullOrWhiteSpace(def.WhenFalse) ? null : def.WhenFalse
            },
            "choice" => new DecisionQuestionChoice
            {
                Name = def.Name,
                Instructions = def.Instructions,
                Options = SendableOptions(def.Options ?? []).Select(o => new DecisionOption
                {
                    Value = o.Value,
                    Description = string.IsNullOrWhiteSpace(o.Description) ? null : o.Description
                }).ToList()
            },
            "score" => new DecisionQuestionScore
            {
                Name = def.Name,
                Instructions = def.Instructions,
                Levels = (def.Levels ?? []).Select(l => new DecisionLevel
                {
                    Label = l.Label,
                    Description = string.IsNullOrWhiteSpace(l.Description) ? null : l.Description
                }).ToList()
            },
            _ => throw new DecisionBackendException("invalidRequest", $"Unsupported question kind: {def.Kind}")
        };
    }

    /// <summary>
    /// The API rejects a whole request when an option value has anything but ASCII letters, digits and _ - . / : (at most 64).
    /// Values such as 「急ぎ」 are sent under a stand-in, with the real value in the description, and put back in the answer.
    /// </summary>
    public static IReadOnlyList<DecisionOptionDef> SendableOptions(IReadOnlyList<DecisionOptionDef> options) =>
        options.All(o => IsSendable(o.Value))
            ? options
            : options.Select((o, i) => new DecisionOptionDef
            {
                Value = $"option-{i + 1}",
                Description = string.IsNullOrWhiteSpace(o.Description) ? o.Value : $"{o.Value}: {o.Description}"
            }).ToList();

    public static DecisionAnswerDto RestoreChoiceValues(DecisionAnswerDto answer, IReadOnlyList<DecisionQuestionDef> questions)
    {
        if (answer.Kind != "choice"
            || questions.FirstOrDefault(q => q.Name == answer.Name)?.Options is not { } options
            || options.All(o => IsSendable(o.Value)))
        {
            return answer;
        }

        var sent = SendableOptions(options);
        string? Restore(string? value)
        {
            for (var i = 0; i < sent.Count; i++)
            {
                if (sent[i].Value == value) return options[i].Value;
            }
            return value;
        }

        answer.Value = Restore(answer.Value);
        answer.Probabilities = answer.Probabilities?.ToDictionary(p => Restore(p.Key)!, p => p.Value);
        return answer;
    }

    private static bool IsSendable(string? value) =>
        value is { Length: > 0 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '/' or ':');

    /// <summary>
    /// Puts an SDK answer on the same scale as the other backends: score is 1-based (the SDK gives a zero-based position),
    /// and confidence is the top probability. The SDK's Confidence is (p_max - 1/n) / (1 - 1/n), so it is not used;
    /// without probabilities the confidence stays unknown (null).
    /// </summary>
    public static DecisionAnswerDto MapAnswer(DecisionAnswer answer)
    {
        return answer switch
        {
            DecisionAnswerBoolean b => new DecisionAnswerDto
            {
                Kind = "boolean",
                Name = b.Name,
                Probability = b.Probability
            },
            DecisionAnswerChoice c => new DecisionAnswerDto
            {
                Kind = "choice",
                Name = c.Name,
                Value = c.Value,
                Confidence = c.Probabilities is { Count: > 0 } cp ? cp.Max(p => p.Probability) : null,
                Tied = c.Tied,
                Probabilities = c.Probabilities?.ToDictionary(p => p.Value, p => p.Probability)
            },
            DecisionAnswerScore s => new DecisionAnswerDto
            {
                Kind = "score",
                Name = s.Name,
                Level = s.Level,
                Score = s.Score + 1,
                Confidence = s.Probabilities is { Count: > 0 } sp ? sp.Max(p => p.Probability) : null,
                Tied = s.Tied,
                Probabilities = s.Probabilities?.ToDictionary(p => p.Label, p => p.Probability)
            },
            DecisionAnswerRefused r => new DecisionAnswerDto
            {
                Kind = "refused",
                Name = r.Name,
                Reason = "Refused by decision model"
            },
            _ => new DecisionAnswerDto
            {
                Kind = "refused",
                Name = "unknown",
                Reason = $"Unexpected answer type: {answer.GetType().Name}"
            }
        };
    }

    private static DecisionBackendException ToBackendException(DecisionException ex)
    {
        int? retryMs = ex.ErrorData.RetryAfterMs is not null
            ? Convert.ToInt32(ex.ErrorData.RetryAfterMs)
            : null;
        return new DecisionBackendException(ex.Kind.Value, ex.Message, retryMs, ex);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_client is not null)
        {
            await _client.DisposeAsync();
            _client = null;
        }

        _initLock.Dispose();
    }
}
