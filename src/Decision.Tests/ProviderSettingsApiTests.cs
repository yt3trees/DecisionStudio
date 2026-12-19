using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Decision.Core.Copilot;
using Decision.Core.Models;
using Decision.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Decision.Tests;

/// <summary>Tests that change TYPESAFE_API_KEY run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TypeSafeEnvCollection
{
    public const string Name = "TypeSafe environment";
}

/// <summary>Decision engine settings, connection checks and input-aware gate preview over HTTP.</summary>
[Collection(TypeSafeEnvCollection.Name)]
public sealed class ProviderSettingsApiTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(Path.GetTempPath(), "decision-provider-api-" + Guid.NewGuid().ToString("N"));
    private readonly FakeCopilot _copilot = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;
    private readonly string _settingsFile;
    private readonly string? _envKey;

    public ProviderSettingsApiTests()
    {
        Directory.CreateDirectory(_tempDirectory);
        _settingsFile = Path.Combine(_tempDirectory, "settings.json");
        // Keep the developer's real key out of these assertions.
        _envKey = Environment.GetEnvironmentVariable(JevDecisionBackend.ApiKeyEnvVar);
        Environment.SetEnvironmentVariable(JevDecisionBackend.ApiKeyEnvVar, null);
        var settings = new UserSettingsStore(_settingsFile);
        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ProfilesDir", _tempDirectory)
                    .UseSetting("HistoryFile", Path.Combine(_tempDirectory, "history.jsonl"))
                    .UseSetting("SettingsFile", _settingsFile);
                builder.ConfigureTestServices(services =>
                    services.AddSingleton(_ => new RoutingDecisionBackend(
                        _copilot, new JevDecisionBackend(settings.GetJevApiKey, baseUrl: "http://127.0.0.1:9"), settings.Load,
                        new OpenAiDecisionBackend(OpenAiFlavor.OpenAi, settings.GetOpenAiApiKey, () => "http://127.0.0.1:9/v1", settings.GetOpenAiDefaultModel),
                        new OpenAiDecisionBackend(OpenAiFlavor.Foundry, settings.GetFoundryApiKey, () => "http://127.0.0.1:9", settings.GetFoundryDefaultDeployment))));
            });
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        Environment.SetEnvironmentVariable(JevDecisionBackend.ApiKeyEnvVar, _envKey);
        if (Directory.Exists(_tempDirectory)) Directory.Delete(_tempDirectory, recursive: true);
    }

    [Fact]
    public async Task Settings_DefaultToCopilotAndNeverEchoTheKey()
    {
        var initial = await GetJson("/api/settings/decision-provider");
        Assert.Equal("copilot", initial.GetProperty("provider").GetString());
        Assert.Equal("jev-latest", initial.GetProperty("jevDefaultModel").GetString());
        Assert.Null(KeySource(initial));

        using var put = await _client.PutAsJsonAsync("/api/settings/decision-provider",
            new { provider = "jev", jevDefaultModel = "jev-1.14.0", jevApiKey = "secret-key-123" });
        var body = await put.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.DoesNotContain("secret-key-123", body);
        var saved = JsonDocument.Parse(body).RootElement;
        Assert.Equal("jev", saved.GetProperty("provider").GetString());
        Assert.Equal("jev-1.14.0", saved.GetProperty("jevDefaultModel").GetString());
        Assert.Equal("settings", KeySource(saved));
        Assert.Equal("secret-key-123", new UserSettingsStore(_settingsFile).GetJevApiKey());

        // A null key keeps the saved one; clearJevApiKey removes it.
        using var keep = await _client.PutAsJsonAsync("/api/settings/decision-provider", new { provider = "copilot" });
        Assert.Equal("settings", KeySource(await ReadJson(keep)));
        using var clear = await _client.PutAsJsonAsync("/api/settings/decision-provider", new { clearJevApiKey = true });
        Assert.Null(KeySource(await ReadJson(clear)));
    }

    [Theory]
    [InlineData("{\"provider\":\"claude\"}")]
    [InlineData("{\"jevDefaultModel\":\"gpt-6\"}")]
    [InlineData("{\"jevDefaultModel\":\"jev- 1\"}")]
    [InlineData("{\"openAiBaseUrl\":\"ftp://x\"}")]
    public async Task Settings_RejectUnknownProviderOrNonJevModel(string json)
    {
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        using var put = await _client.PutAsync("/api/settings/decision-provider", content);
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
    }

    [Fact]
    public async Task CheckCopilot_ReportsModelsOrTheErrorKind()
    {
        _copilot.Models = [new DecisionModelSummary { Id = "copilot-decide", Name = "Copilot", IsDefault = true }];
        var ok = await PostJson("/api/providers/copilot/check");
        Assert.True(ok.GetProperty("ok").GetBoolean());
        Assert.Equal("copilot-decide", ok.GetProperty("models")[0].GetProperty("id").GetString());

        _copilot.Error = new DecisionBackendException("unauthenticated", "no token");
        var ng = await PostJson("/api/providers/copilot/check");
        Assert.False(ng.GetProperty("ok").GetBoolean());
        Assert.Equal("unauthenticated", ng.GetProperty("errorKind").GetString());
        Assert.Contains("Not signed in", ng.GetProperty("message").GetString());
    }

    [Fact]
    public async Task CheckJev_WithoutKeyFailsWithoutCallingTheApi()
    {
        var r = await PostJson("/api/providers/jev/check");
        Assert.False(r.GetProperty("ok").GetBoolean());
        Assert.Equal("unauthorized", r.GetProperty("errorKind").GetString());

        using var bad = await _client.PostAsync("/api/providers/claude/check", null);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Settings_AcceptManualJevVersionAndOpenAiFoundryFieldsWithoutEchoingKeys()
    {
        var envNames = new[] { OpenAiDecisionBackend.OpenAiKeyEnvVar, OpenAiDecisionBackend.FoundryKeyEnvVar, OpenAiDecisionBackend.FoundryEndpointEnvVar };
        var saved = envNames.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        foreach (var n in envNames) Environment.SetEnvironmentVariable(n, null);
        try
        {
            var initial = await GetJson("/api/settings/decision-provider");
            Assert.Equal("gpt-6-luna", initial.GetProperty("openAiDefaultModel").GetString());
            Assert.Null(Str(initial, "openAiKeySource"));
            Assert.Null(Str(initial, "foundryKeySource"));

            using var put = await _client.PutAsJsonAsync("/api/settings/decision-provider", new
            {
                provider = "foundry",
                jevDefaultModel = "jev-1.17.0",
                openAiApiKey = "sk-secret-1",
                openAiDefaultModel = "openai:gpt-6-luna-decisions",
                foundryApiKey = "az-secret-2",
                foundryEndpoint = "https://res.services.ai.azure.com/",
                foundryDefaultDeployment = "dep-mini"
            });
            put.EnsureSuccessStatusCode();
            var raw = await put.Content.ReadAsStringAsync();
            Assert.DoesNotContain("sk-secret-1", raw);
            Assert.DoesNotContain("az-secret-2", raw);
            var body = JsonDocument.Parse(raw).RootElement;
            Assert.Equal("foundry", body.GetProperty("provider").GetString());
            Assert.Equal("jev-1.17.0", body.GetProperty("jevDefaultModel").GetString());
            Assert.Equal("gpt-6-luna", body.GetProperty("openAiDefaultModel").GetString()); // prefix stripped, gateway id mapped
            Assert.Equal("settings", body.GetProperty("openAiKeySource").GetString());
            Assert.Equal("settings", body.GetProperty("foundryKeySource").GetString());
            Assert.Equal("dep-mini", body.GetProperty("foundryDefaultDeployment").GetString());

            var stored = new UserSettingsStore(_settingsFile).Load();
            Assert.Equal("sk-secret-1", stored.OpenAiApiKey);
            Assert.Equal("az-secret-2", stored.FoundryApiKey);

            using var clear = await _client.PutAsJsonAsync("/api/settings/decision-provider", new { clearOpenAiApiKey = true, clearFoundryApiKey = true });
            var cleared = await ReadJson(clear);
            Assert.Null(Str(cleared, "openAiKeySource"));
            Assert.Null(Str(cleared, "foundryKeySource"));
            Assert.Equal("dep-mini", cleared.GetProperty("foundryDefaultDeployment").GetString());
        }
        finally
        {
            foreach (var (n, v) in saved) Environment.SetEnvironmentVariable(n, v);
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [Fact]
    public async Task CheckOpenAiAndFoundry_WithoutKeyFailWithoutCallingTheApi()
    {
        var envNames = new[] { OpenAiDecisionBackend.OpenAiKeyEnvVar, OpenAiDecisionBackend.FoundryKeyEnvVar };
        var saved = envNames.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        foreach (var n in envNames) Environment.SetEnvironmentVariable(n, null);
        try
        {
            foreach (var p in new[] { "openai", "foundry" })
            {
                var r = await PostJson($"/api/providers/{p}/check");
                Assert.False(r.GetProperty("ok").GetBoolean());
                Assert.Equal(p, r.GetProperty("provider").GetString());
                Assert.Equal("unauthorized", r.GetProperty("errorKind").GetString());
            }
        }
        finally
        {
            foreach (var (n, v) in saved) Environment.SetEnvironmentVariable(n, v);
        }
    }

    [Fact]
    public async Task ProviderSetting_RoutesBlankModelToJev()
    {
        using var put = await _client.PutAsJsonAsync("/api/settings/decision-provider", new { provider = "jev" });
        put.EnsureSuccessStatusCode();
        var routing = _factory.Services.GetRequiredService<RoutingDecisionBackend>();

        // No key: the Jev backend refuses before any HTTP call, which proves the request went to Jev, not Copilot.
        var ex = await Assert.ThrowsAsync<DecisionBackendException>(() => routing.AskAsync("text", "x",
            [new DecisionQuestionDef { Kind = "boolean", Name = "q", Instructions = "?" }]));
        Assert.Equal("unauthorized", ex.ErrorKind);
        Assert.Equal(0, _copilot.AskCalls);
    }

    [Fact]
    public async Task GatePreview_UsesInputValuesSentByTheClient()
    {
        var profile = new DecisionProfile
        {
            Id = "invoice",
            PrimaryQuestion = "hasRisk",
            Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "hasRisk", Instructions = "?" }],
            Routes =
            [
                new DecisionRouteDef { Id = "hold", Condition = new DecisionRouteCondition { Input = "checks.totalMatches", Operator = "eq", StringValue = "false" } },
                new DecisionRouteDef { Id = "approve", Condition = new DecisionRouteCondition { IsDefault = true } }
            ]
        };
        using var response = await _client.PostAsJsonAsync("/api/gate-preview", new
        {
            profile,
            savedThreshold = 0.75,
            savedWarnBand = 0.15,
            rows = new object[]
            {
                new { answers = new[] { new { name = "hasRisk", kind = "boolean", probability = 0.1 } }, inputValues = new Dictionary<string, object> { ["checks.totalMatches"] = false } },
                new { answers = new[] { new { name = "hasRisk", kind = "boolean", probability = 0.1 } } }
            }
        });
        var rows = await ReadJson(response);
        Assert.Equal("hold", rows[0].GetProperty("outcome").GetProperty("routeId").GetString());
        Assert.Equal("approve", rows[1].GetProperty("outcome").GetProperty("routeId").GetString());
    }

    // The API omits null properties (WhenWritingNull), so "no key" is an absent property.
    private static string? KeySource(JsonElement e) =>
        e.TryGetProperty("jevKeySource", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private async Task<JsonElement> GetJson(string url)
    {
        using var r = await _client.GetAsync(url);
        return await ReadJson(r);
    }

    private async Task<JsonElement> PostJson(string url)
    {
        using var r = await _client.PostAsync(url, null);
        return await ReadJson(r);
    }

    private static async Task<JsonElement> ReadJson(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private sealed class FakeCopilot : IDecisionBackend
    {
        public List<DecisionModelSummary> Models { get; set; } = [];
        public DecisionBackendException? Error { get; set; }
        public int AskCalls { get; private set; }

        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default)
            => Error is not null ? Task.FromException<IReadOnlyList<DecisionModelSummary>>(Error) : Task.FromResult<IReadOnlyList<DecisionModelSummary>>(Models);

        public Task<DecisionBackendAskResult> AskAsync(string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions,
            string? model = null, int timeoutMs = 5000, string? purpose = null, CancellationToken cancellationToken = default)
        {
            AskCalls++;
            return Task.FromResult(new DecisionBackendAskResult([], model, 1));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
