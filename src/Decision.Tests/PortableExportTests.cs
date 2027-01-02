using System.IO.Compression;
using System.Text.Json;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Portable;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

/// <summary>パイプライン単位のポータブル出力 (Analyze / Export) と、出力したフォルダの実行 (PortableRunner)。</summary>
public sealed class PortableExportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "decision-portable-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _external = Path.Combine(Path.GetTempPath(), "decision-portable-ext-" + Guid.NewGuid().ToString("N"));
    private readonly DecisionProfileStore _profiles;
    private readonly PipelineStore _pipelines;
    private readonly PipelinePortableExporter _exporter;

    public PortableExportTests()
    {
        Directory.CreateDirectory(_root);
        _profiles = new DecisionProfileStore(Path.Combine(_root, "profiles"));
        _pipelines = new PipelineStore(Path.Combine(_root, "pipelines"));
        _exporter = new PipelinePortableExporter(_profiles, _pipelines);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
        try { Directory.Delete(_external, recursive: true); } catch { }
        try { foreach (var z in Directory.EnumerateFiles(Path.GetTempPath(), "decision-portable-*.zip")) File.Delete(z); } catch { }
    }

    private sealed class FakeAiRunner : IPipelineAiRunner
    {
        public List<(string Engine, PipelineAiRequest Request)> Calls { get; } = [];

        public Task<PipelineAiResult> RunAsync(string engine, PipelineAiRequest request, CancellationToken cancellationToken = default)
        {
            lock (Calls) Calls.Add((engine, request));
            return Task.FromResult(new PipelineAiResult { Success = true, Text = "reply from " + engine });
        }
    }

    private void SaveProfile(string key, string? model = null)
    {
        _profiles.SaveProfile(key, new DecisionProfile
        {
            Id = key.Split('/').Last(),
            Name = "profile " + key,
            Model = model,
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
    }

    private string MakeInputFolder(params (string Name, string Text)[] files)
    {
        var dir = Path.Combine(_root, "inbox");
        Directory.CreateDirectory(dir);
        foreach (var (name, text) in files) File.WriteAllText(Path.Combine(dir, name), text);
        return dir;
    }

    private PipelineDefinition SavePipeline(string key, Action<PipelineDefinition>? tweak = null, string profileKey = "gate")
    {
        var pipeline = new PipelineDefinition
        {
            Id = key.Split('/').Last(),
            Name = "pipeline " + key,
            Description = "テスト用パイプライン",
            ProfileKey = profileKey,
            Input = new PipelineInputConfig { SourceType = "folder", FolderPath = Path.Combine(_root, "inbox"), SearchPattern = "*.txt" }
        };
        tweak?.Invoke(pipeline);
        _pipelines.SavePipeline(key, pipeline);
        return pipeline;
    }

    private string OutDir(string name = "bundle") => Path.Combine(_root, "exports", name);

    private static PortableExportOptions DefinitionsOnly(string outDir, Action<PortableExportOptions>? tweak = null)
    {
        var o = new PortableExportOptions { OutputDirectory = outDir, IncludeRuntime = false, CreateZip = false };
        tweak?.Invoke(o);
        return o;
    }

    private static PipelinePostActionDef ScriptAction(string id, string script, bool confirm = true) => new()
    {
        Id = id,
        Trigger = "complete",
        ActionType = "script",
        ExecutionMode = "batch",
        RequireConfirmation = confirm,
        Script = script,
        Description = "script " + id
    };

    private static PipelinePostActionDef LlmAction(string id, string engine = "claude") => new()
    {
        Id = id,
        Trigger = "complete",
        ActionType = "llm",
        ExecutionMode = "per-item",
        Llm = new PipelineLlmConfig { Engine = engine, Prompt = "Summarize {{source}}", OutputField = "aiComment", MockOutput = "[mock] {{source}}" }
    };

    // ------------------------------------------------------------------ 依存プロファイルの収集

    [Fact]
    public void Analyze_CollectsProfilesFromBranchesNestedAndChainedActionsOnce()
    {
        foreach (var k in new[] { "gate", "Team/branch-a", "Team/branch-b", "Team/chain-1", "Team/chain-2", "Team/nested" }) SaveProfile(k);
        SavePipeline("Team/flow", p =>
        {
            p.Branches =
            [
                new PipelineBranchDef { Id = "a", Label = "A", ProfileKey = "Team/branch-a", Condition = new DecisionRouteCondition { IsDefault = true } },
                new PipelineBranchDef { Id = "skip", Label = "skip", ProfileKey = null, Condition = new DecisionRouteCondition { IsDefault = true } },
                new PipelineBranchDef
                {
                    Id = "b", Label = "B", ProfileKey = "Team/branch-b", Condition = new DecisionRouteCondition { IsDefault = true },
                    PostActions = [new PipelinePostActionDef { Id = "b-chain", ActionType = "profile", TargetProfileKey = "Team/chain-1" }]
                }
            ];
            p.PostActions =
            [
                new PipelinePostActionDef
                {
                    Id = "c1", ActionType = "profile", TargetProfileKey = "Team/chain-2",
                    PostActions = [new PipelinePostActionDef { Id = "c1-n", ActionType = "profile", TargetProfileKey = "Team/nested",
                        PostActions = [new PipelinePostActionDef { Id = "cycle", ActionType = "profile", TargetProfileKey = "gate" }] }]
                },
                // 同じプロファイルへの重複参照
                new PipelinePostActionDef { Id = "dup", ActionType = "profile", TargetProfileKey = "Team/chain-2" }
            ];
        });

        var plan = _exporter.Analyze("Team/flow");

        Assert.Equal(["Team/branch-a", "Team/branch-b", "Team/chain-1", "Team/chain-2", "Team/nested", "gate"],
            plan.Profiles.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToList());
        Assert.Equal(plan.Profiles.Count, plan.Profiles.Select(p => p.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(plan.Files, f => f.RelativeDest == "profiles/Team/branch-a.decision.json");
        Assert.Contains(plan.Files, f => f.RelativeDest == "profiles/Team/chain-1.tests.json");
    }

    [Fact]
    public void Analyze_ResolvesProfileReferencedById_AndFailsForMissingProfile()
    {
        SaveProfile("Folder/gate");
        SavePipeline("by-id", profileKey: "gate");
        Assert.Equal("Folder/gate", _exporter.Analyze("by-id").Profiles.Single().Key);

        SavePipeline("broken", profileKey: "does-not-exist");
        var ex = Assert.Throws<PortableExportException>(() => _exporter.Analyze("broken"));
        Assert.Contains("does-not-exist", ex.Message);
    }

    [Fact]
    public async Task Export_RewritesProfileReferenceToResolvedKey_SoTheBundleResolvesItDirectly()
    {
        SaveProfile("Folder/gate");
        SavePipeline("by-id", profileKey: "gate");
        var result = await _exporter.ExportAsync("by-id", DefinitionsOnly(OutDir()));
        var json = File.ReadAllText(Path.Combine(result.OutputDirectory, "pipelines", "by-id.pipeline.json"));
        Assert.Contains("\"profileKey\": \"Folder/gate\"", json);
        Assert.True(File.Exists(Path.Combine(result.OutputDirectory, "profiles", "Folder", "gate.decision.json")));
    }

    // ------------------------------------------------------------------ テスト・設定・履歴

    [Fact]
    public async Task Export_IncludesTestsByDefault_AndLeavesThemOutWhenAsked()
    {
        SaveProfile("gate");
        SavePipeline("flow");

        var withTests = await _exporter.ExportAsync("flow", DefinitionsOnly(OutDir("with")));
        Assert.True(File.Exists(Path.Combine(withTests.OutputDirectory, "profiles", "gate.tests.json")));

        var without = await _exporter.ExportAsync("flow", DefinitionsOnly(OutDir("without"), o => o.IncludeTests = false));
        Assert.True(File.Exists(Path.Combine(without.OutputDirectory, "profiles", "gate.decision.json")));
        Assert.False(File.Exists(Path.Combine(without.OutputDirectory, "profiles", "gate.tests.json")));
    }

    [Fact]
    public async Task Export_NeverCopiesSettingsHistoryRunsOrChatLogs()
    {
        SaveProfile("gate");
        SavePipeline("flow");
        File.WriteAllText(Path.Combine(_root, "settings.json"), "{\"openAiApiKey\":\"sk-secret\"}");
        Directory.CreateDirectory(Path.Combine(_root, "history", "pipeline-runs"));
        File.WriteAllText(Path.Combine(_root, "history", "pipeline-runs", "run1.json"), "{}");
        Directory.CreateDirectory(Path.Combine(_root, "history", "chat"));
        File.WriteAllText(Path.Combine(_root, "history", "chat", "log.json"), "{}");
        File.WriteAllText(Path.Combine(_root, "profiles", "settings.json"), "{\"jevApiKey\":\"secret\"}");

        var result = await _exporter.ExportAsync("flow", DefinitionsOnly(OutDir()));

        var files = Directory.EnumerateFiles(result.OutputDirectory, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(result.OutputDirectory, f).Replace('\\', '/')).ToList();
        Assert.DoesNotContain(files, f => f.Contains("settings", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(files, f => f.StartsWith("history/", StringComparison.Ordinal));
        Assert.DoesNotContain(files, f => f.Contains("chat", StringComparison.OrdinalIgnoreCase) || f.Contains("run1"));
        foreach (var f in files)
        {
            Assert.DoesNotContain("sk-secret", File.ReadAllText(Path.Combine(result.OutputDirectory, f)));
        }
    }

    // ------------------------------------------------------------------ 書き換えと警告

    [Fact]
    public async Task Export_InlinesScriptFilesAndLeavesTheOriginalPipelineUntouched()
    {
        SaveProfile("gate");
        var scriptPath = Path.Combine(_root, "scripts", "pre.ps1");
        var postPath = Path.Combine(_root, "scripts", "post.ps1");
        Directory.CreateDirectory(Path.GetDirectoryName(scriptPath)!);
        File.WriteAllText(scriptPath, "Write-Output 'pre-script-body'");
        File.WriteAllText(postPath, "Write-Output 'post-script-body'");
        SavePipeline("flow", p =>
        {
            p.Preprocess = new PipelinePreprocessConfig { Enabled = true, ScriptFile = scriptPath, Script = string.Empty };
            p.PostActions = [new PipelinePostActionDef { Id = "post", Trigger = "complete", ActionType = "script", ScriptFile = postPath }];
        });
        var originalJson = File.ReadAllText(Path.Combine(_root, "pipelines", "flow.pipeline.json"));

        var result = await _exporter.ExportAsync("flow", DefinitionsOnly(OutDir()));

        var exported = JsonSerializer.Deserialize<PipelineDefinition>(File.ReadAllText(Path.Combine(result.OutputDirectory, "pipelines", "flow.pipeline.json")))!;
        Assert.Contains("pre-script-body", exported.Preprocess.Script);
        Assert.Null(exported.Preprocess.ScriptFile);
        Assert.Contains("post-script-body", exported.PostActions[0].Script);
        Assert.Null(exported.PostActions[0].ScriptFile);
        Assert.Contains(result.Plan.Warnings, w => w.Code == "SCRIPT_FILE_INLINED" && w.ActionId == "post");
        Assert.Equal(originalJson, File.ReadAllText(Path.Combine(_root, "pipelines", "flow.pipeline.json")));
    }

    [Fact]
    public void Analyze_WarnsWhenAScriptFileIsMissing()
    {
        SaveProfile("gate");
        SavePipeline("flow", p => p.PostActions = [new PipelinePostActionDef { Id = "post", ActionType = "script", ScriptFile = Path.Combine(_root, "nope.ps1") }]);
        var plan = _exporter.Analyze("flow");
        Assert.Contains(plan.Warnings, w => w.Code == "SCRIPT_FILE_MISSING" && w.ActionId == "post");
    }

    [Fact]
    public async Task Export_RewritesInputToTheInputFolder_AndConvertsFilesAndPreviousRunInputs()
    {
        SaveProfile("gate");
        MakeInputFolder(("a.txt", "x"));
        SavePipeline("folder-flow");
        SavePipeline("files-flow", p => p.Input = new PipelineInputConfig { SourceType = "files", FilePaths = [Path.Combine(_root, "inbox", "a.txt")] });
        SavePipeline("prev-flow", p => p.Input = new PipelineInputConfig { SourceType = "previous-run", PreviousRunId = "run-1", PreviousRouteFilter = "block" });

        foreach (var key in new[] { "folder-flow", "files-flow", "prev-flow" })
        {
            var result = await _exporter.ExportAsync(key, DefinitionsOnly(OutDir(key)));
            var exported = JsonSerializer.Deserialize<PipelineDefinition>(File.ReadAllText(Path.Combine(result.OutputDirectory, "pipelines", key + ".pipeline.json")))!;
            Assert.Equal("folder", exported.Input.SourceType);
            Assert.Equal("input", exported.Input.FolderPath);
            Assert.Empty(exported.Input.FilePaths);
            Assert.Null(exported.Input.PreviousRunId);
            Assert.True(Directory.Exists(Path.Combine(result.OutputDirectory, "input")));
            Assert.True(Directory.Exists(Path.Combine(result.OutputDirectory, "output")));
        }

        Assert.Contains(_exporter.Analyze("files-flow").Warnings, w => w.Code == "INPUT_FILES_CONVERTED");
        Assert.Contains(_exporter.Analyze("prev-flow").Warnings, w => w.Code == "INPUT_PREVIOUS_RUN_CONVERTED");
        Assert.DoesNotContain(_exporter.Analyze("folder-flow").Warnings, w => w.Code.StartsWith("INPUT_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Export_CopiesSampleInputOnlyWhenAskedAndWarnsAboutSensitiveData()
    {
        SaveProfile("gate");
        MakeInputFolder(("a.txt", "secret invoice"));
        SavePipeline("flow");

        var plain = await _exporter.ExportAsync("flow", DefinitionsOnly(OutDir("plain")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(plain.OutputDirectory, "input")));

        var withSample = await _exporter.ExportAsync("flow", DefinitionsOnly(OutDir("sample"), o => o.IncludeSampleInput = true));
        Assert.True(File.Exists(Path.Combine(withSample.OutputDirectory, "input", "a.txt")));
        Assert.Contains(withSample.Plan.Warnings, w => w.Code == "SAMPLE_INPUT_INCLUDED");
    }

    [Fact]
    public void Analyze_WarnsAboutAbsolutePathsInInlineScripts_WithoutRewritingThem()
    {
        SaveProfile("gate");
        SavePipeline("flow", p => p.PostActions =
        [
            ScriptAction("writer", "Set-Content 'C:\\reports\\out.txt' 'x'"),
            ScriptAction("clean", "Write-Output 'relative only'")
        ]);

        var plan = _exporter.Analyze("flow");

        var warning = Assert.Single(plan.Warnings, w => w.Code == "ABSOLUTE_PATH_IN_SCRIPT");
        Assert.Equal("writer", warning.ActionId);
    }

    [Fact]
    public async Task Export_BundlesFilesNextToTheInputFolderThatScriptsReferenceByName()
    {
        SaveProfile("gate");
        MakeInputFolder(("a.txt", "x"));
        File.WriteAllText(Path.Combine(_root, "vendor-master.csv"), "取引先名,振込先\nA,1");
        File.WriteAllText(Path.Combine(_root, "unrelated-notes.csv"), "not referenced");
        SavePipeline("flow", p =>
        {
            p.Preprocess = new PipelinePreprocessConfig
            {
                Enabled = true,
                Script = "$masterPath = Join-Path (Split-Path -Parent $InputFolder) 'vendor-master.csv'"
            };
        });

        var plan = _exporter.Analyze("flow");
        Assert.Contains(plan.Files, f => f.RelativeDest == "vendor-master.csv");
        Assert.DoesNotContain(plan.Files, f => f.RelativeDest == "unrelated-notes.csv");
        Assert.Contains(plan.Warnings, w => w.Code == "REFERENCED_FILES_INCLUDED" && w.Message.Contains("vendor-master.csv"));

        var result = await _exporter.ExportAsync("flow", new PortableExportOptions { OutputDirectory = OutDir(), IncludeRuntime = false, CreateZip = false });
        // input の 1 つ上 (= バンドル直下) に置かれるので、スクリプトの相対参照がそのまま通る
        Assert.True(File.Exists(Path.Combine(result.OutputDirectory, "vendor-master.csv")));
    }

    [Fact]
    public async Task Export_RefusesToOverwriteAnExistingZip()
    {
        SaveProfile("gate");
        SavePipeline("flow");
        Directory.CreateDirectory(Path.Combine(_root, "exports"));
        File.WriteAllText(OutDir("taken") + ".zip", "keep me");

        await Assert.ThrowsAsync<PortableExportException>(() =>
            _exporter.ExportAsync("flow", new PortableExportOptions { OutputDirectory = OutDir("taken"), IncludeRuntime = false }));
        Assert.Equal("keep me", File.ReadAllText(OutDir("taken") + ".zip"));
    }

    [Fact]
    public void ApplyAiEngineOverride_DropsTheModelOnlyWhenTheEngineChanges()
    {
        var pipeline = new PipelineDefinition
        {
            PostActions =
            [
                new PipelinePostActionDef { Id = "a", ActionType = "llm", Llm = new PipelineLlmConfig { Engine = "claude", Model = "haiku", Prompt = "p" } },
                new PipelinePostActionDef { Id = "b", ActionType = "llm", Llm = new PipelineLlmConfig { Engine = "copilot", Model = "gpt-x", Prompt = "p" } }
            ]
        };

        var copy = PipelineExecutionService.ApplyAiEngineOverride(pipeline, "copilot");

        Assert.Equal("copilot", copy.PostActions[0].Llm!.Engine);
        Assert.Null(copy.PostActions[0].Llm!.Model);          // Claude の別名は Copilot では使えない
        Assert.Equal("gpt-x", copy.PostActions[1].Llm!.Model); // 元から copilot のステップはそのまま
        Assert.Equal("haiku", pipeline.PostActions[0].Llm!.Model);
    }

    [Fact]
    public void RunCmd_SkipsThePauseForAgentsAndKeepsItForDoubleClick()
    {
        var cmd = PortableTemplates.RunCmd();
        Assert.Contains("if defined DECISION_NO_PAUSE goto :end", cmd);
        Assert.Contains("if /i \"%%~A\"==\"--no-pause\" goto :end", cmd);
        Assert.Contains("if /i \"%%~A\"==\"--yes\" goto :end", cmd);
        Assert.Contains("if defined DS_PAUSE pause", cmd);
        Assert.Contains(":end", cmd);
    }

    [Fact]
    public void Analyze_WarnsWhenProfilesNeedApiKeys()
    {
        SaveProfile("gate", "openai:gpt-6-luna");
        SaveProfile("foundry-gate", "foundry:my-deploy");
        SaveProfile("jev-gate", "jev-latest");
        SavePipeline("flow", p => p.Branches =
        [
            new PipelineBranchDef { Id = "f", Label = "F", ProfileKey = "foundry-gate", Condition = new DecisionRouteCondition { IsDefault = true } },
            new PipelineBranchDef { Id = "j", Label = "J", ProfileKey = "jev-gate", Condition = new DecisionRouteCondition { IsDefault = true } }
        ]);

        var plan = _exporter.Analyze("flow");

        Assert.Contains(plan.Warnings, w => w.Code == "OPENAI_KEY_REQUIRED");
        Assert.Contains(plan.Warnings, w => w.Code == "FOUNDRY_KEY_REQUIRED");
        Assert.Contains(plan.Warnings, w => w.Code == "JEV_KEY_REQUIRED");
        Assert.False(plan.Requirements.NeedsCopilotLogin);
    }

    [Fact]
    public void Analyze_ReportsApprovalActionsAiStepsAndRequirements()
    {
        SaveProfile("gate");
        SavePipeline("flow", p => p.PostActions =
        [
            ScriptAction("needs-ok", "Write-Output 1"),
            ScriptAction("auto", "Write-Output 2", confirm: false),
            LlmAction("comment", "copilot"),
            new PipelinePostActionDef
            {
                Id = "report", Trigger = "complete", ActionType = "agent", RequireConfirmation = false, Description = "報告書",
                Agent = new PipelineAgentConfig { Engine = "claude", Task = "do", WorkDirectory = "agent-work" }
            },
            new PipelinePostActionDef { Id = "off", Trigger = "complete", ActionType = "script", Script = "x", Enabled = false }
        ]);
        EnableSchedule("flow");

        var plan = _exporter.Analyze("flow");

        Assert.Equal(["needs-ok", "report"], plan.ApprovalActions.Select(a => a.Id).ToList());
        Assert.Equal("agent", plan.ApprovalActions.Single(a => a.Id == "report").ActionType);
        Assert.Equal(["comment", "report"], plan.AiSteps.Select(a => a.Id).ToList());
        Assert.Equal("copilot", plan.AiSteps.Single(a => a.Id == "comment").Engine);
        Assert.True(plan.Requirements.AiStepsPresent);
        Assert.True(plan.Requirements.NeedsCopilotLogin);
        Assert.Contains(plan.Warnings, w => w.Code == "SCHEDULE_IGNORED");
    }

    private void EnableSchedule(string key)
    {
        var doc = _pipelines.GetPipeline(key)!;
        doc.Pipeline.Schedule = new PipelineScheduleConfig { Enabled = true, IntervalMinutes = 30 };
        _pipelines.SavePipeline(key, doc.Pipeline);
    }

    [Fact]
    public async Task Export_CopiesAgentWorkFolders_RewritesAbsoluteOnesAndSkipsRunFolders()
    {
        SaveProfile("gate");
        Directory.CreateDirectory(Path.Combine(_root, "work", "sub"));
        File.WriteAllText(Path.Combine(_root, "work", "policy.md"), "policy");
        File.WriteAllText(Path.Combine(_root, "work", "sub", "more.md"), "more");
        Directory.CreateDirectory(Path.Combine(_root, "work", ".decision-agent", "old"));
        File.WriteAllText(Path.Combine(_root, "work", ".decision-agent", "old", "records.json"), "[]");
        Directory.CreateDirectory(Path.Combine(_external, "shared"));
        File.WriteAllText(Path.Combine(_external, "shared", "ext.md"), "external");

        PipelinePostActionDef Agent(string id, string dir) => new()
        {
            Id = id, Trigger = "complete", ActionType = "agent",
            Agent = new PipelineAgentConfig { Task = "t", WorkDirectory = dir }
        };
        SavePipeline("flow", p => p.PostActions = [Agent("rel", "work"), Agent("abs", Path.Combine(_external, "shared"))]);

        var result = await _exporter.ExportAsync("flow", DefinitionsOnly(OutDir()));

        var exported = JsonSerializer.Deserialize<PipelineDefinition>(File.ReadAllText(Path.Combine(result.OutputDirectory, "pipelines", "flow.pipeline.json")))!;
        Assert.Equal("work", exported.PostActions[0].Agent!.WorkDirectory);
        Assert.Equal("workspace/shared", exported.PostActions[1].Agent!.WorkDirectory);
        Assert.True(File.Exists(Path.Combine(result.OutputDirectory, "work", "policy.md")));
        Assert.True(File.Exists(Path.Combine(result.OutputDirectory, "work", "sub", "more.md")));
        Assert.False(Directory.Exists(Path.Combine(result.OutputDirectory, "work", ".decision-agent")));
        Assert.True(File.Exists(Path.Combine(result.OutputDirectory, "workspace", "shared", "ext.md")));
        Assert.Contains(result.Plan.Warnings, w => w.Code == "WORKDIR_RELOCATED" && w.ActionId == "abs");
        // 元の定義は絶対パスのまま
        var original = _pipelines.GetPipeline("flow")!.Pipeline;
        Assert.Equal(Path.Combine(_external, "shared"), original.PostActions[1].Agent!.WorkDirectory);
    }

    [Fact]
    public async Task Export_DoesNotCopyTheWholeDataFolderWhenAnAgentWorkFolderIsTheRoot()
    {
        SaveProfile("gate");
        SavePipeline("flow", p => p.PostActions =
        [
            new PipelinePostActionDef { Id = "ag", Trigger = "complete", ActionType = "agent", Agent = new PipelineAgentConfig { Task = "t", WorkDirectory = "." } }
        ]);

        var result = await _exporter.ExportAsync("flow", DefinitionsOnly(OutDir()));

        Assert.Contains(result.Plan.Warnings, w => w.Code == "WORKDIR_TOO_BROAD");
        var exported = JsonSerializer.Deserialize<PipelineDefinition>(File.ReadAllText(Path.Combine(result.OutputDirectory, "pipelines", "flow.pipeline.json")))!;
        Assert.StartsWith("workspace/", exported.PostActions[0].Agent!.WorkDirectory);
        Assert.False(Directory.Exists(Path.Combine(result.OutputDirectory, "exports")));
    }

    // ------------------------------------------------------------------ 出力先・ランタイム・マニフェスト・zip

    [Fact]
    public async Task Export_RefusesOutputInsideProfilesOrPipelines_OrNonEmptyFolders()
    {
        SaveProfile("gate");
        SavePipeline("flow");

        await Assert.ThrowsAsync<PortableExportException>(() => _exporter.ExportAsync("flow", DefinitionsOnly(Path.Combine(_root, "profiles", "out"))));
        await Assert.ThrowsAsync<PortableExportException>(() => _exporter.ExportAsync("flow", DefinitionsOnly(Path.Combine(_root, "pipelines", "sub", "out"))));
        await Assert.ThrowsAsync<PortableExportException>(() => _exporter.ExportAsync("flow", DefinitionsOnly(_root)));

        var busy = OutDir("busy");
        Directory.CreateDirectory(busy);
        File.WriteAllText(Path.Combine(busy, "keep.txt"), "x");
        var ex = await Assert.ThrowsAsync<PortableExportException>(() => _exporter.ExportAsync("flow", DefinitionsOnly(busy)));
        Assert.Contains("空ではありません", ex.Message);
        Assert.True(File.Exists(Path.Combine(busy, "keep.txt")));

        // 空のフォルダなら使える
        var empty = OutDir("empty");
        Directory.CreateDirectory(empty);
        await _exporter.ExportAsync("flow", DefinitionsOnly(empty));
        Assert.True(File.Exists(Path.Combine(empty, "portable.json")));
    }

    [Fact]
    public async Task Export_DefaultOutputDirectoryIsUnderExportsNextToTheDataFolders()
    {
        SaveProfile("gate");
        SavePipeline("flow");
        var result = await _exporter.ExportAsync("flow", new PortableExportOptions { IncludeRuntime = false, CreateZip = false });
        try
        {
            Assert.Equal(Path.Combine(_root, "exports"), Path.GetDirectoryName(result.OutputDirectory));
            Assert.Matches(@"^flow-portable-\d{8}-\d{6}$", Path.GetFileName(result.OutputDirectory));
        }
        finally
        {
            Directory.Delete(result.OutputDirectory, true);
        }
    }

    [Fact]
    public async Task Export_DefinitionsOnlyHasNoBinFolderAndRunCmdIsAsciiBatch()
    {
        SaveProfile("gate");
        SavePipeline("flow");

        var result = await _exporter.ExportAsync("flow", DefinitionsOnly(OutDir()));

        Assert.False(Directory.Exists(Path.Combine(result.OutputDirectory, "bin")));
        var bytes = File.ReadAllBytes(Path.Combine(result.OutputDirectory, "run.cmd"));
        Assert.All(bytes, b => Assert.True(b < 128, "run.cmd must be ASCII only"));
        var cmd = System.Text.Encoding.ASCII.GetString(bytes);
        Assert.Contains("portable-run --bundle", cmd);
        Assert.Contains("DECISION_SETTINGS_FILE=%~dp0settings.local.json", cmd);
        Assert.Contains("\r\n", cmd);
        // README は BOM 付き UTF-8
        var readme = File.ReadAllBytes(Path.Combine(result.OutputDirectory, "README.txt"));
        Assert.True(readme.Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }));
        Assert.False(File.ReadAllBytes(Path.Combine(result.OutputDirectory, "CLAUDE.md")).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }));
        Assert.Equal(File.ReadAllText(Path.Combine(result.OutputDirectory, "CLAUDE.md")), File.ReadAllText(Path.Combine(result.OutputDirectory, "AGENTS.md")));
        Assert.DoesNotContain("**", File.ReadAllText(Path.Combine(result.OutputDirectory, "CLAUDE.md")));
    }

    [Fact]
    public async Task Export_WithRuntimeRequestedButNotFound_FailsWithAClearMessageAndLeavesNothingBehind()
    {
        SaveProfile("gate");
        SavePipeline("flow");
        var emptyRuntime = Path.Combine(_root, "no-runtime");
        Directory.CreateDirectory(emptyRuntime);
        var outDir = OutDir();

        var plan = _exporter.Analyze("flow", new PortableExportOptions { RuntimeSourceDirectory = emptyRuntime });
        Assert.False(plan.Runtime.Found);
        Assert.Contains(plan.Warnings, w => w.Code == "RUNTIME_NOT_FOUND");

        var ex = await Assert.ThrowsAsync<PortableExportException>(() =>
            _exporter.ExportAsync("flow", new PortableExportOptions { OutputDirectory = outDir, RuntimeSourceDirectory = emptyRuntime, CreateZip = false }));
        Assert.Contains(OperatingSystem.IsWindows() ? "publish.cmd" : "Windows 専用", ex.Message);
        Assert.False(Directory.Exists(outDir));
    }

    [Fact]
    public async Task Export_CopiesTheRuntimeFromAnExplicitSourceDirectory_AndReportsProgress()
    {
        SaveProfile("gate");
        SavePipeline("flow");
        var runtime = Path.Combine(_root, "fake-runtime");
        Directory.CreateDirectory(Path.Combine(runtime, "runtimes", "win-x64", "native"));
        File.WriteAllBytes(Path.Combine(runtime, "Decision.Cli.exe"), new byte[] { 1, 2, 3, 4 });
        File.WriteAllBytes(Path.Combine(runtime, "runtimes", "win-x64", "native", "copilot.exe"), new byte[2_500_000]);
        // 他の exe (デスクトップ本体など) はコピーしない
        File.WriteAllBytes(Path.Combine(runtime, "DecisionStudio.exe"), new byte[] { 9 });

        var reports = new List<PortableExportProgress>();
        var progress = new SyncProgress(reports.Add);
        var result = await _exporter.ExportAsync("flow", new PortableExportOptions { OutputDirectory = OutDir(), RuntimeSourceDirectory = runtime, CreateZip = false }, progress);

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(Path.Combine(result.OutputDirectory, "bin", "Decision.Cli.exe")));
        Assert.Equal(2_500_000, new FileInfo(Path.Combine(result.OutputDirectory, "bin", "runtimes", "win-x64", "native", "copilot.exe")).Length);
        Assert.False(File.Exists(Path.Combine(result.OutputDirectory, "bin", "DecisionStudio.exe")));
        var licenseText = File.ReadAllText(Path.Combine(result.OutputDirectory, "bin", "LICENSE.txt"));
        Assert.Contains("Copyright (C) 2026 yt3trees", licenseText);
        Assert.Contains("GNU AFFERO GENERAL PUBLIC LICENSE", licenseText);
        Assert.Contains("Version 3, 19 November 2007", licenseText);
        Assert.Contains("PdfPig", File.ReadAllText(Path.Combine(result.OutputDirectory, "bin", "THIRD-PARTY-NOTICES.txt")));
        Assert.True(result.Plan.Runtime.Found);
        Assert.Equal(2_500_004, result.Plan.Runtime.SizeBytes);
        Assert.Contains(reports, r => r.Phase == "runtime");
        Assert.Equal("done", reports[^1].Phase);
        Assert.Equal(reports[^1].TotalBytes, reports[^1].BytesCopied);
        Assert.True(reports.Select(r => r.BytesCopied).Zip(reports.Select(r => r.BytesCopied).Skip(1), (a, b) => b >= a).All(x => x));
        var manifest = ReadManifest(result.OutputDirectory);
        Assert.True(manifest.IncludesRuntime);
    }

    private sealed class SyncProgress(Action<PortableExportProgress> onReport) : IProgress<PortableExportProgress>
    {
        public void Report(PortableExportProgress value) => onReport(value);
    }

    private static PortableManifest ReadManifest(string dir)
        => JsonSerializer.Deserialize<PortableManifest>(File.ReadAllText(Path.Combine(dir, "portable.json")))!;

    [Fact]
    public async Task Export_WritesManifestWithRequirementsAiStepsApprovalsAndWarnings()
    {
        SaveProfile("Sub/gate");
        SavePipeline("Team/flow", p =>
        {
            p.ProfileKey = "Sub/gate";
            p.Input.IncludeSubdirectories = true;
            p.PostActions = [ScriptAction("run-it", "Write-Output 1"), LlmAction("comment")];
        });

        var result = await _exporter.ExportAsync("Team/flow", DefinitionsOnly(OutDir()));

        Assert.True(File.Exists(Path.Combine(result.OutputDirectory, "pipelines", "Team", "flow.pipeline.json")));
        var m = ReadManifest(result.OutputDirectory);
        Assert.Equal(1, m.FormatVersion);
        Assert.Equal("Team/flow", m.PipelineKey);
        Assert.Equal("flow", m.PipelineId);
        Assert.Equal("テスト用パイプライン", m.Description);
        Assert.False(m.IncludesRuntime);
        Assert.True(m.Requirements.NeedsCopilotLogin);
        Assert.True(m.Requirements.AiStepsPresent);
        Assert.Equal(["Sub/gate"], m.Profiles);
        Assert.Equal("comment", Assert.Single(m.AiSteps).Id);
        Assert.Equal("run-it", Assert.Single(m.ApprovalActions).Id);
        Assert.Equal("input", m.Input.Folder);
        Assert.Equal("*.txt", m.Input.SearchPattern);
        Assert.True(m.Input.IncludeSubdirectories);
        Assert.True(m.ExportedAt > DateTimeOffset.Now.AddMinutes(-5));

        var readme = File.ReadAllText(Path.Combine(result.OutputDirectory, "README.txt"));
        Assert.Contains("pipeline Team/flow", readme);
        Assert.Contains("run-it", readme);
        var guide = File.ReadAllText(Path.Combine(result.OutputDirectory, "CLAUDE.md"));
        Assert.Contains("run.cmd --yes --ai-engine", guide);
        Assert.Contains("run-it", guide);
    }

    [Fact]
    public async Task Export_CreatesAZipNextToTheFolderThatHoldsTheBundle()
    {
        SaveProfile("gate");
        SavePipeline("flow");

        var result = await _exporter.ExportAsync("flow", new PortableExportOptions { OutputDirectory = OutDir("zipped"), IncludeRuntime = false });

        Assert.Equal(OutDir("zipped") + ".zip", result.ZipPath);
        using var zip = ZipFile.OpenRead(result.ZipPath!);
        var names = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
        Assert.Contains("zipped/run.cmd", names);
        Assert.Contains("zipped/portable.json", names);
        Assert.Contains("zipped/profiles/gate.decision.json", names);
        Assert.Contains("zipped/pipelines/flow.pipeline.json", names);
    }

    // ------------------------------------------------------------------ 実行時の指定 (AI エンジン・入力・承認)

    private PipelineExecutionService CreateService(FakeAiRunner runner)
    {
        SaveProfile("gate");
        var mock = new MockDecisionBackend();
        return new PipelineExecutionService(
            _profiles,
            new DecisionExecutionService(_profiles, mock, mock),
            _pipelines,
            new PipelineRunStore(Path.Combine(_root, "runs")),
            new ScriptExecutionService(),
            aiRunner: runner);
    }

    [Fact]
    public async Task AiEngineOverride_RunsEveryLlmAndAgentStepOnTheChosenEngine_WithoutChangingTheDefinition()
    {
        var runner = new FakeAiRunner();
        var service = CreateService(runner);
        MakeInputFolder(("a.txt", "hello"));
        var agent = new PipelinePostActionDef
        {
            Id = "agent", Trigger = "complete", ActionType = "agent", RequireConfirmation = false,
            Agent = new PipelineAgentConfig { Engine = "claude", Task = "t", WorkDirectory = "agent-work" }
        };
        var pipeline = SavePipeline("flow", p => p.PostActions = [LlmAction("llm", "claude"), agent]);

        var run = await service.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "flow", Pipeline = pipeline, Mode = "live", AiEngineOverride = "copilot"
        });

        Assert.Null(run.ErrorMessage);
        Assert.Equal(2, runner.Calls.Count);
        Assert.All(runner.Calls, c => Assert.Equal("copilot", c.Engine));
        // 呼び出し元の定義も保存済みの定義も変わらない
        Assert.Equal("claude", pipeline.PostActions[0].Llm!.Engine);
        Assert.Equal("claude", pipeline.PostActions[1].Agent!.Engine);
        Assert.Equal("claude", _pipelines.GetPipeline("flow")!.Pipeline.PostActions[0].Llm!.Engine);

        runner.Calls.Clear();
        await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "flow", Mode = "live" });
        Assert.All(runner.Calls, c => Assert.Equal("claude", c.Engine));
    }

    [Fact]
    public void ApplyAiEngineOverride_RejectsUnknownEngines_AndIgnoresBlank()
    {
        var def = new PipelineDefinition { PostActions = [LlmAction("llm")] };
        Assert.Throws<ArgumentException>(() => PipelineExecutionService.ApplyAiEngineOverride(def, "gemini"));
        Assert.Same(def, PipelineExecutionService.ApplyAiEngineOverride(def, " "));
    }

    private async Task<string> ExportBundle(string key, Action<PortableExportOptions>? tweak = null)
    {
        var result = await _exporter.ExportAsync(key, DefinitionsOnly(OutDir(key.Replace('/', '-')), tweak));
        return result.OutputDirectory;
    }

    private static PortableRunner OpenBundle(string bundle, FakeAiRunner? runner = null)
        => new(bundle, new MockDecisionBackend(), runner);

    [Fact]
    public async Task PortableRunner_RunsAnExportedBundleInMockMode_AndWritesJsonAndXlsx()
    {
        SaveProfile("gate");
        MakeInputFolder(("a.txt", "rm -rf /prod"), ("b.txt", "select 1"));
        SavePipeline("flow");
        var bundle = await ExportBundle("flow", o => o.IncludeSampleInput = true);

        await using var runner = OpenBundle(bundle);
        var outcome = await runner.RunAsync(new PortableRunOptions { Mode = "mock" });

        Assert.Null(outcome.ErrorMessage);
        Assert.Equal(0, outcome.ExitCode);
        Assert.Equal(2, outcome.Result!.TotalRecords);
        Assert.Equal(Path.Combine(bundle, "output"), Path.GetDirectoryName(outcome.JsonPath));
        Assert.Matches(@"^\d{8}-\d{6}-flow\.json$", Path.GetFileName(outcome.JsonPath!));
        Assert.True(File.Exists(outcome.XlsxPath));
        Assert.True(new FileInfo(outcome.XlsxPath!).Length > 0);
        var saved = JsonSerializer.Deserialize<PipelineRunResult>(File.ReadAllText(outcome.JsonPath!))!;
        Assert.Equal(2, saved.Records.Count);
        var summary = string.Join("\n", PortableRunner.BuildSummaryLines(outcome));
        Assert.Contains("レコード数: 2", summary);
        Assert.Contains(outcome.JsonPath!, summary);
    }

    [Fact]
    public async Task PortableRunner_ReportsAnEmptyInputFolderInsteadOfRunning()
    {
        SaveProfile("gate");
        SavePipeline("flow");
        var bundle = await ExportBundle("flow");

        await using var runner = OpenBundle(bundle);
        var outcome = await runner.RunAsync(new PortableRunOptions { Mode = "mock" });

        Assert.Null(outcome.Result);
        Assert.Contains("空", outcome.ErrorMessage);
        Assert.Equal(1, outcome.ExitCode);
    }

    [Fact]
    public async Task PortableRunner_InputOverride_AcceptsAFolderOneFileOrFilesFromDifferentFolders()
    {
        SaveProfile("gate");
        SavePipeline("flow");
        var bundle = await ExportBundle("flow");
        var dropA = Path.Combine(_external, "dropA");
        var dropB = Path.Combine(_external, "dropB");
        Directory.CreateDirectory(dropA);
        Directory.CreateDirectory(dropB);
        File.WriteAllText(Path.Combine(dropA, "one.txt"), "first");
        File.WriteAllText(Path.Combine(dropA, "two.txt"), "second");
        File.WriteAllText(Path.Combine(dropB, "three.log"), "third");

        await using var runner = OpenBundle(bundle);

        var folder = await runner.RunAsync(new PortableRunOptions { Mode = "mock", InputPaths = [dropA] });
        Assert.Equal(["one.txt", "two.txt"], folder.Result!.Records.Select(r => r.Source).OrderBy(s => s).ToList());

        var single = await runner.RunAsync(new PortableRunOptions { Mode = "mock", InputPaths = [Path.Combine(dropA, "two.txt")] });
        Assert.Equal("two.txt", Assert.Single(single.Result!.Records).Source);

        // パターンに合わない拡張子でも、明示したファイルは読む (3 つ目は別フォルダ → ファイル指定入力)
        var mixed = await runner.RunAsync(new PortableRunOptions { Mode = "mock", InputPaths = [Path.Combine(dropA, "one.txt"), Path.Combine(dropB, "three.log")] });
        Assert.Equal(2, mixed.Result!.Records.Count);

        var missing = await runner.RunAsync(new PortableRunOptions { Mode = "mock", InputPaths = [Path.Combine(dropA, "ghost.txt")] });
        Assert.Contains("見つかりません", missing.ErrorMessage);

        // 実行しても bundle 内の定義は変わらない
        var stored = runner.PipelineStore.GetPipeline("flow")!.Pipeline;
        Assert.Equal("input", stored.Input.FolderPath);
    }

    [Fact]
    public async Task PortableRunner_AiEngineOverrideReachesTheFakeRunner_InLiveMode()
    {
        SaveProfile("gate");
        MakeInputFolder(("a.txt", "hello"));
        SavePipeline("flow", p => p.PostActions = [LlmAction("comment", "claude")]);
        var bundle = await ExportBundle("flow", o => o.IncludeSampleInput = true);
        var fake = new FakeAiRunner();

        await using var runner = OpenBundle(bundle, fake);
        var outcome = await runner.RunAsync(new PortableRunOptions { Mode = "live", AiEngine = "copilot" });

        Assert.Equal(0, outcome.ExitCode);
        Assert.Equal("copilot", Assert.Single(fake.Calls).Engine);
        Assert.Equal("reply from copilot", outcome.Result!.Records.Single().Fields["aiComment"]);

        var bad = await runner.RunAsync(new PortableRunOptions { Mode = "live", AiEngine = "gemini" });
        Assert.Contains("claude か copilot", bad.ErrorMessage);
    }

    [Fact]
    public async Task PortableRunner_ApprovalsStayPendingUntilApproveAll_ThenScriptsAndAgentsRun()
    {
        SaveProfile("gate");
        MakeInputFolder(("a.txt", "hello"));
        SavePipeline("flow", p => p.PostActions =
        [
            ScriptAction("print-it", "Write-Output 'approved-script-ran'"),
            new PipelinePostActionDef
            {
                Id = "agent", Trigger = "complete", ActionType = "agent", RequireConfirmation = true,
                Agent = new PipelineAgentConfig { Engine = "claude", Task = "t", WorkDirectory = "agent-work", MockOutput = "[mock] agent" }
            }
        ]);
        var bundle = await ExportBundle("flow", o => o.IncludeSampleInput = true);
        var fake = new FakeAiRunner();

        await using var runner = OpenBundle(bundle, fake);

        var held = await runner.RunAsync(new PortableRunOptions { Mode = "mock" });
        Assert.Equal(["agent", "print-it"], held.PendingApprovals.Select(p => p.ActionId).OrderBy(x => x).ToList());
        Assert.All(held.Result!.PostActionResults, r => Assert.Equal("pending_approval", r.Status));
        Assert.Contains("承認待ち", string.Join("\n", PortableRunner.BuildSummaryLines(held)));

        var approved = await runner.RunAsync(new PortableRunOptions { Mode = "mock", ApproveAll = true });
        Assert.Empty(approved.PendingApprovals);
        var script = approved.Result!.PostActionResults.Single(r => r.ActionId == "print-it");
        Assert.Equal("ok", script.Status);
        Assert.Contains("approved-script-ran", script.OutputPreview ?? string.Join("\n", script.Logs));
        Assert.Equal("ok", approved.Result.PostActionResults.Single(r => r.ActionId == "agent").Status);
        Assert.Equal("[mock] agent", approved.Result.Records.Single().Fields["agentOutput"]);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task PortableRunner_AgentWithRequireConfirmationFalse_DoesNotRunWhenApprovalDeclined_AndRunsWhenApproved()
    {
        SaveProfile("gate");
        MakeInputFolder(("a.txt", "hello"));
        SavePipeline("flow", p => p.PostActions =
        [
            new PipelinePostActionDef
            {
                Id = "auto-agent", Trigger = "complete", ActionType = "agent", RequireConfirmation = false,
                Agent = new PipelineAgentConfig { Engine = "claude", Task = "inspect", WorkDirectory = "agent-work", MockOutput = "[mock] agent" }
            }
        ]);
        var bundle = await ExportBundle("flow", o => o.IncludeSampleInput = true);
        var fake = new FakeAiRunner();

        await using var runner = OpenBundle(bundle, fake);

        // Exported definition enforces requireConfirmation=true on agent steps.
        var exportedAgent = runner.PipelineStore.GetPipeline("flow")!.Pipeline.PostActions.Single();
        Assert.True(exportedAgent.RequireConfirmation);

        // Declining approval (ApproveAll = false) must NOT execute the agent even in live mode.
        var declined = await runner.RunAsync(new PortableRunOptions { Mode = "live", ApproveAll = false });
        Assert.Equal(["auto-agent"], declined.PendingApprovals.Select(p => p.ActionId).ToList());
        Assert.Equal("pending_approval", declined.Result!.PostActionResults.Single().Status);
        Assert.Empty(fake.Calls);

        // Even if an older bundle on disk still has requireConfirmation=false, PortableRunner still blocks it when unapproved.
        var pipePath = Path.Combine(bundle, "pipelines", "flow" + PipelineStore.PipelineSuffix);
        File.WriteAllText(pipePath, File.ReadAllText(pipePath).Replace("\"requireConfirmation\": true", "\"requireConfirmation\": false"));
        var declinedLegacy = await runner.RunAsync(new PortableRunOptions { Mode = "live", ApproveAll = false });
        Assert.Equal(["auto-agent"], declinedLegacy.PendingApprovals.Select(p => p.ActionId).ToList());
        Assert.Equal("pending_approval", declinedLegacy.Result!.PostActionResults.Single().Status);
        Assert.Empty(fake.Calls);

        // Approving (--yes / ApproveAll = true) still runs the agent normally.
        var approved = await runner.RunAsync(new PortableRunOptions { Mode = "live", ApproveAll = true });
        Assert.Empty(approved.PendingApprovals);
        Assert.Equal("ok", approved.Result!.PostActionResults.Single().Status);
        Assert.Single(fake.Calls);
    }

    [Fact]
    public async Task PipelineRunRequest_ApprovedActionIds_AndAllowAutoScripts_OnlyApproveWhatTheyName()
    {
        var runner = new FakeAiRunner();
        var service = CreateService(runner);
        MakeInputFolder(("a.txt", "hello"));
        SavePipeline("flow", p => p.PostActions =
        [
            ScriptAction("s1", "Write-Output 's1'"),
            ScriptAction("s2", "Write-Output 's2'"),
            new PipelinePostActionDef
            {
                Id = "ag", Trigger = "complete", ActionType = "agent", RequireConfirmation = true,
                Agent = new PipelineAgentConfig { Task = "t", WorkDirectory = "agent-work", MockOutput = "m" }
            }
        ]);

        // 承認した id だけが動く。AllowAutoScripts はスクリプトだけを通し、エージェントは通さない
        var some = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "flow", Mode = "mock", ApprovedActionIds = ["s1"] });
        Assert.Equal("ok", some.PostActionResults.Single(r => r.ActionId == "s1").Status);
        Assert.Equal("pending_approval", some.PostActionResults.Single(r => r.ActionId == "s2").Status);

        var auto = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "flow", Mode = "mock", AllowAutoScripts = true });
        Assert.Equal("ok", auto.PostActionResults.Single(r => r.ActionId == "s2").Status);
        Assert.Equal("pending_approval", auto.PostActionResults.Single(r => r.ActionId == "ag").Status);
    }

    // ------------------------------------------------------------------ 失敗・中止の後始末 / 出力先の確保 / 入力パス解決

    private sealed class ActionProgress(Action<PortableExportProgress> onReport) : IProgress<PortableExportProgress>
    {
        public void Report(PortableExportProgress value) => onReport(value);
    }

    [Fact]
    public async Task Export_CancelledIntoAnExistingEmptyFolder_LeavesItEmpty_AndRetrySucceeds()
    {
        SaveProfile("gate");
        SavePipeline("flow");
        var outDir = OutDir("existing");
        Directory.CreateDirectory(outDir);

        using var cts = new CancellationTokenSource();
        var progress = new ActionProgress(p => { if (p.Phase == "docs") cts.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _exporter.ExportAsync("flow", DefinitionsOnly(outDir), progress, cts.Token));

        Assert.True(Directory.Exists(outDir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(outDir));

        var retry = await _exporter.ExportAsync("flow", DefinitionsOnly(outDir));
        Assert.True(File.Exists(Path.Combine(retry.OutputDirectory, "portable.json")));
    }

    [Fact]
    public async Task Export_CancelledIntoANewFolder_RemovesTheFolderItCreated()
    {
        SaveProfile("gate");
        SavePipeline("flow");
        var outDir = OutDir("fresh");

        using var cts = new CancellationTokenSource();
        var progress = new ActionProgress(p => { if (p.Phase == "docs") cts.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _exporter.ExportAsync("flow", DefinitionsOnly(outDir), progress, cts.Token));

        Assert.False(Directory.Exists(outDir));
        Assert.False(PipelinePortableExporter.IsOutputReserved(outDir));
    }

    [Fact]
    public async Task Export_CancelledDuringZip_LeavesNoZipOrPartialFile_AndRetrySucceeds()
    {
        SaveProfile("gate");
        SavePipeline("flow");
        var outDir = OutDir("zipcancel");

        using var cts = new CancellationTokenSource();
        var progress = new ActionProgress(p => { if (p.Phase == "zip") cts.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _exporter.ExportAsync("flow", DefinitionsOnly(outDir, o => o.CreateZip = true), progress, cts.Token));

        Assert.False(File.Exists(outDir + ".zip"));
        Assert.False(File.Exists(outDir + ".zip.partial"));
        Assert.False(Directory.Exists(outDir));

        var retry = await _exporter.ExportAsync("flow", DefinitionsOnly(outDir, o => o.CreateZip = true));
        Assert.True(File.Exists(retry.ZipPath));
        Assert.False(File.Exists(outDir + ".zip.partial"));
    }

    [Fact]
    public async Task Export_TwoExportsToTheSameFolder_SecondIsRejected_AndFirstKeepsItsFiles()
    {
        SaveProfile("gate");
        SavePipeline("flow");
        var outDir = OutDir("race");

        using var reachedDocs = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var progress = new ActionProgress(p =>
        {
            if (p.Phase != "docs") return;
            reachedDocs.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(30)));
        });
        var first = Task.Run(() => _exporter.ExportAsync("flow", DefinitionsOnly(outDir), progress));
        Assert.True(reachedDocs.Wait(TimeSpan.FromSeconds(30)));

        Assert.True(PipelinePortableExporter.IsOutputReserved(outDir));
        var ex = await Assert.ThrowsAsync<PortableExportException>(() => _exporter.ExportAsync("flow", DefinitionsOnly(outDir)));
        Assert.Contains("使用中", ex.Message);

        release.Set();
        var result = await first;
        Assert.True(File.Exists(Path.Combine(result.OutputDirectory, "portable.json")));
        Assert.True(File.Exists(Path.Combine(result.OutputDirectory, "run.cmd")));
        Assert.False(PipelinePortableExporter.IsOutputReserved(outDir));
    }

    [Fact]
    public void ResolveInputPath_RelativePathsFollowTheCallerFolder_AbsolutePathsStay()
    {
        var caller = Path.Combine(_root, "caller dir");
        Directory.CreateDirectory(caller);
        Assert.Equal(Path.Combine(caller, "data"), PortableRunner.ResolveInputPath("data", caller));
        Assert.Equal(Path.Combine(caller, "data", "a.txt"), PortableRunner.ResolveInputPath("\"data/a.txt\"", caller));
        var abs = Path.Combine(_root, "elsewhere");
        Assert.Equal(abs, PortableRunner.ResolveInputPath(abs, caller));
        Assert.Equal(Path.Combine(Directory.GetCurrentDirectory(), "x"), PortableRunner.ResolveInputPath("x", null));
    }

    [Fact]
    public async Task PortableRunner_ResolvesARelativeInputFolderAgainstTheCallerFolder_NotTheBundle()
    {
        SaveProfile("gate");
        MakeInputFolder(("seed.txt", "seed"));
        SavePipeline("flow");
        var bundle = await ExportBundle("flow", o => o.IncludeSampleInput = true);

        var caller = Path.Combine(_root, "caller");
        Directory.CreateDirectory(Path.Combine(caller, "data"));
        File.WriteAllText(Path.Combine(caller, "data", "one.txt"), "one");
        File.WriteAllText(Path.Combine(caller, "data", "two.txt"), "two");

        await using var runner = OpenBundle(bundle);
        var outcome = await runner.RunAsync(new PortableRunOptions { Mode = "mock", InputPaths = ["data"], BaseDirectory = caller });
        Assert.Null(outcome.ErrorMessage);
        Assert.Equal(2, outcome.Result!.TotalRecords);

        // 呼び出し側に無い相対パスは、bundle 内に同名があっても見つからない
        var missing = await runner.RunAsync(new PortableRunOptions { Mode = "mock", InputPaths = ["input"], BaseDirectory = caller });
        Assert.Contains("入力が見つかりません", missing.ErrorMessage);

        // 入力を渡さなければ従来どおり bundle/input
        var def = await runner.RunAsync(new PortableRunOptions { Mode = "mock", BaseDirectory = caller });
        Assert.Equal(1, def.Result!.TotalRecords);
    }
}
