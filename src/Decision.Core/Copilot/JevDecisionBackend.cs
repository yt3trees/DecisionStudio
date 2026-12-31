using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Decision.Core.Models;

namespace Decision.Core.Copilot;

/// <summary>
/// Decision backend that calls TypeSafe AI's Jev judgement model (POST /v1/systemone).
/// API key: resolved on every call from the supplied provider (e.g. settings), then TYPESAFE_API_KEY.
/// Base URL override: TYPESAFE_BASE_URL (for tests).
/// </summary>
public sealed class JevDecisionBackend : IDecisionBackend
{
    public const string ApiKeyEnvVar = "TYPESAFE_API_KEY";
    public const string BaseUrlEnvVar = "TYPESAFE_BASE_URL";
    public const string DefaultBaseUrl = "https://api.typesafe.ai";
    public const string DefaultModel = "jev-latest";
    public const string ModelPrefix = "jev-";

    private static readonly (string Id, string Name)[] KnownModels =
    [
        ("jev-latest", "Jev (latest stable)"),
        ("jev-preview", "Jev (preview)"),
        ("jev-1.16.0", "Jev 1.16.0"),
        ("jev-1.14.0", "Jev 1.14.0"),
        ("jev-1.13.0", "Jev 1.13.0")
    ];

    internal static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMinutes(5);

    internal static SocketsHttpHandler CreateHttpHandler() => new()
    {
        PooledConnectionLifetime = ConnectionLifetime
    };

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Func<string?>? _apiKeyProvider;
    private readonly string? _baseUrlOverride;

    public JevDecisionBackend() : this((Func<string?>?)null)
    {
    }

    /// <param name="apiKeyProvider">Resolved on every call (e.g. the key saved in settings). Falls back to TYPESAFE_API_KEY when it returns empty.</param>
    /// <param name="http">Optional HttpClient (tests). When null, an owned client is created.</param>
    /// <param name="baseUrl">Overrides TYPESAFE_BASE_URL / the default endpoint.</param>
    public JevDecisionBackend(Func<string?>? apiKeyProvider, HttpClient? http = null, string? baseUrl = null)
    {
        _apiKeyProvider = apiKeyProvider;
        _http = http ?? new HttpClient(CreateHttpHandler());
        _ownsHttp = http is null;
        _baseUrlOverride = baseUrl;
    }

    public JevDecisionBackend(HttpClient http, string? apiKey = null, string? baseUrl = null)
        : this(apiKey is null ? null : () => apiKey, http, baseUrl)
    {
    }

    public static bool IsJevModel(string? model) =>
        !string.IsNullOrWhiteSpace(model) && model.Trim().StartsWith(ModelPrefix, StringComparison.OrdinalIgnoreCase);

    private string? ApiKey
    {
        get
        {
            var key = _apiKeyProvider?.Invoke();
            if (string.IsNullOrWhiteSpace(key))
            {
                key = Environment.GetEnvironmentVariable(ApiKeyEnvVar);
            }

            return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
        }
    }

    public bool HasApiKey => ApiKey is not null;

    private string BaseUrl
    {
        get
        {
            var url = !string.IsNullOrWhiteSpace(_baseUrlOverride) ? _baseUrlOverride : Environment.GetEnvironmentVariable(BaseUrlEnvVar);
            return (string.IsNullOrWhiteSpace(url) ? DefaultBaseUrl : url.Trim()).TrimEnd('/');
        }
    }

    public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        if (ApiKey is null)
        {
            return Task.FromResult<IReadOnlyList<DecisionModelSummary>>([]);
        }

        IReadOnlyList<DecisionModelSummary> models = KnownModels
            .Select(m => new DecisionModelSummary
            {
                Id = m.Id,
                Name = m.Name,
                IsDefault = false,
                SupportsRefusals = true
            })
            .ToList();
        return Task.FromResult(models);
    }

    /// <summary>Connectivity check: GET /v1/models with the key. Sends no (billable) judgement request.</summary>
    public async Task<DecisionProviderStatus> CheckConnectionAsync(CancellationToken cancellationToken = default)
    {
        var status = new DecisionProviderStatus { Provider = "jev", CheckedAt = DateTimeOffset.UtcNow };
        var apiKey = ApiKey;
        if (apiKey is null)
        {
            status.ErrorKind = "unauthorized";
            status.Message = $"Jev API key is not set. Enter it in settings or set {ApiKeyEnvVar}.";
            return status;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(10000);
            using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + "/v1/models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var response = await _http.SendAsync(request, timeoutCts.Token);
            var text = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            sw.Stop();
            status.LatencyMs = sw.ElapsedMilliseconds;
            if (response.IsSuccessStatusCode)
            {
                status.Ok = true;
                status.Message = "Connected to Jev.";
                status.Models = (await ListModelsAsync(cancellationToken)).ToList();
            }
            else
            {
                var ex = MapHttpError(response, text, (int)response.StatusCode);
                status.ErrorKind = ex.ErrorKind;
                status.Message = ex.ErrorKind == "unauthorized"
                    ? "The Jev API key was rejected. (" + ex.Message + ")"
                    : ex.Message;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            status.LatencyMs = sw.ElapsedMilliseconds;
            status.ErrorKind = "timeout";
            status.Message = "Jev did not respond in time.";
        }
        catch (HttpRequestException ex)
        {
            status.LatencyMs = sw.ElapsedMilliseconds;
            status.ErrorKind = "unavailable";
            status.Message = ex.Message;
        }

        return status;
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

        var apiKey = ApiKey
            ?? throw new DecisionBackendException("unauthorized", $"{ApiKeyEnvVar} is not set. Set the TypeSafe AI API key (settings or environment variable) to use Jev models.");

        var requestedModel = string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();
        var body = BuildRequestBody(requestedModel, contextKind, contextText, questions);
        var clampedTimeout = Math.Clamp(timeoutMs <= 0 ? 5000 : timeoutMs, 250, 30000);
        var url = BaseUrl + "/v1/systemone";

        const int maxRetries = 2;
        for (var attempt = 0; ; attempt++)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(clampedTimeout);

            var sw = Stopwatch.StartNew();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                using var response = await _http.SendAsync(request, timeoutCts.Token);
                var text = await response.Content.ReadAsStringAsync(timeoutCts.Token);
                sw.Stop();

                if (response.IsSuccessStatusCode)
                {
                    return ParseResponse(text, questions, requestedModel, sw.ElapsedMilliseconds);
                }

                var status = (int)response.StatusCode;
                if ((status == 429 || status == 529) && attempt < maxRetries)
                {
                    await Task.Delay(ComputeRetryDelayMs(response, status, attempt), cancellationToken);
                    continue;
                }

                throw MapHttpError(response, text, status);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new DecisionBackendException("timeout", $"Jev request timed out after {clampedTimeout} ms.");
            }
            catch (HttpRequestException ex)
            {
                throw new DecisionBackendException("unavailable", ex.Message, innerException: ex);
            }
        }
    }

    private static int ComputeRetryDelayMs(HttpResponseMessage response, int status, int attempt)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            return (int)Math.Clamp(delta.TotalMilliseconds, 200, 3000);
        }

        return status == 529 ? 300 * (attempt + 1) : 500 * (int)Math.Pow(2, attempt);
    }

    private static DecisionBackendException MapHttpError(HttpResponseMessage response, string text, int status)
    {
        var message = $"Jev API error {status}: {ExtractDetail(text)}";
        int? retryMs = response.Headers.RetryAfter?.Delta is { } d ? (int)d.TotalMilliseconds : null;
        var kind = status switch
        {
            401 or 403 => "unauthorized",
            400 or 413 or 415 or 422 => "invalidRequest",
            429 => "rateLimited",
            _ => "unavailable"
        };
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
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("detail", out var detail))
            {
                if (detail.ValueKind == JsonValueKind.String)
                {
                    return detail.GetString() ?? string.Empty;
                }

                if (detail.ValueKind == JsonValueKind.Array)
                {
                    var msgs = detail.EnumerateArray()
                        .Select(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("msg", out var m) ? m.ToString() : e.ToString())
                        .ToList();
                    if (msgs.Count > 0)
                    {
                        return string.Join("; ", msgs);
                    }
                }

                return detail.ToString();
            }
        }
        catch (JsonException)
        {
        }

        return text.Length > 300 ? text[..300] : text;
    }

    internal static string BuildRequestBody(
        string model,
        string contextKind,
        string contextText,
        IReadOnlyList<DecisionQuestionDef> questions)
    {
        JsonNode? state;
        if (string.Equals(contextKind, "json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                state = JsonNode.Parse(contextText);
            }
            catch (JsonException ex)
            {
                throw new DecisionBackendException("invalidRequest", $"Context JSON is invalid: {ex.Message}", innerException: ex);
            }
        }
        else
        {
            state = JsonValue.Create(contextText ?? string.Empty);
        }

        var qs = new JsonObject();
        foreach (var q in questions)
        {
            if (qs.ContainsKey(q.Name))
            {
                throw new DecisionBackendException("invalidRequest", $"Duplicate question name: {q.Name}");
            }

            qs[q.Name] = BuildQuestion(q);
        }

        var root = new JsonObject
        {
            ["model"] = model,
            ["state"] = state,
            ["questions"] = qs
        };
        return root.ToJsonString();
    }

    private static JsonObject BuildQuestion(DecisionQuestionDef def)
    {
        switch ((def.Kind ?? string.Empty).ToLowerInvariant())
        {
            case "boolean":
            {
                var obj = new JsonObject { ["type"] = "noul", ["instructions"] = def.Instructions };
                var criteria = new JsonObject();
                if (!string.IsNullOrWhiteSpace(def.WhenTrue))
                {
                    criteria["true"] = def.WhenTrue;
                }

                if (!string.IsNullOrWhiteSpace(def.WhenFalse))
                {
                    criteria["false"] = def.WhenFalse;
                }

                if (criteria.Count > 0)
                {
                    obj["criteria"] = criteria;
                }

                return obj;
            }
            case "choice":
            {
                var options = def.Options ?? [];
                if (options.Count < 1 || options.Count > 255)
                {
                    throw new DecisionBackendException("invalidRequest", $"Choice question '{def.Name}' needs 1-255 options.");
                }

                var criteria = new JsonObject();
                foreach (var o in options)
                {
                    criteria[o.Value] = string.IsNullOrWhiteSpace(o.Description) ? null : o.Description;
                }

                return new JsonObject { ["type"] = "choice", ["instructions"] = def.Instructions, ["criteria"] = criteria };
            }
            case "score":
            {
                var levels = def.Levels ?? [];
                if (levels.Count < 2 || levels.Count > 10)
                {
                    throw new DecisionBackendException("invalidRequest", $"Score question '{def.Name}' needs 2-10 levels.");
                }

                var criteria = new JsonArray();
                foreach (var l in levels)
                {
                    criteria.Add(string.IsNullOrWhiteSpace(l.Description) ? l.Label : $"{l.Label}: {l.Description}");
                }

                return new JsonObject { ["type"] = "score", ["instructions"] = def.Instructions, ["criteria"] = criteria };
            }
            default:
                throw new DecisionBackendException("invalidRequest", $"Unsupported question kind: {def.Kind}");
        }
    }

    private static DecisionBackendAskResult ParseResponse(
        string text,
        IReadOnlyList<DecisionQuestionDef> questions,
        string requestedModel,
        long latencyMs)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new DecisionBackendException("unavailable", $"Jev returned invalid JSON: {ex.Message}", innerException: ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            var actualModel = root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString() ?? requestedModel
                : requestedModel;

            JsonElement answersEl = default;
            var hasAnswers = root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("answers", out answersEl)
                && answersEl.ValueKind == JsonValueKind.Object;

            var answers = new List<DecisionAnswerDto>(questions.Count);
            foreach (var q in questions)
            {
                if (!hasAnswers || !answersEl.TryGetProperty(q.Name, out var a) || a.ValueKind != JsonValueKind.Object)
                {
                    answers.Add(Refused(q.Name, "No answer returned by Jev"));
                    continue;
                }

                answers.Add(MapAnswer(q, a));
            }

            return new DecisionBackendAskResult(answers, actualModel, latencyMs);
        }
    }

    private static DecisionAnswerDto Refused(string name, string reason) =>
        new() { Kind = "refused", Name = name, Reason = reason };

    private static DecisionAnswerDto MapAnswer(DecisionQuestionDef q, JsonElement a)
    {
        switch ((q.Kind ?? string.Empty).ToLowerInvariant())
        {
            case "boolean":
                if (a.TryGetProperty("noul", out var noul) && noul.ValueKind == JsonValueKind.Number)
                {
                    return new DecisionAnswerDto { Kind = "boolean", Name = q.Name, Probability = noul.GetDouble() };
                }

                break;

            case "choice":
            {
                var probs = ReadProbabilities(a);
                string? value = a.TryGetProperty("choice", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                if (value is null && probs.Count > 0)
                {
                    value = probs.MaxBy(p => p.Value).Key;
                }

                if (value is null)
                {
                    break;
                }

                return new DecisionAnswerDto
                {
                    Kind = "choice",
                    Name = q.Name,
                    Value = value,
                    // Jev's own "confidence" is how concentrated the distribution is (docs.typesafe.ai/confidence), not a probability.
                    Confidence = probs.Count > 0 ? probs.Values.Max() : null,
                    Tied = IsTied(probs.Values),
                    Probabilities = probs.Count > 0 ? probs : null
                };
            }

            case "score":
            {
                var levels = q.Levels ?? [];
                var raw = ReadProbabilities(a);
                var byLabel = new Dictionary<string, double>(StringComparer.Ordinal);
                var indexed = new double[levels.Count];
                foreach (var (key, p) in raw)
                {
                    if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx)
                        && idx >= 0 && idx < levels.Count)
                    {
                        byLabel[levels[idx].Label] = p;
                        indexed[idx] = p;
                    }
                }

                if (byLabel.Count == 0)
                {
                    break;
                }

                var best = Array.IndexOf(indexed, indexed.Max());
                var zeroBased = ReadNumber(a, "score");
                if (zeroBased is null)
                {
                    var total = indexed.Sum();
                    zeroBased = total > 0 ? indexed.Select((p, i) => p * i).Sum() / total : best;
                }

                return new DecisionAnswerDto
                {
                    Kind = "score",
                    Name = q.Name,
                    Level = levels[best].Label,
                    Score = zeroBased.Value + 1,
                    Confidence = indexed[best],
                    Tied = IsTied(indexed),
                    Probabilities = byLabel
                };
            }
        }

        return Refused(q.Name, "Unusable answer returned by Jev");
    }

    private static double? ReadNumber(JsonElement a, string name) =>
        a.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number ? e.GetDouble() : null;

    private static Dictionary<string, double> ReadProbabilities(JsonElement a)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (a.TryGetProperty("probabilities", out var p) && p.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in p.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number)
                {
                    result[prop.Name] = prop.Value.GetDouble();
                }
            }
        }

        return result;
    }

    private static bool IsTied(IEnumerable<double> probabilities)
    {
        var top = probabilities.OrderByDescending(p => p).Take(2).ToArray();
        return top.Length == 2 && top[0] - top[1] < 0.005;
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
