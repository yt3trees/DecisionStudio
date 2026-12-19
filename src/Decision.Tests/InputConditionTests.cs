using System.Text.Json;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

/// <summary>Route conditions that read the JSON input (preprocessed facts) instead of a model answer.</summary>
public sealed class InputConditionTests : IDisposable
{
    private const string Input = """
        {
          "checks": {
            "totalMatches": false,
            "bankMatchesMaster": true,
            "missingFields": ["dueDate", "registrationNo"],
            "issues": [],
            "diffYen": 2,
            "unknown": null
          },
          "lines": [ { "amount": 1200 }, { "amount": 800 } ],
          "vendor": "ACME"
        }
        """;

    private readonly string _tempDirectory = Path.Combine(Path.GetTempPath(), "decision-input-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory)) Directory.Delete(_tempDirectory, recursive: true);
    }

    [Theory]
    [InlineData("checks.totalMatches", "eq", "false", null, true)]
    [InlineData("checks.totalMatches", "eq", "true", null, false)]
    [InlineData("checks.totalMatches", "neq", "true", null, true)]
    [InlineData("checks.bankMatchesMaster", "eq", "TRUE", null, true)]
    [InlineData("checks.missingFields", "gte", null, 1.0, true)]
    [InlineData("checks.issues", "gte", null, 1.0, false)]
    [InlineData("checks.diffYen", "gt", null, 1.0, true)]
    [InlineData("checks.diffYen", "lte", null, 1.0, false)]
    [InlineData("checks.totalMatches", "eq", null, 0.0, true)]
    [InlineData("lines.1.amount", "eq", null, 800.0, true)]
    [InlineData("lines.5.amount", "gte", null, 0.0, false)]
    [InlineData("vendor", "eq", "acme", null, true)]
    [InlineData("checks.unknown", "eq", "null", null, false)]
    [InlineData("checks.unknown", "lt", null, 1.0, false)]
    [InlineData("checks.notThere", "neq", "true", null, false)]
    public void InputLeaf_ComparesJsonValues(string path, string op, string? stringValue, double? value, bool expected)
    {
        var profile = Profile(new DecisionRouteCondition { Input = path, Operator = op, StringValue = stringValue, Value = value });
        var inputs = RouteEvaluator.ExtractInputValues(profile, "json", Input);

        var outcome = RouteEvaluator.Evaluate(profile, [Answer(0.1)], null, inputs);

        Assert.Equal(expected ? "hold" : "approve", outcome.RouteId);
    }

    [Fact]
    public void InputLeaf_NeverMatchesWithoutJsonContext()
    {
        var profile = Profile(new DecisionRouteCondition { Input = "checks.totalMatches", Operator = "eq", StringValue = "false" });

        Assert.Null(RouteEvaluator.ExtractInputValues(profile, "text", Input));
        Assert.Null(RouteEvaluator.ExtractInputValues(profile, "json", "{ not json"));
        Assert.Equal("approve", RouteEvaluator.Evaluate(profile, [Answer(0.1)]).RouteId);
    }

    [Fact]
    public void ExtractInputValues_OnlyReadsReferencedPathsIncludingEscalation()
    {
        var profile = Profile(new DecisionRouteCondition
        {
            Any =
            [
                new DecisionRouteCondition { Input = "checks.totalMatches", Operator = "eq", StringValue = "false" },
                new DecisionRouteCondition { Question = "hasRisk", Operator = "gte", Value = 0.9 }
            ]
        });
        profile.Escalation = new DecisionEscalationDef
        {
            Condition = new DecisionRouteCondition { Input = "checks.diffYen", Operator = "gt", Value = 0 }
        };

        var values = RouteEvaluator.ExtractInputValues(profile, "json", Input)!;

        Assert.Equal(["checks.diffYen", "checks.totalMatches"], values.Keys.Order());
        Assert.Equal(JsonValueKind.False, values["checks.totalMatches"].ValueKind);
        Assert.Equal(["hasRisk"], profile.Routes[0].Condition.ReferencedQuestions());
    }

    [Fact]
    public void InputLeaf_CombinesWithAnswersAndDoesNotLowerDecisionConfidence()
    {
        var profile = Profile(new DecisionRouteCondition
        {
            All =
            [
                new DecisionRouteCondition { Input = "checks.bankMatchesMaster", Operator = "eq", StringValue = "true" },
                new DecisionRouteCondition { Question = "hasRisk", Operator = "gte", Value = 0.5 }
            ]
        });
        var inputs = RouteEvaluator.ExtractInputValues(profile, "json", Input);

        var risky = RouteEvaluator.Evaluate(profile, [Answer(0.8)], null, inputs);
        var safe = RouteEvaluator.Evaluate(profile, [Answer(0.2)], null, inputs);

        Assert.Equal("hold", risky.RouteId);
        Assert.Equal(0.8, risky.DecisionConfidence!.Value, 6);
        Assert.Equal("approve", safe.RouteId);
    }

    [Fact]
    public async Task Execute_RoutesOnInputEvenWhenTheModelSaysSafe()
    {
        var store = new DecisionProfileStore(_tempDirectory);
        var backend = new MockDecisionBackend();
        var service = new DecisionExecutionService(store, backend, backend);
        var profile = Profile(new DecisionRouteCondition { Input = "checks.missingFields", Operator = "gte", Value = 1 });

        var result = await service.ExecuteLoadedProfileAsync("p", profile, new DecisionExecutionRequest
        {
            Mode = "mock",
            ContextKind = "json",
            ContextText = Input,
            MockAnswers = [Answer(0.01)]
        });

        Assert.Equal("hold", result.Route);
        Assert.NotNull(result.InputValues);
        Assert.Equal(2, result.InputValues!["checks.missingFields"].GetArrayLength());
    }

    [Fact]
    public async Task Execute_EscalationConditionCanReadInput()
    {
        var store = new DecisionProfileStore(_tempDirectory);
        var backend = new MockDecisionBackend();
        var service = new DecisionExecutionService(store, backend, backend);
        var profile = Profile(new DecisionRouteCondition { Question = "hasRisk", Operator = "gte", Value = 0.75 });
        profile.Escalation = new DecisionEscalationDef
        {
            Model = "strong",
            Condition = new DecisionRouteCondition { Input = "checks.diffYen", Operator = "gt", Value = 0 }
        };

        var result = await service.ExecuteLoadedProfileAsync("p", profile, new DecisionExecutionRequest
        {
            Mode = "mock",
            ContextKind = "json",
            ContextText = Input,
            MockAnswers = [Answer(0.2)],
            MockEscalationAnswers = [Answer(0.9)]
        });

        Assert.True(result.Escalation!.Escalated);
        Assert.Equal("hold", result.Route);
    }

    [Fact]
    public void Serialization_OmitsInputAndFieldWhenUnset()
    {
        var json = JsonSerializer.Serialize(new DecisionRouteCondition { Question = "q", Operator = "gte", Value = 0.5 });
        Assert.DoesNotContain("\"input\"", json);
        Assert.DoesNotContain("\"field\"", json);

        var round = JsonSerializer.Deserialize<DecisionRouteCondition>("""{"input":"checks.a","operator":"eq","stringValue":"false"}""")!;
        Assert.Equal("checks.a", round.Input);
        Assert.True(round.IsLeaf);
        Assert.Empty(round.ReferencedQuestions());
    }

    private static DecisionAnswerDto Answer(double p) => new() { Kind = "boolean", Name = "hasRisk", Probability = p };

    private static DecisionProfile Profile(DecisionRouteCondition holdCondition) => new()
    {
        Id = "invoice",
        PrimaryQuestion = "hasRisk",
        Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "hasRisk", Instructions = "?" }],
        Routes =
        [
            new DecisionRouteDef { Id = "hold", Condition = holdCondition },
            new DecisionRouteDef { Id = "approve", Condition = new DecisionRouteCondition { IsDefault = true } }
        ]
    };
}
