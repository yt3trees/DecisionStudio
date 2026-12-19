using System.Net;
using System.Text;
using System.Text.Json;
using Decision.Core.Copilot;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

/// <summary>OpenAI / Microsoft Foundry backend: request shape, logprob → probability mapping, errors and routing.</summary>
[Collection(TypeSafeEnvCollection.Name)]
public sealed class OpenAiDecisionBackendTests
{
    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _respond;
        public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

        public FakeHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) => _respond = respond;

        public static FakeHandler Json(HttpStatusCode status, string json) =>
            new((_, _) => new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests) Requests.Add((request, body));
            return _respond(request, body);
        }
    }

    /// <summary>A chat completion whose first token has these top_logprobs (probabilities, converted to log).</summary>
    private static string Completion(params (string Token, double P)[] top)
    {
        var tops = string.Join(",", top.Select(t => $$"""{"token":{{JsonSerializer.Serialize(t.Token)}},"logprob":{{Math.Log(t.P).ToString(System.Globalization.CultureInfo.InvariantCulture)}}}"""));
        var first = top.Length > 0 ? top[0].Token : "A";
        var f = JsonSerializer.Serialize(first);
        return "{\"choices\":[{\"index\":0,\"finish_reason\":\"length\",\"message\":{\"role\":\"assistant\",\"content\":" + f
            + "},\"logprobs\":{\"content\":[{\"token\":" + f + ",\"logprob\":-0.1,\"top_logprobs\":[" + tops + "]}]}}]}";
    }

    private static OpenAiDecisionBackend OpenAi(FakeHandler h, string? key = "sk-test", string? model = null) =>
        new(OpenAiFlavor.OpenAi, () => key, () => "http://fake.test/v1", () => model, new HttpClient(h));

    private static OpenAiDecisionBackend Foundry(FakeHandler h, string? endpoint = "https://res.openai.azure.com/", string? deployment = "dep-mini") =>
        new(OpenAiFlavor.Foundry, () => "az-key", () => endpoint, () => deployment, new HttpClient(h));

    private static DecisionQuestionDef Bool(string name = "risk") =>
        new() { Kind = "boolean", Name = name, Instructions = "Risky?", WhenTrue = "bad", WhenFalse = "ok" };

    private static DecisionQuestionDef Choice() => new()
    {
        Kind = "choice", Name = "cat", Instructions = "Category?",
        Options = [new DecisionOptionDef { Value = "billing", Description = "money" }, new DecisionOptionDef { Value = "tech" }, new DecisionOptionDef { Value = "other" }]
    };

    private static DecisionQuestionDef Score() => new()
    {
        Kind = "score", Name = "sev", Instructions = "Severity?",
        Levels = [new DecisionLevelDef { Label = "Low" }, new DecisionLevelDef { Label = "Mid" }, new DecisionLevelDef { Label = "High" }]
    };

    [Fact]
    public async Task OpenAi_SendsOneLogprobRequestPerQuestionWithBearerKey()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, Completion(("A", 0.9), ("B", 0.1)));
        var r = await OpenAi(h).AskAsync("text", "hello", [Bool("q1"), Bool("q2")], "openai:gpt-4.1-mini");

        Assert.Equal(2, h.Requests.Count);
        var (req, body) = h.Requests[0];
        Assert.Equal("http://fake.test/v1/chat/completions", req.RequestUri!.ToString());
        Assert.Equal("Bearer", req.Headers.Authorization!.Scheme);
        Assert.Equal("sk-test", req.Headers.Authorization.Parameter);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("gpt-4.1-mini", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("logprobs").GetBoolean());
        Assert.Equal(20, root.GetProperty("top_logprobs").GetInt32());
        Assert.Equal(1, root.GetProperty("max_tokens").GetInt32());
        var user = root.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("# Input (text)\nhello", user);
        Assert.Contains("A. Yes. bad", user);
        Assert.Contains("B. No. ok", user);
        Assert.Equal("openai:gpt-4.1-mini", r.Model);
        Assert.Equal(0.9, r.Answers[0].Probability!.Value, 3);
    }

    [Fact]
    public async Task Foundry_UsesV1EndpointApiKeyHeaderAndDefaultDeployment()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, Completion(("B", 0.75), ("A", 0.25)));
        var r = await Foundry(h).AskAsync("json", """{"a":1}""", [Bool()]);

        var (req, body) = Assert.Single(h.Requests);
        Assert.Equal("https://res.openai.azure.com/openai/v1/chat/completions", req.RequestUri!.ToString());
        Assert.Equal("az-key", Assert.Single(req.Headers.GetValues("api-key")));
        Assert.Null(req.Headers.Authorization);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("dep-mini", doc.RootElement.GetProperty("model").GetString());
        Assert.Contains("# Input (JSON)", doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
        Assert.Equal("foundry:dep-mini", r.Model);
        Assert.Equal(0.25, r.Answers[0].Probability!.Value, 3);
    }

    [Theory]
    [InlineData("https://res.openai.azure.com/", "https://res.openai.azure.com/openai/v1")]
    [InlineData("res.services.ai.azure.com", "https://res.services.ai.azure.com/openai/v1")]
    [InlineData("https://res.services.ai.azure.com/api/projects/proj", "https://res.services.ai.azure.com/openai/v1")]
    [InlineData("https://res.openai.azure.com/openai/v1/", "https://res.openai.azure.com/openai/v1")]
    [InlineData("https://res.openai.azure.com/openai/deployments/x/chat/completions?api-version=2024-10-21", "https://res.openai.azure.com/openai/v1")]
    public void Foundry_NormalizesPortalEndpoints(string input, string expected) =>
        Assert.Equal(expected, OpenAiDecisionBackend.NormalizeFoundryEndpoint(input));

    [Fact]
    public async Task Foundry_WithoutEndpointOrDeployment_FailsBeforeCallingTheApi()
    {
        var env = Environment.GetEnvironmentVariable(OpenAiDecisionBackend.FoundryEndpointEnvVar);
        Environment.SetEnvironmentVariable(OpenAiDecisionBackend.FoundryEndpointEnvVar, null);
        try
        {
            var h = FakeHandler.Json(HttpStatusCode.OK, Completion(("A", 1)));
            var noEndpoint = await Assert.ThrowsAsync<DecisionBackendException>(() => Foundry(h, endpoint: null).AskAsync("text", "x", [Bool()]));
            Assert.Equal("invalidRequest", noEndpoint.ErrorKind);
            var noDeployment = await Assert.ThrowsAsync<DecisionBackendException>(() => Foundry(h, deployment: null).AskAsync("text", "x", [Bool()]));
            Assert.Equal("invalidRequest", noDeployment.ErrorKind);
            Assert.Empty(h.Requests);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OpenAiDecisionBackend.FoundryEndpointEnvVar, env);
        }
    }

    [Fact]
    public async Task Choice_NormalizesOverOptionLettersAndIgnoresOtherTokens()
    {
        // " a" and "A" are the same label; "Sure" is not an option and is dropped before normalizing.
        var h = FakeHandler.Json(HttpStatusCode.OK, Completion(("A", 0.5), (" a", 0.1), ("B", 0.2), ("Sure", 0.2)));
        var r = await OpenAi(h).AskAsync("text", "x", [Choice()]);

        var a = Assert.Single(r.Answers);
        Assert.Equal("choice", a.Kind);
        Assert.Equal("billing", a.Value);
        Assert.Equal(0.75, a.Confidence!.Value, 3);
        Assert.Equal(0.25, a.Probabilities!["tech"], 3);
        Assert.Equal(0, a.Probabilities["other"]);
        Assert.False(a.Tied);
    }

    [Fact]
    public async Task Score_UsesExpectedLevelAndTieRule()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, Completion(("B", 0.5), ("C", 0.5)));
        var a = Assert.Single((await OpenAi(h).AskAsync("text", "x", [Score()])).Answers);

        Assert.Equal("score", a.Kind);
        Assert.Equal(2.5, a.Score!.Value, 3); // (0.5 * 1 + 0.5 * 2) + 1
        Assert.Equal(0.5, a.Confidence!.Value, 3);
        Assert.True(a.Tied);
        Assert.Contains(a.Level, new[] { "Mid", "High" });
    }

    [Fact]
    public async Task NoOptionLetter_IsRefused()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, Completion(("I", 0.6), ("Sorry", 0.4)));
        var a = Assert.Single((await OpenAi(h).AskAsync("text", "x", [Bool()])).Answers);
        Assert.Equal("refused", a.Kind);
    }

    [Fact]
    public async Task MissingLogprobs_IsAClearInvalidRequest()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, """{"choices":[{"index":0,"message":{"role":"assistant","content":"A"},"logprobs":null}]}""");
        var ex = await Assert.ThrowsAsync<DecisionBackendException>(() => OpenAi(h).AskAsync("text", "x", [Bool()]));
        Assert.Equal("invalidRequest", ex.ErrorKind);
        Assert.Contains("logprobs", ex.Message);
    }

    [Fact]
    public async Task LogprobsRejectedByModel_ExplainsWhichModelsWork()
    {
        var h = FakeHandler.Json(HttpStatusCode.BadRequest, """{"error":{"message":"logprobs is not supported with this model.","type":"invalid_request_error"}}""");
        var ex = await Assert.ThrowsAsync<DecisionBackendException>(() => OpenAi(h).AskAsync("text", "x", [Bool()], "openai:o4-mini"));
        Assert.Equal("invalidRequest", ex.ErrorKind);
        Assert.Contains("non-reasoning model", ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "unauthorized")]
    [InlineData(HttpStatusCode.NotFound, "noModel")]
    [InlineData(HttpStatusCode.InternalServerError, "unavailable")]
    public async Task HttpErrors_MapToErrorKinds(HttpStatusCode status, string kind)
    {
        var h = FakeHandler.Json(status, """{"error":{"message":"nope"}}""");
        var ex = await Assert.ThrowsAsync<DecisionBackendException>(() => OpenAi(h).AskAsync("text", "x", [Bool()]));
        Assert.Equal(kind, ex.ErrorKind);
        Assert.Contains("nope", ex.Message);
    }

    [Fact]
    public async Task TooManyChoiceOptions_AreRejectedUpFront()
    {
        var q = new DecisionQuestionDef
        {
            Kind = "choice", Name = "c", Instructions = "?",
            Options = Enumerable.Range(0, 21).Select(i => new DecisionOptionDef { Value = "o" + i }).ToList()
        };
        var h = FakeHandler.Json(HttpStatusCode.OK, Completion(("A", 1)));
        var ex = await Assert.ThrowsAsync<DecisionBackendException>(() => OpenAi(h).AskAsync("text", "x", [q]));
        Assert.Equal("invalidRequest", ex.ErrorKind);
        Assert.Empty(h.Requests);
    }

    [Fact]
    public async Task CheckConnection_ListsChatModelsWithPrefixAndNeedsAKey()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, """{"data":[{"id":"gpt-4.1-mini"},{"id":"gpt-4o"},{"id":"text-embedding-3-small"},{"id":"gpt-4o-realtime-preview"},{"id":"gpt-5-mini"},{"id":"dall-e-3"}]}""");
        var ok = await OpenAi(h, model: "gpt-4.1-mini").CheckConnectionAsync();
        Assert.True(ok.Ok);
        Assert.Equal("GET", h.Requests[0].Request.Method.Method);
        Assert.Equal("http://fake.test/v1/models", h.Requests[0].Request.RequestUri!.ToString());
        Assert.Equal(["openai:gpt-4.1-mini", "openai:gpt-4o"], ok.Models.Select(m => m.Id));

        var envKey = Environment.GetEnvironmentVariable(OpenAiDecisionBackend.OpenAiKeyEnvVar);
        Environment.SetEnvironmentVariable(OpenAiDecisionBackend.OpenAiKeyEnvVar, null);
        try
        {
            var none = await OpenAi(FakeHandler.Json(HttpStatusCode.OK, "{}"), key: null).CheckConnectionAsync();
            Assert.False(none.Ok);
            Assert.Equal("unauthorized", none.ErrorKind);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OpenAiDecisionBackend.OpenAiKeyEnvVar, envKey);
        }
    }

    // ---- Routing ----

    private sealed class Spy(string name) : IDecisionBackend
    {
        public string? LastModel { get; private set; }

        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DecisionModelSummary>>([new DecisionModelSummary { Id = name + "-m", Name = name }]);

        public Task<DecisionBackendAskResult> AskAsync(string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions,
            string? model = null, int timeoutMs = 5000, string? purpose = null, CancellationToken cancellationToken = default)
        {
            LastModel = model;
            return Task.FromResult(new DecisionBackendAskResult([], name, 1));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("openai:gpt-4.1-mini", "openai")]
    [InlineData("OpenAI:gpt-4o", "openai")]
    [InlineData("foundry:my-deploy", "foundry")]
    [InlineData("jev-1.17.0", "jev")]
    [InlineData("gpt-6-luna-decisions", "copilot")]
    public async Task Routing_ByPrefix(string model, string expected)
    {
        var router = new RoutingDecisionBackend(new Spy("copilot"), new Spy("jev"), null, new Spy("openai"), new Spy("foundry"));
        Assert.Equal(expected, (await router.AskAsync("text", "x", [Bool()], model)).Model);
    }

    [Fact]
    public async Task Routing_BlankModel_FollowsOpenAiAndFoundrySettings()
    {
        var settings = new UserSettings { DecisionProvider = "openai" };
        var openAi = new Spy("openai");
        var router = new RoutingDecisionBackend(new Spy("copilot"), new Spy("jev"), () => settings, openAi, new Spy("foundry"));

        Assert.Equal("openai", (await router.AskAsync("text", "x", [Bool()])).Model);
        Assert.Null(openAi.LastModel); // the backend picks its own default model

        settings = new UserSettings { DecisionProvider = "foundry" };
        Assert.Equal("foundry", (await router.AskAsync("text", "x", [Bool()])).Model);

        var models = (await router.ListModelsAsync()).Select(m => m.Id).ToList();
        Assert.Equal(["copilot-m", "jev-m", "openai-m", "foundry-m"], models);
    }

    [Fact]
    public async Task Routing_PrefixWithoutBackend_IsUnavailable()
    {
        var router = new RoutingDecisionBackend(new Spy("copilot"), new Spy("jev"));
        var ex = await Assert.ThrowsAsync<DecisionBackendException>(() => router.AskAsync("text", "x", [Bool()], "openai:gpt-4o"));
        Assert.Equal("unavailable", ex.ErrorKind);
    }
}
