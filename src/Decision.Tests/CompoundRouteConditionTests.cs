using System.Text.Json;
using Decision.Core.Engine;
using Decision.Core.Models;
using Xunit;

namespace Decision.Tests;

public sealed class CompoundRouteConditionTests
{
    // Routes: escalate = escalation >= threshold AND urgency = High
    //         review   = urgency = High OR category = billing
    //         auto     = default
    private const string ProfileJson = """
    {
      "id": "compound",
      "name": "Compound",
      "threshold": 0.75,
      "warnBand": 0.15,
      "questions": [
        { "kind": "boolean", "name": "escalation", "instructions": "?" },
        { "kind": "score", "name": "urgency", "instructions": "?", "levels": [ { "label": "Low" }, { "label": "Medium" }, { "label": "High" } ] },
        { "kind": "choice", "name": "category", "instructions": "?", "options": [ { "value": "billing" }, { "value": "bug" } ] }
      ],
      "routes": [
        { "id": "escalate", "label": "ESCALATE", "condition": { "all": [
            { "question": "escalation", "operator": "gte", "useProfileThreshold": true },
            { "question": "urgency", "operator": "eq", "stringValue": "High" } ] } },
        { "id": "review", "label": "REVIEW", "condition": { "any": [
            { "question": "urgency", "operator": "eq", "stringValue": "High" },
            { "question": "category", "operator": "eq", "stringValue": "billing" } ] } },
        { "id": "auto", "label": "AUTO", "condition": { "isDefault": true } }
      ]
    }
    """;

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private static DecisionProfile Profile() => JsonSerializer.Deserialize<DecisionProfile>(ProfileJson, Options)!;

    private static List<DecisionAnswerDto> Answers(double escalation, string urgency, string category) =>
    [
        new() { Kind = "boolean", Name = "escalation", Probability = escalation },
        new() { Kind = "score", Name = "urgency", Level = urgency, Score = urgency == "High" ? 3 : 1 },
        new() { Kind = "choice", Name = "category", Value = category, Confidence = 0.9 }
    ];

    [Theory]
    [InlineData(0.9, "High", "bug", "escalate")]   // AND: both hold
    [InlineData(0.9, "Low", "bug", "auto")]        // AND fails (urgency), OR fails too
    [InlineData(0.5, "High", "bug", "review")]     // AND fails (escalation), OR holds via urgency
    [InlineData(0.9, "Low", "billing", "review")]  // OR holds via category
    [InlineData(0.1, "Low", "bug", "auto")]
    public void Evaluate_AllAndAnyGroups(double escalation, string urgency, string category, string expected)
    {
        var outcome = RouteEvaluator.Evaluate(Profile(), Answers(escalation, urgency, category));
        Assert.Equal(expected, outcome.RouteId);
    }

    [Fact]
    public void Evaluate_NestedGroupsAndThresholdOverride()
    {
        var profile = Profile();
        // escalation >= threshold AND (urgency = High OR category = billing)
        profile.Routes[0].Condition = new DecisionRouteCondition
        {
            All =
            [
                new() { Question = "escalation", Operator = "gte", UseProfileThreshold = true },
                new() { Any = [ new() { Question = "urgency", Operator = "eq", StringValue = "High" },
                                new() { Question = "category", Operator = "eq", StringValue = "billing" } ] }
            ]
        };

        Assert.Equal("escalate", RouteEvaluator.Evaluate(profile, Answers(0.8, "Low", "billing")).RouteId);
        Assert.Equal("auto", RouteEvaluator.Evaluate(profile, Answers(0.8, "Low", "bug")).RouteId);
        // The sub-condition follows the threshold override too (then the OR route catches billing).
        Assert.Equal("review", RouteEvaluator.Evaluate(profile, Answers(0.8, "Low", "billing"), thresholdOverride: 0.85).RouteId);
    }

    [Fact]
    public void Evaluate_RefusedOrMissingAnswerFailsItsTerm()
    {
        var answers = Answers(0.9, "High", "bug");
        answers[1] = new DecisionAnswerDto { Kind = "refused", Name = "urgency" };
        Assert.Equal("auto", RouteEvaluator.Evaluate(Profile(), answers).RouteId);

        // OR still matches through the remaining term.
        var withBilling = Answers(0.9, "High", "billing");
        withBilling.RemoveAt(1);
        Assert.Equal("review", RouteEvaluator.Evaluate(Profile(), withBilling).RouteId);
    }

    [Fact]
    public void Evaluate_EmptyGroupsBehaveLikeTheOldSingleCondition()
    {
        var profile = Profile();
        profile.Routes[0].Condition = new DecisionRouteCondition
        {
            Question = "escalation", Operator = "gte", UseProfileThreshold = true, All = [], Any = []
        };
        Assert.False(profile.Routes[0].Condition.IsCompound);
        Assert.Equal("escalate", RouteEvaluator.Evaluate(profile, Answers(0.8, "Low", "bug")).RouteId);
    }

    [Fact]
    public void Serialize_OmitsGroupsOnPlainConditionsAndKeepsThemOnCompound()
    {
        var options = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
        var profile = Profile();

        var plain = JsonSerializer.Serialize(new DecisionRouteCondition { Question = "escalation", Operator = "gte", Value = 0.5 }, options);
        Assert.DoesNotContain("\"all\"", plain);
        Assert.DoesNotContain("\"any\"", plain);
        Assert.DoesNotContain("IsCompound", plain, StringComparison.OrdinalIgnoreCase);

        var roundTrip = JsonSerializer.Deserialize<DecisionProfile>(JsonSerializer.Serialize(profile, options), Options)!;
        Assert.Equal(2, roundTrip.Routes[0].Condition.All!.Count);
        Assert.Equal(2, roundTrip.Routes[1].Condition.Any!.Count);
        Assert.Equal(["escalation", "urgency"], roundTrip.Routes[0].Condition.ReferencedQuestions());
    }
}
