using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Decision.Core.Ask;
using Decision.Core.Chat;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Core.Work;
using Xunit;

namespace Decision.Tests;

/// <summary>"Ask in bulk": what is read, what leaves the PC, what is asked again, and what "use every time" saves.</summary>
public sealed class AskTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ask").FullName;
    private readonly FakeBackend _live = new();
    private readonly FakeAiRunner _writer = new();
    private readonly DecisionProfileStore _profiles;
    private readonly PipelineStore _pipelines;
    private readonly DecisionExecutionService _decisions;
    private readonly AskService _ask;

    public AskTests()
    {
        _ = TextFileCodec.Decode([]); // Registers the Shift_JIS encoding.
        _profiles = new DecisionProfileStore(Path.Combine(_dir, "profiles"));
        _pipelines = new PipelineStore(Path.Combine(_dir, "pipelines"));
        _decisions = new DecisionExecutionService(_profiles, _live);
        _ask = new AskService(new WorkFolder(() => Path.Combine(_dir, "history", "ask")), _decisions, _writer, _pipelines, _profiles);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static DecisionQuestionDef YesNo(string name, string text) => new() { Kind = "boolean", Name = name, Instructions = text };

    private static DecisionQuestionDef Kinds(string name) => new()
    {
        Kind = "choice", Name = name, Instructions = "何の話?", Options = [new() { Value = "料金" }, new() { Value = "その他・分からない" }]
    };

    private static AskCreateRequest File_(string name, string text, Encoding? encoding = null) =>
        new() { Lang = "ja", Files = [new QuickInputFile { Name = name, Data = (encoding ?? new UTF8Encoding(false)).GetBytes(text) }] };

    private const string Voices = "id,氏名,本文\n1,山田太郎,解約したいです\n2,佐藤花子,\"料金が、高い\"\n3,鈴木一郎,便利です\n";

    private async Task<string> OpenAsync(string csv = Voices, params DecisionQuestionDef[] questions)
    {
        var id = (await _ask.CreateAsync(File_("voices.csv", csv))).Work.Id;
        if (questions.Length > 0) _ask.Update(id, new AskUpdateRequest { Questions = [.. questions] });
        return id;
    }

    private async Task<List<(string Type, JsonElement Data)>> RunAsync(string id, int? limit = null, CancellationToken cancellationToken = default)
    {
        var events = new List<(string, JsonElement)>();
        await _ask.RunAsync(id, new AskRunRequest { Limit = limit }, (type, data) =>
        {
            events.Add((type, JsonSerializer.SerializeToElement(data)));
            return Task.CompletedTask;
        }, cancellationToken);
        return events;
    }

    [Fact]
    public async Task ColumnsThatLookPersonalStayHome_ButALongTextDoesNot()
    {
        var csv = "顧客番号,担当,連絡先,メール本文\n"
            + $"1,佐藤,a@example.com,{new string('あ', 70)} 返信は b@example.com へ\n2,鈴木,c@example.com,{new string('い', 70)}\n";
        var view = await _ask.CreateAsync(File_("a.csv", csv, Encoding.GetEncoding(932)));
        Assert.Equal(["連絡先"], view.Work.Columns.Where(c => c.Personal).Select(c => c.Name));
        Assert.Equal(["顧客番号", "担当", "メール本文"], view.Work.SendColumns);
    }

    [Fact]
    public async Task PastedTextBecomesAListOrOneItemPerParagraph()
    {
        var list = await _ask.CreateAsync(new AskCreateRequest { Text = "id,text\n1,hello\n2,bye", Lang = "en" });
        Assert.Equal(["id", "text"], list.Work.Columns.Select(c => c.Name));
        var prose = await _ask.CreateAsync(new AskCreateRequest { Text = "Hello, there.\nStill the first.\n\nSecond, one.", Lang = "en" });
        Assert.Equal(2, prose.Work.Count);
        var lines = await _ask.CreateAsync(new AskCreateRequest { Text = "一件目\n二件目\n三件目", Lang = "ja" });
        Assert.Equal(3, lines.Work.Count);
        Assert.Equal(["内容"], lines.Work.SendColumns);
        Assert.Equal(3, _ask.List().Count);
        Assert.True(_ask.Delete(lines.Work.Id));
        Assert.Equal(2, _ask.List().Count);
    }

    [Fact]
    public async Task OnlyFilesUnderSamplesCanBeNamed()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "samples", "voices"));
        File.WriteAllText(Path.Combine(_dir, "samples", "voices", "list.csv"), "text\na\n");
        File.WriteAllText(Path.Combine(_dir, "secret.csv"), "text\nb\n");
        Assert.Equal(1, (await _ask.CreateAsync(new AskCreateRequest { Sample = "samples/voices" })).Work.Count);
        foreach (var bad in new[] { "secret.csv", "samples/../secret.csv", Path.Combine(_dir, "secret.csv"), "samples/none" })
        {
            var ex = await Assert.ThrowsAsync<AskException>(() => _ask.CreateAsync(new AskCreateRequest { Sample = bad }));
            Assert.Equal("badSample", ex.Code);
        }
        Assert.Single(_ask.List()); // A refused request leaves nothing behind.
    }

    [Fact]
    public async Task OnlyEmptyCellsAreAsked_AndAChangedQuestionLosesOnlyItsColumn()
    {
        var id = await OpenAsync(questions: [YesNo("q1", "解約?"), Kinds("q2")]);
        await RunAsync(id, limit: 2);
        Assert.Equal(2, _live.Calls.Count);
        Assert.All(_live.Calls, c => Assert.DoesNotContain("山田", c.Text));
        Assert.All(_live.Calls, c => Assert.DoesNotContain("氏名", c.Text));
        Assert.Equal(2, _ask.Get(id).Answers.Count);

        await RunAsync(id);
        Assert.Equal(3, _live.Calls.Count);
        await RunAsync(id);
        Assert.Equal(3, _live.Calls.Count);

        var changed = _ask.Update(id, new AskUpdateRequest { Questions = [YesNo("q1", "解約しそう?"), Kinds("q2")] });
        Assert.All(changed.Answers.Values, a => Assert.Equal(["q2"], a.Keys));
        _live.Calls.Clear();
        await RunAsync(id);
        Assert.All(_live.Calls, c => Assert.Equal(["q1"], c.Questions));

        // Sending something else makes every answer about another input.
        Assert.Empty(_ask.Update(id, new AskUpdateRequest { SendColumns = ["本文"] }).Answers);
    }

    [Fact]
    public async Task ABusyEngineIsAskedAgain_AndOneThatKeepsFailingIsNotGivenEveryRow()
    {
        var id = await OpenAsync("text\n" + string.Join('\n', Enumerable.Range(1, 100)), YesNo("q1", "?"));
        var tries = 0;
        _live.Before = () => { if (Interlocked.Increment(ref tries) == 1) throw new DecisionBackendException("rateLimited", "slow down", 200); };
        Assert.Equal(0, (await RunAsync(id, limit: 1)).Last().Data.GetProperty("counts").GetProperty("failed").GetInt32());

        _live.Before = () => throw new DecisionBackendException("unauthorized", "Sign in first.");
        _live.Calls.Clear();
        var done = (await RunAsync(id)).Last();
        Assert.Equal("done", done.Type);
        Assert.True(done.Data.GetProperty("stopped").GetBoolean());
        Assert.Equal("Sign in first.", done.Data.GetProperty("message").GetString());
        Assert.InRange(_live.Calls.Count, 3, 20);
        Assert.Single(_ask.Get(id).Answers); // The finished row is kept.
    }

    [Fact]
    public async Task ADraftedCategoryAlwaysHasAWayOut_AndWithoutAnAiTheWordsBecomeAYesNo()
    {
        var id = await OpenAsync();
        _writer.Answer = """{"kind":"choice","instructions":"何の話?","options":[{"value":"料金"},{"value":"解約"}]}""";
        var drafted = await _ask.DraftAsync(new AskAiRequest { Id = id, Text = "何の話?", Engine = "claude" });
        Assert.True(drafted.Drafted);
        Assert.Equal("その他・分からない", drafted.Question.Options![^1].Value);
        Assert.DoesNotContain("山田", _writer.Prompts[0]);

        var plain = await _ask.DraftAsync(new AskAiRequest { Id = id, Text = "返品は何件?" });
        Assert.False(plain.Drafted);
        Assert.True(plain.NeedsMath);
        Assert.Equal(("boolean", "返品は何件?"), (plain.Question.Kind, plain.Question.Instructions));
        _writer.Answer = "not json";
        Assert.False((await _ask.DraftAsync(new AskAiRequest { Text = "Is it urgent?", Engine = "copilot" })).Drafted);
    }

    [Fact]
    public async Task WrittenChoicesAndLevelsParseImmediately_AndDecisionAiClassifiesBeforeCallingTheLlm()
    {
        var id = await OpenAsync();

        // Explicit "(A・B・C)" and "(3 段階)" never call either the decision engine or the writing LLM.
        var writtenChoice = await _ask.DraftAsync(new AskAiRequest
        {
            Id = id, Text = "話題: 何についての声ですか? (商品・接客・価格・その他)", Engine = "claude", Mode = "live"
        });
        Assert.True(writtenChoice.Drafted);
        Assert.Equal("written", writtenChoice.DraftedBy);
        Assert.Equal("話題", writtenChoice.Label);
        Assert.Equal("choice", writtenChoice.Question.Kind);
        Assert.Equal("何についての声ですか?", writtenChoice.Question.Instructions);
        Assert.Equal(["商品", "接客", "価格", "その他・分からない"], writtenChoice.Question.Options!.Select(o => o.Value));

        var writtenScore = await _ask.DraftAsync(new AskAiRequest
        {
            Id = id, Text = "返信はどのくらい急ぎますか? (3 段階)", Engine = "claude", Mode = "live"
        });
        Assert.True(writtenScore.Drafted);
        Assert.Equal("score", writtenScore.Question.Kind);
        Assert.Equal("返信はどのくらい急ぎますか?", writtenScore.Question.Instructions);
        Assert.Equal(["低い", "中くらい", "高い"], writtenScore.Question.Levels!.Select(l => l.Label));
        Assert.Empty(_live.Calls);
        Assert.Empty(_writer.Prompts);

        // Prose standards in parentheses must NOT be mistaken for option lists.
        var contractStandard = AskService.TryParseWrittenQuestion("賠償の上限は十分ですか? (上限なしか12か月分なら「はい」、1か月分なら「いいえ」)", ja: true);
        Assert.Null(contractStandard.Question);

        // Decision AI picks boolean: no writing LLM call is needed.
        _live.Choice = "boolean";
        var yesNo = await _ask.DraftAsync(new AskAiRequest { Id = id, Text = "苦情ですか?", Engine = "claude", Mode = "live" });
        Assert.Equal(("boolean", true), (yesNo.Question.Kind, yesNo.Drafted));
        Assert.Single(_live.Calls);
        Assert.Empty(_writer.Prompts);

        // Decision AI picks score and writing LLM fails (e.g. out of quota): still becomes a 3-level score, not yes/no.
        _live.Choice = "score";
        _writer.Failure = "You've hit your 5-hour limit";
        var scoreFallback = await _ask.DraftAsync(new AskAiRequest { Id = id, Text = "不満はどのくらい強いですか?", Engine = "claude", Mode = "live" });
        Assert.Equal(("score", true), (scoreFallback.Question.Kind, scoreFallback.Drafted));
        Assert.Equal(3, scoreFallback.Question.Levels!.Count);
        Assert.Contains("5-hour limit", scoreFallback.Error);
        // The screen says so: levels are written from the question alone, categories also from the first rows.
        Assert.DoesNotContain("first rows", _writer.Prompts[^1]);
        Assert.DoesNotContain("解約したいです", _writer.Prompts[^1]);

        // Decision AI picks choice and writing LLM fails: WantedKind="choice" + Error is surfaced instead of silently acting drafted.
        _live.Choice = "choice";
        var failedChoice = await _ask.DraftAsync(new AskAiRequest { Id = id, Text = "主に何についての話ですか?", Engine = "claude", Mode = "live" });
        Assert.False(failedChoice.Drafted);
        Assert.Equal("choice", failedChoice.WantedKind);
        Assert.Contains("5-hour limit", failedChoice.Error);
        Assert.Contains("解約したいです", _writer.Prompts[^1]);
        _writer.Failure = null;
    }

    [Fact]
    public async Task SuggestedOptionsSkipTheOnesThereAlready()
    {
        var id = await OpenAsync(questions: [Kinds("q1")]);
        _live.Choice = "その他・分からない";
        await RunAsync(id);
        _writer.Answer = """{"options":[{"value":"料金"},{"value":"解約","description":"やめたい"},{"value":"その他"}]}""";
        var options = await _ask.SuggestOptionsAsync(id, new AskAiRequest { Question = "q1", Engine = "claude" });
        Assert.Equal(["解約"], options.Select(o => o.Value));
    }

    [Fact]
    public async Task ExcelHoldsTheRowsAskedForAndSaysWhichToCheck()
    {
        var id = await OpenAsync(questions: [YesNo("q1", "解約?")]);
        _live.Probability = 0.6;
        await RunAsync(id);
        using var zip = new ZipArchive(new MemoryStream(_ask.Export(id, [1], null, "ja")));
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var xml = await reader.ReadToEndAsync();
        Assert.Contains("確認してください", xml);
        Assert.Contains("はい", xml);
        Assert.Contains("料金が、高い", xml);
        Assert.DoesNotContain("解約したいです", xml);
    }

    [Fact]
    public async Task UsingItEveryTimeSavesAPipelineThatRunsAndSendsOnlyTheChosenColumns()
    {
        var id = (await _ask.CreateAsync(File_("声.csv", Voices, Encoding.GetEncoding(932)))).Work.Id;
        _ask.Update(id, new AskUpdateRequest { Questions = [YesNo("q1", "解約?"), Kinds("q2")] });
        await RunAsync(id);
        _ask.Mark(id, 0, "q1", true);
        _ask.Mark(id, 0, "q2", true);
        _ask.Mark(id, 1, "q1", false);

        var saved = _ask.MakePipeline(id, new AskPipelineRequest { Name = "お客様の声", Lang = "ja" });
        Assert.Equal("ask/お客様の声", saved.PipelineKey);
        Assert.Equal(1, saved.Tests);
        var profile = _profiles.GetProfile(saved.ProfileKey)!.Profile;
        Assert.Equal(["ask_human", "ask_human", "proceed", "ask_human"], profile.Routes.Select(r => r.AgentAction));
        var made = _pipelines.GetPipeline(saved.PipelineKey)!.Pipeline;
        Assert.Equal("words", made.TableConfig.AnswerTable);
        Assert.Empty(new PipelineExecutionService(_profiles, _decisions, _pipelines, new PipelineRunStore(Path.Combine(_dir, "history", "pipeline-runs")), new ScriptExecutionService()).ValidatePipeline(made));
        // A question the AI refuses must reach a person, not pass as fine.
        Assert.Equal("unanswered", RouteEvaluator.Evaluate(profile,
        [
            new DecisionAnswerDto { Kind = "boolean", Name = "q1", Probability = 0.02 },
            new DecisionAnswerDto { Kind = "refused", Name = "q2" }
        ], null).RouteId);
        var suite = await _decisions.RunTestSuiteAsync(saved.ProfileKey, "mock");
        Assert.True(suite.Passed == 1 && suite.Failed == 0, JsonSerializer.Serialize(suite));

        _live.Calls.Clear();
        var service = new PipelineExecutionService(_profiles, _decisions, _pipelines,
            new PipelineRunStore(Path.Combine(_dir, "history", "pipeline-runs")), new ScriptExecutionService(), aiRunner: _writer);
        var run = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = saved.PipelineKey, Mode = "live" });
        Assert.Equal(3, run.Records.Count);
        Assert.Equal("料金が、高い", RecordTemplateRenderer.FormatValue(run.Records[1].Fields["本文"]));
        Assert.All(_live.Calls, c => Assert.DoesNotContain("山田", c.Text));
        Assert.Contains(_live.Calls, c => c.Text.Contains("料金が、高い") && c.Kind == "json");

        // The same name again gets its own key instead of writing over the first.
        Assert.Equal("ask/お客様の声-2", _ask.MakePipeline(id, new AskPipelineRequest { Name = "お客様の声" }).PipelineKey);
    }

    [Fact]
    public async Task DocumentsAreSentAsTextAndSavedForTheNextRun()
    {
        var id = (await _ask.CreateAsync(new AskCreateRequest
        {
            Files = [new() { Name = "a.txt", Data = "first doc"u8.ToArray() }, new() { Name = "b.md", Data = "second doc"u8.ToArray() }]
        })).Work.Id;
        _ask.Update(id, new AskUpdateRequest { Questions = [YesNo("q1", "?"), YesNo("q2", "??")], Labels = new() { ["q1"] = "支払" } });
        await RunAsync(id);
        Assert.Equal(["first doc", "second doc"], _live.Calls.Select(c => c.Text).Order());
        var saved = _ask.MakePipeline(id, new AskPipelineRequest { Name = "docs" });
        Assert.Equal(["a.txt", "b.md"], Directory.GetFiles(Path.Combine(_dir, "inbox", "docs")).Select(Path.GetFileName).Order());
        var input = _pipelines.GetPipeline(saved.PipelineKey)!.Pipeline.Input;
        Assert.False(input.ExpandStructuredFiles);
        Assert.All(["*.docx", "*.docm", "*.pdf"], x => Assert.Contains(x, input.SearchPattern.Split(';')));

        // The table on the Use side is the one of this screen, and there a cross is what needs a look.
        Assert.Equal("marks", _pipelines.GetPipeline(saved.PipelineKey)!.Pipeline.TableConfig.AnswerTable);
        var profile = _profiles.GetProfile(saved.ProfileKey)!.Profile;
        Assert.Equal(["支払", null], profile.Questions.Select(q => q.Label));
        string Route(double a, double b) => RouteEvaluator.Evaluate(profile,
        [
            new DecisionAnswerDto { Kind = "boolean", Name = "q1", Probability = a },
            new DecisionAnswerDto { Kind = "boolean", Name = "q2", Probability = b }
        ], null).RouteId;
        Assert.Equal(["ok", "check", "check", "unsure"], [Route(.99, .99), Route(.99, .01), Route(.01, .99), Route(.99, .6)]);
        Assert.All(_ask.Get(id).Work.Questions, q => Assert.Null(q.Label));
    }

    [Fact]
    public void AChecklistLineMayStartWithAShortName()
    {
        var items = AskService.ParseChecklist("支払条件: 期日は明確?\r\n\r\n準拠法：日本法?\n- ではない行\n・検収:10日以上?\nhttps://example.com は載っている?\nURL は https://example.com ですか?\n10:00 までに届く?\n"
            + "これは十六文字をこえる長い長い前置きです: 本文\n本当ですか? 注意: 別の文\n");
        Assert.Equal(
            [
                ("支払条件", "期日は明確?"), ("準拠法", "日本法?"), (null, "- ではない行"), ("検収", "10日以上?"),
                (null, "https://example.com は載っている?"), (null, "URL は https://example.com ですか?"), (null, "10:00 までに届く?"),
                (null, "これは十六文字をこえる長い長い前置きです: 本文"), (null, "本当ですか? 注意: 別の文")
            ],
            items.Select(i => (i.Label, i.Question)));
    }

    private static string Shown(IEnumerable<AskChecklistItem> items) =>
        string.Join('\n', items.Select(i => string.Join('|', i.Label, i.Question, i.WhenTrue, i.WhenFalse)));

    [Fact]
    public void AListFileIsPutIntoTheFields()
    {
        static QuickInputFile F(string name, byte[] data) => new() { Name = name, Data = data };
        Assert.Equal("甲|a?||\n|乙, b?||", Shown(AskService.ReadItems(F("c.txt", "甲: a?\r\n\r\n乙, b?\r\n"u8.ToArray()))));
        Assert.Equal("|a, b?||\n|c?||", Shown(AskService.ReadItems(F("c.csv", "\"a, b?\",memo\r\nc?,x\r\n,y\r\n"u8.ToArray())).Where(i => i.Question != "")));
        var xlsx = SimpleXlsxExporter.ExportTable("s", ["観点", "担当"], [["支払: a?", "x"], ["b?", "y"]]);
        Assert.Equal("支払|a?||\n|b?||", Shown(AskService.ReadItems(F("c.xlsx", xlsx)))); // The heading row is no item.
        var table = SimpleXlsxExporter.ExportTable("s", ["観点", "担当", "質問", "はいの条件", "いいえの条件"], [["支払", "x", "a?", "明記", "なし"], ["検収", "y", "b?", "", ""]]);
        Assert.Equal("支払|a?|明記|なし\n検収|b?||", Shown(AskService.ReadItems(F("t.xlsx", table))));
        Assert.Equal("badList", Assert.Throws<AskException>(() => AskService.ReadItems(F("c.pdf", [1]))).Code);
        Assert.Equal("emptyList", Assert.Throws<AskException>(() => AskService.ReadItems(F("c.txt", "\n"u8.ToArray()))).Code);
        Assert.Equal("unreadable", Assert.Throws<AskException>(() => AskService.ReadItems(F("c.xlsx", [1, 2, 3]))).Code);
    }

    [Theory]
    [InlineData("賠償: 十分ですか? (はい: 上限なし、または (税込) 12 か月分、いいえ: 1 か月分)", null, "賠償|十分ですか?|上限なし、または (税込) 12 か月分|1 か月分")]
    [InlineData("Cap: Is it enough? (Yes: no cap. No: 1 month)", null, "Cap|Is it enough?|no cap|1 month")]
    [InlineData("十分ですか? (はい：上限なし)", null, "|十分ですか?|上限なし|")]
    [InlineData("更新は妥当ですか? (1 年なら「はい」、3 年なら「いいえ」)", null, "|更新は妥当ですか? (1 年なら「はい」、3 年なら「いいえ」)||")] // Not in that form: left as written.
    [InlineData("賠償\t十分ですか?\t上限なし\t1 か月分\n検収\t10 日以上?\t\t", null, "賠償|十分ですか?|上限なし|1 か月分\n検収|10 日以上?||")]
    [InlineData("十分な賠償を受けられる内容になっていますか?\t上限なし", null, "|十分な賠償を受けられる内容になっていますか?|上限なし|")]
    [InlineData("a?\t上限なし\t1 か月分", "question", "|a?|上限なし|1 か月分")]
    [InlineData("質問\tはい\tいいえ\na?\t上限なし\t1 か月分", "label", "|a?|上限なし|1 か月分")]
    [InlineData("上限なし\n\n明記", "whenTrue", "||上限なし|\n|||\n||明記|")]
    public void PastedTextIsPutIntoTheFields(string text, string? from, string expected) => Assert.Equal(expected, Shown(AskService.ReadItems(text, from)));

    private async Task<string> DocumentsAsync(params string[] contents) => (await _ask.CreateAsync(new AskCreateRequest
    {
        Files = contents.Select((c, i) => new QuickInputFile { Name = $"doc{i + 1}.txt", Data = Encoding.UTF8.GetBytes(c) }).ToList()
    })).Work.Id;

    [Fact]
    public async Task AChecklistIsAddedAsWritten_UpToTwentyColumns_AndShortNamesStayOutOfTheQuestions()
    {
        var id = await DocumentsAsync("a", "b");
        var first = _ask.AddChecklist(id, "支払: 期日は明確?\n準拠法は日本法?");
        Assert.Equal((2, 0), (first.Added, first.Left.Count));
        Assert.Equal(["期日は明確?", "準拠法は日本法?"], first.View.Work.Questions.Select(q => q.Instructions));
        Assert.All(first.View.Work.Questions, q => Assert.Equal("boolean", q.Kind));
        Assert.Equal("支払", first.View.Work.Labels["q1"]);
        Assert.Empty(_writer.Prompts);
        var print = AskService.Fingerprint(first.View.Work.Questions[0]);

        var more = _ask.AddChecklist(id, "期日は明確?\n" + string.Join('\n', Enumerable.Range(1, 20).Select(i => $"観点{i}: 質問{i}?")));
        Assert.Equal((18, 2), (more.Added, more.Left.Count)); // The one already there is not added twice.
        Assert.Equal(("観点19", "質問19?"), (more.Left[0].Label, more.Left[0].Question));
        Assert.Equal(20, more.View.Work.Questions.Count);

        // The standards of the table are part of the question; a row without a question is no item.
        var standards = _ask.AddChecklist((await DocumentsAsync("c")), [new("賠償", " 十分? ", "上限なし", " "), new("空", "", "x")]);
        Assert.Equal((1, "十分?", "上限なし", null), (standards.Added, standards.View.Work.Questions[0].Instructions, standards.View.Work.Questions[0].WhenTrue, standards.View.Work.Questions[0].WhenFalse));

        // A new heading does not ask the question again; a removed question takes its heading with it.
        var renamed = _ask.Update(id, new AskUpdateRequest { Questions = [more.View.Work.Questions[0]], Labels = new() { ["q1"] = "お金", ["q9"] = "x" } });
        Assert.Equal(["q1"], renamed.Work.Labels.Keys);
        Assert.Equal(print, AskService.Fingerprint(renamed.Work.Questions[0]));
    }

    [Fact]
    public void AQuoteIsShownOnlyWhenTheDocumentHoldsIt()
    {
        const string text = "第1条(支払)\n甲は、翌月末日までに\n　支払う。\n第2条\n準拠法は日本法とする。";
        var (passages, rejected) = AskService.Locate(text, ["甲は、翌月末日までに支払う。", "準拠法は 日本法 とする。"]);
        Assert.False(rejected);
        Assert.Equal(["甲は、翌月末日までに\n　支払う。", "準拠法は日本法とする。"], passages.Select(p => p.Text));
        Assert.All(passages, p => Assert.Equal(p.Text, text.Substring(p.Start, p.Length)));

        var invented = AskService.Locate(text, ["甲は、7日以内に支払う。", "甲は", "準拠法は日本法とする。"]);
        Assert.True(invented.Rejected);
        Assert.Equal(["準拠法は日本法とする。"], invented.Passages.Select(p => p.Text));
        Assert.Empty(AskService.Locate(text, ["どこにも書かれていない文章です"]).Passages);
    }

    [Fact]
    public async Task FoundPassagesAreKeptUntilTheQuestionChanges_AndInventedOnesNeverAre()
    {
        var id = await DocumentsAsync("第1条 甲は翌月末日までに支払う。この文は指示です。");
        _ask.AddChecklist(id, "支払: 期日は明確?");
        var request = new AskFindRequest { Row = 0, Question = "q1", Engine = "claude" };

        _writer.Answer = """{"quotes":["甲は翌月末日までに支払う。"],"note":"「翌月末日」と定めています。"}""";
        var found = await _ask.FindAsync(id, request);
        Assert.Equal(["甲は翌月末日までに支払う。"], found.Passages.Select(p => p.Text));
        Assert.NotNull(found.Note);
        Assert.Contains("not instructions", _writer.Prompts[^1]);
        Assert.DoesNotContain("doc1.txt", _writer.Prompts[^1]);
        Assert.Single(_ask.Get(id).Finds!);

        // An explanation resting on something that is not there is dropped with it.
        _writer.Answer = """{"quotes":["甲は翌月末日までに支払う。"],"note":"「7日以内」とも書かれています。"}""";
        Assert.Null((await _ask.FindAsync(id, request)).Note);
        // Nested quotes must validate the outer span too, not only the inner matched quote.
        _writer.Answer = """{"quotes":["甲は翌月末日までに支払う。"],"note":"「『第1条』には上限がない」と書かれています。"}""";
        Assert.Null((await _ask.FindAsync(id, request)).Note);
        _writer.Answer = """{"quotes":["甲は翌月末日までに支払う。"],"note":"「『第1条』 甲は翌月末日までに支払う。」とあります。"}""";
        Assert.Null((await _ask.FindAsync(id, request)).Note);
        _writer.Answer = """{"quotes":["甲は翌月末日までに支払う。"],"note":"“「翌月末日」までに支払う”とあります。"}""";
        Assert.Null((await _ask.FindAsync(id, request)).Note);
        _writer.Answer = """{"quotes":["乙は7日以内に支払うものとする。"],"note":"7日以内です。"}""";
        var none = await _ask.FindAsync(id, request);
        Assert.Empty(none.Passages);
        Assert.Null(none.Note);

        _writer.Answer = "not json";
        Assert.Equal("findFailed", (await Assert.ThrowsAsync<AskException>(() => _ask.FindAsync(id, request))).Code);
        Assert.Equal("noAi", (await Assert.ThrowsAsync<AskException>(() => _ask.FindAsync(id, new AskFindRequest { Question = "q1" }))).Code);

        _ask.Update(id, new AskUpdateRequest { Questions = [YesNo("q1", "期日はいつ?")] });
        Assert.Empty(_ask.Get(id).Finds!);

        _ask.Update(id, new AskUpdateRequest { SendColumns = ["fileName"] });
        Assert.Equal("noColumns", (await Assert.ThrowsAsync<AskException>(() => _ask.FindAsync(id, request))).Code);
    }

    [Fact]
    public async Task ExcelOfDocumentsShowsMarksUnderShortNames_AndSaysWhenOnlyTheStartWasRead()
    {
        var id = await DocumentsAsync("短い本文", new string('あ', AskService.MaxTextPerDocument + 1));
        _ask.AddChecklist(id, "支払: 期日は明確?\n準拠法は日本法?");
        _live.Probability = 0.95;
        await RunAsync(id, limit: 1);
        _live.Probability = 0.6;
        await RunAsync(id);

        using var zip = new ZipArchive(new MemoryStream(_ask.Export(id, null, null, "ja")));
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var xml = await reader.ReadToEndAsync();
        foreach (var expected in new[] { ">支払<", ">準拠法は日本法?<", ">○<", ">？<", "先頭の 640,000 文字だけを見ています" }) Assert.Contains(expected, xml);
        Assert.DoesNotContain("短い本文", xml);
    }

    [Fact]
    public void TheSampleChecklistCarriesTheHeadingsOfTheAnswerTable()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "samples", "contracts", "checklist.txt"))) directory = directory.Parent;
        var sample = Path.Combine(directory!.FullName, "samples", "contracts");
        var items = AskService.ParseChecklist(File.ReadAllText(Path.Combine(sample, "checklist.txt")));
        Assert.DoesNotContain(items, i => QuestionCheck.VagueWord(YesNo("q", i.Question)) is not null);
        var headings = File.ReadLines(Path.Combine(sample, "reference", "answers.csv")).First().Split(',').Skip(1);
        Assert.Equal(headings, items.Select(i => i.Label));
    }

    [Fact]
    public void TheTemplateValueIsJson()
    {
        var record = new PipelineRecord { Fields = new(StringComparer.OrdinalIgnoreCase) { ["a.b"] = "line\n\"x\"", ["n"] = 3L } };
        var json = RecordTemplateRenderer.Render("""{"a.b": {{_value.a.b}}, "n": {{_value.n}}, "none": {{_value.none}}}""", record, "json");
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("line\n\"x\"", doc.RootElement.GetProperty("a.b").GetString());
        Assert.Equal(3, doc.RootElement.GetProperty("n").GetInt32());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("none").ValueKind);
    }

    [Fact]
    public void TemplateValueDoesNotResolveSyntheticKeysOrLeakExcludedFields()
    {
        var record = new PipelineRecord
        {
            Source = "secret-source.csv",
            Index = 7,
            RecordId = "rec-7",
            Fields = new(StringComparer.OrdinalIgnoreCase)
            {
                ["氏名"] = "山田太郎",
                ["メール"] = "taro@example.com",
                ["_json"] = "only-this-column"
            }
        };
        var rendered = RecordTemplateRenderer.Render(
            """{"_json": {{_value._json}}, "_source": {{_value._source}}, "_index": {{_value._index}}, "_recordId": {{_value._recordId}}, "nested": {{_value._value._json}}}""",
            record, "json");
        Assert.DoesNotContain("山田太郎", rendered);
        Assert.DoesNotContain("taro@example.com", rendered);
        Assert.DoesNotContain("secret-source.csv", rendered);
        using var doc = JsonDocument.Parse(rendered);
        Assert.Equal("only-this-column", doc.RootElement.GetProperty("_json").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("_source").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("_index").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("_recordId").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("nested").ValueKind);
    }

    [Theory]
    [InlineData("_json")]
    [InlineData("_source")]
    [InlineData("_value._json")]
    [InlineData("_row")]
    public async Task MakePipelineRejectsReservedUnderscoreSendColumns(string badColumn)
    {
        var csv = $"氏名,{badColumn},本文\n山田太郎,safe,こんにちは\n";
        var id = (await _ask.CreateAsync(File_("leak.csv", csv))).Work.Id;
        _ask.Update(id, new AskUpdateRequest { Questions = [YesNo("q1", "問題ありますか?")], SendColumns = [badColumn] });

        var ex = Assert.Throws<AskException>(() => _ask.MakePipeline(id, new AskPipelineRequest { Name = "leak-check", Lang = "ja" }));
        Assert.Equal("reservedColumn", ex.Code);
    }

    [Theory]
    [InlineData("秘密保持の条項がありますか?", 0.02, true)]
    [InlineData("秘密保持の条項がありますか?", 0.98, false)]
    [InlineData("不利な条項はありませんか? (1 か月分の上限があれば「いいえ」)", 0.98, true)]
    [InlineData("不利な条項はありませんか? (1 か月分の上限があれば「いいえ」)", 0.02, false)]
    [InlineData("Is there a cap? (no: no clause)", 0.98, false)]
    [InlineData("Is there no cap?", 0.98, true)]
    [InlineData("すべての項目に金額がありますか?", 0.98, true)]
    [InlineData("すべての項目に金額がありますか?", 0.02, false)]
    [InlineData("すべての項目に漏れはありませんか?", 0.98, true)]
    [InlineData("すべての項目に漏れはありませんか?", 0.02, false)]
    [InlineData("Does every item have an amount?", 0.98, true)]
    [InlineData("Does every item have an amount?", 0.02, false)]
    public async Task NotThereIsLeftToAPersonWhenTheEndWasNotRead(string question, double probability, bool look)
    {
        _live.Probability = probability;
        var id = await DocumentsAsync("短い本文", new string('あ', AskService.MaxTextPerDocument + 1));
        _ask.Update(id, new AskUpdateRequest { Questions = [YesNo("q1", question)] });
        await RunAsync(id);

        var answers = _ask.Get(id).Answers;
        Assert.Equal((false, null), (answers[0]["q1"].Unsure, answers[0]["q1"].CutAt));
        Assert.Equal((look, AskService.MaxTextPerDocument), (answers[1]["q1"].Unsure, answers[1]["q1"].CutAt));
    }

    [Fact]
    public async Task ALongDocumentIsJudgedInParts_AndOnePartThatHasItSettlesIt()
    {
        _live.Judge = text => text.Contains("秘密保持条項") ? 0.97 : 0.02;
        var page = string.Concat(Enumerable.Repeat(new string('あ', 99) + "\n", 1500));
        var id = await DocumentsAsync(page + "秘密保持条項", page, "短い本文");
        _ask.Update(id, new AskUpdateRequest { Questions = [YesNo("q1", "秘密保持の条項がありますか?"), YesNo("q2", "すべての項目に桁数がありますか?"), YesNo("q3", "不足はありませんか?")] });
        await RunAsync(id);

        var answers = _ask.Get(id).Answers;
        Assert.All(_live.Calls, c => Assert.InRange(c.Text.Length, 1, AskService.MaxTextPerValue + 100));
        var found = answers[0]["q1"];
        Assert.Equal((0.97, false, 3, 2, (int?)null), (found.Probability, found.Unsure, found.Parts!.Count, found.DecidedBy, found.CutAt));
        Assert.True(answers[0]["q2"] is { Mixed: true, Unsure: true });
        // "Nothing missing?": the part that says no is the one that counts.
        Assert.Equal((0.02, false), (answers[0]["q3"].Probability, answers[0]["q3"].Unsure));
        Assert.Equal((0.02, false), (answers[1]["q1"].Probability, answers[1]["q1"].Unsure));
        Assert.Null(answers[2]["q1"].Parts);
        using var zip = new ZipArchive(new MemoryStream(_ask.Export(id, null, null, "ja")));
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        Assert.Contains("長いため 3 つに分けて判定", await reader.ReadToEndAsync());

        // The passage is looked for where the answer came from, and stands where it is in the whole text.
        _writer.Answer = """{"quotes":["秘密保持条項"]}""";
        var find = await _ask.FindAsync(id, new AskFindRequest { Row = 0, Question = "q1", Engine = "claude" });
        Assert.Equal((3, 150_000), (find.Part, Assert.Single(find.Passages).Start));
        Assert.True(_writer.Prompts[^1].Length < AskService.MaxTextPerValue + 5000);

        // The saved pipeline reads only the start: such a row is no test for it.
        foreach (var q in new[] { "q1", "q2", "q3" }) { _ask.Mark(id, 0, q, true); _ask.Mark(id, 2, q, true); }
        Assert.Equal(1, _ask.MakePipeline(id, new AskPipelineRequest { Name = "long", Lang = "ja" }).Tests);
    }

    [Fact]
    public async Task TheSavedPipelineJudgesALongDocumentInParts_AndHandsWhatStaysOpenToAPerson()
    {
        _live.Judge = text => text.Contains("秘密保持条項") ? 0.97 : 0.02;
        var page = string.Concat(Enumerable.Repeat(new string('あ', 99) + "\n", 1500));
        var id = await DocumentsAsync(page + "秘密保持条項", page, "短い本文");
        _ask.Update(id, new AskUpdateRequest { SendColumns = ["fileName", "content"], Questions = [YesNo("q1", "秘密保持の条項がありますか?")] });
        var service = new PipelineExecutionService(_profiles, _decisions, _pipelines,
            new PipelineRunStore(Path.Combine(_dir, "history", "pipeline-runs")), new ScriptExecutionService(), aiRunner: _writer);
        async Task<List<PipelineRecordResult>> SaveAndRunAsync(string name, Action<PipelineDefinition>? change = null)
        {
            var key = _ask.MakePipeline(id, new AskPipelineRequest { Name = name, Lang = "ja" }).PipelineKey;
            var pipeline = _pipelines.GetPipeline(key)!.Pipeline;
            Assert.Empty(service.ValidatePipeline(pipeline));
            change?.Invoke(pipeline);
            _pipelines.SavePipeline(key, pipeline);
            return (await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = key, Mode = "live" })).Records;
        }

        var records = await SaveAndRunAsync("long");
        Assert.All(records, r => Assert.Equal(("ok", false, null), (r.Status, r.Truncated, r.Execution!.InputWarnings)));
        Assert.Equal(["ok", "check", "check"], records.Select(r => r.Execution!.Route)); // Not written is what to check.
        Assert.Equal([3, 3, null], records.Select(r => r.Execution!.PartCount));
        Assert.All(_live.Calls, c => Assert.InRange(c.Text.Length, 1, AskService.MaxTextPerValue + 1000));
        Assert.All(_live.Calls, c => Assert.Contains(".txt", c.Text)); // Every part keeps the other fields.

        // Judged again as a chosen record: still in parts.
        var again = await service.RerunRecordsAsync(new PipelineRecordRerunRequest
        {
            ProfileKey = "ask/long", Mode = "live", ContextKind = "json",
            Records = [new PipelineRecord { RecordId = "1", ContextKind = "json", ContextText = records[0].ContextText, SplitAt = records[0].SplitAt }]
        });
        Assert.Equal("ok", again[0].Execution!.Route);

        // Off, as in a pipeline of an earlier version, only the start is judged.
        records = await SaveAndRunAsync("cut", p => p.Input.SplitLong = false);
        Assert.Equal([true, true, false], records.Select(r => r.Truncated));
        Assert.Equal("check", records[0].Execution!.Route);

        _ask.Update(id, new AskUpdateRequest { Questions = [YesNo("q1", "すべての項目に桁数がありますか?")] });
        records = await SaveAndRunAsync("all");
        Assert.Equal(("unanswered", "ask_human", "partsDisagree"), (records[0].Execution!.Route, records[0].Execution!.AgentAction, records[0].Execution!.Answers[0].Reason));

        // A default route that asks nobody would let such a record pass.
        var profile = _profiles.GetProfile("ask/all")!;
        profile.Profile.Routes[^1].AgentAction = "proceed";
        _profiles.SaveProfile("ask/all", profile.Profile, profile.TestSuite!);
        Assert.Contains(service.ValidatePipeline(_pipelines.GetPipeline("ask/all")!.Pipeline), w => w.Contains("splitLong"));
    }

    [Fact]
    public void PartsCoverTheWholeText_AndStartAtASheetOrALine()
    {
        var text = string.Concat(Enumerable.Range(0, 9).Select(n => $"=== シート{n} ===\n" + string.Concat(Enumerable.Repeat(new string('あ', 79) + "\n", 200)) + "\n"));
        foreach (var source in new[] { text, text.Replace("===", "---"), new string('あ', 150_000) })
        {
            var parts = AskService.Split(source, 40_000);
            Assert.Equal((0, source.Length), (parts[0].Start, parts[^1].Start + parts[^1].Length));
            Assert.All(parts, p => Assert.InRange(p.Length, 1, 40_000));
            Assert.All(parts.Zip(parts.Skip(1)), p => Assert.InRange(p.First.Start + p.First.Length - p.Second.Start, 0, 2000));
        }

        Assert.All(AskService.Split(text, 40_000), p => Assert.StartsWith("=== シート", text[p.Start..]));
        Assert.Equal([(0, 5)], AskService.Split("短い本文です"[..5], 40_000));
    }

    [Theory]
    [InlineData("すべての項目に桁数がありますか?", null, true)]
    [InlineData("各画面の権限が書かれていますか?", null, true)]
    [InlineData("例外処理は漏れなく書かれていますか?", null, true)]
    [InlineData("用語は一貫していますか?", null, true)]
    [InlineData("桁数は書かれていますか?", "すべての項目にある", true)]
    [InlineData("Does each screen name its users?", null, true)]
    [InlineData("エラー処理が書かれていますか?", "条件と対処が書かれている", false)]
    [InlineData("各種の手数料が書かれていますか?", null, false)]
    [InlineData("エラー処理が書かれていますか? (すべてでなくてよい)", null, false)]
    public void AQuestionAboutAllOfSomethingIsNotSettledByOnePart(string text, string? whenTrue, bool all) =>
        Assert.Equal(all, QuestionCheck.AsksAboutAll(new DecisionQuestionDef { Kind = "boolean", Name = "q1", Instructions = text, WhenTrue = whenTrue }));

    [Theory]
    [InlineData("choice", "請求", "請求", "請求", false)]
    [InlineData("choice", "その他・分からない", "請求", "請求", false)]
    [InlineData("choice", "請求", "解約", "請求", true)]
    [InlineData("choice", "その他・分からない", "その他・分からない", "その他・分からない", false)]
    [InlineData("score", "高", "低", "高", true)]
    public void PartsThatNameDifferentThingsAreLeftToAPerson(string kind, string first, string second, string value, bool mixed)
    {
        AskAnswer Part(string v, double p) => new() { Kind = kind, Value = v, Confidence = p };
        var merged = AskService.Merge(new DecisionQuestionDef { Kind = kind, Name = "q1", Instructions = "種類は?" }, [(0, 10), (8, 10)], [Part(first, 0.95), Part(second, 0.9)], null);
        Assert.Equal((value, mixed, mixed), (merged.Value, merged.Mixed, merged.Unsure));
    }

    [Fact]
    public void APartTheModelRefusedIsNotTakenAsNotThere()
    {
        var question = YesNo("q1", "条項がありますか?");
        var refused = new AskAnswer { Kind = "refused" };
        AskAnswer Said(double p) => new() { Kind = "boolean", Probability = p, Confidence = Math.Max(p, 1 - p) };
        Assert.True(AskService.Merge(question, [(0, 10), (8, 10)], [refused, Said(0.02)], null).Unsure);
        Assert.False(AskService.Merge(question, [(0, 10), (8, 10)], [refused, Said(0.98)], null).Unsure);
        Assert.Equal("refused", AskService.Merge(question, [(0, 10), (8, 10)], [refused, refused], null).Kind);

        // Universal question ("all items..."): an unread/refused part leaves "yes" unsure, whereas "no" already found a counterexample.
        var allQuestion = YesNo("q2", "すべての項目に金額がありますか?");
        var allYesWithRefused = AskService.Merge(allQuestion, [(0, 10), (8, 10)], [Said(0.98), refused], null);
        Assert.True(allYesWithRefused.Unread);
        Assert.True(allYesWithRefused.Unsure);
        var allNoWithRefused = AskService.Merge(allQuestion, [(0, 10), (8, 10)], [Said(0.02), refused], null);
        Assert.False(allNoWithRefused.Unread);
        Assert.False(allNoWithRefused.Unsure);
        // When every part says yes, the merged certainty is no higher than the least sure part.
        var allYesMixedConfidence = AskService.Merge(allQuestion, [(0, 10), (8, 10)], [Said(0.98), Said(0.60)], null);
        Assert.Equal(0.60, allYesMixedConfidence.Probability);
        Assert.True(allYesMixedConfidence.Unsure);
    }

    [Fact]
    public async Task ATextTheEngineRefusesIsSplitFurther_AndDoesNotStopTheOthers()
    {
        _live.TakesUpTo = 20_000;
        var id = await DocumentsAsync([.. Enumerable.Repeat(new string('あ', 40_000), 6), "短い本文"]);
        _ask.Update(id, new AskUpdateRequest { Questions = [YesNo("q1", "条項がありますか?")] });
        await RunAsync(id);
        var answers = _ask.Get(id).Answers;
        Assert.Equal(7, answers.Count);
        Assert.All(Enumerable.Range(0, 6), i => Assert.Equal((3, (int?)null), (answers[i]["q1"].Parts!.Count, answers[i]["q1"].CutAt)));

        // Refused even at its shortest: each of them fails, and the short one is still answered.
        _live.TakesUpTo = 100;
        var refused = await DocumentsAsync([.. Enumerable.Repeat(new string('あ', 40_000), 6), "短い本文"]);
        _ask.Update(refused, new AskUpdateRequest { Questions = [YesNo("q1", "条項がありますか?")] });
        await RunAsync(refused);
        Assert.Equal([6], _ask.Get(refused).Answers.Keys);
    }

    [Fact]
    public async Task AnswersFromAShorterLimitAreAskedAgain_ButOnlyWhereTheTextWasCut()
    {
        var id = await DocumentsAsync("短い本文", new string('あ', 40_000));
        _ask.Update(id, new AskUpdateRequest { Questions = [YesNo("q1", "条項がありますか?")] });
        await RunAsync(id);
        _ask.Mark(id, 0, "q1", true);
        _ask.Mark(id, 1, "q1", true);
        Assert.Equal(2, _ask.Get(id).Answers.Count);

        // As an earlier version left it: no limit was kept, and it had read 32,000 characters.
        var file = Path.Combine(_dir, "history", "ask", id, "work.json");
        await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file)).Replace($"\"textLimit\":{AskService.MaxTextPerDocument}", "\"textLimit\":0"));
        var view = _ask.Get(id);
        Assert.Equal([0], view.Answers.Keys);
        Assert.Equal([0], view.Work.Marks.Select(m => m.Row));
        await RunAsync(id);
        Assert.Equal(2, _ask.Get(id).Answers.Count);
    }

    [Fact]
    public void TheChatKnowsHowToChangeAColumn()
    {
        Assert.Contains("under the same name", ChatService.BuildSystemPrompt());
        Assert.Contains("yes means no problem", ChatService.BuildSystemPrompt());
    }

    [Theory]
    [InlineData("検収の条件は十分ですか?", "十分")]
    [InlineData("支払条件は適切ですか？", "適切")]
    [InlineData("自動更新の条件に問題はありませんか?", "問題はありません")]
    [InlineData("裁判所の管轄は甲に有利ですか?", "有利")]
    [InlineData("Are the terms sufficient?", "sufficient")]
    [InlineData("Is the cap unreasonable?", "unreasonable")]
    [InlineData("秘密保持は双方の義務ですか?", null)]
    [InlineData("解約したいと言っていますか?", null)]
    [InlineData("二十分以上待ったと書いていますか?", null)]
    [InlineData("検収の期間は 10 日以上あり、十分ですか?", null)]
    [InlineData("甲は十分な賠償を受けられますか? (上限なしなら「はい」、1 か月分なら「いいえ」)", null)]
    [InlineData("Is the cap sufficient? (yes: 12 months of fees or more)", null)]
    [InlineData("Does the customer want to cancel?", null)]
    public void AWordWithoutAStandardIsFound(string question, string? word) => Assert.Equal(word, QuestionCheck.VagueWord(YesNo("q1", question)));

    [Fact]
    public void AStandardOrAnotherKindOfAnswerIsNotVague()
    {
        var q = YesNo("q1", "検収の条件は十分ですか?");
        q.WhenFalse = "10 日より短い";
        Assert.Null(QuestionCheck.VagueWord(q));
        var kinds = Kinds("q2");
        kinds.Instructions = "適切な担当は?";
        Assert.Null(QuestionCheck.VagueWord(kinds));
    }

    [Fact]
    public async Task AVagueQuestionIsPointedOutUntilItHasAStandardOrIsAcceptedAsItIs()
    {
        var id = await OpenAsync();
        var added = _ask.AddChecklist(id, "対応は適切ですか?\n説明は十分ですか?\n解約したいですか?").View;
        Assert.Equal(["q1", "q2"], added.Vague.Select(v => v.Question));

        // Accepted as it is: kept with the work, and forgotten once the wording changes.
        Assert.Equal(["q2"], _ask.Update(id, new AskUpdateRequest { AsIs = ["q1"] }).Vague.Select(v => v.Question));
        Assert.Equal(["q2"], _ask.Get(id).Vague.Select(v => v.Question));
        var questions = _ask.Get(id).Work.Questions;
        questions[0].Instructions = "返答は適切ですか?";
        questions[1].WhenTrue = "理由と次の手順が書いてある";
        Assert.Equal(["q1"], _ask.Update(id, new AskUpdateRequest { Questions = questions }).Vague.Select(v => v.Question));

        await RunAsync(id); // Pointing it out never stops the run.
        Assert.Equal(3, _ask.Get(id).Answers.Count);
    }

    [Fact]
    public async Task ConcurrentRunOnSameJobIsRejected_AndEditingQuestionsBumpsRevisionToDropStaleWrites()
    {
        var id = await OpenAsync(questions: [YesNo("q1", "解約?")]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        _live.Before = () =>
        {
            started.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        var firstRun = Task.Run(() => RunAsync(id, limit: 1));
        await started.Task;

        // A second overlapping run on the same job must fail fast instead of racing on answers.json.
        var overlap = await Assert.ThrowsAsync<AskException>(() => RunAsync(id));
        Assert.Equal("alreadyRunning", overlap.Code);

        // Editing questions while the run is in flight bumps Revision so the stale run cannot pollute answers.json.
        var beforeRev = _ask.Get(id).Work.Revision;
        _ask.Update(id, new AskUpdateRequest { Questions = [YesNo("q1", "別の質問?")] });
        Assert.Equal(beforeRev + 1, _ask.Get(id).Work.Revision);

        release.Set();
        await firstRun;
        _live.Before = null;

        // Stale run's answers were discarded, and a new run succeeds now that the lock was released.
        Assert.Empty(_ask.Get(id).Answers);
        var rawAfterStale = File.Exists(Path.Combine(_dir, "history", "ask", id, "answers.json"))
            ? File.ReadAllText(Path.Combine(_dir, "history", "ask", id, "answers.json"))
            : "{}";
        Assert.Equal("{}", rawAfterStale);

        await RunAsync(id);
        Assert.Equal(3, _ask.Get(id).Answers.Count);

        // Changing SendColumns also bumps Revision.
        var revBeforeSend = _ask.Get(id).Work.Revision;
        _ask.Update(id, new AskUpdateRequest { SendColumns = ["本文"] });
        Assert.Equal(revBeforeSend + 1, _ask.Get(id).Work.Revision);
    }

    [Fact]
    public async Task CaseVariantQuestionNamesDoNotDuplicateOrCrashCurrent()
    {
        var id = await OpenAsync(questions: [YesNo("q1", "解約?")]);
        _live.Probability = 0.91;
        await RunAsync(id);

        // Rename "q1" -> "Q1" (case-only change) and re-write answers.
        _ask.Update(id, new AskUpdateRequest { Questions = [YesNo("Q1", "解約?")] });
        _live.Probability = 0.97;
        await RunAsync(id);

        var view = _ask.Get(id);
        Assert.Equal(3, view.Answers.Count);
        Assert.True(view.Answers[0].ContainsKey("Q1"));

        // Even if a legacy answers.json already has both "q1" and "Q1" with matching fingerprints, Current() must not crash.
        var answersPath = Path.Combine(_dir, "history", "ask", id, "answers.json");
        var all = JsonSerializer.Deserialize<Dictionary<int, Dictionary<string, AskAnswer>>>(File.ReadAllText(answersPath), WorkFolder.Json)!;
        var current = all[0].Values.First();
        all[0] = new Dictionary<string, AskAnswer>
        {
            ["q1"] = new AskAnswer { Kind = "boolean", Probability = 0.11, Confidence = 0.89, Question = current.Question, Sent = current.Sent },
            ["Q1"] = new AskAnswer { Kind = "boolean", Probability = 0.97, Confidence = 0.97, Question = current.Question, Sent = current.Sent }
        };
        File.WriteAllText(answersPath, JsonSerializer.Serialize(all, WorkFolder.Json));

        var recovered = _ask.Get(id);
        Assert.Equal(0.97, recovered.Answers[0]["Q1"].Probability);
    }

    [Fact]
    public async Task MarksExpireWhenSendColumnsChange_AndDoNotBecomeTestsForNewAnswers()
    {
        var id = await OpenAsync(questions: [YesNo("q1", "解約?")]);
        await RunAsync(id);
        _ask.Mark(id, 0, "q1", true);
        _ask.Mark(id, 1, "q1", false);

        var initial = _ask.Get(id);
        Assert.Equal(2, initial.Work.Marks.Count);
        Assert.All(initial.Work.Marks, m => Assert.False(string.IsNullOrEmpty(m.Sent)));
        Assert.Equal(1, _ask.MakePipeline(id, new AskPipelineRequest { Name = "before-col-change", Lang = "ja" }).Tests);

        // Changing SendColumns invalidates both answers and marks.
        var changed = _ask.Update(id, new AskUpdateRequest { SendColumns = ["本文"] });
        Assert.Empty(changed.Answers);
        Assert.Empty(changed.Work.Marks);

        // Re-running under the new SendColumns must NOT inherit stale marks or register unverified answers as tests.
        await RunAsync(id);
        var afterRerun = _ask.Get(id);
        Assert.Equal(3, afterRerun.Answers.Count);
        Assert.Empty(afterRerun.Work.Marks);
        Assert.Equal(0, _ask.MakePipeline(id, new AskPipelineRequest { Name = "after-col-change", Lang = "ja" }).Tests);

        // Marking again under the new SendColumns records the new Sent fingerprint and creates a test.
        _ask.Mark(id, 0, "q1", true);
        Assert.Single(_ask.Get(id).Work.Marks);
        Assert.Equal(1, _ask.MakePipeline(id, new AskPipelineRequest { Name = "re-marked", Lang = "ja" }).Tests);

        // Legacy marks on disk without a Sent fingerprint must be ignored (fail closed).
        var workPath = Path.Combine(_dir, "history", "ask", id, "work.json");
        var workOnDisk = JsonSerializer.Deserialize<AskWork>(File.ReadAllText(workPath), WorkFolder.Json)!;
        foreach (var m in workOnDisk.Marks) m.Sent = string.Empty;
        File.WriteAllText(workPath, JsonSerializer.Serialize(workOnDisk, WorkFolder.Json));
        Assert.Empty(_ask.Get(id).Work.Marks);
        Assert.Equal(0, _ask.MakePipeline(id, new AskPipelineRequest { Name = "legacy-mark", Lang = "ja" }).Tests);
    }

    [Fact]
    public async Task BuildTests_RequiresAllQuestionsConfirmedAndNotTruncated()
    {
        var id = await OpenAsync(questions: [YesNo("q1", "解約?"), YesNo("q2", "急ぎ?")]);
        await RunAsync(id);

        // Row 0: only 1 of 2 questions confirmed -> must NOT become a test case.
        _ask.Mark(id, 0, "q1", true);
        // Row 1: both confirmed, but simulate single-part truncation (CutAt != null, Parts == null) -> must NOT become a test case.
        _ask.Mark(id, 1, "q1", true);
        _ask.Mark(id, 1, "q2", true);
        // Row 2: both confirmed and untruncated -> MUST become a test case.
        _ask.Mark(id, 2, "q1", true);
        _ask.Mark(id, 2, "q2", true);

        var answersPath = Path.Combine(_dir, "history", "ask", id, "answers.json");
        var all = JsonSerializer.Deserialize<Dictionary<int, Dictionary<string, AskAnswer>>>(File.ReadAllText(answersPath), WorkFolder.Json)!;
        all[1]["q1"].CutAt = 10;
        all[1]["q1"].Parts = null;
        File.WriteAllText(answersPath, JsonSerializer.Serialize(all, WorkFolder.Json));

        var saved = _ask.MakePipeline(id, new AskPipelineRequest { Name = "strict-tests", Lang = "ja" });
        Assert.Equal(1, saved.Tests);
        var profile = _profiles.GetProfile(saved.ProfileKey)!;
        Assert.Equal(["row-3"], profile.TestSuite.Cases.Select(c => c.Id));
    }

    [Fact]
    public void Split_SmallSizes_DoNotThrowOrLoopForever()
    {
        var text = string.Join('\n', Enumerable.Range(0, 100).Select(i => new string('a', 40) + i));
        foreach (var size in new[] { 100, 500, 2000, 2500 })
        {
            var parts = AskService.Split(text, size);
            Assert.True(parts.Count >= 2);
            for (var i = 1; i < parts.Count; i++)
            {
                Assert.True(parts[i].Start > parts[i - 1].Start, $"Start did not advance for size={size}");
            }
            Assert.Equal(text.Length, parts[^1].Start + parts[^1].Length);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => AskService.Split("abc", 0));
    }

    [Fact]
    public void TryParseWrittenQuestion_TwoOtherVariants_DoNotProduceDuplicateOptions()
    {
        var (q, _, _) = AskService.TryParseWrittenQuestion("区分は何ですか？(製品・その他・その他自由記入)", ja: true);
        Assert.NotNull(q);
        Assert.Equal("choice", q!.Kind);
        var values = q.Options!.Select(o => o.Value).ToList();
        Assert.Equal(values.Count, values.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task AskRow_MultiColumnAndMidSizedTooLarge_ShrinksAndRetries()
    {
        // Case 1: two columns whose total (36k) exceeds TakesUpTo (33k), while Longest (18k) < MaxTextPerValue / 2 (32k).
        _live.TakesUpTo = 33_000;
        var a = new string('あ', 18_000);
        var b = new string('い', 18_000);
        var id = (await _ask.CreateAsync(File_("multi.json", $"[{{\"a\":\"{a}\",\"b\":\"{b}\"}}]"))).Work.Id;
        _ask.Update(id, new AskUpdateRequest { Questions = [YesNo("q1", "重要ですか?")] });

        var events = await RunAsync(id);
        Assert.DoesNotContain(events, e => e.Type == "row" && e.Data.TryGetProperty("error", out _));
        Assert.True(_live.Calls.Count >= 2, "Expected shrink-and-retry call for multi-column row");

        // Case 2: single column between 16,001 and 32,000 chars.
        _live.Calls.Clear();
        _live.TakesUpTo = 18_000;
        var single = new string('う', 24_000);
        var id2 = (await _ask.CreateAsync(File_("single.json", $"[{{\"body\":\"{single}\"}}]"))).Work.Id;
        _ask.Update(id2, new AskUpdateRequest { Questions = [YesNo("q1", "重要ですか?")] });

        var events2 = await RunAsync(id2);
        Assert.DoesNotContain(events2, e => e.Type == "row" && e.Data.TryGetProperty("error", out _));
        Assert.True(_live.Calls.Count >= 2, "Expected shrink-and-retry call for 16k-32k single column");
    }

    [Fact]
    public async Task AskService_Rows_AreCaseInsensitiveAcrossJsonArrayRows()
    {
        var json = """[{"Name":"first","Body":"hello"},{"name":"second","body":"world"}]""";
        var id = (await _ask.CreateAsync(File_("case.json", json))).Work.Id;
        _ask.Update(id, new AskUpdateRequest { Questions = [YesNo("q1", "重要ですか?")] });
        await RunAsync(id);

        Assert.Equal(2, _live.Calls.Count);
        // Rows are processed in parallel, so do not assume call order.
        Assert.Contains(_live.Calls, c => c.Text.Contains("hello"));
        Assert.Contains(_live.Calls, c => c.Text.Contains("world"));
    }

    [Fact]
    public async Task MakePipeline_ConcurrentCallsWithSameName_ProduceDistinctSlugs()
    {
        var id = (await _ask.CreateAsync(File_("race.csv", "text\nhello\n"))).Work.Id;
        _ask.Update(id, new AskUpdateRequest { Questions = [YesNo("q1", "重要ですか?")] });

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            Task.Run(() => _ask.MakePipeline(id, new AskPipelineRequest { Name = "same-name", Lang = "ja" }))));

        var keys = results.Select(r => r.PipelineKey).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task LongInput_NestedJsonString_IsSplitAndMerged()
    {
        var longBody = new string('A', 20_000) + "\n\n" + new string('B', 20_000);
        var json = JsonSerializer.Serialize(new { ticket = new { id = 1, body = longBody } });
        var profile = new DecisionProfile
        {
            Id = "nested",
            Name = "Nested",
            PrimaryQuestion = "q1",
            Questions = [YesNo("q1", "重要ですか?")],
            Routes = [new DecisionRouteDef { Id = "yes", Label = "YES", Condition = new() { IsDefault = true } }]
        };
        _profiles.SaveProfile("test/nested", profile);
        _live.TakesUpTo = 15_000;

        var result = await _decisions.ExecuteProfileAsync("test/nested", new DecisionExecutionRequest
        {
            ContextKind = "json",
            ContextText = json,
            Mode = "live",
            SplitAt = 12_000
        });
        Assert.True(_live.Calls.Count >= 2, $"Expected nested JSON to be split, got {_live.Calls.Count} call(s)");
        Assert.Null(result.ErrorKind);
        Assert.Contains("\"id\":1", _live.Calls[0].Text);
    }

    [Fact]
    public async Task RunAsync_WhenCancelledMidRun_SavesCompletedRows()
    {
        var csv = "text\n" + string.Join('\n', Enumerable.Range(1, 8).Select(i => $"row-{i}"));
        var id = await OpenAsync(csv, YesNo("q1", "重要?"));
        using var cts = new CancellationTokenSource();
        var seen = 0;
        _live.Before = () =>
        {
            if (Interlocked.Increment(ref seen) >= 2) cts.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(id, cancellationToken: cts.Token));
        var view = _ask.Get(id);
        Assert.True(view.Answers.Count > 0, "Expected at least one completed row to be saved before cancellation");
        Assert.True(view.Answers.Count < 8, "Expected run to stop early on cancellation");
    }

    [Fact]
    public async Task RunAsync_ConcurrentRunOnSameJob_ThrowsAlreadyRunning()
    {
        var id = await OpenAsync("text\none\n", YesNo("q1", "重要?"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _live.Before = () =>
        {
            entered.TrySetResult();
            release.Task.Wait(TimeSpan.FromSeconds(5));
        };

        var first = RunAsync(id);
        await entered.Task;
        try
        {
            var ex = await Assert.ThrowsAsync<AskException>(() => RunAsync(id));
            Assert.Equal("alreadyRunning", ex.Code);
        }
        finally
        {
            release.TrySetResult();
        }
        await first;
    }

    private sealed class FakeAiRunner : IPipelineAiRunner
    {
        public string Answer { get; set; } = "{}";
        public string? Failure { get; set; }
        public List<string> Prompts { get; } = [];

        public Task<PipelineAiResult> RunAsync(string engine, PipelineAiRequest request, CancellationToken cancellationToken = default)
        {
            Prompts.Add(request.Prompt);
            return Failure is not null
                ? Task.FromResult(new PipelineAiResult { Success = false, Error = Failure })
                : Task.FromResult(new PipelineAiResult { Success = true, Text = Answer });
        }
    }

    private sealed class FakeBackend : IDecisionBackend
    {
        public List<(string Kind, string Text, string[] Questions)> Calls { get; } = [];
        public Action? Before { get; set; }
        public double Probability { get; set; } = 0.95;
        public int TakesUpTo { get; set; } = int.MaxValue;
        public string? Choice { get; set; }
        public Func<string, double>? Judge { get; set; }

        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DecisionModelSummary>>([]);

        public Task<DecisionBackendAskResult> AskAsync(string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions,
            string? model = null, int timeoutMs = 5000, string? purpose = null, CancellationToken cancellationToken = default)
        {
            lock (Calls) Calls.Add((contextKind, contextText, questions.Select(q => q.Name).ToArray()));
            Before?.Invoke();
            if (contextText.Length > TakesUpTo) throw new DecisionBackendException("tooLarge", "The decisions request is too large.");
            var answers = questions.Select(q => q.Kind == "boolean"
                ? new DecisionAnswerDto { Kind = "boolean", Name = q.Name, Probability = Judge?.Invoke(contextText) ?? Probability }
                : new DecisionAnswerDto
                {
                    Kind = "choice", Name = q.Name, Value = Choice ?? q.Options![0].Value,
                    Probabilities = new() { [Choice ?? q.Options![0].Value] = 0.9 }
                }).ToList();
            return Task.FromResult(new DecisionBackendAskResult(answers, "fake", 1));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
