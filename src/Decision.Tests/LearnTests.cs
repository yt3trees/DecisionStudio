using System.Text;
using Decision.Core.Chat;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Learn;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Core.Work;
using Xunit;

namespace Decision.Tests;

/// <summary>From past decisions: dividing a judged list, measuring criteria, and saving them.</summary>
public sealed class LearnTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("learn").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static LearnRows Table(string[] columns, IEnumerable<string[]> rows) => new()
    {
        Columns = [.. columns],
        Rows = rows.Select(r => columns.Select((c, i) => (c, r[i])).ToDictionary(x => x.c, x => x.Item2)).ToList()
    };

    private static LearnRows Judged(int yes, int no) => Table(["本文", "対応"],
        Enumerable.Range(0, yes).Select(i => new[] { $"停止 {i}", "急ぎ" }).Concat(Enumerable.Range(0, no).Select(i => new[] { $"質問 {i}", "通常" })));

    [Fact]
    public void TheSameDecisionWrittenTwoWaysIsOneKind_AndRowsWithoutOneAreLeftOut()
    {
        var table = Table(["本文", "結果"],
        [
            ["a", "承認"], ["b", "承認 "], ["c", "　承認"], ["d", "ＮＧ"], ["e", "NG"], ["f", ""], ["g", "  "], ["a", "承認"]
        ]);
        var split = LearnTable.Split(table, "結果", ["本文"]);
        Assert.Equal([("承認", 3), ("NG", 2)], split.Classes.Select(c => (c.Label.Normalize(NormalizationForm.FormKC), c.Count)));
        Assert.Equal(2, split.EmptyDecision);
        Assert.Equal(1, split.Duplicates);
        Assert.Equal("承認 1", LearnTable.Fold(" 承認　１ "));
    }

    [Fact]
    public void RowsAreDividedTheSameWayEveryTime_WithNoneOnBothSides()
    {
        var table = Judged(100, 300);
        var split = LearnTable.Split(table, "対応", ["本文"]);
        Assert.Equal(split.Test, LearnTable.Split(table, "対応", ["本文"]).Test);
        Assert.Empty(split.Examples.Intersect(split.Test));
        Assert.Equal(16, split.Examples.Count); // 8 of each kind.
        Assert.Equal(LearnTable.MaxTest, split.Test.Count);
        var urgent = split.Test.Count(i => table.Rows[i]["対応"] == "急ぎ");
        Assert.InRange(urgent, 47, 50); // In proportion: 92 of 384.
    }

    [Fact]
    public void ManyKindsShareTheExamples_AndOneKindOrTooManyGiveNothingToMeasure()
    {
        var twelve = Table(["t", "k"], Enumerable.Range(0, 240).Select(i => new[] { $"r{i}", "k" + i % 12 }));
        Assert.Equal(36, LearnTable.Split(twelve, "k", ["t"]).Examples.Count);

        var one = Table(["t", "k"], Enumerable.Range(0, 20).Select(i => new[] { $"r{i}", "only" }));
        Assert.Empty(LearnTable.Split(one, "k", ["t"]).Test);
        var thirteen = Table(["t", "k"], Enumerable.Range(0, 130).Select(i => new[] { $"r{i}", "k" + i % 13 }));
        Assert.Empty(LearnTable.Split(thirteen, "k", ["t"]).Test);

        // A kind with a single row is read, not measured.
        var rare = Table(["t", "k"], Enumerable.Range(0, 40).Select(i => new[] { $"r{i}", i == 0 ? "rare" : "usual" }));
        var split = LearnTable.Split(rare, "k", ["t"]);
        Assert.Contains(0, split.Examples);
        Assert.DoesNotContain(0, split.Test);
    }

    [Fact]
    public void SharesStayInProportionAndWithinTheLimit()
    {
        Assert.Equal([3, 4], LearnTable.Shares([3, 4], 200));
        Assert.Equal([1, 199], LearnTable.Shares([1, 10_000], 200));
        Assert.Equal(200, LearnTable.Shares([333, 333, 334], 200).Sum());
    }

    [Fact]
    public void TheDecisionColumnIsGuessed_AndColumnsThatGiveItAwayOrNameAPersonAreLeftOut()
    {
        var table = Table(["受付番号", "担当者", "種別", "本文", "区分コード", "対応理由", "対応"],
            Enumerable.Range(0, 60).Select(i => new[]
            {
                "A" + i, "担当" + i % 3, i % 2 == 0 ? "質問" : "依頼", $"本文 {i}", i % 3 == 0 ? "U" : "N", $"理由 {i}", i % 3 == 0 ? "急ぎ" : "通常"
            }));
        Assert.Equal("対応", LearnTable.GuessDecisionColumn(table));
        var columns = LearnTable.Columns(table, "対応").ToDictionary(c => c.Name);
        Assert.Equal("match", columns["区分コード"].Leak);
        Assert.Equal("name", columns["対応理由"].Leak);
        Assert.True(columns["担当者"].Personal);
        Assert.Equal(["種別", "本文"], columns.Values.Where(c => c.Suggested).Select(c => c.Name));
        Assert.False(columns["対応"].Usable);
    }

    private static LearnScore Score(string truth, string? ai, double confidence, double? margin = null, bool tied = false) =>
        new(truth, new LearnAnswer { Label = ai, Confidence = confidence, Margin = margin ?? Math.Abs(2 * confidence - 1), Tied = tied });

    [Fact]
    public void TheCountsFollowTheLine_AndEvenOrMissingAnswersAlwaysGoToAPerson()
    {
        var scores = new[]
        {
            Score("a", "a", 0.99), Score("a", "b", 0.80), Score("b", "b", 0.805), Score("b", "a", 0.5), Score("a", "a", 0.9, tied: true), Score("b", null, 0)
        };
        var lines = LearnMath.Lines(scores, ["a", "b"]);
        Assert.Equal([1.01, 0.99, 0.80], lines.Select(l => l.Line)); // 0.805 and 0.80 are one step.
        Assert.Equal((0, 0, 6), (lines[0].Auto, lines[0].Match, lines[0].Look));
        Assert.Equal((3, 2, 3), (lines[2].Auto, lines[2].Match, lines[2].Look));
        Assert.Equal(new LearnKindCount("a", 2, 1, 1), lines[2].Kinds[0]);
        Assert.Null(LearnMath.Recommended(lines));
    }

    [Fact]
    public void TheSuggestionHandsOverTheMostThatStillMatches()
    {
        var scores = Enumerable.Range(0, 20).Select(_ => Score("a", "a", 0.9))
            .Append(Score("a", "b", 0.8))
            .Concat(Enumerable.Range(0, 5).Select(_ => Score("a", "b", 0.7))).ToList();
        var lines = LearnMath.Lines(scores, ["a", "b"]);
        var best = lines[LearnMath.Recommended(lines)!.Value];
        Assert.Equal((0.8, 21, 20), (best.Line, best.Auto, best.Match)); // 20/21 is 95%; 20/26 is not.

        var few = LearnMath.Lines(Enumerable.Range(0, 9).Select(_ => Score("a", "a", 0.99)).ToList(), ["a", "b"]);
        Assert.Null(LearnMath.Recommended(few));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void TheSavedRulesSendToAPersonExactlyTheRowsTheNumbersSayTheyDo(int kinds)
    {
        string[] labels = ["承認", "却下", "保留"];
        labels = labels[..kinds];
        var criteria = new LearnCriteria { Instructions = "?", YesLabel = "承認", Kinds = labels.Select(l => new LearnKind { Label = l, Hint = l }).ToList() };
        foreach (var line in new[] { 0.0, 0.5, 0.7, 0.8, 1.0, LearnMath.TrustNothing })
        {
            var profile = LearnRules.Profile("p", criteria, labels, line, japanese: true);
            foreach (var p in new[] { 0.0, 0.1, 0.2, 0.3, 0.45, 0.5, 0.55, 0.7, 0.8, 0.9, 1.0 })
            {
                var answer = kinds == 2
                    ? new DecisionAnswerDto { Kind = "boolean", Name = "decision", Probability = p }
                    : new DecisionAnswerDto
                    {
                        Kind = "choice", Name = "decision", Value = p >= 0.34 ? "承認" : "却下", Confidence = Math.Max(p, (1 - p) / 2),
                        Probabilities = new() { ["承認"] = p, ["却下"] = (1 - p) / 2, ["保留"] = (1 - p) / 2 }
                    };
                var label = LearnRules.Predicted(answer, criteria, labels);
                var stored = new LearnAnswer { Label = label, Confidence = AnswerMetrics.Confidence(answer) ?? 0, Margin = AnswerMetrics.Margin(answer) ?? 0 };
                var route = RouteEvaluator.Evaluate(profile, [answer]);
                Assert.Equal(LearnMath.Delegated(stored, line), route.RouteId != LearnRules.UnsureRoute);
                if (route.RouteId != LearnRules.UnsureRoute) Assert.Equal(label, route.RouteLabel);
            }
        }
    }

    [Theory]
    [InlineData(0.0, 0.95)]
    [InlineData(0.8, 0.95)]
    [InlineData(0.8, null)]
    [InlineData(LearnMath.TrustNothing, 0.99)]
    [InlineData(LearnMath.TrustNothing, null)]
    public void ChoiceWithoutProbabilitiesNeverSlipsIntoAutoProceed(double line, double? confidence)
    {
        string[] labels = ["承認", "却下", "保留"];
        var criteria = new LearnCriteria { Instructions = "?", Kinds = labels.Select(l => new LearnKind { Label = l, Hint = l }).ToList() };
        var profile = LearnRules.Profile("p", criteria, labels, line, japanese: true);
        var answer = new DecisionAnswerDto
        {
            Kind = "choice",
            Name = LearnRules.QuestionName,
            Value = "承認",
            Confidence = confidence,
            Probabilities = null,
            Tied = false
        };
        var stored = new LearnAnswer
        {
            Label = LearnRules.Predicted(answer, criteria, labels),
            Confidence = AnswerMetrics.Confidence(answer) ?? 0,
            Margin = AnswerMetrics.Margin(answer) ?? 0,
            Tied = answer.Tied
        };
        var route = RouteEvaluator.Evaluate(profile, [answer]);

        Assert.False(LearnMath.Delegated(stored, line));
        Assert.Equal(AgentActions.AskHuman, route.AgentAction);
        Assert.NotEqual(LearnRules.RouteId(0), route.RouteId);
    }

    [Fact]
    public void TheAiReplyIsReadOnlyWhenEveryKindHasItsHint()
    {
        string[] labels = ["急ぎ", "通常"];
        var read = LearnRules.Parse("""Here: {"question":"急ぎ?","yesKind":"急ぎ","kinds":[{"kind":"急ぎ","hint":"止まっている","rows":[1,99]},{"kind":"通常","hint":"質問","rows":[2]}]}""",
            labels, new HashSet<int> { 0, 1 });
        Assert.Equal("急ぎ", read.YesLabel);
        Assert.Equal([1], read.Kinds[0].Rows); // 99 was not shown to the AI.
        Assert.Equal("badReply", Assert.Throws<LearnException>(() => LearnRules.Parse("""{"question":"q","yesKind":"急ぎ","kinds":[]}""", labels, new HashSet<int>())).Code);
        Assert.Equal("badReply", Assert.Throws<LearnException>(() => LearnRules.Parse("no json", labels, new HashSet<int>())).Code);
    }

    /* ---------- The whole way, with stand-ins for both AIs ---------- */

    private sealed class Judge : IDecisionBackend
    {
        public bool Broken { get; set; }
        public int Calls;
        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DecisionModelSummary>>([]);
        public Task<DecisionBackendAskResult> AskAsync(string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions,
            string? model = null, int timeoutMs = 5000, string? purpose = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            if (Broken) throw new DecisionBackendException("authenticationRequired", "Sign in first.");
            // Sure that "停止" is urgent, unsure about one row, and wrong about another.
            var p = contextText.Contains("停止 3\n") || contextText.EndsWith("停止 3") ? 0.6 : contextText.Contains("停止") ? 0.97 : 0.03;
            if (contextText.EndsWith("質問 5")) p = 0.9;
            return Task.FromResult(new DecisionBackendAskResult([new DecisionAnswerDto { Kind = "boolean", Name = questions[0].Name, Probability = p }], "fake", 1));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Writer : IPipelineAiRunner
    {
        public List<PipelineAiRequest> Requests { get; } = [];
        public string Hint { get; set; } = "止まっている";
        public Task<PipelineAiResult> RunAsync(string engine, PipelineAiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new PipelineAiResult
            {
                Success = true,
                StructuredJson = $$"""{"question":"急ぎですか?","yesKind":"急ぎ","kinds":[{"kind":"急ぎ","hint":"{{Hint}}","rows":[1]},{"kind":"通常","hint":"質問している","rows":[]}]}"""
            });
        }
    }

    private (LearnService Service, Judge Judge, Writer Writer, DecisionProfileStore Profiles, PipelineStore Pipelines, DecisionExecutionService Decisions) Make()
    {
        var profiles = new DecisionProfileStore(Path.Combine(_dir, "profiles"));
        var pipelines = new PipelineStore(Path.Combine(_dir, "pipelines"));
        var judge = new Judge();
        var writer = new Writer();
        var decisions = new DecisionExecutionService(profiles, judge);
        var service = new LearnService(new WorkFolder(() => Path.Combine(_dir, "history", "learn")), decisions, writer, profiles, pipelines);
        return (service, judge, writer, profiles, pipelines, decisions);
    }

    private static LearnCreateRequest Upload(string name = "問い合わせ.csv")
    {
        var csv = new StringBuilder("本文,担当者,対応\n");
        for (var i = 0; i < 30; i++) csv.Append($"停止 {i},山,急ぎ\n質問 {i},川,通常\n");
        return new() { Files = [new QuickInputFile { Name = name, Data = Encoding.UTF8.GetBytes(csv.ToString()) }] };
    }

    [Fact]
    public async Task AListBecomesCriteria_IsMeasured_Revised_AndSaved()
    {
        var (service, judge, writer, profiles, pipelines, decisions) = Make();
        var work = await service.CreateAsync(Upload());
        Assert.Equal("対応", work.DecisionColumn);
        Assert.Equal(["本文"], work.InputColumns);
        Assert.Equal(16, work.Examples.Count);
        Assert.Equal(44, work.Test.Count);

        work = await service.DraftAsync(work.Id, new LearnAiRequest("claude", null));
        Assert.Equal("ai", work.Criteria!.Source);
        var prompt = writer.Requests.Single().Prompt;
        Assert.DoesNotContain("担当者", prompt); // Left out columns never leave.
        Assert.DoesNotContain("30", prompt.Split("Examples")[0]); // Nor how common a kind is.

        var seen = new List<int>();
        await service.RunAsync(work.Id, "live", (done, _) => { seen.Add(done); return Task.CompletedTask; });
        Assert.Equal(44, judge.Calls);
        Assert.Equal(44, seen[^1]);
        await service.RunAsync(work.Id, "live", (_, _) => Task.CompletedTask);
        Assert.Equal(44, judge.Calls); // Nothing left to judge.

        // Rows the stand-in gets wrong are chosen from what it answered.
        var rows = service.Get(work.Id).Rows;
        work = service.Get(work.Id).Work;
        var row = work.Test.First(i => rows.Rows[i]["対応"] == "通常");
        work.Answers[row] = new LearnAnswer { Label = "急ぎ", Confidence = 0.9, Margin = 0.8 };
        new WorkFolder(() => Path.Combine(_dir, "history", "learn")).Save(work.Id, work);
        work = service.Mark(work.Id, row, "ai");
        Assert.Equal("急ぎ", LearnService.Truth(work, rows, row));
        Assert.Equal("通常", rows.Rows[row]["対応"]); // The list's own value stays.
        service.Mark(work.Id, row, "past");
        writer.Hint = "止まっていて困っている";
        work = await service.ReviseAsync(work.Id, new LearnAiRequest("claude", null));
        Assert.Contains("the model got these rows wrong", writer.Requests[^1].Prompt);
        Assert.Equal([row], work.Excluded);
        Assert.DoesNotContain(row, work.Test);
        Assert.Empty(work.Answers); // The check has to run again.
        Assert.Equal("notChecked", Assert.Throws<LearnException>(() => service.Save(work.Id, new("急ぎの仕分け", 0.9))).Code);
        await service.RunAsync(work.Id, "live", (_, _) => Task.CompletedTask);

        var saved = service.Save(work.Id, new("急ぎの仕分け", 0.9));
        var profile = profiles.GetProfile(saved.ProfileKey)!;
        Assert.Equal(["unsure", "kind1", "kind2", "unanswered"], profile.Profile.Routes.Select(r => r.Id));
        Assert.All(profile.Profile.Routes, r => Assert.NotNull(r.AgentAction));
        Assert.InRange(profile.TestSuite.Cases.Count, 10, 30);
        Assert.Equal(0, (await decisions.RunTestSuiteAsync(saved.ProfileKey, "mock")).Failed);

        var pipeline = pipelines.GetPipeline(saved.PipelineKey)!.Pipeline;
        Assert.Equal("inbox/急ぎの仕分け", pipeline.Input.FolderPath);
        Assert.True(Directory.Exists(Path.Combine(_dir, "inbox", "急ぎの仕分け")));
        // A second save gets its own keys.
        Assert.Equal("急ぎの仕分け-2", service.Save(work.Id, new("急ぎの仕分け", 0.9)).PipelineKey);
    }

    [Fact]
    public async Task TheSavedPipelineReadsAWorkbookAndAShiftJisList_AsTheTextThatWasMeasured()
    {
        var (service, _, _, profiles, pipelines, decisions) = Make();
        var work = await service.CreateAsync(Upload());
        await service.DraftAsync(work.Id, new LearnAiRequest("claude", null));
        await service.RunAsync(work.Id, "live", (_, _) => Task.CompletedTask);
        var saved = service.Save(work.Id, new("仕分け", 0.9));
        var pipeline = pipelines.GetPipeline(saved.PipelineKey)!.Pipeline;
        var inbox = Path.Combine(_dir, "inbox", "仕分け");
        _ = TextFileCodec.Decode([]); // Registers Shift_JIS.
        File.WriteAllBytes(Path.Combine(inbox, "a.csv"), Encoding.GetEncoding(932).GetBytes("本文,担当者\n停止 100,山\n"));
        File.WriteAllBytes(Path.Combine(inbox, "b.xlsx"), SimpleXlsxExporter.ExportTable("s", ["本文"], [["質問 100"]]));

        var runner = new PipelineExecutionService(profiles, decisions, pipelines,
            new PipelineRunStore(Path.Combine(_dir, "history", "pipeline-runs")), new ScriptExecutionService());
        var result = await runner.PreprocessAsync(pipeline);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(["本文: 停止 100", "本文: 質問 100"], result.Records.Select(r => r.ContextText));
    }

    [Fact]
    public async Task ItStopsWhenTheAiKeepsFailing_AndCanGoOnLater()
    {
        var (service, judge, _, _, _, _) = Make();
        var work = await service.CreateAsync(Upload());
        await service.DraftAsync(work.Id, new LearnAiRequest("copilot", null));
        judge.Broken = true;
        var failed = await Assert.ThrowsAsync<LearnException>(() => service.RunAsync(work.Id, "live", (_, _) => Task.CompletedTask));
        Assert.Equal("failing", failed.Code);
        Assert.InRange(judge.Calls, 5, 8);
        judge.Broken = false;
        await service.RunAsync(work.Id, "live", (_, _) => Task.CompletedTask);
        Assert.All(service.Get(work.Id).Work.Answers.Values, a => Assert.Null(a.Error));
    }

    [Fact]
    public async Task ChangingWhatIsAskedDropsTheAnswers_AndBadInputIsNamed()
    {
        var (service, _, _, _, _, _) = Make();
        var work = await service.CreateAsync(Upload());
        work = await service.DraftAsync(work.Id, new LearnAiRequest("claude", null));
        await service.RunAsync(work.Id, "live", (_, _) => Task.CompletedTask);
        var criteria = service.Get(work.Id).Work.Criteria!;
        Assert.NotEmpty(service.SaveCriteria(work.Id, criteria).Answers); // Unchanged words.
        criteria.Instructions = "別の聞き方";
        Assert.Empty(service.SaveCriteria(work.Id, criteria).Answers);

        Assert.Equal("noAi", (await Assert.ThrowsAsync<LearnException>(() => service.DraftAsync(work.Id, new LearnAiRequest(null, null)))).Code);
        Assert.Equal("noSample", (await Assert.ThrowsAsync<LearnException>(() => service.CreateAsync(new() { Sample = "../../x.csv" }))).Code);
        var document = new LearnCreateRequest { Files = [new QuickInputFile { Name = "a.txt", Data = "hello"u8.ToArray() }] };
        Assert.Equal("notAList", (await Assert.ThrowsAsync<LearnException>(() => service.CreateAsync(document))).Code);
        Assert.Single(service.List()); // What could not be read is not kept.
        Assert.Throws<ArgumentException>(() => service.Get("../x"));
    }

    [Fact]
    public async Task TheBundledSampleIsReadyToGo()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "DecisionStudio.slnx"))) repo = repo.Parent;
        var sample = Path.Combine(repo!.FullName, "samples", "past-decisions", "inquiries.csv");
        var (service, _, _, _, _, _) = Make();
        var work = await service.CreateAsync(new() { Files = [new QuickInputFile { Name = "inquiries.csv", Data = File.ReadAllBytes(sample) }] });
        Assert.Equal("対応", work.DecisionColumn);
        Assert.Equal(["日付", "種別", "本文"], work.InputColumns);
        Assert.Equal(3, LearnService.Classes(work, service.Get(work.Id).Rows).Count);
        Assert.Equal(200, work.Test.Count);
    }

    [Fact]
    public void TheChatIsToldHowToRewriteTheCriteria() =>
        Assert.Contains("named \"decision\"", ChatService.BuildSystemPrompt());

    [Fact]
    public async Task Save_WithTrustNothingLine_GeneratesPassingTestsExpectingUnsure()
    {
        var (service, _, _, profiles, _, decisions) = Make();
        var work = await service.CreateAsync(Upload());
        await service.DraftAsync(work.Id, new LearnAiRequest("claude", null));
        await service.RunAsync(work.Id, "live", (_, _) => Task.CompletedTask);

        var savedTrustNothing = service.Save(work.Id, new("全件確認", LearnMath.TrustNothing));
        var trustNothingDoc = profiles.GetProfile(savedTrustNothing.ProfileKey)!;
        Assert.NotEmpty(trustNothingDoc.TestSuite.Cases);
        Assert.All(trustNothingDoc.TestSuite.Cases, c => Assert.Equal(LearnRules.UnsureRoute, c.ExpectedRoute));
        var trustNothingRun = await decisions.RunTestSuiteAsync(savedTrustNothing.ProfileKey, "mock");
        Assert.Equal(trustNothingDoc.TestSuite.Cases.Count, trustNothingRun.Passed);
        Assert.Equal(0, trustNothingRun.Failed);

        var savedAtOne = service.Save(work.Id, new("確信度1", 1.0));
        var atOneDoc = profiles.GetProfile(savedAtOne.ProfileKey)!;
        Assert.All(atOneDoc.TestSuite.Cases, c => Assert.StartsWith("kind", c.ExpectedRoute));
        var atOneRun = await decisions.RunTestSuiteAsync(savedAtOne.ProfileKey, "mock");
        Assert.Equal(atOneDoc.TestSuite.Cases.Count, atOneRun.Passed);
        Assert.Equal(0, atOneRun.Failed);
    }

    [Fact]
    public async Task ChangingInputColumns_ClearsStaleMarksAndKeepsExcludedOutOfExamplesAndTest()
    {
        var (service, _, writer, _, _, _) = Make();
        var work = await service.CreateAsync(Upload());
        await service.DraftAsync(work.Id, new LearnAiRequest("claude", null));
        await service.RunAsync(work.Id, "live", (_, _) => Task.CompletedTask);

        // Mark one row as "past", revise so it enters Excluded, then mark another row as "past".
        work = service.Get(work.Id).Work;
        var excludedRow = work.Test[0];
        service.Mark(work.Id, excludedRow, "past");
        writer.Hint = "止まっていて困っている";
        work = await service.ReviseAsync(work.Id, new LearnAiRequest("claude", null));
        Assert.Contains(excludedRow, work.Excluded);

        await service.RunAsync(work.Id, "live", (_, _) => Task.CompletedTask);
        work = service.Get(work.Id).Work;
        var staleMarkRow = work.Test[0];
        service.Mark(work.Id, staleMarkRow, "past");
        Assert.Single(service.Get(work.Id).Work.Marks);

        // Change input columns while keeping the same decision column (also check that Excluded stays out of Examples even if re-split puts it there).
        var changed = service.SetColumns(work.Id, new LearnColumnsRequest { DecisionColumn = work.DecisionColumn, InputColumns = ["本文", "担当者"] });
        Assert.Empty(changed.Marks);
        Assert.Empty(changed.Answers);
        Assert.Contains(excludedRow, changed.Excluded);
        Assert.DoesNotContain(excludedRow, changed.Test);
        Assert.DoesNotContain(excludedRow, changed.Examples);

        // Even if an excluded row would be placed into Examples by LearnTable.Split under the new input columns, it must be removed.
        var rows = service.Get(work.Id).Rows;
        var wouldBeExample = LearnTable.Split(rows, changed.DecisionColumn!, ["本文"]).Examples[0];
        changed.Excluded.Add(wouldBeExample);
        new WorkFolder(() => Path.Combine(_dir, "history", "learn")).Save(changed.Id, changed);
        var resplit = service.SetColumns(changed.Id, new LearnColumnsRequest { DecisionColumn = changed.DecisionColumn, InputColumns = ["本文"] });
        Assert.DoesNotContain(wouldBeExample, resplit.Examples);
        Assert.DoesNotContain(wouldBeExample, resplit.Test);
    }
}
