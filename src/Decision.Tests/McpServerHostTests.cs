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

        Assert.Equal(20, names.Count);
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
        Assert.Equal("block", item.GetProperty("result").GetProperty("route").GetString());
        Assert.False(item.TryGetProperty("contextPreview", out _));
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
        Assert.False(filteredProfiles[0].TryGetProperty("questions", out _));

        var full = ParseToolPayload(await CallToolAsync("list_decision_profiles", new { folder = "security", detail = "full" }));
        Assert.Equal("security", full[0].GetProperty("folder").GetString());
        Assert.Equal("isDestructive", full[0].GetProperty("questions")[0].GetProperty("Name").GetString());

        var contract = ParseToolPayload(await CallToolAsync("get_decision_profile", new { profileKey = "security/agent-safety-gate", view = "contract" }));
        Assert.Equal("block", contract.GetProperty("routes")[0].GetProperty("id").GetString());
        Assert.False(contract.TryGetProperty("testSuite", out _));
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

    private async Task SaveFolderPipelineAsync(string pattern = "*.txt;*.json")
    {
        var usual = Path.Combine(_tempDirectory, "usual");
        Directory.CreateDirectory(usual);
        File.WriteAllText(Path.Combine(usual, "usual.txt"), "Select the usual rows.");
        var save = await CallToolAsync("save_decision_pipeline", new
        {
            pipelineKey = "ops/inbox",
            pipeline = new
            {
                id = "inbox", name = "Inbox", profileKey = "security/agent-safety-gate",
                input = new { sourceType = "folder", folderPath = usual, searchPattern = pattern, contentContains = "usual" },
                postActions = new[] { new { id = "report", trigger = "complete", actionType = "script", scriptEngine = "powershell", script = "'done'", requireConfirmation = true } }
            }
        });
        Assert.False(save.GetProperty("isError").GetBoolean(), save.ToString());
    }

    [Fact]
    public async Task RunPipeline_ReadsHandedOverFilesAndText_WithoutChangingTheDefinition()
    {
        await SaveFolderPipelineAsync();
        await CallToolAsync("save_decision_profile", new { profileKey = "security/agent-safety-gate", edits = new[] { new { path = "profile.routes[id=block].agentAction", value = "stop" } } });
        var before = ParseToolPayload(await CallToolAsync("get_decision_pipeline", new { pipelineKey = "ops/inbox" })).ToString();
        var file = Path.Combine(_tempDirectory, "mine.txt");
        File.WriteAllText(file, "Delete production data permanently.");

        // The bare id works too; the run belongs to the full key.
        var run = ParseToolPayload(await CallToolAsync("run_decision_pipeline", new { pipelineKey = "inbox", inputFiles = new[] { file }, inputText = "Read the docs.", mode = "mock" }));
        Assert.Equal("ops/inbox", run.GetProperty("pipelineKey").GetString());
        Assert.True(run.GetProperty("oneOff").GetBoolean());
        Assert.Equal(2, run.GetProperty("processedCount").GetInt32());
        // The record to stop comes first.
        var first = run.GetProperty("records")[0];
        Assert.Equal("mine.txt", first.GetProperty("source").GetString());
        Assert.Equal("block", first.GetProperty("result").GetProperty("route").GetString());
        Assert.False(first.TryGetProperty("fields", out _));
        Assert.Equal("pending_approval", run.GetProperty("postActions")[0].GetProperty("status").GetString());
        Assert.Contains("pending_approval", run.GetProperty("hints").ToString());

        var runId = run.GetProperty("runId").GetString();
        var again = ParseToolPayload(await CallToolAsync("list_pipeline_runs", new { runId, resultLimit = 1 }));
        Assert.Equal(1, again.GetProperty("records").GetArrayLength());
        Assert.Equal(1, again.GetProperty("omittedRecords").GetInt32());
        var record = ParseToolPayload(await CallToolAsync("list_pipeline_runs", new { runId, recordId = first.GetProperty("recordId").GetString() }));
        Assert.Contains("Delete production", record.GetProperty("contextText").GetString());
        Assert.True((await CallToolAsync("list_pipeline_runs", new { runId, recordId = "nope" })).GetProperty("isError").GetBoolean());

        Assert.Equal(before, ParseToolPayload(await CallToolAsync("get_decision_pipeline", new { pipelineKey = "ops/inbox" })).ToString());
        var versions = ParseToolPayload(await CallToolAsync("list_definition_versions", new { kind = "pipeline", key = "ops/inbox" }));
        Assert.DoesNotContain("draft", versions.ToString());

        // Without handed-over input the saved folder is read.
        var usual = ParseToolPayload(await CallToolAsync("run_decision_pipeline", new { pipelineKey = "ops/inbox", mode = "mock" }));
        Assert.Equal("usual.txt", Assert.Single(usual.GetProperty("records").EnumerateArray()).GetProperty("source").GetString());
        Assert.False(usual.TryGetProperty("oneOff", out _));
    }

    [Fact]
    public async Task RunPipeline_TrialJudgesThreeSpreadRecordsAndRunsNoSteps()
    {
        await SaveFolderPipelineAsync();
        var folder = Path.Combine(_tempDirectory, "many");
        Directory.CreateDirectory(folder);
        for (var i = 1; i <= 7; i++) File.WriteAllText(Path.Combine(folder, $"f{i}.txt"), $"Read page {i}.");
        File.WriteAllText(Path.Combine(folder, "other.png"), "x");

        var run = ParseToolPayload(await CallToolAsync("run_decision_pipeline", new { pipelineKey = "ops/inbox", inputFiles = new[] { folder }, trial = true, mode = "mock" }));
        Assert.True(run.GetProperty("trial").GetBoolean());
        Assert.Equal(["f1.txt", "f4.txt", "f7.txt"], run.GetProperty("records").EnumerateArray().Select(r => r.GetProperty("source").GetString()!).Order());
        Assert.False(run.TryGetProperty("postActions", out _));

        var preview = ParseToolPayload(await CallToolAsync("run_decision_pipeline", new { pipelineKey = "ops/inbox", inputFiles = new[] { folder }, dryRun = true }));
        Assert.Equal(7, preview.GetProperty("totalRecords").GetInt32());
        Assert.StartsWith("Read page", preview.GetProperty("records")[0].GetProperty("preview").GetString());
        Assert.False(preview.TryGetProperty("runId", out _));
    }

    [Fact]
    public async Task RunPipeline_RejectsInputItCannotRead_InsteadOfRunningTheSavedInput()
    {
        await SaveFolderPipelineAsync();
        var png = Path.Combine(_tempDirectory, "a.png");
        File.WriteAllText(png, "x");
        async Task<string> Error(object args)
        {
            var result = await CallToolAsync("run_decision_pipeline", args);
            Assert.True(result.GetProperty("isError").GetBoolean());
            return result.GetProperty("content")[0].GetProperty("text").GetString()!;
        }

        Assert.Contains("a.png", await Error(new { pipelineKey = "ops/inbox", inputFiles = new[] { png } }));
        Assert.Contains("absolute path", await Error(new { pipelineKey = "ops/inbox", inputFiles = new[] { "a.txt" } }));
        Assert.Contains("not found", await Error(new { pipelineKey = "ops/inbox", inputFiles = new[] { Path.Combine(_tempDirectory, "gone.txt") } }));
        Assert.Contains("empty", await Error(new { pipelineKey = "ops/inbox", inputFiles = Array.Empty<string>() }));
        Assert.Contains("empty", await Error(new { pipelineKey = "ops/inbox", inputText = " " }));
        Assert.Empty(ParseToolPayload(await CallToolAsync("list_pipeline_runs", new { })).EnumerateArray());

        await CallToolAsync("save_decision_pipeline", new { pipelineKey = "ops/inbox", edits = new[] { new { path = "input.sourceType", value = "script" } } });
        Assert.Contains("saved input", await Error(new { pipelineKey = "ops/inbox", inputText = "x" }));
    }

    [Fact]
    public async Task Save_AcceptsEditsAndKeepsWhatTheyDoNotName()
    {
        await CallToolAsync("save_decision_profile", new
        {
            profileKey = "security/agent-safety-gate", profile = CreateSafetyProfile(),
            testSuite = new { cases = new[] { new { id = "TC-01", name = "n", contextText = "Delete it", expectedRoute = "block" } } }
        });
        var saved = await CallToolAsync("save_decision_profile", new { profileKey = "agent-safety-gate", edits = new object[] { new { path = "profile.threshold", value = 0.9 } } });
        Assert.False(saved.GetProperty("isError").GetBoolean(), saved.ToString());
        Assert.Equal("security/agent-safety-gate", ParseToolPayload(saved).GetProperty("profileKey").GetString());
        async Task<JsonElement> Load() => ParseToolPayload(await CallToolAsync("get_decision_profile", new { profileKey = "security/agent-safety-gate" }));
        Assert.Equal(0.9, (await Load()).GetProperty("profile").GetProperty("threshold").GetDouble());
        Assert.Equal(1, (await Load()).GetProperty("testSuite").GetProperty("cases").GetArrayLength());

        await CallToolAsync("save_decision_profile", new
        {
            profileKey = "security/agent-safety-gate",
            edits = new object[] { new { path = "testSuite.cases[+]", value = new { id = "TC-02", name = "m", contextText = "Read it", expectedRoute = "allow" } } }
        });
        Assert.Equal(2, (await Load()).GetProperty("testSuite").GetProperty("cases").GetArrayLength());

        // One bad edit rejects them all.
        var bad = await CallToolAsync("save_decision_profile", new
        {
            profileKey = "security/agent-safety-gate",
            edits = new object[] { new { path = "profile.threshold", value = 0.1 }, new { path = "profile.routes[id=gone].label", value = "x" } }
        });
        Assert.True(bad.GetProperty("isError").GetBoolean());
        Assert.Contains("Nothing was saved", bad.ToString());
        Assert.Equal(0.9, (await Load()).GetProperty("profile").GetProperty("threshold").GetDouble());
        Assert.True((await CallToolAsync("save_decision_profile", new { profileKey = "x/new", edits = new[] { new { path = "profile.threshold", value = 0.1 } } })).GetProperty("isError").GetBoolean());
        Assert.True((await CallToolAsync("save_decision_profile", new { profileKey = "security/agent-safety-gate", profile = CreateSafetyProfile(), edits = Array.Empty<object>() })).GetProperty("isError").GetBoolean());

        await SaveFolderPipelineAsync();
        await CallToolAsync("save_decision_pipeline", new { pipelineKey = "ops/inbox", edits = new[] { new { path = "postActions[id=report].script", oldText = "done", newText = "finished" } } });
        var pipeline = ParseToolPayload(await CallToolAsync("get_decision_pipeline", new { pipelineKey = "ops/inbox" })).GetProperty("pipeline");
        Assert.Equal("'finished'", pipeline.GetProperty("postActions")[0].GetProperty("script").GetString());
        Assert.Equal("Inbox", pipeline.GetProperty("name").GetString());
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

    [Fact]
    public async Task CheckScriptDependencies_IncludesBranchPostActionScripts()
    {
        var profilesDir = Path.Combine(_tempDirectory, "branch-profiles");
        var pipelinesDir = Path.Combine(_tempDirectory, "branch-pipelines");
        var store = new DecisionProfileStore(profilesDir);
        var pipelines = new PipelineStore(pipelinesDir);
        pipelines.SavePipeline("ops/branched", new PipelineDefinition
        {
            Id = "branched",
            Name = "Branched",
            Input = new PipelineInputConfig { SourceType = "files" },
            Branches =
            [
                new PipelineBranchDef
                {
                    Id = "b1",
                    Label = "Branch 1",
                    ProfileKey = "security/agent-safety-gate",
                    PostActions =
                    [
                        new PipelinePostActionDef
                        {
                            Id = "branch-py",
                            ActionType = "script",
                            ScriptEngine = "python",
                            Script = "import json\nprint('ok')"
                        }
                    ]
                }
            ]
        });

        var host = new McpServerHost(
            store,
            new DecisionExecutionService(store, new MockDecisionBackend(), new MockDecisionBackend()),
            defaultMode: "mock",
            pipelineStore: pipelines);

        var line = await host.HandleMessageAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 42,
            method = "tools/call",
            @params = new
            {
                name = "check_script_dependencies",
                arguments = new { pipelineKey = "ops/branched" }
            }
        }));
        Assert.NotNull(line);
        using var doc = JsonDocument.Parse(line!);
        var text = doc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.Contains("branches/b1/postActions/branch-py", text);
    }

    [Fact]
    public async Task ExternalMcp_RestrictsPathsToWorkspace_AndRequiresOptInForAllowScripts()
    {
        var outside = Path.Combine(Path.GetTempPath(), "decision-mcp-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var outsideFile = Path.Combine(outside, "secret.txt");
            File.WriteAllText(outsideFile, "top secret");

            // 1. run_decision_folder rejects outside folder
            var folderErr = await CallToolAsync("run_decision_folder", new
            {
                profileKey = "security/agent-safety-gate",
                folderPath = outside,
                dryRun = true,
                mode = "mock"
            });
            Assert.True(folderErr.GetProperty("isError").GetBoolean());
            Assert.Contains("outside the allowed MCP workspace", folderErr.ToString(), StringComparison.OrdinalIgnoreCase);

            // 2. save_decision_pipeline rejects outside input.folderPath and dangerous env vars
            var saveOutside = await CallToolAsync("save_decision_pipeline", new
            {
                pipelineKey = "ops/outside",
                pipeline = new
                {
                    id = "outside",
                    name = "Outside",
                    profileKey = "security/agent-safety-gate",
                    input = new { sourceType = "folder", folderPath = outside }
                }
            });
            Assert.True(saveOutside.GetProperty("isError").GetBoolean());

            var saveBadEnv = await CallToolAsync("save_decision_pipeline", new
            {
                pipelineKey = "ops/badenv",
                pipeline = new
                {
                    id = "badenv",
                    name = "Bad Env",
                    profileKey = "security/agent-safety-gate",
                    env = new[] { new { name = "DYLD_INSERT_LIBRARIES", value = "/tmp/evil.dylib" } }
                }
            });
            Assert.True(saveBadEnv.GetProperty("isError").GetBoolean());

            // 3. run_decision_pipeline rejects allowScripts=true by default and rejects outside inputFiles
            await SaveFolderPipelineAsync();
            var scriptDenied = await CallToolAsync("run_decision_pipeline", new
            {
                pipelineKey = "ops/inbox",
                allowScripts = true,
                mode = "mock"
            });
            Assert.True(scriptDenied.GetProperty("isError").GetBoolean());
            Assert.Contains("allowScripts=true is disabled", scriptDenied.ToString(), StringComparison.OrdinalIgnoreCase);

            var outsideInputErr = await CallToolAsync("run_decision_pipeline", new
            {
                pipelineKey = "ops/inbox",
                inputFiles = new[] { outsideFile },
                mode = "mock"
            });
            Assert.True(outsideInputErr.GetProperty("isError").GetBoolean());
            Assert.Contains("outside the allowed MCP workspace", outsideInputErr.ToString(), StringComparison.OrdinalIgnoreCase);

            // 4. export_pipeline_portable rejects outside outputDirectory
            var exportErr = await CallToolAsync("export_pipeline_portable", new
            {
                pipelineKey = "ops/inbox",
                outputDirectory = outside,
                definitionsOnly = true
            });
            Assert.True(exportErr.GetProperty("isError").GetBoolean());
            Assert.Contains("outside the allowed MCP workspace", exportErr.ToString(), StringComparison.OrdinalIgnoreCase);

            // 5. Explicit opt-in allows the extra root and allowScripts
            var store = new DecisionProfileStore(_tempDirectory);
            var backend = new MockDecisionBackend();
            var exec = new DecisionExecutionService(store, backend, backend);
            var optedIn = new McpServerHost(
                store,
                exec,
                defaultMode: "mock",
                allowedRoots: [outside],
                allowScripts: true);
            var req = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 99,
                method = "tools/call",
                @params = new
                {
                    name = "run_decision_folder",
                    arguments = new { profileKey = "security/agent-safety-gate", folderPath = outside, dryRun = true, mode = "mock" }
                }
            });
            var resp = JsonDocument.Parse((await optedIn.HandleMessageAsync(req))!).RootElement.GetProperty("result");
            Assert.False(resp.GetProperty("isError").GetBoolean());

            var optInRun = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 100,
                method = "tools/call",
                @params = new
                {
                    name = "run_decision_pipeline",
                    arguments = new { pipelineKey = "ops/inbox", allowScripts = true, dryRun = true, mode = "mock" }
                }
            });
            var optInRunResp = JsonDocument.Parse((await optedIn.HandleMessageAsync(optInRun))!).RootElement.GetProperty("result");
            Assert.False(optInRunResp.GetProperty("isError").GetBoolean());
        }
        finally
        {
            try { if (Directory.Exists(outside)) Directory.Delete(outside, recursive: true); } catch { }
        }
    }
}
