using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Decision.Core.Copilot;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

[Collection(TypeSafeEnvCollection.Name)]
public sealed class JevDecisionBackendTests
{
    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();
        public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

        public FakeHandler Enqueue(HttpStatusCode status, string json, Action<HttpResponseMessage>? configure = null)
        {
            _responses.Enqueue(_ =>
            {
                var r = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
                configure?.Invoke(r);
                return r;
            });
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request, body));
            return _responses.Dequeue()(request);
        }
    }

    private static JevDecisionBackend NewBackend(FakeHandler h, string? key = "test-key") =>
        new(new HttpClient(h), key, "http://fake.test");

    private static DecisionQuestionDef Bool(string name = "risk", string? t = "bad", string? f = "ok") =>
        new() { Kind = "boolean", Name = name, Instructions = "Q?", WhenTrue = t, WhenFalse = f };

    private static DecisionQuestionDef Choice() => new()
    {
        Kind = "choice", Name = "cat", Instructions = "cat?",
        Options = [new DecisionOptionDef { Value = "a", Description = "desc a" }, new DecisionOptionDef { Value = "b" }]
    };

    private static DecisionQuestionDef Score() => new()
    {
        Kind = "score", Name = "sev", Instructions = "sev?",
        Levels = [new DecisionLevelDef { Label = "Low", Description = "l" }, new DecisionLevelDef { Label = "Mid" }, new DecisionLevelDef { Label = "High" }]
    };

    [Fact]
    public async Task Request_BuildsNoulChoiceScoreAndTextState()
    {
        var h = new FakeHandler().Enqueue(HttpStatusCode.OK, """{"model":"jev-1.14.0","answers":{}}""");
        await NewBackend(h).AskAsync("text", "hello", [Bool(), Choice(), Score()], "jev-latest");

        var (req, body) = Assert.Single(h.Requests);
        Assert.Equal("http://fake.test/v1/systemone", req.RequestUri!.ToString());
        Assert.Equal("Bearer", req.Headers.Authorization!.Scheme);
        Assert.Equal("test-key", req.Headers.Authorization.Parameter);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("jev-latest", root.GetProperty("model").GetString());
        Assert.Equal("hello", root.GetProperty("state").GetString());
        var qs = root.GetProperty("questions");
        Assert.Equal("noul", qs.GetProperty("risk").GetProperty("type").GetString());
        Assert.Equal("bad", qs.GetProperty("risk").GetProperty("criteria").GetProperty("true").GetString());
        Assert.Equal("ok", qs.GetProperty("risk").GetProperty("criteria").GetProperty("false").GetString());
        var choice = qs.GetProperty("cat").GetProperty("criteria");
        Assert.Equal("desc a", choice.GetProperty("a").GetString());
        Assert.Equal(JsonValueKind.Null, choice.GetProperty("b").ValueKind);
        var score = qs.GetProperty("sev").GetProperty("criteria");
        Assert.Equal("Low: l", score[0].GetString());
        Assert.Equal("Mid", score[1].GetString());
    }

    [Fact]
    public async Task Request_OmitsEmptyBooleanCriteria_AndPassesJsonState()
    {
        var h = new FakeHandler().Enqueue(HttpStatusCode.OK, """{"model":"m","answers":{}}""");
        await NewBackend(h).AskAsync("json", """{"a":[1,2]}""", [Bool(t: null, f: "")]);

        using var doc = JsonDocument.Parse(h.Requests[0].Body);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.GetProperty("state").ValueKind);
        Assert.Equal(2, doc.RootElement.GetProperty("state").GetProperty("a").GetArrayLength());
        Assert.False(doc.RootElement.GetProperty("questions").GetProperty("risk").TryGetProperty("criteria", out _));
        Assert.Equal("jev-latest", doc.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task InvalidJsonContext_IsInvalidRequest()
    {
        var ex = await Assert.ThrowsAsync<DecisionBackendException>(() =>
            NewBackend(new FakeHandler()).AskAsync("json", "{nope", [Bool()]));
        Assert.Equal("invalidRequest", ex.ErrorKind);
    }

    [Fact]
    public async Task Response_MapsBooleanChoiceScoreAndMissing()
    {
        var json = """
        {"model":"jev-1.14.0","answers":{
          "risk":{"type":"noul","noul":0.97},
          "cat":{"type":"choice","choice":"a","confidence":0.004,"probabilities":{"a":0.5,"b":0.498}},
          "sev":{"type":"score","score":1.6,"confidence":0.4,"probabilities":{"0":0.1,"1":0.2,"2":0.7}}
        }}
        """;
        var h = new FakeHandler().Enqueue(HttpStatusCode.OK, json);
        var r = await NewBackend(h).AskAsync("text", "x", [Bool(), Choice(), Score(), Bool("gone")], "jev-latest");

        Assert.Equal("jev-1.14.0", r.Model);
        Assert.Equal(0.97, r.Answers[0].Probability);
        Assert.Equal("a", r.Answers[1].Value);
        Assert.True(r.Answers[1].Tied);
        Assert.Equal(0.5, r.Answers[1].Confidence); // the top probability, not Jev's concentration measure
        Assert.Equal(0.498, r.Answers[1].Probabilities!["b"]);
        var s = r.Answers[2];
        Assert.Equal("High", s.Level);
        Assert.Equal(2.6, s.Score!.Value, 6);
        Assert.Equal(0.7, s.Confidence);
        Assert.False(s.Tied);
        Assert.Equal(0.7, s.Probabilities!["High"]);
        Assert.Equal("refused", r.Answers[3].Kind);
    }

    [Fact]
    public async Task MissingKey_IsUnauthorized()
    {
        var old = Environment.GetEnvironmentVariable(JevDecisionBackend.ApiKeyEnvVar);
        Environment.SetEnvironmentVariable(JevDecisionBackend.ApiKeyEnvVar, null);
        try
        {
            var b = new JevDecisionBackend(new HttpClient(new FakeHandler()), apiKey: null, baseUrl: "http://fake.test");
            var ex = await Assert.ThrowsAsync<DecisionBackendException>(() => b.AskAsync("text", "x", [Bool()]));
            Assert.Equal("unauthorized", ex.ErrorKind);
            Assert.Empty(await b.ListModelsAsync());
        }
        finally
        {
            Environment.SetEnvironmentVariable(JevDecisionBackend.ApiKeyEnvVar, old);
        }
    }

    [Theory]
    [InlineData(401, "unauthorized")]
    [InlineData(422, "invalidRequest")]
    [InlineData(400, "invalidRequest")]
    public async Task HttpErrors_MapToErrorKinds(int status, string kind)
    {
        var h = new FakeHandler().Enqueue((HttpStatusCode)status, """{"detail":[{"loc":["body"],"msg":"bad thing","type":"x"}]}""");
        var ex = await Assert.ThrowsAsync<DecisionBackendException>(() => NewBackend(h).AskAsync("text", "x", [Bool()]));
        Assert.Equal(kind, ex.ErrorKind);
        Assert.Contains("bad thing", ex.Message);
    }

    [Fact]
    public async Task RateLimit_RetriesThenSucceeds()
    {
        var h = new FakeHandler()
            .Enqueue((HttpStatusCode)429, "{}", r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero))
            .Enqueue((HttpStatusCode)529, "{}")
            .Enqueue(HttpStatusCode.OK, """{"model":"m","answers":{"risk":{"type":"noul","noul":0.1}}}""");
        var r = await NewBackend(h).AskAsync("text", "x", [Bool()]);
        Assert.Equal(3, h.Requests.Count);
        Assert.Equal(0.1, r.Answers[0].Probability);
    }

    [Fact]
    public async Task RateLimit_GivesUpAfterTwoRetries()
    {
        var h = new FakeHandler();
        for (var i = 0; i < 3; i++)
        {
            h.Enqueue((HttpStatusCode)429, "{}", r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero));
        }

        var ex = await Assert.ThrowsAsync<DecisionBackendException>(() => NewBackend(h).AskAsync("text", "x", [Bool()]));
        Assert.Equal("rateLimited", ex.ErrorKind);
        Assert.Equal(3, h.Requests.Count);
    }

    // ---- Routing ----

    private sealed class SpyBackend(string name, IReadOnlyList<DecisionModelSummary>? models = null, bool failList = false) : IDecisionBackend
    {
        public string? LastModel { get; private set; }
        public int Calls { get; private set; }
        public bool Disposed { get; private set; }

        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            failList
                ? throw new DecisionBackendException("unauthenticated", "not signed in")
                : Task.FromResult(models ?? []);

        public Task<DecisionBackendAskResult> AskAsync(string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions,
            string? model = null, int timeoutMs = 5000, string? purpose = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastModel = model;
            return Task.FromResult(new DecisionBackendAskResult([], name, 1));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static DecisionModelSummary M(string id) => new() { Id = id, Name = id };

    [Theory]
    [InlineData("jev-latest", "jev")]
    [InlineData("JEV-1.14.0", "jev")]
    [InlineData("gpt-5", "copilot")]
    public async Task Routing_ByModelPrefix(string model, string expected)
    {
        var copilot = new SpyBackend("copilot");
        var jev = new SpyBackend("jev");
        var r = await new RoutingDecisionBackend(copilot, jev).AskAsync("text", "x", [Bool()], model);
        Assert.Equal(expected, r.Model);
    }

    [Fact]
    public async Task Routing_NoModel_FollowsSettings()
    {
        var copilot = new SpyBackend("copilot");
        var jev = new SpyBackend("jev");
        var settings = new UserSettings();
        var router = new RoutingDecisionBackend(copilot, jev, () => settings);

        Assert.Equal("copilot", (await router.AskAsync("text", "x", [Bool()])).Model);

        settings = new UserSettings { DecisionProvider = "jev" };
        await router.AskAsync("text", "x", [Bool()]);
        Assert.Equal("jev-latest", jev.LastModel);

        settings = new UserSettings { DecisionProvider = "jev", JevDefaultModel = "jev-preview" };
        await router.AskAsync("text", "x", [Bool()], "  ");
        Assert.Equal("jev-preview", jev.LastModel);

        // explicit non-Jev model stays on Copilot even when provider is jev
        Assert.Equal("copilot", (await router.AskAsync("text", "x", [Bool()], "gpt-5")).Model);
    }

    [Fact]
    public async Task Routing_ListModels_CombinesAndToleratesOneFailure()
    {
        var both = new RoutingDecisionBackend(new SpyBackend("c", [M("c1")]), new SpyBackend("j", [M("jev-latest")]));
        Assert.Equal(["c1", "jev-latest"], (await both.ListModelsAsync()).Select(m => m.Id));

        var copilotFails = new RoutingDecisionBackend(new SpyBackend("c", failList: true), new SpyBackend("j", [M("jev-latest")]));
        Assert.Single(await copilotFails.ListModelsAsync());

        var allFail = new RoutingDecisionBackend(new SpyBackend("c", failList: true), new SpyBackend("j"));
        await Assert.ThrowsAsync<DecisionBackendException>(() => allFail.ListModelsAsync());

        var jevFails = new RoutingDecisionBackend(new SpyBackend("c", [M("c1")]), new SpyBackend("j", failList: true));
        Assert.Single(await jevFails.ListModelsAsync());
    }

    [Fact]
    public async Task Routing_Dispose_DisposesBoth()
    {
        var c = new SpyBackend("c");
        var j = new SpyBackend("j");
        await new RoutingDecisionBackend(c, j).DisposeAsync();
        Assert.True(c.Disposed && j.Disposed);
    }

    // ---- Provider check ----

    [Fact]
    public async Task CheckProvider_Copilot_OkNoModelAndError()
    {
        var ok = await new RoutingDecisionBackend(new SpyBackend("c", [M("c1")]), new SpyBackend("j")).CheckProviderAsync("copilot");
        Assert.True(ok.Ok);
        Assert.Equal("copilot", ok.Provider);
        Assert.Single(ok.Models);

        var none = await new RoutingDecisionBackend(new SpyBackend("c", []), new SpyBackend("j")).CheckProviderAsync("copilot");
        Assert.False(none.Ok);
        Assert.Equal("noModel", none.ErrorKind);

        var err = await new RoutingDecisionBackend(new SpyBackend("c", failList: true), new SpyBackend("j")).CheckProviderAsync("copilot");
        Assert.False(err.Ok);
        Assert.Equal("unauthenticated", err.ErrorKind);
        Assert.False(string.IsNullOrWhiteSpace(err.Message));
    }

    [Fact]
    public async Task CheckProvider_Jev_UsesModelsEndpointAndMapsStatus()
    {
        var h = new FakeHandler().Enqueue(HttpStatusCode.OK, """{"data":[]}""").Enqueue(HttpStatusCode.Unauthorized, """{"detail":"bad key"}""");
        var jev = NewBackend(h);
        var router = new RoutingDecisionBackend(new SpyBackend("c"), jev);

        var ok = await router.CheckProviderAsync("jev");
        Assert.True(ok.Ok);
        Assert.NotEmpty(ok.Models);
        Assert.Equal(HttpMethod.Get, h.Requests[0].Request.Method);
        Assert.Equal("http://fake.test/v1/models", h.Requests[0].Request.RequestUri!.ToString());

        var bad = await router.CheckProviderAsync("jev");
        Assert.False(bad.Ok);
        Assert.Equal("unauthorized", bad.ErrorKind);
    }

    [Fact]
    public async Task CheckProvider_Jev_NoKey_SendsNothing()
    {
        var old = Environment.GetEnvironmentVariable(JevDecisionBackend.ApiKeyEnvVar);
        Environment.SetEnvironmentVariable(JevDecisionBackend.ApiKeyEnvVar, null);
        try
        {
            var h = new FakeHandler();
            var jev = new JevDecisionBackend(new HttpClient(h), apiKey: null, baseUrl: "http://fake.test");
            var s = await new RoutingDecisionBackend(new SpyBackend("c"), jev).CheckProviderAsync("jev");
            Assert.False(s.Ok);
            Assert.Equal("unauthorized", s.ErrorKind);
            Assert.Empty(h.Requests);
        }
        finally
        {
            Environment.SetEnvironmentVariable(JevDecisionBackend.ApiKeyEnvVar, old);
        }
    }

    [Fact]
    public async Task ApiKeyProvider_IsResolvedPerCall()
    {
        var key = "k1";
        var h = new FakeHandler()
            .Enqueue(HttpStatusCode.OK, """{"model":"m","answers":{}}""")
            .Enqueue(HttpStatusCode.OK, """{"model":"m","answers":{}}""");
        var b = new JevDecisionBackend(() => key, new HttpClient(h), "http://fake.test");
        await b.AskAsync("text", "x", [Bool()]);
        key = "k2";
        await b.AskAsync("text", "x", [Bool()]);
        Assert.Equal("k1", h.Requests[0].Request.Headers.Authorization!.Parameter);
        Assert.Equal("k2", h.Requests[1].Request.Headers.Authorization!.Parameter);
    }

    [Fact]
    public void UserSettings_ProviderAndJevFields_Persist()
    {
        var file = Path.Combine(Path.GetTempPath(), "ds-" + Guid.NewGuid().ToString("N"), "settings.json");
        var store = new UserSettingsStore(file);
        Assert.Equal("copilot", store.GetDecisionProvider());
        Assert.Equal("jev-latest", store.GetJevDefaultModel());
        Assert.Null(store.GetJevApiKey());

        store.SetDecisionProvider("JEV");
        store.SetJevApiKey(" secret ");
        store.SetJevDefaultModel("jev-preview");

        var again = new UserSettingsStore(file);
        Assert.Equal("jev", again.GetDecisionProvider());
        Assert.Equal("secret", again.GetJevApiKey());
        Assert.Equal("jev-preview", again.GetJevDefaultModel());

        again.SetJevApiKey("");
        Assert.Null(new UserSettingsStore(file).GetJevApiKey());
        Directory.Delete(Path.GetDirectoryName(file)!, true);
    }

    [Fact]
    public async Task DefaultHttpClient_SetsPooledConnectionLifetimeToFiveMinutes()
    {
        using (var handler = JevDecisionBackend.CreateHttpHandler())
        {
            Assert.Equal(TimeSpan.FromMinutes(5), handler.PooledConnectionLifetime);
        }

        await using var backend = new JevDecisionBackend();
        var httpField = typeof(JevDecisionBackend).GetField("_http", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(httpField);
        var http = Assert.IsType<HttpClient>(httpField.GetValue(backend));
        var handlerField = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(handlerField);
        var socketsHandler = Assert.IsType<SocketsHttpHandler>(handlerField.GetValue(http));
        Assert.Equal(TimeSpan.FromMinutes(5), socketsHandler.PooledConnectionLifetime);
        Assert.Equal(TimeSpan.FromSeconds(100), http.Timeout);
    }
}
