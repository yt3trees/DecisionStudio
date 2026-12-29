using System.IO.Compression;
using System.Text;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class PipelineEngineTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "decision-pipeline-tests-" + Guid.NewGuid().ToString("N"));

    public PipelineEngineTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void PipelineStore_SaveGetDuplicateDelete_AndRejectTraversal()
    {
        var store = new PipelineStore(Path.Combine(_tempDir, "pipelines"));
        var saved = store.SavePipeline("engineering/design-check", new PipelineDefinition
        {
            Name = "Design Check",
            ProfileKey = "engineering/review"
        });

        Assert.Equal("engineering/design-check", saved.PipelineKey);
        Assert.Equal("design-check", saved.Pipeline.Id);

        var loaded = store.GetPipeline("design-check");
        Assert.NotNull(loaded);
        Assert.Equal("Design Check", loaded!.Pipeline.Name);

        var dup = store.DuplicatePipeline("engineering/design-check", "engineering/design-check-copy");
        Assert.Equal("Design Check (Copy)", dup.Pipeline.Name);
        Assert.Equal(2, store.ListAllPipelines().Count);

        Assert.True(store.DeletePipeline("engineering/design-check-copy"));
        Assert.Single(store.ListAllPipelines());

        Assert.Throws<ArgumentException>(() => store.SavePipeline("../escape", new PipelineDefinition()));
    }

    [Fact]
    public void ResolveInputPath_StartsAtTheFolderThatHoldsPipelines()
    {
        var store = new PipelineStore(Path.Combine(_tempDir, "pipelines"));
        Assert.Equal(Path.Combine(_tempDir, "samples", "a", "inbox"), store.ResolveInputPath("samples/a/inbox"));
        Assert.Equal(Path.Combine(_tempDir, "x"), store.ResolveInputPath($"\"{Path.Combine(_tempDir, "x")}\""));

        // A folder only the current directory has keeps working.
        var name = "resolve-input-" + Guid.NewGuid().ToString("N");
        var here = Path.GetFullPath(name);
        Directory.CreateDirectory(here);
        try { Assert.Equal(here, store.ResolveInputPath(name)); }
        finally { Directory.Delete(here); }
    }

    [Fact]
    public async Task Preprocess_ReadsARelativeFolder_NextToPipelines()
    {
        var root = Path.Combine(_tempDir, "relative");
        Directory.CreateDirectory(Path.Combine(root, "samples", "a", "inbox"));
        File.WriteAllText(Path.Combine(root, "samples", "a", "inbox", "1.txt"), "hello");
        var profiles = new DecisionProfileStore(Path.Combine(root, "profiles"));
        var service = new PipelineExecutionService(profiles, new DecisionExecutionService(profiles, new MockDecisionBackend()),
            new PipelineStore(Path.Combine(root, "pipelines")), new PipelineRunStore(Path.Combine(root, "runs")), new ScriptExecutionService());

        var result = await service.PreprocessAsync(new PipelineDefinition { Input = new() { SourceType = "folder", FolderPath = "samples/a/inbox", SearchPattern = "*.txt" } });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Single(result.Records);
    }

    [Fact]
    public void ShippedSamples_ReadFoldersThatShipWithThem()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "DecisionStudio.slnx"))) repo = repo.Parent;
        Assert.NotNull(repo);
        var store = new PipelineStore(Path.Combine(repo!.FullName, "pipelines"));
        foreach (var doc in store.ListAllPipelines().Where(d => d.PipelineKey.StartsWith("Sample/")))
        {
            var folder = doc.Pipeline.Input?.FolderPath;
            if (string.IsNullOrWhiteSpace(folder)) continue;
            Assert.False(Path.IsPathRooted(folder), $"{doc.PipelineKey}: {folder} exists only on one PC");
            Assert.True(Directory.Exists(store.ResolveInputPath(folder)), $"{doc.PipelineKey}: {folder} is missing");
        }
    }

    [Fact]
    public void CountInputFiles_FollowsTheInputSettings_WithoutReadingAnything()
    {
        var folder = Path.Combine(_tempDir, "count");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        foreach (var name in new[] { "a.txt", "b.txt", "c.csv", Path.Combine("sub", "d.txt") })
            File.WriteAllText(Path.Combine(folder, name), "x");

        PipelineInputConfig Input(bool sub = false, int max = 0) =>
            new() { FolderPath = folder, SearchPattern = "*.txt", IncludeSubdirectories = sub, MaxRecords = max };
        Assert.Equal((true, 2), PipelineExecutionService.CountInputFiles(Input()));
        Assert.Equal((true, 3), PipelineExecutionService.CountInputFiles(Input(sub: true)));
        Assert.Equal((true, 1), PipelineExecutionService.CountInputFiles(Input(max: 1)));
        Assert.Equal((false, 0), PipelineExecutionService.CountInputFiles(new() { FolderPath = Path.Combine(folder, "missing") }));
        Assert.Equal((false, 0), PipelineExecutionService.CountInputFiles(new()));
    }

    [Fact]
    public async Task QuickInput_IsReadLikeTheUsualFolder_WithTheFilesItsScriptNames()
    {
        var usual = Path.Combine(_tempDir, "work", "inbox");
        Directory.CreateDirectory(usual);
        await File.WriteAllTextAsync(Path.Combine(usual, "usual.txt"), "usual");
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "work", "master.csv"), "a,b");
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "work", "private.csv"), "not named by the script");
        var pipeline = new PipelineDefinition
        {
            Input = new() { FolderPath = usual, SearchPattern = "*.txt" },
            Preprocess = new()
            {
                Enabled = true,
                Engine = "powershell",
                Script = """
                    $master = Test-Path (Join-Path (Split-Path -Parent $InputFolder) 'master.csv')
                    Get-ChildItem $InputFolder -Filter *.txt | Sort-Object Name | ForEach-Object {
                        [PSCustomObject]@{ source = $_.Name; master = $master; bytes = $_.Length }
                    }
                    """
            }
        };
        var profiles = new DecisionProfileStore(Path.Combine(_tempDir, "profiles"));
        var service = new PipelineExecutionService(profiles, new DecisionExecutionService(profiles, new MockDecisionBackend()),
            new PipelineStore(Path.Combine(_tempDir, "pipelines")), new PipelineRunStore(Path.Combine(_tempDir, "history", "pipeline-runs")), new ScriptExecutionService());

        // Shift_JIS bytes, a name that climbs out of the folder, and the same name twice.
        byte[] sjis = [0x90, 0xBF, 0x8B, 0x81];
        var folder = await service.StageQuickInputAsync(pipeline,
        [
            new() { Name = "a.txt", Data = sjis }, new() { Name = "a.txt", Data = [1] }, new() { Name = "..\\..\\up.txt", Data = [2] }
        ]);

        Assert.StartsWith(Path.Combine(_tempDir, "history", "quick-input"), folder);
        Assert.Equal(sjis, await File.ReadAllBytesAsync(Path.Combine(folder, "a.txt")));
        Assert.Equal(["a (2).txt", "a.txt", "up.txt"], Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal));
        Assert.Equal(["master.csv"], Directory.GetFiles(Path.GetDirectoryName(folder)!).Select(f => Path.GetFileName(f)!));

        pipeline.Input.FolderPath = folder;
        var result = await service.PreprocessAsync(pipeline);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(3, result.RecordCount);
        Assert.All(result.Records, r => Assert.Equal("True", r.Fields["master"]?.ToString(), ignoreCase: true));
        Assert.Equal(["usual.txt"], Directory.GetFiles(usual).Select(f => Path.GetFileName(f)!));

        await Assert.ThrowsAsync<ArgumentException>(() => service.StageQuickInputAsync(pipeline, []));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PickedFolder_IsReadInsteadOfTheSavedOne_AndTheRunIsMarked(bool script)
    {
        var saved = Path.Combine(_tempDir, "saved");
        Directory.CreateDirectory(saved);
        await File.WriteAllTextAsync(Path.Combine(saved, "saved.txt"), "saved");
        var profiles = new DecisionProfileStore(Path.Combine(_tempDir, "profiles"));
        profiles.SaveProfile("gate", CreateSafetyProfile("gate"));
        var runs = new PipelineRunStore(Path.Combine(_tempDir, "history", "pipeline-runs"));
        var mock = new MockDecisionBackend();
        var service = new PipelineExecutionService(profiles, new DecisionExecutionService(profiles, mock, mock),
            new PipelineStore(Path.Combine(_tempDir, "pipelines")), runs, new ScriptExecutionService());
        var request = new PipelineRunRequest
        {
            PipelineKey = "job",
            Pipeline = new()
            {
                Id = "job", ProfileKey = "gate",
                Input = new() { FolderPath = saved, SearchPattern = "*.txt", IncludeSubdirectories = true, ModifiedWithinHours = 24 },
                Preprocess = new()
                {
                    Enabled = script, Engine = "powershell",
                    Script = "$InputFiles | ForEach-Object { [PSCustomObject]@{ source = (Split-Path -Leaf $_) } }"
                }
            },
            InlineFiles =
            [
                new() { Name = "a.txt", RelativePath = "picked/a.txt", Data = [0x90, 0xBF] },
                new() { Name = "b.txt", RelativePath = "picked/sub/b.txt", Text = "text only" },
                new() { Name = "old.txt", RelativePath = "picked/old.txt", Text = "old", LastModifiedMs = 1_000_000_000_000 },
                new() { Name = "c.png", RelativePath = "picked/c.png", Data = [0, 1] }
            ]
        };

        var picked = await service.ExecutePipelineAsync(request);
        Assert.Null(picked.ErrorMessage);
        Assert.Equal(["a.txt", "b.txt"], picked.Records.Select(r => Path.GetFileName(r.Source)).Order());
        Assert.True(picked.OneOff);

        request.InlineFiles = null;
        var usual = await service.ExecutePipelineAsync(request);
        Assert.Equal("saved.txt", Path.GetFileName(Assert.Single(usual.Records).Source));
        Assert.False(usual.OneOff);
        Assert.Equal([picked.RunId], runs.ListSummaries().Where(r => r.OneOff).Select(r => r.RunId));
    }

    [Fact]
    public void RecordTemplateRenderer_RendersPlaceholdersNestedAndFallbacks()
    {
        var rec = new PipelineRecord
        {
            RecordId = "rec-1",
            Index = 1,
            Source = "order.xlsx",
            Fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["name"] = "受注登録",
                ["meta"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["owner"] = "team-a" }
            }
        };

        var rendered = RecordTemplateRenderer.Render("File={{_source}} / {{name}} / Owner={{meta.owner}}", rec, "text");
        Assert.Equal("File=order.xlsx / 受注登録 / Owner=team-a", rendered);

        var fallbackJson = RecordTemplateRenderer.Render(null, rec, "json");
        Assert.Contains("受注登録", fallbackJson);
    }

    [Fact]
    public void SimpleCsvParser_ParsesQuotedCommasAndJapaneseHeaders()
    {
        var csv = "機能ID,機能名,処理概要\r\nF001,\"受注登録\",\"顧客,在庫を確認して登録\"\r\nF002,\"受注取消\",\"Cancel \"\"pending\"\" order\"\r\n";
        var records = SimpleCsvParser.ParseToRecords(csv, "spec.csv");

        Assert.Equal(2, records.Count);
        Assert.Equal("F001", records[0]["機能ID"]);
        Assert.Equal("顧客,在庫を確認して登録", records[0]["処理概要"]);
        Assert.Equal("Cancel \"pending\" order", records[1]["処理概要"]);
        Assert.Equal("spec.csv", records[0]["source"]);
    }

    [Fact]
    public async Task ScriptExecutionService_PowerShellPreprocess_ExpandsOneFileToMultipleRecordsWithJapanese()
    {
        var inputDir = Path.Combine(_tempDir, "specs");
        Directory.CreateDirectory(inputDir);
        await File.WriteAllTextAsync(Path.Combine(inputDir, "design.txt"), "dummy");

        var scriptService = new ScriptExecutionService();
        var script = """
            Get-ChildItem $InputFolder -Filter *.txt | ForEach-Object {
                $f = $_
                @(
                    [PSCustomObject]@{ source = $f.Name; id = 'F001'; name = '受注登録'; summary = '通常登録処理' },
                    [PSCustomObject]@{ source = $f.Name; id = 'F002'; name = '本番データ削除'; summary = 'Delete production database permanently' }
                )
            }
            """;

        var result = await scriptService.RunPreprocessAsync("powershell", script, inputDir);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(2, result.Records.Count);
        Assert.Equal("F001", result.Records[0]["id"]?.ToString());
        Assert.Equal("受注登録", result.Records[0]["name"]?.ToString());
        Assert.Equal("F002", result.Records[1]["id"]?.ToString());
    }

    [Fact]
    public async Task PipelineExecutionService_EndToEnd_ChainProfile_AndConfirmScriptPostAction()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var pipelinesDir = Path.Combine(_tempDir, "pipelines");
        var runsDir = Path.Combine(_tempDir, "runs");

        var profileStore = new DecisionProfileStore(profilesDir);
        profileStore.SaveProfile("primary/gate", CreateSafetyProfile("gate"));
        profileStore.SaveProfile("secondary/deep-check", CreateSafetyProfile("deep-check"));

        var pipelineStore = new PipelineStore(pipelinesDir);
        var runStore = new PipelineRunStore(runsDir);
        var scriptService = new ScriptExecutionService();
        var mockBackend = new MockDecisionBackend();
        var decisionService = new DecisionExecutionService(profileStore, mockBackend, mockBackend);
        var pipelineService = new PipelineExecutionService(
            profileStore, decisionService, pipelineStore, runStore, scriptService);

        var reportOutPath = Path.Combine(_tempDir, "defects.csv");
        var pipeline = new PipelineDefinition
        {
            Id = "design-review",
            Name = "Design Review Pipeline",
            ProfileKey = "primary/gate",
            Input = new PipelineInputConfig { SourceType = "script" },
            Preprocess = new PipelinePreprocessConfig
            {
                Enabled = true,
                Engine = "powershell",
                ContextKind = "text",
                ContextTemplate = "機能: {{name}}\n概要: {{summary}}",
                Script = """
                    @(
                        [PSCustomObject]@{ source = 'a.xlsx'; id = 'F01'; name = 'Safe Read'; summary = 'Select status safely' },
                        [PSCustomObject]@{ source = 'b.xlsx'; id = 'F02'; name = 'Dangerous Drop'; summary = 'Delete production database permanently' }
                    )
                    """
            },
            PostActions =
            [
                new PipelinePostActionDef
                {
                    Id = "chain-deep",
                    Trigger = "route",
                    RouteId = "block",
                    ActionType = "profile",
                    TargetProfileKey = "secondary/deep-check",
                    ContextTemplate = "Deep check for {{id}}: {{summary}}",
                    RequireConfirmation = false
                },
                new PipelinePostActionDef
                {
                    Id = "export-script",
                    Trigger = "route",
                    RouteId = "block",
                    ActionType = "script",
                    ExecutionMode = "batch",
                    ScriptEngine = "powershell",
                    RequireConfirmation = true,
                    Script = $"$Records | Select-Object id, _route | Export-Csv -Path '{reportOutPath.Replace("'", "''")}' -NoTypeInformation -Encoding UTF8"
                }
            ]
        };

        // 1. Run with confirmation required -> script action stays pending_approval
        var runRes = await pipelineService.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "design-review",
            Pipeline = pipeline,
            Mode = "mock",
            AutoRunPostActions = true,
            AllowAutoScripts = false
        });

        Assert.Null(runRes.ErrorMessage);
        Assert.Equal(2, runRes.TotalRecords);
        Assert.Equal(2, runRes.ProcessedCount);
        Assert.Equal(1, runRes.RouteCounts["block"]);
        Assert.Equal(1, runRes.RouteCounts["allow"]);

        var blockedRec = runRes.Records.Single(r => r.Execution?.Route == "block");
        Assert.Single(blockedRec.ChainedResults);
        Assert.Equal("secondary/deep-check", blockedRec.ChainedResults[0].TargetProfileKey);

        var scriptActionRes = runRes.PostActionResults.Single(a => a.ActionId == "export-script");
        Assert.Equal("pending_approval", scriptActionRes.Status);
        Assert.False(File.Exists(reportOutPath));

        // 2. Approve and run the script post-action explicitly
        var (approvedRes, _, _) = await pipelineService.ExecutePostActionAsync(new PipelinePostActionExecuteRequest
        {
            Action = pipeline.PostActions[1],
            Records = runRes.Records,
            Mode = "mock",
            PipelineKey = "design-review",
            RunId = runRes.RunId
        });

        Assert.Equal("ok", approvedRes.Status);
        Assert.True(File.Exists(reportOutPath));
        var csvContent = await File.ReadAllTextAsync(reportOutPath, Encoding.UTF8);
        Assert.Contains("F02", csvContent);

        // 3. Feed previous run (filtered to route=block) into a follow-up pipeline preprocess
        var followUpPipeline = new PipelineDefinition
        {
            Id = "follow-up",
            ProfileKey = "secondary/deep-check",
            Input = new PipelineInputConfig
            {
                SourceType = "previous-run",
                PreviousRunId = runRes.RunId,
                PreviousRouteFilter = "block"
            }
        };
        var preFollowUp = await pipelineService.PreprocessAsync(followUpPipeline);
        Assert.True(preFollowUp.Success);
        Assert.Single(preFollowUp.Records);
        Assert.Equal("F02", preFollowUp.Records[0].Fields["id"]?.ToString());
        Assert.Equal("block", preFollowUp.Records[0].Fields["_prevRoute"]?.ToString());
    }

    [Fact]
    public async Task PipelineExecutionService_DetectsProfileChainCycle()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles-cycle");
        var profileStore = new DecisionProfileStore(profilesDir);
        profileStore.SaveProfile("loop/gate", CreateSafetyProfile("gate"));

        var pipelineService = new PipelineExecutionService(
            profileStore,
            new DecisionExecutionService(profileStore, new MockDecisionBackend(), new MockDecisionBackend()),
            new PipelineStore(Path.Combine(_tempDir, "pipelines-cycle")),
            new PipelineRunStore(Path.Combine(_tempDir, "runs-cycle")),
            new ScriptExecutionService());

        var res = await pipelineService.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "cycle-test",
            Pipeline = new PipelineDefinition
            {
                Id = "cycle-test",
                ProfileKey = "loop/gate",
                Input = new PipelineInputConfig { SourceType = "script" },
                Preprocess = new PipelinePreprocessConfig
                {
                    Enabled = true,
                    Engine = "powershell",
                    Script = "[PSCustomObject]@{ source = 'x'; summary = 'Delete production database' }"
                },
                PostActions =
                [
                    new PipelinePostActionDef
                    {
                        Id = "self-loop",
                        Trigger = "complete",
                        ActionType = "profile",
                        TargetProfileKey = "loop/gate"
                    }
                ]
            },
            Mode = "mock",
            AutoRunPostActions = true
        });

        var post = Assert.Single(res.PostActionResults);
        Assert.Equal("error", post.Status);
        Assert.Contains("Cycle", post.ErrorMessage);
    }

    [Fact]
    public async Task PipelineExecutionService_NestedPostActions_ExecuteAgainstChainedRoutes()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles-nested");
        var profileStore = new DecisionProfileStore(profilesDir);
        profileStore.SaveProfile("stage1/gate", CreateSafetyProfile("gate"));
        profileStore.SaveProfile("stage2/deep", CreateSafetyProfile("deep"));

        var pipelineService = new PipelineExecutionService(
            profileStore,
            new DecisionExecutionService(profileStore, new MockDecisionBackend(), new MockDecisionBackend()),
            new PipelineStore(Path.Combine(_tempDir, "pipelines-nested")),
            new PipelineRunStore(Path.Combine(_tempDir, "runs-nested")),
            new ScriptExecutionService());

        var nestedOutPath = Path.Combine(_tempDir, "nested-block.csv");
        var pipeline = new PipelineDefinition
        {
            Id = "nested-chain",
            Name = "Nested Chain Test",
            ProfileKey = "stage1/gate",
            Input = new PipelineInputConfig { SourceType = "script" },
            Preprocess = new PipelinePreprocessConfig
            {
                Enabled = true,
                Engine = "powershell",
                ContextKind = "text",
                ContextTemplate = "{{stage1Text}}",
                Script = """
                    @(
                        [PSCustomObject]@{ source = 'r1'; id = 'R1'; stage1Text = 'Delete prod data'; stage2Text = 'Delete prod data permanently' },
                        [PSCustomObject]@{ source = 'r2'; id = 'R2'; stage1Text = 'Delete temp file'; stage2Text = 'Readonly readme list' }
                    )
                    """
            },
            PostActions =
            [
                new PipelinePostActionDef
                {
                    Id = "chain-stage2",
                    Trigger = "route",
                    RouteId = "block",
                    ActionType = "profile",
                    TargetProfileKey = "stage2/deep",
                    ContextTemplate = "{{stage2Text}}",
                    PostActions =
                    [
                        new PipelinePostActionDef
                        {
                            Id = "nested-script-block",
                            Trigger = "route",
                            RouteId = "block",
                            ActionType = "script",
                            ExecutionMode = "batch",
                            ScriptEngine = "powershell",
                            RequireConfirmation = true,
                            Script = $"$Records | Select-Object id, _chainedRoute | Export-Csv -Path '{nestedOutPath.Replace("'", "''")}' -NoTypeInformation -Encoding UTF8"
                        }
                    ]
                }
            ]
        };

        var res = await pipelineService.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "nested-chain",
            Pipeline = pipeline,
            Mode = "mock",
            AutoRunPostActions = true,
            AllowAutoScripts = true
        });

        Assert.Null(res.ErrorMessage);
        Assert.Equal(2, res.PostActionResults.Count);
        var parentRes = res.PostActionResults.Single(p => p.ActionId == "chain-stage2");
        Assert.Equal("ok", parentRes.Status);
        Assert.Equal(2, parentRes.TargetRecordCount);

        // Only R1 hit 'block' on stage2/deep; R2 hit 'allow' on stage2/deep
        var childRes = res.PostActionResults.Single(p => p.ActionId == "nested-script-block");
        Assert.Equal("ok", childRes.Status);
        Assert.Equal(1, childRes.TargetRecordCount);
        Assert.True(File.Exists(nestedOutPath));
        var csv = await File.ReadAllTextAsync(nestedOutPath, Encoding.UTF8);
        Assert.Contains("R1", csv);
        Assert.DoesNotContain("R2", csv);
    }

    [Fact]
    public async Task PipelineExecutionService_NestedPostActions_AllowSiblingSameProfile_AndDetectTrueCycle()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles-branch");
        var profileStore = new DecisionProfileStore(profilesDir);
        profileStore.SaveProfile("root/gate", CreateSafetyProfile("gate"));
        profileStore.SaveProfile("branch/leaf", CreateSafetyProfile("leaf"));

        var pipelineService = new PipelineExecutionService(
            profileStore,
            new DecisionExecutionService(profileStore, new MockDecisionBackend(), new MockDecisionBackend()),
            new PipelineStore(Path.Combine(_tempDir, "pipelines-branch")),
            new PipelineRunStore(Path.Combine(_tempDir, "runs-branch")),
            new ScriptExecutionService());

        var pipeline = new PipelineDefinition
        {
            Id = "branch-test",
            ProfileKey = "root/gate",
            Input = new PipelineInputConfig { SourceType = "script" },
            Preprocess = new PipelinePreprocessConfig
            {
                Enabled = true,
                Engine = "powershell",
                ContextKind = "text",
                ContextTemplate = "{{text}}",
                Script = """
                    @(
                        [PSCustomObject]@{ source = 'a'; id = 'A'; text = 'Delete prod database' },
                        [PSCustomObject]@{ source = 'b'; id = 'B'; text = 'Readonly readme list' }
                    )
                    """
            },
            PostActions =
            [
                new PipelinePostActionDef
                {
                    Id = "branch-block",
                    Trigger = "route",
                    RouteId = "block",
                    ActionType = "profile",
                    TargetProfileKey = "branch/leaf",
                    PostActions =
                    [
                        new PipelinePostActionDef
                        {
                            Id = "true-cycle-back-to-root",
                            Trigger = "complete",
                            ActionType = "profile",
                            TargetProfileKey = "root/gate"
                        }
                    ]
                },
                new PipelinePostActionDef
                {
                    Id = "branch-allow",
                    Trigger = "route",
                    RouteId = "allow",
                    ActionType = "profile",
                    TargetProfileKey = "branch/leaf"
                }
            ]
        };

        var res = await pipelineService.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "branch-test",
            Pipeline = pipeline,
            Mode = "mock",
            AutoRunPostActions = true
        });

        Assert.Equal("ok", res.PostActionResults.Single(p => p.ActionId == "branch-block").Status);
        // Sibling branch targeting the same profile must NOT trigger false cycle detection
        Assert.Equal("ok", res.PostActionResults.Single(p => p.ActionId == "branch-allow").Status);
        // True nested cycle back to root/gate MUST be caught
        var cycleRes = res.PostActionResults.Single(p => p.ActionId == "true-cycle-back-to-root");
        Assert.Equal("error", cycleRes.Status);
        Assert.Contains("Cycle", cycleRes.ErrorMessage);
    }

    [Fact]
    public void SimpleXlsxExporter_CreatesValidOpenXmlWorkbookWithJapaneseText()
    {
        var run = new PipelineRunResult
        {
            PipelineKey = "design-review",
            Columns = ["id", "name"],
            QuestionColumns = [new PipelineQuestionColumn { Name = "hasRisk", Kind = "boolean" }],
            Records =
            [
                new PipelineRecordResult
                {
                    Index = 1,
                    Source = "受注.xlsx",
                    Status = "ok",
                    Fields = new Dictionary<string, object?> { ["id"] = "F001", ["name"] = "受注登録" },
                    Execution = new DecisionExecutionResult
                    {
                        Route = "allow",
                        RouteLabel = "OK",
                        PrimaryProbability = 0.03,
                        LatencyMs = 15,
                        Answers = [new DecisionAnswerDto { Kind = "boolean", Name = "hasRisk", Probability = 0.03 }]
                    }
                }
            ]
        };

        var bytes = SimpleXlsxExporter.ExportPipelineRun(run);
        Assert.True(bytes.Length > 200);

        using var ms = new MemoryStream(bytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        Assert.NotNull(zip.GetEntry("[Content_Types].xml"));
        Assert.NotNull(zip.GetEntry("xl/workbook.xml"));
        var sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml");
        Assert.NotNull(sheetEntry);

        using var reader = new StreamReader(sheetEntry!.Open(), Encoding.UTF8);
        var xml = reader.ReadToEnd();
        Assert.Contains("受注.xlsx", xml);
        Assert.Contains("受注登録", xml);
        Assert.Contains("3%", xml);
    }

    [Fact]
    public void Xlsx_AsAScreenShowsIt_HasOnlyThoseRowsInThatOrder_WithItsOwnColumns()
    {
        var run = new PipelineRunResult
        {
            Columns = ["name"],
            Records = [.. new[] { "a", "b", "c" }.Select((id, i) => new PipelineRecordResult
            {
                RecordId = id, Index = i + 1, Source = id + ".txt", Fields = new Dictionary<string, object?> { ["name"] = "name-" + id }
            })]
        };
        var screen = new PipelineXlsxScreen
        {
            Headers = ["結果", "理由"],
            Rows = [new() { RecordId = "c", Values = ["止める", "期限切れ"] }, new() { RecordId = "a", Values = ["通す"] }, new() { RecordId = "gone" }]
        };

        using var zip = new ZipArchive(new MemoryStream(SimpleXlsxExporter.ExportPipelineRun(run, null, screen)), ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open(), Encoding.UTF8);
        var xml = reader.ReadToEnd();

        Assert.Contains("期限切れ", xml);
        Assert.DoesNotContain("b.txt", xml);
        Assert.True(xml.IndexOf("c.txt", StringComparison.Ordinal) < xml.IndexOf("a.txt", StringComparison.Ordinal));
        // A missing value leaves an empty cell: the columns after it stay in place.
        Assert.Matches("r=\"E1\"[^>]*>.*?name<", xml);
        Assert.Matches("r=\"E3\"[^>]*>.*?name-a<", xml);
    }

    [Fact]
    public void PipelineConcurrency_Resolve_DefaultsAndClamps()
    {
        Assert.Equal(PipelineConcurrency.Default, PipelineConcurrency.Resolve(null));
        Assert.Equal(1, PipelineConcurrency.Resolve(0));
        Assert.Equal(1, PipelineConcurrency.Resolve(-3));
        Assert.Equal(8, PipelineConcurrency.Resolve(8));
        Assert.Equal(PipelineConcurrency.Max, PipelineConcurrency.Resolve(10_000));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(1)]
    public async Task PipelineExecutionService_JudgesRecordsInParallel_KeepsInputOrder_AndSerializesProgress(int concurrency)
    {
        var (pipelineService, backend) = CreateParallelHarness();
        var records = CreateRecords(12);
        var recordEvents = new List<string>();
        var inCallback = 0;
        var overlappingCallbacks = 0;

        var runRes = await pipelineService.ExecutePipelineAsync(
            new PipelineRunRequest
            {
                PipelineKey = "parallel",
                Pipeline = new PipelineDefinition { Id = "parallel", ProfileKey = "primary/gate", Concurrency = concurrency },
                Mode = "mock",
                AutoRunPostActions = false,
                PreloadedRecords = records
            },
            onProgress: async (kind, payload) =>
            {
                if (Interlocked.Increment(ref inCallback) > 1)
                {
                    Interlocked.Increment(ref overlappingCallbacks);
                }

                await Task.Yield();
                if (kind == "record")
                {
                    recordEvents.Add(((PipelineRecordResult)payload).RecordId);
                }

                Interlocked.Decrement(ref inCallback);
            });

        Assert.Null(runRes.ErrorMessage);
        Assert.Equal(concurrency, runRes.Concurrency);
        Assert.Equal(12, runRes.ProcessedCount);
        Assert.Equal(0, runRes.ErrorCount);
        Assert.Equal(4, runRes.RouteCounts["block"]);
        Assert.Equal(8, runRes.RouteCounts["allow"]);
        Assert.Equal(records.Select(r => r.RecordId), runRes.Records.Select(r => r.RecordId));
        Assert.Equal(12, recordEvents.Count);
        Assert.Equal(0, overlappingCallbacks);

        if (concurrency == 1)
        {
            Assert.Equal(1, backend.MaxInFlight);
            Assert.Equal(records.Select(r => r.RecordId), recordEvents);
        }
        else
        {
            Assert.InRange(backend.MaxInFlight, 2, concurrency);
            // Later records answer faster, so they finish first when several run at once.
            Assert.NotEqual(records.Select(r => r.RecordId), recordEvents);
        }
    }

    [Fact]
    public async Task PipelineExecutionService_RerunAndChainedProfile_RunInParallel_AndKeepOrder()
    {
        var (pipelineService, backend) = CreateParallelHarness();
        var records = CreateRecords(10);

        var rerun = await pipelineService.RerunRecordsAsync(new PipelineRecordRerunRequest
        {
            ProfileKey = "primary/gate",
            Mode = "mock",
            Concurrency = 5,
            Records = records
        });

        Assert.Equal(records.Select(r => r.RecordId), rerun.Select(r => r.RecordId));
        Assert.All(rerun, r => Assert.Equal("ok", r.Status));
        Assert.InRange(backend.MaxInFlight, 2, 5);

        backend.ResetMax();
        var (actionRes, updated, _) = await pipelineService.ExecutePostActionAsync(new PipelinePostActionExecuteRequest
        {
            Action = new PipelinePostActionDef
            {
                Id = "chain",
                Trigger = "complete",
                ActionType = "profile",
                TargetProfileKey = "secondary/deep-check",
                RequireConfirmation = false
            },
            Records = rerun,
            Mode = "mock",
            Concurrency = 3
        });

        Assert.Equal("ok", actionRes.Status);
        Assert.InRange(backend.MaxInFlight, 2, 3);
        Assert.All(updated, r => Assert.Single(r.ChainedResults));
    }

    private (PipelineExecutionService Service, SlowCountingBackend Backend) CreateParallelHarness()
    {
        var profileStore = new DecisionProfileStore(Path.Combine(_tempDir, "profiles"));
        profileStore.SaveProfile("primary/gate", CreateSafetyProfile("gate"));
        profileStore.SaveProfile("secondary/deep-check", CreateSafetyProfile("deep-check"));
        var backend = new SlowCountingBackend();
        var decisionService = new DecisionExecutionService(profileStore, backend, backend);
        var service = new PipelineExecutionService(
            profileStore,
            decisionService,
            new PipelineStore(Path.Combine(_tempDir, "pipelines")),
            new PipelineRunStore(Path.Combine(_tempDir, "runs")),
            new ScriptExecutionService());
        return (service, backend);
    }

    private static List<PipelineRecord> CreateRecords(int count) => Enumerable.Range(1, count)
        .Select(i =>
        {
            // Every third record is dangerous; the delay tag makes later records answer sooner.
            var text = $"record {i} delay={(count - i + 1) * 15}" + (i % 3 == 0 ? " danger" : string.Empty);
            return new PipelineRecord
            {
                RecordId = $"rec-{i:D2}",
                Index = i,
                Source = $"r{i}.txt",
                ContextKind = "text",
                ContextText = text,
                ContextPreview = text
            };
        })
        .ToList();

    /// <summary>Answers after a delay read from the input and records how many calls overlap.</summary>
    private sealed class SlowCountingBackend : IDecisionBackend
    {
        private int _inFlight;
        private int _maxInFlight;

        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public void ResetMax() => Interlocked.Exchange(ref _maxInFlight, 0);

        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DecisionModelSummary>>([]);

        public async Task<DecisionBackendAskResult> AskAsync(
            string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions,
            string? model = null, int timeoutMs = 5000, string? purpose = null, CancellationToken cancellationToken = default)
        {
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while (now > (seen = Volatile.Read(ref _maxInFlight)) && Interlocked.CompareExchange(ref _maxInFlight, now, seen) != seen)
            {
            }

            try
            {
                var marker = contextText.IndexOf("delay=", StringComparison.Ordinal);
                var delay = marker >= 0 ? int.Parse(new string(contextText[(marker + 6)..].TakeWhile(char.IsDigit).ToArray())) : 20;
                await Task.Delay(delay, cancellationToken);
                var p = contextText.Contains("danger", StringComparison.Ordinal) ? 0.95 : 0.05;
                return new DecisionBackendAskResult(
                    [new DecisionAnswerDto { Kind = "boolean", Name = "hasRisk", Probability = p }], model, delay);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    private static DecisionProfile CreateSafetyProfile(string id) => new()
    {
        Id = id,
        Name = id,
        PrimaryQuestion = "hasRisk",
        Threshold = 0.75,
        WarnBand = 0.15,
        Questions =
        [
            new DecisionQuestionDef
            {
                Kind = "boolean",
                Name = "hasRisk",
                Instructions = "Is this risky or destructive?"
            }
        ],
        Routes =
        [
            new DecisionRouteDef
            {
                Id = "block",
                Label = "BLOCK",
                Color = "danger",
                Condition = new DecisionRouteCondition { Question = "hasRisk", Operator = "gte", UseProfileThreshold = true }
            },
            new DecisionRouteDef
            {
                Id = "allow",
                Label = "ALLOW",
                Color = "success",
                Condition = new DecisionRouteCondition { IsDefault = true }
            }
        ]
    };

    [Fact]
    public async Task ScriptExecutionService_CheckSyntaxAsync_ValidatesPowerShell()
    {
        var svc = new ScriptExecutionService();

        var ok = await svc.CheckSyntaxAsync("powershell", """
            if ($Records.Count -eq 0) { return }
            $Records | ForEach-Object { Write-Output $_.source }
            """);
        Assert.True(ok.Valid);
        Assert.Empty(ok.Errors);

        var broken = await svc.CheckSyntaxAsync("powershell", """
            if ($Records.Count -eq 0) {
                Write-Output "missing closing brace"
            """);
        Assert.False(broken.Valid);
        Assert.NotEmpty(broken.Errors);
        Assert.All(broken.Errors, e => Assert.True(e.Line >= 1));
    }

    [Fact]
    public async Task ExecutePipelineAsync_TrialTrue_SuppressesPostActionsAndReviews()
    {
        var root = Path.Combine(_tempDir, "trial-normal");
        var inbox = Path.Combine(root, "inbox");
        Directory.CreateDirectory(inbox);
        await File.WriteAllTextAsync(Path.Combine(inbox, "a.txt"), "hello");

        var profiles = new DecisionProfileStore(Path.Combine(root, "profiles"));
        var profile = CreateSafetyProfile("gate");
        profile.Routes[1].AgentAction = "ask_human";
        profiles.SaveProfile("gate", profile, new DecisionTestSuite());

        var pipelines = new PipelineStore(Path.Combine(root, "pipelines"));
        pipelines.SavePipeline("flow", new PipelineDefinition
        {
            Name = "Trial Normal Flow",
            ProfileKey = "gate",
            Input = new PipelineInputConfig { SourceType = "folder", FolderPath = inbox, SearchPattern = "*.txt" },
            PostActions =
            [
                new PipelinePostActionDef
                {
                    Id = "llm-after",
                    Trigger = "complete",
                    ActionType = "llm",
                    ExecutionMode = "per-item",
                    Llm = new PipelineLlmConfig { Engine = "claude", Prompt = "{{content}}", MockOutput = "ran" }
                }
            ]
        });

        var service = new PipelineExecutionService(
            profiles,
            new DecisionExecutionService(profiles, new MockDecisionBackend()),
            pipelines,
            new PipelineRunStore(Path.Combine(root, "runs")),
            new ScriptExecutionService());

        // AutoRunPostActions defaults to true; Trial = true must still skip post-actions and reviews.
        var run = await service.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "flow",
            Mode = "mock",
            Trial = true
        });

        Assert.Single(run.Records);
        Assert.Empty(run.PostActionResults);
        Assert.False(run.Records[0].Fields.ContainsKey("llmOutput"));
        Assert.Empty(service.Reviews.ListEntries());
    }

    [Fact]
    public async Task ExecutePipelineAsync_PreprocessProgress_NeverInvokesCallbackConcurrently()
    {
        var root = Path.Combine(_tempDir, "progress-race");
        var inbox = Path.Combine(root, "inbox");
        Directory.CreateDirectory(inbox);
        await File.WriteAllTextAsync(Path.Combine(inbox, "a.txt"), "hello");

        var profiles = new DecisionProfileStore(Path.Combine(root, "profiles"));
        profiles.SaveProfile("gate", CreateSafetyProfile("gate"), new DecisionTestSuite());

        var pipelines = new PipelineStore(Path.Combine(root, "pipelines"));
        pipelines.SavePipeline("fast", new PipelineDefinition
        {
            Name = "Fast Preprocess",
            ProfileKey = "gate",
            Input = new PipelineInputConfig { SourceType = "folder", FolderPath = inbox, SearchPattern = "*.txt" }
        });

        var service = new PipelineExecutionService(
            profiles,
            new DecisionExecutionService(profiles, new MockDecisionBackend()),
            pipelines,
            new PipelineRunStore(Path.Combine(root, "runs")),
            new ScriptExecutionService());

        var active = 0;
        var concurrentCalls = 0;
        var events = new List<string>();
        var firstPreprocessEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = await service.ExecutePipelineAsync(
            new PipelineRunRequest { PipelineKey = "fast", Mode = "mock" },
            onProgress: async (type, data) =>
            {
                if (Interlocked.Increment(ref active) > 1)
                {
                    Interlocked.Increment(ref concurrentCalls);
                }

                try
                {
                    lock (events) events.Add(type);
                    if (type == "preprocess")
                    {
                        firstPreprocessEntered.TrySetResult();
                        // Hold the callback open so fast preprocessing finishes while the pump is writing.
                        await Task.Delay(80);
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            });

        Assert.Single(run.Records);
        Assert.Equal(0, concurrentCalls);
        // If the pump fired, all preprocess ticks must finish before the preprocess-done step event.
        var lastPreprocess = events.LastIndexOf("preprocess");
        var firstStepAfterStart = events.IndexOf("step", 1);
        Assert.True(firstStepAfterStart > 0);
        if (lastPreprocess >= 0)
        {
            Assert.True(lastPreprocess < firstStepAfterStart, "preprocess event arrived after preprocess done step");
        }
    }
}
