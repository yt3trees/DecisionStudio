using System.Text.Json;
using Decision.Core.Chat;
using Decision.Core.Connectors;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Mcp;
using Xunit;

namespace Decision.Tests;

public sealed class ReviewInboxTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "decision-review-tests-" + Guid.NewGuid().ToString("N"));
    private readonly DecisionProfileStore _profiles;
    private readonly PipelineStore _pipelines;
    private readonly PipelineRunStore _runs;
    private readonly DecisionExecutionService _decisions;
    private readonly PipelineExecutionService _service;

    public ReviewInboxTests()
    {
        _profiles = new DecisionProfileStore(Path.Combine(_dir, "profiles"));
        _pipelines = new PipelineStore(Path.Combine(_dir, "pipelines"));
        _runs = new PipelineRunStore(PipelineRunStore.DefaultDirectoryFor(_profiles.RootDirectory));
        var mock = new MockDecisionBackend();
        _decisions = new DecisionExecutionService(_profiles, mock, mock);
        _service = NewService();
        _profiles.SaveProfile("gate", Gate("lane"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp cleanup race */ }
    }

    private PipelineExecutionService NewService() => new(_profiles, _decisions, _pipelines, _runs, new ScriptExecutionService());

    private string LogFile(string name) => Path.Combine(_dir, name + ".log");

    private int Count(string name) => File.Exists(LogFile(name)) ? File.ReadAllLines(LogFile(name)).Length : 0;

    /// <summary>Routes follow an input value, so no test depends on mock probabilities.</summary>
    private static DecisionProfile Gate(string input) => new()
    {
        Id = "gate",
        Name = "Gate",
        ContextKind = "json",
        PrimaryQuestion = "risky",
        Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "risky", Instructions = "Risky?", WhenTrue = "yes", WhenFalse = "no" }],
        Routes =
        [
            new() { Id = "review", Label = "Review", AgentAction = "ask_human", Condition = new() { Input = input, Operator = "eq", StringValue = "review" } },
            new() { Id = "block", Label = "Block", AgentAction = "stop", Condition = new() { Input = input, Operator = "eq", StringValue = "block" } },
            new() { Id = "allow", Label = "Allow", AgentAction = "proceed", Condition = new() { IsDefault = true } }
        ]
    };

    private PipelinePostActionDef Script(string id, string? route, bool confirm = false) => new()
    {
        Id = id,
        Trigger = route is null ? "complete" : "route",
        RouteId = route,
        ActionType = "script",
        RequireConfirmation = confirm,
        Script = $"Add-Content -LiteralPath '{LogFile(id)}' -Value 'ran'"
    };

    private static PipelineDefinition Pipeline(params PipelinePostActionDef[] actions) => new()
    {
        Id = "p", Name = "Pipe", ProfileKey = "gate", PostActions = [.. actions]
    };

    private Task<PipelineRunResult> RunAsync(PipelineDefinition pipeline, params string[] lanes) => _service.ExecutePipelineAsync(new PipelineRunRequest
    {
        PipelineKey = "p",
        Pipeline = pipeline,
        Mode = "mock",
        PreloadedRecords = lanes.Select((lane, i) =>
        {
            var parts = lane.Split('/');
            var json = JsonSerializer.Serialize(new { lane = parts[0], second = parts.ElementAtOrDefault(1), n = i });
            return new PipelineRecord
            {
                RecordId = $"R{i + 1}", Index = i, Source = $"file-{i + 1}.json", ContextKind = "json", ContextText = json, ContextPreview = json,
                Fields = new() { ["lane"] = parts[0], ["n"] = i }
            };
        }).ToList()
    });

    [Fact]
    public async Task OnlyRecordsWhoseRouteAsksForAPersonAreQueued_AndDryRunsAreNot()
    {
        var run = await RunAsync(Pipeline(), "review", "allow", "block");
        var entry = Assert.Single(_service.Reviews.ListEntries());
        Assert.Equal(("review", "file-1.json", "review"), (entry.Kind, entry.Title, entry.AiRoute));
        Assert.NotNull(run.PipelineHash);
        Assert.Equal(run.Records[0].Execution!.ProfileHash, run.ProfileHashes!["gate"]);

        await _service.ExecutePipelineAsync(new PipelineRunRequest
        {
            Pipeline = Pipeline(), DryRun = true,
            PreloadedRecords = [new PipelineRecord { RecordId = "D", ContextKind = "json", ContextText = "{\"lane\":\"review\"}" }]
        });
        Assert.Single(_service.Reviews.ListEntries());

        // The few records tried from Home are not work for anyone either.
        var trial = await _service.ExecutePipelineAsync(new PipelineRunRequest
        {
            Pipeline = Pipeline(), Mode = "mock", Trial = true,
            PreloadedRecords = [new PipelineRecord { RecordId = "T", ContextKind = "json", ContextText = "{\"lane\":\"review\"}" }]
        });
        Assert.Equal("review", trial.Records[0].Execution!.Route);
        Assert.Single(_service.Reviews.ListEntries());
    }

    [Fact]
    public async Task WithoutAgentActions_TheWarnBandRouteIsQueued()
    {
        var profile = Gate("lane");
        foreach (var r in profile.Routes) r.AgentAction = null;
        _profiles.SaveProfile("gate", profile);
        await RunAsync(Pipeline(), "review");
        Assert.Empty(_service.Reviews.ListEntries());

        profile.Routes[0].Condition = new() { Any = [new() { Question = "risky", Operator = "gte", UseProfileWarnThreshold = true }, new() { Input = "lane", Operator = "eq", StringValue = "review" }] };
        _profiles.SaveProfile("gate", profile);
        await RunAsync(Pipeline(), "review");
        Assert.Single(_service.Reviews.ListEntries());
    }

    [Fact]
    public async Task ConfirmingRunsNothing_ChangingTheRouteRunsOnlyThatRoutesStepsForThatRecord()
    {
        var run = await RunAsync(Pipeline(Script("on-review", "review"), Script("on-block", "block"), Script("done", null)), "review", "review");
        Assert.Equal((1, 0, 1), (Count("on-review"), Count("on-block"), Count("done")));

        await _service.ResolveReviewAsync(new() { RunId = run.RunId, ItemId = "r1" });
        Assert.Equal((1, 0, 1), (Count("on-review"), Count("on-block"), Count("done")));

        var batch = await _service.ResolveReviewAsync(new() { RunId = run.RunId, ItemId = "r2", Route = "block", Comment = "bad vendor" });
        Assert.Equal((1, 1, 1), (Count("on-review"), Count("on-block"), Count("done")));
        Assert.All(batch.Items, i => Assert.Equal(ReviewStatus.Resolved, i.Status));
        Assert.Equal(["R2"], batch.Items[1].ActionResults.Single().TargetRecordIds);

        var saved = _runs.GetRun(run.RunId)!;
        Assert.Equal(("review", "block", "bad vendor"), (saved.Records[1].Execution!.Route, saved.Records[1].Review!.Route, saved.Records[1].Review!.Comment));
        Assert.Equal(2, saved.PostActionResults.Single(p => p.ActionId == "on-review").TargetRecordCount);
        Assert.Empty(_service.Reviews.ListEntries());
    }

    [Fact]
    public async Task TheSameItemCannotBeSettledTwice()
    {
        var run = await RunAsync(Pipeline(Script("on-block", "block")), "review");
        var other = NewService(); // another process: shares nothing but the files
        var request = new ReviewResolveRequest { RunId = run.RunId, ItemId = "r1", Route = "block" };
        async Task<bool> Try(PipelineExecutionService s)
        {
            try { await s.ResolveReviewAsync(request); return true; }
            catch (ReviewConflictException) { return false; }
        }
        var outcomes = await Task.WhenAll(Task.Run(() => Try(_service)), Task.Run(() => Try(other)));
        Assert.Single(outcomes, x => x);
        Assert.Equal(1, Count("on-block"));
    }

    [Fact]
    public async Task ChangingTheRouteNeverRunsAStepThatNeedsConfirmation()
    {
        var run = await RunAsync(Pipeline(Script("pay", "allow", confirm: true)), "review", "allow");
        Assert.Equal("a1", Assert.Single(_service.Reviews.Get(run.RunId)!.Approvals).Id);

        var batch = await _service.ResolveReviewAsync(new() { RunId = run.RunId, ItemId = "r1", Route = "allow" });
        Assert.Equal(0, Count("pay"));
        Assert.Equal(2, batch.Approvals.Count);
        Assert.All(batch.Approvals, a => Assert.Equal(ReviewStatus.Pending, a.Status));
        // The run's own waiting step is still there, for its own record.
        Assert.Equal(("pending_approval", 1), (_runs.GetRun(run.RunId)!.PostActionResults.Single().Status, batch.Approvals[0].RecordIndexes.Count));

        await _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a2", Approve = true });
        Assert.Equal(1, Count("pay"));
        await _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a1", Approve = false, Comment = "no" });
        Assert.Equal(1, Count("pay"));
        await Assert.ThrowsAsync<ReviewConflictException>(() => _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a1", Approve = true }));
        Assert.Equal("skipped", _runs.GetRun(run.RunId)!.PostActionResults.Single().Status);
    }

    [Fact]
    public async Task AnApprovalLeavesOutRecordsMovedToAnotherRoute()
    {
        var run = await RunAsync(Pipeline(Script("notify", "review", confirm: true)), "review", "review");
        await _service.ResolveReviewAsync(new() { RunId = run.RunId, ItemId = "r1", Route = "allow" });
        var batch = await _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a1", Approve = true });
        Assert.Equal(["R2"], batch.Approvals.Single().ActionResults.Single().TargetRecordIds);
    }

    [Fact]
    public async Task DecisionsUseThePipelineThatRan_NotALaterEdit()
    {
        var pipeline = Pipeline(Script("old-step", "block"));
        _pipelines.SavePipeline("p", pipeline);
        var run = await RunAsync(pipeline, "review");
        _pipelines.SavePipeline("p", Pipeline(Script("new-step", "block")));

        await _service.ResolveReviewAsync(new() { RunId = run.RunId, ItemId = "r1", Route = "block" });
        Assert.Equal((1, 0), (Count("old-step"), Count("new-step")));
    }

    [Fact]
    public async Task AChangedScriptFileMustBeApprovedAgain()
    {
        var file = Path.Combine(_dir, "step.ps1");
        File.WriteAllText(file, $"Add-Content -LiteralPath '{LogFile("file")}' -Value 'one'");
        var action = Script("file", "allow", confirm: true);
        action.Script = null;
        action.ScriptFile = file;
        var run = await RunAsync(Pipeline(action), "allow");
        var seen = _service.Reviews.Get(run.RunId)!.Approvals.Single().ScriptPreview;
        File.WriteAllText(file, $"Add-Content -LiteralPath '{LogFile("file")}' -Value 'two'");

        await Assert.ThrowsAsync<ReviewConflictException>(() => _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a1", Approve = true, ScriptPreview = seen }));
        Assert.Equal(0, Count("file"));
        await _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a1", Approve = true, ScriptPreview = _service.Reviews.Get(run.RunId)!.Approvals.Single().ScriptPreview });
        Assert.Equal(["two"], File.ReadAllLines(LogFile("file")));
    }

    [Fact]
    public async Task ChangedScriptFile_CannotBeBypassedByOmittingScriptPreview()
    {
        var log = LogFile("py-file");
        var file = Path.Combine(_dir, "step.py");
        File.WriteAllText(file, $"open(r'{log}', 'a', encoding='utf-8').write('one\\n')\n");
        var action = new PipelinePostActionDef
        {
            Id = "py-file",
            Trigger = "route",
            RouteId = "allow",
            ActionType = "script",
            ScriptEngine = "python",
            RequireConfirmation = true,
            ScriptFile = file
        };
        var run = await _service.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "p",
            Pipeline = Pipeline(action),
            Mode = "live",
            PreloadedRecords =
            [
                new PipelineRecord
                {
                    RecordId = "R1", Index = 0, Source = "file-1.json", ContextKind = "json",
                    ContextText = "{\"lane\":\"allow\"}", ContextPreview = "{\"lane\":\"allow\"}",
                    Fields = new() { ["lane"] = "allow" }
                }
            ]
        });
        var originalSeen = _service.Reviews.Get(run.RunId)!.Approvals.Single().ScriptPreview;

        // Tamper with the script on disk after the run queued the approval.
        File.WriteAllText(file, $"open(r'{log}', 'a', encoding='utf-8').write('two\\n')\n");

        // 1st call omitting ScriptPreview: 409 Conflict.
        await Assert.ThrowsAsync<ReviewConflictException>(() =>
            _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a1", Approve = true }));
        Assert.Equal(0, Count("py-file"));

        // 2nd call omitting ScriptPreview again must STILL be rejected (must not trust the unconfirmed refreshed preview).
        await Assert.ThrowsAsync<ReviewConflictException>(() =>
            _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a1", Approve = true }));
        Assert.Equal(0, Count("py-file"));

        // Sending the stale preview also remains rejected.
        await Assert.ThrowsAsync<ReviewConflictException>(() =>
            _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a1", Approve = true, ScriptPreview = originalSeen }));
        Assert.Equal(0, Count("py-file"));

        // Reloading the refreshed preview and explicitly sending it succeeds and runs V2.
        var refreshed = _service.Reviews.Get(run.RunId)!.Approvals.Single();
        Assert.True(refreshed.ScriptPreviewChanged);
        await _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a1", Approve = true, ScriptPreview = refreshed.ScriptPreview });
        Assert.Equal(["two"], File.ReadAllLines(log));
        Assert.False(_service.Reviews.Get(run.RunId)!.Approvals.Single().ScriptPreviewChanged);
    }

    [Fact]
    public async Task ChangedCustomConnectorScript_CannotBeBypassedByOmittingScriptPreview()
    {
        var connDir = Path.Combine(_dir, "connectors", "py-conn");
        Directory.CreateDirectory(connDir);
        var log = LogFile("conn-log");
        var scriptPath = Path.Combine(connDir, "run.py");
        File.WriteAllText(Path.Combine(connDir, "connector.json"), """
            {
              "id": "py-conn",
              "name": "Py Conn",
              "kinds": ["output"],
              "engine": "python",
              "script": "run.py"
            }
            """);
        File.WriteAllText(scriptPath, $"open(r'{log}', 'a', encoding='utf-8').write('v1\\n')\n");

        var action = new PipelinePostActionDef
        {
            Id = "conn-step",
            Trigger = "route",
            RouteId = "allow",
            ActionType = "connector",
            RequireConfirmation = true,
            Connector = new PipelineConnectorConfig { Id = "py-conn" }
        };
        var run = await _service.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "p",
            Pipeline = Pipeline(action),
            Mode = "live",
            PreloadedRecords =
            [
                new PipelineRecord
                {
                    RecordId = "R1", Index = 0, Source = "file-1.json", ContextKind = "json",
                    ContextText = "{\"lane\":\"allow\"}", ContextPreview = "{\"lane\":\"allow\"}",
                    Fields = new() { ["lane"] = "allow" }
                }
            ]
        });

        // Modify connector script after run queued the approval.
        File.WriteAllText(scriptPath, $"open(r'{log}', 'a', encoding='utf-8').write('v2\\n')\n");

        // 1st and 2nd calls omitting ScriptPreview must both fail with 409 and never run v2.
        await Assert.ThrowsAsync<ReviewConflictException>(() =>
            _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a1", Approve = true }));
        await Assert.ThrowsAsync<ReviewConflictException>(() =>
            _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a1", Approve = true }));
        Assert.Equal(0, Count("conn-log"));

        // Explicit confirmation with the refreshed preview succeeds.
        var refreshed = _service.Reviews.Get(run.RunId)!.Approvals.Single().ScriptPreview;
        await _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a1", Approve = true, ScriptPreview = refreshed });
        Assert.Equal(["v2"], File.ReadAllLines(log));
    }

    [Fact]
    public async Task ApprovingFromTheResultsDrawerClosesTheInboxItem()
    {
        var pay = Script("pay", "allow", confirm: true);
        var run = await RunAsync(Pipeline(pay), "allow");
        await _service.ExecutePostActionAsync(new() { RunId = run.RunId, PipelineKey = "p", Action = pay, Records = run.Records });
        Assert.Equal(ReviewStatus.Resolved, _service.Reviews.Get(run.RunId)!.Approvals.Single().Status);
        await Assert.ThrowsAsync<ReviewConflictException>(() => _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a1", Approve = true }));
        Assert.Equal(1, Count("pay"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStaleResultsDrawerCannotRunAStepTheInboxSettled(bool approved)
    {
        var pay = Script("pay", "allow", confirm: true);
        var run = await RunAsync(Pipeline(pay), "allow");
        await _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a1", Approve = approved });
        var expected = approved ? 1 : 0;

        // run.Records is what a drawer opened before the decision still holds.
        await Assert.ThrowsAsync<ReviewConflictException>(() => _service.ExecutePostActionAsync(
            new() { RunId = run.RunId, PipelineKey = "p", Action = pay, Records = run.Records, ApprovesPending = true }));
        Assert.Equal(expected, Count("pay"));

        // Running a configured step again on purpose stays possible.
        await _service.ExecutePostActionAsync(new() { RunId = run.RunId, PipelineKey = "p", Action = pay, Records = run.Records });
        Assert.Equal(expected + 1, Count("pay"));
    }

    [Fact]
    public async Task AStaleResultsDrawerLeavesOutRecordsAPersonMoved()
    {
        var notify = Script("notify", "review", confirm: true);
        var run = await RunAsync(Pipeline(notify), "review", "review");
        List<PipelineRecordResult> Stale() => JsonSerializer.Deserialize<List<PipelineRecordResult>>(JsonSerializer.Serialize(run.Records))!;
        var stale = Stale();
        stale.ForEach(r => r.Review = null);
        await _service.ResolveReviewAsync(new() { RunId = run.RunId, ItemId = "r1", Route = "allow" });
        var (result, _, _) = await _service.ExecutePostActionAsync(
            new() { RunId = run.RunId, PipelineKey = "p", Action = notify, Records = stale, ApprovesPending = true });
        Assert.Equal(["R2"], result.TargetRecordIds);

        var second = await RunAsync(Pipeline(notify), "block", "review");
        await _service.ResolveReviewAsync(new() { RunId = second.RunId, ItemId = "r1", Route = "allow" });
        await Assert.ThrowsAsync<ReviewConflictException>(() => _service.ExecutePostActionAsync(
            new() { RunId = second.RunId, PipelineKey = "p", Action = notify, Records = second.Records, ApprovesPending = true }));
        Assert.Equal(1, Count("notify"));
    }

    [Fact]
    public async Task AFailedStepCanBeRetriedWithoutRepeatingTheOnesThatWorked()
    {
        var broken = Script("broken", "block");
        broken.Script = $"if (-not (Test-Path '{LogFile("fixed")}')) {{ exit 3 }}; Add-Content -LiteralPath '{LogFile("broken")}' -Value 'ran'";
        var run = await RunAsync(Pipeline(Script("first", "block"), broken), "review");
        var batch = await _service.ResolveReviewAsync(new() { RunId = run.RunId, ItemId = "r1", Route = "block" });
        Assert.Equal(ReviewStatus.Failed, batch.Items.Single().Status);
        await Assert.ThrowsAsync<ArgumentException>(() => _service.ResolveReviewAsync(new() { RunId = run.RunId, ItemId = "r1", Route = "allow" }));

        File.WriteAllText(LogFile("fixed"), "x");
        batch = await _service.ResolveReviewAsync(new() { RunId = run.RunId, ItemId = "r1", Route = "block" });
        Assert.Equal(ReviewStatus.Resolved, batch.Items.Single().Status);
        Assert.Equal((1, 1), (Count("first"), Count("broken")));
    }

    [Fact]
    public async Task TheLastChainedJudgementDecidesWhetherAPersonIsNeeded()
    {
        _profiles.SaveProfile("second", Gate("second"));
        var chain = new PipelinePostActionDef
        {
            Id = "re-decide", Trigger = "route", RouteId = "review", ActionType = "profile", TargetProfileKey = "second",
            PostActions = [Script("second-block", "block")]
        };
        var run = await RunAsync(Pipeline(chain, Script("main-block", "block")), "review/allow", "review/review");
        var item = Assert.Single(_service.Reviews.Get(run.RunId)!.Items);
        Assert.Equal(("re-decide", "second"), (item.ParentActionId, item.ProfileKey));

        await _service.ResolveReviewAsync(new() { RunId = run.RunId, ItemId = item.Id, Route = "block" });
        Assert.Equal((1, 0), (Count("second-block"), Count("main-block")));
    }

    [Fact]
    public async Task AFollowUpProfileMayAskAgain()
    {
        _profiles.SaveProfile("second", Gate("second"));
        var chain = new PipelinePostActionDef { Id = "check", Trigger = "route", RouteId = "block", ActionType = "profile", TargetProfileKey = "second" };
        var run = await RunAsync(Pipeline(chain), "review/review");
        var batch = await _service.ResolveReviewAsync(new() { RunId = run.RunId, ItemId = "r1", Route = "block" });
        Assert.Equal([ReviewStatus.Resolved, ReviewStatus.Pending], batch.Items.Select(i => i.Status));
        Assert.Equal("check", batch.Items[1].ParentActionId);
    }

    [Fact]
    public async Task BranchedRunsResumeInsideTheirBranch()
    {
        var pipeline = new PipelineDefinition
        {
            Id = "p", Name = "Branched", PostActions = [Script("global", null)],
            Branches =
            [
                new() { Label = "low", ProfileKey = "gate", Condition = new() { Input = "n", Operator = "lt", Value = 1 }, PostActions = [Script("low-block", "block")] },
                new() { Label = "rest", ProfileKey = "gate", Condition = new() { IsDefault = true }, PostActions = [Script("rest-block", "block"), Script("rest-pay", "allow", confirm: true)] }
            ]
        };
        var run = await RunAsync(pipeline, "review", "review", "allow");
        var batch = _service.Reviews.Get(run.RunId)!;
        Assert.Equal(2, batch.Items.Count);
        Assert.Equal("branch-2", batch.Approvals.Single().BranchId);

        await _service.ResolveReviewAsync(new() { RunId = run.RunId, ItemId = batch.Items[1].Id, Route = "block" });
        await _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = "a1", Approve = true });
        Assert.Equal((0, 1, 1, 1), (Count("low-block"), Count("rest-block"), Count("rest-pay"), Count("global")));
    }

    [Fact]
    public async Task RepeatedRunsAskOnce_AndRememberTheAnswer()
    {
        var first = await RunAsync(Pipeline(), "review");
        var second = await RunAsync(Pipeline(), "review");
        Assert.Equal(ReviewStatus.Superseded, _service.Reviews.Get(first.RunId)!.Items.Single().Status);
        Assert.Equal(second.RunId, Assert.Single(_service.Reviews.ListEntries()).RunId);

        await _service.ResolveReviewAsync(new() { RunId = second.RunId, ItemId = "r1", Route = "allow" });
        var third = await RunAsync(Pipeline(), "review");
        Assert.Empty(_service.Reviews.ListEntries());
        Assert.Equal((ReviewStatus.Duplicate, "allow"), (_service.Reviews.Get(third.RunId)!.Items.Single().Status, _service.Reviews.Get(third.RunId)!.Items.Single().FinalRoute));

        // A new version of the profile is a new question.
        var edited = Gate("lane");
        edited.Description = "changed";
        _profiles.SaveProfile("gate", edited);
        await RunAsync(Pipeline(), "review");
        Assert.Single(_service.Reviews.ListEntries());
    }

    [Fact]
    public void OpenLiveBatchesSurviveManyLaterRuns()
    {
        var store = _service.Reviews;
        ReviewBatch Batch(int i, string mode) => new()
        {
            RunId = $"run-{mode}-{i}", Timestamp = DateTimeOffset.Now.AddMinutes(i), Mode = mode, PipelineKey = "p",
            Records = [new() { RecordId = "R" }], Items = [new() { Id = "r1", Fingerprint = $"{mode}-{i}" }]
        };
        for (var i = 0; i < PipelineRunStore.MaxRuns + 5; i++) store.Add(Batch(i, "live"));
        for (var i = 0; i < ReviewStore.MaxMockBatches + 5; i++) store.Add(Batch(i, "mock"));
        Assert.Equal(PipelineRunStore.MaxRuns + 5, store.ListEntries("live").Count);
        Assert.Equal(ReviewStore.MaxMockBatches, store.ListEntries("mock").Count);
        if (OperatingSystem.IsWindows())
        {
            Assert.Empty(Directory.GetFiles(store.RootDirectory, "*.lock"));
        }
    }

    [Fact]
    public void ReviewStore_InboxRunId_LiveCaseInsensitiveTrim_AndSameTickSameLengthCacheRefresh()
    {
        var store = _service.Reviews;

        // 1. RunId "inbox" must not self-deadlock inside Add() (nor Update() for an older "inbox" batch).
        store.Add(new ReviewBatch
        {
            RunId = "inbox",
            Timestamp = DateTimeOffset.UtcNow,
            Mode = "live",
            PipelineKey = "p",
            Records = [new() { RecordId = "R" }],
            Items = [new() { Id = "r1", Fingerprint = "fp-inbox", Status = ReviewStatus.Pending }]
        });
        Assert.NotNull(store.Get("inbox"));

        // 2. Capitalized "Live" open batches must NOT be treated as mock and trimmed after MaxMockBatches.
        for (var i = 0; i < ReviewStore.MaxMockBatches + 5; i++)
        {
            store.Add(new ReviewBatch
            {
                RunId = $"run-Live-{i}",
                Timestamp = DateTimeOffset.UtcNow.AddMinutes(i),
                Mode = "Live",
                PipelineKey = "p",
                Records = [new() { RecordId = "R" }],
                Items = [new() { Id = "r1", Fingerprint = $"Live-{i}", Status = ReviewStatus.Pending }]
            });
        }
        // 1 ("inbox") + 55 ("run-Live-*") = 56 open live batches must all remain.
        Assert.Equal(ReviewStore.MaxMockBatches + 6, store.ListEntries("live").Count);

        // 3. Same-timestamp, same-byte-length update ("approved" <-> "rejected", both 8 chars) must invalidate cache.
        var approvalBatch = new ReviewBatch
        {
            RunId = "same-tick",
            Timestamp = DateTimeOffset.UtcNow,
            Mode = "live",
            PipelineKey = "p",
            Approvals = [new() { Id = "a1", ActionId = "act1", Status = "approved" }]
        };
        store.Add(approvalBatch);
        var path = Path.Combine(store.RootDirectory, "same-tick.json");
        var stamp = File.GetLastWriteTimeUtc(path);
        Assert.Equal("approved", store.ListEntries("live", includeClosed: true).Single(e => e.RunId == "same-tick").Status);

        var updatedJson = File.ReadAllText(path).Replace("\"approved\"", "\"rejected\"");
        File.WriteAllText(path, updatedJson, new System.Text.UTF8Encoding(false));
        File.SetLastWriteTimeUtc(path, stamp);
        Assert.Equal("rejected", store.ListEntries("live", includeClosed: true).Single(e => e.RunId == "same-tick").Status);
    }

    [Fact]
    public async Task AnInterruptedItemIsNotRetriedUntilAPersonResetsIt()
    {
        var run = await RunAsync(Pipeline(), "review");
        _service.Reviews.Update(run.RunId, b => b.Items[0].Status = ReviewStatus.Processing);
        await Assert.ThrowsAsync<ReviewConflictException>(() => _service.ResolveReviewAsync(new() { RunId = run.RunId, ItemId = "r1" }));
        Assert.Equal(ReviewStatus.Failed, _service.ResetReview(new() { RunId = run.RunId, Id = "r1" }).Items[0].Status);
        Assert.Equal(ReviewStatus.Resolved, (await _service.ResolveReviewAsync(new() { RunId = run.RunId, ItemId = "r1" })).Items[0].Status);
    }

    [Fact]
    public void VersionsKeepEverySave_ExternalEditsAndRenames()
    {
        var versions = _service.Versions;
        Assert.Single(versions.List("profile", "gate"));
        _profiles.SaveProfile("gate", Gate("lane")); // unchanged
        Assert.Single(versions.List("profile", "gate"));

        var path = Path.Combine(_profiles.RootDirectory, "gate.decision.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("Risky?", "Edited outside?"));
        var next = Gate("lane");
        next.Name = "Gate 2";
        _profiles.SaveProfile("gate", next);
        var list = versions.List("profile", "gate");
        Assert.Equal(["save", "external", "save"], list.Select(v => v.Source));
        Assert.Contains("Edited outside?", versions.Get("profile", "gate", list[1].Hash)!.Definition!.Value.GetRawText());

        _profiles.MoveProfile("gate", "ops/renamed");
        Assert.Equal(4, versions.List("profile", "ops/renamed").Count);
        Assert.Empty(versions.List("profile", "gate"));
        _profiles.RenameFolder("ops", "team/ops");
        Assert.Equal(4, versions.List("profile", "team/ops/renamed").Count);
        Assert.DoesNotContain(_profiles.ListAllProfiles(), p => p.ProfileKey.Contains("version"));

        _pipelines.SavePipeline("a/p", Pipeline());
        _pipelines.MovePipeline("a/p", "b/p");
        _pipelines.RenameFolder("b", "c");
        Assert.Single(versions.List("pipeline", "c/p"));
    }

    [Fact]
    public void DefinitionVersionStore_ConcurrentMoveAndListDoNotThrowOrDropFiles()
    {
        var versions = _service.Versions;
        var p = Gate("lane");
        p.Description = "v1";
        versions.Capture("src/a", p, DefinitionVersionStore.SourceSave);
        p.Description = "v2";
        versions.Capture("src/a", p, DefinitionVersionStore.SourceSave);

        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        Parallel.For(0, 20, i =>
        {
            try
            {
                if ((i & 1) == 0)
                {
                    versions.MoveKey("profile", "src/a", "dst/a");
                    versions.MoveKey("profile", "dst/a", "src/a");
                }
                else
                {
                    _ = versions.List("profile", "src/a");
                    _ = versions.List("profile", "dst/a");
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        });

        Assert.Empty(errors);
        var total = versions.List("profile", "src/a").Count + versions.List("profile", "dst/a").Count;
        Assert.Equal(2, total);
    }

    [Fact]
    public void DraftsNeitherPushOutSavesNorDuplicateThem()
    {
        var versions = _service.Versions;
        PipelineDefinition Named(string name) { var p = Pipeline(); p.Name = name; return p; }
        _pipelines.SavePipeline("p", Named("one"));
        for (var i = 0; i < DefinitionVersionStore.MaxDrafts + 5; i++) versions.Capture("p", Named("draft " + i), DefinitionVersionStore.SourceDraft);
        Assert.Equal(DefinitionVersionStore.MaxDrafts + 1, versions.List("pipeline", "p").Count);

        // The file still holds "one", so neither running it, saving it unchanged, nor overwriting it records it again.
        versions.Capture("p", Named("one"), DefinitionVersionStore.SourceDraft);
        _pipelines.SavePipeline("p", Named("one"));
        _pipelines.SavePipeline("p", Named("two"));
        Assert.Equal(["two", "one"], versions.List("pipeline", "p").Where(v => v.Source != "draft").Select(v => v.Name));
        Assert.DoesNotContain(versions.List("pipeline", "p"), v => v.Source == "external");

        for (var i = 0; i < DefinitionVersionStore.MaxVersions + 3; i++) _pipelines.SavePipeline("p", Named("save " + i));
        var kept = versions.List("pipeline", "p").Where(v => v.Source == "save").ToList();
        Assert.Equal(DefinitionVersionStore.MaxVersions, kept.Count);
        Assert.Equal("save " + (DefinitionVersionStore.MaxVersions + 2), kept[0].Name);
    }

    [Fact]
    public async Task SecretsNeverReachVersionsOrTheInbox_AndUnsavedDraftsAreMarked()
    {
        var pipeline = Pipeline();
        pipeline.Env = [new() { Name = "TOKEN", Secret = true, Value = "s3cr3t-value" }];
        var run = await RunAsync(pipeline, "review");
        Assert.Equal("draft", _service.Versions.List("pipeline", "p").Single().Source);
        foreach (var file in Directory.GetFiles(Path.Combine(_dir, "history"), "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain("s3cr3t-value", File.ReadAllText(file));
        }

        _pipelines.SavePipeline("p", pipeline);
        var saved = _service.Versions.List("pipeline", "p").Single();
        Assert.Equal(("save", run.PipelineHash), (saved.Source, saved.Hash));
    }

    [Fact]
    public async Task WithdrawnEntriesLeaveTheInboxWithoutRunningAnything_AndCanBePutBack()
    {
        var run = await RunAsync(Pipeline(Script("onBlock", "block"), Script("finish", null, confirm: true)), "review", "review");
        var all = new ReviewWithdrawRequest { Entries = _service.Reviews.ListEntries().Select(e => new ReviewResetRequest { RunId = e.RunId, Id = e.Id }).ToList() };
        Assert.Equal(3, all.Entries.Count);

        Assert.Equal((3, 0), Counts(_service.WithdrawReviews(all)));
        Assert.Empty(_service.Reviews.ListEntries());
        Assert.All(_service.Reviews.ListEntries(includeClosed: true), e => Assert.Equal(ReviewStatus.Withdrawn, e.Status));
        Assert.Equal((0, 3), Counts(_service.WithdrawReviews(all)));
        await Assert.ThrowsAsync<ReviewConflictException>(() => _service.ResolveReviewAsync(new ReviewResolveRequest { RunId = run.RunId!, ItemId = "r1", Route = "block" }));
        Assert.Equal((0, 0), (Count("onBlock"), Count("finish")));

        Assert.Equal((3, 0), Counts(_service.WithdrawReviews(all, restore: true)));
        Assert.Equal(3, _service.Reviews.ListEntries().Count);
        Assert.All(_service.Reviews.ListEntries(), e => Assert.Equal(ReviewStatus.Pending, e.Status));

        static (int, int) Counts(ReviewWithdrawResult r) => (r.Done, r.Skipped);
    }

    [Fact]
    public async Task ChatAndMcpCanReadButNotDecide()
    {
        var run = await RunAsync(Pipeline(), "review");
        var host = new McpServerHost(_profiles, _decisions, "mock", _pipelines, _service, _runs, chatMode: true);
        async Task<string> Call(string name, object args) => (await host.HandleMessageAsync(JsonSerializer.Serialize(
            new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments = args } })))!;

        Assert.Contains("file-1.json", await Call("list_pending_reviews", new { }));
        Assert.Contains("contextText", await Call("list_pending_reviews", new { runId = run.RunId, id = "r1" }));
        var hash = _service.Versions.List("profile", "gate")[0].Hash;
        Assert.Contains(hash, await Call("list_definition_versions", new { kind = "profile", key = "gate" }));
        Assert.Contains("Risky?", await Call("get_definition_version", new { kind = "profile", key = "gate", hash }));
        Assert.Contains("required", await Call("get_definition_version", new { kind = "profile" }));
        Assert.DoesNotContain(ChatToolNames.AllowedChatTools, n => n.Contains("resolve") || n.Contains("approve"));

        var prompt = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "why?",
            Editor = new ChatEditorContext { View = "reviews", ReviewContext = "selected runId=" + run.RunId + "; id=r1", VersionContext = "kind=profile; key=gate" }
        });
        Assert.Contains("Active screen: reviews", prompt);
        Assert.Contains(run.RunId, prompt);
        Assert.Contains("version history dialog is OPEN", prompt);
        Assert.Contains("list_pending_reviews", ChatService.BuildSystemPrompt());
        var guide = new ChatAuthoring(_profiles, _decisions, _pipelines, _service).Guide("all");
        Assert.Contains("reviewInbox", guide);
        Assert.Contains("versionHistory", guide);
    }

    private sealed class BarrierAiRunner(Func<PipelineAiRequest, Task<PipelineAiResult>> handler) : IPipelineAiRunner
    {
        public Task<PipelineAiResult> RunAsync(string engine, PipelineAiRequest request, CancellationToken cancellationToken = default) =>
            handler(request);
    }

    [Fact]
    public async Task ConcurrentApprovalsOnSameRecord_PreserveBothFieldUpdates()
    {
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var ai = new BarrierAiRunner(async req =>
        {
            var isA = req.Prompt.Contains("TASK_A", StringComparison.Ordinal);
            if (Interlocked.Increment(ref entered) == 2)
            {
                bothEntered.TrySetResult();
            }

            await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (isA)
            {
                await releaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));
                return new PipelineAiResult { Text = "from-a" };
            }

            return new PipelineAiResult { Text = "from-b" };
        });

        var svc = new PipelineExecutionService(_profiles, _decisions, _pipelines, _runs, new ScriptExecutionService(), aiRunner: ai);
        var workDir = Path.Combine(_dir, "work");
        Directory.CreateDirectory(workDir);

        var pipeline = Pipeline(
            new PipelinePostActionDef
            {
                Id = "a1",
                Trigger = "complete",
                ActionType = "agent",
                RequireConfirmation = true,
                Agent = new PipelineAgentConfig
                {
                    Engine = "claude",
                    Task = "TASK_A",
                    WorkDirectory = workDir,
                    OutputField = "field_a"
                }
            },
            new PipelinePostActionDef
            {
                Id = "a2",
                Trigger = "complete",
                ActionType = "agent",
                RequireConfirmation = true,
                Agent = new PipelineAgentConfig
                {
                    Engine = "claude",
                    Task = "TASK_B",
                    WorkDirectory = workDir,
                    OutputField = "field_b"
                }
            });

        var run = await svc.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "p",
            Pipeline = pipeline,
            Mode = "live",
            PreloadedRecords =
            [
                new PipelineRecord
                {
                    RecordId = "R1",
                    Index = 0,
                    Source = "doc.txt",
                    ContextKind = "json",
                    ContextText = "{\"lane\":\"allow\"}",
                    ContextPreview = "{\"lane\":\"allow\"}",
                    Fields = new() { ["lane"] = "allow" }
                }
            ]
        });

        Assert.NotNull(run.RunId);
        var batch = svc.Reviews.Get(run.RunId!);
        Assert.NotNull(batch);
        Assert.Equal(2, batch!.Approvals.Count);

        var tA = svc.ApproveReviewActionAsync(new ReviewApproveRequest { RunId = run.RunId!, ApprovalId = "a1", Approve = true });
        var tB = svc.ApproveReviewActionAsync(new ReviewApproveRequest { RunId = run.RunId!, ApprovalId = "a2", Approve = true });

        var finishedB = await tB.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("from-b", finishedB.Records[0].Fields["field_b"]?.ToString());

        releaseFirst.TrySetResult();
        await tA.WaitAsync(TimeSpan.FromSeconds(5));

        var finalBatch = svc.Reviews.Get(run.RunId!)!;
        Assert.Equal("from-a", finalBatch.Records[0].Fields["field_a"]?.ToString());
        Assert.Equal("from-b", finalBatch.Records[0].Fields["field_b"]?.ToString());
        Assert.Equal("allow", finalBatch.Records[0].Fields["lane"]?.ToString());
    }
}
