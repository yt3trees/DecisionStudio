using System.IO.Compression;
using System.Text;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class PipelineBranchTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "decision-branch-tests-" + Guid.NewGuid().ToString("N"));

    public PipelineBranchTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup races on Windows.
        }
    }

    [Fact]
    public void EvaluateBranch_HandlesStringNumericCompoundNestedJsonAndDefaultPriority()
    {
        var branches = new List<PipelineBranchDef>
        {
            new()
            {
                Id = "disabled-branch",
                Label = "Disabled",
                Enabled = false,
                Condition = new DecisionRouteCondition { Input = "category", Operator = "eq", StringValue = "travel" }
            },
            new()
            {
                Id = "default-branch",
                Label = "Default",
                Condition = new DecisionRouteCondition { IsDefault = true }
            },
            new()
            {
                Id = "high-entertainment",
                Label = "High Entertainment",
                Condition = new DecisionRouteCondition
                {
                    All =
                    [
                        new DecisionRouteCondition { Input = "category", Operator = "eq", StringValue = "entertainment" },
                        new DecisionRouteCondition { Input = "amount", Operator = "gte", Value = 50000 }
                    ]
                }
            },
            new()
            {
                Id = "duplicate-or-missing",
                Label = "Mechanical Hold",
                Condition = new DecisionRouteCondition
                {
                    Any =
                    [
                        new DecisionRouteCondition { Input = "checks.isDuplicate", Operator = "eq", StringValue = "true" },
                        new DecisionRouteCondition { Input = "checks.missingFields", Operator = "gte", Value = 1 }
                    ]
                }
            },
            new()
            {
                Id = "contains-urgent",
                Label = "Urgent Note",
                Condition = new DecisionRouteCondition { Input = "memo", Operator = "contains", StringValue = "urgent" }
            },
            new()
            {
                Id = "source-match",
                Label = "Specific File",
                Condition = new DecisionRouteCondition { Input = "_source", Operator = "eq", StringValue = "special.csv" }
            }
        };

        var r1 = Record("r1", "claims.csv", new Dictionary<string, object?> { ["category"] = "ENTERTAINMENT", ["amount"] = "75000" });
        Assert.Equal("high-entertainment", RouteEvaluator.EvaluateBranch(branches, r1)?.Id);

        // Nested checks coming from a JSON string field
        var r2 = Record("r2", "claims.csv", new Dictionary<string, object?>
        {
            ["category"] = "travel",
            ["amount"] = 10000,
            ["checks"] = """{"isDuplicate":false,"missingFields":["receipt"]}"""
        });
        Assert.Equal("duplicate-or-missing", RouteEvaluator.EvaluateBranch(branches, r2)?.Id);

        // Substring match (contains)
        var r3 = Record("r3", "claims.csv", new Dictionary<string, object?> { ["category"] = "travel", ["memo"] = "Please URGENT review" });
        Assert.Equal("contains-urgent", RouteEvaluator.EvaluateBranch(branches, r3)?.Id);

        // Reserved _source metadata
        var r4 = Record("r4", "special.csv", new Dictionary<string, object?> { ["category"] = "travel" });
        Assert.Equal("source-match", RouteEvaluator.EvaluateBranch(branches, r4)?.Id);

        // Non-matching falls back to isDefault even when isDefault appears earlier in list
        var r5 = Record("r5", "claims.csv", new Dictionary<string, object?> { ["category"] = "travel", ["amount"] = 12000 });
        Assert.Equal("default-branch", RouteEvaluator.EvaluateBranch(branches, r5)?.Id);

        // Null / missing value never falsely matches neq or numeric comparison
        var neqOnly = new List<PipelineBranchDef>
        {
            new() { Id = "neq", Condition = new DecisionRouteCondition { Input = "missingField", Operator = "neq", StringValue = "x" } }
        };
        Assert.Null(RouteEvaluator.EvaluateBranch(neqOnly, r5));
    }

    [Fact]
    public void EvaluateBranch_FallsBackToJsonContextTextWhenFieldNotInRootDictionary()
    {
        var branches = new List<PipelineBranchDef>
        {
            new()
            {
                Id = "bad-total",
                Label = "Bad Total",
                Condition = new DecisionRouteCondition { Input = "checks.totalMatches", Operator = "eq", StringValue = "false" }
            }
        };

        var rec = new PipelineRecord
        {
            RecordId = "inv-1",
            Index = 1,
            Source = "inv1.txt",
            Fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["raw"] = "text" },
            ContextKind = "json",
            ContextText = """{"checks":{"totalMatches":false},"body":"Invoice 1"}"""
        };

        Assert.Equal("bad-total", RouteEvaluator.EvaluateBranch(branches, rec)?.Id);
    }

    [Fact]
    public async Task ExecuteBranchedPipeline_RoutesAcrossProfiles_SkipsAiWithZeroCalls_AndRunsScopedAndGlobalPostActions()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var pipelinesDir = Path.Combine(_tempDir, "pipelines");
        var runsDir = Path.Combine(_tempDir, "runs");

        var profileStore = new DecisionProfileStore(profilesDir);
        profileStore.SaveProfile("finance/travel", CreateSimpleProfile("travel", "Travel Check"));
        profileStore.SaveProfile("finance/entertainment", CreateSimpleProfile("entertainment", "Entertainment Check"));

        var spy = new SpyDecisionBackend();
        var decisionService = new DecisionExecutionService(profileStore, spy, spy);
        var pipelineStore = new PipelineStore(pipelinesDir);
        var runStore = new PipelineRunStore(runsDir);
        var scriptService = new ScriptExecutionService();
        var pipelineService = new PipelineExecutionService(profileStore, decisionService, pipelineStore, runStore, scriptService);

        var skipCsv = Path.Combine(_tempDir, "skip-out.txt");
        var travelHoldCsv = Path.Combine(_tempDir, "travel-hold.txt");
        var allSummaryCsv = Path.Combine(_tempDir, "all-complete.txt");

        var pipeline = new PipelineDefinition
        {
            Id = "expense-branched",
            Name = "Branched Expense Check",
            Concurrency = 3,
            Input = new PipelineInputConfig { SourceType = "script" },
            Preprocess = new PipelinePreprocessConfig
            {
                Enabled = true,
                Engine = "powershell",
                ContextKind = "text",
                ContextTemplate = "Default: {{id}} {{category}} {{amount}}"
            },
            Branches =
            [
                new PipelineBranchDef
                {
                    Id = "auto-skip",
                    Label = "Auto Approve (No AI)",
                    Color = "success",
                    Condition = new DecisionRouteCondition { Input = "amount", Operator = "lt", Value = 5000 },
                    ProfileKey = null,
                    PostActions =
                    [
                        new PipelinePostActionDef
                        {
                            Id = "skip-export",
                            Trigger = "complete",
                            ActionType = "script",
                            ExecutionMode = "batch",
                            RequireConfirmation = false,
                            ScriptEngine = "powershell",
                            Script = $"$lines = $Records | ForEach-Object {{ \"$($_._recordId)|$($_._branch)|$($_._skippedAi)\" }}; Set-Content -Path '{skipCsv}' -Value $lines -Encoding UTF8"
                        }
                    ]
                },
                new PipelineBranchDef
                {
                    Id = "travel-branch",
                    Label = "Travel",
                    Color = "info",
                    Condition = new DecisionRouteCondition { Input = "category", Operator = "eq", StringValue = "travel" },
                    ProfileKey = "finance/travel",
                    ContextTemplate = "TRAVEL_TMPL: {{id}} {{note}}",
                    PostActions =
                    [
                        new PipelinePostActionDef
                        {
                            Id = "travel-hold-export",
                            Trigger = "route",
                            RouteId = "hold",
                            ActionType = "script",
                            ExecutionMode = "batch",
                            RequireConfirmation = false,
                            ScriptEngine = "powershell",
                            Script = $"$lines = $Records | ForEach-Object {{ \"$($_._recordId)|$($_._profileKey)|$($_._route)\" }}; Set-Content -Path '{travelHoldCsv}' -Value $lines -Encoding UTF8"
                        }
                    ]
                },
                new PipelineBranchDef
                {
                    Id = "entertainment-branch",
                    Label = "Entertainment",
                    Color = "warn",
                    Condition = new DecisionRouteCondition { Input = "category", Operator = "eq", StringValue = "entertainment" },
                    ProfileKey = "finance/entertainment",
                    ContextTemplate = "ENT_TMPL: {{id}} {{note}}"
                }
            ],
            PostActions =
            [
                new PipelinePostActionDef
                {
                    Id = "global-summary",
                    Trigger = "complete",
                    ActionType = "script",
                    ExecutionMode = "batch",
                    RequireConfirmation = false,
                    ScriptEngine = "powershell",
                    Script = $"$lines = $Records | ForEach-Object {{ \"$($_._recordId)|$($_._branch)\" }}; Set-Content -Path '{allSummaryCsv}' -Value $lines -Encoding UTF8"
                }
            ]
        };

        var preloaded = new List<PipelineRecord>
        {
            Record("rec-1", "claims.csv", new Dictionary<string, object?> { ["id"] = "C1", ["category"] = "travel", ["amount"] = 3000, ["note"] = "Train" }, 1),
            Record("rec-2", "claims.csv", new Dictionary<string, object?> { ["id"] = "C2", ["category"] = "travel", ["amount"] = 25000, ["note"] = "RISKY_TRIP" }, 2),
            Record("rec-3", "claims.csv", new Dictionary<string, object?> { ["id"] = "C3", ["category"] = "entertainment", ["amount"] = 40000, ["note"] = "RISKY_DINNER" }, 3),
            Record("rec-4", "claims.csv", new Dictionary<string, object?> { ["id"] = "C4", ["category"] = "unknown-other", ["amount"] = 20000, ["note"] = "Other" }, 4)
        };

        // 1. DryRun verifies deterministic routing and zero AI calls
        var dry = await pipelineService.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "expense-branched",
            Pipeline = pipeline,
            PreloadedRecords = preloaded,
            DryRun = true,
            Mode = "mock"
        });

        Assert.Empty(spy.Calls);
        Assert.True(dry.HasBranches);
        Assert.Equal(4, dry.TotalRecords);
        Assert.Equal(3, dry.ProcessedCount);
        Assert.Equal(1, dry.UnmatchedCount);
        Assert.Equal("auto-skip", dry.Records[0].BranchId);
        Assert.True(dry.Records[0].SkippedAi);
        Assert.Equal("travel-branch", dry.Records[1].BranchId);
        Assert.Equal("TRAVEL_TMPL: C2 RISKY_TRIP", dry.Records[1].ContextText);
        Assert.Equal("entertainment-branch", dry.Records[2].BranchId);
        Assert.Equal("ENT_TMPL: C3 RISKY_DINNER", dry.Records[2].ContextText);
        Assert.Equal("unmatched", dry.Records[3].Status);
        Assert.Null(dry.Records[3].BranchId);

        // 2. Full run: only rec-2 (travel) and rec-3 (entertainment) call AI
        var run = await pipelineService.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "expense-branched",
            Pipeline = pipeline,
            PreloadedRecords = preloaded,
            DryRun = false,
            Mode = "mock",
            AutoRunPostActions = true,
            AllowAutoScripts = true
        });

        Assert.Equal(2, spy.Calls.Count);
        Assert.Contains(spy.Calls, c => c.Purpose == "decision-studio.travel" && c.ContextText == "TRAVEL_TMPL: C2 RISKY_TRIP");
        Assert.Contains(spy.Calls, c => c.Purpose == "decision-studio.entertainment" && c.ContextText == "ENT_TMPL: C3 RISKY_DINNER");

        // Input order is preserved despite concurrency = 3
        Assert.Equal(["rec-1", "rec-2", "rec-3", "rec-4"], run.Records.Select(r => r.RecordId).ToArray());
        Assert.Equal(3, run.ProcessedCount);
        Assert.Equal(1, run.UnmatchedCount);
        Assert.Equal(0, run.ErrorCount);
        Assert.True(run.Records[0].SkippedAi);
        Assert.Null(run.Records[0].Execution);
        Assert.Equal("hold", run.Records[1].Execution?.Route);
        Assert.Equal("hold", run.Records[2].Execution?.Route);
        Assert.Equal("unmatched", run.Records[3].Status);

        // Branch summaries match counts
        Assert.NotNull(run.BranchSummaries);
        var skipSummary = run.BranchSummaries!.Single(s => s.BranchId == "auto-skip");
        Assert.True(skipSummary.SkippedAi);
        Assert.Equal(1, skipSummary.RecordCount);
        Assert.Equal(1, skipSummary.ProcessedCount);
        var travelSummary = run.BranchSummaries!.Single(s => s.BranchId == "travel-branch");
        Assert.Equal("finance/travel", travelSummary.ProfileKey);
        Assert.Equal(1, travelSummary.RouteCounts["hold"]);

        // AI-skip branch post-action ran only for rec-1
        Assert.True(File.Exists(skipCsv));
        var skipLines = await File.ReadAllLinesAsync(skipCsv, Encoding.UTF8);
        Assert.Equal(["rec-1|auto-skip|True"], skipLines);

        // Travel branch hold post-action ran ONLY for rec-2 (NOT rec-3 from entertainment branch)
        Assert.True(File.Exists(travelHoldCsv));
        var travelLines = await File.ReadAllLinesAsync(travelHoldCsv, Encoding.UTF8);
        Assert.Equal(["rec-2|finance/travel|hold"], travelLines);

        // Global complete post-action received rec-1 (AI-skip) + rec-2 + rec-3, excluding rec-4 (unmatched)
        Assert.True(File.Exists(allSummaryCsv));
        var allLines = await File.ReadAllLinesAsync(allSummaryCsv, Encoding.UTF8);
        Assert.Equal(["rec-1|auto-skip", "rec-2|travel-branch", "rec-3|entertainment-branch"], allLines);

        // Run persistence and summaries preserve branch metadata
        var reloaded = runStore.GetRun(run.RunId);
        Assert.NotNull(reloaded);
        Assert.True(reloaded!.HasBranches);
        Assert.Equal(3, reloaded.BranchSummaries!.Count);
        var summaries = runStore.ListSummaries("expense-branched");
        Assert.Single(summaries);
        Assert.True(summaries[0].HasBranches);
        Assert.Equal(3, summaries[0].BranchCount);

        // XLSX export includes Branch and Profile columns
        var xlsxBytes = SimpleXlsxExporter.ExportPipelineRun(run);
        using var zip = new ZipArchive(new MemoryStream(xlsxBytes), ZipArchiveMode.Read);
        using var sheetReader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open(), Encoding.UTF8);
        var sheetXml = await sheetReader.ReadToEndAsync();
        Assert.Contains("Branch", sheetXml);
        Assert.Contains("Auto Approve (No AI)", sheetXml);
        Assert.Contains("(AI skipped)", sheetXml);
        Assert.Contains("finance/travel", sheetXml);
    }

    [Fact]
    public async Task ExecutePostActionAsync_RespectsBranchIdScopeForAiSkipAndProfileBranches()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var pipelinesDir = Path.Combine(_tempDir, "pipelines");
        var runsDir = Path.Combine(_tempDir, "runs");

        var profileStore = new DecisionProfileStore(profilesDir);
        var pipelineStore = new PipelineStore(pipelinesDir);
        var runStore = new PipelineRunStore(runsDir);
        var scriptService = new ScriptExecutionService();
        var mock = new MockDecisionBackend();
        var decisionService = new DecisionExecutionService(profileStore, mock, mock);
        var pipelineService = new PipelineExecutionService(profileStore, decisionService, pipelineStore, runStore, scriptService);

        var outPath = Path.Combine(_tempDir, "manual-branch.txt");
        var records = new List<PipelineRecordResult>
        {
            new()
            {
                RecordId = "rec-a",
                Index = 1,
                Source = "a.csv",
                BranchId = "skip-b",
                BranchLabel = "Skip B",
                SkippedAi = true,
                Status = "ok"
            },
            new()
            {
                RecordId = "rec-b",
                Index = 2,
                Source = "b.csv",
                BranchId = "other-b",
                BranchLabel = "Other B",
                SkippedAi = true,
                Status = "ok"
            }
        };

        var action = new PipelinePostActionDef
        {
            Id = "export-skip-b",
            Trigger = "complete",
            ActionType = "script",
            ExecutionMode = "batch",
            ScriptEngine = "powershell",
            Script = $"$ids = ($Records | ForEach-Object {{ $_._recordId }}) -join ','; Set-Content -Path '{outPath}' -Value $ids -Encoding UTF8"
        };

        var (res, _, _) = await pipelineService.ExecutePostActionAsync(new PipelinePostActionExecuteRequest
        {
            Action = action,
            BranchId = "skip-b",
            Records = records,
            Mode = "mock"
        });

        Assert.Equal("ok", res.Status);
        Assert.Equal("skip-b", res.BranchId);
        Assert.Equal(1, res.TargetRecordCount);
        Assert.Equal("rec-a", (await File.ReadAllTextAsync(outPath, Encoding.UTF8)).Trim());
    }

    [Fact]
    public void ValidatePipeline_DetectsBranchErrorsAndAllowsEmptyTopLevelProfileKey()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var pipelinesDir = Path.Combine(_tempDir, "pipelines");
        var runsDir = Path.Combine(_tempDir, "runs");

        var profileStore = new DecisionProfileStore(profilesDir);
        profileStore.SaveProfile("finance/travel", CreateSimpleProfile("travel", "Travel Check"));

        var mock = new MockDecisionBackend();
        var pipelineService = new PipelineExecutionService(
            profileStore,
            new DecisionExecutionService(profileStore, mock, mock),
            new PipelineStore(pipelinesDir),
            new PipelineRunStore(runsDir),
            new ScriptExecutionService());

        var valid = new PipelineDefinition
        {
            Id = "valid-branched",
            ProfileKey = "",
            Input = new PipelineInputConfig { SourceType = "script" },
            Preprocess = new PipelinePreprocessConfig { Enabled = true, Script = "@([PSCustomObject]@{ category = 'travel' })" },
            Branches =
            [
                new PipelineBranchDef
                {
                    Id = "travel",
                    Label = "Travel",
                    Condition = new DecisionRouteCondition { Input = "category", Operator = "eq", StringValue = "travel" },
                    ProfileKey = "finance/travel",
                    PostActions =
                    [
                        new PipelinePostActionDef { Id = "a1", Trigger = "route", RouteId = "hold", ActionType = "script", Script = "Write-Output 'ok'" }
                    ]
                },
                new PipelineBranchDef
                {
                    Id = "skip",
                    Label = "Skip",
                    Condition = new DecisionRouteCondition { IsDefault = true },
                    ProfileKey = null,
                    PostActions =
                    [
                        new PipelinePostActionDef { Id = "a2", Trigger = "complete", ActionType = "script", Script = "Write-Output 'ok'" }
                    ]
                }
            ],
            PostActions =
            [
                new PipelinePostActionDef { Id = "g1", Trigger = "complete", ActionType = "script", Script = "Write-Output 'all'" }
            ]
        };

        Assert.Empty(pipelineService.ValidatePipeline(valid));

        var invalid = new PipelineDefinition
        {
            Id = "invalid-branched",
            Input = new PipelineInputConfig { SourceType = "script" },
            Preprocess = new PipelinePreprocessConfig { Enabled = true, Script = "@()" },
            Branches =
            [
                new PipelineBranchDef
                {
                    Id = "dup",
                    Condition = new DecisionRouteCondition { Question = "hasRisk", Operator = "gte", Value = 0.5 },
                    ProfileKey = "missing/profile"
                },
                new PipelineBranchDef
                {
                    Id = "dup",
                    Condition = new DecisionRouteCondition(),
                    ProfileKey = "finance/travel",
                    PostActions =
                    [
                        new PipelinePostActionDef { Id = "bad-route", Trigger = "route", RouteId = "nonexistent", ActionType = "script", Script = "Write-Output 1" }
                    ]
                }
            ],
            PostActions =
            [
                new PipelinePostActionDef { Id = "top-route", Trigger = "route", RouteId = "hold", ActionType = "script", Script = "Write-Output 1" }
            ]
        };

        var warnings = pipelineService.ValidatePipeline(invalid);
        Assert.Contains(warnings, w => w.Contains("Duplicate branch id 'dup'"));
        Assert.Contains(warnings, w => w.Contains("references AI question(s)"));
        Assert.Contains(warnings, w => w.Contains("missing/profile"));
        Assert.Contains(warnings, w => w.Contains("empty condition"));
        Assert.Contains(warnings, w => w.Contains("nonexistent"));
        Assert.Contains(warnings, w => w.Contains("trigger='route'"));
    }

    private static PipelineRecord Record(string id, string source, Dictionary<string, object?> fields, int index = 1) =>
        new()
        {
            RecordId = id,
            Index = index,
            Source = source,
            Fields = new Dictionary<string, object?>(fields, StringComparer.OrdinalIgnoreCase),
            ContextKind = "text",
            ContextText = $"{id}:{source}",
            ContextPreview = $"{id}:{source}"
        };

    private static DecisionProfile CreateSimpleProfile(string id, string name) =>
        new()
        {
            Id = id,
            Name = name,
            Purpose = $"decision-studio.{id}",
            ContextKind = "text",
            PrimaryQuestion = "hasRisk",
            Threshold = 0.7,
            WarnBand = 0.15,
            Questions =
            [
                new DecisionQuestionDef
                {
                    Kind = "boolean",
                    Name = "hasRisk",
                    Instructions = "Is this risky?",
                    WhenTrue = "Risky",
                    WhenFalse = "Safe"
                }
            ],
            Routes =
            [
                new DecisionRouteDef
                {
                    Id = "hold",
                    Label = "HOLD",
                    Color = "danger",
                    Condition = new DecisionRouteCondition { Question = "hasRisk", Operator = "gte", UseProfileThreshold = true }
                },
                new DecisionRouteDef
                {
                    Id = "approve",
                    Label = "APPROVE",
                    Color = "success",
                    Condition = new DecisionRouteCondition { IsDefault = true }
                }
            ]
        };

    [Fact]
    public async Task PreprocessAsync_AssignsBranchPreviewFieldsWithoutCallingAi()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var pipelinesDir = Path.Combine(_tempDir, "pipelines");
        var runsDir = Path.Combine(_tempDir, "runs");
        var profileStore = new DecisionProfileStore(profilesDir);
        profileStore.SaveProfile("finance/travel", CreateSimpleProfile("travel", "Travel Check"));

        var spy = new SpyDecisionBackend();
        var pipelineService = new PipelineExecutionService(
            profileStore,
            new DecisionExecutionService(profileStore, spy, spy),
            new PipelineStore(pipelinesDir),
            new PipelineRunStore(runsDir),
            new ScriptExecutionService());

        var pipeline = new PipelineDefinition
        {
            Id = "pre-branch",
            Input = new PipelineInputConfig { SourceType = "script" },
            Preprocess = new PipelinePreprocessConfig
            {
                Enabled = true,
                Engine = "powershell",
                Script = """
                    @(
                        [PSCustomObject]@{ id = 'A1'; category = 'travel'; amount = 15000 },
                        [PSCustomObject]@{ id = 'A2'; category = 'office'; amount = 800 }
                    )
                    """
            },
            Branches =
            [
                new PipelineBranchDef
                {
                    Id = "travel",
                    Label = "Travel",
                    Color = "info",
                    Condition = new DecisionRouteCondition { Input = "category", Operator = "eq", StringValue = "travel" },
                    ProfileKey = "finance/travel"
                },
                new PipelineBranchDef
                {
                    Id = "low-skip",
                    Label = "Low Amount Skip",
                    Color = "success",
                    Condition = new DecisionRouteCondition { Input = "amount", Operator = "lt", Value = 1000 },
                    ProfileKey = null
                }
            ]
        };

        var pre = await pipelineService.PreprocessAsync(pipeline);
        Assert.True(pre.Success, pre.ErrorMessage);
        Assert.Empty(spy.Calls);
        Assert.Equal(2, pre.Records.Count);
        Assert.Equal("travel", pre.Records[0].BranchId);
        Assert.Equal("finance/travel", pre.Records[0].BranchProfileKey);
        Assert.False(pre.Records[0].BranchSkippedAi);
        Assert.Equal("low-skip", pre.Records[1].BranchId);
        Assert.Null(pre.Records[1].BranchProfileKey);
        Assert.True(pre.Records[1].BranchSkippedAi);
    }

    [Fact]
    public async Task ExecuteBranchedPipeline_SupportsChainedProfileInsideBranch()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var pipelinesDir = Path.Combine(_tempDir, "pipelines");
        var runsDir = Path.Combine(_tempDir, "runs");

        var profileStore = new DecisionProfileStore(profilesDir);
        profileStore.SaveProfile("finance/travel", CreateSimpleProfile("travel", "Travel Check"));
        profileStore.SaveProfile("security/audit", CreateSimpleProfile("audit", "Audit Check"));

        var spy = new SpyDecisionBackend();
        var pipelineService = new PipelineExecutionService(
            profileStore,
            new DecisionExecutionService(profileStore, spy, spy),
            new PipelineStore(pipelinesDir),
            new PipelineRunStore(runsDir),
            new ScriptExecutionService());

        var pipeline = new PipelineDefinition
        {
            Id = "branch-chain",
            Input = new PipelineInputConfig { SourceType = "script" },
            Branches =
            [
                new PipelineBranchDef
                {
                    Id = "travel",
                    Label = "Travel",
                    Condition = new DecisionRouteCondition { Input = "category", Operator = "eq", StringValue = "travel" },
                    ProfileKey = "finance/travel",
                    PostActions =
                    [
                        new PipelinePostActionDef
                        {
                            Id = "chain-audit",
                            Trigger = "route",
                            RouteId = "hold",
                            ActionType = "profile",
                            TargetProfileKey = "security/audit"
                        }
                    ]
                }
            ]
        };

        var run = await pipelineService.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "branch-chain",
            Pipeline = pipeline,
            PreloadedRecords =
            [
                new PipelineRecord
                {
                    RecordId = "r1",
                    Index = 1,
                    Source = "a.csv",
                    Fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["category"] = "travel" },
                    ContextKind = "text",
                    ContextText = "RISKY travel expense",
                    ContextPreview = "RISKY travel expense"
                }
            ],
            Mode = "mock",
            AutoRunPostActions = true
        });

        Assert.Equal(2, spy.Calls.Count);
        Assert.Single(run.Records[0].ChainedResults);
        Assert.Equal("security/audit", run.Records[0].ChainedResults[0].TargetProfileKey);
        Assert.Equal("travel", run.PostActionResults[0].BranchId);
    }

    [Fact]
    public void EvaluateBranch_HandlesEmptyContainsDotInKeyAndNumericStringEq()
    {
        var rec = Record("r1", "a.csv", new Dictionary<string, object?>
        {
            ["memo"] = "hello",
            ["v1.0"] = "active",
            ["price"] = 100.0
        });

        // Empty contains must NOT match everything
        var emptyContains = new List<PipelineBranchDef>
        {
            new() { Id = "c", Condition = new DecisionRouteCondition { Input = "memo", Operator = "contains", StringValue = "" } }
        };
        Assert.Null(RouteEvaluator.EvaluateBranch(emptyContains, rec));

        // Literal dot in CSV header name resolves directly
        var dotHeader = new List<PipelineBranchDef>
        {
            new() { Id = "d", Condition = new DecisionRouteCondition { Input = "v1.0", Operator = "eq", StringValue = "active" } }
        };
        Assert.Equal("d", RouteEvaluator.EvaluateBranch(dotHeader, rec)?.Id);

        // Numeric 100.0 equals stringValue "100"
        var numEq = new List<PipelineBranchDef>
        {
            new() { Id = "n", Condition = new DecisionRouteCondition { Input = "price", Operator = "eq", StringValue = "100" } }
        };
        Assert.Equal("n", RouteEvaluator.EvaluateBranch(numEq, rec)?.Id);
    }

    [Fact]
    public async Task ExecuteBranchedPipeline_DuplicateEmptyBranchIdsStillUseEachBranchOwnProfile()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var pipelinesDir = Path.Combine(_tempDir, "pipelines");
        var runsDir = Path.Combine(_tempDir, "runs");

        var profileStore = new DecisionProfileStore(profilesDir);
        profileStore.SaveProfile("p/one", CreateSimpleProfile("one", "One"));
        profileStore.SaveProfile("p/two", CreateSimpleProfile("two", "Two"));

        var spy = new SpyDecisionBackend();
        var pipelineService = new PipelineExecutionService(
            profileStore,
            new DecisionExecutionService(profileStore, spy, spy),
            new PipelineStore(pipelinesDir),
            new PipelineRunStore(runsDir),
            new ScriptExecutionService());

        var pipeline = new PipelineDefinition
        {
            Id = "dup-ids",
            Input = new PipelineInputConfig { SourceType = "script" },
            Branches =
            [
                new PipelineBranchDef
                {
                    Id = "",
                    Label = "First",
                    Condition = new DecisionRouteCondition { Input = "kind", Operator = "eq", StringValue = "a" },
                    ProfileKey = "p/one"
                },
                new PipelineBranchDef
                {
                    Id = "",
                    Label = "Second",
                    Condition = new DecisionRouteCondition { Input = "kind", Operator = "eq", StringValue = "b" },
                    ProfileKey = "p/two"
                }
            ]
        };

        var run = await pipelineService.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "dup-ids",
            Pipeline = pipeline,
            PreloadedRecords =
            [
                Record("r1", "a.csv", new Dictionary<string, object?> { ["kind"] = "a" }, 1),
                Record("r2", "b.csv", new Dictionary<string, object?> { ["kind"] = "b" }, 2)
            ],
            Mode = "mock"
        });

        Assert.Equal(2, spy.Calls.Count);
        Assert.Contains(spy.Calls, c => c.Purpose == "decision-studio.one");
        Assert.Contains(spy.Calls, c => c.Purpose == "decision-studio.two");
        Assert.Equal("p/one", run.Records[0].ProfileKey);
        Assert.Equal("p/two", run.Records[1].ProfileKey);
        Assert.Equal("branch-1", run.Records[0].BranchId);
        Assert.Equal("branch-2", run.Records[1].BranchId);
    }

    [Fact]
    public void ValidatePipeline_DetectsNestedEmptyConditionMultipleDefaultsAndDuplicatePostActionIds()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var pipelinesDir = Path.Combine(_tempDir, "pipelines");
        var runsDir = Path.Combine(_tempDir, "runs");
        var profileStore = new DecisionProfileStore(profilesDir);
        profileStore.SaveProfile("p/one", CreateSimpleProfile("one", "One"));

        var mock = new MockDecisionBackend();
        var pipelineService = new PipelineExecutionService(
            profileStore,
            new DecisionExecutionService(profileStore, mock, mock),
            new PipelineStore(pipelinesDir),
            new PipelineRunStore(runsDir),
            new ScriptExecutionService());

        var pipeline = new PipelineDefinition
        {
            Id = "edge-validate",
            Input = new PipelineInputConfig { SourceType = "script" },
            Preprocess = new PipelinePreprocessConfig { Enabled = true, Script = "@()" },
            Branches =
            [
                new PipelineBranchDef
                {
                    Id = "b1",
                    Condition = new DecisionRouteCondition { All = [new DecisionRouteCondition { Input = "a", Operator = "eq", StringValue = "1" }, new DecisionRouteCondition()] },
                    ProfileKey = null,
                    PostActions =
                    [
                        new PipelinePostActionDef { Id = "same-act", Trigger = "route", RouteId = "hold", ActionType = "script", Script = "Write-Output 1" }
                    ]
                },
                new PipelineBranchDef
                {
                    Id = "b2",
                    Condition = new DecisionRouteCondition { IsDefault = true },
                    ProfileKey = "p/one",
                    PostActions =
                    [
                        new PipelinePostActionDef { Id = "same-act", Trigger = "route", RouteId = "hold", ActionType = "script", Script = "Write-Output 2" }
                    ]
                },
                new PipelineBranchDef
                {
                    Id = "b3",
                    Condition = new DecisionRouteCondition { IsDefault = true },
                    ProfileKey = null
                }
            ]
        };

        var warnings = pipelineService.ValidatePipeline(pipeline);
        Assert.Contains(warnings, w => w.Contains("empty condition"));
        Assert.Contains(warnings, w => w.Contains("extra default branch"));
        Assert.Contains(warnings, w => w.Contains("Duplicate post-action id 'same-act'"));
        Assert.Contains(warnings, w => w.Contains("AI-skip branch"));
    }

    [Fact]
    public async Task ExecutePostActionAsync_CompleteFallbackDoesNotIncludeErrorOrUnmatchedRecords()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var pipelinesDir = Path.Combine(_tempDir, "pipelines");
        var runsDir = Path.Combine(_tempDir, "runs");
        var profileStore = new DecisionProfileStore(profilesDir);
        var mock = new MockDecisionBackend();
        var pipelineService = new PipelineExecutionService(
            profileStore,
            new DecisionExecutionService(profileStore, mock, mock),
            new PipelineStore(pipelinesDir),
            new PipelineRunStore(runsDir),
            new ScriptExecutionService());

        var (res, _, _) = await pipelineService.ExecutePostActionAsync(new PipelinePostActionExecuteRequest
        {
            Action = new PipelinePostActionDef
            {
                Id = "complete-script",
                Trigger = "complete",
                ActionType = "script",
                ScriptEngine = "powershell",
                Script = "Write-Output $Records.Count"
            },
            BranchId = "b1",
            Records =
            [
                new PipelineRecordResult { RecordId = "err-1", Index = 1, Source = "a", BranchId = "b1", Status = "error" },
                new PipelineRecordResult { RecordId = "unm-1", Index = 2, Source = "b", BranchId = "b1", Status = "unmatched" }
            ],
            Mode = "mock"
        });

        Assert.Equal(0, res.TargetRecordCount);
        Assert.Equal("skipped", res.Status);
    }

    [Fact]
    public async Task SampleMultiBranchTriagePipeline_ValidatesCleanlyAndExecutesEndToEnd()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var profilesDir = Path.Combine(repoRoot, "profiles");
        var pipelinesDir = Path.Combine(repoRoot, "pipelines");
        var sampleFile = Path.Combine(pipelinesDir, "Sample", "multi-branch-triage-sample.pipeline.json");
        Assert.True(File.Exists(sampleFile), $"Sample pipeline missing: {sampleFile}");

        var profileStore = new DecisionProfileStore(profilesDir);
        var pipelineStore = new PipelineStore(pipelinesDir);
        var runStore = new PipelineRunStore(Path.Combine(_tempDir, "sample-runs"));
        var scriptService = new ScriptExecutionService();
        var mock = new MockDecisionBackend();
        var pipelineService = new PipelineExecutionService(
            profileStore,
            new DecisionExecutionService(profileStore, mock, mock),
            pipelineStore,
            runStore,
            scriptService);

        var doc = pipelineStore.GetPipeline("Sample/multi-branch-triage-sample");
        Assert.NotNull(doc);
        Assert.Empty(pipelineService.ValidatePipeline(doc!.Pipeline));

        // What the script builds has the shape the profile declares, and a renamed key is told before any judgement.
        var preview = await pipelineService.PreprocessAsync(doc.Pipeline);
        Assert.True(preview.Success, preview.ErrorMessage);
        Assert.All(preview.Records, r => Assert.Null(r.InputProblems));
        var script = doc.Pipeline.Preprocess!.Script!;
        doc.Pipeline.Preprocess.Script = script.Replace("overLimit = $overLimit", "limitOver = $overLimit");
        var dry = await pipelineService.ExecutePipelineAsync(new PipelineRunRequest { Pipeline = doc.Pipeline, Mode = "mock", DryRun = true });
        doc.Pipeline.Preprocess.Script = script;
        var problem = Assert.Single(dry.Records.Single(r => r.InputProblems is not null).InputProblems!);
        Assert.Equal(("checks.overLimit", "missing"), (problem.Path, problem.Code));

        var run = await pipelineService.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = doc.PipelineKey,
            Mode = "mock",
            AutoRunPostActions = true,
            AllowAutoScripts = true
        });

        Assert.Null(run.ErrorMessage);
        Assert.True(run.HasBranches);
        Assert.Equal(7, run.TotalRecords);
        Assert.Equal(7, run.ProcessedCount);
        Assert.Equal(0, run.ErrorCount);
        Assert.Equal(0, run.UnmatchedCount);

        // REQ-001 -> auto-approve-small (AI skipped)
        Assert.Equal("auto-approve-small", run.Records[0].BranchId);
        Assert.True(run.Records[0].SkippedAi);
        Assert.Null(run.Records[0].Execution);

        // REQ-002 & REQ-003 -> mechanical-reject (AI skipped)
        Assert.Equal("mechanical-reject", run.Records[1].BranchId);
        Assert.True(run.Records[1].SkippedAi);
        Assert.Equal("mechanical-reject", run.Records[2].BranchId);
        Assert.True(run.Records[2].SkippedAi);

        // REQ-004 -> expense-ai (JSON template override)
        Assert.Equal("expense-ai", run.Records[3].BranchId);
        Assert.Equal("Sample/finance/expense-claim-check-ja", run.Records[3].ProfileKey);
        Assert.Equal("json", run.Records[3].ContextKind);
        Assert.NotNull(run.Records[3].Execution);

        // REQ-005 & REQ-006 -> bug-ai
        Assert.Equal("bug-ai", run.Records[4].BranchId);
        Assert.Equal("bug-ai", run.Records[5].BranchId);
        Assert.NotNull(run.Records[4].Execution);

        // REQ-007 -> inquiry-default
        Assert.Equal("inquiry-default", run.Records[6].BranchId);
        Assert.Equal("Sample/customer-ops/inquiry-routing-ja", run.Records[6].ProfileKey);
        Assert.NotNull(run.Records[6].Execution);

        // Global summary script received all 7 records (both AI and AI-skip)
        var globalRes = run.PostActionResults.Single(r => r.ActionId == "all-branches-summary");
        Assert.Equal("ok", globalRes.Status);
        Assert.Equal(7, globalRes.TargetRecordCount);
    }

    [Fact]
    public async Task ExecuteBranchedPipelineAsync_TrialTrue_SuppressesBranchAndGlobalPostActionsAndReviews()
    {
        var root = Path.Combine(_tempDir, "trial-branched");
        var inbox = Path.Combine(root, "inbox");
        Directory.CreateDirectory(inbox);
        await File.WriteAllTextAsync(Path.Combine(inbox, "a.txt"), "RISKY item");

        var profiles = new DecisionProfileStore(Path.Combine(root, "profiles"));
        profiles.SaveProfile("gate", new DecisionProfile
        {
            Id = "gate",
            Name = "gate",
            PrimaryQuestion = "hasRisk",
            Threshold = 0.75,
            Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "hasRisk", Instructions = "Risky?" }],
            Routes =
            [
                new DecisionRouteDef
                {
                    Id = "review",
                    Label = "Review",
                    Color = "warn",
                    AgentAction = "ask_human",
                    Condition = new DecisionRouteCondition { IsDefault = true }
                }
            ]
        }, new DecisionTestSuite());

        var pipelines = new PipelineStore(Path.Combine(root, "pipelines"));
        pipelines.SavePipeline("branched-flow", new PipelineDefinition
        {
            Name = "Trial Branched Flow",
            Input = new PipelineInputConfig { SourceType = "folder", FolderPath = inbox, SearchPattern = "*.txt" },
            Branches =
            [
                new PipelineBranchDef
                {
                    Id = "b-ai",
                    Label = "AI Branch",
                    ProfileKey = "gate",
                    Condition = new DecisionRouteCondition { IsDefault = true },
                    PostActions =
                    [
                        new PipelinePostActionDef
                        {
                            Id = "branch-llm",
                            Trigger = "complete",
                            ActionType = "llm",
                            ExecutionMode = "per-item",
                            Llm = new PipelineLlmConfig { Engine = "claude", Prompt = "{{content}}", MockOutput = "branch-ran" }
                        }
                    ]
                }
            ],
            PostActions =
            [
                new PipelinePostActionDef
                {
                    Id = "global-llm",
                    Trigger = "complete",
                    ActionType = "llm",
                    ExecutionMode = "batch",
                    Llm = new PipelineLlmConfig { Engine = "claude", Prompt = "{{_count}}", MockOutput = "global-ran" }
                }
            ]
        });

        var service = new PipelineExecutionService(
            profiles,
            new DecisionExecutionService(profiles, new SpyDecisionBackend()),
            pipelines,
            new PipelineRunStore(Path.Combine(root, "runs")),
            new ScriptExecutionService());

        var run = await service.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "branched-flow",
            Mode = "live",
            Trial = true
        });

        Assert.Single(run.Records);
        Assert.Empty(run.PostActionResults);
        Assert.False(run.Records[0].Fields.ContainsKey("llmOutput"));
        Assert.Empty(service.Reviews.ListEntries());
    }

    [Fact]
    public async Task BranchedPipeline_MaxCharsPerRecordZero_DefaultsTo32000InsteadOf500()
    {
        var profiles = new DecisionProfileStore(Path.Combine(_tempDir, "profiles-maxchars"));
        var pipelines = new PipelineStore(Path.Combine(_tempDir, "pipelines-maxchars"));
        profiles.SaveProfile("simple", new DecisionProfile
        {
            Id = "simple",
            Name = "Simple",
            ContextKind = "text",
            PrimaryQuestion = "ok",
            Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "ok", Instructions = "OK?" }],
            Routes = [new DecisionRouteDef { Id = "allow", Label = "Allow", Condition = new DecisionRouteCondition { IsDefault = true } }]
        });

        var body = new string('a', 2000);
        var service = new PipelineExecutionService(
            profiles,
            new DecisionExecutionService(profiles, new SpyDecisionBackend()),
            pipelines,
            new PipelineRunStore(Path.Combine(_tempDir, "runs-maxchars")),
            new ScriptExecutionService());

        var run = await service.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "branched-maxchars",
            Mode = "live",
            Pipeline = new PipelineDefinition
            {
                Id = "branched-maxchars",
                Name = "Branched MaxChars",
                Input = new PipelineInputConfig { MaxCharsPerRecord = 0 },
                Branches =
                [
                    new PipelineBranchDef
                    {
                        Id = "b1",
                        Label = "Main",
                        ProfileKey = "simple",
                        ContextTemplate = "{{body}}",
                        Condition = new DecisionRouteCondition { IsDefault = true }
                    }
                ]
            },
            PreloadedRecords =
            [
                new PipelineRecord
                {
                    RecordId = "r1",
                    Index = 0,
                    Source = "sample.txt",
                    ContextKind = "text",
                    ContextText = "short",
                    Fields = new Dictionary<string, object?> { ["body"] = body }
                }
            ]
        });

        var rec = Assert.Single(run.Records);
        Assert.Equal(2000, rec.ContextText.Length);
        Assert.False(rec.Truncated);
    }

    private sealed class SpyDecisionBackend : IDecisionBackend
    {
        private readonly object _lock = new();
        public List<(string? Purpose, string ContextText)> Calls { get; } = [];

        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DecisionModelSummary>>([new DecisionModelSummary { Id = "spy-model", Name = "Spy" }]);

        public Task<DecisionBackendAskResult> AskAsync(
            string contextKind,
            string contextText,
            IReadOnlyList<DecisionQuestionDef> questions,
            string? model,
            int timeoutMs,
            string? purpose,
            CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                Calls.Add((purpose, contextText));
            }

            var isRisky = contextText.Contains("RISKY", StringComparison.OrdinalIgnoreCase);
            var answers = questions.Select(q => new DecisionAnswerDto
            {
                Name = q.Name,
                Kind = q.Kind,
                Probability = isRisky ? 0.92 : 0.12
            }).ToList();

            return Task.FromResult(new DecisionBackendAskResult(
                Answers: answers,
                Model: model ?? "spy-model",
                LatencyMs: 5));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
