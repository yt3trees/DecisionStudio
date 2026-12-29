using System.Text.Json;
using System.Text.Json.Nodes;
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
        Assert.Equal(["aiComment"], pr.RecordFields);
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
        // The tool list as written, plus write access to this run's results.json only.
        Assert.Equal(["Read", "Glob", "Write(out/**)"], call.Request.AllowedTools.Take(3));
        Assert.Matches(@"^Write\(\.decision-agent/\d{8}-\d{6}-report/results\.json\)$", Assert.Single(call.Request.AllowedTools.Skip(3)));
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

        var (cTools, reads, writes, ignored) = CopilotPipelineAiRunner.MapRules(["Read", "Grep", "Write(out/**)", "Bash"]);
        Assert.Equal(["view", "grep", "create", "edit", "apply_patch", "str_replace_editor"], cTools);
        Assert.Equal(["**"], reads);
        Assert.Equal(["out/**"], writes);
        Assert.Equal(["Bash"], ignored);

        var (scopedTools, scopedReads, scopedWrites, _) = CopilotPipelineAiRunner.MapRules(["Read(public/**)", "Write(out/**)"]);
        Assert.Equal(["view", "create", "edit", "apply_patch", "str_replace_editor"], scopedTools);
        Assert.Equal(["public/**"], scopedReads);
        Assert.Equal(["out/**"], scopedWrites);

        var (_, noReads, onlyWrites, _) = CopilotPipelineAiRunner.MapRules(["Write(out/**)"]);
        Assert.Empty(noReads);
        Assert.Equal(["out/**"], onlyWrites);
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
    public void CopilotReadAndWritePermissions_RespectPatternsAndRejectMissingReadRule()
    {
        var root = Path.Combine(_tempDir, "ws-perms");
        Directory.CreateDirectory(Path.Combine(root, "public"));
        Directory.CreateDirectory(Path.Combine(root, "out"));

        // Read(public/**) only permits reading under public/**, not other files in workDirectory.
        var (_, readPatterns, writePatterns, _) = CopilotPipelineAiRunner.MapRules(["Read(public/**)", "Write(out/**)"]);
        Assert.True(CopilotPipelineAiRunner.IsReadAllowed(root, Path.Combine(root, "public", "doc.md"), readPatterns));
        Assert.True(CopilotPipelineAiRunner.IsReadAllowed(root, Path.Combine(root, "public", "sub", "doc.md"), readPatterns));
        Assert.False(CopilotPipelineAiRunner.IsReadAllowed(root, Path.Combine(root, "secret.txt"), readPatterns));
        Assert.False(CopilotPipelineAiRunner.IsReadAllowed(root, Path.Combine(root, "out", "report.md"), readPatterns));
        Assert.True(CopilotPipelineAiRunner.IsWriteAllowed(root, Path.Combine(root, "out", "report.md"), writePatterns));
        Assert.False(CopilotPipelineAiRunner.IsWriteAllowed(root, Path.Combine(root, "public", "doc.md"), writePatterns));

        // Without any Read rule (only Write), all reads are denied.
        var (_, emptyReads, onlyWrites, _) = CopilotPipelineAiRunner.MapRules(["Write(out/**)"]);
        Assert.False(CopilotPipelineAiRunner.IsReadAllowed(root, Path.Combine(root, "out", "report.md"), emptyReads));
        Assert.False(CopilotPipelineAiRunner.IsReadAllowed(root, Path.Combine(root, "secret.txt"), emptyReads));
        Assert.True(CopilotPipelineAiRunner.IsWriteAllowed(root, Path.Combine(root, "out", "report.md"), onlyWrites));
    }

    [Fact]
    public void CopilotPathCheck_RejectsSymlinksAndLinkTraversalForReadAndWrite()
    {
        var root = Path.Combine(_tempDir, "ws-links");
        var outside = Path.Combine(_tempDir, "outside-secret");
        Directory.CreateDirectory(Path.Combine(root, "public"));
        Directory.CreateDirectory(Path.Combine(root, "out"));
        Directory.CreateDirectory(outside);

        var outsideFile = Path.Combine(outside, "secret.txt");
        File.WriteAllText(outsideFile, "top-secret");
        var insideSecret = Path.Combine(root, "secret.txt");
        File.WriteAllText(insideSecret, "inside-secret");

        var fileLink = Path.Combine(root, "public", "leak.txt");
        var dirLink = Path.Combine(root, "public", "extdir");
        var outDirLink = Path.Combine(root, "out", "extout");
        var danglingWriteLink = Path.Combine(root, "out", "dangling.txt");
        var internalBypassLink = Path.Combine(root, "public", "bypass.txt");

        try
        {
            File.CreateSymbolicLink(fileLink, outsideFile);
            Directory.CreateSymbolicLink(dirLink, outside);
            Directory.CreateSymbolicLink(outDirLink, outside);
            File.CreateSymbolicLink(danglingWriteLink, Path.Combine(outside, "new-evil.txt"));
            File.CreateSymbolicLink(internalBypassLink, insideSecret);
        }
        catch (UnauthorizedAccessException)
        {
            // Windows without Developer Mode / SeCreateSymbolicLinkPrivilege.
            return;
        }

        // File symlink escaping root is blocked for read (even with ** or public/**).
        Assert.False(CopilotPipelineAiRunner.IsReadAllowed(root, fileLink, ["**"]));
        Assert.False(CopilotPipelineAiRunner.IsReadAllowed(root, fileLink, ["public/**"]));

        // Directory symlink escaping root is blocked for read and write (existing and non-existent children).
        Assert.False(CopilotPipelineAiRunner.IsReadAllowed(root, Path.Combine(dirLink, "secret.txt"), ["public/**"]));
        Assert.False(CopilotPipelineAiRunner.IsWriteAllowed(root, Path.Combine(outDirLink, "pwn.txt"), ["out/**"]));
        Assert.False(CopilotPipelineAiRunner.IsWriteAllowed(root, Path.Combine(outDirLink, "nested", "pwn.txt"), ["out/**"]));

        // Dangling file symlink pointing outside root is blocked for write.
        Assert.False(CopilotPipelineAiRunner.IsWriteAllowed(root, danglingWriteLink, ["out/**"]));

        // Internal symlink inside public/** pointing to root/secret.txt cannot bypass Read(public/**).
        Assert.False(CopilotPipelineAiRunner.IsReadAllowed(root, internalBypassLink, ["public/**"]));

        // Traversal through a symlinked directory followed by ".." is also blocked.
        Assert.False(CopilotPipelineAiRunner.IsReadAllowed(root, Path.Combine(dirLink, "..", "outside-secret", "secret.txt"), ["**"]));

        // Regular non-symlink paths inside root (including not-yet-created subdirectories for write) remain allowed.
        Assert.True(CopilotPipelineAiRunner.IsReadAllowed(root, Path.Combine(root, "public", "ok.txt"), ["public/**"]));
        Assert.True(CopilotPipelineAiRunner.IsWriteAllowed(root, Path.Combine(root, "out", "new-dir", "report.md"), ["out/**"]));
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

    private static JsonObject Schema(string json) => (JsonObject)JsonNode.Parse(json)!;

    private const string VerdictSchema = """{"type":"object","required":["severity","comment"],"properties":{"severity":{"type":"string","enum":["low","high"]},"comment":{"type":"string"},"score":{"type":"integer"}},"additionalProperties":false}""";

    [Fact]
    public async Task LlmPerItem_WithOutputSchema_SendsTheSchemaAndSpreadsTheAnswerIntoFields()
    {
        var (service, runner) = CreateService();
        runner.Respond = r => new PipelineAiResult { Success = true, Text = "ignored", StructuredJson = """{"severity":"high","comment":"stop","score":3}""" };
        var action = LlmPerItem();
        action.Llm!.OutputField = null;
        action.Llm.OutputSchema = Schema(VerdictSchema);
        var run = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "ai", Pipeline = Pipeline(action), Mode = "live", AutoRunPostActions = true });

        var call = Assert.Single(runner.Calls);
        Assert.Equal(JsonNode.Parse(VerdictSchema)!.ToJsonString(), call.Request.OutputSchema);
        Assert.True(call.Request.MaxTurns >= 2, "Claude Code answers --json-schema through an extra turn");
        var blocked = run.Records.Single(r => r.Execution?.Route == "block");
        Assert.Equal("high", blocked.Fields["severity"]);
        Assert.Equal("stop", blocked.Fields["comment"]);
        Assert.Equal(3L, blocked.Fields["score"]);
        Assert.False(blocked.Fields.ContainsKey("llmOutput"), "with a schema and no outputField only the properties are written");
        Assert.Contains("severity", run.Columns);
        Assert.Equal("ok", run.PostActionResults.Single().Status);
    }

    [Fact]
    public async Task LlmPerItem_AnswerThatBreaksTheSchema_IsAnError_AndCopilotTextJsonIsAccepted()
    {
        var (service, runner) = CreateService();
        runner.Respond = r => new PipelineAiResult { Success = true, Text = """{"severity":"medium","comment":"x"}""" };
        var action = LlmPerItem();
        action.Llm!.OutputSchema = Schema(VerdictSchema);
        var bad = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "ai", Pipeline = Pipeline(action), Mode = "live", AutoRunPostActions = true });
        var pr = bad.PostActionResults.Single();
        Assert.Equal("error", pr.Status);
        Assert.Contains("output schema", pr.ErrorMessage);

        // No structured_output (Copilot): the JSON inside the reply text is used.
        runner.Respond = r => new PipelineAiResult { Success = true, Text = "Here you go:\n```json\n{\"severity\":\"low\",\"comment\":\"fine\"}\n```" };
        var ok = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "ai", Pipeline = Pipeline(action), Mode = "live", AutoRunPostActions = true });
        var blocked = ok.Records.Single(r => r.Execution?.Route == "block");
        Assert.Equal("low", blocked.Fields["severity"]);
        Assert.Equal("""{"severity":"low","comment":"fine"}""", blocked.Fields["aiComment"]);
    }

    [Fact]
    public async Task LlmPerItem_WithSchemaInMockMode_FillsPlaceholderFieldsOfTheDeclaredShape()
    {
        var (service, runner) = CreateService();
        var action = LlmPerItem();
        action.Llm!.MockOutput = null;
        action.Llm.OutputField = null;
        action.Llm.OutputSchema = Schema(VerdictSchema);
        var run = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "ai", Pipeline = Pipeline(action), Mode = "mock", AutoRunPostActions = true });
        var blocked = run.Records.Single(r => r.Execution?.Route == "block");
        Assert.Equal("low", blocked.Fields["severity"]);
        Assert.Equal("[mock] comment", blocked.Fields["comment"]);
        Assert.Equal(0L, blocked.Fields["score"]);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Agent_FinalReplyGoesToOutputField_SchemaFieldsToEveryRecord_AndResultsJsonPerRecord()
    {
        var (service, runner) = CreateService();
        var workDir = Path.Combine(_tempDir, "workspace");
        var action = AgentAction(workDir);
        action.Agent!.OutputSchema = Schema("""{"type":"object","properties":{"reportPath":{"type":"string"}},"required":["reportPath"]}""");
        runner.Respond = r =>
        {
            // The agent writes per-record results where the system prompt tells it to.
            var rel = System.Text.RegularExpressions.Regex.Match(r.SystemPrompt!, @"write (\S+results\.json)").Groups[1].Value;
            File.WriteAllText(Path.Combine(r.WorkDirectory, rel), """[{"_recordId":"__ID__","policy":"P-2","fixed":true},{"_recordId":"nope","policy":"x"}]""".Replace("__ID__", RecordIdFromRecordsFile(r.WorkDirectory, rel)));
            return new PipelineAiResult { Success = true, Text = "done", StructuredJson = """{"reportPath":"out/report.md"}""" };
        };
        var pending = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "ai", Pipeline = Pipeline(action), Mode = "mock", AutoRunPostActions = true });
        var (res, _, _) = await service.ExecutePostActionAsync(new PipelinePostActionExecuteRequest { Action = action, Records = pending.Records, Mode = "live" });

        Assert.Equal("ok", res.Status);
        Assert.Equal("agentOutput", res.OutputField);
        Assert.Contains(res.Logs, l => l.Contains("results.json merged into 1 record"));
        Assert.Equal(["policy", "fixed"], res.RecordFields); // Not what every record gets: agentOutput and reportPath.
        var blocked = pending.Records.Single(r => r.Execution?.Route == "block");
        Assert.Equal("""{"reportPath":"out/report.md"}""", blocked.Fields["agentOutput"]);
        Assert.Equal("out/report.md", blocked.Fields["reportPath"]);
        Assert.Equal("P-2", blocked.Fields["policy"]);
        Assert.Equal(true, blocked.Fields["fixed"]);
    }

    private static string RecordIdFromRecordsFile(string workDir, string resultsRel)
    {
        var recordsFile = Path.Combine(workDir, Path.GetDirectoryName(resultsRel)!, "records.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(recordsFile));
        return doc.RootElement[0].GetProperty("_recordId").GetString()!;
    }

    [Fact]
    public async Task Agent_InMockMode_WritesMockTextToOutputField_SoNestedStepsCanUseIt()
    {
        var (service, _) = CreateService();
        var action = AgentAction(Path.Combine(_tempDir, "ws"));
        action.RequireConfirmation = false;
        action.Agent!.OutputField = "report";
        var run = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "ai", Pipeline = Pipeline(action), Mode = "mock", AutoRunPostActions = true });
        var blocked = run.Records.Single(r => r.Execution?.Route == "block");
        Assert.Equal("[mock] 1 record(s)", blocked.Fields["report"]);
        Assert.Contains("report", run.Columns);
    }

    [Fact]
    public void CopilotPathCheck_KeepsTheDotOfHiddenFolders()
    {
        var root = Path.Combine(_tempDir, "ws");
        var results = ".decision-agent/20261220-120000-report/results.json";
        Assert.True(CopilotPipelineAiRunner.IsAllowedPath(root, Path.Combine(root, ".decision-agent", "20261220-120000-report", "results.json"), [results]));
        Assert.False(CopilotPipelineAiRunner.IsAllowedPath(root, Path.Combine(root, "decision-agent", "20261220-120000-report", "results.json"), [results]));
        Assert.True(CopilotPipelineAiRunner.IsAllowedPath(root, Path.Combine(root, "out", "a.md"), ["./out/**"]));
    }

    [Fact]
    public async Task CopilotTurnCoordinator_PassesTimeoutTokenAndDoesNotHangOnTimeoutBetweenRounds()
    {
        var coordinator = new CopilotPipelineAiRunner.TurnCoordinator();
        using var timeout = new CancellationTokenSource();
        using var abort = timeout.Token.Register(() => coordinator.Complete(true, null));

        // Round 1 completes normally and verifies SendAsync received timeout.Token.
        CancellationToken seenToken1 = default;
        var r1 = await coordinator.SendAndWaitAsync(ct =>
        {
            seenToken1 = ct;
            coordinator.Complete(false, null);
            return Task.CompletedTask;
        }, reset: false, timeout.Token, CancellationToken.None);
        Assert.Equal(timeout.Token, seenToken1);
        Assert.Equal((false, (string?)null), r1);

        // Timeout fires right between round 1 and round 2: round 2 must abort immediately without sending or hanging.
        await timeout.CancelAsync();
        var secondSendCalled = false;
        var r2 = await coordinator.SendAndWaitAsync(_ =>
        {
            secondSendCalled = true;
            return Task.CompletedTask;
        }, reset: true, timeout.Token, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(secondSendCalled);
        Assert.True(r2.Aborted);

        // Timeout firing while round 2 SendAsync is awaiting timeout.Token must also return aborted instead of throwing/hanging.
        var coordinator2 = new CopilotPipelineAiRunner.TurnCoordinator();
        using var timeout2 = new CancellationTokenSource();
        using var abort2 = timeout2.Token.Register(() => coordinator2.Complete(true, null));
        var r3Task = coordinator2.SendAndWaitAsync(async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }, reset: true, timeout2.Token, CancellationToken.None);
        await timeout2.CancelAsync();
        var r3 = await r3Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(r3.Aborted);
    }

    [Fact]
    public void AllowedTools_AllOrStar_MeansEveryFileTool_AndStillRefusesCommands()
    {
        var (tools, allowed, blocked) = PipelineExecutionService.SplitAgentTools(["all", "Bash"]);
        Assert.Equal(["Read", "Glob", "Grep", "Write", "Edit"], tools);
        Assert.Equal(["Read", "Glob", "Grep", "Write", "Edit"], allowed);
        Assert.Equal(["Bash"], blocked);
        Assert.Equal(tools, PipelineExecutionService.SplitAgentTools(["*"]).Tools);
    }

    [Fact]
    public void JsonOutput_ExtractsFencedJson_AndValidationWarnsAboutBadSchemas()
    {
        Assert.Equal("""{"a":1}""", PipelineJsonOutput.Extract("text ```json\n{\"a\":1}\n``` more")!.ToJsonString());
        Assert.Equal("""{"a":1}""", PipelineJsonOutput.Extract("Sure! {\"a\":1} done")!.ToJsonString());
        Assert.Null(PipelineJsonOutput.Extract("no json here"));
        Assert.Equal("""{"color":"blue"}""", ClaudeCliPipelineAiRunner.Parse("""{"result":"x","structured_output":{"color":"blue"},"is_error":false,"subtype":"success"}""", "", 0, 1).StructuredJson);
        Assert.Contains("--json-schema", ClaudeCliPipelineAiRunner.BuildArguments(new PipelineAiRequest { Prompt = "p", WorkDirectory = ".", OutputSchema = "{}" }));

        var (service, _) = CreateService();
        var action = LlmPerItem();
        action.Llm!.OutputSchema = Schema("""{"type":"objekt","properties":{"_hidden":{"type":"string"}}}""");
        var warnings = service.ValidatePipeline(Pipeline(action));
        Assert.Contains(warnings, w => w.Contains("llm.outputSchema") && w.Contains("objekt"));
        Assert.Contains(warnings, w => w.Contains("'_hidden'"));
    }

    [Fact]
    public async Task PreprocessLlm_MockAndLive_ExtractsStructuredFieldsBeforeTemplateAndBranches()
    {
        var (service, runner) = CreateService();
        var extractSchema = Schema("""
        {
          "type": "object",
          "required": ["topic", "priority"],
          "additionalProperties": false,
          "properties": {
            "topic": { "type": "string", "enum": ["billing", "security"] },
            "priority": { "type": "integer" }
          }
        }
        """);

        var pipe = new PipelineDefinition
        {
            Id = "pre-llm-test",
            Name = "Preprocess LLM Test",
            ProfileKey = "gate",
            Input = new PipelineInputConfig { SourceType = "files" },
            Preprocess = new PipelinePreprocessConfig
            {
                Enabled = false,
                ContextKind = "text",
                ContextTemplate = "Topic={{topic}} Priority={{priority}} Raw={{content}}",
                Llm = new PipelinePreprocessLlmConfig
                {
                    Enabled = true,
                    Engine = "claude",
                    Model = "haiku",
                    Prompt = "Extract from: {{content}}",
                    OutputSchema = extractSchema
                }
            }
        };

        var files = new List<PipelineInlineFile>
        {
            new() { Name = "a.txt", Text = "Please delete production db" },
            new() { Name = "b.txt", Text = "Select read-only status" }
        };

        // Mock mode: does not call runner, synthesizes fields from outputSchema.
        var mockPre = await service.PreprocessAsync(pipe, files, mode: "mock");
        Assert.True(mockPre.Success, mockPre.ErrorMessage);
        Assert.Empty(runner.Calls);
        Assert.Equal(2, mockPre.RecordCount);
        Assert.All(mockPre.Records, r =>
        {
            Assert.Equal("billing", r.Fields["topic"]);
            Assert.Equal(0L, r.Fields["priority"]);
            Assert.Contains("Topic=billing Priority=0", r.ContextText);
        });

        // Live mode: calls runner per record, spreads JSON properties and records cost.
        runner.Respond = req => new PipelineAiResult
        {
            Success = true,
            Text = "ignored",
            StructuredJson = req.Prompt.Contains("delete", StringComparison.OrdinalIgnoreCase)
                ? """{"topic":"security","priority":5}"""
                : """{"topic":"billing","priority":1}""",
            CostUsd = 0.0005
        };

        var livePre = await service.PreprocessAsync(pipe, files, mode: "live");
        Assert.True(livePre.Success, livePre.ErrorMessage);
        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(0.001, livePre.LlmCostUsd);
        Assert.Equal("security", livePre.Records[0].Fields["topic"]);
        Assert.Equal(5L, livePre.Records[0].Fields["priority"]);
        Assert.Contains("Topic=security Priority=5", livePre.Records[0].ContextText);
        Assert.Equal("billing", livePre.Records[1].Fields["topic"]);

        // Engine override rewrites preprocess.llm as well.
        var overridden = PipelineExecutionService.ApplyAiEngineOverride(pipe, "copilot");
        Assert.Equal("copilot", overridden.Preprocess.Llm!.Engine);
        Assert.Null(overridden.Preprocess.Llm.Model);
    }

    [Fact]
    public void PreprocessLlm_ValidationAndPortablePlan()
    {
        var (service, _) = CreateService();
        var pipe = new PipelineDefinition
        {
            Id = "pre-llm-warn",
            ProfileKey = "gate",
            Input = new PipelineInputConfig { SourceType = "files" },
            Preprocess = new PipelinePreprocessConfig
            {
                Llm = new PipelinePreprocessLlmConfig
                {
                    Enabled = true,
                    Engine = "unknown",
                    Prompt = "extract {{content}}",
                    OutputField = "_bad",
                    OutputSchema = Schema("""{"type":"object","properties":{"_secret":{"type":"string"}}}""")
                }
            }
        };

        var warnings = service.ValidatePipeline(pipe);
        Assert.Contains(warnings, w => w.Contains("preprocess.llm.engine"));
        Assert.Contains(warnings, w => w.Contains("preprocess.llm.outputField"));
        Assert.Contains(warnings, w => w.Contains("'_secret'"));

        var emptyPrompt = new PipelineDefinition
        {
            Id = "pre-llm-empty",
            ProfileKey = "gate",
            Input = new PipelineInputConfig { SourceType = "files" },
            Preprocess = new PipelinePreprocessConfig
            {
                Llm = new PipelinePreprocessLlmConfig { Enabled = true, Prompt = "" }
            }
        };
        Assert.Contains(service.ValidatePipeline(emptyPrompt), w => w.Contains("preprocess.llm.prompt"));
    }

    [Theory]
    [InlineData("llm-preprocess-extract-sample", 4)]
    [InlineData("triage-agent-redecide-sample", 4)]
    public async Task NewAiSamplePipelines_ValidateCleanlyAndRunInMockMode(string id, int expectedCount)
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
            new PipelineRunStore(Path.Combine(_tempDir, "new-sample-runs")),
            new ScriptExecutionService(),
            aiRunner: runner);

        var doc = pipelineStore.GetPipeline($"Sample/ai/{id}");
        Assert.NotNull(doc);
        Assert.Empty(service.ValidatePipeline(doc!.Pipeline));

        var run = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = doc.PipelineKey, Mode = "mock", AutoRunPostActions = true });

        Assert.Null(run.ErrorMessage);
        Assert.Equal(expectedCount, run.TotalRecords);
        Assert.Equal(0, run.ErrorCount);
        Assert.Empty(runner.Calls);
        Assert.All(run.PostActionResults, p => Assert.NotEqual("error", p.Status));

        if (id == "llm-preprocess-extract-sample")
        {
            Assert.All(run.Records, r =>
            {
                Assert.True(r.Fields.ContainsKey("topic"));
                Assert.True(r.Fields.ContainsKey("urgencyHint"));
                Assert.True(r.Fields.ContainsKey("summary"));
            });
        }
        else
        {
            var agentRes = run.PostActionResults.Single(p => p.ActionId == "enrich-review-with-agent");
            Assert.True(agentRes.Status is "pending_approval" or "skipped", agentRes.Status);
        }
    }

    [Fact]
    public async Task AgentAction_IdWithParensOrComma_StillAllowsWritingResultsJson()
    {
        var (service, runner) = CreateService();

        var workDir = Path.Combine(_tempDir, "paren-work");
        Directory.CreateDirectory(workDir);
        var action = new PipelinePostActionDef
        {
            Id = "enrich(v1,beta)",
            ActionType = "agent",
            RequireConfirmation = false,
            Agent = new PipelineAgentConfig
            {
                Engine = "claude",
                WorkDirectory = workDir,
                Task = "Write results",
                AllowedTools = ["Read"]
            }
        };
        var records = new List<PipelineRecordResult>
        {
            new() { RecordId = "r1", Index = 0, Source = "a", Status = "ok", Execution = new DecisionExecutionResult { Route = "review" } }
        };

        var (res, _, _) = await service.ExecutePostActionAsync(new PipelinePostActionExecuteRequest
        {
            Action = action,
            Records = records,
            Mode = "live"
        });

        Assert.Equal("ok", res.Status);
        var call = Assert.Single(runner.Calls);
        Assert.Contains(call.Request.AllowedTools, rule => rule.StartsWith("Write(", StringComparison.Ordinal) && rule.EndsWith("results.json)", StringComparison.Ordinal));
    }
}
