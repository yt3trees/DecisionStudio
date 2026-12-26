using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Portable;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

/// <summary>input.newOnly: a saved pipeline judges only what it has not judged yet.</summary>
public sealed class NewOnlyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "decision-newonly-tests-" + Guid.NewGuid().ToString("N"));
    private readonly DecisionProfileStore _profiles;
    private readonly PipelineStore _pipelines;
    private readonly PipelineRunStore _runs;
    private readonly Backend _backend = new();
    private readonly PipelineExecutionService _service;

    public NewOnlyTests()
    {
        _profiles = new DecisionProfileStore(Path.Combine(_root, "profiles"));
        _pipelines = new PipelineStore(Path.Combine(_root, "pipelines"));
        _runs = new PipelineRunStore(Path.Combine(_root, "history", "pipeline-runs"));
        _service = new PipelineExecutionService(_profiles, new DecisionExecutionService(_profiles, _backend), _pipelines, _runs, new ScriptExecutionService());
        _profiles.SaveProfile("p", new DecisionProfile
        {
            Id = "p", Name = "P", Threshold = 0.75,
            Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "risk", Instructions = "risk?" }],
            Routes =
            [
                new DecisionRouteDef { Id = "hold", AgentAction = "ask_human", Condition = new DecisionRouteCondition { Question = "risk", Operator = "gte", UseProfileThreshold = true } },
                new DecisionRouteDef { Id = "ok", AgentAction = "proceed", Condition = new DecisionRouteCondition { IsDefault = true } }
            ]
        }, null);
        Directory.CreateDirectory(Inbox);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* Windows temp cleanup */ }
    }

    private string Inbox => Path.Combine(_root, "inbox");
    private void Put(string name, string text) => File.WriteAllText(Path.Combine(Inbox, name), text);

    private PipelineDefinition Save(Action<PipelineDefinition>? change = null, string key = "intake")
    {
        var pipeline = new PipelineDefinition
        {
            Id = key.Split('/').Last(), Name = key, ProfileKey = "p",
            Input = new PipelineInputConfig { FolderPath = Inbox, SearchPattern = "*.txt;*.csv", NewOnly = new PipelineNewOnlyConfig { Enabled = true } }
        };
        change?.Invoke(pipeline);
        _pipelines.SavePipeline(key, pipeline);
        return pipeline;
    }

    private Task<PipelineRunResult> Run(string key = "intake", Action<PipelineRunRequest>? change = null, CancellationToken cancellationToken = default)
    {
        var request = new PipelineRunRequest { PipelineKey = key, Mode = "live" };
        change?.Invoke(request);
        return _service.ExecutePipelineAsync(request, cancellationToken);
    }

    [Fact]
    public async Task SecondRunFindsNothing_AndAChangedFileIsJudgedAgain()
    {
        Save();
        Put("a.txt", "one");
        Put("b.txt", "two RISKY");
        var first = await Run();
        Assert.Equal(2, first.TotalRecords);
        Assert.Equal((2, 0, 0, 1), (first.NewOnly!.NewCount, first.NewOnly.ChangedCount, first.NewOnly.KnownCount, first.NewOnly.SeenCount));

        var second = await Run();
        Assert.Null(second.ErrorMessage);
        Assert.Empty(second.Records);
        Assert.Equal(2, second.NewOnly!.KnownCount);
        Assert.Equal(2, _backend.Calls);

        // Only the time of the file changed: nothing to do.
        File.SetLastWriteTimeUtc(Path.Combine(Inbox, "a.txt"), DateTime.UtcNow.AddDays(-3));
        Assert.Empty((await Run()).Records);

        Put("a.txt", "one, corrected");
        var third = await Run();
        var record = Assert.Single(third.Records);
        Assert.True(record.Changed);
        Assert.Equal((0, 1, 1), (third.NewOnly!.NewCount, third.NewOnly.ChangedCount, third.NewOnly.KnownCount));
        Assert.Equal(3, _backend.Calls);
    }

    [Fact]
    public async Task WorkbookRowsAndDocumentsAreRememberedToo()
    {
        Save(p => p.Input.SearchPattern = "*.txt;*.xlsx;*.pdf");
        void Book(params string[] texts) => File.WriteAllBytes(Path.Combine(Inbox, "b.xlsx"),
            Decision.Core.Engine.SimpleXlsxExporter.ExportTable("s", ["text"], texts.Select(x => (IReadOnlyList<string>)[x]).ToList()));
        Put("a.txt", "one");
        Book("aaa", "bbb");
        TestPdf.Write(Inbox, "c.pdf", [new(50, 700, "contract")]);
        Assert.Equal(4, (await Run()).TotalRecords);

        // A file before the workbook and a row at its top move every row down.
        Put("a0.txt", "zero");
        Book("new", "aaa", "bbb");
        var again = await Run();
        Assert.Equal((2, 4), (again.NewOnly!.NewCount, again.NewOnly.KnownCount));
    }

    [Fact]
    public async Task RowsAreKnownByContent_AndByTheKeyFieldWhenSet()
    {
        Save();
        Put("list.csv", "no,text\n1,aaa\n2,bbb\n");
        Assert.Equal(2, (await Run()).TotalRecords);

        // Re-ordered, and one more row that repeats another word for word.
        Put("list.csv", "no,text\n2,bbb\n1,aaa\n2,bbb\n");
        var again = await Run();
        Assert.Single(again.Records);
        Assert.Equal((1, 2), (again.NewOnly!.NewCount, again.NewOnly.KnownCount));

        Save(p => p.Input.NewOnly!.KeyField = "no", "keyed");
        Put("list.csv", "no,text\n1,aaa\n2,bbb\n");
        await Run("keyed");
        Put("list.csv", "no,text\n2,bbb changed\n1,aaa\n3,ccc\n");
        var keyed = await Run("keyed");
        Assert.Equal((1, 1, 1), (keyed.NewOnly!.NewCount, keyed.NewOnly.ChangedCount, keyed.NewOnly.KnownCount));
        Assert.True(keyed.Records.Single(r => (string?)r.Fields["no"] == "2").Changed);
    }

    [Fact]
    public async Task FailedRecordsAreJudgedAgain()
    {
        Save();
        Put("a.txt", "one");
        Put("b.txt", "BROKEN");
        var first = await Run();
        Assert.Equal(1, first.ErrorCount);
        _backend.Broken = false;
        var second = await Run();
        Assert.Equal("b.txt", Assert.Single(second.Records).Source);
    }

    [Fact]
    public async Task MockDryRunTrialSelectionAndHandedOverFiles_NeitherFilterNorRemember()
    {
        var pipeline = Save();
        Put("a.txt", "one");
        await Run(change: r => r.Mode = "mock");
        await Run(change: r => r.DryRun = true);
        await Run(change: r => r.Trial = true);
        var all = await Run(change: r => r.SelectedRecordIds = ["rec-1"]);
        Assert.Null(all.NewOnly);
        await _service.ExecuteHandedOverAsync(new PipelineRunRequest { PipelineKey = "intake", Mode = "live" },
            [new QuickInputFile { Name = "x.txt", Data = "other"u8.ToArray() }]);
        var preview = await _service.PreprocessAsync(pipeline);
        await Run(change: r => r.PreloadedRecords = preview.Records);
        Assert.Empty(_service.NewOnly.Load("intake").Items);

        await Run();
        Assert.Single((await Run(change: r => r.Mode = "mock")).Records);
    }

    [Fact]
    public async Task NewItemsBehindMoreThanMaxRecordsOfKnownOnes_AreReached()
    {
        Save(p => p.Input.MaxRecords = 2);
        foreach (var n in new[] { "a", "b", "c", "d", "e" }) Put(n + ".txt", n);
        Assert.Equal(["a.txt", "b.txt"], (await Run()).Records.Select(r => r.Source));
        Assert.Equal(["c.txt", "d.txt"], (await Run()).Records.Select(r => r.Source));
        Assert.Equal(["e.txt"], (await Run()).Records.Select(r => r.Source));
        Assert.Empty((await Run()).Records);
    }

    [Fact]
    public async Task AnExcelInputReadsPastMaxRows()
    {
        var book = Path.Combine(_root, "list.xlsx");
        File.WriteAllBytes(book, SimpleXlsxExporter.ExportPipelineRun(new PipelineRunResult
        {
            Columns = ["text"],
            Records = [.. new[] { "r1", "r2", "r3" }.Select(t => new PipelineRecordResult { Fields = new() { ["text"] = t } })]
        }));
        Save(p =>
        {
            p.Input = new PipelineInputConfig
            {
                SourceType = "connector", MaxRecords = 2, NewOnly = new PipelineNewOnlyConfig { Enabled = true, KeyField = "text" },
                Connector = new Decision.Core.Connectors.PipelineConnectorConfig
                {
                    Id = "excel", Settings = new() { ["path"] = System.Text.Json.Nodes.JsonValue.Create(book) }
                }
            };
        });
        var first = await Run();
        Assert.Null(first.ErrorMessage);
        Assert.Equal(2, first.TotalRecords);
        Assert.Equal(1, (await Run()).TotalRecords);
        Assert.Equal(0, (await Run()).TotalRecords);
    }

    [Fact]
    public async Task ScriptRecordsAreKnownByTheFileTheyNameOnce()
    {
        Save(p => p.Preprocess = new PipelinePreprocessConfig
        {
            Enabled = true,
            Script = "foreach ($f in $InputFiles) { $p = $f.FullName; if (-not $p) { $p = $f }; [pscustomobject]@{ source = [IO.Path]::GetFileName($p); text = [IO.File]::ReadAllText($p) } }"
        });
        Put("a.txt", "one");
        var first = await Run();
        Assert.True(first.ErrorMessage is null, first.ErrorMessage);
        Assert.Single(first.Records);
        Put("a.txt", "one, corrected");
        var second = await Run();
        Assert.Equal((0, 1), (second.NewOnly!.NewCount, second.NewOnly.ChangedCount));
    }

    [Fact]
    public async Task NothingNewRunsNoStep_AndAScheduledRunLeavesNoRun()
    {
        Save(p => p.PostActions =
        [
            new PipelinePostActionDef { Id = "after", Trigger = "complete", ActionType = "script", Script = "'done'", RequireConfirmation = false }
        ]);
        Put("a.txt", "one");
        Assert.Single((await Run()).PostActionResults);
        var nothing = await Run();
        Assert.Empty(nothing.PostActionResults);
        Assert.NotNull(_runs.GetRun(nothing.RunId));
        var scheduled = await Run(change: r => r.Scheduled = true);
        Assert.Null(_runs.GetRun(scheduled.RunId));
        Assert.Equal(1, scheduled.NewOnly!.KnownCount);
    }

    [Fact]
    public async Task Branches_RememberTheRecordsNoAiJudged()
    {
        Save(p =>
        {
            p.ProfileKey = string.Empty;
            p.Preprocess = new PipelinePreprocessConfig { ContextKind = "text" };
            p.Branches =
            [
                new PipelineBranchDef { Id = "skip", Condition = new DecisionRouteCondition { Input = "source", Operator = "eq", StringValue = "a.txt" } },
                new PipelineBranchDef { Id = "ai", ProfileKey = "p", Condition = new DecisionRouteCondition { IsDefault = true } }
            ];
        });
        Put("a.txt", "one");
        Put("b.txt", "two");
        var first = await Run();
        Assert.True(first.Records[0].SkippedAi);
        Assert.Equal(2, first.NewOnly!.NewCount);
        var second = await Run();
        Assert.Empty(second.Records);
        Assert.Equal(1, _backend.Calls);
    }

    [Fact]
    public async Task AStoppedRunRemembersNothing_ItsRecordsWentNowhere()
    {
        Save(p => p.Concurrency = 1);
        foreach (var n in new[] { "a", "b", "c" }) Put(n + ".txt", n);
        using var stop = new CancellationTokenSource();
        _backend.OnCall = n => { if (n == 2) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(cancellationToken: stop.Token));
        _backend.OnCall = null;
        Assert.Equal(["a.txt", "b.txt", "c.txt"], (await Run()).Records.Select(r => r.Source));
    }

    [Fact]
    public async Task ChangedRulesAreTold_NotRedoneUntilAsked()
    {
        Save();
        Put("a.txt", "one");
        await Run();
        Assert.False(_service.NewOnlyStatus("intake").RulesChanged);

        var doc = _profiles.GetProfile("p")!;
        doc.Profile.Routes[0].Label = "renamed";
        _profiles.SaveProfile("p", doc.Profile, null);
        Assert.False(_service.NewOnlyStatus("intake").RulesChanged);

        doc.Profile.Threshold = 0.5;
        _profiles.SaveProfile("p", doc.Profile, null);
        Assert.True(_service.NewOnlyStatus("intake").RulesChanged);
        Put("b.txt", "two");
        var run = await Run();
        Assert.True(run.NewOnly!.RulesChanged);
        Assert.Single(run.Records);
        Assert.True(_service.NewOnlyStatus("intake").RulesChanged);

        var all = await Run(change: r => r.RecheckAll = true);
        Assert.Equal(2, all.TotalRecords);
        Assert.Equal((0, true), (all.NewOnly!.KnownCount, all.NewOnly.RecheckAll));
        Assert.False(_service.NewOnlyStatus("intake").RulesChanged);

        _profiles.SaveProfile("p", Change(doc.Profile), null);
        Assert.True(_service.NewOnlyStatus("intake").RulesChanged);
        _service.AcceptNewOnlyRules("intake");
        Assert.False(_service.NewOnlyStatus("intake").RulesChanged);

        static DecisionProfile Change(DecisionProfile p) { p.Questions[0].Instructions = "another question"; return p; }
    }

    [Fact]
    public async Task StatusCountsTheDays_AndMemoryFollowsARename()
    {
        Save(key: "a/intake");
        Put("a.txt", "one RISKY");
        await Run("a/intake");
        var status = _service.NewOnlyStatus("a/intake");
        Assert.Equal((true, 1), (status.Enabled, status.Remembered));
        var day = Assert.Single(status.Days);
        Assert.Equal((1, 1), (day.Arrived, day.Seen));

        _service.NewOnly.Move("a/intake", "b/intake");
        Assert.Empty(_service.NewOnly.Load("a/intake").Items);
        Assert.Single(_service.NewOnly.Load("b/intake").Items);
        _service.NewOnly.Move("b/intake", "B/Intake");
        Assert.Single(_service.NewOnly.Load("b/intake").Items);
        _service.NewOnly.Delete("b/intake");
        Assert.Empty(_service.NewOnly.Load("b/intake").Items);
    }

    [Fact]
    public async Task APortableBundle_StartsWithNothingRemembered_AndRemembersBetweenItsRuns()
    {
        Save();
        Put("a.txt", "one");
        await Run(); // The author has judged it; the recipient has not.

        var bundle = Path.Combine(_root, "bundle");
        await new PipelinePortableExporter(_profiles, _pipelines).ExportAsync("intake",
            new PortableExportOptions { OutputDirectory = bundle, IncludeRuntime = false, CreateZip = false });
        Assert.False(Directory.Exists(Path.Combine(bundle, "history")));
        File.WriteAllText(Path.Combine(bundle, "input", "a.txt"), "one");

        async Task<PortableRunOutcome> Bundled(bool recheckAll = false)
        {
            await using var runner = new PortableRunner(bundle, _backend);
            return await runner.RunAsync(new PortableRunOptions { RecheckAll = recheckAll });
        }

        Assert.Equal(1, (await Bundled()).Result!.TotalRecords);
        Assert.Equal(0, (await Bundled()).Result!.TotalRecords);
        Assert.Equal(1, (await Bundled(recheckAll: true)).Result!.TotalRecords);
    }

    private sealed class Backend : IDecisionBackend
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public bool Broken { get; set; } = true;
        public Action<int>? OnCall { get; set; }

        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DecisionModelSummary>>([]);

        public Task<DecisionBackendAskResult> AskAsync(string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions,
            string? model = null, int timeoutMs = 5000, string? purpose = null, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            OnCall?.Invoke(call);
            cancellationToken.ThrowIfCancellationRequested();
            if (Broken && contextText.Contains("BROKEN", StringComparison.Ordinal)) throw new InvalidOperationException("broken");
            return Task.FromResult(new DecisionBackendAskResult(
                [new DecisionAnswerDto { Kind = "boolean", Name = "risk", Probability = contextText.Contains("RISKY") ? 0.9 : 0.1 }], model, 1));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
