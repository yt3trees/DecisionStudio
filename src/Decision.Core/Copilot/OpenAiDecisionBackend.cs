using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Decision.Core.Models;

namespace Decision.Core.Copilot;

/// <summary>Which decision service an <see cref="OpenAiDecisionBackend"/> talks to.</summary>
public enum OpenAiFlavor
{
    /// <summary>OpenAI Decisions API (POST {base}/decisions, model gpt-6-luna): Bearer key.</summary>
    OpenAi,

    /// <summary>Microsoft Foundry Microsoft-Decision (POST {resource}/providers/microsoft/v1/systemone): "api-key" header, deployment name as the model.</summary>
    Foundry
}

/// <summary>
/// Decision backend for the decision-only APIs of OpenAI and Microsoft Foundry. Chat models are not used:
/// OpenAI goes to the Decisions API (gpt-6-luna) and Foundry to a Microsoft-Decision deployment (Microsoft-Decision-1.1).
/// Both return typed answers with calibrated probabilities, so all questions are sent in one request.
/// Model ids use the prefixes "openai:" and "foundry:"; the prefix is removed before the request.
/// </summary>
public sealed class OpenAiDecisionBackend : IDecisionBackend
{
    public const string OpenAiPrefix = "openai:";
    public const string FoundryPrefix = "foundry:";
    public const string OpenAiKeyEnvVar = "OPENAI_API_KEY";
    public const string OpenAiBaseUrlEnvVar = "OPENAI_BASE_URL";
    public const string FoundryKeyEnvVar = "AZURE_OPENAI_API_KEY";
    public const string FoundryEndpointEnvVar = "AZURE_OPENAI_ENDPOINT";
    public const string AllowInsecureHttpEnvVar = "DECISION_ALLOW_INSECURE_HTTP";
    public const string DefaultOpenAiBaseUrl = "https://api.openai.com/v1";

    /// <summary>The OpenAI decision model. The Decisions API supports only this model today.</summary>
    public const string DefaultOpenAiModel = "gpt-6-luna";

    /// <summary>The Microsoft-Decision path under a Foundry resource root.</summary>
    public const string FoundryDecisionPath = "/providers/microsoft/v1/systemone";

    /// <summary>Choice limits of the decision APIs.</summary>
    public const int MinOptions = 2;
    public const int MaxOptions = 255;

    /// <summary>The model id GitHub Copilot and model gateways use for gpt-6-luna.</summary>
    private const string GatewayLunaId = "gpt-6-luna-decisions";

    internal static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMinutes(5);

    internal static SocketsHttpHandler CreateHttpHandler() => new()
    {
        PooledConnectionLifetime = ConnectionLifetime
    };

    private readonly OpenAiFlavor _flavor;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Func<string?>? _apiKeyProvider;
    private readonly Func<string?>? _endpointProvider;
    private readonly Func<string?>? _defaultModelProvider;

    /// <param name="flavor">OpenAI or Foundry.</param>
    /// <param name="apiKeyProvider">Resolved on every call (the key saved in settings). Falls back to the flavor's key environment variable.</param>
    /// <param name="endpointProvider">OpenAI: base URL override (default https://api.openai.com/v1, then OPENAI_BASE_URL). Foundry: the resource endpoint (then AZURE_OPENAI_ENDPOINT).</param>
    /// <param name="defaultModelProvider">OpenAI: default decision model (gpt-6-luna). Foundry: the Microsoft-Decision deployment name.</param>
    /// <param name="http">Optional HttpClient (tests).</param>
    public OpenAiDecisionBackend(
        OpenAiFlavor flavor,
        Func<string?>? apiKeyProvider = null,
        Func<string?>? endpointProvider = null,
        Func<string?>? defaultModelProvider = null,
        HttpClient? http = null)
    {
        _flavor = flavor;
        _apiKeyProvider = apiKeyProvider;
        _endpointProvider = endpointProvider;
        _defaultModelProvider = defaultModelProvider;
        _http = http ?? new HttpClient(CreateHttpHandler());
        _ownsHttp = http is null;
    }

    public OpenAiFlavor Flavor => _flavor;

    public string ProviderId => _flavor == OpenAiFlavor.Foundry ? "foundry" : "openai";

    private string DisplayName => _flavor == OpenAiFlavor.Foundry ? "Microsoft Foundry" : "OpenAI";

    private string Prefix => _flavor == OpenAiFlavor.Foundry ? FoundryPrefix : OpenAiPrefix;

    private string KeyEnvVar => _flavor == OpenAiFlavor.Foundry ? FoundryKeyEnvVar : OpenAiKeyEnvVar;

    public static bool IsOpenAiModel(string? model) => HasPrefix(model, OpenAiPrefix);

    public static bool IsFoundryModel(string? model) => HasPrefix(model, FoundryPrefix);

    private static bool HasPrefix(string? model, string prefix) =>
        !string.IsNullOrWhiteSpace(model) && model.Trim().StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Removes a leading "openai:" or "foundry:" prefix.</summary>
    public static string StripPrefix(string model)
    {
        var m = model.Trim();
        foreach (var prefix in new[] { OpenAiPrefix, FoundryPrefix })
        {
            if (m.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return m[prefix.Length..].Trim();
            }
        }

        return m;
    }

    /// <summary>
    /// The OpenAI decision model to request. Blank, a chat model saved by an older version (gpt-4.1-mini and so on) and the
    /// gateway id "gpt-6-luna-decisions" all become gpt-6-luna; any other id is kept so newer decision models still work.
    /// </summary>
    public static string NormalizeOpenAiModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return DefaultOpenAiModel;
        }

        var m = StripPrefix(model);
        if (m.Length == 0 || string.Equals(m, GatewayLunaId, StringComparison.OrdinalIgnoreCase) || IsLegacyChatModel(m))
        {
            return DefaultOpenAiModel;
        }

        return m;
    }

    /// <summary>Chat models the chat-completions version of this backend suggested. They cannot answer the Decisions API.</summary>
    public static bool IsLegacyChatModel(string model)
    {
        var m = model.Trim();
        return m.StartsWith("gpt-4", StringComparison.OrdinalIgnoreCase)
            || m.StartsWith("gpt-3", StringComparison.OrdinalIgnoreCase)
            || m.StartsWith("chatgpt", StringComparison.OrdinalIgnoreCase);
    }

    private string? ApiKey
    {
        get
        {
            var key = _apiKeyProvider?.Invoke();
            if (string.IsNullOrWhiteSpace(key))
            {
                key = Environment.GetEnvironmentVariable(KeyEnvVar);
            }

            return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
        }
    }

    private string? DefaultModel
    {
        get
        {
            var m = _defaultModelProvider?.Invoke();
            if (_flavor == OpenAiFlavor.OpenAi)
            {
                return NormalizeOpenAiModel(m);
            }

            return string.IsNullOrWhiteSpace(m) ? null : StripPrefix(m);
        }
    }

    private string? ResolveModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return DefaultModel;
        }

        return _flavor == OpenAiFlavor.OpenAi ? NormalizeOpenAiModel(model) : StripPrefix(model);
    }

    public static bool IsInsecureHttpAllowed()
    {
        var value = Environment.GetEnvironmentVariable(AllowInsecureHttpEnvVar)?.Trim();
        return string.Equals(value, "1", StringComparison.Ordinal)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAllowedEndpointUri(Uri uri)
    {
        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return uri.IsLoopback || IsInsecureHttpAllowed();
        }

        return false;
    }

    public static bool IsAllowedEndpointUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
        && !string.IsNullOrEmpty(uri.Host)
        && IsAllowedEndpointUri(uri);

    private string? RawConfiguredEndpoint()
    {
        var configured = _endpointProvider?.Invoke();
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = Environment.GetEnvironmentVariable(_flavor == OpenAiFlavor.OpenAi ? OpenAiBaseUrlEnvVar : FoundryEndpointEnvVar);
        }

        return string.IsNullOrWhiteSpace(configured) ? null : configured.Trim();
    }

    private string MissingOrRejectedEndpointMessage()
    {
        var raw = RawConfiguredEndpoint();
        if (raw is not null)
        {
            var withScheme = raw.Contains("://", StringComparison.Ordinal) ? raw : "https://" + raw;
            if (Uri.TryCreate(withScheme, UriKind.Absolute, out var uri)
                && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !uri.IsLoopback
                && !IsInsecureHttpAllowed())
            {
                return $"{DisplayName} endpoint must use https:// for non-loopback hosts (set {AllowInsecureHttpEnvVar}=1 to allow plaintext http://): {raw}";
            }

            return $"Invalid {DisplayName} endpoint: {raw}";
        }

        return _flavor == OpenAiFlavor.Foundry
            ? $"Microsoft Foundry endpoint is not set. Enter it in settings or set {FoundryEndpointEnvVar}."
            : $"OpenAI base URL is invalid or not set.";
    }

    /// <summary>
    /// OpenAI: the API root that "/decisions" and "/models" are appended to. Foundry: the resource root that
    /// <see cref="FoundryDecisionPath"/> is appended to, or null when no endpoint is set or when non-loopback http:// is rejected.
    /// </summary>
    public string? BaseUrl
    {
        get
        {
            var configured = RawConfiguredEndpoint();
            if (_flavor == OpenAiFlavor.OpenAi)
            {
                var candidate = (string.IsNullOrWhiteSpace(configured) ? DefaultOpenAiBaseUrl : configured).TrimEnd('/');
                return IsAllowedEndpointUrl(candidate) ? candidate : null;
            }

            return NormalizeFoundryEndpoint(configured);
        }
    }

    /// <summary>The URL a decision request is posted to.</summary>
    private static string DecisionUrl(OpenAiFlavor flavor, string baseUrl) =>
        flavor == OpenAiFlavor.Foundry ? baseUrl + FoundryDecisionPath : baseUrl + "/decisions";

    /// <summary>
    /// Accepts any endpoint copied from the Foundry / Azure portal (https://res.services.ai.azure.com/,
    /// https://res.services.ai.azure.com/api/projects/p, .../openai/v1, .../providers/microsoft/v1/systemone)
    /// and returns the resource root (scheme and host) that the Microsoft-Decision path is appended to.
    /// </summary>
    public static string? NormalizeFoundryEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return null;
        }

        var text = endpoint.Trim();
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host) || !IsAllowedEndpointUri(uri))
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Authority);
    }

    private void ApplyAuth(HttpRequestMessage request, string apiKey)
    {
        if (_flavor == OpenAiFlavor.Foundry)
        {
            request.Headers.Add("api-key", apiKey);
        }
        else
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
    }

    /// <summary>Offers only the decision model: gpt-6-luna for OpenAI, the configured deployment for Foundry.</summary>
    public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        if (ApiKey is null || BaseUrl is null || DefaultModel is not { } model)
        {
            return Task.FromResult<IReadOnlyList<DecisionModelSummary>>([]);
        }

        return Task.FromResult<IReadOnlyList<DecisionModelSummary>>([Summary(model)]);
    }

    private DecisionModelSummary Summary(string model) => new()
    {
        Id = Prefix + model,
        Name = $"{DisplayName} {model}",
        IsDefault = false,
        SupportsRefusals = true
    };

    /// <summary>
    /// Connectivity check. OpenAI: GET {base}/models with the key (no billable request) and whether the decision model is
    /// offered. Foundry has no listing for deployments, so it sends one tiny yes/no question to the deployment.
    /// </summary>
    public async Task<DecisionProviderStatus> CheckConnectionAsync(CancellationToken cancellationToken = default)
    {
        var status = new DecisionProviderStatus { Provider = ProviderId, CheckedAt = DateTimeOffset.UtcNow };
        var apiKey = ApiKey;
        if (apiKey is null)
        {
            status.ErrorKind = "unauthorized";
            status.Message = $"{DisplayName} API key is not set. Enter it in settings or set {KeyEnvVar}.";
            return status;
        }

        var baseUrl = BaseUrl;
        if (baseUrl is null)
        {
            status.ErrorKind = "invalidRequest";
            status.Message = MissingOrRejectedEndpointMessage();
            return status;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            if (_flavor == OpenAiFlavor.Foundry)
            {
                if (DefaultModel is not { } deployment)
                {
                    status.ErrorKind = "invalidRequest";
                    status.Message = "Enter the name of your Microsoft-Decision deployment (for example Microsoft-Decision-1.1).";
                    return status;
                }

                await AskAsync("text", "Connection check.", [new DecisionQuestionDef { Kind = "boolean", Name = "ok", Instructions = "Is this text a connection check?" }],
                    FoundryPrefix + deployment, 10000, null, cancellationToken);
                sw.Stop();
                status.LatencyMs = sw.ElapsedMilliseconds;
                status.Ok = true;
                status.Message = $"Microsoft-Decision deployment '{deployment}' answered.";
                status.Models = [Summary(deployment)];
                return status;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(10000);
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/models");
            ApplyAuth(request, apiKey);
            using var response = await _http.SendAsync(request, timeoutCts.Token);
            var text = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            sw.Stop();
            status.LatencyMs = sw.ElapsedMilliseconds;
            if (!response.IsSuccessStatusCode)
            {
                var ex = MapHttpError(response, text, (int)response.StatusCode);
                status.ErrorKind = ex.ErrorKind;
                status.Message = ex.ErrorKind == "unauthorized" ? $"The OpenAI API key was rejected. ({ex.Message})" : ex.Message;
                return status;
            }

            var model = DefaultModel!;
            var ids = ParseModelIds(text);
            status.Ok = true;
            status.Models = [Summary(model)];
            status.Message = ids.Count == 0 || ids.Contains(model, StringComparer.OrdinalIgnoreCase)
                ? $"Connected to OpenAI. Decision model: {model}."
                : $"Connected to OpenAI, but this key's model list does not include {model}. The Decisions API may not be enabled for this organization.";
        }
        catch (DecisionBackendException ex)
        {
            status.LatencyMs = sw.ElapsedMilliseconds;
            status.ErrorKind = ex.ErrorKind;
            status.Message = ex.Message;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            status.LatencyMs = sw.ElapsedMilliseconds;
            status.ErrorKind = "timeout";
            status.Message = $"{DisplayName} did not respond in time.";
        }
        catch (HttpRequestException ex)
        {
            status.LatencyMs = sw.ElapsedMilliseconds;
            status.ErrorKind = "unavailable";
            status.Message = ex.Message;
        }

        return status;
    }

    private static List<string> ParseModelIds(string text)
    {
        var ids = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    {
                        ids.Add(id.GetString()!);
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return ids;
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

        if (questions.Select(q => q.Name).Distinct(StringComparer.Ordinal).Count() != questions.Count)
        {
            throw new DecisionBackendException("invalidRequest", "Duplicate question names.");
        }

        var apiKey = ApiKey
            ?? throw new DecisionBackendException("unauthorized", $"{KeyEnvVar} is not set. Set the {DisplayName} API key (settings or environment variable).");
        var baseUrl = BaseUrl
            ?? throw new DecisionBackendException("invalidRequest", MissingOrRejectedEndpointMessage());
        var requestedModel = ResolveModel(model);
        if (string.IsNullOrWhiteSpace(requestedModel))
        {
            throw new DecisionBackendException("invalidRequest", "No Microsoft-Decision deployment is set. Enter the deployment name in settings or use model \"foundry:<deployment>\".");
        }

        var body = _flavor == OpenAiFlavor.Foundry
            ? BuildFoundryRequestBody(requestedModel, contextKind, contextText, questions)
            : BuildOpenAiRequestBody(requestedModel, contextKind, contextText, questions);
        var clampedTimeout = Math.Clamp(timeoutMs <= 0 ? 5000 : timeoutMs, 250, 30000);

        var sw = Stopwatch.StartNew();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(clampedTimeout);
        string text;
        try
        {
            text = await PostAsync(apiKey, DecisionUrl(_flavor, baseUrl), body, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DecisionBackendException("timeout", $"{DisplayName} request timed out after {clampedTimeout} ms.");
        }
        catch (HttpRequestException ex)
        {
            throw new DecisionBackendException("unavailable", ex.Message, innerException: ex);
        }

        var answers = _flavor == OpenAiFlavor.Foundry
            ? ParseFoundryAnswers(text, questions)
            : ParseOpenAiAnswers(text, questions);
        sw.Stop();
        return new DecisionBackendAskResult(answers, Prefix + requestedModel, sw.ElapsedMilliseconds);
    }

    private async Task<string> PostAsync(string apiKey, string url, string body, CancellationToken cancellationToken)
    {
        const int maxRetries = 2;
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            ApplyAuth(request, apiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await _http.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return text;
            }

            var status = (int)response.StatusCode;
            if ((status == 429 || status == 503) && attempt < maxRetries)
            {
                var delay = response.Headers.RetryAfter?.Delta is { } d
                    ? (int)Math.Clamp(d.TotalMilliseconds, 200, 3000)
                    : 500 * (int)Math.Pow(2, attempt);
                await Task.Delay(delay, cancellationToken);
                continue;
            }

            throw MapHttpError(response, text, status);
        }
    }

    private static void Validate(DecisionQuestionDef def)
    {
        switch ((def.Kind ?? string.Empty).ToLowerInvariant())
        {
            case "boolean":
                return;
            case "choice":
            {
                var count = def.Options?.Count ?? 0;
                if (count < MinOptions || count > MaxOptions)
                {
                    throw new DecisionBackendException("invalidRequest", $"Choice question '{def.Name}' needs {MinOptions}-{MaxOptions} options on OpenAI / Microsoft Foundry.");
                }

                var seenValues = new HashSet<string>(StringComparer.Ordinal);
                foreach (var option in def.Options!)
                {
                    if (!seenValues.Add(option.Value))
                    {
                        throw new DecisionBackendException("invalidRequest", $"Choice question '{def.Name}' has duplicate option value '{option.Value}'.");
                    }
                }

                return;
            }
            case "score":
            {
                var count = def.Levels?.Count ?? 0;
                if (count < 2 || count > 10)
                {
                    throw new DecisionBackendException("invalidRequest", $"Score question '{def.Name}' needs 2-10 levels.");
                }

                var seenLabels = new HashSet<string>(StringComparer.Ordinal);
                foreach (var level in def.Levels!)
                {
                    if (!seenLabels.Add(level.Label))
                    {
                        throw new DecisionBackendException("invalidRequest", $"Score question '{def.Name}' has duplicate level label '{level.Label}'.");
                    }
                }

                return;
            }
            default:
                throw new DecisionBackendException("invalidRequest", $"Unsupported question kind: {def.Kind}");
        }
    }

    private static JsonNode? ParseJsonContext(string contextText)
    {
        try
        {
            return JsonNode.Parse(contextText);
        }
        catch (JsonException ex)
        {
            throw new DecisionBackendException("invalidRequest", $"Context JSON is invalid: {ex.Message}", innerException: ex);
        }
    }

    private static bool IsJson(string contextKind) => string.Equals(contextKind, "json", StringComparison.OrdinalIgnoreCase);

    // ---------------- OpenAI Decisions API ----------------

    /// <summary>Builds a POST /v1/decisions body: input plus predicate / choice / score questions.</summary>
    internal static string BuildOpenAiRequestBody(string model, string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions)
    {
        JsonNode input;
        if (IsJson(contextKind))
        {
            var node = ParseJsonContext(contextText);
            // input_json takes an object or an array of objects; anything else goes as text.
            var isObjectData = node is JsonObject || (node is JsonArray arr && arr.All(i => i is JsonObject));
            input = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        isObjectData
                            ? new JsonObject { ["type"] = "input_json", ["data"] = node!.DeepClone() }
                            : new JsonObject { ["type"] = "input_text", ["text"] = node?.ToJsonString() ?? "null" }
                    }
                }
            };
        }
        else
        {
            input = contextText ?? string.Empty;
        }

        var qs = new JsonArray();
        foreach (var q in questions)
        {
            Validate(q);
            switch (q.Kind!.ToLowerInvariant())
            {
                case "boolean":
                    qs.Add(new JsonObject { ["type"] = "predicate", ["name"] = q.Name, ["instructions"] = PredicateInstructions(q) });
                    break;
                case "choice":
                    qs.Add(new JsonObject
                    {
                        ["type"] = "choice",
                        ["name"] = q.Name,
                        ["instructions"] = q.Instructions,
                        ["choices"] = new JsonArray(q.Options!.Select(o => (JsonNode)WithDescription(new JsonObject { ["value"] = o.Value }, o.Description)).ToArray())
                    });
                    break;
                default:
                    qs.Add(new JsonObject
                    {
                        ["type"] = "score",
                        ["name"] = q.Name,
                        ["instructions"] = q.Instructions,
                        ["levels"] = new JsonArray(q.Levels!.Select(l => (JsonNode)WithDescription(new JsonObject { ["label"] = l.Label }, l.Description)).ToArray())
                    });
                    break;
            }
        }

        return new JsonObject { ["model"] = model, ["input"] = input, ["questions"] = qs }.ToJsonString();
    }

    /// <summary>Predicates have no criteria field, so whenTrue / whenFalse are folded into the instructions.</summary>
    private static string PredicateInstructions(DecisionQuestionDef q)
    {
        var sb = new StringBuilder(q.Instructions ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(q.WhenTrue))
        {
            sb.Append("\nAnswer yes when: ").Append(q.WhenTrue.Trim());
        }

        if (!string.IsNullOrWhiteSpace(q.WhenFalse))
        {
            sb.Append("\nAnswer no when: ").Append(q.WhenFalse.Trim());
        }

        return sb.ToString();
    }

    private static JsonObject WithDescription(JsonObject obj, string? description)
    {
        if (!string.IsNullOrWhiteSpace(description))
        {
            obj["description"] = description;
        }

        return obj;
    }

    internal static List<DecisionAnswerDto> ParseOpenAiAnswers(string text, IReadOnlyList<DecisionQuestionDef> questions)
    {
        using var doc = ParseDocument(text);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("answers", out var answers) || answers.ValueKind != JsonValueKind.Array)
        {
            throw new DecisionBackendException("unavailable", "The OpenAI Decisions API returned no answers.");
        }

        static string? AnswerName(JsonElement x) =>
            x.ValueKind == JsonValueKind.Object && x.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                ? n.GetString()
                : null;

        var list = answers.EnumerateArray().ToList();
        var result = new List<DecisionAnswerDto>(questions.Count);
        for (var i = 0; i < questions.Count; i++)
        {
            var q = questions[i];
            // Answers come back in question order; match by name when the API echoes it, and only fall back
            // to position when the element at that slot carries no name of another question.
            var a = list.FirstOrDefault(x => string.Equals(AnswerName(x), q.Name, StringComparison.Ordinal));
            if (a.ValueKind != JsonValueKind.Object && i < list.Count
                && list[i].ValueKind == JsonValueKind.Object && string.IsNullOrEmpty(AnswerName(list[i])))
            {
                a = list[i];
            }

            result.Add(a.ValueKind == JsonValueKind.Object ? MapOpenAiAnswer(q, a) : Refused(q.Name, "The question was not answered"));
        }

        return result;
    }

    private static DecisionAnswerDto MapOpenAiAnswer(DecisionQuestionDef q, JsonElement a)
    {
        var type = a.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (type == "refusal")
        {
            return Refused(q.Name, "The model refused to answer");
        }

        switch (q.Kind!.ToLowerInvariant())
        {
            case "boolean":
                return Number(a, "probability") is { } p
                    ? new DecisionAnswerDto { Kind = "boolean", Name = q.Name, Probability = Math.Clamp(p, 0, 1) }
                    : Refused(q.Name, "The answer has no probability");
            case "choice":
            {
                var probs = ReadProbabilities(a, q.Options!.Select(o => o.Value).ToList(), "value");
                return ChoiceAnswer(q, probs, a.TryGetProperty("choice", out var c) ? ScalarText(c) : null);
            }
            default:
            {
                var labels = q.Levels!.Select(l => l.Label).ToList();
                var probs = ReadProbabilities(a, labels, "label");
                return ScoreAnswer(q, probs, Number(a, "score"));
            }
        }
    }

    // ---------------- Microsoft Foundry: Microsoft-Decision ----------------

    /// <summary>Builds a Microsoft-Decision (systemone) body: state plus questions keyed by name (noul / choice / score).</summary>
    internal static string BuildFoundryRequestBody(string deployment, string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions)
    {
        JsonNode state;
        if (IsJson(contextKind))
        {
            var node = ParseJsonContext(contextText);
            state = node is JsonObject obj ? obj.DeepClone() : node?.ToJsonString() ?? "null";
        }
        else
        {
            state = contextText ?? string.Empty;
        }

        var qs = new JsonObject();
        foreach (var q in questions)
        {
            Validate(q);
            var item = new JsonObject { ["instructions"] = q.Instructions };
            switch (q.Kind!.ToLowerInvariant())
            {
                case "boolean":
                    item["type"] = "noul";
                    if (!string.IsNullOrWhiteSpace(q.WhenTrue) || !string.IsNullOrWhiteSpace(q.WhenFalse))
                    {
                        item["criteria"] = new JsonObject
                        {
                            ["true"] = string.IsNullOrWhiteSpace(q.WhenTrue) ? "Yes." : q.WhenTrue,
                            ["false"] = string.IsNullOrWhiteSpace(q.WhenFalse) ? "No." : q.WhenFalse
                        };
                    }

                    break;
                case "choice":
                {
                    item["type"] = "choice";
                    var criteria = new JsonObject();
                    foreach (var o in q.Options!)
                    {
                        criteria[o.Value] = string.IsNullOrWhiteSpace(o.Description) ? o.Value : o.Description;
                    }

                    item["criteria"] = criteria;
                    break;
                }
                default:
                    item["type"] = "score";
                    item["criteria"] = new JsonArray(FoundryLevelCriteria(q).Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());
                    break;
            }

            qs[q.Name] = item;
        }

        return new JsonObject { ["model"] = deployment, ["state"] = state, ["questions"] = qs }.ToJsonString();
    }

    /// <summary>Score levels as Microsoft-Decision criteria (lowest first): "Label: description", or the label alone.</summary>
    private static List<string> FoundryLevelCriteria(DecisionQuestionDef q) =>
        q.Levels!.Select(l => string.IsNullOrWhiteSpace(l.Description) ? l.Label : $"{l.Label}: {l.Description}").ToList();

    /// <summary>
    /// Reads Microsoft-Decision answers (an object keyed by question name). Field names are read leniently:
    /// a yes/no answer is a number or { noul | probability }, probabilities are an object keyed by option or an array.
    /// </summary>
    internal static List<DecisionAnswerDto> ParseFoundryAnswers(string text, IReadOnlyList<DecisionQuestionDef> questions)
    {
        using var doc = ParseDocument(text);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("answers", out var answers)
            || answers.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
        {
            throw new DecisionBackendException("unavailable", "Microsoft-Decision returned no answers.");
        }

        var result = new List<DecisionAnswerDto>(questions.Count);
        for (var i = 0; i < questions.Count; i++)
        {
            var q = questions[i];
            JsonElement a = default;
            if (answers.ValueKind == JsonValueKind.Object)
            {
                answers.TryGetProperty(q.Name, out a);
            }
            else if (i < answers.GetArrayLength())
            {
                a = answers[i];
            }

            result.Add(a.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? Refused(q.Name, "The question was not answered")
                : MapFoundryAnswer(q, a));
        }

        return result;
    }

    private static DecisionAnswerDto MapFoundryAnswer(DecisionQuestionDef q, JsonElement a)
    {
        if (a.ValueKind == JsonValueKind.Object
            && (a.TryGetProperty("refusal", out _) || (a.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() == "refusal")))
        {
            return Refused(q.Name, "The model refused to answer");
        }

        switch (q.Kind!.ToLowerInvariant())
        {
            case "boolean":
            {
                double? p = a.ValueKind == JsonValueKind.Number ? a.GetDouble() : Number(a, "noul") ?? Number(a, "probability");
                if (p is null && a.ValueKind == JsonValueKind.Object)
                {
                    var probs = ReadProbabilities(a, ["true", "false"], "value");
                    if (probs.Sum() > 0)
                    {
                        p = probs[0] / probs.Sum();
                    }
                }

                return p is { } v
                    ? new DecisionAnswerDto { Kind = "boolean", Name = q.Name, Probability = Math.Clamp(v, 0, 1) }
                    : Refused(q.Name, "The answer has no probability");
            }
            case "choice":
            {
                var probs = ReadProbabilities(a, q.Options!.Select(o => o.Value).ToList(), "value");
                var picked = a.ValueKind == JsonValueKind.String ? a.GetString()
                    : a.ValueKind == JsonValueKind.Object && a.TryGetProperty("choice", out var c) ? ScalarText(c) : null;
                return ChoiceAnswer(q, probs, picked);
            }
            default:
            {
                var probs = ReadProbabilities(a, q.Levels!.Select(l => l.Label).ToList(), "label");
                if (probs.Sum() <= 0)
                {
                    // The criteria strings (with descriptions) may come back as the keys.
                    probs = ReadProbabilities(a, FoundryLevelCriteria(q), "label");
                }

                return ScoreAnswer(q, probs, a.ValueKind == JsonValueKind.Number ? a.GetDouble() : Number(a, "score"));
            }
        }
    }

    // ---------------- shared answer mapping ----------------

    /// <summary>
    /// Reads per-option probabilities in the order of <paramref name="keys"/> from "probabilities": either an array of
    /// { value | label, probability } or an object keyed by option. Score arrays may key levels by index ("value": 0).
    /// </summary>
    private static double[] ReadProbabilities(JsonElement a, IReadOnlyList<string> keys, string keyField)
    {
        var probs = new double[keys.Count];
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty("probabilities", out var p))
        {
            return probs;
        }

        if (p.ValueKind == JsonValueKind.Object)
        {
            var labelMatched = 0;
            var numericProps = 0;
            foreach (var prop in p.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Number)
                {
                    continue;
                }

                numericProps++;
                var idx = IndexOf(keys, prop.Name);
                if (idx >= 0)
                {
                    probs[idx] = prop.Value.GetDouble();
                    labelMatched++;
                }
            }

            // systemone score answers return probabilities keyed by 0-based level index ("0", "1", ...).
            if (keyField == "label" && labelMatched < numericProps)
            {
                var indexed = new double[keys.Count];
                var indexMatched = 0;
                foreach (var prop in p.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Number
                        && int.TryParse(prop.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                        && n >= 0 && n < keys.Count)
                    {
                        indexed[n] = prop.Value.GetDouble();
                        indexMatched++;
                    }
                }

                if (indexMatched > labelMatched)
                {
                    return indexed;
                }
            }
        }
        else if (p.ValueKind == JsonValueKind.Array)
        {
            var position = 0;
            foreach (var item in p.EnumerateArray())
            {
                var idx = -1;
                if (item.ValueKind == JsonValueKind.Object)
                {
                    foreach (var field in new[] { keyField, "label", "value", "choice" })
                    {
                        if (item.TryGetProperty(field, out var k))
                        {
                            idx = k.ValueKind == JsonValueKind.Number && keyField == "label"
                                ? (k.TryGetInt32(out var n) && n >= 0 && n < keys.Count ? n : -1)
                                : IndexOf(keys, ScalarText(k));
                            if (idx >= 0)
                            {
                                break;
                            }
                        }
                    }

                    if (idx < 0 && position < keys.Count && !item.TryGetProperty(keyField, out _))
                    {
                        idx = position;
                    }

                    if (idx >= 0 && Number(item, "probability") is { } v)
                    {
                        probs[idx] = v;
                    }
                }
                else if (item.ValueKind == JsonValueKind.Number && position < keys.Count)
                {
                    probs[position] = item.GetDouble();
                }

                position++;
            }
        }

        return probs;
    }

    private static int IndexOf(IReadOnlyList<string> keys, string? key)
    {
        if (key is null)
        {
            return -1;
        }

        for (var i = 0; i < keys.Count; i++)
        {
            if (string.Equals(keys[i], key, StringComparison.Ordinal))
            {
                return i;
            }
        }

        for (var i = 0; i < keys.Count; i++)
        {
            if (string.Equals(keys[i], key, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static DecisionAnswerDto ChoiceAnswer(DecisionQuestionDef q, double[] probs, string? picked)
    {
        var values = q.Options!.Select(o => o.Value).ToList();
        var pickedIdx = IndexOf(values, picked);
        if (probs.Sum() <= 0)
        {
            if (pickedIdx < 0)
            {
                return Refused(q.Name, "The answer has no option probabilities");
            }

            probs[pickedIdx] = 1;
        }

        var best = pickedIdx >= 0 && probs[pickedIdx] >= probs.Max() ? pickedIdx : Array.IndexOf(probs, probs.Max());
        return new DecisionAnswerDto
        {
            Kind = "choice",
            Name = q.Name,
            Value = values[best],
            Confidence = probs[best],
            Tied = IsTied(probs),
            Probabilities = ToProbabilityMap(values, probs)
        };
    }

    /// <summary>The decision APIs give a 0-based expected level; Decision Studio scores are 1-based like Copilot and Jev.</summary>
    private static DecisionAnswerDto ScoreAnswer(DecisionQuestionDef q, double[] probs, double? zeroBasedScore)
    {
        var labels = q.Levels!.Select(l => l.Label).ToList();
        var total = probs.Sum();
        if (total <= 0 && zeroBasedScore is null)
        {
            return Refused(q.Name, "The answer has no level probabilities");
        }

        var expected = zeroBasedScore ?? probs.Select((p, i) => p * i).Sum() / total;
        var best = total > 0 ? Array.IndexOf(probs, probs.Max()) : Math.Clamp((int)Math.Round(expected), 0, labels.Count - 1);
        return new DecisionAnswerDto
        {
            Kind = "score",
            Name = q.Name,
            Level = labels[best],
            Score = expected + 1,
            Confidence = total > 0 ? probs[best] : null,
            Tied = total > 0 && IsTied(probs),
            Probabilities = total > 0 ? ToProbabilityMap(labels, probs) : null
        };
    }

    private static Dictionary<string, double> ToProbabilityMap(IReadOnlyList<string> keys, double[] probs)
    {
        var map = new Dictionary<string, double>(keys.Count, StringComparer.Ordinal);
        for (var i = 0; i < keys.Count; i++)
        {
            map[keys[i]] = map.TryGetValue(keys[i], out var existing) ? Math.Max(existing, probs[i]) : probs[i];
        }

        return map;
    }

    private static double? Number(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static string? ScalarText(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => e.GetRawText(),
        _ => null
    };

    private static JsonDocument ParseDocument(string text)
    {
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new DecisionBackendException("unavailable", $"Invalid JSON from the decision API: {ex.Message}", innerException: ex);
        }
    }

    private static bool IsTied(IEnumerable<double> probabilities)
    {
        var top = probabilities.OrderByDescending(p => p).Take(2).ToArray();
        return top.Length == 2 && top[0] - top[1] < 0.005;
    }

    private static DecisionAnswerDto Refused(string name, string reason) =>
        new() { Kind = "refused", Name = name, Reason = reason };

    private DecisionBackendException MapHttpError(HttpResponseMessage response, string text, int status)
    {
        var detail = ExtractDetail(text);
        int? retryMs = response.Headers.RetryAfter?.Delta is { } d ? (int)d.TotalMilliseconds : null;
        var kind = status switch
        {
            401 or 403 => "unauthorized",
            404 => "noModel",
            400 or 413 or 415 or 422 => "invalidRequest",
            429 => "rateLimited",
            _ => "unavailable"
        };
        var message = $"{DisplayName} API error {status}: {detail}";
        if (_flavor == OpenAiFlavor.Foundry && status is 404 or 422)
        {
            message += " (Check that the endpoint is the Foundry resource root, such as https://<resource>.services.ai.azure.com/, and that the deployment is a Microsoft-Decision model.)";
        }
        else if (_flavor == OpenAiFlavor.OpenAi && status is 404 or 422)
        {
            message += $" (Use a decision model such as {DefaultOpenAiModel}; chat models cannot answer the Decisions API.)";
        }

        return new DecisionBackendException(kind, message, retryMs);
    }

    private static string ExtractDetail(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "(no body)";
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var msg))
                {
                    return msg.ToString();
                }

                return error.ToString();
            }
        }
        catch (JsonException)
        {
        }

        return text.Length > 300 ? text[..300] : text;
    }

    public ValueTask DisposeAsync()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
