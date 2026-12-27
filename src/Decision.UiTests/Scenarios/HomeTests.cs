using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>
/// Home: putting files down for "Ask in bulk", and from a goal to a saved pipeline and a small trial. The AI's replies are canned here.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class HomeTests(BrowserFixture fixture)
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static object Ask(string id, string question, object plan, params object[] options) =>
        new { type = "proposal", proposalKind = "question", toolId = id, text = question, question = new { question, options, plan } };

    /// <summary>Answers each chat message with the next reply and returns the request bodies.</summary>
    private static async Task<List<string>> CannedAiAsync(AppSession s, params object[][] replies)
    {
        var sent = new List<string>();
        await s.Page.RouteAsync("**/api/chat/backends", r => r.FulfillAsync(new()
        {
            ContentType = "application/json", Body = """[{"id":"mock","name":"Mock","available":true,"allowCustomModel":true}]"""
        }));
        await s.Page.RouteAsync("**/api/chat/send", async r =>
        {
            sent.Add(r.Request.PostData ?? "");
            var events = replies[sent.Count - 1].Prepend(new { type = "chat", chatId = "c1" }).Append(new { type = "done", ok = true });
            await r.FulfillAsync(new() { ContentType = "text/event-stream", Body = string.Concat(events.Select(e => $"data: {JsonSerializer.Serialize(e, Json)}\n\n")) });
        });
        return sent;
    }

    private static Task DropAsync(AppSession s, string selector, string name) => s.Page.EvaluateAsync(
        """
        ([selector, name]) => {
          const data = new DataTransfer();
          data.items.add(new File(['請求元: テスト商店\n請求金額: 1,000円'], name));
          const missed = [];
          for (const t of ['dragover', 'drop']) {
            const e = new DragEvent(t, { bubbles: true, cancelable: true, dataTransfer: data });
            if (document.querySelector(selector).dispatchEvent(e)) missed.push(t);
          }
          if (missed.length) throw new Error('The browser would open the file: ' + missed);
        }
        """, new object[] { selector, name });

    private static Task OpenConsultAsync(AppSession s) => s.Page.Locator("#homeConsultBtn").ClickAsync();

    /// <summary>Stands in for the "Ask in bulk" screen and keeps what Home handed to it.</summary>
    private static Task CatchHandOverAsync(AppSession s) => s.Page.EvaluateAsync(
        """
        () => { window.openAskView = () => {
          const x = handOver.take('ask');
          if (x) window.handed = JSON.stringify({ files: (x.files || []).map(f => f.name), text: x.text || '', sample: x.sample || '', questions: x.questions });
        }; }
        """);

    private static async Task<JsonElement> HandedAsync(AppSession s)
    {
        await s.Page.WaitForFunctionAsync("() => window.handed");
        var handed = JsonDocument.Parse(await s.EvalAsync<string>("window.handed")).RootElement.Clone();
        await s.Page.EvaluateAsync("() => { window.handed = ''; }");
        return handed;
    }

    private static string[] Strings(JsonElement value) => value.EnumerateArray().Select(v => v.GetString()!).ToArray();

    [UiFact]
    public async Task ConditionsAreWrittenInTheirOwnFields_AndTheItemsArriveAsWritten()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var drafts = 0;
        await s.Page.RouteAsync("**/api/ask/draft", async route => { drafts++; await route.AbortAsync(); });
        await s.OpenAsync("#/home");
        await DropAsync(s, "#homeDrop", "a.txt");
        await DropAsync(s, "#homeDrop", "b.txt");
        ILocator Field(int row, string part) => s.Page.Locator($"#homeItems [data-i='{row}'] [data-part={part}]");

        // What is written moves into the fields and back.
        await s.Page.Locator("#homeQuestions").FillAsync("賠償: 十分ですか? (はい: 上限なし、いいえ: 1 か月分)\n日本法ですか?");
        await s.Page.Locator("#homeItemsBtn").ClickAsync();
        await Expect(Field(0, "whenTrue")).ToHaveValueAsync("上限なし");
        await Expect(Field(1, "question")).ToHaveValueAsync("日本法ですか?");
        await Expect(s.Page.Locator("#homeQuestions")).ToBeHiddenAsync();
        await s.Page.Locator("#homeItemsBtn").ClickAsync();
        await Expect(s.Page.Locator("#homeQuestions")).ToHaveValueAsync("賠償: 十分ですか? (はい: 上限なし、いいえ: 1 か月分)\n日本法ですか?");

        // A pasted list with conditions opens the table by itself.
        await s.Page.Locator("#homeQuestions").FillAsync("");
        await s.Page.EvaluateAsync("""
            () => {
              const el = document.getElementById('homeQuestions'), data = new DataTransfer();
              const text = '賠償: 十分ですか? (はい: 上限なし、いいえ: 1 か月分)\n日本法ですか?';
              data.setData('text/plain', text);
              el.dispatchEvent(new ClipboardEvent('paste', { bubbles: true, cancelable: true, clipboardData: data }));
              el.value = text;
            }
            """);
        await Expect(s.Page.Locator("#homeItems")).ToBeVisibleAsync();
        await Expect(Field(0, "whenFalse")).ToHaveValueAsync("1 か月分");
        await Field(2, "whenTrue").FillAsync("条件だけ");
        Assert.Contains("上限なし", await s.EvalAsync<string>("homeChatContext()"));
        await s.Page.Locator("[data-home=ask]").ClickAsync();
        await Expect(s.Page.Locator("#homeDropError")).ToContainTextAsync("質問が空の行");
        await Field(2, "question").FillAsync("通知の期限がありますか?");
        await s.Page.Locator("[data-home=ask]").ClickAsync();

        await Expect(s.Page.Locator("#askGrid thead th.ask-q")).ToHaveCountAsync(3);
        await Expect(s.Page.Locator("#askGrid thead th.ask-q").First).ToContainTextAsync("賠償");
        await Expect(s.Page.Locator("#askChecklist")).Not.ToHaveAttributeAsync("open", "");
        Assert.Contains("\"whenTrue\":\"上限なし\"", await s.EvalAsync<string>("askChatContext()"));
        Assert.Equal(0, drafts);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task DroppedFiles_WaitForQuestions_AndAreHandedToAskInBulk()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync("#/home");
        await CatchHandOverAsync(s);
        await DropAsync(s, "#homeDrop", "a.csv");
        await DropAsync(s, "#homeDrop", "b.txt");
        await Expect(s.Page.Locator("#homeFiles li")).ToHaveCountAsync(2);
        await Expect(s.Page.Locator("#homeFileCount")).ToContainTextAsync("2 個のファイル · 合計 ");
        await Expect(s.Page.Locator("#homeFiles")).ToBeHiddenAsync();
        await s.Page.Locator("#homeFileCount").ClickAsync();
        await Expect(s.Page.Locator("#homeFiles")).ToBeVisibleAsync();
        Assert.Equal("#/home", await s.EvalAsync<string>("location.hash"));

        await s.Page.GetByRole(AriaRole.Button, new() { Name = "b.txt を外す" }).ClickAsync();
        await Expect(s.Page.Locator("#homeFiles li")).ToHaveCountAsync(1);
        await Expect(s.Page.Locator("#homeFiles li")).ToBeVisibleAsync(); // A single file needs no folding.
        await Expect(s.Page.Locator("#homeFileCount")).ToBeHiddenAsync();
        await s.Page.Locator("#homeQuestions").FillAsync("解約しそうですか?\n\n");
        await s.Page.Locator("[data-home=ex-question]").First.ClickAsync();
        await s.Page.Locator("[data-home=ex-question]").First.ClickAsync();
        await Expect(s.Page.Locator("#homeQuestions")).ToHaveValueAsync("解約しそうですか?\n急いで返事が必要ですか?");
        var context = await s.EvalAsync<string>("homeChatContext()");
        Assert.Contains("drop box", context);
        Assert.Contains("a.csv", context);
        Assert.DoesNotContain("テスト商店", context);

        await s.Page.Locator("[data-home=ask]").ClickAsync();
        var handed = await HandedAsync(s);
        Assert.Equal(["a.csv"], Strings(handed.GetProperty("files")));
        Assert.Equal(["解約しそうですか?", "急いで返事が必要ですか?"], Strings(handed.GetProperty("questions")));
        Assert.Equal("#/ask", await s.EvalAsync<string>("location.hash"));

        await s.Page.Locator("#homeNavBtn").ClickAsync();
        await Expect(s.Page.Locator("#homeDropEmpty")).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task PastedText_CanBeAskedAbout_AndMistakesAreExplained()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync("#/home");
        await CatchHandOverAsync(s);
        var error = s.Page.Locator("#homeDropError");

        await s.Page.Locator("[data-home=paste]").ClickAsync();
        await s.Page.Locator("[data-home=ask]").ClickAsync();
        await Expect(error).ToHaveTextAsync("文章を貼り付けるか、ファイルを選んでください。");
        await s.Page.Locator("#homePaste").FillAsync("返事がありません");
        await DropAsync(s, "#homeDrop", "a.csv");
        await Expect(error).ToContainTextAsync("一緒には渡せません");
        await Expect(s.Page.Locator("#homeFiles li")).ToHaveCountAsync(0);
        await s.Page.Locator("[data-home=clear]").ClickAsync();
        await Expect(s.Page.Locator("#homeDropEmpty")).ToBeVisibleAsync();
        await Expect(error).ToBeHiddenAsync();

        // Ctrl+V with the focus nowhere in particular.
        await s.Page.EvaluateAsync(
            """
            () => {
              const data = new DataTransfer();
              data.setData('text/plain', '1 件目\n2 件目');
              document.body.dispatchEvent(new ClipboardEvent('paste', { bubbles: true, cancelable: true, clipboardData: data }));
            }
            """);
        await Expect(s.Page.Locator("#homePaste")).ToHaveValueAsync("1 件目\n2 件目");
        await s.Page.Locator("[data-home=ask]").ClickAsync();
        var handed = await HandedAsync(s);
        Assert.Equal("1 件目\n2 件目", handed.GetProperty("text").GetString());
        Assert.Empty(Strings(handed.GetProperty("questions")));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task SampleLists_OpenAskInBulk_AndTheContractsAppearOnlyWithTheirFiles()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var contracts = Path.Combine(s.Root, "samples", "contracts");
        if (Directory.Exists(contracts)) Directory.Delete(contracts, recursive: true);
        var started = false;
        s.Page.Request += (_, r) => started |= r.Url.Contains("/run") || r.Url.Contains("/chat/send");

        await s.OpenAsync("#/home");
        var cards = s.Page.Locator("#homeWorkSampleList .home-example");
        await Expect(cards).ToHaveCountAsync(2);
        await Expect(s.Page.Locator("#homeWorkSamples")).ToBeInViewportAsync(new() { Ratio = 1 });

        await CatchHandOverAsync(s);
        await cards.First.ClickAsync();
        var handed = await HandedAsync(s);
        Assert.Equal("samples/customer-voice/inbox/customer-voices.csv", handed.GetProperty("sample").GetString());
        Assert.Equal(3, Strings(handed.GetProperty("questions")).Length);
        Assert.Contains("解約", Strings(handed.GetProperty("questions"))[0]);

        Directory.CreateDirectory(Path.Combine(contracts, "inbox"));
        await File.WriteAllTextAsync(Path.Combine(contracts, "inbox", "c01.docx"), "x");
        await File.WriteAllTextAsync(Path.Combine(contracts, "checklist.txt"), "x");
        await s.Page.Locator("#homeNavBtn").ClickAsync();
        await Expect(cards).ToHaveCountAsync(3);
        await cards.Nth(2).ClickAsync();
        Assert.Equal(12, Strings((await HandedAsync(s)).GetProperty("questions")).Length);
        Assert.False(started);

        // The cards and example questions are drawn by script, so they must follow a change of language.
        await s.Page.Locator("#homeNavBtn").ClickAsync();
        await s.Page.EvaluateAsync("() => setLanguage('en')");
        await Expect(cards.First).ToContainTextAsync("1,000 customer comments");
        await Expect(s.Page.Locator("[data-home=ex-question]").First).ToHaveTextAsync("Does it need a reply soon?");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task RecentWorkOfAskInBulk_IsListedAboveTheSamples()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.Page.RouteAsync("**/api/ask", r => r.FulfillAsync(new()
        {
            ContentType = "application/json",
            Body = """{"items":[{"id":"20261201-100000-abcdef","name":"<b>声</b>.csv","kind":"table","count":1000,"questions":2,"updatedAt":"2026-12-01T10:00:00+09:00"}]}"""
        }));
        await s.OpenAsync("#/home");
        var row = s.Page.Locator("[data-home=ask-recent]");
        await Expect(row).ToContainTextAsync("<b>声</b>.csv");
        await Expect(row).ToContainTextAsync("1,000 件に 2 個の質問");
        await Expect(s.Page.Locator("#homeRecentHint")).ToBeHiddenAsync(); // Files cannot be dropped on these.
        await Expect(s.Page.Locator("#homeWorkSamples")).ToBeVisibleAsync(); // Loaded on its own; hidden, it has no place.
        Assert.True(await s.EvalAsync<bool>("document.getElementById('homeRecent').getBoundingClientRect().bottom <= document.getElementById('homeWorkSamples').getBoundingClientRect().top"));
        await s.AssertNoProblemsAsync();
        await row.ClickAsync(); // This work exists only in the made-up list, so what opens is not looked at.
        await s.Page.WaitForFunctionAsync("() => state.view === 'ask'");
    }

    [UiFact]
    public async Task SampleLists_FoldIntoOneLine_OnceThreeThingsAreListed()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var items = Enumerable.Range(1, 3).Select(i => new { id = $"2026120{i}-100000-abcdef", name = $"声{i}.csv", kind = "table", count = 10, questions = 1, updatedAt = $"2026-12-0{i}T10:00:00+09:00" });
        await s.Page.RouteAsync("**/api/ask", r => r.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(new { items }) }));
        await s.OpenAsync("#/home");
        await Expect(s.Page.Locator(".home-row")).ToHaveCountAsync(3);
        var fold = s.Page.Locator("#homeWorkFold");
        await Expect(fold).ToHaveAttributeAsync("aria-expanded", "false");
        await Expect(s.Page.Locator("#homeWorkSampleList")).ToBeHiddenAsync();
        await fold.ClickAsync();
        await Expect(fold).ToHaveAttributeAsync("aria-expanded", "true");
        await Expect(s.Page.Locator("#homeWorkSampleList .home-example").First).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task RecentPipelines_TakeDroppedFiles_AndCanBePinned()
    {
        const string invoice = "Sample/invoice-risk-batch", expense = "Sample/expense-claim-batch";
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        var runs = new[] { invoice, expense }.Select(k => new { runId = "r-" + k, pipelineKey = k, pipelineName = k, timestamp = "2026-12-01T10:00:00+09:00", mode = "live", processedCount = 2, totalRecords = 2 });
        await s.Page.RouteAsync("**/api/pipeline-runs?limit=50", r => r.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(runs) }));
        var started = false;
        s.Page.Request += (_, r) => started |= r.Url.Contains("/pipelines/run") || r.Url.Contains("/pipelines/preprocess");

        await s.OpenAsync("#/home");
        await Expect(s.Page.Locator(".home-row")).ToHaveCountAsync(2);
        await s.Page.Locator($"[data-home=pin][data-key='{expense}']").ClickAsync();
        await Expect(s.Page.Locator(".home-row").First).ToHaveAttributeAsync("data-key", expense);
        await s.OpenAsync("#/home");
        await Expect(s.Page.Locator(".home-row").First).ToHaveAttributeAsync("data-key", expense);

        // A near miss stays on Home; the goal box attaches.
        await OpenConsultAsync(s);
        await DropAsync(s, ".home-start h1", "missed.txt");
        await DropAsync(s, "#homeAsk", "attached.txt");
        await Expect(s.Page.Locator("#homeAttachments")).ToContainTextAsync("attached.txt");
        Assert.Equal("#/home", await s.EvalAsync<string>("location.hash"));

        await DropAsync(s, $".home-row[data-key='{invoice}'] b", "first.txt");
        await Expect(s.Page.Locator(".use-path")).ToHaveTextAsync("first.txt");
        Assert.Equal("#/use/" + invoice, await s.EvalAsync<string>("location.hash"));

        // Dropping again from Home means these files, not both.
        await s.Page.GoBackAsync();
        await DropAsync(s, $".home-row[data-key='{invoice}']", "second.txt");
        await Expect(s.Page.Locator(".use-path")).ToHaveTextAsync("second.txt");
        Assert.False(started);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task FirstVisit_OffersSamples_AndTheShortTour_WithoutStartingAnything()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await CannedAiAsync(s);
        var started = false;
        s.Page.Request += (_, r) => started |= r.Url.Contains("/pipelines/run") || r.Url.Contains("/pipelines/preprocess") || r.Url.Contains("/chat/send");

        await s.OpenAsync("#/home");
        await Expect(s.Page.Locator("#homeAsk")).ToBeHiddenAsync();

        await s.Page.OpenHelpMenuAsync();
        await s.Page.Locator("#tourNavBtn").ClickAsync();
        var root = s.Page.Locator("#tourRoot");
        await Expect(s.Page.Locator("#tourCount")).ToHaveTextAsync("1 / 6");
        for (var i = 0; i < 10 && await root.IsVisibleAsync(); i++)
        {
            await s.Page.Keyboard.PressAsync("ArrowRight");
            await s.Page.WaitForTimeoutAsync(200);
        }
        await Expect(root).ToBeHiddenAsync();
        Assert.Equal("home", await s.EvalAsync<string>("state.view"));

        await OpenConsultAsync(s);
        await Expect(s.Page.Locator("#homeSampleList .home-example")).ToHaveCountAsync(3);
        await Expect(s.Page.Locator("#homeAiOff")).ToBeHiddenAsync();
        await s.Page.Locator("[data-home=sample]").First.ClickAsync();
        await Expect(s.Page.Locator(".use-path")).ToHaveTextAsync("samples/invoice-risk/inbox");
        await Expect(s.Page.Locator(".use-source")).ToContainTextAsync("24");
        Assert.False(started);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task WithoutAnAi_HomeSaysSoBeforeAnythingIsWritten()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var available = "false";
        await s.Page.RouteAsync("**/api/chat/backends", r => r.FulfillAsync(new()
        {
            ContentType = "application/json", Body = $$"""[{"id":"mock","name":"Mock","available":{{available}},"allowCustomModel":true}]"""
        }));
        await s.OpenAsync("#/home");
        await OpenConsultAsync(s);
        await Expect(s.Page.Locator("#homeAiOff")).ToBeVisibleAsync();

        await s.Page.Locator("#homeAsk").FillAsync("メールを確認したい");
        await s.Page.Locator("[data-home=start]").ClickAsync();
        await Expect(s.Page.Locator("#homeError")).Not.ToBeEmptyAsync();
        await Expect(s.Page.Locator("#homeAsk")).ToHaveValueAsync("メールを確認したい");

        available = "true";
        await s.Page.Locator("[data-home=ai-check]").ClickAsync();
        await Expect(s.Page.Locator("#homeAiOff")).ToBeHiddenAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task TheAiAndModelChosenOnHome_AreTheOnesThatAnswer()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var sent = await CannedAiAsync(s, [[new { type = "text", text = "ok" }]]);
        await s.Page.RouteAsync("**/api/chat/backends", r => r.FulfillAsync(new()
        {
            ContentType = "application/json",
            Body = """[{"id":"claude","name":"Claude Code","available":false,"allowCustomModel":true},{"id":"one","name":"One","available":true,"allowCustomModel":true},{"id":"two","name":"Two","available":true,"allowCustomModel":true}]"""
        }));
        await s.Page.RouteAsync("**/api/chat/models?backend=*", r => r.FulfillAsync(new()
        {
            ContentType = "application/json", Body = """[{"id":"small","name":"Small","efforts":["low","high"]},{"id":"big","name":"Big","efforts":["low","high"]}]"""
        }));
        await s.OpenAsync("#/home");
        await OpenConsultAsync(s);
        var label = s.Page.Locator("#homeAiLabel");
        // Never chosen: the first AI that works, not the default one that does not.
        await Expect(label).ToContainTextAsync("One");

        await s.Page.Locator("#homeAi summary").ClickAsync();
        await Expect(s.Page.Locator("#homeAiMenu [data-ai=claude]")).ToBeDisabledAsync();
        await s.Page.Locator("#homeAiMenu [data-ai=two]").ClickAsync();
        await Expect(label).ToContainTextAsync("Two");
        await s.Page.Locator("#homeAiMenu [data-model=big]").ClickAsync();
        await Expect(s.Page.Locator("#homeAiMenu")).ToBeHiddenAsync();
        await s.Page.Locator("#homeAi summary").ClickAsync();
        await s.Page.Locator("#homeEffort").SelectOptionAsync("high");
        await Expect(label).ToHaveTextAsync("TwoBighigh");

        await s.Page.Locator("#homeAsk").FillAsync("メールを確認したい");
        await s.Page.Locator("[data-home=start]").ClickAsync();
        await Expect(s.Page.Locator("#homeBuild")).ToBeVisibleAsync();
        using var body = JsonDocument.Parse(Assert.Single(sent));
        Assert.Equal(("two", "big", "high"), (body.RootElement.GetProperty("backend").GetString(), body.RootElement.GetProperty("model").GetString(), body.RootElement.GetProperty("effort").GetString()));
        await s.AssertNoProblemsAsync();
    }

    private static object ProfileProposal(string id) => new
    {
        type = "proposal", proposalKind = "profile", toolId = id, profileKey = "demo/mail-check", text = "rules",
        profile = new
        {
            id = "mail-check", name = "Mail check", contextKind = "text", primaryQuestion = "isUrgent", threshold = 0.7,
            questions = new[] { new { kind = "boolean", name = "isUrgent", instructions = "Urgent?", whenTrue = "urgent", whenFalse = "not urgent" } },
            routes = new object[]
            {
                new { id = "now", label = "急ぎ", color = "danger", condition = new { question = "isUrgent", @operator = "gte", useProfileThreshold = true } },
                new { id = "later", label = "通常", color = "success", condition = new { isDefault = true } }
            }
        },
        testSuite = new { profileId = "mail-check", cases = Array.Empty<object>() }
    };

    private static object[] Build() =>
    [
        ProfileProposal("p1"),
        new
        {
            type = "proposal", proposalKind = "pipeline", toolId = "p2", pipelineKey = "demo/mail-check", text = "flow",
            pipeline = new
            {
                id = "mail-check", name = "Mail check", profileKey = "demo/mail-check",
                input = new { sourceType = "folder", folderPath = "samples/mail-check/inbox", searchPattern = "*.txt" },
                preprocess = new { enabled = false, contextKind = "text", contextTemplate = "{{content}}" },
                postActions = Array.Empty<object>()
            }
        },
        .. Enumerable.Range(1, 4).Select(i => (object)new
        {
            type = "proposal", proposalKind = "file", toolId = $"f{i}", filePath = $"samples/mail-check/inbox/{i}.txt", fileContent = $"mail {i}", text = $"sample {i}"
        })
    ];

    [UiFact]
    public async Task WithoutAnAddress_TheAppStartsOnHome_AndNothingIsOpenForTheAi()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.Page.GotoAsync(s.BaseUrl + "/");
        await s.WaitForAppReadyAsync();
        await Expect(s.Page.Locator("#homeStart")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#profileWorkspace")).ToBeHiddenAsync();
        Assert.Equal("home", await s.EvalAsync<string>("state.view"));
        Assert.True(await s.EvalAsync<bool>("(() => { const c = editorContext(); return c.view === 'home' && !c.selectedKey && !c.profile && !c.pipeline && !c.pipelineKey; })()"));

        await OpenConsultAsync(s);
        await s.Page.Locator("[data-home=start]").ClickAsync();
        await Expect(s.Page.Locator("#homeError")).Not.ToBeEmptyAsync();

        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await Expect(s.Page.Locator("#pipelineWorkspace")).ToBeVisibleAsync();
        await s.Page.Locator("#homeNavBtn").ClickAsync();
        await Expect(s.Page.Locator("#homeStart")).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task FromAGoal_AnswersQuestions_SavesAndTriesThreeRecords()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var sent = await CannedAiAsync(s,
            [Ask("q1", "データはどこですか?", new { name = "メールの確認", source = "見本" }, new { label = "ファイルを渡す", attach = true }, new { label = "見本で進める" })],
            [Ask("q2", "作りますか?", new { name = "メールの確認", source = "見本", outcomes = new[] { new { label = "急ぎ", color = "danger" } } }, new { label = "作る" })],
            Build());
        await s.OpenAsync("#/home");
        await OpenConsultAsync(s);
        await s.Page.Locator("#homeAsk").FillAsync("メールを確認したい");
        await s.Page.Locator("[data-home=start]").ClickAsync();

        await Expect(s.Page.Locator(".chat-choice")).ToHaveCountAsync(2);
        await Expect(s.Page.Locator("#homeBuild h1")).ToHaveTextAsync("メールの確認");
        await Expect(s.Page.Locator(".home-step.is-empty")).ToHaveCountAsync(3);
        var chooser = await s.Page.RunAndWaitForFileChooserAsync(() => s.Page.Locator(".chat-choice").First.ClickAsync());
        await chooser.SetFilesAsync(new FilePayload { Name = "one.txt", MimeType = "text/plain", Buffer = "hello"u8.ToArray() });

        // Only the newest question can be answered.
        await Expect(s.Page.Locator(".chat-choice")).ToHaveCountAsync(1);
        await Expect(s.Page.Locator(".chat-choice")).ToHaveTextAsync("作る");
        Assert.Contains("one.txt", sent[1]);
        Assert.Contains("ファイルを渡す", sent[1]);
        await s.Page.Locator(".chat-choice").ClickAsync();

        await Expect(s.Page.Locator("[data-home=save-live]")).ToBeInViewportAsync();
        Assert.False(File.Exists(Path.Combine(s.Root, "profiles", "demo", "mail-check.decision.json")), "nothing is saved before the user presses the button");
        await s.Page.Locator("[data-home=save-mock]").ClickAsync();
        await Expect(s.Page.Locator(".home-record")).ToHaveCountAsync(3);
        await Expect(s.Page.Locator("[data-home=right]")).ToHaveCountAsync(0); // Mock results are not the AI's.
        Assert.Contains("profile demo/mail-check", await s.EvalAsync<string>("homeChatContext()"));

        var pipeline = await File.ReadAllTextAsync(Path.Combine(s.Root, "pipelines", "demo", "mail-check.pipeline.json"));
        Assert.Equal(Path.Combine(s.Root, "samples", "mail-check", "inbox"),
            JsonDocument.Parse(pipeline).RootElement.GetProperty("input").GetProperty("folderPath").GetString());
        Assert.Equal(4, Directory.GetFiles(Path.Combine(s.Root, "samples", "mail-check", "inbox")).Length);

        await s.Page.Locator("[data-home=open]").ClickAsync();
        await Expect(s.Page.Locator("#pipelineWorkspace")).ToBeVisibleAsync();
        await s.Page.WaitForFunctionAsync("() => currentPipelineKey() === 'demo/mail-check'");

        // A reopened chat no longer knows what it saved, but still leads to what is on disk.
        await s.Page.EvaluateAsync("() => { homeSessionChanged(); navigateTo('home'); }");
        await Expect(s.Page.Locator("[data-home=again]")).ToHaveCountAsync(1);
        await Expect(s.Page.Locator("[data-home=open]")).ToHaveCountAsync(1);
        Assert.Contains("on disk now: pipeline demo/mail-check", await s.EvalAsync<string>("homeChatContext()"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task AProposalForSomethingThatAlreadyExisted_IsNotSavedFromHome()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var proposal = JsonSerializer.Serialize(ProfileProposal("p1"), Json).Replace("demo/mail-check", "Sample/security/agent-safety-gate");
        await CannedAiAsync(s, [JsonSerializer.Deserialize<JsonElement>(proposal)]);
        await s.OpenAsync("#/home");
        await OpenConsultAsync(s);
        await s.Page.Locator("[data-home=example]").First.ClickAsync();
        await Expect(s.Page.Locator("#homeBuild [data-home=review]")).ToHaveCountAsync(1);
        await Expect(s.Page.Locator("[data-home^=save]")).ToHaveCountAsync(0);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task HomeFitsANarrowWindow()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 375, viewportHeight: 812);
        await s.OpenAsync("#/home");
        await Expect(s.Page.Locator("#homeStart")).ToBeVisibleAsync();
        const string fits = "document.documentElement.scrollWidth <= innerWidth && document.querySelector('.workspace').scrollWidth <= document.querySelector('.workspace').clientWidth";
        await Expect(s.Page.Locator("#homeWorkSampleList .home-example").First).ToBeVisibleAsync();
        Assert.True(await s.EvalAsync<bool>(fits), "as opened");
        await DropAsync(s, "#homeDrop", new string('a', 80) + ".csv");
        await OpenConsultAsync(s);
        await s.Page.Locator(".home-fit summary").ClickAsync();
        Assert.True(await s.EvalAsync<bool>(fits), "with everything open");
        await s.AssertNoProblemsAsync();
    }

    /// <summary>The profile editor is the only screen the markup leaves visible; it must not flash before the first screen is chosen.</summary>
    [UiFact]
    public async Task Startup_ShowsNoOtherScreenBeforeTheFirstOne()
    {
        await using var s = await AppSession.StartAsync(fixture);
        const string booting = "getComputedStyle(document.querySelector('#playRunBtn')).visibility === 'hidden'";
        foreach (var (hash, screen) in new[] { ("#/home", "#homeWorkspace"), ("#/profile", "#profileWorkspace"), ("#/pipeline", "#pipelineWorkspace") })
        {
            // Holding app.js back keeps the page in the state it is first painted in.
            var release = new TaskCompletionSource();
            await s.Page.RouteAsync("**/app.js*", async route => { await release.Task; await route.ContinueAsync(); });
            await s.Page.GotoAsync("about:blank");
            await s.Page.GotoAsync(s.BaseUrl + "/" + hash, new() { WaitUntil = Microsoft.Playwright.WaitUntilState.Commit });
            await s.Page.Locator("#playRunBtn").WaitForAsync(new() { State = Microsoft.Playwright.WaitForSelectorState.Attached });
            Assert.True(await s.EvalAsync<bool>(booting), hash);
            release.SetResult();
            await s.WaitForAppReadyAsync();
            await Expect(s.Page.Locator(screen)).ToBeVisibleAsync();
            Assert.False(await s.EvalAsync<bool>("document.documentElement.classList.contains('is-booting')"));
            await s.Page.UnrouteAsync("**/app.js*");
        }
        await s.AssertNoProblemsAsync();
    }
}
