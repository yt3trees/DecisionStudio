using System.Diagnostics;
using Decision.Core.Models;
using Decision.Core.Storage;

namespace Decision.Core.Copilot;

/// <summary>
/// Routes requests by model id: "jev-*" goes to Jev, "openai:*" to OpenAI, "foundry:*" to Microsoft Foundry (all
/// case-insensitive), any other explicit model to the default (Copilot) backend.
/// With no model, the provider from settings decides (settings are read on every call, so changes apply without restart).
/// </summary>
public sealed class RoutingDecisionBackend : IDecisionBackend
{
    private readonly IDecisionBackend _default;
    private readonly IDecisionBackend _jev;
    private readonly IDecisionBackend? _openAi;
    private readonly IDecisionBackend? _foundry;
    private readonly Func<UserSettings>? _settings;

    public RoutingDecisionBackend(
        IDecisionBackend defaultBackend,
        IDecisionBackend jevBackend,
        Func<UserSettings>? settings = null,
        IDecisionBackend? openAiBackend = null,
        IDecisionBackend? foundryBackend = null)
    {
        _default = defaultBackend;
        _jev = jevBackend;
        _settings = settings;
        _openAi = openAiBackend;
        _foundry = foundryBackend;
    }

    /// <summary>The live backend used by the web app, CLI and MCP server, configured from the settings store.</summary>
    public static RoutingDecisionBackend CreateDefault(UserSettingsStore settings, IDecisionBackend? copilot = null) => new(
        copilot ?? new CopilotDecisionBackend(),
        new JevDecisionBackend(settings.GetJevApiKey),
        settings.Load,
        new OpenAiDecisionBackend(OpenAiFlavor.OpenAi, settings.GetOpenAiApiKey, settings.GetOpenAiBaseUrl, settings.GetOpenAiDefaultModel),
        new OpenAiDecisionBackend(OpenAiFlavor.Foundry, settings.GetFoundryApiKey, settings.GetFoundryEndpoint, settings.GetFoundryDefaultDeployment));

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

        var optionalCount = 0;
        foreach (var backend in new[] { _jev, _openAi, _foundry })
        {
            if (backend is null)
            {
                continue;
            }

            try
            {
                var models = await backend.ListModelsAsync(cancellationToken);
                optionalCount += models.Count;
                result.AddRange(models);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Jev, OpenAI and Foundry are optional.
            }
        }

        if (defaultError is not null && optionalCount == 0)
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
            switch (UserSettingsStore.NormalizeProvider(settings?.DecisionProvider))
            {
                case UserSettingsStore.ProviderJev:
                    target = _jev;
                    model = string.IsNullOrWhiteSpace(settings?.JevDefaultModel)
                        ? UserSettingsStore.DefaultJevModel
                        : settings!.JevDefaultModel!.Trim();
                    break;
                case UserSettingsStore.ProviderOpenAi:
                    // A blank model lets the backend use its own default (settings, then gpt-4.1-mini).
                    target = Require(_openAi, "OpenAI");
                    break;
                case UserSettingsStore.ProviderFoundry:
                    target = Require(_foundry, "Microsoft Foundry");
                    break;
                default:
                    target = _default;
                    break;
            }
        }
        else if (JevDecisionBackend.IsJevModel(model))
        {
            target = _jev;
        }
        else if (OpenAiDecisionBackend.IsOpenAiModel(model))
        {
            target = Require(_openAi, "OpenAI");
        }
        else if (OpenAiDecisionBackend.IsFoundryModel(model))
        {
            target = Require(_foundry, "Microsoft Foundry");
        }
        else
        {
            target = _default;
        }

        return target.AskAsync(contextKind, contextText, questions, model, timeoutMs, purpose, cancellationToken);
    }

    private static IDecisionBackend Require(IDecisionBackend? backend, string name) =>
        backend ?? throw new DecisionBackendException("unavailable", $"{name} is not configured in this host.");

    /// <summary>Checks whether the given provider ("copilot", "jev", "openai" or "foundry") is usable right now.</summary>
    public async Task<DecisionProviderStatus> CheckProviderAsync(string provider, CancellationToken cancellationToken = default)
    {
        var normalized = UserSettingsStore.NormalizeProvider(provider);
        if (normalized is UserSettingsStore.ProviderOpenAi or UserSettingsStore.ProviderFoundry)
        {
            var backend = normalized == UserSettingsStore.ProviderOpenAi ? _openAi : _foundry;
            if (backend is OpenAiDecisionBackend oa)
            {
                return await oa.CheckConnectionAsync(cancellationToken);
            }

            if (backend is null)
            {
                return new DecisionProviderStatus
                {
                    Provider = normalized,
                    CheckedAt = DateTimeOffset.UtcNow,
                    ErrorKind = "unavailable",
                    Message = "Not configured in this host."
                };
            }

            return await CheckViaListModelsAsync(backend, normalized, cancellationToken);
        }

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
        if (_openAi is not null) await _openAi.DisposeAsync();
        if (_foundry is not null) await _foundry.DisposeAsync();
    }
}
