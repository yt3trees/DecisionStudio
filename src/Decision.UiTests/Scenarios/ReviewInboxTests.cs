using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>The review inbox settles records and approvals, and the version dialog brings an old definition back as a draft.</summary>
[Collection(UiCollection.Name)]
public sealed class ReviewInboxTests(BrowserFixture fixture)
{
    private const string ProfileJson = """
        { "id": "gate", "name": "Gate <b>1</b>", "contextKind": "json", "primaryQuestion": "risky", "threshold": 0.75, "warnBand": 0.15,
          "questions": [{ "kind": "boolean", "name": "risky", "instructions": "Risky?", "whenTrue": "yes", "whenFalse": "no" }],
          "routes": [
            { "id": "review", "label": "要確認", "color": "warn", "agentAction": "ask_human", "description": "担当者が確認する", "condition": { "input": "lane", "operator": "eq", "stringValue": "review" } },
            { "id": "block", "label": "停止", "color": "danger", "agentAction": "stop", "condition": { "input": "lane", "operator": "eq", "stringValue": "block" } },
            { "id": "allow", "label": "許可", "color": "success", "agentAction": "proceed", "condition": { "isDefault": true } }
          ] }
        """;

    private static string Log(AppSession s, string name) => Path.Combine(s.Root, name + ".log");

    private static int Count(AppSession s, string name) => File.Exists(Log(s, name)) ? File.ReadAllLines(Log(s, name)).Length : 0;

    private static async Task<string> SeedAsync(AppSession s, params string[] lanes)
    {
        Directory.CreateDirectory(s.ProfilesDir);
        File.WriteAllText(Path.Combine(s.ProfilesDir, "gate.decision.json"), ProfileJson);
        JsonObject Script(string id, string route, bool confirm) => new()
        {
            ["id"] = id, ["trigger"] = "route", ["routeId"] = route, ["actionType"] = "script", ["description"] = id + " <i>step</i>",
            ["requireConfirmation"] = confirm, ["script"] = $"Add-Content -LiteralPath '{Log(s, id)}' -Value 'ran'"
        };
        var pipeline = new JsonObject
        {
            ["id"] = "flow", ["name"] = "Flow", ["profileKey"] = "gate",
            ["postActions"] = new JsonArray(Script("notify", "block", false), Script("pay", "allow", true))
        };
        await s.OpenAsync();
        var saved = await s.Page.APIRequest.PutAsync(s.BaseUrl + "/api/pipelines/flow", new() { DataObject = pipeline });
        Assert.True(saved.Ok, await saved.TextAsync());
        var run = await s.Page.APIRequest.PostAsync(s.BaseUrl + "/api/pipelines/run", new()
        {
            DataObject = new
            {
                pipelineKey = "flow", mode = "mock", pipeline,
                preloadedRecords = lanes.Select((lane, i) => new
                {
                    recordId = "R" + (i + 1), index = i, source = $"file-{i + 1} <img src=x>.json", contextKind = "json",
                    contextText = $$"""{"lane":"{{lane}}","n":{{i}},"memo":"<script>window.pwned=1</script>"}""", contextPreview = lane
                })
            }
        });
        var body = await run.TextAsync();
        Assert.True(run.Ok, body);
        await s.Page.ReloadAsync();
        await s.WaitForAppReadyAsync();
        return JsonDocument.Parse(body).RootElement.GetProperty("runId").GetString()!;
    }

    private static async Task ShotAsync(AppSession s, string name)
    {
        if (Environment.GetEnvironmentVariable("DECISION_UI_SHOTS") is { Length: > 0 } dir)
        {
            await s.Page.ScreenshotAsync(new() { Path = Path.Combine(dir, name + ".png") });
        }
    }

    [UiFact]
    public async Task Inbox_SettlesRecordsAndApprovals()
    {
        await using var s = await AppSession.StartAsync(fixture, withSamples: false);
        await SeedAsync(s, "review", "review", "review", "allow");
        var page = s.Page;
        var rows = page.Locator("#reviewList .rev-row");
        var detail = page.Locator("#reviewDetail");

        await page.Locator("#reviewsNavBtn").ClickAsync();
        // Mock runs are kept apart: Live is empty, says so, and the badge does not count them.
        await Expect(page.Locator("#reviewList")).ToContainTextAsync("Mock の実行分が 4 件");
        await Expect(page.Locator("#reviewNavCount")).ToBeHiddenAsync();
        await page.Locator("[data-review-mode='mock']").ClickAsync();
        await Expect(rows).ToHaveCountAsync(4);
        Assert.EndsWith("#/reviews", page.Url);
        // Reviews closes the work group at the top; history opens the look-back group below the list.
        Assert.True(await s.EvalAsync<bool>(
            "document.querySelector('.sidebar-nav-work .nav-item:last-child').id === 'reviewsNavBtn'"
            + " && document.querySelector('.sidebar-nav-look .nav-item:first-child').id === 'historyNavBtn'"));

        // Go with the AI: one press, nothing runs, the next item opens. The comment is folded away until asked for.
        await rows.Filter(new() { HasText = "file-1" }).ClickAsync();
        await Expect(detail).ToContainTextAsync("担当者が確認する");
        await Expect(detail.Locator("#reviewComment")).ToHaveCountAsync(0);
        await ShotAsync(s, "inbox-item");
        await detail.Locator("[data-act='desk-note']").ClickAsync();
        await detail.Locator("#reviewComment").FillAsync("確認済み");
        await detail.Locator("[data-act='desk-keep']").ClickAsync();
        await Expect(rows).ToHaveCountAsync(3);
        await Expect(detail.Locator("#reviewComment")).ToHaveCountAsync(0);
        Assert.Equal(0, Count(s, "notify"));

        // Change to a route with a normal step: it runs once, and the case is added to the tests.
        await rows.Filter(new() { HasText = "file-2" }).ClickAsync();
        await detail.Locator("[data-act='desk-change']").ClickAsync();
        await Expect(detail.Locator(".rev-choice[data-tone='danger']")).ToContainTextAsync("すぐに実行: notify <i>step</i>");
        await detail.Locator("input[value='block']").CheckAsync();
        await detail.Locator("[data-act='desk-note']").ClickAsync();
        await detail.Locator("#reviewAddTest").CheckAsync();
        await detail.Locator("[data-act='settle']").DblClickAsync();
        await Expect(rows).ToHaveCountAsync(2, new() { Timeout = 30_000 });
        Assert.Equal(1, Count(s, "notify"));
        // The profile is open in the editor, so the case joins its unsaved draft instead of the file.
        Assert.Equal("block", await s.EvalAsync<string>("state.doc.testSuite.cases.map(c => c.expectedRoute).join()"));
        Assert.True(await s.EvalAsync<bool>("state.dirty"));
        await page.EvaluateAsync("() => saveCurrentProfile()");
        await page.WaitForFunctionAsync("() => !state.dirty");

        // Change to a route whose step needs approval: it waits instead of running.
        await rows.Filter(new() { HasText = "file-3" }).ClickAsync();
        await detail.Locator("[data-act='desk-change']").ClickAsync();
        await Expect(detail.Locator(".rev-choice[data-tone='success']")).ToContainTextAsync("承認待ちに追加");
        await detail.Locator("input[value='allow']").CheckAsync();
        await detail.Locator("[data-act='settle']").ClickAsync();
        await Expect(rows.Filter(new() { HasText = "pay" })).ToHaveCountAsync(2);
        Assert.Equal(0, Count(s, "pay"));

        // Approve one, reject the other.
        await rows.Filter(new() { HasText = "pay" }).First.ClickAsync();
        await Expect(detail.Locator(".rev-input")).ToContainTextAsync("Add-Content");
        await Expect(detail.Locator(".kit-chip")).ToHaveTextAsync("承認待ち");
        await Expect(rows.Filter(new() { HasText = "pay" }).First).ToContainTextAsync("後続処理の承認");
        await ShotAsync(s, "inbox-approval");
        await detail.Locator("[data-act='approve']").ClickAsync();
        await Expect(rows).ToHaveCountAsync(1, new() { Timeout = 30_000 });
        Assert.Equal(1, Count(s, "pay"));
        await Expect(detail.Locator("[data-act='reject']")).ToBeEnabledAsync();
        await detail.Locator("[data-act='reject']").ClickAsync();
        await Expect(rows).ToHaveCountAsync(0);
        Assert.Equal(1, Count(s, "pay"));

        // Decided items stay readable; a reload keeps the screen; the language switch redraws it.
        await page.Locator("#reviewClosed").CheckAsync();
        await Expect(rows).ToHaveCountAsync(5);
        await rows.Filter(new() { HasText = "file-1" }).ClickAsync();
        await Expect(detail).ToContainTextAsync("確認済み");
        await page.ReloadAsync();
        await s.WaitForAppReadyAsync();
        await Expect(page.Locator("#reviewsWorkspace")).ToBeVisibleAsync();
        await page.EvaluateAsync("() => setLanguage('en')");
        await Expect(page.Locator("#reviewList")).ToContainTextAsync("Nothing is waiting");
        await Expect(page.Locator("#reviewsWorkspace h1")).ToHaveTextAsync("Reviews");
        await page.Locator("[data-review-mode='mock']").ClickAsync();
        await page.Locator("#reviewClosed").CheckAsync();
        await rows.Filter(new() { HasText = "file-2" }).ClickAsync();
        await Expect(detail).ToContainTextAsync("Steps that ran");
        await page.EvaluateAsync("() => setThemePreference('dark')");
        await page.WaitForTimeoutAsync(600);
        await ShotAsync(s, "inbox-dark-en");
        await page.SetViewportSizeAsync(420, 800);
        Assert.True(await s.EvalAsync<bool>("document.documentElement.scrollWidth <= innerWidth + 1"));
        await page.WaitForTimeoutAsync(600);
        await ShotAsync(s, "inbox-narrow");
        Assert.True(await s.EvalAsync<bool>("window.pwned === undefined && !document.querySelector('#reviewsWorkspace img')"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task Entries_AreWithdrawnOneOrManyAtOnce_AndPutBack()
    {
        await using var s = await AppSession.StartAsync(fixture, withSamples: false);
        await SeedAsync(s, "review", "review", "review");
        var page = s.Page;
        var rows = page.Locator("#reviewList .rev-row");
        var detail = page.Locator("#reviewDetail");

        await page.Locator("#reviewsNavBtn").ClickAsync();
        await page.Locator("[data-review-mode='mock']").ClickAsync();
        await Expect(rows).ToHaveCountAsync(3);

        // One: no question asked, because it can be put back.
        await detail.Locator("[data-act='withdraw']").ClickAsync();
        await Expect(rows).ToHaveCountAsync(2);

        // Many: only what the search leaves in sight is picked, and the count is confirmed first.
        await page.Locator("#reviewPick").ClickAsync();
        await page.Locator("#reviewSearch").FillAsync("file-2");
        await page.Locator("#reviewPickAll").CheckAsync();
        await Expect(page.Locator("#reviewPickCount")).ToHaveTextAsync("1 件中 1 件を選択");
        await page.Locator("#reviewSearch").FillAsync("");
        await page.Locator("#reviewPickAll").CheckAsync();
        await ShotAsync(s, "inbox-pick");
        await page.Locator("#reviewPickGo").ClickAsync();
        await Expect(page.Locator("#confirmModalTitle")).ToHaveTextAsync("2 件を取り下げますか?");
        await page.Locator("#confirmModalOkBtn").ClickAsync();
        await Expect(rows).ToHaveCountAsync(0);
        await Expect(page.Locator("#reviewPickBar")).ToBeHiddenAsync();

        await page.Locator("#reviewClosed").CheckAsync();
        await Expect(rows).ToHaveCountAsync(3);
        await rows.First.ClickAsync();
        await Expect(detail).ToContainTextAsync("取り下げました");
        await detail.Locator("[data-act='restore']").ClickAsync();
        await Expect(detail.Locator("[data-act='desk-keep']")).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task LiveItems_CountInTheBadge_AndAConflictFromElsewhereIsShown()
    {
        await using var s = await AppSession.StartAsync(fixture, withSamples: false);
        s.AllowProblem("409");
        var runId = await SeedAsync(s, "review", "review");
        // The harness blocks Live runs, so the stored batch is relabelled instead.
        var file = Path.Combine(s.Root, "history", "reviews", runId + ".json");
        var json = JsonNode.Parse(File.ReadAllText(file))!;
        json["mode"] = "live";
        File.WriteAllText(file, json.ToJsonString());

        await s.Page.ReloadAsync();
        await s.WaitForAppReadyAsync();
        await Expect(s.Page.Locator("#reviewNavCount")).ToHaveTextAsync("2");
        await s.Page.Locator("#reviewsNavBtn").ClickAsync();
        await Expect(s.Page.Locator("#reviewList .rev-row")).ToHaveCountAsync(2);
        // Mock is empty here, so the empty state leads back to Live.
        await s.Page.Locator("[data-review-mode='mock']").ClickAsync();
        var back = s.Page.Locator("#reviewList [data-show-mode='live']");
        await Expect(back).ToHaveTextAsync("Live の 2 件を表示");
        await back.ClickAsync();
        await Expect(s.Page.Locator("[data-review-mode='live']")).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(s.Page.Locator("#reviewList .rev-row").First).ToBeFocusedAsync();
        await s.Page.Locator("#reviewList .rev-row").First.ClickAsync();
        var id = await s.EvalAsync<string>("document.querySelector('#reviewList .rev-row.active').dataset.key.split(':').pop()");
        await s.Page.Locator("#reviewDetail [data-act='desk-change']").ClickAsync();
        await s.Page.Locator("#reviewDetail input[value='block']").CheckAsync();
        Assert.Contains("id=" + id, await s.EvalAsync<string>("editorContext().reviewContext"));

        var elsewhere = await s.Page.APIRequest.PostAsync(s.BaseUrl + "/api/reviews/resolve", new() { DataObject = new { runId, itemId = id } });
        Assert.True(elsewhere.Ok);
        await s.Page.Locator("#reviewDetail [data-act='settle']").ClickAsync();
        await Expect(s.Page.Locator("#toast")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#reviewList .rev-row")).ToHaveCountAsync(1);
        await Expect(s.Page.Locator("#reviewNavCount")).ToHaveTextAsync("1");
        Assert.Equal(0, Count(s, "notify"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task EmptyLive_LeadsToMock_AndTheSelectionSticksWithItsComment()
    {
        await using var s = await AppSession.StartAsync(fixture, withSamples: false);
        await SeedAsync(s, "review", "review");
        var page = s.Page;
        var rows = page.Locator("#reviewList .rev-row");
        var comment = page.Locator("#reviewComment");

        await page.Locator("#reviewsNavBtn").ClickAsync();
        var show = page.Locator("#reviewList [data-show-mode='mock']");
        await Expect(show).ToHaveTextAsync("Mock の 2 件を表示");
        await show.ClickAsync();
        await Expect(page.Locator("[data-review-mode='mock']")).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(rows).ToHaveCountAsync(2);
        await Expect(rows.First).ToHaveAttributeAsync("aria-current", "true");
        await Expect(rows.First).ToBeFocusedAsync();
        await Expect(comment).ToHaveCountAsync(0);

        await rows.Nth(1).ClickAsync();
        await page.Locator("#reviewDetail [data-act='desk-note']").ClickAsync();
        await comment.FillAsync("書きかけ");
        // Wait for the selected batch to come back, so the checks see the screen after the reload.
        static bool IsBatch(IResponse r) => r.Url.Contains("/api/reviews/");
        await page.RunAndWaitForResponseAsync(() => page.Locator("#reviewReload").ClickAsync(), IsBatch);
        await Expect(rows.Nth(1)).ToHaveAttributeAsync("aria-current", "true");
        await Expect(comment).ToHaveValueAsync("書きかけ");
        await page.RunAndWaitForResponseAsync(() => page.Locator("[data-review-mode='']").ClickAsync(), IsBatch);
        await Expect(rows.Nth(1)).ToHaveAttributeAsync("aria-current", "true");
        await Expect(comment).ToHaveValueAsync("書きかけ");

        // Typing in the search box never moves the selection.
        await page.Locator("#reviewSearch").FillAsync("file-1");
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(comment).ToHaveValueAsync("書きかけ");
        await page.Locator("#reviewSearch").FillAsync("");

        // Live has nothing; back on Mock the first item opens with an empty comment.
        await page.Locator("[data-review-mode='live']").ClickAsync();
        await Expect(comment).ToHaveCountAsync(0);
        await page.Locator("[data-review-mode='mock']").ClickAsync();
        await Expect(rows.First).ToHaveAttributeAsync("aria-current", "true");
        await page.Locator("#reviewDetail [data-act='desk-note']").ClickAsync();
        await Expect(comment).ToHaveValueAsync("");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ConflictOnApproval_LeavesNothingSelected()
    {
        await using var s = await AppSession.StartAsync(fixture, withSamples: false);
        s.AllowProblem(@"^http 409: POST \S+/api/reviews/approve$");
        s.AllowProblem(@"^console\.error: Failed to load resource: .*status of 409");
        var runId = await SeedAsync(s, "allow", "review");
        var page = s.Page;
        var rows = page.Locator("#reviewList .rev-row");
        var detail = page.Locator("#reviewDetail");

        // Turning the reviewed record into "allow" queues a second approval.
        var batch = JsonNode.Parse(File.ReadAllText(Path.Combine(s.Root, "history", "reviews", runId + ".json")))!;
        var itemId = batch["items"]![0]!["id"]!.GetValue<string>();
        Assert.True((await page.APIRequest.PostAsync(s.BaseUrl + "/api/reviews/resolve", new() { DataObject = new { runId, itemId, route = "allow" } })).Ok);

        await page.Locator("#reviewsNavBtn").ClickAsync();
        await page.Locator("[data-review-mode='mock']").ClickAsync();
        await Expect(rows).ToHaveCountAsync(2);
        await Expect(detail.Locator("[data-act='approve']")).ToBeVisibleAsync();
        var approvalId = await s.EvalAsync<string>("document.querySelector('#reviewList .rev-row.active').dataset.key.split(':').pop()");

        // Rejected elsewhere while it is open here.
        Assert.True((await page.APIRequest.PostAsync(s.BaseUrl + "/api/reviews/approve", new() { DataObject = new { runId, approvalId, approve = false } })).Ok);
        await detail.Locator("[data-act='approve']").ClickAsync();

        await Expect(page.Locator("#toast")).ToContainTextAsync("先に変更されていました");
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(page.Locator("#reviewList [aria-current]")).ToHaveCountAsync(0);
        await Expect(detail).ToContainTextAsync("項目を選ぶと");
        await Expect(detail.Locator("[data-act='approve']")).ToHaveCountAsync(0);
        await Expect(rows.Locator(".kit-chip")).ToHaveCountAsync(0); // the other one still waits
        Assert.Equal(0, Count(s, "pay"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task Versions_ShowTheChange_AndRestoreAsAnUnsavedDraft()
    {
        await using var s = await AppSession.StartAsync(fixture, withSamples: false);
        await SeedAsync(s, "allow");
        var page = s.Page;
        var file = Path.Combine(s.ProfilesDir, "gate.decision.json");
        await page.EvaluateAsync("async () => { await navigateTo('profile', 'gate'); state.doc.profile.description = 'second'; await saveCurrentProfile(); }");
        await page.WaitForFunctionAsync("() => !state.dirty");
        Assert.Contains("second", File.ReadAllText(file));

        await page.Locator("#profileWorkspace button[onclick*='openCurrentVersions']").ClickAsync();
        await Expect(page.Locator("#versionsList .rev-row")).ToHaveCountAsync(2);
        await Expect(page.Locator("#versionsDetail .json-diff")).ToContainTextAsync("second");
        Assert.Contains("key=gate", await s.EvalAsync<string>("editorContext().versionContext"));
        await ShotAsync(s, "versions");
        await page.Locator("#versionsRestore").ClickAsync();
        await Expect(page.Locator("#versionsModal")).ToBeHiddenAsync();
        await Expect(page.Locator("#dirtyBadge")).ToBeVisibleAsync();
        Assert.True(await s.EvalAsync<bool>("!state.doc.profile.description"));
        Assert.Contains("second", File.ReadAllText(file)); // nothing is written until Save
        await page.EvaluateAsync("() => saveCurrentProfile()");
        await page.WaitForFunctionAsync("() => !state.dirty");
        Assert.DoesNotContain("second", File.ReadAllText(file));

        await page.EvaluateAsync("() => navigateTo('pipeline', 'flow')");
        await page.WaitForFunctionAsync("() => window.kitPipeline.state.currentKey === 'flow'");
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(s.PipelinesDir, "flow.pipeline.json")))!;
        saved["name"] = "Flow v2";
        Assert.True((await page.APIRequest.PutAsync(s.BaseUrl + "/api/pipelines/flow", new() { DataObject = saved })).Ok);
        await page.ReloadAsync();
        await page.WaitForFunctionAsync("() => window.kitPipeline?.state?.pipeline?.name === 'Flow v2'");
        await page.Locator("#pipelineWorkspace .pipe-more > summary").ClickAsync();
        await page.Locator("#pipelineVersionsBtn").ClickAsync();
        await Expect(page.Locator("#versionsList .rev-row")).ToHaveCountAsync(2);
        await page.Locator("#versionsList .rev-row").Nth(1).ClickAsync();
        await Expect(page.Locator("#versionsDetail .json-diff")).ToContainTextAsync("Flow v2");
        await ShotAsync(s, "versions-pipeline");
        await page.Locator("#versionsRestore").ClickAsync();
        Assert.Equal("Flow", await s.EvalAsync<string>("window.kitPipeline.state.pipeline.name"));
        Assert.Contains("Flow v2", File.ReadAllText(Path.Combine(s.PipelinesDir, "flow.pipeline.json")));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task RetryAndInterruption_StayUsable_AndAddOneTestCase()
    {
        await using var s = await AppSession.StartAsync(fixture, withSamples: false);
        s.AllowProblem("409");
        var runId = await SeedAsync(s, "review", "allow");
        var file = Path.Combine(s.Root, "history", "reviews", runId + ".json");
        var json = JsonNode.Parse(File.ReadAllText(file))!;
        var log = Log(s, "notify").Replace("'", "''");
        // The step fails until a marker file exists.
        json["pipeline"]!["postActions"]![0]!["script"] = $"if (-not (Test-Path '{log}.ok')) {{ exit 3 }}; Add-Content -LiteralPath '{log}' -Value 'ran'";
        File.WriteAllText(file, json.ToJsonString());
        var page = s.Page;
        var rows = page.Locator("#reviewList .rev-row");
        var detail = page.Locator("#reviewDetail");
        await page.Locator("#reviewsNavBtn").ClickAsync();
        await page.Locator("[data-review-mode='mock']").ClickAsync();
        await rows.Filter(new() { HasText = "file-1" }).ClickAsync();
        await detail.Locator("[data-act='desk-change']").ClickAsync();
        await detail.Locator("input[value='block']").CheckAsync();
        await detail.Locator("[data-act='desk-note']").ClickAsync();
        await detail.Locator("#reviewAddTest").CheckAsync();
        await detail.Locator("[data-act='settle']").ClickAsync();
        await Expect(detail.Locator("[data-act='settle']")).ToHaveTextAsync("もう一度実行", new() { Timeout = 30_000 });
        await Expect(detail.Locator("input[value='allow']")).ToBeDisabledAsync();
        Assert.Equal(0, await s.EvalAsync<int>("(state.doc.testSuite?.cases || []).length"));

        // As if the app had closed while it ran: reset, then go on.
        json = JsonNode.Parse(File.ReadAllText(file))!;
        json["items"]![0]!["status"] = "processing";
        File.WriteAllText(file, json.ToJsonString());
        await page.Locator("#reviewReload").ClickAsync();
        await detail.Locator("[data-act='reset']").ClickAsync();
        File.WriteAllText(Log(s, "notify") + ".ok", "x");
        await Expect(detail.Locator("input[value='block']")).ToBeCheckedAsync();
        await detail.Locator("[data-act='settle']").ClickAsync();
        await Expect(rows).ToHaveCountAsync(1, new() { Timeout = 30_000 });
        Assert.Equal(1, Count(s, "notify"));
        Assert.Equal(1, await s.EvalAsync<int>("state.doc.testSuite.cases.length"));
        await page.EvaluateAsync("() => saveCurrentProfile()");
        await page.WaitForFunctionAsync("() => !state.dirty");

        // The results drawer still shows the step as waiting; the inbox rejects it first.
        await page.EvaluateAsync("async id => { await navigateTo('pipeline', 'flow'); await loadSavedPipelineRun(id); }", runId);
        await page.WaitForFunctionAsync("() => window.kitPipeline.state.runResult?.postActionResults?.some(p => p.status === 'pending_approval')");
        await page.EvaluateAsync("() => approvePendingPostAction(window.kitPipeline.state.runResult.postActionResults.findIndex(p => p.status === 'pending_approval'))");
        Assert.True((await page.APIRequest.PostAsync(s.BaseUrl + "/api/reviews/approve", new() { DataObject = new { runId, approvalId = "a1", approve = false } })).Ok);
        await page.Locator("#scriptConfirmRunBtn").ClickAsync();
        await Expect(page.Locator("#toast")).ToContainTextAsync("先に変更されていました");
        Assert.Equal(0, Count(s, "pay"));
        Assert.False(await s.EvalAsync<bool>("window.kitPipeline.state.runResult.postActionResults.some(p => p.status === 'pending_approval')"));

        // Keys while the version dialog is open: Escape closes it and nothing behind it reacts.
        await page.EvaluateAsync("() => openCurrentVersions('pipeline')");
        await Expect(page.Locator("#versionsList .rev-row")).Not.ToHaveCountAsync(0);
        await page.Keyboard.PressAsync("Control+z");
        await page.Keyboard.PressAsync("Escape");
        await Expect(page.Locator("#versionsModal")).ToBeHiddenAsync();
        await s.AssertNoProblemsAsync();
    }

    /// <summary>The editor fills in defaults; an untouched definition must still compare as unchanged.</summary>
    [UiFact]
    public async Task Versions_OfUntouchedSamples_HaveNoDifferences()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        var page = s.Page;
        var bad = await page.EvaluateAsync<string[]>("""
            async () => {
              const bad = [];
              const wait = async f => { for (let i = 0; i < 100; i++) { if (f()) return true; await new Promise(r => setTimeout(r, 50)); } return false; };
              const check = async (kind, key) => {
                const doc = await api('/api/' + kind + 's/' + key.split('/').map(encodeURIComponent).join('/'));
                await api('/api/' + kind + 's/' + key.split('/').map(encodeURIComponent).join('/'), { method: 'PUT', body: JSON.stringify(doc[kind] && kind === 'pipeline' ? doc.pipeline : doc) });
                await navigateTo(kind, key);
                await openVersions(kind, key);
                const first = document.querySelector('#versionsList .rev-row');
                if (!first) { bad.push(key + ': no version'); return; }
                document.getElementById('versionsDetail').innerHTML = '';
                first.click();
                await wait(() => document.getElementById('versionsDetail').textContent);
                if (!document.querySelector('#versionsDetail .rev-note:not(.is-error)')) bad.push(key + ': ' + [...document.querySelectorAll('#versionsDetail .json-diff > *')].map(x => x.textContent).filter(x => /^\s*[-+]/.test(x)).join(' | ').slice(0, 600));
                closeModal('versionsModal');
              };
              const pipelines = await api('/api/pipelines');
              for (const p of (pipelines.pipelines || pipelines)) await check('pipeline', p.pipelineKey);
              const keys = [];
              const walk = n => { if (n.kind === 'profile') keys.push(n.path); (n.children || []).forEach(walk); };
              state.tree.forEach(walk);
              if (keys.length < 5 || pipelines.length < 5) bad.push('samples not found');
              for (const k of keys) await check('profile', k);
              return bad;
            }
            """);
        Assert.True(bad.Length == 0, string.Join("\n", bad));
        await s.AssertNoProblemsAsync();
    }
}
