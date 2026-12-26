using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Microsoft.Copilot.Rpc;
using Xunit;

namespace Decision.Tests;

/// <summary>GitHub Copilot answers must come out on the same scale as Jev, OpenAI, Foundry and Mock.</summary>
public sealed class CopilotDecisionBackendTests
{
    [Theory]
    [InlineData(new[] { 1.0, 0.0, 0.0 }, 0.0, 1.0, 1.0)]
    [InlineData(new[] { 0.07, 0.3, 0.63 }, 1.56, 2.56, 0.63)]
    [InlineData(new[] { 0.0, 0.0, 1.0 }, 2.0, 3.0, 1.0)]
    public void MapAnswer_ScoreIsOneBasedAndConfidenceIsTheTopProbability(double[] probs, double sdkScore, double score, double confidence)
    {
        var answer = CopilotDecisionBackend.MapAnswer(Score(probs, sdkScore));

        Assert.Equal("score", answer.Kind);
        Assert.Equal(score, answer.Score!.Value, 6);
        Assert.Equal(confidence, answer.Confidence!.Value, 6);
        Assert.Equal(probs[2], answer.Probabilities!["Critical"]);
    }

    [Fact]
    public void MapAnswer_ChoiceConfidenceIsTheTopProbability()
    {
        var answer = CopilotDecisionBackend.MapAnswer(Choice(0.7, 0.2, 0.1));

        Assert.Equal("billing", answer.Value);
        Assert.Equal(0.7, answer.Confidence);
        Assert.Equal(0.7, AnswerMetrics.Get(answer, "confidence"));
        Assert.Equal(0.5, AnswerMetrics.Get(answer, "margin")!.Value, 6);
    }

    [Fact]
    public void MapAnswer_WithoutProbabilities_ConfidenceIsUnknown()
    {
        var choice = CopilotDecisionBackend.MapAnswer(new DecisionAnswerChoice
        {
            Name = "category", Value = "billing", Confidence = 0.55, Tied = false, Probabilities = []
        });
        var score = CopilotDecisionBackend.MapAnswer(new DecisionAnswerScore
        {
            Name = "urgency", Level = "Urgent", Score = 1, Confidence = 0.55, Tied = false, Probabilities = []
        });

        Assert.Null(choice.Confidence);
        Assert.Null(score.Confidence);
        Assert.Equal(2, score.Score);
    }

    [Theory]
    [InlineData(new[] { 0.9, 0.1, 0.0 }, 0.1, "normal")]
    [InlineData(new[] { 0.0, 1.0, 0.0 }, 1.0, "same-day")]
    [InlineData(new[] { 0.0, 0.3, 0.7 }, 1.7, "same-day")]
    public void NumericScoreRoute_TreatsTwoAsTheSecondLevel(double[] probs, double sdkScore, string route)
    {
        var profile = new DecisionProfile
        {
            Questions = [new DecisionQuestionDef { Kind = "score", Name = "urgency" }],
            Routes =
            [
                new DecisionRouteDef { Id = "same-day", Condition = new DecisionRouteCondition { Question = "urgency", Operator = "gte", Value = 2 } },
                new DecisionRouteDef { Id = "normal", Condition = new DecisionRouteCondition { IsDefault = true } }
            ]
        };

        Assert.Equal(route, RouteEvaluator.Evaluate(profile, [CopilotDecisionBackend.MapAnswer(Score(probs, sdkScore))]).RouteId);
    }

    [Theory]
    [InlineData(0.82, false)] // the SDK's own confidence is 0.73 here and would have escalated
    [InlineData(0.78, true)]
    public void EscalationCutoff_ReadsTheTopProbability(double top, bool escalates)
    {
        var condition = new DecisionRouteCondition { Question = "category", Field = "confidence", Operator = "lt", Value = 0.8 };
        var answer = CopilotDecisionBackend.MapAnswer(Choice(top, 1 - top, 0));

        Assert.Equal(escalates, RouteEvaluator.Matches(new DecisionProfile(), condition, [answer]));
    }

    private static double Peaked(double[] probs) => (probs.Max() - 1.0 / probs.Length) / (1 - 1.0 / probs.Length);

    private static DecisionAnswerScore Score(double[] probs, double score)
    {
        string[] labels = ["Normal", "Urgent", "Critical"];
        return new DecisionAnswerScore
        {
            Name = "urgency",
            Level = labels[Array.IndexOf(probs, probs.Max())],
            Score = score,
            Confidence = Peaked(probs),
            Tied = false,
            Probabilities = labels.Select((l, i) => new DecisionLevelProbability { Label = l, Probability = probs[i] }).ToList()
        };
    }

    private static DecisionAnswerChoice Choice(params double[] probs)
    {
        string[] values = ["billing", "technical", "general"];
        return new DecisionAnswerChoice
        {
            Name = "category",
            Value = values[Array.IndexOf(probs, probs.Max())],
            Confidence = Peaked(probs),
            Tied = false,
            Probabilities = values.Select((v, i) => new DecisionOptionProbability { Value = v, Probability = probs[i] }).ToList()
        };
    }
}
