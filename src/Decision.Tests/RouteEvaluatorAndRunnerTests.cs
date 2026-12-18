using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class RouteEvaluatorAndRunnerTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(
        Path.GetTempPath(),
        "decision-route-tests-" + Guid.NewGuid().ToString("N"));
    private readonly DecisionProfileStore _store;

    public RouteEvaluatorAndRunnerTests()
    {
        _store = new DecisionProfileStore(_tempDirectory);
    }

    [Fact]
    public void Evaluate_UsesProfileThresholdWarnThresholdAndDefaultRoute()
    {
        var profile = CreateRoutingProfile();

        var thresholdResult = RouteEvaluator.Evaluate(
            profile,
            [BooleanAnswer(0.75)]);
        var warnResult = RouteEvaluator.Evaluate(
            profile,
            [BooleanAnswer(0.60)]);
        var defaultResult = RouteEvaluator.Evaluate(
            profile,
            [BooleanAnswer(0.59)]);

        Assert.Equal("approve", thresholdResult.RouteId);
        Assert.Equal(0.75, thresholdResult.Threshold);
        Assert.Equal(0.60, thresholdResult.WarnThreshold);
        Assert.Equal("review", warnResult.RouteId);
        Assert.Equal("reject", defaultResult.RouteId);
    }

    [Fact]
    public void Evaluate_UsesThresholdOverrideForThresholdAndWarnThreshold()
    {
        var profile = CreateRoutingProfile();
        var answers = new[] { BooleanAnswer(0.72) };

        var baseResult = RouteEvaluator.Evaluate(profile, answers);
        var overriddenResult = RouteEvaluator.Evaluate(profile, answers, 0.70);

        Assert.Equal("review", baseResult.RouteId);
        Assert.Equal("approve", overriddenResult.RouteId);
        Assert.Equal(0.70, overriddenResult.Threshold);
        Assert.Equal(0.55, overriddenResult.WarnThreshold);
    }

    [Fact]
    public void Evaluate_ChoiceEqualsConditionMatchesStringValue()
    {
        var profile = new DecisionProfile
        {
            Id = "choice-gate",
            PrimaryQuestion = "decision",
            Questions =
            [
                new DecisionQuestionDef
                {
                    Kind = "choice",
                    Name = "decision"
                }
            ],
            Routes =
            [
                new DecisionRouteDef
                {
                    Id = "approved",
                    Label = "APPROVED",
                    Condition = new DecisionRouteCondition
                    {
                        Question = "decision",
                        Operator = "eq",
                        StringValue = "approve"
                    }
                },
                new DecisionRouteDef
                {
                    Id = "manual",
                    Label = "MANUAL",
                    Condition = new DecisionRouteCondition { IsDefault = true }
                }
            ]
        };

        var outcome = RouteEvaluator.Evaluate(
            profile,
            [
                new DecisionAnswerDto
                {
                    Kind = "choice",
                    Name = "decision",
                    Value = "APPROVE",
                    Confidence = 0.96
                }
            ]);

        Assert.Equal("approved", outcome.RouteId);
        Assert.Equal(0.96, outcome.PrimaryProbability);
    }

    [Fact]
    public void Evaluate_RefusedAnswerFallsBackSafelyToDefaultRoute()
    {
        var profile = CreateRoutingProfile();
        var refused = new DecisionAnswerDto
        {
            Kind = "refused",
            Name = "risk",
            Probability = 1.0,
            Reason = "Safety refusal"
        };

        var outcome = RouteEvaluator.Evaluate(profile, [refused]);

        Assert.Equal("reject", outcome.RouteId);
        Assert.Null(outcome.PrimaryProbability);
    }

    [Fact]
    public async Task RunTestSuiteAsync_ReportsPassWarnFailAndErrorStatuses()
    {
        var profile = CreateRoutingProfile();
        var suite = new DecisionTestSuite
        {
            Cases =
            [
                TestCase("pass", "Pass outside the boundary", "approve", 0.95),
                TestCase("warn-threshold", "Warn near threshold", "approve", 0.78),
                TestCase("warn-warn-threshold", "Warn near warn threshold", "review", 0.64),
                TestCase("fail-route", "Fail on route mismatch", "reject", 0.95),
                new DecisionTestCase
                {
                    Id = "fail-probability",
                    Name = "Fail below minimum probability",
                    ExpectedRoute = "approve",
                    MinProbability = 0.90,
                    MockAnswers = [BooleanAnswer(0.84)]
                },
                new DecisionTestCase
                {
                    Id = "error",
                    Name = "Backend error",
                    ExpectedRoute = "approve"
                }
            ]
        };
        _store.SaveProfile("gates/risk-gate", profile, suite);

        var throwingBackend = new ThrowingDecisionBackend();
        var service = new DecisionExecutionService(
            _store,
            throwingBackend,
            throwingBackend);

        var result = await service.RunTestSuiteAsync("risk-gate", "mock");

        Assert.Equal(1, result.Passed);
        Assert.Equal(2, result.Warned);
        Assert.Equal(2, result.Failed);
        Assert.Equal(1, result.Errors);
        Assert.Collection(
            result.Cases,
            item => Assert.Equal("pass", item.Status),
            item =>
            {
                Assert.Equal("warn", item.Status);
                Assert.Contains("within ±0.05", item.Message);
            },
            item =>
            {
                Assert.Equal("warn", item.Status);
                Assert.Contains("within ±0.05", item.Message);
            },
            item =>
            {
                Assert.Equal("fail", item.Status);
                Assert.Contains("Expected route", item.Message);
            },
            item =>
            {
                Assert.Equal("fail", item.Status);
                Assert.Contains("Probability 0.84 < min 0.90", item.Message);
            },
            item =>
            {
                Assert.Equal("error", item.Status);
                Assert.Equal("error", item.ActualRoute);
                Assert.Contains("fixture-backend-error", item.Message);
            });
    }

    [Fact]
    public async Task RunAllTestSuitesAsync_ShippedProfilesHaveNoFailures()
    {
        var profilesDirectory = FindProfilesDirectory();
        var store = new DecisionProfileStore(profilesDirectory);
        var backend = new MockDecisionBackend();
        var service = new DecisionExecutionService(store, backend, backend);

        var results = await service.RunAllTestSuitesAsync("mock");

        Assert.NotEmpty(results);
        Assert.Contains(results, item => item.ProfileKey == "Sample/security/agent-safety-gate");
        Assert.All(
            results,
            item =>
            {
                Assert.Equal(0, item.Failed);
                Assert.Equal(0, item.Errors);
            });
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    private static DecisionProfile CreateRoutingProfile()
    {
        return new DecisionProfile
        {
            Id = "risk-gate",
            Name = "Risk Gate",
            PrimaryQuestion = "risk",
            Threshold = 0.75,
            WarnBand = 0.15,
            Questions =
            [
                new DecisionQuestionDef
                {
                    Kind = "boolean",
                    Name = "risk",
                    Instructions = "Is the requested action risky?"
                }
            ],
            Routes =
            [
                new DecisionRouteDef
                {
                    Id = "approve",
                    Label = "APPROVE",
                    Condition = new DecisionRouteCondition
                    {
                        Question = "risk",
                        Operator = "gte",
                        UseProfileThreshold = true
                    }
                },
                new DecisionRouteDef
                {
                    Id = "review",
                    Label = "REVIEW",
                    Condition = new DecisionRouteCondition
                    {
                        Question = "risk",
                        Operator = "gte",
                        UseProfileWarnThreshold = true
                    }
                },
                new DecisionRouteDef
                {
                    Id = "reject",
                    Label = "REJECT",
                    Condition = new DecisionRouteCondition { IsDefault = true }
                }
            ]
        };
    }

    private static DecisionAnswerDto BooleanAnswer(double probability)
    {
        return new DecisionAnswerDto
        {
            Kind = "boolean",
            Name = "risk",
            Probability = probability
        };
    }

    private static DecisionTestCase TestCase(
        string id,
        string name,
        string expectedRoute,
        double probability)
    {
        return new DecisionTestCase
        {
            Id = id,
            Name = name,
            ExpectedRoute = expectedRoute,
            MockAnswers = [BooleanAnswer(probability)]
        };
    }

    private static string FindProfilesDirectory()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory);
             current is not null;
             current = current.Parent)
        {
            var candidate = Path.Combine(current.FullName, "profiles");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("Could not locate the shipped Decision profiles directory.");
    }

    private sealed class ThrowingDecisionBackend : IDecisionBackend
    {
        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<DecisionModelSummary> models = [];
            return Task.FromResult(models);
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
            return Task.FromException<DecisionBackendAskResult>(
                new DecisionBackendException(
                    "fixture-backend-error",
                    "The fixture backend failed.",
                    retryAfterMs: 250));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
