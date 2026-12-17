using Decision.Core.Models;

namespace Decision.Core.Copilot;

public sealed record DecisionBackendAskResult(
    IReadOnlyList<DecisionAnswerDto> Answers,
    string? Model,
    long LatencyMs);

public sealed class DecisionBackendException : Exception
{
    public string ErrorKind { get; }
    public int? RetryAfterMs { get; }

    public DecisionBackendException(string errorKind, string message, int? retryAfterMs = null, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorKind = errorKind;
        RetryAfterMs = retryAfterMs;
    }
}

public interface IDecisionBackend : IAsyncDisposable
{
    Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default);

    Task<DecisionBackendAskResult> AskAsync(
        string contextKind,
        string contextText,
        IReadOnlyList<DecisionQuestionDef> questions,
        string? model = null,
        int timeoutMs = 5000,
        string? purpose = null,
        CancellationToken cancellationToken = default);
}
