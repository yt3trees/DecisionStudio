using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class ConfidenceRoutingTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(
        Path.GetTempPath(),
        "decision-confidence-tests-" + Guid.NewGuid().ToString("N"));
    private readonly DecisionProfileStore _store;

    public ConfidenceRoutingTests()
    {
        _store = new DecisionProfileStore(_tempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData(0.9, 0.9, 0.8)]
    [InlineData(0.2, 0.8, 0.6)]
    [InlineData(0.5, 0.5, 0.0)]
    public void AnswerMetrics_BooleanConfidenceAndMargin(double p, double confidence, double margin)
    {
        var answer = new DecisionAnswerDto { Kind = "boolean", Name = "q", Probability = p };

        Assert.Equal(confidence, AnswerMetrics.Confidence(answer)!.Value, 6);
        Assert.Equal(margin, AnswerMetrics.Margin(answer)!.Value, 6);
        Assert.Equal(p, AnswerMetrics.Get(answer, null)!.Value, 6);
        Assert.Equal(0.0, AnswerMetrics.Get(answer, "tied"));
    }

    [Fact]
    public void AnswerMetrics_ChoiceMarginUsesTopTwoProbabilities()
    {
        var answer = Choice("billing", 0.56, new() { ["billing"] = 0.56, ["tech"] = 0.41, ["other"] = 0.03 });

        Assert.Equal(0.56, AnswerMetrics.Confidence(answer));
        Assert.Equal(0.15, AnswerMetrics.Margin(answer)!.Value, 6);
        Assert.Equal(0.0, AnswerMetrics.Tied(answer));
    }

    [Fact]
    public void AnswerMetrics_UnknownFieldReturnsNullAndDoesNotMatchRoute()
    {
        var noAnswer = new DecisionAnswerDto { Kind = "boolean", Name = "q", Probability = 0.05 };
        Assert.Null(AnswerMetrics.Get(noAnswer, "confidnce"));
        Assert.Equal(0.05, AnswerMetrics.Get(noAnswer, "value"));
        Assert.Equal(0.05, AnswerMetrics.Get(noAnswer, "  "));

        var profile = BooleanProfile();
        profile.Routes.Insert(0, new DecisionRouteDef
        {
            Id = "typo-review",
            Condition = new DecisionRouteCondition { Question = "q", Field = "confidnce", Operator = "lt", Value = 0.7 }
        });

        Assert.False(RouteEvaluator.Matches(profile, profile.Routes[0].Condition, [noAnswer]));
    }

    [Fact]
    public void Evaluate_StringValueWithoutOperatorDefaultsToEq()
    {
        var profile = ChoiceProfile();
        profile.Routes.Clear();
        profile.Routes.Add(new DecisionRouteDef
        {
            Id = "billing",
            Condition = new DecisionRouteCondition { Question = "category", StringValue = "billing" }
        });
        profile.Routes.Add(new DecisionRouteDef
        {
            Id = "other",
            Condition = new DecisionRouteCondition { IsDefault = true }
        });

        var billing = Choice("billing", 0.9, new() { ["billing"] = 0.9, ["tech"] = 0.1 });
        var tech = Choice("tech", 0.9, new() { ["tech"] = 0.9, ["billing"] = 0.1 });
        Assert.Equal("billing", RouteEvaluator.Evaluate(profile, [billing]).RouteId);
        Assert.Equal("other", RouteEvaluator.Evaluate(profile, [tech]).RouteId);
    }

    [Fact]
    public void Evaluate_FieldConditionsRouteLowConfidenceAndTiesToReview()
    {
        var profile = ChoiceProfile();

        var sure = RouteEvaluator.Evaluate(profile, [Choice("billing", 0.95, new() { ["billing"] = 0.95, ["tech"] = 0.05 })]);
        var split = RouteEvaluator.Evaluate(profile, [Choice("billing", 0.56, new() { ["billing"] = 0.56, ["tech"] = 0.44 })]);
        var tied = RouteEvaluator.Evaluate(profile, [new DecisionAnswerDto
        {
            Kind = "choice", Name = "category", Value = "tech", Confidence = 0.9, Tied = true
        }]);

        Assert.Equal("billing-team", sure.RouteId);
        Assert.Equal(0.95, sure.DecisionConfidence);
        Assert.Equal("review", split.RouteId);
        Assert.Equal("review", tied.RouteId);
    }

    [Fact]
    public void Evaluate_DecisionConfidenceIsLowestAmongReferencedAnswersAndRefusedCountsAsZero()
    {
        var profile = ChoiceProfile();
        profile.Questions.Add(new DecisionQuestionDef { Kind = "boolean", Name = "urgent", Instructions = "?" });
        profile.Routes.Insert(0, new DecisionRouteDef
        {
            Id = "urgent",
            Condition = new DecisionRouteCondition { Question = "urgent", Operator = "gte", Value = 0.9 }
        });

        var result = RouteEvaluator.Evaluate(profile,
        [
            Choice("billing", 0.95, new() { ["billing"] = 0.95, ["tech"] = 0.05 }),
            new DecisionAnswerDto { Kind = "boolean", Name = "urgent", Probability = 0.3 }
        ]);
        var refused = RouteEvaluator.Evaluate(profile,
        [
            Choice("billing", 0.95, new() { ["billing"] = 0.95, ["tech"] = 0.05 }),
            new DecisionAnswerDto { Kind = "refused", Name = "urgent" }
        ]);

        Assert.Equal(0.7, result.DecisionConfidence!.Value, 6);
        Assert.Equal(0.0, refused.DecisionConfidence);
    }

    [Fact]
    public async Task Execute_EscalatesLowConfidenceAndRoutesOnSecondAnswers()
    {
        var profile = BooleanProfile();
        profile.Escalation = new DecisionEscalationDef
        {
            Model = "strong-model",
            Condition = new DecisionRouteCondition { Question = "risk", Field = "confidence", Operator = "lt", Value = 0.8 }
        };
        var backend = new ScriptedBackend(model => model == "strong-model" ? 0.95 : 0.55);
        var service = new DecisionExecutionService(_store, backend, backend);

        var result = await service.ExecuteLoadedProfileAsync("p", profile, new DecisionExecutionRequest { Mode = "live", ContextText = "x" });

        Assert.Equal("block", result.Route);
        Assert.Equal("strong-model", result.Model);
        Assert.NotNull(result.Escalation);
        Assert.True(result.Escalation!.Escalated);
        Assert.Equal("allow", result.Escalation.InitialRoute);
        Assert.Equal(0.55, result.Escalation.InitialAnswers.Single().Probability);
        Assert.Equal(["fast-model", "strong-model"], backend.Calls);
    }

    [Fact]
    public async Task Execute_DoesNotEscalateConfidentAnswers()
    {
        var profile = BooleanProfile();
        profile.Escalation = new DecisionEscalationDef
        {
            Model = "strong-model",
            Condition = new DecisionRouteCondition { Question = "risk", Field = "confidence", Operator = "lt", Value = 0.8 }
        };
        var backend = new ScriptedBackend(_ => 0.05);
        var service = new DecisionExecutionService(_store, backend, backend);

        var result = await service.ExecuteLoadedProfileAsync("p", profile, new DecisionExecutionRequest { Mode = "live", ContextText = "x" });

        Assert.Equal("allow", result.Route);
        Assert.Null(result.Escalation);
        Assert.Single(backend.Calls);
    }

    [Fact]
    public async Task Execute_KeepsFirstAnswersWhenEscalationFails()
    {
        var profile = BooleanProfile();
        profile.Escalation = new DecisionEscalationDef
        {
            Model = "strong-model",
            Condition = new DecisionRouteCondition { Question = "risk", Field = "margin", Operator = "lt", Value = 0.5 }
        };
        var backend = new ScriptedBackend(model => model == "strong-model" ? throw new DecisionBackendException("timeout", "slow") : 0.55);
        var service = new DecisionExecutionService(_store, backend, backend);

        var result = await service.ExecuteLoadedProfileAsync("p", profile, new DecisionExecutionRequest { Mode = "live", ContextText = "x" });

        Assert.Equal("allow", result.Route);
        Assert.Null(result.ErrorKind);
        Assert.False(result.Escalation!.Escalated);
        Assert.Contains("timeout", result.Escalation.ErrorMessage);
    }

    [Fact]
    public async Task TestSuite_UsesMockEscalationAnswersAndBuildsCalibration()
    {
        var profile = BooleanProfile();
        profile.Escalation = new DecisionEscalationDef
        {
            Condition = new DecisionRouteCondition { Question = "risk", Field = "confidence", Operator = "lt", Value = 0.8 }
        };
        var suite = new DecisionTestSuite
        {
            ProfileId = profile.Id,
            Cases =
            [
                Case("a", "block", 0.97),
                Case("b", "allow", 0.03),
                Case("c", "block", 0.9),
                Case("d", "allow", 0.4, escalatedTo: 0.1),
                Case("e", "block", 0.6, escalatedTo: 0.95)
            ]
        };
        var backend = new MockDecisionBackend();
        var service = new DecisionExecutionService(_store, backend, backend);

        var result = await service.RunTestSuiteForDraftAsync("p", profile, suite, "mock");

        Assert.Equal(0, result.Failed);
        var e = result.Cases.Single(c => c.CaseId == "e");
        Assert.True(e.Execution.Escalation!.Escalated);
        Assert.Equal("allow", e.Execution.Escalation.InitialRoute);

        var cal = result.Calibration!;
        Assert.Equal(5, cal.SampleSize);
        Assert.Equal(1.0, cal.OverallAccuracy);
        Assert.NotNull(cal.Note);
        // Ranked by first answers: 0.97, 0.97, 0.9, 0.6, 0.6 -> cutoffs collapse equal confidences.
        Assert.Equal([0.97, 0.9, 0.6], cal.Points.Select(p => p.Cutoff));
        Assert.Equal([2, 3, 5], cal.Points.Select(p => p.Count));
    }

    [Fact]
    public async Task TestSuite_MockCaseWithoutEscalationFixtureKeepsItsAnswers()
    {
        var profile = BooleanProfile();
        profile.Escalation = new DecisionEscalationDef
        {
            Model = "strong-model",
            Condition = new DecisionRouteCondition { Question = "risk", Field = "confidence", Operator = "lt", Value = 0.99 }
        };
        // "delete prod" would score high with the mock heuristics; the fixture says 0.1, so the route must stay allow.
        var suite = new DecisionTestSuite { ProfileId = profile.Id, Cases = [Case("x", "allow", 0.1)] };
        suite.Cases[0].ContextText = "delete prod database";
        var backend = new MockDecisionBackend();
        var service = new DecisionExecutionService(_store, backend, backend);

        var result = await service.RunTestSuiteForDraftAsync("p", profile, suite, "mock");

        var c = Assert.Single(result.Cases);
        Assert.Equal("pass", c.Status);
        Assert.True(c.Execution.Escalation!.Escalated);
        Assert.Equal(0.1, c.Execution.Answers.Single().Probability);
    }

    [Fact]
    public void BuildCalibration_RecommendsCutoffThatKeepsTargetAccuracy()
    {
        var profile = BooleanProfile();
        // confidence: 0.99 ok, 0.95 ok, 0.9 ok, 0.8 wrong, 0.7 ok
        var cases = new[]
        {
            CaseResult(0.99, "block", "block"),
            CaseResult(0.05, "allow", "allow"),
            CaseResult(0.9, "block", "block"),
            CaseResult(0.8, "allow", "block"),
            CaseResult(0.3, "allow", "allow")
        };

        var cal = DecisionExecutionService.BuildCalibration(profile, cases)!;

        var perfect = cal.Recommendations.Single(r => r.TargetAccuracy == 1.0);
        Assert.Equal(0.9, perfect.Cutoff);
        Assert.Equal(0.6, perfect.Coverage);
        var ninety = cal.Recommendations.Single(r => r.TargetAccuracy == 0.9);
        Assert.Equal(0.9, ninety.Cutoff);
        Assert.Equal(0.8, cal.OverallAccuracy);
        Assert.Equal(0.75, cal.AccuracyAtCoverage80);
    }

    private static DecisionTestCaseResult CaseResult(double p, string expected, string actual)
    {
        return new DecisionTestCaseResult
        {
            CaseId = Guid.NewGuid().ToString("N"),
            ExpectedRoute = expected,
            ActualRoute = actual,
            Status = expected == actual ? "pass" : "fail",
            Execution = new DecisionExecutionResult
            {
                Route = actual,
                DecisionConfidence = Math.Max(p, 1 - p),
                Answers = [new DecisionAnswerDto { Kind = "boolean", Name = "risk", Probability = p }]
            }
        };
    }

    private static DecisionTestCase Case(string id, string expected, double p, double? escalatedTo = null)
    {
        return new DecisionTestCase
        {
            Id = id,
            Name = id,
            ContextText = id,
            ExpectedRoute = expected,
            MockAnswers = [new DecisionAnswerDto { Kind = "boolean", Name = "risk", Probability = p }],
            MockEscalationAnswers = escalatedTo is null
                ? null
                : [new DecisionAnswerDto { Kind = "boolean", Name = "risk", Probability = escalatedTo }]
        };
    }

    private static DecisionAnswerDto Choice(string value, double confidence, Dictionary<string, double> probs)
    {
        return new DecisionAnswerDto { Kind = "choice", Name = "category", Value = value, Confidence = confidence, Probabilities = probs };
    }

    private static DecisionProfile ChoiceProfile()
    {
        return new DecisionProfile
        {
            Id = "inquiry",
            PrimaryQuestion = "category",
            Questions =
            [
                new DecisionQuestionDef
                {
                    Kind = "choice", Name = "category", Instructions = "?",
                    Options = [new DecisionOptionDef { Value = "billing" }, new DecisionOptionDef { Value = "tech" }]
                }
            ],
            Routes =
            [
                new DecisionRouteDef
                {
                    Id = "review",
                    Condition = new DecisionRouteCondition
                    {
                        Any =
                        [
                            new DecisionRouteCondition { Question = "category", Field = "margin", Operator = "lt", Value = 0.3 },
                            new DecisionRouteCondition { Question = "category", Field = "tied", Operator = "eq", Value = 1 }
                        ]
                    }
                },
                new DecisionRouteDef
                {
                    Id = "billing-team",
                    Condition = new DecisionRouteCondition { Question = "category", Operator = "eq", StringValue = "billing" }
                },
                new DecisionRouteDef { Id = "tech-team", Condition = new DecisionRouteCondition { IsDefault = true } }
            ]
        };
    }

    private static DecisionProfile BooleanProfile()
    {
        return new DecisionProfile
        {
            Id = "gate",
            Model = "fast-model",
            PrimaryQuestion = "risk",
            Threshold = 0.75,
            WarnBand = 0.0,
            Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "risk", Instructions = "?" }],
            Routes =
            [
                new DecisionRouteDef
                {
                    Id = "block",
                    Condition = new DecisionRouteCondition { Question = "risk", Operator = "gte", UseProfileThreshold = true }
                },
                new DecisionRouteDef { Id = "allow", Condition = new DecisionRouteCondition { IsDefault = true } }
            ]
        };
    }

    private sealed class ScriptedBackend(Func<string?, double> probabilityFor) : IDecisionBackend
    {
        public List<string?> Calls { get; } = [];

        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DecisionModelSummary>>([]);

        public Task<DecisionBackendAskResult> AskAsync(
            string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions,
            string? model = null, int timeoutMs = 5000, string? purpose = null, CancellationToken cancellationToken = default)
        {
            Calls.Add(model);
            var p = probabilityFor(model);
            return Task.FromResult(new DecisionBackendAskResult(
                [new DecisionAnswerDto { Kind = "boolean", Name = "risk", Probability = p }], model, 5));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
