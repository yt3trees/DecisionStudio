using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Decision.Core.Copilot;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

/// <summary>OpenAI Decisions API / Microsoft Foundry Microsoft-Decision backend: request shape, answer mapping, errors and routing.</summary>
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

    private static OpenAiDecisionBackend OpenAi(FakeHandler h, string? key = "sk-test", string? model = null) =>
        new(OpenAiFlavor.OpenAi, () => key, () => "https://fake.test/v1", () => model, new HttpClient(h));

    private static OpenAiDecisionBackend Foundry(FakeHandler h, string? endpoint = "https://res.services.ai.azure.com/", string? deployment = "dec-1-1") =>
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

    private const string OpenAiAnswers = """
        {"model":"gpt-6-luna","answers":[
          {"type":"predicate","name":"risk","probability":0.9},
          {"type":"choice","name":"cat","choice":"billing","confidence":0.75,"probabilities":[{"value":"billing","probability":0.75},{"value":"tech","probability":0.25},{"value":"other","probability":0}]},
          {"type":"score","name":"sev","score":1.5,"confidence":0.5,"probabilities":[{"value":0,"label":"Low","probability":0},{"value":1,"label":"Mid","probability":0.5},{"value":2,"label":"High","probability":0.5}]}
        ],"usage":{"input_tokens":42,"output_tokens":0,"total_tokens":42}}
        """;

    [Fact]
    public async Task OpenAi_SendsAllQuestionsToTheDecisionsApiWithBearerKey()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, OpenAiAnswers);
        var r = await OpenAi(h).AskAsync("text", "hello", [Bool(), Choice(), Score()], "openai:gpt-6-luna");

        var (req, body) = Assert.Single(h.Requests);
        Assert.Equal("https://fake.test/v1/decisions", req.RequestUri!.ToString());
        Assert.Equal("Bearer", req.Headers.Authorization!.Scheme);
        Assert.Equal("sk-test", req.Headers.Authorization.Parameter);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("gpt-6-luna", root.GetProperty("model").GetString());
        Assert.Equal("hello", root.GetProperty("input").GetString());
        var qs = root.GetProperty("questions");
        Assert.Equal("predicate", qs[0].GetProperty("type").GetString());
        Assert.Equal("risk", qs[0].GetProperty("name").GetString());
        Assert.Contains("Answer yes when: bad", qs[0].GetProperty("instructions").GetString());
        Assert.Contains("Answer no when: ok", qs[0].GetProperty("instructions").GetString());
        Assert.Equal("choice", qs[1].GetProperty("type").GetString());
        Assert.Equal("billing", qs[1].GetProperty("choices")[0].GetProperty("value").GetString());
        Assert.Equal("money", qs[1].GetProperty("choices")[0].GetProperty("description").GetString());
        Assert.False(qs[1].GetProperty("choices")[1].TryGetProperty("description", out _));
        Assert.Equal("score", qs[2].GetProperty("type").GetString());
        Assert.Equal("High", qs[2].GetProperty("levels")[2].GetProperty("label").GetString());

        Assert.Equal("openai:gpt-6-luna", r.Model);
        Assert.Equal(0.9, r.Answers[0].Probability!.Value, 3);
        Assert.Equal("billing", r.Answers[1].Value);
        Assert.Equal(0.75, r.Answers[1].Confidence!.Value, 3);
        Assert.Equal(0.25, r.Answers[1].Probabilities!["tech"], 3);
        Assert.Equal(2.5, r.Answers[2].Score!.Value, 3); // 0-based 1.5 from the API, 1-based in Decision Studio
        Assert.True(r.Answers[2].Tied);
    }

    [Theory]
    [InlineData(null, "gpt-6-luna")]
    [InlineData("gpt-4.1-mini", "gpt-6-luna")] // chat model saved by an older version
    [InlineData("openai:gpt-6-luna-decisions", "gpt-6-luna")] // Copilot / gateway id
    [InlineData("gpt-6-luna-2027", "gpt-6-luna-2027")] // newer decision models pass through
    public void OpenAi_ModelIsAlwaysADecisionModel(string? input, string expected) =>
        Assert.Equal(expected, OpenAiDecisionBackend.NormalizeOpenAiModel(input));

    [Fact]
    public async Task OpenAi_JsonContextIsSentAsInputJson()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, """{"answers":[{"type":"predicate","name":"risk","probability":0.2}]}""");
        await OpenAi(h, model: "gpt-4o-mini").AskAsync("json", """{"a":1}""", [Bool()]);

        using var doc = JsonDocument.Parse(h.Requests[0].Body);
        Assert.Equal("gpt-6-luna", doc.RootElement.GetProperty("model").GetString());
        var part = doc.RootElement.GetProperty("input")[0].GetProperty("content")[0];
        Assert.Equal("input_json", part.GetProperty("type").GetString());
        Assert.Equal(1, part.GetProperty("data").GetProperty("a").GetInt32());
    }

    [Fact]
    public async Task OpenAi_RefusalAndMissingAnswersAreRefused()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, """{"answers":[{"type":"refusal","name":"risk"}]}""");
        var r = await OpenAi(h).AskAsync("text", "x", [Bool(), Choice()]);
        Assert.Equal("refused", r.Answers[0].Kind);
        Assert.Equal("refused", r.Answers[1].Kind);
    }

    [Fact]
    public async Task OpenAi_MissingFirstAnswerDoesNotStealAnotherNamedAnswer()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, """{"answers":[{"type":"predicate","name":"second","probability":0.91}]}""");
        var r = await OpenAi(h).AskAsync("text", "x", [Bool("first"), Bool("second")]);
        Assert.Equal("refused", r.Answers[0].Kind);
        Assert.Equal("first", r.Answers[0].Name);
        Assert.Equal("boolean", r.Answers[1].Kind);
        Assert.Equal("second", r.Answers[1].Name);
        Assert.Equal(0.91, r.Answers[1].Probability!.Value, 3);

        // Nameless positional responses still fall back by index.
        var positional = FakeHandler.Json(HttpStatusCode.OK, """{"answers":[{"type":"predicate","probability":0.2},{"type":"predicate","probability":0.8}]}""");
        var pr = await OpenAi(positional).AskAsync("text", "x", [Bool("first"), Bool("second")]);
        Assert.Equal(0.2, pr.Answers[0].Probability!.Value, 3);
        Assert.Equal(0.8, pr.Answers[1].Probability!.Value, 3);
    }

    [Fact]
    public async Task Foundry_PostsMicrosoftDecisionRequestWithApiKey()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, """
            {"model":"microsoft-decision-1.1","answers":{
              "risk":{"noul":0.25},
              "cat":{"choice":"tech","probabilities":{"billing":0.1,"tech":0.8,"other":0.1}},
              "sev":{"probabilities":{"Low":0.0,"Mid":0.5,"High":0.5}}}}
            """);
        var r = await Foundry(h).AskAsync("json", """{"a":1}""", [Bool(), Choice(), Score()]);

        var (req, body) = Assert.Single(h.Requests);
        Assert.Equal("https://res.services.ai.azure.com/providers/microsoft/v1/systemone", req.RequestUri!.ToString());
        Assert.Equal("az-key", Assert.Single(req.Headers.GetValues("api-key")));
        Assert.Null(req.Headers.Authorization);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("dec-1-1", root.GetProperty("model").GetString());
        Assert.Equal(1, root.GetProperty("state").GetProperty("a").GetInt32());
        var qs = root.GetProperty("questions");
        Assert.Equal("noul", qs.GetProperty("risk").GetProperty("type").GetString());
        Assert.Equal("bad", qs.GetProperty("risk").GetProperty("criteria").GetProperty("true").GetString());
        Assert.Equal("money", qs.GetProperty("cat").GetProperty("criteria").GetProperty("billing").GetString());
        Assert.Equal("tech", qs.GetProperty("cat").GetProperty("criteria").GetProperty("tech").GetString());
        Assert.Equal("Low", qs.GetProperty("sev").GetProperty("criteria")[0].GetString());

        Assert.Equal("foundry:dec-1-1", r.Model);
        Assert.Equal(0.25, r.Answers[0].Probability!.Value, 3);
        Assert.Equal("tech", r.Answers[1].Value);
        Assert.Equal(0.8, r.Answers[1].Confidence!.Value, 3);
        Assert.Equal(2.5, r.Answers[2].Score!.Value, 3); // computed from the probabilities, 1-based
    }

    [Fact]
    public async Task Foundry_ReadsLooseAnswerShapesAndMissingAnswers()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, """
            {"answers":{"risk":0.6,"sev":{"score":2.0,"probabilities":[0.0,0.2,0.8]}}}
            """);
        var r = await Foundry(h).AskAsync("text", "x", [Bool(), Score(), Choice()]);
        Assert.Equal(0.6, r.Answers[0].Probability!.Value, 3);
        Assert.Equal(3.0, r.Answers[1].Score!.Value, 3);
        Assert.Equal("High", r.Answers[1].Level);
        Assert.Equal("refused", r.Answers[2].Kind);
    }

    [Fact]
    public async Task Foundry_ReadsNumericIndexScoreProbabilities()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, """
            {"answers":{"sev":{"type":"score","score":1.6,"probabilities":{"0":0.1,"1":0.2,"2":0.7}}}}
            """);
        var r = await Foundry(h).AskAsync("text", "x", [Score()]);
        var ans = Assert.Single(r.Answers);
        Assert.Equal("score", ans.Kind);
        Assert.Equal("High", ans.Level);
        Assert.Equal(2.6, ans.Score!.Value, 3);
        Assert.Equal(0.7, ans.Confidence!.Value, 3);
        Assert.Equal(0.1, ans.Probabilities!["Low"], 3);
        Assert.Equal(0.2, ans.Probabilities!["Mid"], 3);
        Assert.Equal(0.7, ans.Probabilities!["High"], 3);

        // Even when labels themselves are "1", "2", "3", 0-based keys ("0", "1", "2") must map by index without shifting.
        var numericLabels = new DecisionQuestionDef
        {
            Kind = "score", Name = "num", Instructions = "Rate 1-3?",
            Levels = [new DecisionLevelDef { Label = "1" }, new DecisionLevelDef { Label = "2" }, new DecisionLevelDef { Label = "3" }]
        };
        var h2 = FakeHandler.Json(HttpStatusCode.OK, """
            {"answers":{"num":{"probabilities":{"0":0.1,"1":0.2,"2":0.7}}}}
            """);
        var r2 = await Foundry(h2).AskAsync("text", "x", [numericLabels]);
        var ans2 = Assert.Single(r2.Answers);
        Assert.Equal("3", ans2.Level);
        Assert.Equal(0.1, ans2.Probabilities!["1"], 3);
        Assert.Equal(0.2, ans2.Probabilities!["2"], 3);
        Assert.Equal(0.7, ans2.Probabilities!["3"], 3);
    }

    [Theory]
    [InlineData("https://res.services.ai.azure.com/", "https://res.services.ai.azure.com")]
    [InlineData("res.services.ai.azure.com", "https://res.services.ai.azure.com")]
    [InlineData("https://res.services.ai.azure.com/api/projects/proj", "https://res.services.ai.azure.com")]
    [InlineData("https://res.services.ai.azure.com/providers/microsoft/v1/systemone", "https://res.services.ai.azure.com")]
    [InlineData("https://res.openai.azure.com/openai/v1/", "https://res.openai.azure.com")]
    [InlineData("http://localhost:8080/v1", "http://localhost:8080")]
    [InlineData("http://127.0.0.1:8080/v1", "http://127.0.0.1:8080")]
    [InlineData("http://[::1]:8080/v1", "http://[::1]:8080")]
    public void Foundry_NormalizesPortalEndpoints(string input, string expected) =>
        Assert.Equal(expected, OpenAiDecisionBackend.NormalizeFoundryEndpoint(input));

    [Fact]
    public async Task Endpoints_RejectNonLoopbackHttpByDefault_AllowLoopback_AndHonorOptIn()
    {
        var prev = Environment.GetEnvironmentVariable(OpenAiDecisionBackend.AllowInsecureHttpEnvVar);
        Environment.SetEnvironmentVariable(OpenAiDecisionBackend.AllowInsecureHttpEnvVar, null);
        try
        {
            Assert.Null(OpenAiDecisionBackend.NormalizeFoundryEndpoint("http://remote.example.com"));
            Assert.Equal("http://localhost:11434", OpenAiDecisionBackend.NormalizeFoundryEndpoint("http://localhost:11434/v1"));
            Assert.Equal("http://127.0.0.1:11434", OpenAiDecisionBackend.NormalizeFoundryEndpoint("http://127.0.0.1:11434/v1"));
            Assert.Equal("http://[::1]:11434", OpenAiDecisionBackend.NormalizeFoundryEndpoint("http://[::1]:11434/v1"));

            var h = FakeHandler.Json(HttpStatusCode.OK, "{}");
            var openAiRemoteHttp = new OpenAiDecisionBackend(
                OpenAiFlavor.OpenAi,
                apiKeyProvider: () => "sk-test",
                endpointProvider: () => "http://remote.example.com/v1",
                defaultModelProvider: () => "gpt-6-luna",
                http: new HttpClient(h));
            Assert.Null(openAiRemoteHttp.BaseUrl);
            var ex = await Assert.ThrowsAsync<DecisionBackendException>(() => openAiRemoteHttp.AskAsync("text", "x", [Bool()]));
            Assert.Equal("invalidRequest", ex.ErrorKind);
            Assert.Contains("https://", ex.Message);
            Assert.Contains(OpenAiDecisionBackend.AllowInsecureHttpEnvVar, ex.Message);
            Assert.Empty(h.Requests);

            var openAiLocalHttp = new OpenAiDecisionBackend(
                OpenAiFlavor.OpenAi,
                apiKeyProvider: () => "sk-test",
                endpointProvider: () => "http://localhost:11434/v1",
                defaultModelProvider: () => "gpt-6-luna",
                http: new HttpClient(h));
            Assert.Equal("http://localhost:11434/v1", openAiLocalHttp.BaseUrl);

            Environment.SetEnvironmentVariable(OpenAiDecisionBackend.AllowInsecureHttpEnvVar, "1");
            Assert.Equal("http://remote.example.com", OpenAiDecisionBackend.NormalizeFoundryEndpoint("http://remote.example.com"));
            Assert.Equal("http://remote.example.com/v1", openAiRemoteHttp.BaseUrl);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OpenAiDecisionBackend.AllowInsecureHttpEnvVar, prev);
        }
    }

    [Fact]
    public async Task Foundry_WithoutEndpointOrDeployment_FailsBeforeCallingTheApi()
    {
        var env = Environment.GetEnvironmentVariable(OpenAiDecisionBackend.FoundryEndpointEnvVar);
        Environment.SetEnvironmentVariable(OpenAiDecisionBackend.FoundryEndpointEnvVar, null);
        try
        {
            var h = FakeHandler.Json(HttpStatusCode.OK, "{}");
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
    public async Task Foundry_404_HintsAtEndpointAndDeployment()
    {
        var h = FakeHandler.Json(HttpStatusCode.NotFound, """{"error":{"message":"DeploymentNotFound"}}""");
        var ex = await Assert.ThrowsAsync<DecisionBackendException>(() => Foundry(h).AskAsync("text", "x", [Bool()]));
        Assert.Equal("noModel", ex.ErrorKind);
        Assert.Contains("Microsoft-Decision", ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "unauthorized")]
    [InlineData(HttpStatusCode.NotFound, "noModel")]
    [InlineData((HttpStatusCode)422, "invalidRequest")]
    [InlineData(HttpStatusCode.InternalServerError, "unavailable")]
    public async Task HttpErrors_MapToErrorKinds(HttpStatusCode status, string kind)
    {
        var h = FakeHandler.Json(status, """{"error":{"message":"nope"}}""");
        var ex = await Assert.ThrowsAsync<DecisionBackendException>(() => OpenAi(h).AskAsync("text", "x", [Bool()]));
        Assert.Equal(kind, ex.ErrorKind);
        Assert.Contains("nope", ex.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(256)]
    public async Task ChoiceOptionCountOutsideTheApiLimits_IsRejectedUpFront(int count)
    {
        var q = new DecisionQuestionDef
        {
            Kind = "choice", Name = "c", Instructions = "?",
            Options = Enumerable.Range(0, count).Select(i => new DecisionOptionDef { Value = "o" + i }).ToList()
        };
        var h = FakeHandler.Json(HttpStatusCode.OK, "{}");
        var ex = await Assert.ThrowsAsync<DecisionBackendException>(() => OpenAi(h).AskAsync("text", "x", [q]));
        Assert.Equal("invalidRequest", ex.ErrorKind);
        Assert.Empty(h.Requests);
    }

    [Fact]
    public async Task CheckConnection_OpenAiListsOnlyTheDecisionModelAndNeedsAKey()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, """{"data":[{"id":"gpt-4.1-mini"},{"id":"gpt-6-luna"},{"id":"text-embedding-3-small"}]}""");
        var ok = await OpenAi(h, model: "gpt-4.1-mini").CheckConnectionAsync();
        Assert.True(ok.Ok);
        Assert.Equal("GET", h.Requests[0].Request.Method.Method);
        Assert.Equal("https://fake.test/v1/models", h.Requests[0].Request.RequestUri!.ToString());
        Assert.Equal(["openai:gpt-6-luna"], ok.Models.Select(m => m.Id));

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

    [Fact]
    public async Task CheckConnection_FoundryAsksTheDeploymentOneQuestion()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, """{"answers":{"ok":{"noul":0.99}}}""");
        var ok = await Foundry(h).CheckConnectionAsync();
        Assert.True(ok.Ok, ok.Message);
        Assert.EndsWith("/providers/microsoft/v1/systemone", Assert.Single(h.Requests).Request.RequestUri!.ToString());
        Assert.Equal(["foundry:dec-1-1"], ok.Models.Select(m => m.Id));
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
    [InlineData("openai:gpt-6-luna", "openai")]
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

    [Fact]
    public async Task OpenAi_DuplicateChoiceValuesOrScoreLabels_ThrowInvalidRequest()
    {
        var h = FakeHandler.Json(HttpStatusCode.OK, "{}");
        var dupChoice = new DecisionQuestionDef
        {
            Kind = "choice",
            Name = "cat",
            Instructions = "Category?",
            Options = [new() { Value = "other" }, new() { Value = "other" }]
        };
        var exChoice = await Assert.ThrowsAsync<DecisionBackendException>(() => OpenAi(h).AskAsync("text", "hello", [dupChoice]));
        Assert.Equal("invalidRequest", exChoice.ErrorKind);

        var dupScore = new DecisionQuestionDef
        {
            Kind = "score",
            Name = "sev",
            Instructions = "Severity?",
            Levels = [new() { Label = "Same" }, new() { Label = "Same" }]
        };
        var exScore = await Assert.ThrowsAsync<DecisionBackendException>(() => OpenAi(h).AskAsync("text", "hello", [dupScore]));
        Assert.Equal("invalidRequest", exScore.ErrorKind);
    }

    [Fact]
    public async Task DefaultHttpClient_SetsPooledConnectionLifetimeToFiveMinutes()
    {
        using (var handler = OpenAiDecisionBackend.CreateHttpHandler())
        {
            Assert.Equal(TimeSpan.FromMinutes(5), handler.PooledConnectionLifetime);
        }

        await using var backend = new OpenAiDecisionBackend(OpenAiFlavor.OpenAi);
        var httpField = typeof(OpenAiDecisionBackend).GetField("_http", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(httpField);
        var http = Assert.IsType<HttpClient>(httpField.GetValue(backend));
        var handlerField = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(handlerField);
        var socketsHandler = Assert.IsType<SocketsHttpHandler>(handlerField.GetValue(http));
        Assert.Equal(TimeSpan.FromMinutes(5), socketsHandler.PooledConnectionLifetime);
        Assert.Equal(TimeSpan.FromSeconds(100), http.Timeout);
    }
}
