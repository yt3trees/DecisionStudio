using System.Text.Json;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Mcp;
using Xunit;

namespace Decision.Tests;

/// <summary>route.agentAction and profile.onErrorAction: what an agent calling a profile should do next.</summary>
public sealed class AgentActionTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(Path.GetTempPath(), "decision-agent-action-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    private static DecisionProfile Gate(string? onError = null, string? allowAction = "proceed") => new()
    {
        Id = "gate",
        PrimaryQuestion = "isRisky",
        OnErrorAction = onError,
        Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "isRisky", Instructions = "?" }],
        Routes =
        [
            new DecisionRouteDef { Id = "block", Description = "Do not run it", AgentAction = "stop", Condition = new DecisionRouteCondition { Question = "isRisky", Operator = "gte", UseProfileThreshold = true } },
            new DecisionRouteDef { Id = "review", AgentAction = "ASK-HUMAN", Condition = new DecisionRouteCondition { Question = "isRisky", Operator = "gte", UseProfileWarnThreshold = true } },
            new DecisionRouteDef { Id = "allow", AgentAction = allowAction, Condition = new DecisionRouteCondition { IsDefault = true } }
        ]
    };

    private static DecisionAnswerDto Risky(double p) => new() { Kind = "boolean", Name = "isRisky", Probability = p };

    [Theory]
    [InlineData(0.9, "block", "stop")]
    [InlineData(0.65, "review", "ask_human")]
    [InlineData(0.1, "allow", "proceed")]
    public void Evaluate_ReturnsTheChosenRoutesActionInCanonicalForm(double p, string route, string action)
    {
        var outcome = RouteEvaluator.Evaluate(Gate(), [Risky(p)]);
        Assert.Equal(route, outcome.RouteId);
        Assert.Equal(action, outcome.AgentAction);
    }

    [Fact]
    public async Task Execute_CarriesActionAndDescription()
    {
        var service = Service(out _);
        var result = await service.ExecuteLoadedProfileAsync("p", Gate(), new DecisionExecutionRequest { Mode = "mock", ContextText = "rm -rf /", MockAnswers = [Risky(0.95)] });

        Assert.Equal("stop", result.AgentAction);
        Assert.Equal("Do not run it", result.RouteDescription);
    }

    [Fact]
    public async Task Execute_UnsetActionIsOmitted()
    {
        var service = Service(out _);
        var result = await service.ExecuteLoadedProfileAsync("p", Gate(allowAction: null), new DecisionExecutionRequest { Mode = "mock", ContextText = "ls", MockAnswers = [Risky(0.05)] });

        Assert.Null(result.AgentAction);
        Assert.DoesNotContain("agentAction", JsonSerializer.Serialize(result));
    }

    [Theory]
    [InlineData(null, "stop")]
    [InlineData("ask_human", "ask_human")]
    [InlineData("nonsense", "stop")]
    public async Task Execute_FailureUsesOnErrorActionDefaultingToStop(string? onError, string expected)
    {
        var store = new DecisionProfileStore(_tempDirectory);
        var failing = new FailingBackend();
        var service = new DecisionExecutionService(store, failing, failing);

        var result = await service.ExecuteLoadedProfileAsync("p", Gate(onError), new DecisionExecutionRequest { Mode = "live", ContextText = "x" });

        Assert.Equal("error", result.Route);
        Assert.NotNull(result.ErrorKind);
        Assert.Equal(expected, result.AgentAction);
    }

    [Fact]
    public async Task Mcp_ListShowsActions_SaveWarnsAboutUnknownAndPartialActions()
    {
        var store = new DecisionProfileStore(_tempDirectory);
        store.SaveProfile("security/gate", Gate());
        var backend = new MockDecisionBackend();
        var host = new McpServerHost(store, new DecisionExecutionService(store, backend, backend), defaultMode: "mock");

        var list = Payload(await CallToolAsync(host, "list_decision_profiles", new { detail = "full" }));
        var entry = list.EnumerateArray().Single();
        Assert.Equal("stop", entry.GetProperty("onErrorAction").GetString());
        Assert.Equal("stop", entry.GetProperty("routes")[0].GetProperty("agentAction").GetString());

        var profile = Gate(onError: "explode", allowAction: null);
        profile.Routes[0].AgentAction = "halt";
        var save = Payload(await CallToolAsync(host, "save_decision_profile", new { profileKey = "security/gate", profile }));
        var warnings = save.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();
        Assert.Contains(warnings, w => w.Contains("Route 'block' has agentAction 'halt'"));
        Assert.Contains(warnings, w => w.Contains("onErrorAction 'explode'"));
        Assert.Contains(warnings, w => w.Contains("these do not: allow"));
        Assert.DoesNotContain(warnings, w => w.Contains("Route 'review' has agentAction"));
    }

    private DecisionExecutionService Service(out DecisionProfileStore store)
    {
        store = new DecisionProfileStore(_tempDirectory);
        var backend = new MockDecisionBackend();
        return new DecisionExecutionService(store, backend, backend);
    }

    private static async Task<JsonElement> CallToolAsync(McpServerHost host, string name, object arguments)
    {
        var raw = await host.HandleMessageAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name, arguments }
        }));
        Assert.NotNull(raw);
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.GetProperty("result").Clone();
    }

    private static JsonElement Payload(JsonElement result)
    {
        using var doc = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
        return doc.RootElement.Clone();
    }

    private sealed class FailingBackend : IDecisionBackend
    {
        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DecisionModelSummary>>([]);

        public Task<DecisionBackendAskResult> AskAsync(string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions,
            string? model = null, int timeoutMs = 5000, string? purpose = null, CancellationToken cancellationToken = default) =>
            throw new DecisionBackendException("unavailable", "backend down");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
