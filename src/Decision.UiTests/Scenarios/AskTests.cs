using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>"Ask in bulk": put in a list, write questions, get a column per question.</summary>
[Collection(UiCollection.Name)]
public sealed class AskTests(BrowserFixture fixture)
{
    private static readonly string List = "番号,氏名,お客様の声\n" + string.Join('\n', Enumerable.Range(1, 30).Select(i =>
        i % 3 == 0 ? $"{i},山田{i},解約したいです。返金してください。緊急です。" : i % 3 == 1 ? $"{i},佐藤{i},営業時間の質問です" : $"{i},鈴木{i},少し遅いことが稀にあります"));

    /// <summary>Runs are sent as Live and answered by Mock: no test may call a model.</summary>
    private static async Task<List<string>> MockBehindLiveAsync(AppSession s)
    {
        var sent = new List<string>();
        await s.Page.RouteAsync(new Regex("/api/ask/(draft$|[^/]+/run-stream$)"), async route =>
        {
            var body = route.Request.PostData ?? "";
            if (route.Request.Url.EndsWith("/run-stream", StringComparison.Ordinal)) sent.Add(body);
            var response = await route.FetchAsync(new() { PostData = System.Text.Encoding.UTF8.GetBytes(body.Replace("\"mode\":\"live\"", "\"mode\":\"mock\"")) });
            await route.FulfillAsync(new() { Response = response, Body = await response.TextAsync() });
        });
        return sent;
    }

    private static async Task PasteAsync(AppSession s, string text)
    {
        await s.OpenAsync("#/ask");
        await s.Page.Locator("#askPaste").FillAsync(text);
        await s.Page.Locator(".ask-paste button").ClickAsync();
        await Expect(s.Page.Locator("#askGrid tbody tr").First).ToBeVisibleAsync();
    }

    private static async Task AskAsync(AppSession s, string question, int columns)
    {
        await s.Page.Locator("#askQuestion").FillAsync(question);
        await s.Page.Locator("#askQuestion").PressAsync("Enter");
        await Expect(s.Page.Locator("#askGrid thead th.ask-q .ask-q-name")).ToHaveCountAsync(columns);
    }

    /// <summary>Fixed answers, so that the signs in the table can be told apart: × in the 2nd column of every 3rd document, ？ in the 3rd.</summary>
    private static ILocator Field(AppSession s, int row, string part) => s.Page.Locator($"#askList [data-i='{row}'] [data-part={part}]");

    private static Task PasteItemsAsync(AppSession s, int row, string part, string text) => Field(s, row, part).EvaluateAsync("""
        (el, text) => {
          const data = new DataTransfer();
          data.setData('text/plain', text);
          el.dispatchEvent(new ClipboardEvent('paste', { bubbles: true, cancelable: true, clipboardData: data }));
        }
        """, text);

    private static Task FixedAnswersAsync(AppSession s) => s.Page.RouteAsync(new Regex("/api/ask/[^/]+/run-stream$"), async route =>
    {
        var lines = new List<string>();
        for (var row = 0; row < 30; row++)
        {
            var answers = Enumerable.Range(1, 12).ToDictionary(n => "q" + n, n =>
            {
                var p = n == 2 && row % 3 == 2 ? 0.02 : n == 3 && row % 4 == 1 ? 0.6 : 0.97;
                return new { kind = "boolean", probability = p, confidence = Math.Max(p, 1 - p), unsure = Math.Max(p, 1 - p) < 0.8 };
            });
            lines.Add(JsonSerializer.Serialize(new { type = "row", data = new { row, answers } }));
        }
        lines.Add("""{"type":"done","data":{"counts":{"answered":30,"failed":0},"stopped":false,"elapsedMs":100}}""");
        await route.FulfillAsync(new() { ContentType = "application/x-ndjson", Body = string.Join("\n", lines) + "\n" });
    });

    /// <summary>The writing AI is a fixed reply: no test may call a model.</summary>
    private static async Task<List<string>> FakeFindAsync(AppSession s, Func<int, Task<string?>>? problem = null)
    {
        var sent = new List<string>();
        await s.EvalAsync<bool>("(handOver.writingAi = async () => ({ engine: 'claude', model: '' }), true)");
        await s.Page.RouteAsync(new Regex("/api/ask/[^/]+/find$"), async route =>
        {
            sent.Add(route.Request.PostData ?? "");
            var body = JsonDocument.Parse(route.Request.PostData!).RootElement;
            if (problem is not null && await problem(sent.Count) is { } reason)
            {
                await route.FulfillAsync(new() { Status = 400, ContentType = "application/json", Body = JsonSerializer.Serialize(new { code = "findFailed", error = reason }) });
                return;
            }
            await route.FulfillAsync(new()
            {
                ContentType = "application/json",
                Body = JsonSerializer.Serialize(new
                {
                    row = body.GetProperty("row").GetInt32(), question = body.GetProperty("question").GetString(),
                    passages = new[] { new { start = 0, length = 7, text = "業務委託契約書" } }, note = "表題に書かれています。"
                })
            });
        });
        return sent;
    }

    private static async Task OpenContractsAsync(AppSession s)
    {
        await s.OpenAsync("#/home");
        await s.Page.Locator("#homeWorkSampleList [data-id=contract]").ClickAsync();
        await Expect(s.Page.Locator("#askGrid .ask-matrix thead th.ask-q")).ToHaveCountAsync(12);
    }

    [UiFact]
    public async Task TheContractSample_BecomesATableOfMarks_WithoutAskingAnyAiFirst()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var sent = await MockBehindLiveAsync(s);
        var drafts = 0;
        s.Page.Request += (_, r) => { if (r.Url.Contains("/api/ask/draft")) drafts++; };
        await OpenContractsAsync(s);
        await Expect(s.Page.Locator("#askGrid tbody tr")).ToHaveCountAsync(30);
        await Expect(s.Page.Locator(".ask-matrix thead th.ask-q").First).ToContainTextAsync("支払条件");
        await Expect(s.Page.Locator(".ask-matrix .ask-cell.is-todo")).ToHaveCountAsync(360);
        await Expect(s.Page.Locator(".ask-total")).ToHaveTextAsync("30 件 × 12 観点 = 360 マス。");
        Assert.Equal(0, drafts);
        Assert.Empty(sent);

        await s.Page.Locator("[data-act=run]").ClickAsync();
        await Expect(s.Page.Locator(".ask-band b")).ToHaveTextAsync("30 件中 20 件が回答済み");
        await s.Page.Locator("[data-act=run]").ClickAsync();
        await Expect(s.Page.Locator(".ask-done")).ToBeVisibleAsync();
        await Expect(s.Page.Locator(".ask-matrix .ask-cell.is-todo")).ToHaveCountAsync(0);
        await Expect(s.Page.Locator(".ask-total")).ToContainTextAsync(new Regex("× \\d+、？ \\d+。$"));

        var cell = s.Page.Locator(".ask-cell").First;
        await Expect(cell).ToHaveAttributeAsync("aria-label", new Regex("^業務委託契約書-01-.+ / 支払条件: (はい|いいえ|AI が迷った)$"));
        await cell.FocusAsync();
        await s.Page.Keyboard.PressAsync("ArrowRight");
        await s.Page.Keyboard.PressAsync("ArrowDown");
        await Expect(s.Page.Locator(".ask-cell:focus")).ToHaveAttributeAsync("aria-label", new Regex("^業務委託契約書-02-.+ / 契約期間:"));
        await Expect(s.Page.Locator(".ask-cell[tabindex='0']")).ToHaveCountAsync(1);

        var find = await FakeFindAsync(s);
        await s.Page.Keyboard.PressAsync("Enter");
        await Expect(s.Page.Locator("#askDetail .ask-full")).ToHaveTextAsync("契約の開始日と終了日が定められていますか?");
        await Expect(s.Page.Locator("#askDetail .ask-find")).ToContainTextAsync("この 1 件の本文と質問を Claude Code に送ります");
        Assert.Empty(find);
        Assert.Equal(["14px", "14px"], await s.EvalAsync<string[]>("['.ai-mark[data-act=find]', '#askJudgeBtn.judge-mark'].map(x => getComputedStyle(document.querySelector(x), '::before').width)"));
        await s.Page.Locator("#askDetail [data-act=find]").ClickAsync();
        await Expect(s.Page.Locator("#askDetail .ask-find")).ToContainTextAsync("○× は変わりません");
        // The text is drawn only when asked for: a passage opens it at its place.
        await Expect(s.Page.Locator("#askDetail .ask-doc-text")).ToHaveCountAsync(0);
        await s.Page.Locator("#askDetail [data-act=passage]").ClickAsync();
        await Expect(s.Page.Locator("#askDetail [data-act=body]")).ToHaveTextAsync("本文を閉じる");
        await Expect(s.Page.Locator("#askDetail mark")).ToHaveTextAsync("業務委託契約書");
        Assert.Contains("\"question\":\"q2\"", Assert.Single(find));
        var context = await s.EvalAsync<string>("askChatContext()");
        Assert.Contains("item=契約期間", context);
        Assert.Contains("passages found", context);
        Assert.DoesNotContain("受託する", context); // The documents themselves stay out of the chat.

        // The user gives the answer; the one the AI did not give is kept as "wrong".
        var second = s.Page.Locator("#askGrid tbody tr").Nth(1).Locator(".ask-cell").Nth(1);
        var aiSaysYes = (await s.Page.Locator("#askDetail .ask-answer").InnerTextAsync()).Contains("はい (");
        await s.Page.Locator($"#askDetail [data-act=say][data-v={(aiSaysYes ? "false" : "true")}]").ClickAsync();
        await Expect(second).ToHaveAttributeAsync("aria-label", new Regex("違うと確認済み"));
        await second.ClickAsync();
        await s.Page.Keyboard.PressAsync("Escape");
        await Expect(s.Page.Locator("#askDetail")).ToBeHiddenAsync();
        await Expect(s.Page.Locator(".ask-cell:focus")).ToHaveAttributeAsync("aria-label", new Regex("^業務委託契約書-02-.+ / 契約期間:"));

        var download = await s.Page.RunAndWaitForDownloadAsync(() => s.Page.Locator("[data-act=excel]").ClickAsync());
        Assert.EndsWith(".xlsx", download.SuggestedFilename);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task TheTableOfMarks_SortsAndFilters_AndScrollsInsideItselfOnAPhoneInTheDark()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 390, viewportHeight: 780);
        await FixedAnswersAsync(s);
        await OpenContractsAsync(s);
        await s.Page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await s.Page.Locator("[data-act=run]").ClickAsync();
        await Expect(s.Page.Locator(".ask-total")).ToContainTextAsync("× 10、？ 8。");
        await Expect(s.Page.Locator(".ask-cell.is-no").First).ToHaveTextAsync("×");
        await Expect(s.Page.Locator(".ask-cell.is-unsure").First).ToHaveTextAsync("？");

        await s.Page.Locator("#askSort").SelectOptionAsync("bad");
        await Expect(s.Page.Locator("#askGrid tbody tr").First.Locator(".ask-row-counts")).ToHaveTextAsync(new Regex("× 1\\s+？ 1"));
        await s.Page.Locator(".ask-col-no:visible").ClickAsync();
        await Expect(s.Page.Locator("#askGrid tbody tr")).ToHaveCountAsync(10);
        await s.Page.Locator("[data-act=clear]").ClickAsync();
        await s.Page.Locator(".ask-tile").Filter(new() { HasTextRegex = new("^？あり 8$") }).ClickAsync();
        await Expect(s.Page.Locator("#askGrid tbody tr")).ToHaveCountAsync(8);
        await s.Page.Locator(".ask-tile").Filter(new() { HasTextRegex = new("^すべて 30$") }).ClickAsync();

        // The names stay in view while the items scroll sideways, inside the table only.
        Assert.True(await s.EvalAsync<bool>("""
            (() => { const g = document.getElementById('askGrid'); g.scrollLeft = 400;
            const name = g.querySelector('tbody th').getBoundingClientRect().left - g.getBoundingClientRect().left;
            return g.scrollLeft > 0 && Math.abs(name) < 3 && document.documentElement.scrollWidth <= window.innerWidth
              && document.querySelector('.workspace').scrollWidth <= document.querySelector('.workspace').clientWidth; })()
            """));

        await s.Page.Locator(".ask-doc-name").First.ClickAsync();
        await s.Page.Locator("#askDetail [data-act=badNext]").ClickAsync();
        await Expect(s.Page.Locator("#askDetail .ask-pct")).ToBeVisibleAsync();
        await s.Page.Locator("#askDetail [data-act=close]").ClickAsync();

        // A pasted list of items: what does not fit under 20 columns is said before and stays in the box.
        await s.Page.Locator("#askAddToggle").ClickAsync();
        await s.Page.Locator("#askChecklist summary").ClickAsync();
        await PasteItemsAsync(s, 0, "question", string.Join('\n', Enumerable.Range(1, 10).Select(i => $"追加{i}: 追加の質問 {i}? (はい: 条件{i}、いいえ: なし)")));
        await Expect(s.Page.Locator("[data-act=addList]")).ToHaveTextAsync("この 8 個を入れる");
        await Expect(s.Page.Locator("#askListOver")).ToContainTextAsync("あと 2 個は入りません");
        await s.Page.Locator("[data-act=addList]").ClickAsync();
        await Expect(s.Page.Locator(".ask-matrix thead th.ask-q")).ToHaveCountAsync(20);
        await Expect(Field(s, 0, "question")).ToHaveValueAsync("追加の質問 9?");
        await Expect(Field(s, 1, "label")).ToHaveValueAsync("追加10");
        await Expect(Field(s, 1, "whenTrue")).ToHaveValueAsync("条件10");
        Assert.Contains("not added as questions yet", await s.EvalAsync<string>("askChatContext()"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task OnceAnswered_TheTableTakesTheScreen_AndOpeningACellMovesNothing()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 1280, viewportHeight: 720);
        await FixedAnswersAsync(s);
        await OpenContractsAsync(s);
        await Expect(s.Page.Locator("#askQuestion")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#askAddToggle")).ToBeHiddenAsync();
        await s.Page.Locator("[data-act=run]").ClickAsync();
        await Expect(s.Page.Locator(".ask-done")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#askQuestion")).ToBeHiddenAsync();

        const string measure = """
            (() => { const g = document.getElementById('askGrid'), w = document.querySelector('.workspace'), box = g.getBoundingClientRect();
            return JSON.stringify({ rows: [...g.querySelectorAll('tbody tr')].map(x => x.getBoundingClientRect()).filter(x => x.bottom <= box.bottom + 1).length,
              row: Math.max(...[...g.querySelectorAll('tbody tr')].map(x => x.offsetHeight)), head: g.querySelector('thead').offsetHeight,
              cols: [...g.querySelectorAll('thead th')].map(x => x.offsetWidth), page: w.scrollHeight - w.clientHeight, table: g.scrollHeight - g.clientHeight,
              bar: document.querySelector('.ask-bar').offsetHeight, sideways: g.scrollWidth - g.clientWidth }); })()
            """;
        var before = JsonDocument.Parse(await s.EvalAsync<string>(measure)).RootElement;
        Assert.True(before.GetProperty("row").GetInt32() <= 40, before.ToString());
        Assert.True(before.GetProperty("rows").GetInt32() >= 11, before.ToString());
        Assert.True(before.GetProperty("page").GetInt32() <= 0 && before.GetProperty("table").GetInt32() > 0, before.ToString()); // Only the table scrolls.
        Assert.True(before.GetProperty("bar").GetInt32() <= 40, before.ToString()); // One line.
        await s.Page.Locator(".ask-cell").Nth(14).ClickAsync();
        await Expect(s.Page.Locator("#askDetail")).ToBeVisibleAsync();
        var after = JsonDocument.Parse(await s.EvalAsync<string>(measure)).RootElement;
        Assert.Equal(before.GetProperty("cols").ToString(), after.GetProperty("cols").ToString());
        Assert.Equal(before.GetProperty("head").GetInt32(), after.GetProperty("head").GetInt32());
        Assert.True(after.GetProperty("page").GetInt32() <= 0, after.ToString());

        // The divider widens the detail; a double click puts it back.
        const string detailWidth = "document.getElementById('askDetail').offsetWidth";
        var usual = await s.EvalAsync<int>(detailWidth);
        var divider = s.Page.Locator(".ask-main > .inspector-resizer");
        var grip = (await divider.BoundingBoxAsync())!;
        await s.Page.Mouse.MoveAsync(grip.X + grip.Width / 2, grip.Y + grip.Height / 2);
        await s.Page.Mouse.DownAsync();
        await s.Page.Mouse.MoveAsync(grip.X - 150, grip.Y + grip.Height / 2, new() { Steps = 5 });
        await s.Page.Mouse.UpAsync();
        Assert.InRange(await s.EvalAsync<int>(detailWidth), usual + 100, usual + 180);
        await divider.DblClickAsync();
        Assert.Equal(usual, await s.EvalAsync<int>(detailWidth));

        // The field is the same one: what is typed in it survives being folded.
        await s.Page.Locator("#askAddToggle").ClickAsync();
        await Expect(s.Page.Locator("#askQuestion")).ToBeFocusedAsync();
        await s.Page.Locator("#askQuestion").FillAsync("途中の質問");
        await s.Page.Locator("#askAddToggle").ClickAsync();
        await Expect(s.Page.Locator("#askQuestion")).ToBeHiddenAsync();
        await s.Page.Locator("#askAddToggle").ClickAsync();
        await Expect(s.Page.Locator("#askQuestion")).ToHaveValueAsync("途中の質問");
        await s.AssertNoProblemsAsync();
    }

    private static async Task<List<string>> OpenUnsureAsync(AppSession s)
    {
        await FixedAnswersAsync(s);
        await OpenContractsAsync(s);
        await s.Page.Locator("[data-act=run]").ClickAsync();
        await Expect(s.Page.Locator(".ask-done")).ToBeVisibleAsync();
        await s.Page.Locator(".ask-tile").Filter(new() { HasTextRegex = new("^？あり 8$") }).ClickAsync();
        // The fixed answers never reach the server, so the marks are kept here.
        var marks = new List<string>();
        await s.Page.RouteAsync(new Regex("/api/ask/[^/]+/marks$"), async route =>
        {
            marks.Add(route.Request.PostData ?? "");
            await route.FulfillAsync(new() { ContentType = "application/json", Body = """{"saved":true}""" });
        });
        return marks;
    }

    [UiFact]
    public async Task TheUnsureOnesAreAnsweredOneAfterAnother_AndNextFollowsTheFilter()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var marks = await OpenUnsureAsync(s);
        await s.Page.Locator(".ask-doc-name").First.ClickAsync();
        var detail = s.Page.Locator("#askDetail");
        await Expect(detail).ToContainTextAsync("あと 8 件");
        await Expect(detail.Locator("[data-act=badNext]")).ToHaveTextAsync("次の ？");
        // The passage, the answer, the next one, in this order.
        Assert.True(await s.EvalAsync<bool>("""
            (() => { const y = q => document.querySelector('#askDetail ' + q); const before = (a, b) => !!(y(a).compareDocumentPosition(y(b)) & 4);
            return before('.ask-find', '.ask-judge') && before('.ask-judge', '[data-act=badNext]') && before('[data-act=badNext]', '[data-act=body]'); })()
            """));

        // The AI leans to yes: "yes" is kept as right, "no" as wrong, and the next ？ opens by itself.
        await detail.Locator("[data-act=say][data-v=true]").ClickAsync();
        await Expect(detail.Locator(".ask-doc-title")).ToContainTextAsync("-06-"); // It has a × too: that one is passed over.
        await Expect(s.Page.Locator(".ask-cell.is-open")).ToHaveTextAsync("？");
        await Expect(detail.Locator("[data-act=say][data-v=true]")).ToBeFocusedAsync();
        await detail.Locator("[data-act=say][data-v=false]").ClickAsync();
        await Expect(detail.Locator(".ask-doc-title")).ToContainTextAsync("-10-");
        Assert.Collection(marks,
            m => Assert.Equal("""{"row":1,"question":"q3","right":true}""", m),
            m => Assert.Equal("""{"row":5,"question":"q3","right":false}""", m));
        await Expect(s.Page.Locator(".ask-cell.is-marked-right")).ToHaveCountAsync(1);
        await Expect(s.Page.Locator(".ask-cell.is-marked-wrong")).ToHaveCountAsync(1);

        // One put off comes back at the end.
        await detail.Locator("[data-act=badNext]").ClickAsync();
        for (var left = 6; left > 1; left--)
        {
            await Expect(detail).ToContainTextAsync($"あと {left} 件");
            await detail.Locator("[data-act=say][data-v=true]").ClickAsync();
        }
        await Expect(detail.Locator(".ask-doc-title")).ToContainTextAsync("-10-");
        await detail.Locator("[data-act=say][data-v=true]").ClickAsync();
        await Expect(s.Page.Locator("#toast")).ToContainTextAsync("すべて確かめました");

        await s.Page.Locator(".ask-tile").Filter(new() { HasTextRegex = new("^×あり") }).ClickAsync();
        await s.Page.Locator(".ask-doc-name").First.ClickAsync();
        await Expect(detail.Locator("[data-act=badNext]")).ToHaveTextAsync("次の ×");
        await detail.Locator("[data-act=badNext]").ClickAsync();
        await Expect(s.Page.Locator(".ask-cell.is-open")).ToHaveTextAsync("×");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task CategoriesAndLevelsAreAnsweredWithTheirOwnChoices_AndTheAnswerStaysInView()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.Page.RouteAsync(new Regex("/api/ask/[^/]+/run-stream$"), route => route.FulfillAsync(new()
        {
            ContentType = "application/x-ndjson",
            Body = """
                {"type":"row","data":{"row":0,"answers":{"topic":{"kind":"choice","value":"料金","confidence":0.5,"unsure":true},"rush":{"kind":"score","value":"低","confidence":0.5,"unsure":true}}}}
                {"type":"done","data":{"counts":{"answered":1,"failed":0},"stopped":false,"elapsedMs":100}}

                """
        }));
        var marks = new List<string>();
        await s.Page.RouteAsync(new Regex("/api/ask/[^/]+/marks$"), async route =>
        {
            marks.Add(route.Request.PostData ?? "");
            await route.FulfillAsync(new() { ContentType = "application/json", Body = """{"saved":true}""" });
        });
        await s.OpenAsync("#/ask");
        var chooser = await s.Page.RunAndWaitForFileChooserAsync(() => s.Page.Locator("[data-act=pick]").ClickAsync());
        await chooser.SetFilesAsync(new FilePayload { Name = "メモ.txt", MimeType = "text/plain", Buffer = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("料金が高いという話\n", 300))) });
        await Expect(s.Page.Locator(".ask-name")).ToContainTextAsync("メモ.txt");
        Assert.True(await s.EvalAsync<bool>("""
            questionTakers.ask([{ name: 'topic', kind: 'choice', instructions: '何の話?', options: [{ value: '料金' }, { value: '接客' }, { value: 'その他' }] },
              { name: 'rush', kind: 'score', instructions: '急ぎ?', levels: [{ label: '低' }, { label: '中' }, { label: '高' }] }], '')
            """));
        await s.Page.Locator("[data-act=run]").ClickAsync();
        await Expect(s.Page.Locator(".ask-done")).ToBeVisibleAsync();
        await s.Page.Locator(".ask-cell").First.ClickAsync();
        var say = s.Page.Locator("#askDetail [data-act=say]");
        await Expect(say).ToHaveTextAsync(["料金", "接客", "その他"]);
        Assert.True(await s.EvalAsync<bool>("""
            (() => { const d = document.getElementById('askDetail'), b = d.getBoundingClientRect();
            return [0, 600, d.scrollHeight].every(y => { d.scrollTop = y; const r = d.querySelector('.ask-decide').getBoundingClientRect(); return r.top >= b.top - 1 && r.bottom <= b.bottom + 1; }); })()
            """));
        await say.Nth(1).ClickAsync();
        await Expect(say).ToHaveTextAsync(["低", "中", "高"]);
        await say.Nth(0).ClickAsync();
        await Expect(s.Page.Locator("#toast")).ToContainTextAsync("すべて確かめました");
        Assert.Collection(marks,
            m => Assert.Equal("""{"row":0,"question":"topic","right":false}""", m),
            m => Assert.Equal("""{"row":0,"question":"rush","right":true}""", m));
        await s.Page.Locator(".ask-cell").First.ClickAsync();
        await Expect(say.Nth(1)).ToHaveAttributeAsync("aria-pressed", "true");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ThePassagesOfAllUnsureOnes_AreLookedForOnce_AfterTheNumberIsConfirmed()
    {
        await using var s = await AppSession.StartAsync(fixture);
        s.AllowProblem("http 400|status of 400");
        await OpenUnsureAsync(s);
        var hold = new TaskCompletionSource();
        var sent = await FakeFindAsync(s, async n =>
        {
            if (n == 9) await hold.Task; // The retry is stopped while it waits.
            return n == 2 ? "混み合っています" : null;
        });
        var all = s.Page.Locator("#askSummary [data-act=findAll]");
        await Expect(all).ToHaveTextAsync("？の 8 件分の箇所を探す");
        await all.ClickAsync();
        await Expect(s.Page.Locator("#confirmModal .send-facts")).ToContainTextAsync("Claude Code");
        await Expect(s.Page.Locator("#confirmModal .send-facts")).ToContainTextAsync("？ 8 件 (書類 8 件)");
        await s.Page.CancelConfirmAsync();
        Assert.Empty(sent);

        await all.ClickAsync();
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        await Expect(s.Page.Locator("#askGroups")).ToContainTextAsync("7 件分を探しました。1 件は探せませんでした");
        Assert.Equal(8, sent.Count);
        Assert.All(sent, b => Assert.Contains("\"question\":\"q3\"", b));

        // The reason stays with the cell, and the passage of the others is there before the answer.
        await s.Page.Locator(".ask-doc-name").First.ClickAsync();
        await Expect(s.Page.Locator("#askDetail .ask-passages")).ToContainTextAsync("業務委託契約書");
        await s.Page.Locator("#askDetail [data-act=badNext]").ClickAsync();
        await Expect(s.Page.Locator("#askDetail .ask-find [role=alert]")).ToContainTextAsync("混み合っています");

        await Expect(all).ToHaveTextAsync("？の 1 件分の箇所を探す");
        await all.ClickAsync();
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        await s.Page.Locator("#askSummary [data-act=stopFindAll]").ClickAsync();
        await Expect(s.Page.Locator("#askGroups")).ToContainTextAsync("探すのをやめました");
        hold.SetResult();
        Assert.Equal(9, sent.Count);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task APastedListIsAnswered_AfterConfirmingWhatIsSent_AndCheckedBySample()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var sent = await MockBehindLiveAsync(s);
        await PasteAsync(s, List);
        await Expect(s.Page.Locator("[data-act=run]")).ToHaveCountAsync(0); // No question yet.
        await AskAsync(s, "解約を考えていそうですか?", 1);
        await Expect(s.Page.Locator("[data-act=run]")).ToHaveTextAsync("まず 20 件ためす");

        // The bar above the table says what goes and where. The name column may hold personal data, so it starts unticked.
        var bar = s.Page.Locator("#askRun .ask-send");
        await Expect(bar).ToContainTextAsync("GitHub Copilot (判定 AI)");
        await Expect(bar).ToContainTextAsync("20 件");
        await Expect(bar).ToContainTextAsync("最初の数件が終わると表示します");
        await Expect(bar).Not.ToContainTextAsync("氏名");
        var name = s.Page.Locator("#askGrid thead th").Filter(new() { HasText = "氏名" });
        await Expect(name.Locator("input")).Not.ToBeCheckedAsync();
        await Expect(name).ToContainTextAsync("個人情報かもしれません");
        Assert.Empty(sent);
        await s.Page.Locator("[data-act=run]").ClickAsync();
        await Expect(s.Page.Locator(".ask-band b")).ToHaveTextAsync("30 件中 20 件が回答済み");
        await Expect(s.Page.Locator("[data-act=run]")).ToHaveTextAsync("残り 10 件に質問する");
        await s.Page.Locator("[data-act=run]").ClickAsync();
        await Expect(s.Page.Locator(".ask-band b")).ToHaveTextAsync("30 件中 30 件が回答済み");
        Assert.All(sent, b => Assert.Contains("\"mode\":\"live\"", b));
        Assert.Contains("\"limit\":20", sent[0]); // Never more than the bar said.
        Assert.Contains("\"limit\":10", sent[1]);

        var yes = s.Page.Locator(".ask-tile").Filter(new() { HasTextRegex = new("^はい") });
        var count = int.Parse(Regex.Match(await yes.InnerTextAsync(), "\\d+").Value);
        await yes.ClickAsync();
        await Expect(s.Page.Locator("#askGrid tbody tr")).ToHaveCountAsync(count);
        await s.Page.Locator("[data-act=clear]").ClickAsync();

        await s.Page.Locator("#askGrid tbody tr").First.PressAsync("Enter");
        await Expect(s.Page.Locator("#askDetail")).ToContainTextAsync("営業時間の質問です");
        await Expect(s.Page.Locator("#askDetail .ask-pct")).ToHaveTextAsync(new Regex("^(はい|いいえ) \\d+%$"));
        await s.Page.Locator("#askDetail [data-act=next]").ClickAsync();
        await Expect(s.Page.Locator("#askDetail h2")).ToHaveTextAsync("2 件目");
        await s.Page.Keyboard.PressAsync("Escape");
        await Expect(s.Page.Locator("#askDetail")).ToBeHiddenAsync();

        await s.Page.Locator("[data-act=spot]").ClickAsync();
        for (var i = 1; i <= 5; i++)
        {
            await Expect(s.Page.Locator(".ask-spot")).ToContainTextAsync($"5 件中 {i} 件目");
            await s.Page.Locator(".ask-spot [data-act=right]").ClickAsync();
        }
        await Expect(s.Page.Locator("[data-spot=result]")).ToContainTextAsync("5 件中 5 件合っていました");

        var download = await s.Page.RunAndWaitForDownloadAsync(() => s.Page.Locator("[data-act=excel]").ClickAsync());
        Assert.EndsWith(".xlsx", download.SuggestedFilename);

        // Saved: the work is in the recent list and reopens with its answers.
        await s.Page.Locator("[data-act=another]").ClickAsync();
        await s.Page.Locator(".ask-recent-open").ClickAsync();
        await Expect(s.Page.Locator(".ask-band b")).ToHaveTextAsync("30 件中 30 件が回答済み");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ColumnsAreTickedInTheHeadings_AndNothingIsSentWhenTheBarSaidSomethingElse()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var sent = await MockBehindLiveAsync(s);
        await PasteAsync(s, List);
        await AskAsync(s, "解約を考えていそうですか?", 1);
        var bar = s.Page.Locator("#askRun .ask-send");
        var run = s.Page.Locator("[data-act=run]");
        var boxes = s.Page.Locator("#askGrid thead [data-send-col]");
        var name = s.Page.Locator("#askGrid thead [data-send-col='氏名']");

        // Ticked but not started: said in the bar, not saved yet.
        await name.CheckAsync();
        await Expect(bar.Locator(".ask-warn")).ToContainTextAsync("個人情報かもしれない列も送ります: 氏名");
        Assert.Contains("nothing has gone with them yet", await s.EvalAsync<string>("askChatContext()"));
        for (var i = 0; i < await boxes.CountAsync(); i++) await boxes.Nth(i).UncheckAsync();
        await Expect(run).ToBeDisabledAsync();
        await Expect(bar).ToContainTextAsync("列を 1 つ以上選んでください");
        await boxes.Last.CheckAsync();
        await Expect(run).ToBeEnabledAsync();
        Assert.Empty(sent);

        // The destination changed after the bar was drawn: it is shown again first.
        await s.EvalAsync<bool>("(state.providerSettings = { ...state.providerSettings, provider: 'openai' }, true)");
        await run.ClickAsync();
        await Expect(s.Page.Locator("#askRun")).ToContainTextAsync("まだ送っていません");
        await Expect(bar).ToContainTextAsync("OpenAI");
        Assert.Empty(sent);
        await run.ClickAsync();
        await Expect(s.Page.Locator(".ask-band b")).ToHaveTextAsync("30 件中 20 件が回答済み");
        Assert.Single(sent);

        // Other columns make the answers old, so all rows are counted again, starting with 20.
        await boxes.First.CheckAsync();
        await Expect(bar).ToContainTextAsync("今の答えを消して聞き直します");
        await Expect(run).ToHaveTextAsync("まず 20 件ためす");
        await run.ClickAsync();
        await Expect(s.Page.Locator(".ask-band b")).ToHaveTextAsync("30 件中 20 件が回答済み");
        await Expect(run).ToHaveTextAsync("残り 10 件に質問する");
        Assert.Equal(2, sent.Count);
        Assert.Contains("\"limit\":20", sent[1]);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ChangingAQuestionEmptiesOnlyItsColumn_AndItCanBeSavedToUseEveryTime()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await MockBehindLiveAsync(s);
        await PasteAsync(s, "番号,声\n1,解約したいです\n2,営業時間の質問です\n");
        await AskAsync(s, "解約しそうですか?", 1);
        await AskAsync(s, "苦情ですか?", 2);
        await s.Page.Locator("[data-act=run]").ClickAsync();
        await Expect(s.Page.Locator(".ask-done")).ToBeVisibleAsync();

        var head = s.Page.Locator("#askGrid thead th.ask-q").Nth(1);
        await head.Locator("[data-act=edit]").ClickAsync();
        await s.Page.Locator(".ask-edit select").SelectOptionAsync("choice");
        await Expect(s.Page.Locator("#confirmModalOkBtn")).ToBeDisabledAsync();
        await s.Page.Locator(".ask-edit-line input[data-part=value]").Nth(0).FillAsync("料金");
        await s.Page.Locator(".ask-edit-line input[data-part=value]").Nth(1).FillAsync("その他・分からない");
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        await Expect(s.Page.Locator("#askGrid td.ask-a .ask-none")).ToHaveCountAsync(2);
        await Expect(s.Page.Locator("#askGrid td.ask-a .ask-chip")).ToHaveCountAsync(2);
        await Expect(s.Page.Locator("[data-act=run]")).ToHaveTextAsync("残り 2 件に質問する");

        await s.Page.Locator("[data-act=every]").ClickAsync();
        await s.Page.Locator("#askEveryName").FillAsync("声の確認");
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        await Expect(s.Page.Locator(".ask-note.is-ok")).ToContainTextAsync("inbox/声の確認");
        await s.Page.Locator("[data-act=useIt]").ClickAsync();
        await Expect(s.Page.Locator("#pipeUse")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("[data-use=run]").First).ToBeEnabledAsync();
        Assert.True(File.Exists(Path.Combine(s.PipelinesDir, "ask", "声の確認.pipeline.json")));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task AddedQuestionsAreEditedInATable_AndRemovedFromTheirHeading()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await MockBehindLiveAsync(s);
        await PasteAsync(s, "番号,声\n1,解約したいです\n2,営業時間の質問です\n");
        await Expect(s.Page.Locator("#askAdded")).ToBeHiddenAsync();
        await AskAsync(s, "解約しそうですか?", 1);
        await AskAsync(s, "何の話? (料金・解約)", 2);
        await s.Page.Locator("[data-act=run]").ClickAsync();
        await Expect(s.Page.Locator(".ask-done")).ToBeVisibleAsync();

        ILocator Added(string part, int row = 0) => s.Page.Locator($"#askAddedRows [data-i='{row}'] [data-part={part}]");
        await s.Page.Locator("#askAdded > summary").ClickAsync();
        await Expect(Added("question")).ToHaveValueAsync("解約しそうですか?");
        await Expect(s.Page.Locator("#askAddedRows .ask-added-kind")).ToContainTextAsync("料金・解約");

        // The next field keeps the focus and what is typed while the first one is being saved.
        await Added("whenTrue").FillAsync("やめる意思が書かれている");
        await s.Page.Keyboard.PressAsync("Tab");
        await s.Page.Keyboard.TypeAsync("質問");
        await Expect(s.Page.Locator("#askGrid td.ask-a .ask-none")).ToHaveCountAsync(2);
        await s.Page.Keyboard.TypeAsync("だけ");
        await Expect(Added("whenFalse")).ToHaveValueAsync("質問だけ");
        await Expect(Added("whenFalse")).ToBeFocusedAsync();

        // Pressing the start button right from a field saves it first and still starts.
        await s.Page.Locator("[data-act=run]").ClickAsync();
        await Expect(s.Page.Locator(".ask-done")).ToBeVisibleAsync();
        var context = await s.EvalAsync<string>("askChatContext()");
        Assert.Contains("やめる意思が書かれている", context);
        Assert.Contains("質問だけ", context);

        await Added("question").FillAsync("");
        await s.Page.Keyboard.PressAsync("Tab");
        await Expect(Added("question")).ToHaveValueAsync("解約しそうですか?");

        await s.Page.Locator("#askGrid thead [data-act=remove]").First.ClickAsync();
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        await Expect(s.Page.Locator("#askGrid thead .ask-q-name")).ToHaveCountAsync(1);
        await Expect(s.Page.Locator("#askAddedRows .item-row")).ToHaveCountAsync(1);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task TheChatCanAddQuestions_AndNeverGetsPersonalValues()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await PasteAsync(s, List);
        Assert.True(await s.EvalAsync<bool>(
            "questionTakers.ask([{ name: 'topic', kind: 'choice', instructions: '何の話?', options: [{ value: '料金' }, { value: 'その他' }] }], '')"));
        await Expect(s.Page.Locator("#askGrid thead th.ask-q")).ToContainTextAsync("何の話?");
        await s.Page.Locator("#askGrid tbody tr").First.ClickAsync();
        var context = await s.EvalAsync<string>("askChatContext()");
        Assert.Contains("営業時間の質問です", context);
        Assert.DoesNotContain("佐藤1", context);
        Assert.Contains("\"name\":\"topic\"", context);

        // The same name replaces the column.
        await s.EvalAsync<bool>("questionTakers.ask([{ name: 'topic', kind: 'boolean', instructions: '料金の話?' }], '')");
        await Expect(s.Page.Locator("#askGrid thead th.ask-q")).ToHaveCountAsync(1);
        await Expect(s.Page.Locator("#askGrid thead th.ask-q")).ToContainTextAsync("料金の話?");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task AWorkbookIsAListUntilReadAsADocument_AndSeveralAreDocuments()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await MockBehindLiveAsync(s);
        static FilePayload Book(string name) => new()
        {
            Name = name, MimeType = "application/octet-stream",
            Buffer = Decision.Core.Engine.SimpleXlsxExporter.ExportTable("機能概要", ["項目", "内容"], [["目的", "受注を取り込む"], ["排他制御", "行ロックする"]])
        };
        async Task PickAsync(params FilePayload[] files)
        {
            await s.OpenAsync("#/ask");
            var chooser = await s.Page.RunAndWaitForFileChooserAsync(() => s.Page.Locator("[data-act=pick]").ClickAsync());
            await chooser.SetFilesAsync(files);
        }

        await PickAsync(Book("設計書.xlsx"));
        await Expect(s.Page.Locator(".ask-name")).ToContainTextAsync("2 件");
        await AskAsync(s, "排他制御の方法が書かれていますか?", 1);
        await s.Page.Locator("#askReadAs").SelectOptionAsync("document");
        await s.Page.Locator(".ask-sheet button").ClickAsync();
        await Expect(s.Page.Locator(".ask-name")).ToContainTextAsync("文書 1 件");
        await Expect(s.Page.Locator("#askGrid .ask-matrix tbody tr")).ToHaveCountAsync(1); // The question stayed.
        Assert.Contains("one document", await s.EvalAsync<string>("window.askChatContext()"));
        await s.Page.Locator("#askReadAs").SelectOptionAsync("list");
        await s.Page.Locator(".ask-sheet button").ClickAsync();
        await Expect(s.Page.Locator(".ask-name")).ToContainTextAsync("設計書.xlsx 2 件");

        await PickAsync(Book("a.xlsx"), Book("b.xlsm"));
        await Expect(s.Page.Locator(".ask-name")).ToContainTextAsync("文書 2 件");
        await Expect(s.Page.Locator("#askReadAs")).ToHaveCountAsync(0);
        await AskAsync(s, "排他制御の方法が書かれていますか?", 1);
        await s.Page.Locator("[data-act=run]").ClickAsync();
        await Expect(s.Page.Locator("#askGrid .ask-matrix .ask-cell")).ToHaveCountAsync(2);
        await Expect(s.Page.Locator(".ask-band b")).ToContainTextAsync("2 件が回答済み");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task AFileThatCannotBeReadIsExplained_AndTheScreenFitsAPhoneInTheDark()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 390, viewportHeight: 780);
        s.AllowProblem("http 400|status of 400");
        await MockBehindLiveAsync(s);
        await s.OpenAsync("#/ask");
        await s.Page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        var chooser = await s.Page.RunAndWaitForFileChooserAsync(() => s.Page.Locator("[data-act=pick]").ClickAsync());
        await chooser.SetFilesAsync(new FilePayload { Name = "photo.bin", MimeType = "application/octet-stream", Buffer = [1, 2, 3] });
        // The failure stays where the file was dropped, with the reason and a way to try again.
        await Expect(s.Page.Locator(".ask-failed")).ToContainTextAsync("「photo.bin」を開けませんでした。");
        await Expect(s.Page.Locator(".ask-failed")).ToContainTextAsync("この種類のファイルは読めません");
        await Expect(s.Page.Locator(".ask-failed [data-act=retryOpen]")).ToBeVisibleAsync();

        await PasteAsync(s, List);
        await AskAsync(s, "解約を考えていそうですか?", 1);
        await s.Page.Locator("[data-act=run]").ClickAsync();
        await Expect(s.Page.Locator(".ask-band b")).ToContainTextAsync("20 件が回答済み");
        await s.Page.Locator("#askGrid tbody tr").First.ClickAsync();
        await Expect(s.Page.Locator("#askDetail")).ToBeVisibleAsync();
        Assert.True(await s.EvalAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth && document.querySelector('.workspace').scrollWidth <= document.querySelector('.workspace').clientWidth"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task VoiceSampleAndWrittenOptions_CreateCategoriesAndLevelsImmediately_AndWarnOnChecklistAsDocument()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await MockBehindLiveAsync(s);
        var drafts = 0;
        s.Page.Request += (_, r) => { if (r.Url.Contains("/api/ask/draft")) drafts++; };

        // Home's customer-voice sample opens immediately with Yes/No, Categories and Levels — zero draft calls.
        await s.OpenAsync("#/home");
        await s.Page.Locator("#homeWorkSampleList [data-id=voice]").ClickAsync();
        var heads = s.Page.Locator("#askGrid thead th.ask-q");
        await Expect(heads).ToHaveCountAsync(3);
        await Expect(heads.Nth(0)).ToContainTextAsync("はい / いいえ");
        await Expect(heads.Nth(1)).ToContainTextAsync("分類");
        await Expect(heads.Nth(2)).ToContainTextAsync("段階");
        await Expect(s.Page.Locator("#askJudgeBtn")).ToContainTextAsync("GitHub Copilot");
        await Expect(s.Page.Locator("#askRun")).ToContainTextAsync("判定 AI");
        Assert.Equal(0, drafts);

        // Opening a question-list .txt as a target document warns the user instead of showing two big forms.
        await s.OpenAsync("#/ask");
        var chooser = await s.Page.RunAndWaitForFileChooserAsync(() => s.Page.Locator("[data-act=pick]").ClickAsync());
        await chooser.SetFilesAsync(new FilePayload
        {
            Name = "観点の一覧.txt", MimeType = "text/plain",
            Buffer = System.Text.Encoding.UTF8.GetBytes("期間: 開始日と終了日はありますか?\n秘密保持: 条項はありますか?\n解約: 予告期間がありますか?")
        });
        await Expect(s.Page.Locator("#askInfoNotice")).ToContainTextAsync("質問の一覧のように見えます");
        await Expect(s.Page.Locator("#askChecklist")).Not.ToHaveAttributeAsync("open", "");

        // Written "(A・B・C)" becomes a Categories column; an open-ended category question without an LLM opens the option modal.
        await PasteAsync(s, List);
        await AskAsync(s, "何についての話ですか? (料金・接客・品質)", 1);
        await Expect(s.Page.Locator("#askGrid thead th.ask-q").First).ToContainTextAsync("分類");

        await s.Page.Locator("#askQuestion").FillAsync("主に何についての話ですか?");
        await s.Page.Locator("#askQuestion").PressAsync("Enter");
        await Expect(s.Page.Locator("#confirmModal")).ToBeVisibleAsync();
        await s.Page.Locator(".ask-edit-line input[data-part=value]").Nth(0).FillAsync("料金");
        await s.Page.Locator(".ask-edit-line input[data-part=value]").Nth(1).FillAsync("営業時間");
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        await Expect(s.Page.Locator("#askGrid thead th.ask-q")).ToHaveCountAsync(2);
        await Expect(s.Page.Locator("#askGrid thead th.ask-q").Nth(1)).ToContainTextAsync("分類");
        await s.AssertNoProblemsAsync();
    }

    [Fact]
    public async Task AVagueQuestionAsksWhatCountsAsYes_AndKeepsWhatIsTyped()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await MockBehindLiveAsync(s);
        await PasteAsync(s, List);
        var vague = s.Page.Locator("#askVague");
        await Expect(vague).ToBeHiddenAsync();

        await AskAsync(s, "対応は適切ですか?", 1);
        await Expect(vague).ToContainTextAsync("対応は適切ですか? の「適切」");
        await vague.Locator("[data-field=whenTrue]").FillAsync("その日のうちに返事をしている");

        // Another question arrives while the user is writing: the words stay.
        await AskAsync(s, "説明は十分ですか?", 2);
        await Expect(vague.Locator("details")).ToHaveCountAsync(2);
        await Expect(vague.Locator("[data-field=whenTrue]").First).ToHaveValueAsync("その日のうちに返事をしている");

        await vague.Locator("summary").Nth(1).ClickAsync();
        await vague.Locator("[data-act=asIs]").Nth(1).ClickAsync();
        await Expect(vague.Locator("details")).ToHaveCountAsync(1);
        await Expect(vague.Locator("[data-field=whenTrue]")).ToHaveValueAsync("その日のうちに返事をしている");
        Assert.Contains("questions without a standard", await s.EvalAsync<string>("askChatContext()"));

        await vague.Locator("button[type=submit]").ClickAsync();
        await Expect(vague).ToBeHiddenAsync();
        Assert.Contains("その日のうちに返事をしている", await s.EvalAsync<string>("askChatContext()"));
        Assert.DoesNotContain("questions without a standard", await s.EvalAsync<string>("askChatContext()"));
        await s.AssertNoProblemsAsync();
    }

    [Fact]
    public async Task ALongDocumentIsOneRow_AndACellShowsWhatEachPartSaid()
    {
        await using var s = await AppSession.StartAsync(fixture);
        const string parts = """[{"start":0,"length":60000,"kind":"boolean","probability":0.02,"confidence":0.98},{"start":58000,"length":42000,"kind":"boolean","probability":0.97,"confidence":0.97}]""";
        await s.Page.RouteAsync(new Regex("/api/ask/[^/]+/run-stream$"), route => route.FulfillAsync(new()
        {
            ContentType = "application/x-ndjson",
            Body = $$"""
                {"type":"row","data":{"row":0,"answers":{"q1":{"kind":"boolean","probability":0.97,"confidence":0.97,"unsure":false,"decidedBy":1,"parts":{{parts}} },"q2":{"kind":"boolean","probability":0.97,"confidence":0.97,"mixed":true,"unsure":true,"decidedBy":1,"parts":{{parts}} } } } }
                {"type":"done","data":{"counts":{"answered":1,"failed":0},"stopped":false,"elapsedMs":100} }

                """
        }));
        await s.OpenAsync("#/ask");
        var chooser = await s.Page.RunAndWaitForFileChooserAsync(() => s.Page.Locator("[data-act=pick]").ClickAsync());
        var text = string.Concat(Enumerable.Repeat(new string('あ', 99) + "\n", 580)) + "=== エラー処理 ===\n" + string.Concat(Enumerable.Repeat(new string('い', 99) + "\n", 420));
        await chooser.SetFilesAsync(new FilePayload { Name = "設計書.txt", MimeType = "text/plain", Buffer = System.Text.Encoding.UTF8.GetBytes(text) });
        await s.Page.Locator("#askChecklist summary").ClickAsync();
        await Field(s, 0, "label").FillAsync("エラー処理");
        await Field(s, 0, "question").FillAsync("エラー処理が書かれていますか?");
        await Field(s, 0, "whenTrue").FillAsync("条件と対処がある");
        await Field(s, 0, "question").PressAsync("Enter"); // Down a row, as in a spreadsheet.
        await s.Page.Keyboard.TypeAsync("すべての項目に桁数がありますか?");
        await Field(s, 2, "label").FillAsync("質問なし");
        await Expect(Field(s, 3, "question")).ToBeVisibleAsync(); // Always an empty row to go on with.
        await Expect(s.Page.Locator("#askListOver")).ToContainTextAsync("質問が空の行");
        await Field(s, 1, "label").FillAsync("桁数");
        await Expect(s.Page.Locator("[data-act=addList]")).ToHaveTextAsync("この 2 個を入れる");
        await s.Page.Locator("[data-act=addList]").ClickAsync();
        await Expect(s.Page.Locator("#askGrid .ask-cell")).ToHaveCountAsync(2);
        await s.Page.Locator("[data-act=run]").ClickAsync();

        var cells = s.Page.Locator("#askGrid .ask-cell");
        await Expect(s.Page.Locator("#askGrid tbody tr")).ToHaveCountAsync(1);
        await Expect(cells.Nth(0)).ToHaveTextAsync("○");
        await Expect(cells.Nth(1)).ToContainTextAsync("？");
        await Expect(s.Page.Locator("#askGrid .ask-row-counts")).ToContainTextAsync("2 分割");
        await Expect(s.Page.Locator("#askGrid .ask-row-counts")).ToHaveAttributeAsync("title", "2 つに分けて判定");
        await Expect(s.Page.Locator("#askGrid .ask-partly")).ToHaveCountAsync(0);

        await cells.Nth(0).ClickAsync();
        var part = s.Page.Locator(".ask-parts li");
        await Expect(part).ToHaveCountAsync(2);
        await Expect(part.Nth(0)).ToContainTextAsync("この部分にはなし");
        await Expect(s.Page.Locator(".ask-parts .ask-hint")).ToContainTextAsync("2 番目の部分で見つかったので、書類全体の答えは「はい」です");
        await Expect(s.Page.Locator("#askDetail .ask-standard")).ToContainTextAsync("条件と対処がある");
        await Expect(part.Nth(1)).ToContainTextAsync("この答えを採用");
        await Expect(part.Nth(1)).ToContainTextAsync("エラー処理");
        await part.Nth(1).Locator("button").ClickAsync();
        Assert.True(await s.EvalAsync<bool>("document.getElementById('askDetail').scrollTop > 500"));
        Assert.Contains("judged in parts", await s.EvalAsync<string>("askChatContext()"));

        await cells.Nth(1).ClickAsync();
        await Expect(s.Page.Locator(".ask-parts .ask-warn")).ToContainTextAsync("部分によって答えが違い");
        await Expect(s.Page.Locator("#askDetail .ask-answer")).ToContainTextAsync("確認が必要です");
        await s.AssertNoProblemsAsync();
    }

    [Fact]
    public async Task WhatWasNotReadIsSaid_AndNotThereIsLeftToTheUser()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.Page.RouteAsync(new Regex("/api/ask/[^/]+/run-stream$"), route => route.FulfillAsync(new()
        {
            ContentType = "application/x-ndjson",
            Body = """
                {"type":"row","data":{"row":0,"answers":{"q1":{"kind":"boolean","probability":0.02,"confidence":0.98,"cutAt":640000,"unread":true,"unsure":true}}}}
                {"type":"done","data":{"counts":{"answered":1,"failed":0},"stopped":false,"elapsedMs":100}}

                """
        }));
        await s.OpenAsync("#/ask");
        var chooser = await s.Page.RunAndWaitForFileChooserAsync(() => s.Page.Locator("[data-act=pick]").ClickAsync());
        await chooser.SetFilesAsync(new FilePayload { Name = "設計書.txt", MimeType = "text/plain", Buffer = System.Text.Encoding.UTF8.GetBytes(new string('あ', 650_000)) });
        await s.Page.Locator("#askChecklist summary").ClickAsync();
        await Field(s, 0, "question").FillAsync("秘密保持の条項がありますか?");
        await s.Page.Locator("[data-act=addList]").ClickAsync();
        await s.Page.Locator("[data-act=run]").ClickAsync();
        var cell = s.Page.Locator("#askGrid .ask-cell");
        await Expect(cell).ToHaveTextAsync("？");
        await Expect(s.Page.Locator("#askGrid .ask-partly")).ToContainTextAsync("先頭の 640,000 文字だけ");
        await cell.ClickAsync();
        await Expect(s.Page.Locator("#askDetail")).ToContainTextAsync("読んでいない部分に書いてあるかもしれない");
        await s.AssertNoProblemsAsync();
    }
}
