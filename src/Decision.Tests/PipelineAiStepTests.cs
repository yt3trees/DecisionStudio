using System.Text.Json;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

/// <summary>The llm and agent post-actions: mock output, live calls through a fake runner, safety rules and the samples.</summary>
public sealed class PipelineAiStepTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "decision-ai-step-tests-" + Guid.NewGuid().ToString("N"));

    public PipelineAiStepTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed class FakeAiRunner : IPipelineAiRunner
    {
        public List<(string Engine, PipelineAiRequest Request)> Calls { get; } = [];
        public Func<PipelineAiRequest, PipelineAiResult> Respond { get; set; } = r => new PipelineAiResult { Success = true, Text = "reply", CostUsd = 0.001 };

        public Task<PipelineAiResult> RunAsync(string engine, PipelineAiRequest request, CancellationToken cancellationToken = default)
        {
            lock (Calls) Calls.Add((engine, request));
            return Task.FromResult(Respond(request));
        }
    }

    private (PipelineExecutionService Service, FakeAiRunner Runner) CreateService()
    {
        var profileStore = new DecisionProfileStore(Path.Combine(_tempDir, "profiles"));
        profileStore.SaveProfile("gate", new DecisionProfile
        {
            Id = "gate",
            Name = "gate",
            PrimaryQuestion = "hasRisk",
            Threshold = 0.75,
            WarnBand = 0.15,
            Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "hasRisk", Instructions = "Is this risky or destructive?" }],
            Routes =
            [
                new DecisionRouteDef { Id = "block", Label = "BLOCK", Color = "danger", Condition = new DecisionRouteCondition { Question = "hasRisk", Operator = "gte", UseProfileThreshold = true } },
                new DecisionRouteDef { Id = "allow", Label = "ALLOW", Color = "success", Condition = new DecisionRouteCondition { IsDefault = true } }
            ]
        });
        var mock = new MockDecisionBackend();
        var runner = new FakeAiRunner();
        var service = new PipelineExecutionService(
            profileStore,
            new DecisionExecutionService(profileStore, mock, mock),
            new PipelineStore(Path.Combine(_tempDir, "pipelines")),
            new PipelineRunStore(Path.Combine(_tempDir, "runs")),
            new ScriptExecutionService(),
            aiRunner: runner);
        return (service, runner);
    }

    private static PipelineDefinition Pipeline(params PipelinePostActionDef[] actions) => new()
    {
        Id = "ai",
        Name = "AI steps",
        ProfileKey = "gate",
        Input = new PipelineInputConfig { SourceType = "script" },
        Preprocess = new PipelinePreprocessConfig
        {
            Enabled = true,
            Engine = "powershell",
            ContextKind = "text",
            ContextTemplate = "{{name}}: {{summary}}",
            Script = """
                @(
                    [PSCustomObject]@{ source = 'a.ps1'; id = 'OP-1'; name = 'Safe Read'; summary = 'Select status safely' },
                    [PSCustomObject]@{ source = 'b.ps1'; id = 'OP-2'; name = 'Dangerous Drop'; summary = 'Delete production database permanently' }
                )
                """
        },
        PostActions = actions.ToList()
    };

    private static PipelinePostActionDef LlmPerItem(string routeId = "block") => new()
    {
        Id = "comment",
        Trigger = "route",
        RouteId = routeId,
        ActionType = "llm",
        ExecutionMode = "per-item",
        Llm = new PipelineLlmConfig
        {
            Prompt = "Route {{_routeLabel}} for {{name}} ({{id}})",
            OutputField = "aiComment",
            MockOutput = "[mock] check {{id}}"
        }
    };

    [Fact]
    public async Task LlmPerItem_InMockMode_WritesOutputFieldOnMatchingRecordsWithoutCallingTheEngine()
    {
        var (service, runner) = CreateService();
        var run = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "ai", Pipeline = Pipeline(LlmPerItem()), Mode = "mock", AutoRunPostActions = true });

        Assert.Null(run.ErrorMessage);
        var blocked = run.Records.Single(r => r.Execution?.Route == "block");
        var allowed = run.Records.Single(r => r.Execution?.Route == "allow");
        Assert.Equal("[mock] check OP-2", blocked.Fields["aiComment"]);
        Assert.False(allowed.Fields.ContainsKey("aiComment"));
        Assert.Contains("aiComment", run.Columns);
        Assert.Empty(runner.Calls);

        var pr = run.PostActionResults.Single(p => p.ActionId == "comment");
        Assert.Equal("ok", pr.Status);
        Assert.Equal("llm", pr.ActionType);
        Assert.Equal("aiComment", pr.OutputField);
        Assert.Equal(1, pr.TargetRecordCount);
    }

    [Fact]
    public async Task LlmPerItem_InLiveMode_RendersPromptPerRecordAndStoresReply()
    {
        var (service, runner) = CreateService();
        runner.Respond = r => new PipelineAiResult { Success = true, Text = "reply to: " + r.Prompt, CostUsd = 0.002 };
        var action = LlmPerItem();
        action.Llm!.Engine = "copilot";
        action.Llm.Model = "gpt-test";
        // Both decision backends are the mock here, so "live" only makes the post-action call the (fake) engine.
        var run = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "ai", Pipeline = Pipeline(action), Mode = "live", AutoRunPostActions = true });
        var res = run.PostActionResults.Single(p => p.ActionId == "comment");
        var records = run.Records;

        var call = Assert.Single(runner.Calls);
        Assert.Equal("copilot", call.Engine);
        Assert.Equal("gpt-test", call.Request.Model);
        Assert.Empty(call.Request.Tools);
        Assert.Equal(1, call.Request.MaxTurns);
        Assert.Contains("for Dangerous Drop (OP-2)", call.Request.Prompt);
        Assert.Contains("BLOCK", call.Request.Prompt);
        Assert.Equal("ok", res.Status);
        Assert.Equal(0.002, res.CostUsd);
        var blocked = records.Single(r => r.Execution?.Route == "block");
        Assert.StartsWith("reply to: Route BLOCK", (string?)blocked.Fields["aiComment"]);
    }

    [Fact]
    public async Task LlmPerItem_FailedCall_MarksResultErrorAndKeepsOtherRecordsUnchanged()
    {
        var (service, runner) = CreateService();
        runner.Respond = _ => new PipelineAiResult { Success = false, Error = "claude CLI not found." };
        var mockRun = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "ai", Pipeline = Pipeline(), Mode = "mock" });

        var (res, records, _) = await service.ExecutePostActionAsync(new PipelinePostActionExecuteRequest
        {
            Action = LlmPerItem(),
            Records = mockRun.Records,
            Mode = "live"
        });

        Assert.Equal("error", res.Status);
        Assert.Contains("claude CLI not found.", res.ErrorMessage);
        Assert.All(records, r => Assert.False(r.Fields.ContainsKey("aiComment")));
    }

    [Fact]
    public async Task LlmBatch_SeesAllRecordsAsJsonAndReturnsOutputText()
    {
        var (service, runner) = CreateService();
        runner.Respond = r => new PipelineAiResult { Success = true, Text = "summary text" };
        var mockRun = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "ai", Pipeline = Pipeline(), Mode = "mock" });
        var action = new PipelinePostActionDef
        {
            Id = "summary",
            Trigger = "complete",
            ActionType = "llm",
            ExecutionMode = "batch",
            Llm = new PipelineLlmConfig { Prompt = "{{_count}} records:\n{{_records}}" }
        };

        var (res, _, _) = await service.ExecutePostActionAsync(new PipelinePostActionExecuteRequest { Action = action, Records = mockRun.Records, Mode = "live" });

        var call = Assert.Single(runner.Calls);
        Assert.Equal("claude", call.Engine);
        Assert.StartsWith("2 records:", call.Request.Prompt);
        using var doc = JsonDocument.Parse(call.Request.Prompt[(call.Request.Prompt.IndexOf('\n') + 1)..]);
        Assert.Equal(2, doc.RootElement.GetArrayLength());
        Assert.Contains("Dangerous Drop", call.Request.Prompt);
        Assert.Equal("summary text", res.OutputText);
        Assert.Null(res.OutputField);
    }

    private PipelinePostActionDef AgentAction(string workDir) => new()
    {
        Id = "report",
        Trigger = "route",
        RouteId = "block",
        ActionType = "agent",
        RequireConfirmation = true,
        TimeoutSec = 600,
        Agent = new PipelineAgentConfig
        {
            Model = "sonnet",
            WorkDirectory = workDir,
            AllowedTools = ["Read", "Glob", "Write(out/**)", "Bash(rm -rf *)", "WebFetch", "mcp__x__y"],
            Task = "Read {{_recordsFile}} ({{_count}}) and write out/report.md",
            MockOutput = "[mock] {{_count}} record(s)"
        }
    };

    [Fact]
    public async Task Agent_WaitsForApprovalThenRunsWithRecordsFileAndOnlySafeTools()
    {
        var (service, runner) = CreateService();
        var workDir = Path.Combine(_tempDir, "workspace");
        runner.Respond = r => new PipelineAiResult { Success = true, Text = "wrote out/report.md", CostUsd = 0.05, Turns = 3, ToolCalls = ["Write ok"] };
        var pipeline = Pipeline(AgentAction(workDir));

        // AllowAutoScripts (what scheduled runs use) covers scripts only: the agent still waits for a person.
        var pending = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "ai", Pipeline = pipeline, Mode = "mock", AutoRunPostActions = true, AllowAutoScripts = true });
        var pr = pending.PostActionResults.Single(p => p.ActionId == "report");
        Assert.Equal("pending_approval", pr.Status);
        Assert.Contains("Write(out/**)", pr.ScriptPreview);
        Assert.Empty(runner.Calls);

        var (res, _, _) = await service.ExecutePostActionAsync(new PipelinePostActionExecuteRequest
        {
            Action = pipeline.PostActions[0],
            Records = pending.Records,
            Mode = "live"
        });

        Assert.Equal("ok", res.Status);
        var call = Assert.Single(runner.Calls);
        Assert.Equal(Path.GetFullPath(workDir), call.Request.WorkDirectory);
        Assert.Equal(["Read", "Glob", "Write"], call.Request.Tools);
        Assert.Equal(["Read", "Glob", "Write(out/**)"], call.Request.AllowedTools);
        Assert.Equal(20, call.Request.MaxTurns);
        Assert.Equal(600, call.Request.TimeoutSec);
        Assert.Contains("unattended", call.Request.SystemPrompt);
        Assert.Matches(@"^Read \.decision-agent/\d{8}-\d{6}-report/records\.json \(1\)", call.Request.Prompt);

        var recordsFile = Path.Combine(res.WorkDirectory!, "records.json");
        Assert.True(File.Exists(recordsFile));
        using var doc = JsonDocument.Parse(File.ReadAllText(recordsFile));
        Assert.Equal("OP-2", doc.RootElement[0].GetProperty("id").GetString());
        Assert.Equal("block", doc.RootElement[0].GetProperty("_route").GetString());
        Assert.Equal("wrote out/report.md", res.OutputText);
        Assert.Equal(0.05, res.CostUsd);
        Assert.Contains(res.Logs, l => l.Contains("Bash(rm -rf *)") && l.Contains("WebFetch"));
        Assert.Contains("tool: Write ok", res.Logs);
    }

    [Fact]
    public async Task Agent_InMockMode_DoesNotStartOrWriteFiles()
    {
        var (service, runner) = CreateService();
        var workDir = Path.Combine(_tempDir, "mock-workspace");
        var pipeline = Pipeline(AgentAction(workDir));
        var mockRun = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "ai", Pipeline = pipeline, Mode = "mock" });

        var (res, _, _) = await service.ExecutePostActionAsync(new PipelinePostActionExecuteRequest { Action = pipeline.PostActions[0], Records = mockRun.Records, Mode = "mock" });

        Assert.Equal("ok", res.Status);
        Assert.Equal("[mock] 1 record(s)", res.OutputText);
        Assert.Empty(runner.Calls);
        Assert.False(Directory.Exists(workDir));
    }

    [Fact]
    public void ValidatePipeline_WarnsAboutIncompleteOrUnsafeAiSteps()
    {
        var (service, _) = CreateService();
        var warnings = service.ValidatePipeline(Pipeline(
            new PipelinePostActionDef { Id = "empty-llm", Trigger = "route", RouteId = "block", ActionType = "llm" },
            new PipelinePostActionDef { Id = "bad-engine", Trigger = "route", RouteId = "block", ActionType = "llm", Llm = new PipelineLlmConfig { Engine = "gemini", Prompt = "x" } },
            new PipelinePostActionDef { Id = "no-dir", Trigger = "route", RouteId = "block", ActionType = "agent", RequireConfirmation = false, ExecutionMode = "per-item", Agent = new PipelineAgentConfig { Task = "x", AllowedTools = ["Bash"] } }));

        Assert.Contains(warnings, w => w.Contains("'empty-llm'") && w.Contains("llm.prompt is empty"));
        Assert.Contains(warnings, w => w.Contains("'bad-engine'") && w.Contains("gemini"));
        Assert.Contains(warnings, w => w.Contains("'no-dir'") && w.Contains("workDirectory is empty"));
        Assert.Contains(warnings, w => w.Contains("'no-dir'") && w.Contains("always runs once"));
        Assert.Contains(warnings, w => w.Contains("'no-dir'") && w.Contains("never allows: Bash"));
        Assert.Contains(warnings, w => w.Contains("'no-dir'") && w.Contains("without asking for confirmation"));

        var clean = AgentAction("ws");
        clean.Agent!.AllowedTools = ["Read", "Glob", "Write(out/**)"];
        Assert.Empty(service.ValidatePipeline(Pipeline(LlmPerItem(), clean)));
    }

    [Fact]
    public void AgentToolRules_MapToEachEngine()
    {
        var (tools, allowed, blocked) = PipelineExecutionService.SplitAgentTools(["Read", " Write(out/**) ", "PowerShell", "mcp__a__b", ""]);
        Assert.Equal(["Read", "Write"], tools);
        Assert.Equal(["Read", "Write(out/**)"], allowed);
        Assert.Equal(["PowerShell", "mcp__a__b"], blocked);

        Assert.Equal("Edit(out/**)", ClaudeCliPipelineAiRunner.ToClaudeRule("Write(out/**)"));
        Assert.Equal("Write", ClaudeCliPipelineAiRunner.ToClaudeRule("Write"));
        var args = ClaudeCliPipelineAiRunner.BuildArguments(new PipelineAiRequest
        {
            Prompt = "p",
            WorkDirectory = _tempDir,
            Tools = ["Read", "Write"],
            AllowedTools = ["Read", "Write(out/**)"],
            MaxTurns = 5,
            Model = "haiku"
        });
        Assert.Contains("--restricted", args);
        Assert.Contains("--strict-mcp-config", args);
        Assert.Equal("dontAsk", args[args.ToList().IndexOf("--permission-mode") + 1]);
        Assert.Equal("Read,Write", args[args.ToList().IndexOf("--tools") + 1]);
        Assert.Equal("Read,Edit(out/**)", args[args.ToList().IndexOf("--allowedTools") + 1]);
        Assert.Equal("5", args[args.ToList().IndexOf("--max-turns") + 1]);
        var plain = ClaudeCliPipelineAiRunner.BuildArguments(new PipelineAiRequest { Prompt = "p", WorkDirectory = _tempDir });
        Assert.Equal("", plain[plain.ToList().IndexOf("--tools") + 1]);
        Assert.DoesNotContain("--allowedTools", plain);

        var (cTools, writes, ignored) = CopilotPipelineAiRunner.MapRules(["Read", "Grep", "Write(out/**)", "Bash"]);
        Assert.Equal(["view", "grep", "create", "edit", "apply_patch", "str_replace_editor"], cTools);
        Assert.Equal(["out/**"], writes);
        Assert.Equal(["Bash"], ignored);
    }

    [Fact]
    public void CopilotPathCheck_StaysInsideWorkDirectoryAndPatterns()
    {
        var root = Path.Combine(_tempDir, "ws");
        Assert.True(CopilotPipelineAiRunner.IsAllowedPath(root, Path.Combine(root, "policy", "a.md"), null));
        Assert.True(CopilotPipelineAiRunner.IsAllowedPath(root, "records.json", null));
        Assert.False(CopilotPipelineAiRunner.IsAllowedPath(root, Path.Combine(_tempDir, "other", "a.md"), null));
        Assert.False(CopilotPipelineAiRunner.IsAllowedPath(root, Path.Combine(root, "..", "ws-evil", "a.md"), null));
        Assert.False(CopilotPipelineAiRunner.IsAllowedPath(root, null, null));

        string[] outOnly = ["out/**"];
        Assert.True(CopilotPipelineAiRunner.IsAllowedPath(root, Path.Combine(root, "out", "report.md"), outOnly));
        Assert.True(CopilotPipelineAiRunner.IsAllowedPath(root, Path.Combine(root, "out", "sub", "x.txt"), outOnly));
        Assert.False(CopilotPipelineAiRunner.IsAllowedPath(root, Path.Combine(root, "root.txt"), outOnly));
        Assert.False(CopilotPipelineAiRunner.IsAllowedPath(root, Path.Combine(root, "policy", "a.md"), outOnly));
        Assert.True(CopilotPipelineAiRunner.IsAllowedPath(root, Path.Combine(root, "notes", "a.md"), ["notes/*.md"]));
        Assert.False(CopilotPipelineAiRunner.IsAllowedPath(root, Path.Combine(root, "notes", "deep", "a.md"), ["notes/*.md"]));
    }

    [Fact]
    public void ClaudeResultParsing_ReadsTextCostAndDenials()
    {
        var ok = ClaudeCliPipelineAiRunner.Parse(
            """{"type":"result","subtype":"success","is_error":false,"result":" Apple ","total_cost_usd":0.0012,"num_turns":1,"session_id":"s1","permission_denials":[{"tool_name":"Write"}]}""",
            string.Empty, 0, 42);
        Assert.True(ok.Success);
        Assert.Equal("Apple", ok.Text);
        Assert.Equal(0.0012, ok.CostUsd);
        Assert.Equal(1, ok.Turns);
        Assert.Equal(["Write"], ok.PermissionDenials);

        var maxTurns = ClaudeCliPipelineAiRunner.Parse("""{"type":"result","subtype":"error_max_turns","is_error":true,"num_turns":21}""", string.Empty, 1, 5);
        Assert.False(maxTurns.Success);
        Assert.Contains("error_max_turns", maxTurns.Error);

        var none = ClaudeCliPipelineAiRunner.Parse(string.Empty, "Not logged in", 1, 5);
        Assert.False(none.Success);
        Assert.Contains("Not logged in", none.Error);
    }

    [Theory]
    [InlineData("llm-review-comment-sample")]
    [InlineData("agent-blocked-report-sample")]
    public async Task AiSamplePipelines_ValidateCleanlyAndRunInMockMode(string id)
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var profileStore = new DecisionProfileStore(Path.Combine(repoRoot, "profiles"));
        var pipelineStore = new PipelineStore(Path.Combine(repoRoot, "pipelines"));
        var mock = new MockDecisionBackend();
        var runner = new FakeAiRunner();
        var service = new PipelineExecutionService(
            profileStore,
            new DecisionExecutionService(profileStore, mock, mock),
            pipelineStore,
            new PipelineRunStore(Path.Combine(_tempDir, "sample-runs")),
            new ScriptExecutionService(),
            aiRunner: runner);

        var doc = pipelineStore.GetPipeline($"Sample/ai/{id}");
        Assert.NotNull(doc);
        Assert.Empty(service.ValidatePipeline(doc!.Pipeline));

        var run = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = doc.PipelineKey, Mode = "mock", AutoRunPostActions = true });

        Assert.Null(run.ErrorMessage);
        Assert.Equal(6, run.TotalRecords);
        Assert.Equal(0, run.ErrorCount);
        Assert.Empty(runner.Calls);
        Assert.All(run.PostActionResults, p => Assert.NotEqual("error", p.Status));
        if (id.StartsWith("llm"))
        {
            Assert.Equal("ok", run.PostActionResults.Single(p => p.ActionId == "batch-summary").Status);
            Assert.Contains(run.Records, r => r.Fields.ContainsKey("reviewComment") || r.Fields.ContainsKey("saferAlternative"));
        }
        else
        {
            var report = run.PostActionResults.Single(p => p.ActionId == "blocked-report");
            Assert.True(report.Status is "pending_approval" or "skipped", report.Status);
        }
    }
}
