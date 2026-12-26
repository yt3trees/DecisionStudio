using System.Text.Json;
using System.Text.Json.Nodes;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Mcp;
using Xunit;

namespace Decision.Tests;

/// <summary>The input contract: contextKind resolution and inputSchema checks, in the engine and over MCP.</summary>
public sealed class InputSchemaTests : IDisposable
{
    private const string GoodInput = """{ "body": "Invoice #1", "checks": { "totalMatches": false } }""";

    private readonly string _tempDirectory = Path.Combine(Path.GetTempPath(), "decision-input-schema-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    private static JsonObject Schema() => JsonNode.Parse("""
        {
          "type": "object",
          "required": ["body", "checks"],
          "properties": {
            "body": { "type": "string" },
            "checks": {
              "type": "object",
              "required": ["totalMatches"],
              "properties": {
                "totalMatches": { "type": ["boolean", "null"] },
                "status": { "enum": ["ok", "ng"] },
                "count": { "type": "integer" }
              }
            },
            "lines": { "type": "array", "items": { "type": "object", "properties": { "amount": { "type": "number" } } } }
          }
        }
        """)!.AsObject();

    private static DecisionProfile JsonProfile(JsonObject? schema = null) => new()
    {
        Id = "invoice",
        ContextKind = "json",
        InputSchema = schema ?? Schema(),
        PrimaryQuestion = "hasRisk",
        Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "hasRisk", Instructions = "?" }],
        Routes =
        [
            new DecisionRouteDef { Id = "hold", Condition = new DecisionRouteCondition { Input = "checks.totalMatches", Operator = "eq", StringValue = "false" } },
            new DecisionRouteDef { Id = "approve", Condition = new DecisionRouteCondition { IsDefault = true } }
        ]
    };

    [Fact]
    public void Validate_AcceptsMatchingInput()
    {
        Assert.Empty(InputSchemaValidator.Validate(Schema(), JsonNode.Parse(GoodInput)));
        Assert.Empty(InputSchemaValidator.Validate(Schema(), JsonNode.Parse("""{ "body": "x", "checks": { "totalMatches": null, "count": 3 } }""")));
    }

    [Fact]
    public void Validate_ReportsMissingWrongTypeEnumAndItems()
    {
        var warnings = InputSchemaValidator.Validate(Schema(), JsonNode.Parse("""
            { "checks": { "totalMatches": "no", "status": "maybe", "count": 1.5 }, "lines": [ { "amount": "12" } ] }
            """));

        Assert.Contains(warnings, w => w.Contains("body is required but missing"));
        Assert.Contains(warnings, w => w.Contains("checks.totalMatches should be boolean or null, but is a string"));
        Assert.Contains(warnings, w => w.Contains("checks.status should be one of"));
        Assert.Contains(warnings, w => w.Contains("checks.count should be integer"));
        Assert.Contains(warnings, w => w.Contains("lines[0].amount should be number"));
        Assert.All(warnings, w => Assert.StartsWith("Input schema: ", w));
    }

    [Fact]
    public void Resolve_TellsEachProblemByFieldAndKind()
    {
        var resolved = InputSchemaValidator.Resolve(JsonProfile(), "json", """
            { "checks": { "totalMatches": "no", "status": "maybe", "count": 1 }, "lines": [ { "amount": 1 }, { "amount": "12" } ] }
            """);

        Assert.Equal(["body:missing", "checks.status:enum", "checks.totalMatches:type", "lines[1].amount:type"],
            resolved.Problems.Select(p => $"{p.Path}:{p.Code}").Order(StringComparer.Ordinal));
        var type = resolved.Problems.Single(p => p.Path == "checks.totalMatches");
        Assert.Equal(["boolean", "null"], type.Expected);
        Assert.Equal("string", type.Actual);
        Assert.Empty(InputSchemaValidator.Resolve(JsonProfile(), "json", GoodInput).Problems);
        Assert.Equal("not_json", Assert.Single(InputSchemaValidator.Resolve(JsonProfile(), null, "plain words").Problems).Code);
        // Sent as text, but it was JSON: nothing to repair in the data.
        Assert.Empty(InputSchemaValidator.Resolve(JsonProfile(), "text", GoodInput).Problems);
    }

    [Fact]
    public void Describe_AddsTheDescriptionsOfWhatArrived()
    {
        var profile = JsonProfile();
        profile.InputSchema = JsonNode.Parse("""
            { "type": "object", "properties": {
                "body": { "type": "string", "description": "請求書の本文。空は未記入" },
                "absent": { "type": "string", "description": "not sent" },
                "lines": { "type": "array", "items": { "type": "object", "properties": { "amount": { "type": "number", "description": "金額" } } } } } }
            """)!.AsObject();

        var sent = JsonNode.Parse(InputDescriber.Describe(profile, "json", """{ "body": "x", "lines": [ { "amount": 1 }, { "amount": 2 } ], "other": null }"""))!.AsObject();
        Assert.Equal(["_fieldDescriptions", "body", "lines", "other"], sent.Select(p => p.Key));
        var told = sent["_fieldDescriptions"]!.AsObject();
        Assert.Equal(["body", "lines[].amount"], told.Select(p => p.Key));
        Assert.Equal("請求書の本文。空は未記入", told["body"]!.GetValue<string>());

        // Nothing to add, or nothing that can be added to: the input stays as it came.
        foreach (var input in new[] { "[1]", "{broken", """{ "other": 1 }""", """{ "_fieldDescriptions": 1, "body": "x" }""", """{ "body": "a", "body": "b" }""" })
        {
            Assert.Equal(input, InputDescriber.Describe(profile, "json", input));
        }
        Assert.Equal("""{ "body": "x" }""", InputDescriber.Describe(profile, "text", """{ "body": "x" }"""));
    }

    [Fact]
    public void Validate_AdditionalPropertiesFalseFlagsUnknownKeys()
    {
        var schema = JsonNode.Parse("""{ "type": "object", "additionalProperties": false, "properties": { "a": { "type": "string" } } }""")!.AsObject();
        var warnings = InputSchemaValidator.Validate(schema, JsonNode.Parse("""{ "a": "x", "b": 1 }"""));
        Assert.Single(warnings);
        Assert.Contains("b is not declared", warnings[0]);
    }

    [Fact]
    public void Resolve_BlankKindUsesProfileContextKind()
    {
        var resolved = InputSchemaValidator.Resolve(JsonProfile(), null, GoodInput);
        Assert.Equal("json", resolved.ContextKind);
        Assert.Empty(resolved.Warnings);
    }

    [Fact]
    public void Resolve_JsonSentAsTextToJsonProfileIsReadAsJsonWithWarning()
    {
        var resolved = InputSchemaValidator.Resolve(JsonProfile(), "text", GoodInput);
        Assert.Equal("json", resolved.ContextKind);
        Assert.Single(resolved.Warnings);
        Assert.Contains("read as JSON", resolved.Warnings[0]);
    }

    [Fact]
    public void Resolve_PlainTextToJsonProfileWarns()
    {
        var resolved = InputSchemaValidator.Resolve(JsonProfile(), null, "Please pay 1200 yen.");
        Assert.Equal("text", resolved.ContextKind);
        Assert.Contains(resolved.Warnings, w => w.Contains("expects JSON"));
    }

    [Fact]
    public void Resolve_TextProfileKeepsTextAndChecksNothing()
    {
        var profile = JsonProfile();
        profile.ContextKind = "text";
        profile.InputSchema = null;
        var resolved = InputSchemaValidator.Resolve(profile, null, GoodInput);
        Assert.Equal("text", resolved.ContextKind);
        Assert.Empty(resolved.Warnings);
    }

    [Fact]
    public void DeclaresPath_FollowsPropertiesAndItems()
    {
        Assert.True(InputSchemaValidator.DeclaresPath(Schema(), "checks.totalMatches"));
        Assert.True(InputSchemaValidator.DeclaresPath(Schema(), "lines.amount"));
        Assert.False(InputSchemaValidator.DeclaresPath(Schema(), "checks.missingFields"));
    }

    [Fact]
    public async Task Execute_TextKindJsonToJsonProfileStillRoutesOnInput()
    {
        var store = new DecisionProfileStore(_tempDirectory);
        var backend = new MockDecisionBackend();
        var service = new DecisionExecutionService(store, backend, backend);

        var result = await service.ExecuteLoadedProfileAsync("p", JsonProfile(), new DecisionExecutionRequest
        {
            Mode = "mock",
            ContextKind = "text",
            ContextText = GoodInput,
            MockAnswers = [new DecisionAnswerDto { Kind = "boolean", Name = "hasRisk", Probability = 0.01 }]
        });

        Assert.Equal("hold", result.Route);
        Assert.Equal("json", result.ContextKind);
        Assert.NotNull(result.InputWarnings);
    }

    [Fact]
    public async Task Execute_SendsDescriptionsToTheLiveModelOnly()
    {
        var live = new SpyBackend();
        var mock = new SpyBackend();
        var service = new DecisionExecutionService(new DecisionProfileStore(_tempDirectory), live, mock);
        var profile = JsonProfile();
        profile.InputSchema!["properties"]!["body"]!["description"] = "Invoice text. Empty means not filled in";

        await service.ExecuteLoadedProfileAsync("p", profile, new DecisionExecutionRequest { Mode = "live", ContextText = GoodInput });
        await service.ExecuteLoadedProfileAsync("p", profile, new DecisionExecutionRequest { Mode = "mock", ContextText = GoodInput });

        Assert.Equal("Invoice text. Empty means not filled in", JsonNode.Parse(live.Sent!)![InputDescriber.Key]!["body"]!.GetValue<string>());
        Assert.Equal(GoodInput, mock.Sent);
    }

    private sealed class SpyBackend : IDecisionBackend
    {
        public string? Sent { get; private set; }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DecisionModelSummary>>([]);

        public Task<DecisionBackendAskResult> AskAsync(string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions,
            string? model = null, int timeoutMs = 5000, string? purpose = null, CancellationToken cancellationToken = default)
        {
            Sent = contextText;
            return Task.FromResult(new DecisionBackendAskResult([new DecisionAnswerDto { Kind = "boolean", Name = "hasRisk", Probability = 0.1 }], "spy", 1));
        }
    }

    [Fact]
    public async Task Execute_SchemaMismatchIsReportedButStillJudged()
    {
        var store = new DecisionProfileStore(_tempDirectory);
        var backend = new MockDecisionBackend();
        var service = new DecisionExecutionService(store, backend, backend);

        var result = await service.ExecuteLoadedProfileAsync("p", JsonProfile(), new DecisionExecutionRequest
        {
            Mode = "mock",
            ContextText = """{ "checks": {} }""",
            MockAnswers = [new DecisionAnswerDto { Kind = "boolean", Name = "hasRisk", Probability = 0.01 }]
        });

        Assert.Equal("approve", result.Route);
        Assert.Contains(result.InputWarnings!, w => w.Contains("body is required"));
        Assert.Contains(result.InputWarnings!, w => w.Contains("checks.totalMatches is required"));
        Assert.Equal(["body", "checks.totalMatches"], result.InputProblems!.Select(p => p.Path));
    }

    [Fact]
    public void Profile_RoundTripsInputSchemaAndOmitsItWhenUnset()
    {
        var json = JsonSerializer.Serialize(JsonProfile());
        var round = JsonSerializer.Deserialize<DecisionProfile>(json)!;
        Assert.True(JsonNode.DeepEquals(Schema(), round.InputSchema));

        var plain = JsonSerializer.Serialize(new DecisionProfile { Id = "x" });
        Assert.DoesNotContain("inputSchema", plain);
    }

    [Fact]
    public async Task Mcp_ListReturnsContract_RunReadsTextAsJson_SaveWarnsAboutUndeclaredPaths()
    {
        var store = new DecisionProfileStore(_tempDirectory);
        store.SaveProfile("finance/invoice", JsonProfile());
        var backend = new MockDecisionBackend();
        var host = new McpServerHost(store, new DecisionExecutionService(store, backend, backend), defaultMode: "mock");

        var list = Payload(await CallToolAsync(host, "list_decision_profiles", new { detail = "full" }));
        var entry = list.EnumerateArray().Single();
        Assert.Equal("json", entry.GetProperty("contextKind").GetString());
        Assert.Equal("object", entry.GetProperty("inputSchema").GetProperty("type").GetString());

        var run = Payload(await CallToolAsync(host, "run_decision_profile", new { profileId = "invoice", text = GoodInput, mode = "mock" }));
        Assert.Equal("json", run.GetProperty("contextKind").GetString());
        Assert.Equal("hold", run.GetProperty("route").GetString());
        Assert.False(run.TryGetProperty("inputWarnings", out _));

        var bad = Payload(await CallToolAsync(host, "run_decision_profile", new { profileId = "invoice", text = """{ "body": 1 }""", mode = "mock" }));
        Assert.True(bad.GetProperty("inputWarnings").GetArrayLength() >= 2);

        var profile = JsonProfile(JsonNode.Parse("""{ "type": "object", "properties": { "body": { "type": "string" } } }""")!.AsObject());
        var save = Payload(await CallToolAsync(host, "save_decision_profile", new
        {
            profileKey = "finance/invoice",
            profile,
            testSuite = new { profileId = "invoice", cases = new[] { new { id = "TC-01", contextKind = "json", contextText = """{ "body": 5 }""", expectedRoute = "approve" } } }
        }));
        var warnings = save.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();
        Assert.Contains(warnings, w => w.Contains("'checks.totalMatches', but inputSchema does not declare it"));
        Assert.Contains(warnings, w => w.StartsWith("Test case 'TC-01'") && w.Contains("body should be string"));
    }

    [Fact]
    public void SampleProfiles_TestInputsMatchTheirInputSchema()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DecisionStudio.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var store = new DecisionProfileStore(Path.Combine(dir!.FullName, "profiles"));
        var checkedProfiles = 0;
        foreach (var doc in store.ListAllProfiles().Where(d => d.Profile.InputSchema is not null))
        {
            checkedProfiles++;
            Assert.Empty(InputSchemaValidator.CheckSchemaShape(doc.Profile.InputSchema!));
            foreach (var tc in doc.TestSuite.Cases)
            {
                var resolved = InputSchemaValidator.Resolve(doc.Profile, tc.ContextKind, tc.ContextText);
                Assert.True(resolved.Warnings.Count == 0, $"{doc.ProfileKey} {tc.Id}: {string.Join(" | ", resolved.Warnings)}");
            }
        }

        Assert.True(checkedProfiles >= 3);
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
}
