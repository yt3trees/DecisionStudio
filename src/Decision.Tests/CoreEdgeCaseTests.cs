using System.Text.Json;
using System.Text.Json.Nodes;
using Decision.Core.Engine;
using Decision.Core.Models;
using Xunit;

namespace Decision.Tests;

/// <summary>Edge cases of the pure helpers: CSV parsing, template rendering, route evaluation, schema checks, JSON answers.</summary>
public sealed class CoreEdgeCaseTests
{
    // ---------- SimpleCsvParser ----------

    [Fact]
    public void Csv_QuotedFieldsKeepCommasNewlinesAndEscapedQuotes()
    {
        var rows = SimpleCsvParser.ParseRows("a,b\r\n\"x,1\",\"line1\nline2 \"\"q\"\"\"\r\n");
        Assert.Equal(2, rows.Count);
        Assert.Equal(["x,1", "line1\nline2 \"q\""], rows[1]);
    }

    [Fact]
    public void Csv_BomAndTrailingEmptyFieldAreHandled()
    {
        var records = SimpleCsvParser.ParseToRecords((char)0xFEFF + "id,name,\n1,A,\n");
        var r = Assert.Single(records);
        Assert.Equal("1", r["id"]);
        Assert.Equal("A", r["name"]);
        Assert.True(r.ContainsKey("col3"));
    }

    [Fact]
    public void Csv_DuplicateAndBlankHeadersGetUniqueNames()
    {
        var records = SimpleCsvParser.ParseToRecords("name,Name,\n1,2,3");
        var r = Assert.Single(records);
        Assert.Equal("1", r["name"]);
        Assert.Equal("2", r["Name_2"]);
        Assert.Equal("3", r["col3"]);
    }

    [Fact]
    public void Csv_BlankLinesAreSkippedAndShortRowsPadded()
    {
        var records = SimpleCsvParser.ParseToRecords("a,b\n\n1\n\r\n2,3\n", "f.csv");
        Assert.Equal(2, records.Count);
        Assert.Equal("", records[0]["b"]);
        Assert.Equal("f.csv", records[0]["source"]);
        Assert.Equal("3", records[1]["b"]);
    }

    [Fact]
    public void Csv_SourceColumnInFileIsNotOverwritten()
    {
        var records = SimpleCsvParser.ParseToRecords("Source,v\nfromFile,1", "f.csv");
        Assert.Equal("fromFile", Assert.Single(records)["source"]);
    }

    [Fact]
    public void Csv_CrOnlyLineEndingsSplitRows()
    {
        var rows = SimpleCsvParser.ParseRows("a,b\r1,2\r");
        Assert.Equal(2, rows.Count);
        Assert.Equal(["1", "2"], rows[1]);
    }

    // ---------- RecordTemplateRenderer ----------

    private static PipelineRecord Rec(Dictionary<string, object?> fields, string contextKind = "text") => new()
    {
        RecordId = "r1", Index = 3, Source = "src.txt", ContextKind = contextKind,
        Fields = new Dictionary<string, object?>(fields, StringComparer.OrdinalIgnoreCase)
    };

    [Fact]
    public void Template_ResolvesNestedJsonElementAndDictionaryCaseInsensitively()
    {
        var json = JsonDocument.Parse("""{"vendor":{"Name":"ACME","amount":12.5,"ok":true}}""").RootElement.Clone();
        var rec = Rec(new() { ["data"] = json, ["meta"] = new Dictionary<string, object?> { ["Owner"] = "kim" } });
        var text = RecordTemplateRenderer.Render("{{data.vendor.name}}|{{ data.vendor.amount }}|{{data.vendor.ok}}|{{META.owner}}|{{_index}}|{{_recordId}}|{{missing}}", rec);
        Assert.Equal("ACME|12.5|true|kim|3|r1|", text);
    }

    [Fact]
    public void Template_ResolvesArrayIndexLikeRouteConditions()
    {
        // Route/branch conditions accept "lines.0.amount"; templates should read the same path.
        var json = JsonDocument.Parse("""{"lines":[{"amount":1200},{"amount":800}]}""").RootElement.Clone();
        var rec = Rec(new() { ["doc"] = json });
        Assert.Equal("800", RecordTemplateRenderer.Render("{{doc.lines.1.amount}}", rec));
    }

    [Fact]
    public void Template_FieldWithLiteralDotWinsOverPath()
    {
        var rec = Rec(new() { ["v1.0"] = "literal", ["v1"] = new Dictionary<string, object?> { ["0"] = "nested" } });
        Assert.Equal("literal", RecordTemplateRenderer.Render("{{v1.0}}", rec));
    }

    [Fact]
    public void Template_BlankTemplateFallsBackToContentThenFieldList()
    {
        Assert.Equal("hello", RecordTemplateRenderer.Render(null, Rec(new() { ["title"] = "t", ["Content"] = "hello" })));
        Assert.Equal("a: 1\nb: true", RecordTemplateRenderer.Render(" ", Rec(new() { ["a"] = 1, ["b"] = true, ["c"] = null })).Replace("\r\n", "\n"));
        Assert.Equal("src.txt", RecordTemplateRenderer.Render(null, Rec(new())));
    }

    [Fact]
    public void Template_JsonContextSerializesFieldsWithoutEscapingJapanese()
    {
        var text = RecordTemplateRenderer.Render(null, Rec(new() { ["msg"] = "請求書" }), "json");
        Assert.Contains("請求書", text);
        Assert.Equal("請求書", JsonDocument.Parse(text).RootElement.GetProperty("msg").GetString());
    }

    [Fact]
    public void Template_FormatValueUsesInvariantCulture()
    {
        var prev = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal("1.5", RecordTemplateRenderer.FormatValue(1.5));
            Assert.Equal("2.25", RecordTemplateRenderer.FormatValue(2.25m));
            Assert.Equal("1.5", RecordTemplateRenderer.FormatValue(1.5f));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = prev;
        }
    }

    [Fact]
    public void ExtractOrderedColumns_MovesContentLastAndDedupesCaseInsensitively()
    {
        var cols = RecordTemplateRenderer.ExtractOrderedColumns([
            Rec(new() { ["content"] = "x", ["a"] = 1 }),
            Rec(new() { ["A"] = 2, ["b"] = 3 })
        ]);
        Assert.Equal(["a", "b", "content"], cols);
    }

    // ---------- RouteEvaluator ----------

    private static DecisionProfile Profile(DecisionRouteCondition hold, double threshold = 0.75, double warnBand = 0.15) => new()
    {
        Id = "p",
        PrimaryQuestion = "hasRisk",
        Threshold = threshold,
        WarnBand = warnBand,
        Questions =
        [
            new DecisionQuestionDef { Kind = "boolean", Name = "hasRisk", Instructions = "?" },
            new DecisionQuestionDef { Kind = "choice", Name = "category", Instructions = "?" }
        ],
        Routes =
        [
            new DecisionRouteDef { Id = "hold", Condition = hold },
            new DecisionRouteDef { Id = "approve", Condition = new DecisionRouteCondition { IsDefault = true } }
        ]
    };

    private static DecisionAnswerDto Bool(double p, string name = "hasRisk") => new() { Kind = "boolean", Name = name, Probability = p };

    [Fact]
    public void Evaluate_DuplicateAnswerNamesDoNotThrow()
    {
        var profile = Profile(new DecisionRouteCondition { Question = "hasRisk", Operator = "gte", UseProfileThreshold = true });
        var outcome = RouteEvaluator.Evaluate(profile, [Bool(0.9), Bool(0.1, "HASRISK")]);
        Assert.Equal("hold", outcome.RouteId);
    }

    [Theory]
    [InlineData(0.75, "hold")]
    [InlineData(0.7499999999, "hold")] // within epsilon
    [InlineData(0.6, "approve")]
    public void Evaluate_ThresholdBoundaryIsInclusive(double p, string expected)
    {
        var profile = Profile(new DecisionRouteCondition { Question = "hasRisk", Operator = "gte", UseProfileThreshold = true });
        Assert.Equal(expected, RouteEvaluator.Evaluate(profile, [Bool(p)]).RouteId);
    }

    [Fact]
    public void Evaluate_WarnThresholdIsRoundedAndNeverNegative()
    {
        var profile = Profile(new DecisionRouteCondition { Question = "hasRisk", Operator = "gte", UseProfileWarnThreshold = true }, 0.1, 0.5);
        var outcome = RouteEvaluator.Evaluate(profile, [Bool(0.0)]);
        Assert.Equal(0.0, outcome.WarnThreshold);
        Assert.Equal("hold", outcome.RouteId);
    }

    [Fact]
    public void Evaluate_ThresholdOverrideIsClamped()
    {
        var profile = Profile(new DecisionRouteCondition { Question = "hasRisk", Operator = "gte", UseProfileThreshold = true });
        var outcome = RouteEvaluator.Evaluate(profile, [Bool(0.99)], thresholdOverride: 5);
        Assert.Equal(1.0, outcome.Threshold);
        Assert.Equal("approve", outcome.RouteId);
    }

    [Fact]
    public void Evaluate_DefaultRouteListedFirstStillLetsLaterRoutesMatch()
    {
        var profile = Profile(new DecisionRouteCondition { Question = "hasRisk", Operator = "gte", Value = 0.5 });
        profile.Routes.Reverse();
        Assert.Equal("hold", RouteEvaluator.Evaluate(profile, [Bool(0.9)]).RouteId);
        Assert.Equal("approve", RouteEvaluator.Evaluate(profile, [Bool(0.1)]).RouteId);
    }

    [Fact]
    public void Evaluate_NoDefaultFallsBackToLastRoute()
    {
        var profile = Profile(new DecisionRouteCondition { Question = "hasRisk", Operator = "gte", Value = 0.5 });
        profile.Routes[1] = new DecisionRouteDef { Id = "other", Condition = new DecisionRouteCondition { Question = "hasRisk", Operator = "lt", Value = 0.0 } };
        Assert.Equal("other", RouteEvaluator.Evaluate(profile, [Bool(0.1)]).RouteId);
    }

    [Fact]
    public void Evaluate_EmptyRoutesReturnsUnknown()
    {
        var profile = Profile(new DecisionRouteCondition());
        profile.Routes.Clear();
        var outcome = RouteEvaluator.Evaluate(profile, [Bool(0.9)]);
        Assert.Equal("unknown", outcome.RouteId);
    }

    [Fact]
    public void Evaluate_ChoiceStringCompareIsCaseInsensitiveAndRefusedNeverMatches()
    {
        var profile = Profile(new DecisionRouteCondition { Question = "category", Operator = "neq", StringValue = "billing" });
        Assert.Equal("approve", RouteEvaluator.Evaluate(profile, [new DecisionAnswerDto { Kind = "choice", Name = "category", Value = "BILLING" }]).RouteId);
        Assert.Equal("approve", RouteEvaluator.Evaluate(profile, [new DecisionAnswerDto { Kind = "refused", Name = "category" }]).RouteId);
        Assert.Equal("hold", RouteEvaluator.Evaluate(profile, [new DecisionAnswerDto { Kind = "choice", Name = "category", Value = "tech" }]).RouteId);
    }

    [Fact]
    public void Evaluate_EmptyCompoundGroupsActLikeLeaf()
    {
        var profile = Profile(new DecisionRouteCondition { All = [], Any = [], Question = "hasRisk", Operator = "gte", Value = 0.5 });
        Assert.Equal("hold", RouteEvaluator.Evaluate(profile, [Bool(0.9)]).RouteId);
    }

    [Fact]
    public void Evaluate_ConditionWithNothingSetNeverMatches()
    {
        var profile = Profile(new DecisionRouteCondition());
        Assert.Equal("approve", RouteEvaluator.Evaluate(profile, [Bool(0.9)]).RouteId);
    }

    [Fact]
    public void Matches_DefaultConditionIsTrue()
    {
        var profile = Profile(new DecisionRouteCondition());
        Assert.True(RouteEvaluator.Matches(profile, new DecisionRouteCondition { IsDefault = true }, []));
    }

    [Fact]
    public void AnswerMetrics_ChoiceMarginAndConfidence()
    {
        var a = new DecisionAnswerDto { Kind = "Choice", Name = "c", Probabilities = new() { ["x"] = 0.5, ["y"] = 0.3, ["z"] = 0.2 } };
        Assert.Equal(0.5, AnswerMetrics.Confidence(a));
        Assert.Equal(0.2, AnswerMetrics.Margin(a)!.Value, 6);
        Assert.Equal(0.0, AnswerMetrics.Tied(a));
        var b = Bool(0.3);
        Assert.Equal(0.7, AnswerMetrics.Confidence(b)!.Value, 6);
        Assert.Equal(0.4, AnswerMetrics.Margin(b)!.Value, 6);
    }

    [Fact]
    public void ExtractInputValues_InvalidJsonOrTextKindReturnsNull()
    {
        var profile = Profile(new DecisionRouteCondition { Input = "checks.ok", Operator = "eq", StringValue = "true" });
        Assert.Null(RouteEvaluator.ExtractInputValues(profile, "json", "{not json"));
        Assert.Null(RouteEvaluator.ExtractInputValues(profile, "text", """{"checks":{"ok":true}}"""));
    }

    [Theory]
    [InlineData("""{"n":"5"}""", "n", "gte", null, 5.0, true)]       // numeric string compares as number
    [InlineData("""{"n":5}""", "n", "eq", "5.0", null, true)]          // number vs numeric stringValue
    [InlineData("""{"s":"Hello World"}""", "s", "contains", "world", null, true)]
    [InlineData("""{"s":"Hello"}""", "s", "not_contains", "", null, false)]
    [InlineData("""{"b":true}""", "b", "gte", null, 1.0, true)]
    [InlineData("""{"o":{"x":1}}""", "o", "gte", null, 0.0, false)]  // object is not a number
    public void InputOnly_Comparisons(string json, string path, string op, string? sv, double? v, bool expected)
    {
        var cond = new DecisionRouteCondition { Input = path, Operator = op, StringValue = sv, Value = v };
        var rec = new PipelineRecord { ContextKind = "json", ContextText = json };
        var values = RouteEvaluator.ExtractRecordInputValues(cond.ReferencedInputs(), rec);
        Assert.Equal(expected, RouteEvaluator.MatchesInputOnly(cond, values));
    }

    [Fact]
    public void EvaluateBranch_SkipsDisabledAndPrefersFieldsOverContext()
    {
        var rec = new PipelineRecord
        {
            ContextKind = "json",
            ContextText = """{"kind":"fromContext"}""",
            Fields = new(StringComparer.OrdinalIgnoreCase) { ["kind"] = "fromFields", ["meta"] = """{"level":3}""" }
        };
        var branches = new List<PipelineBranchDef>
        {
            new() { Id = "off", Enabled = false, Condition = new DecisionRouteCondition { Input = "kind", Operator = "eq", StringValue = "fromFields" } },
            new() { Id = "ctx", Condition = new DecisionRouteCondition { Input = "kind", Operator = "eq", StringValue = "fromContext" } },
            new() { Id = "nested", Condition = new DecisionRouteCondition { Input = "meta.level", Operator = "gte", Value = 3 } },
            new() { Id = "def", Condition = new DecisionRouteCondition { IsDefault = true } }
        };
        Assert.Equal("nested", RouteEvaluator.EvaluateBranch(branches, rec)?.Id);
    }

    // ---------- InputSchemaValidator ----------

    private static JsonObject Schema(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void DeclaresPath_ArrayIndexSegmentsAreAccepted()
    {
        // Input conditions may use "lines.0.amount" (array index), as documented.
        var schema = Schema("""{"type":"object","properties":{"lines":{"type":"array","items":{"type":"object","properties":{"amount":{"type":"number"}}}}}}""");
        Assert.True(InputSchemaValidator.DeclaresPath(schema, "lines"));
        Assert.True(InputSchemaValidator.DeclaresPath(schema, "lines.0.amount"));
        Assert.False(InputSchemaValidator.DeclaresPath(schema, "lines.0.missing"));
    }

    [Fact]
    public void Validate_TypesEnumRequiredAndAdditional()
    {
        var schema = Schema("""
            {"type":"object","required":["a","b"],"additionalProperties":false,
             "properties":{"a":{"type":"integer"},"c":{"enum":["x","y"]},"d":{"type":["string","null"]}}}
            """);
        var warnings = InputSchemaValidator.Validate(schema, JsonNode.Parse("""{"a":1.0,"c":"z","d":null,"e":1}"""));
        Assert.Contains(warnings, w => w.Contains("b is required"));
        Assert.Contains(warnings, w => w.Contains("c should be one of"));
        Assert.Contains(warnings, w => w.Contains("e is not declared"));
        Assert.DoesNotContain(warnings, w => w.Contains("a should be")); // 1.0 is an integer
        Assert.DoesNotContain(warnings, w => w.Contains("d should be"));
    }

    [Fact]
    public void Validate_TruncationCountsTheRealNumberOfProblems()
    {
        var schema = Schema("""{"type":"array","items":{"type":"string"}}""");
        var arr = new JsonArray(Enumerable.Range(0, 30).Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());
        var warnings = InputSchemaValidator.Validate(schema, arr);
        Assert.Equal(21, warnings.Count);
        Assert.EndsWith("...and 10 more input schema problems.", warnings[^1]);
    }

    [Fact]
    public void Resolve_TextGivenToJsonProfileIsReadAsJson()
    {
        var profile = new DecisionProfile { ContextKind = "json" };
        var r = InputSchemaValidator.Resolve(profile, "text", """{"a":1}""");
        Assert.Equal("json", r.ContextKind);
        Assert.Single(r.Warnings);
        var plain = InputSchemaValidator.Resolve(profile, null, "hello");
        Assert.Equal("text", plain.ContextKind);
        var empty = InputSchemaValidator.Resolve(profile, null, "");
        Assert.Equal("json", empty.ContextKind);
        Assert.Empty(empty.Warnings);
    }

    // ---------- PipelineJsonOutput ----------

    [Theory]
    [InlineData("""{"a":1}""", "a")]
    [InlineData("Here you go:\n```json\n{\"a\":1}\n```\nThanks", "a")]
    [InlineData("Result: {\"a\":1} done", "a")]
    [InlineData("```\n{\"a\":1}\n```", "a")]
    public void Extract_FindsJson(string reply, string key)
    {
        var node = PipelineJsonOutput.Extract(reply);
        Assert.NotNull(node?[key]);
    }

    [Fact]
    public void Extract_ProseWithBracesAfterTheJsonStillFindsTheObject()
    {
        var node = PipelineJsonOutput.Extract("Answer: {\"a\":1}\nNote: use {name} placeholders.");
        Assert.NotNull(node);
        Assert.Equal(1, node!["a"]!.GetValue<int>());
    }

    [Fact]
    public void Extract_ArrayAfterProseBracesIsReturnedWhole()
    {
        var node = PipelineJsonOutput.Extract("See {note}, then [{\"a\":1},{\"a\":2}] and {x}.");
        var arr = Assert.IsType<JsonArray>(node);
        Assert.Equal(2, arr.Count);
    }

    [Fact]
    public void Extract_NoJsonReturnsNull()
    {
        Assert.Null(PipelineJsonOutput.Extract("no json here"));
        Assert.Null(PipelineJsonOutput.Extract(null));
    }

    [Fact]
    public void Validate_InvalidSchemaTextReturnsProblemInsteadOfThrowing()
    {
        var problems = PipelineJsonOutput.Validate("{not json", JsonNode.Parse("{}"));
        Assert.NotEmpty(problems);
    }

    [Fact]
    public void SpreadInto_SkipsUnderscoreKeysAndKeepsTypes()
    {
        var fields = new Dictionary<string, object?>();
        var written = PipelineJsonOutput.SpreadInto(JsonNode.Parse("""{"s":"x","b":true,"n":3,"d":1.5,"o":{"k":1},"_hidden":1,"nul":null}"""), fields);
        Assert.Equal(["s", "b", "n", "d", "o", "nul"], written);
        Assert.Equal("x", fields["s"]);
        Assert.Equal(true, fields["b"]);
        Assert.Equal(3L, fields["n"]);
        Assert.Equal(1.5, fields["d"]);
        Assert.IsType<JsonElement>(fields["o"]);
        Assert.Null(fields["nul"]);
    }
}
