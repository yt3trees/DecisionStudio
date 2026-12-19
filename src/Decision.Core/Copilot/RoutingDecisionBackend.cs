using System.Diagnostics;
using Decision.Core.Models;
using Decision.Core.Storage;

namespace Decision.Core.Copilot;

/// <summary>
/// Routes requests by model id: "jev-*" (case-insensitive) goes to Jev, any other explicit model to the default (Copilot) backend.
/// With no model, the provider from settings decides (settings are read on every call, so changes apply without restart).
/// </summary>
public sealed class RoutingDecisionBackend : IDecisionBackend
{
    private readonly IDecisionBackend _default;
    private readonly IDecisionBackend _jev;
    private readonly Func<UserSettings>? _settings;

    public RoutingDecisionBackend(IDecisionBackend defaultBackend, IDecisionBackend jevBackend, Func<UserSettings>? settings = null)
    {
        _default = defaultBackend;
        _jev = jevBackend;
        _settings = settings;
    }

    public async Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<DecisionModelSummary>();
        Exception? defaultError = null;
        try
        {
            result.AddRange(await _default.ListModelsAsync(cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            defaultError = ex;
        }

        var jevCount = 0;
        try
        {
            var jevModels = await _jev.ListModelsAsync(cancellationToken);
            jevCount = jevModels.Count;
            result.AddRange(jevModels);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Jev is optional.
        }

        if (defaultError is not null && jevCount == 0)
        {
            throw defaultError;
        }

        return result;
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
        IDecisionBackend target;
        if (string.IsNullOrWhiteSpace(model))
        {
            var settings = _settings?.Invoke();
            if (UserSettingsStore.NormalizeProvider(settings?.DecisionProvider) == UserSettingsStore.ProviderJev)
            {
                target = _jev;
                model = string.IsNullOrWhiteSpace(settings?.JevDefaultModel)
                    ? UserSettingsStore.DefaultJevModel
                    : settings!.JevDefaultModel!.Trim();
            }
            else
            {
                target = _default;
            }
        }
        else
        {
            target = JevDecisionBackend.IsJevModel(model) ? _jev : _default;
        }

        return target.AskAsync(contextKind, contextText, questions, model, timeoutMs, purpose, cancellationToken);
    }

    /// <summary>Checks whether the given provider ("copilot" or "jev") is usable right now.</summary>
    public async Task<DecisionProviderStatus> CheckProviderAsync(string provider, CancellationToken cancellationToken = default)
    {
        var normalized = UserSettingsStore.NormalizeProvider(provider);
        if (normalized == UserSettingsStore.ProviderJev)
        {
            if (_jev is JevDecisionBackend jev)
            {
                return await jev.CheckConnectionAsync(cancellationToken);
            }

            return await CheckViaListModelsAsync(_jev, normalized, cancellationToken);
        }

        return await CheckViaListModelsAsync(_default, normalized, cancellationToken);
    }

    private static async Task<DecisionProviderStatus> CheckViaListModelsAsync(
        IDecisionBackend backend, string provider, CancellationToken cancellationToken)
    {
        var status = new DecisionProviderStatus { Provider = provider, CheckedAt = DateTimeOffset.UtcNow };
        var sw = Stopwatch.StartNew();
        try
        {
            var models = await backend.ListModelsAsync(cancellationToken);
            status.Models = models.ToList();
            if (models.Count > 0)
            {
                status.Ok = true;
                status.Message = $"{models.Count} model(s) available.";
            }
            else
            {
                status.ErrorKind = "noModel";
                status.Message = "Connected, but no decision model is available for this account.";
            }
        }
        catch (DecisionBackendException ex)
        {
            status.ErrorKind = ex.ErrorKind;
            status.Message = Describe(ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            status.ErrorKind = "unavailable";
            status.Message = ex.Message;
        }

        status.LatencyMs = sw.ElapsedMilliseconds;
        return status;
    }

    private static string Describe(DecisionBackendException ex)
    {
        var hint = ex.ErrorKind switch
        {
            "unauthenticated" or "unauthorized" => "Not signed in to GitHub Copilot. Sign in with the GitHub CLI / Copilot and retry.",
            "notEnabled" => "GitHub Copilot decision models are not enabled for this account or organization.",
            "noModel" => "No decision model is available for this account.",
            "rateLimited" => "Rate limited. Retry shortly.",
            "unavailable" => "Could not reach the provider.",
            _ => null
        };
        return hint is null ? ex.Message : $"{hint} ({ex.Message})";
    }

    public async ValueTask DisposeAsync()
    {
        await _default.DisposeAsync();
        await _jev.DisposeAsync();
    }
}
