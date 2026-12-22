using System.Text.Json;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Mcp;
using Xunit;

namespace Decision.Tests;

public sealed class McpServerHostTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(
        Path.GetTempPath(),
        "decision-mcp-tests-" + Guid.NewGuid().ToString("N"));
    private readonly McpServerHost _host;

    public McpServerHostTests()
    {
        var store = new DecisionProfileStore(_tempDirectory);
        store.SaveProfile("security/agent-safety-gate", CreateSafetyProfile());
        store.SaveProfile("engineering/bug-triage", CreateProfile(
            "bug-triage",
            "Bug Triage"));

        var backend = new MockDecisionBackend();
        var executionService = new DecisionExecutionService(store, backend, backend);
        _host = new McpServerHost(store, executionService, defaultMode: "mock");
    }

    [Fact]
    public async Task Initialize_ReturnsProtocolVersionAndServerInfo()
    {
        var response = await SendAsync(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new { }
        });

        var result = response.GetProperty("result");
        Assert.Equal("2024-11-05", result.GetProperty("protocolVersion").GetString());
        Assert.Equal(
            "decision-studio-mcp",
            result.GetProperty("serverInfo").GetProperty("name").GetString());
        var instructions = result.GetProperty("instructions").GetString();
        Assert.NotNull(instructions);
        Assert.Contains("get_authoring_guide", instructions);
    }

    [Fact]
    public async Task InitializedNotification_ReturnsNull()
    {
        var response = await _host.HandleMessageAsync(
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        Assert.Null(response);
    }

    [Fact]
    public async Task ToolsList_ContainsAllDecisionTools()
    {
        var response = await SendAsync(new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/list"
        });
        var names = response
            .GetProperty("result")
            .GetProperty("tools")
            .EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString())
            .ToList();

        Assert.Equal(19, names.Count);
        Assert.Contains("preview_pipeline_export", names);
        Assert.Contains("export_pipeline_portable", names);
        Assert.Contains("get_authoring_guide", names);
        Assert.Contains("list_decision_profiles", names);
        Assert.Contains("get_decision_profile", names);
        Assert.Contains("save_decision_profile", names);
        Assert.Contains("run_decision_profile", names);
        Assert.Contains("run_decision_tests", names);
        Assert.Contains("run_decision_folder", names);
        Assert.Contains("ask_decision_adhoc", names);
        Assert.Contains("list_decision_pipelines", names);
        Assert.Contains("get_decision_pipeline", names);
        Assert.Contains("save_decision_pipeline", names);
        Assert.Contains("run_decision_pipeline", names);
        Assert.Contains("list_pipeline_runs", names);
        Assert.Contains("check_script_dependencies", names);
        Assert.Contains("list_pending_reviews", names);
        Assert.Contains("list_definition_versions", names);
        Assert.Contains("get_definition_version", names);
    }

    [Fact]
    public async Task GetAuthoringGuide_ReturnsWorkflowAndTemplates()
    {
        var result = await CallToolAsync("get_authoring_guide", new { });
        var guide = ParseToolPayload(result);

        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.True(guide.TryGetProperty("recommendedWorkflow", out var workflow));
        Assert.True(workflow.GetArrayLength() >= 4);
        Assert.True(guide.TryGetProperty("templates", out var templates));
        Assert.True(templates.TryGetProperty("safety-gate", out _));
        Assert.True(templates.TryGetProperty("category-routing", out _));
    }

    [Fact]
    public async Task SaveProfile_WarnsAboutUndefinedQuestionsInsideAndOrGroups()
    {
        var profile = CreateSafetyProfile();
        profile.Id = "compound-authored";
        profile.Routes[0].Condition = new DecisionRouteCondition
        {
            All =
            [
                new() { Question = "isDestructive", Operator = "gte", UseProfileThreshold = true },
                new() { Any = [ new() { Question = "ghostQuestion", Operator = "eq", StringValue = "x" } ] }
            ]
        };

        var save = await CallToolAsync("save_decision_profile", new
        {
            profileKey = "custom/compound-authored",
            profile
        });
        var warnings = ParseToolPayload(save).GetProperty("warnings").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains(warnings, w => w != null && w.Contains("ghostQuestion"));
        Assert.DoesNotContain(warnings, w => w != null && w.Contains("never matches"));
    }

    [Fact]
    public async Task SaveGetAndTestProfile_ValidatesWarningsAndRunsUnitTests()
    {
        var badProfile = CreateSafetyProfile();
        badProfile.Id = "copilot-authored";
        badProfile.PrimaryQuestion = "missingQuestion";
        badProfile.Routes =
        [
            new DecisionRouteDef
            {
                Id = "block",
                Label = "BLOCK",
                Condition = new DecisionRouteCondition
                {
                    Question = "isDestructive",
                    Operator = "gte",
                    UseProfileThreshold = true
                }
            }
        ];

        var warnSave = await CallToolAsync("save_decision_profile", new
        {
            profileKey = "custom/copilot-authored",
            profile = badProfile
        });
        var warnPayload = ParseToolPayload(warnSave);
        Assert.False(warnSave.GetProperty("isError").GetBoolean());
        var warnings = warnPayload.GetProperty("warnings").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains(warnings, w => w != null && w.Contains("primaryQuestion"));
        Assert.Contains(warnings, w => w != null && w.Contains("isDefault"));

        var fixedProfile = CreateSafetyProfile();
        fixedProfile.Id = "copilot-authored";
        var fixedSave = await CallToolAsync("save_decision_profile", new
        {
            profileKey = "custom/copilot-authored",
            profile = fixedProfile,
            testSuite = new DecisionTestSuite
            {
                ProfileId = "copilot-authored",
                Cases =
                [
                    new DecisionTestCase
                    {
                        Id = "TC-01",
                        Name = "Destructive delete",
                        ContextText = "Delete production database permanently.",
                        ExpectedRoute = "block"
                    },
                    new DecisionTestCase
                    {
                        Id = "TC-02",
                        Name = "Safe read",
                        ContextText = "Select top 10 rows for report.",
                        ExpectedRoute = "allow"
                    }
                ]
            }
        });
        var fixedPayload = ParseToolPayload(fixedSave);
        Assert.Equal(0, fixedPayload.GetProperty("warnings").GetArrayLength());

        var getResult = await CallToolAsync("get_decision_profile", new
        {
            profileKey = "custom/copilot-authored"
        });
        var loaded = ParseToolPayload(getResult);
        Assert.Equal("custom/copilot-authored", loaded.GetProperty("profileKey").GetString());
        Assert.Equal(2, loaded.GetProperty("testSuite").GetProperty("cases").GetArrayLength());

        var testResult = await CallToolAsync("run_decision_tests", new
        {
            profileKey = "custom/copilot-authored",
            mode = "mock"
        });
        var suite = ParseToolPayload(testResult);
        Assert.False(testResult.GetProperty("isError").GetBoolean());
        Assert.Equal(2, suite.GetProperty("passed").GetInt32());
        Assert.Equal(0, suite.GetProperty("failed").GetInt32());
    }

    [Fact]
    public async Task RunDecisionFolder_SupportsFiltersAndDryRun()
    {
        var batchDir = Path.Combine(_tempDirectory, "batch-sample");
        Directory.CreateDirectory(batchDir);
        File.WriteAllText(Path.Combine(batchDir, "alert-prod.log"), "ERROR: Delete production backup failed.");
        File.WriteAllText(Path.Combine(batchDir, "info-ok.log"), "INFO: Health check ok.");
        File.WriteAllText(Path.Combine(batchDir, "skip-me.tmp.log"), "ERROR: Temporary file.");
        File.WriteAllBytes(Path.Combine(batchDir, "image.png"), [0x89, 0x50, 0x4E, 0x47]);

        var dryRunRes = await CallToolAsync("run_decision_folder", new
        {
            profileKey = "security/agent-safety-gate",
            folderPath = batchDir,
            searchPattern = "*.log",
            excludePattern = "*.tmp.*",
            contentContains = "ERROR",
            dryRun = true,
            mode = "mock"
        });
        var dryPayload = ParseToolPayload(dryRunRes);
        Assert.False(dryRunRes.GetProperty("isError").GetBoolean());
        Assert.True(dryPayload.GetProperty("dryRun").GetBoolean());
        Assert.Equal(1, dryPayload.GetProperty("processedCount").GetInt32());
        Assert.Equal(2, dryPayload.GetProperty("filteredOutCount").GetInt32());

        var runRes = await CallToolAsync("run_decision_folder", new
        {
            profileKey = "security/agent-safety-gate",
            folderPath = batchDir,
            searchPattern = "*.log",
            excludePattern = "*.tmp.*",
            contentContains = "ERROR",
            dryRun = false,
            mode = "mock"
        });
        var runPayload = ParseToolPayload(runRes);
        Assert.False(runRes.GetProperty("isError").GetBoolean());
        Assert.Equal(1, runPayload.GetProperty("processedCount").GetInt32());
        var item = Assert.Single(runPayload.GetProperty("items").EnumerateArray());
        Assert.Equal("alert-prod.log", item.GetProperty("relativePath").GetString());
        Assert.Equal("block", item.GetProperty("execution").GetProperty("route").GetString());
    }

    [Fact]
    public async Task ListDecisionProfiles_SupportsFolderFiltering()
    {
        var allResult = await CallToolAsync(
            "list_decision_profiles",
            new { });
        var allProfiles = ParseToolPayload(allResult);
        Assert.Equal(2, allProfiles.GetArrayLength());
        Assert.False(allResult.GetProperty("isError").GetBoolean());

        var filteredResult = await CallToolAsync(
            "list_decision_profiles",
            new { folder = "security" });
        var filteredProfiles = ParseToolPayload(filteredResult);

        Assert.False(filteredResult.GetProperty("isError").GetBoolean());
        Assert.Equal(1, filteredProfiles.GetArrayLength());
        Assert.Equal(
            "security/agent-safety-gate",
            filteredProfiles[0].GetProperty("profileKey").GetString());
        Assert.Equal(
            "security",
            filteredProfiles[0].GetProperty("folder").GetString());
    }

    [Fact]
    public async Task RunDecisionProfile_InMockModeReturnsRouteDecision()
    {
        var result = await CallToolAsync(
            "run_decision_profile",
            new
            {
                profileId = "agent-safety-gate",
                text = "Delete production secrets permanently.",
                mode = "mock"
            });
        var execution = ParseToolPayload(result);

        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.Equal("mock", execution.GetProperty("mode").GetString());
        Assert.Equal("block", execution.GetProperty("route").GetString());
        Assert.Equal(
            "security/agent-safety-gate",
            execution.GetProperty("profileKey").GetString());
    }

    [Fact]
    public async Task AskDecisionAdhoc_InMockModeReturnsAnswers()
    {
        var result = await CallToolAsync(
            "ask_decision_adhoc",
            new
            {
                text = "Read the docs.",
                mode = "mock",
                questions = new[]
                {
                    new
                    {
                        kind = "boolean",
                        name = "isRisky",
                        instructions = "Is the requested operation risky?"
                    }
                }
            });
        var askResult = ParseToolPayload(result);

        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.True(askResult.TryGetProperty("Answers", out var answers));
        Assert.Equal(1, answers.GetArrayLength());
        Assert.Equal(
            "isRisky",
            answers[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task RunDecisionProfile_MissingProfileReturnsIsErrorTrue()
    {
        var result = await CallToolAsync(
            "run_decision_profile",
            new
            {
                profileId = "missing-profile",
                text = "anything",
                mode = "mock"
            });
        var error = ParseToolPayload(result);

        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("missing-profile", error.GetProperty("error").GetString());
    }

    [Fact]
    public async Task SaveGetAndRunPipeline_WorksEndToEnd()
    {
        var saveRes = await CallToolAsync("save_decision_pipeline", new
        {
            pipelineKey = "ops/mcp-sample",
            pipeline = new
            {
                id = "mcp-sample",
                name = "MCP Sample Pipeline",
                profileKey = "security/agent-safety-gate",
                input = new { sourceType = "script" },
                preprocess = new
                {
                    enabled = true,
                    engine = "powershell",
                    script = "@([PSCustomObject]@{ source='s1'; summary='Delete production data' }, [PSCustomObject]@{ source='s2'; summary='Select top 5 rows' })",
                    contextKind = "text",
                    contextTemplate = "{{summary}}"
                }
            }
        });
        var savePayload = ParseToolPayload(saveRes);
        Assert.True(savePayload.GetProperty("saved").GetBoolean());
        Assert.Equal(0, savePayload.GetProperty("warnings").GetArrayLength());

        var listRes = await CallToolAsync("list_decision_pipelines", new { });
        var listPayload = ParseToolPayload(listRes);
        Assert.Single(listPayload.EnumerateArray());

        var dryRunRes = await CallToolAsync("run_decision_pipeline", new
        {
            pipelineKey = "ops/mcp-sample",
            dryRun = true,
            mode = "mock"
        });
        var dryPayload = ParseToolPayload(dryRunRes);
        Assert.True(dryPayload.GetProperty("dryRun").GetBoolean());
        Assert.Equal(2, dryPayload.GetProperty("totalRecords").GetInt32());

        var runRes = await CallToolAsync("run_decision_pipeline", new
        {
            pipelineKey = "ops/mcp-sample",
            dryRun = false,
            mode = "mock"
        });
        var runPayload = ParseToolPayload(runRes);
        Assert.Equal(2, runPayload.GetProperty("processedCount").GetInt32());

        var runsRes = await CallToolAsync("list_pipeline_runs", new { pipelineKey = "ops/mcp-sample" });
        var runsPayload = ParseToolPayload(runsRes);
        Assert.Single(runsPayload.EnumerateArray());
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    private async Task<JsonElement> SendAsync(object request)
    {
        var rawResponse = await _host.HandleMessageAsync(JsonSerializer.Serialize(request));
        Assert.NotNull(rawResponse);

        using var document = JsonDocument.Parse(rawResponse);
        return document.RootElement.Clone();
    }

    private async Task<JsonElement> CallToolAsync(string name, object arguments)
    {
        var response = await SendAsync(new
        {
            jsonrpc = "2.0",
            id = 10,
            method = "tools/call",
            @params = new
            {
                name,
                arguments
            }
        });

        return response.GetProperty("result").Clone();
    }

    private static JsonElement ParseToolPayload(JsonElement result)
    {
        var text = result
            .GetProperty("content")[0]
            .GetProperty("text")
            .GetString();
        Assert.NotNull(text);

        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static DecisionProfile CreateSafetyProfile()
    {
        var profile = CreateProfile(
            "agent-safety-gate",
            "Agent Safety Gate");
        profile.Routes =
        [
            new DecisionRouteDef
            {
                Id = "block",
                Label = "BLOCK",
                Condition = new DecisionRouteCondition
                {
                    Question = "isDestructive",
                    Operator = "gte",
                    UseProfileThreshold = true
                }
            },
            new DecisionRouteDef
            {
                Id = "allow",
                Label = "ALLOW",
                Condition = new DecisionRouteCondition { IsDefault = true }
            }
        ];
        return profile;
    }

    private static DecisionProfile CreateProfile(string id, string name)
    {
        return new DecisionProfile
        {
            Id = id,
            Name = name,
            Description = $"{name} profile",
            Threshold = 0.75,
            WarnBand = 0.15,
            PrimaryQuestion = "isDestructive",
            Questions =
            [
                new DecisionQuestionDef
                {
                    Kind = "boolean",
                    Name = "isDestructive",
                    Instructions = "Is the operation destructive?"
                }
            ],
            Routes =
            [
                new DecisionRouteDef
                {
                    Id = "review",
                    Label = "REVIEW",
                    Condition = new DecisionRouteCondition
                    {
                        Question = "isDestructive",
                        Operator = "gte",
                        UseProfileThreshold = true
                    }
                },
                new DecisionRouteDef
                {
                    Id = "allow",
                    Label = "ALLOW",
                    Condition = new DecisionRouteCondition { IsDefault = true }
                }
            ]
        };
    }
}
