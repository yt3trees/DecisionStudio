using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>The Use side of a pipeline: run it, read results, say what is wrong. Live runs are answered by Mock here.</summary>
[Collection(UiCollection.Name)]
public sealed class UseTests(BrowserFixture fixture)
{
    private const string Key = "Sample/invoice-risk-batch";
    private const string ProfileKey = "Sample/finance/invoice-risk-check-ja";

    /// <summary>Judges with Mock on the server while the page sees a live run. Returns the bodies the page sent.</summary>
    internal static async Task<List<string>> MockBehindLiveAsync(AppSession s)
    {
        var sent = new List<string>();
        await s.Page.RouteAsync(new Regex("/api/pipelines/(preprocess|run-stream|run|rerun-records)$"), async route =>
        {
            var body = route.Request.PostData ?? "";
            sent.Add(body);
            var response = await route.FetchAsync(new() { PostData = System.Text.Encoding.UTF8.GetBytes(Regex.Replace(body, "\"mode\"\\s*:\\s*\"live\"", "\"mode\":\"mock\"")) });
            await route.FulfillAsync(new()
            {
                Response = response, Body = Regex.Replace(await response.TextAsync(), "\"mode\"\\s*:\\s*\"mock\"", "\"mode\":\"live\"")
            });
        });
        return sent;
    }

    [UiFact]
    public async Task ASavedPipelineOpensOnUse_AndTheChosenSideIsRemembered()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await s.OpenAsync("#/use/" + Key);
        await Expect(s.Page.Locator("#pipeUse")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#pipeCanvas")).ToBeHiddenAsync();
        await Expect(s.Page.Locator("[data-use=try]")).ToBeEnabledAsync();
        Assert.Contains("\"Use\"", await s.EvalAsync<string>("'\"Use\" ' + (editorContext().useContext || '')"));
        Assert.True(await s.EvalAsync<bool>("!!editorContext().useContext"));

        await s.Page.Locator("[data-pipe-side=edit]").ClickAsync();
        await Expect(s.Page.Locator("#pipeUse")).ToBeHiddenAsync();
        await Expect(s.Page.Locator("#pipeCanvas")).ToBeVisibleAsync();
        Assert.Equal("#/pipeline/" + Key, await s.EvalAsync<string>("location.hash"));
        Assert.True(await s.EvalAsync<bool>("!editorContext().useContext"));

        await s.Page.GoBackAsync();
        await Expect(s.Page.Locator("#pipeUse")).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task AWideWindow_PutsTheTwoListsSideBySide_AndLinesUpTheirText()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 1980, viewportHeight: 1060, openOnUseSide: true);
        await s.OpenAsync("#/use/Sample/pr-to-security-chain-sample");
        await Expect(s.Page.Locator(".use-after li")).ToHaveCountAsync(3);
        const string lefts = "sel => new Set([...document.querySelectorAll(sel)].map(e => Math.round(e.getBoundingClientRect().left))).size";
        const string sideBySide = "(() => { const [a, b] = [...document.querySelectorAll('.use-flow > div')].map(e => e.getBoundingClientRect()); return a.top === b.top && a.right < b.left; })()";
        Assert.Equal(1, await s.Page.EvaluateAsync<int>(lefts, ".use-after li > p"));
        Assert.Equal(1, await s.Page.EvaluateAsync<int>(lefts, ".use-meanings li > div"));
        Assert.True(await s.EvalAsync<bool>(sideBySide));
        await Expect(s.Page.Locator("[data-use=change-source]")).ToHaveCountAsync(0); // A script collects it: nothing to change here.
        await s.Page.SetViewportSizeAsync(1100, 900);
        Assert.False(await s.EvalAsync<bool>(sideBySide));
        Assert.Equal(1, await s.Page.EvaluateAsync<int>(lefts, ".use-after li > p"));
        Assert.True(await s.EvalAsync<bool>("document.getElementById('pipeUse').scrollWidth <= document.getElementById('pipeUse').clientWidth"));

        // A folder can be changed on the spot, with a button beside its name instead of at the far edge.
        await s.Page.SetViewportSizeAsync(1980, 1060);
        await s.OpenAsync("#/use/" + Key);
        await Expect(s.Page.Locator(".use-count")).ToContainTextAsync("24");
        await Expect(s.Page.Locator("[data-use=change-source]")).ToHaveTextAsync("フォルダを変える");
        Assert.True(await s.EvalAsync<bool>("document.querySelector('[data-use=change-source]').getBoundingClientRect().right < document.querySelector('.use-card').getBoundingClientRect().left + 700"));
        await s.Page.Locator("[data-use=change-source]").ClickAsync();
        await Expect(s.Page.Locator("#useFolder")).ToBeFocusedAsync();
        await s.AssertNoProblemsAsync();
    }

    /// <summary>The flow in one row, a list for each kind of record, and the single last step only in the flow.</summary>
    [UiFact]
    public async Task TheRightColumn_CanMoveBelowTheResults_AndStaysThere()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await s.Page.SetViewportSizeAsync(1600, 1000);
        await s.OpenAsync("#/use/" + Key);
        var main = s.Page.Locator("#pipeUse .use-main");
        var side = s.Page.Locator("#pipeUse .use-side");
        var move = s.Page.Locator("#useSideBtn");
        async Task<bool> BesideAsync()
        {
            var (m, a) = ((await main.BoundingBoxAsync())!, (await side.BoundingBoxAsync())!);
            return a.X >= m.X + m.Width;
        }

        await Expect(move).ToHaveAttributeAsync("aria-pressed", "true");
        Assert.True(await BesideAsync());
        var before = (await main.BoundingBoxAsync())!.Width;
        await move.ClickAsync();
        await Expect(move).ToHaveAttributeAsync("aria-pressed", "false");
        Assert.False(await BesideAsync());
        Assert.True((await main.BoundingBoxAsync())!.Width > before + 250);

        // The next visit keeps it, and a narrow window has nothing to move.
        await s.Page.ReloadAsync();
        await Expect(move).ToHaveAttributeAsync("aria-pressed", "false");
        await s.Page.SetViewportSizeAsync(1000, 900);
        await Expect(move).ToBeHiddenAsync();
        await s.Page.SetViewportSizeAsync(1600, 1000);
        await move.ClickAsync();
        Assert.True(await BesideAsync());
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ThePageShowsTheFlow_AndSortsByKindOfRecord()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 1980, viewportHeight: 1060, openOnUseSide: true);
        const string oneRow = "new Set([...document.querySelectorAll('.use-steps li')].map(e => Math.round(e.getBoundingClientRect().top))).size === 1";
        const string sideBySide = "(() => { const [a, b] = [...document.querySelectorAll('.use-kinds > section')].map(e => e.getBoundingClientRect()); return a.top === b.top && a.right < b.left; })()";
        const string fits = "document.getElementById('pipeUse').scrollWidth <= document.getElementById('pipeUse').clientWidth";
        var steps = s.Page.Locator(".use-steps li span");
        await s.OpenAsync("#/use/Sample/erp/erp-if-batch-resilience");
        await Expect(steps).ToHaveTextAsync([new Regex("^Excel ファイル$"), new Regex("^内容を整える$"), new Regex("^内容によって 2 種類に分ける$"), new Regex("^元の Excel のコピー")]);
        await Expect(s.Page.Locator(".use-kinds h3")).ToHaveTextAsync(["外部IF 障害耐性チェック (AI)", "バッチジョブ リラン耐性チェック (AI)"]);
        await Expect(s.Page.Locator(".use-kinds .home-tag").First).ToHaveTextAsync("BLOCK (設計差し戻し)");
        await Expect(s.Page.Locator(".use-after")).ToHaveCountAsync(0);
        Assert.True(await s.EvalAsync<bool>(oneRow));
        Assert.True(await s.EvalAsync<bool>(sideBySide));
        Assert.Contains("Flow shown: 読む: Excel ファイル -> ", await s.EvalAsync<string>("editorContext().useContext"));
        await s.Page.SetViewportSizeAsync(560, 900);
        Assert.False(await s.EvalAsync<bool>(oneRow));
        Assert.False(await s.EvalAsync<bool>(sideBySide));
        Assert.True(await s.EvalAsync<bool>(fits));

        // One profile: its name is in the flow, and the lists have no headings of their own.
        await s.OpenAsync("#/use/" + Key);
        await Expect(steps.Nth(2)).ToHaveTextAsync("請求書リスクチェック");
        await Expect(s.Page.Locator(".use-kinds")).ToHaveCountAsync(0);

        // Kinds handled without AI share one list, each with its own next step.
        await s.OpenAsync("#/use/Sample/multi-branch-triage-sample");
        await Expect(s.Page.Locator(".use-kinds h3")).ToHaveCountAsync(4);
        await Expect(s.Page.Locator(".use-kinds h3").First).ToHaveTextAsync("AI を使わずに処理します");
        await Expect(s.Page.Locator(".use-kinds > section").First.Locator(".use-then")).ToHaveCountAsync(2);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task OpeningAnotherPipeline_DrawsItsPageOnce()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await s.OpenAsync("#/use/" + Key);
        await Expect(s.Page.Locator("[data-use=try]")).ToBeVisibleAsync();
        await s.EvalAsync<bool>("""
            (() => {
                window.drawn = [];
                new MutationObserver(() => drawn.push([...document.querySelectorAll('#pipeUse .home-actions button')].map(b => b.textContent.trim()).join('+')
                    + '|' + document.querySelectorAll('.use-meanings li').length)).observe(document.getElementById('pipeUse'), { childList: true });
                return true;
            })()
            """);
        foreach (var key in new[] { "Sample/erp/erp-field-mapping-check", "Sample/excel/excel-connector-sample", "Sample/erp/erp-if-batch-resilience", Key })
        {
            await s.EvalAsync<bool>($"(drawn.length = 0, navigateTo('pipeline', '{key}', 'use'), true)");
            await s.Page.WaitForFunctionAsync("() => drawn.length > 0 && !document.getElementById('pipeUse').inert");
            await s.Page.WaitForTimeoutAsync(600);
            var drawn = await s.EvalAsync<string>("drawn.join(' / ')");
            Assert.True(await s.EvalAsync<int>("drawn.length") == 1, $"{key} was drawn more than once: {drawn}");
            Assert.DoesNotContain("|0", drawn);
        }
        await s.AssertNoProblemsAsync();
    }

    /// <summary>Frame by frame: the screen before stays until the pipeline's page is complete. The first one opened used to show the empty editor.</summary>
    [UiFact]
    public async Task OpeningAPipelineFromAnotherScreen_ShowsNothingUnfinished()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        const string record = """
            (() => {
                const seen = q => { const e = document.querySelector(q); return !!e && e.getClientRects().length > 0 && getComputedStyle(e).visibility === 'visible'; };
                window.frames = [];
                const look = () => {
                    const page = seen('#pipelineTitle') ? document.getElementById('pipelineTitle').textContent.trim() + (seen('.pipeline-shell') ? '|edit' : seen('[data-use=try]') || seen('[data-use=run]') ? '|use' : '|blank')
                        : seen('#homeWorkspace') ? 'home@' + Math.round(document.getElementById('homeWorkspace').getBoundingClientRect().left) + ',' + Math.round(document.getElementById('homeWorkspace').getBoundingClientRect().width)
                        : seen('#profileWorkspace') ? 'profile' : 'nothing';
                    if (page !== window.frames.at(-1)) window.frames.push(page);
                    requestAnimationFrame(look);
                };
                look();
                return true;
            })()
            """;
        foreach (var (key, side, first) in new[] { (Key, "use", true), ("Sample/excel/excel-connector-sample", "use", false), ("Sample/log-triage-sample", "edit", true), (Key, "edit", false) })
        {
            if (first)
            {
                await s.OpenAsync("#/home");
                await s.EvalAsync<bool>(record);
            }
            await s.EvalAsync<bool>("navigateTo('home').then(() => true)");
            await Expect(s.Page.Locator("#homeWorkspace")).ToBeVisibleAsync();
            await s.Page.WaitForTimeoutAsync(100);
            await s.EvalAsync<bool>($"(window.frames.length = 0, navigateTo('pipeline', '{key}', '{side}').then(() => true))");
            await s.Page.WaitForTimeoutAsync(800);
            var frames = await s.EvalAsync<string[]>("window.frames");
            // An open that takes less than a frame leaves no trace of Home.
            Assert.True(frames.Length is 1 or 2 && frames[..^1].All(f => f.StartsWith("home@")) && frames[^1].EndsWith("|" + side), $"{key}: {string.Join(" -> ", frames)}");
            Assert.False(await s.EvalAsync<bool>("!!document.querySelector('.is-leaving, .is-arriving') || document.getElementById('homeWorkspace').inert"));
        }
        await s.AssertNoProblemsAsync();
    }

    /// <summary>The first pipeline opened used to put a "New Pipeline" draft into the sidebar and the window title while it was loading.</summary>
    [UiFact]
    public async Task OpeningTheFirstPipeline_ShowsNoDraftOfItsOwn()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await s.OpenAsync("#/home");
        await Expect(s.Page.Locator("#pipelineTree .tree-item").First).ToBeVisibleAsync();
        await s.Page.RouteAsync(new Regex("/api/pipeline-runs"), async route =>
        {
            await Task.Delay(300);
            await route.ContinueAsync();
        });
        await s.EvalAsync<bool>("""
            (() => {
                window.seen = [];
                const note = () => seen.push(document.title, ...[...document.querySelectorAll('#pipelineTree .tree-label')].map(e => e.textContent));
                new MutationObserver(note).observe(document.documentElement, { childList: true, subtree: true });
                return true;
            })()
            """);
        await s.EvalAsync<bool>($"(navigateTo('pipeline', '{Key}', 'use'), true)");
        await Expect(s.Page.Locator("[data-use=try]")).ToBeVisibleAsync();
        Assert.True(await s.EvalAsync<bool>("seen.length > 0"));
        Assert.Equal("", await s.EvalAsync<string>("[...new Set(seen)].filter(x => /New Pipeline/.test(x)).join(' / ')"));

        // A draft the user asked for is still listed.
        await s.EvalAsync<bool>("(newPipelineFromSidebar(), true)");
        await Expect(s.Page.Locator("#pipelineTree .tree-label").First).ToHaveTextAsync("New Pipeline");
        await s.AssertNoProblemsAsync();
    }

    /// <summary>A first load that takes long used to uncover the editor with nothing in it.</summary>
    [UiFact]
    public async Task OpeningSlowly_SaysSo_InsteadOfShowingTheEmptyEditor()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await s.OpenAsync("#/home");
        await Expect(s.Page.Locator("#pipelineTree .tree-item").First).ToBeVisibleAsync();
        var loaded = new TaskCompletionSource();
        await s.Page.RouteAsync(new Regex("/api/pipeline-runs"), async route =>
        {
            await loaded.Task;
            await route.ContinueAsync();
        });
        await s.EvalAsync<bool>($"(navigateTo('pipeline', '{Key}', 'use'), true)");
        await Expect(s.Page.Locator("#pipelineOpening")).ToHaveTextAsync("開いています…");
        await Expect(s.Page.Locator("#pipelineOpening")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#homeWorkspace")).ToBeHiddenAsync();
        await Expect(s.Page.Locator("#pipelineTitle")).ToBeHiddenAsync();

        // Going elsewhere does not have to wait for it.
        await s.EvalAsync<bool>("(navigateTo('home'), true)");
        await Expect(s.Page.Locator("#homeWorkspace")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#pipelineOpening")).ToBeHiddenAsync();
        Assert.False(await s.EvalAsync<bool>("document.getElementById('homeWorkspace').inert"));

        loaded.SetResult();
        await s.EvalAsync<bool>($"(navigateTo('pipeline', '{Key}', 'use'), true)");
        await Expect(s.Page.Locator("[data-use=try]")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#pipelineOpening")).ToBeHiddenAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task LeavingBeforeThePipelineShows_GoesWhereAsked()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await s.OpenAsync("#/home");
        await s.EvalAsync<bool>($"(navigateTo('pipeline', '{Key}', 'use'), navigateTo('history'), true)");
        await s.Page.WaitForTimeoutAsync(1000);
        await Expect(s.Page.Locator("#historyWorkspace")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#homeWorkspace")).ToBeHiddenAsync();
        await Expect(s.Page.Locator("#pipelineWorkspace")).ToBeHiddenAsync();
        Assert.False(await s.EvalAsync<bool>("!!document.querySelector('.is-leaving, .is-arriving')"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task WhileASlowFolderIsCounted_NoOtherStartButtonShows()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await s.OpenAsync("#/use/" + Key);
        await Expect(s.Page.Locator("[data-use=try]")).ToBeVisibleAsync();
        var counted = new TaskCompletionSource();
        await s.Page.RouteAsync("**/api/pipelines/count-input", async route =>
        {
            await counted.Task;
            await route.ContinueAsync();
        });
        await s.EvalAsync<bool>("(navigateTo('pipeline', 'Sample/erp/erp-field-mapping-check', 'use'), true)");
        await Expect(s.Page.Locator(".use-count")).ToHaveTextAsync("ファイルを数えています…"); // The rest of the page does not wait.
        await Expect(s.Page.Locator(".use-meanings li")).ToHaveCountAsync(3);
        await Expect(s.Page.Locator("[data-use=run]")).ToBeHiddenAsync();
        await Expect(s.Page.Locator("[data-use=try]")).ToBeHiddenAsync();
        counted.SetResult();
        await Expect(s.Page.Locator("[data-use=run]")).ToHaveTextAsync("1 件のファイルをチェックする");
        await Expect(s.Page.Locator("[data-use=try]")).ToHaveCountAsync(0);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task TryThree_ThenCheckAll_ShowsResultsWithReasons()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        var sent = await MockBehindLiveAsync(s);
        await s.OpenAsync("#/use/" + Key);
        await s.Page.Locator("[data-use=try]").ClickAsync();
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(3, new() { Timeout = 60_000 });
        Assert.Contains(sent, b => b.Contains("\"trial\":true"));
        Assert.All(sent, b => Assert.Contains("\"mode\":\"live\"", b));

        await s.Page.Locator("[data-use=run]").First.ClickAsync();
        await Expect(All(s)).ToContainTextAsync("24", new() { Timeout = 60_000 });
        Assert.DoesNotContain("\"trial\":true", sent[^1]);
        // Scripts wait for the person, listed one by one.
        await Expect(s.Page.Locator("[data-use=approve]")).ToBeVisibleAsync();

        await s.Page.Locator(".use-line").First.ClickAsync();
        await Expect(s.Page.Locator(".use-detail [data-use=wrong]")).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }

    /// <summary>The part of the switch that lists every result. Results open on those a person has to look at.</summary>
    internal static ILocator All(AppSession s) => s.Page.Locator("[data-use=filter][data-id='']");

    [UiFact]
    public async Task TheResults_AreStillThere_AfterLookingElsewhere()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        var sent = await MockBehindLiveAsync(s);
        await CheckAllAsync(s, Key, 24);
        var judged = sent.Count;
        await s.Page.Locator(".use-tile[data-id*='|']").First.ClickAsync(); // A kind of result; the first tiles are "for you" and "all".
        var listed = await s.Page.Locator(".use-line").CountAsync();
        Assert.InRange(listed, 1, 23);
        await s.Page.Locator(".use-line").First.ClickAsync();

        // Another pipeline has its own page, without these results.
        await s.EvalAsync<bool>("navigateTo('pipeline', 'Sample/multi-branch-triage-sample')");
        await Expect(s.Page.Locator("#pipeUse [data-use=run]").First).ToBeVisibleAsync();
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(0);
        await s.EvalAsync<bool>("navigateTo('home')");
        await s.EvalAsync<bool>($"navigateTo('pipeline', '{Key}')");
        await Expect(All(s)).ToContainTextAsync("24");
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(listed);
        await Expect(s.Page.Locator(".use-item.is-open")).ToHaveCountAsync(1);
        await Expect(s.Page.Locator("#pipeUse")).Not.ToContainTextAsync("分け方を変えました");

        // The Edit side keeps them as well.
        await s.EvalAsync<bool>($"navigateTo('pipeline', '{Key}', 'edit')");
        await s.EvalAsync<bool>("navigateTo('pipeline', 'Sample/multi-branch-triage-sample', 'edit')");
        await s.EvalAsync<bool>($"navigateTo('pipeline', '{Key}', 'edit')");
        await Expect(s.Page.Locator("#batchResultsTbody tr[data-record-idx]")).Not.ToHaveCountAsync(0);

        // And when the page is loaded again. (The server judged with Mock.)
        await s.Page.RouteAsync("**/api/pipeline-runs/*", async route =>
        {
            var response = await route.FetchAsync();
            await route.FulfillAsync(new() { Response = response, Body = Regex.Replace(await response.TextAsync(), "\"mode\"\\s*:\\s*\"mock\"", "\"mode\":\"live\"") });
        });
        await s.OpenAsync("#/use/" + Key);
        await Expect(All(s)).ToContainTextAsync("24");
        Assert.Equal(judged, sent.Count);
        await s.AssertNoProblemsAsync();
    }

    /// <summary>Checks everything and waits for the whole list.</summary>
    private static async Task CheckAllAsync(AppSession s, string key, int count)
    {
        await s.OpenAsync("#/use/" + key);
        await s.Page.Locator("[data-use=run]").First.ClickAsync();
        await Expect(All(s)).ToContainTextAsync(count.ToString(), new() { Timeout = 60_000 });
        await All(s).ClickAsync();
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(count);
    }

    [UiFact]
    public async Task ALongList_CanBeSearched_Ordered_AndSavedAsListed()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await MockBehindLiveAsync(s);
        await CheckAllAsync(s, Key, 24);
        var lines = s.Page.Locator(".use-line");
        var all = await lines.AllInnerTextsAsync();

        // Typed one key at a time: the list is drawn again after each, and the field keeps the focus.
        var id = await s.EvalAsync<string>("kitPipeline.state.runResult.records[5].source");
        await s.Page.Locator("#useSearch").PressSequentiallyAsync(id.ToUpperInvariant());
        await Expect(s.Page.Locator("#useSearch")).ToHaveValueAsync(id.ToUpperInvariant());
        await Expect(s.Page.Locator("#useSearch")).ToBeFocusedAsync();
        var found = await lines.CountAsync();
        Assert.InRange(found, 1, 23);

        // The file holds what is listed, with the reason the page gives.
        var body = "";
        await s.Page.RouteAsync("**/api/pipelines/export-xlsx", r => { body = r.Request.PostData!; return r.ContinueAsync(); }); // Judges nothing, so it may name a live run.
        var download = await s.Page.RunAndWaitForDownloadAsync(() => s.Page.Locator("[data-use=excel]").ClickAsync());
        using (var zip = System.IO.Compression.ZipFile.OpenRead(await download.PathAsync()))
        using (var sheet = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open()))
        {
            var xml = await sheet.ReadToEndAsync();
            Assert.Contains("理由", xml);
            Assert.Equal(found + 1, Regex.Count(xml, "<row "));
        }
        var screen = JsonNode.Parse(body)!["screen"]!;
        Assert.Equal(found, screen["rows"]!.AsArray().Count);
        Assert.All(screen["rows"]!.AsArray(), r => Assert.All(r!["values"]!.AsArray(), v => Assert.False(string.IsNullOrWhiteSpace((string?)v))));

        // A word still being converted (IME) must not be broken off by drawing the page again.
        Assert.True(await s.EvalAsync<bool>("""
            (() => {
              const el = document.querySelector('#useSearch');
              el.value = 'zzz';
              el.dispatchEvent(new InputEvent('input', { bubbles: true, isComposing: true }));
              return el.isConnected && document.querySelectorAll('.use-line').length > 0;
            })()
            """));
        await s.EvalAsync<bool>("document.querySelector('#useSearch').dispatchEvent(new CompositionEvent('compositionend', { bubbles: true }))");
        await Expect(lines).ToHaveCountAsync(0);
        await Expect(s.Page.Locator("[data-use=excel]")).ToBeDisabledAsync();
        await s.Page.Locator("#useSearch").FillAsync("");
        await Expect(lines).ToHaveCountAsync(24);

        await s.Page.Locator("#useSort").SelectOptionAsync("unsure");
        var sure = await s.EvalAsync<int[]>("[...document.querySelectorAll('.use-why small')].map(x => Number(/(\\d+)%/.exec(x.textContent)[1]))");
        Assert.NotEmpty(sure);
        Assert.Equal(sure.Order(), sure);
        await s.Page.Locator("#useSort").SelectOptionAsync("group");
        Assert.Equal(all, await lines.AllInnerTextsAsync());
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task NextWalksTheList_AndEditShowsTheSameResults()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await MockBehindLiveAsync(s);
        await CheckAllAsync(s, Key, 24);
        await s.Page.Locator(".use-tile[data-id*='|']").First.ClickAsync();
        var ids = await s.EvalAsync<string[]>("[...document.querySelectorAll('.use-line')].map(x => x.dataset.id)");
        Assert.InRange(ids.Length, 2, 23);

        await s.Page.Locator(".use-line").First.ClickAsync();
        await Expect(s.Page.Locator("[data-use=prev]")).ToBeDisabledAsync();
        for (var i = 1; i < ids.Length; i++)
        {
            await s.Page.Locator("[data-use=next]").ClickAsync();
            await Expect(s.Page.Locator(".use-item.is-open .use-line")).ToHaveAttributeAsync("data-id", ids[i]);
        }
        await Expect(s.Page.Locator("[data-use=next]")).ToBeDisabledAsync();

        await s.Page.Locator("[data-use=judgement]").ClickAsync();
        await Expect(s.Page.Locator("#recordDetailModal")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#recordDetailPos")).ToHaveTextAsync($"{ids.Length} / {ids.Length}");
        // Over the Use side, which stays where it is. The list follows the dialog.
        await Expect(s.Page.Locator("#pipelineWorkspace")).ToHaveClassAsync(new Regex("is-use"));
        await Expect(s.Page.Locator("#recordDetailModal .modal-footer .btn")).ToHaveCountAsync(1);
        await s.Page.Keyboard.PressAsync("ArrowLeft");
        await Expect(s.Page.Locator("#recordDetailPos")).ToHaveTextAsync($"{ids.Length - 1} / {ids.Length}");
        await s.Page.Keyboard.PressAsync("Escape");
        await Expect(s.Page.Locator("#recordDetailModal")).ToBeHiddenAsync();
        await Expect(s.Page.Locator("#pipelineWorkspace")).ToHaveClassAsync(new Regex("is-use"));
        await Expect(s.Page.Locator(".use-item.is-open .use-line")).ToHaveAttributeAsync("data-id", ids[^2]);

        await s.Page.Locator("[data-use=table]").ClickAsync();
        await Expect(s.Page.Locator("#batchResultsTbody tr")).ToHaveCountAsync(ids.Length);
        await s.Page.Locator("#pipeHandedFilter").ClickAsync();
        await Expect(s.Page.Locator("#batchResultsTbody tr")).ToHaveCountAsync(24);

        // Only a look: going back finds the list as it was, and the pipeline still opens on Use.
        await s.Page.GoBackAsync();
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(ids.Length);

        // The table alone, even while a result is open.
        await s.Page.Locator("[data-use=table]").ClickAsync();
        await Expect(s.Page.Locator("#batchResultsTbody tr")).ToHaveCountAsync(ids.Length);
        await Expect(s.Page.Locator("#recordDetailModal")).ToBeHiddenAsync();
        // Large, because it was the table that was asked for. An ordinary visit to Edit shows the diagram as before.
        await Expect(s.Page.Locator("#pipeDrawer")).ToHaveClassAsync(new Regex("is-expanded"));
        await s.Page.GoBackAsync();
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(ids.Length);
        await Expect(s.Page.Locator("#pipeDrawer")).Not.ToHaveClassAsync(new Regex("is-expanded"));
        Assert.DoesNotContain("edit", await s.EvalAsync<string>("localStorage.getItem('ds.pipeFace') || ''"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task WhatTheAiWrote_CanBeRead()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await MockBehindLiveAsync(s);
        await CheckAllAsync(s, "Sample/ai/llm-review-comment-sample", 6);
        await Expect(s.Page.Locator("#useSearch")).ToHaveCountAsync(0); // Six are read at a glance.

        // About all of them, once, with the step that wrote it.
        await s.Page.Locator(".use-done summary").ClickAsync();
        await Expect(s.Page.Locator(".use-done pre")).ToContainTextAsync("[mock] 6");

        // About one: named by the schema, without the names of fields.
        var blocked = await s.EvalAsync<string>("kitPipeline.state.runResult.records.find(r => r.fields.saferAlternative).recordId");
        await s.Page.Locator($".use-line[data-id='{blocked}']").ClickAsync();
        var wrote = s.Page.Locator(".use-wrote");
        await Expect(wrote).ToContainTextAsync("より安全な代替手順");
        await Expect(wrote).ToContainTextAsync("まずバックアップを取得し");
        await Expect(wrote).Not.ToContainTextAsync("saferAlternative");
        Assert.Contains("まずバックアップを取得し", await s.EvalAsync<string>("useChatContext()"));

        var allowed = await s.EvalAsync<string?>("kitPipeline.state.runResult.records.find(r => !r.fields.saferAlternative && !r.fields.reviewComment)?.recordId ?? null");
        Assert.NotNull(allowed);
        await s.Page.Locator($".use-line[data-id='{allowed}']").ClickAsync();
        await Expect(wrote).ToHaveCountAsync(0);

        // In the table a long comment gets a wide column, so that one row does not fill the screen; a short answer does not.
        await s.EvalAsync<bool>("kitPipeline.state.runResult.records.forEach(r => { if (r.fields.saferAlternative) r.fields.saferAlternative = '再送時の扱いを決めてから着手してください。'.repeat(12); }) ?? true");
        await s.Page.Locator("[data-use=table]").ClickAsync();
        await Expect(s.Page.Locator("#batchResultsTbody td.is-long").First).ToBeVisibleAsync();
        var widths = await s.EvalAsync<double[]>("['td.is-long', 'td.pipe-cell-wrap:not(.is-long)'].map(q => [...document.querySelectorAll('#batchResultsTbody ' + q)].find(x => x.textContent && x.offsetWidth)?.offsetWidth ?? 0)");
        Assert.InRange(widths[0], 430, 580);
        Assert.InRange(widths[1], 1, 345);
        await s.AssertNoProblemsAsync();
    }

    private static JsonArray ReadCases(AppSession s) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(s.Root, "profiles", ProfileKey + ".tests.json")))!["cases"]!.AsArray();

    /// <summary>"Right" says beforehand that it adds a test and to which profile, then what came of it.</summary>
    [UiFact]
    public async Task SayingAResultIsRight_AddsATest_AndUndoTakesItOut()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await MockBehindLiveAsync(s);
        await s.OpenAsync("#/use/" + Key);
        await s.Page.Locator("[data-use=try]").ClickAsync();
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(3, new() { Timeout = 60_000 });
        var before = ReadCases(s).Count;
        await s.Page.Locator(".use-line").First.ClickAsync();
        var told = s.Page.Locator(".use-tested");
        await Expect(told).ToContainTextAsync("「合っている」を押すと");
        await Expect(told).ToContainTextAsync("「請求書リスクチェック」のテストに追加します");
        Assert.Equal(before, ReadCases(s).Count);

        await s.Page.Locator("[data-use=right]").ClickAsync();
        await Expect(told).ToContainTextAsync("「請求書リスクチェック」のテストに追加しました。");
        await Expect(s.Page.Locator(".use-item.is-open .use-mark")).ToHaveTextAsync("合っている (テストに追加済み)");
        var added = ReadCases(s)[^1]!;
        Assert.Equal(before + 1, ReadCases(s).Count);
        var record = JsonNode.Parse(await s.EvalAsync<string>("(() => { const r = window.kitPipeline.state.runResult.records.find(x => x.recordId === document.querySelector('.use-item.is-open .use-line').dataset.id); return JSON.stringify({ text: r.contextText, route: r.execution.route }); })()"))!;
        Assert.Equal(record["text"]!.GetValue<string>(), added["contextText"]!.GetValue<string>());
        Assert.Equal(record["route"]!.GetValue<string>(), added["expectedRoute"]!.GetValue<string>());
        Assert.Contains($"as {added["id"]}", await s.EvalAsync<string>("editorContext().useContext"));

        // Undo leaves the file without it; pressing twice in a row on two results adds both.
        await s.Page.Locator("[data-use=undo]").ClickAsync();
        await Expect(s.Page.Locator("[data-use=right]")).ToBeVisibleAsync();
        Assert.Equal(before, ReadCases(s).Count);
        await s.Page.EvaluateAsync(
            "() => { const lines = () => [...document.querySelectorAll('.use-line')]; document.querySelector('[data-use=right]').click(); lines()[1].click(); document.querySelector('[data-use=right]').click(); }");
        await Expect(s.Page.Locator(".use-mark")).ToHaveTextAsync(["合っている (テストに追加済み)", "合っている (テストに追加済み)"]);
        Assert.Equal(before + 2, ReadCases(s).Count);
        Assert.Equal(before + 2, ReadCases(s).Select(c => c!["id"]!.GetValue<string>()).Distinct().Count());

        // The same content after another check is not added a second time.
        await s.Page.Locator("[data-use=run]").First.ClickAsync();
        await Expect(All(s)).ToContainTextAsync("24", new() { Timeout = 60_000 });
        await Expect(s.Page.Locator(".use-mark")).ToHaveCountAsync(0);
        var id = await s.Page.EvaluateAsync<string>("text => window.kitPipeline.state.runResult.records.find(r => r.contextText === text).recordId", record["text"]!.GetValue<string>());
        await All(s).ClickAsync();
        await s.Page.Locator($".use-line[data-id='{id}']").ClickAsync();
        await s.Page.Locator("[data-use=right]").ClickAsync();
        await Expect(told).ToContainTextAsync("すでに入っているため");
        Assert.Equal(before + 2, ReadCases(s).Count);

        await s.Page.Locator("[data-use=tests]").ClickAsync();
        await s.Page.WaitForFunctionAsync("k => state.view === 'profile' && state.selectedKey === k && state.profileMode === 'tests'", ProfileKey);
        Assert.Equal(before + 2, await s.EvalAsync<int>("state.doc.testSuite.cases.length"));
        Assert.True(await s.Page.EvaluateAsync<bool>("async () => { setMode('mock'); await runCurrentTests(true); const added = state.lastSuiteResult.cases.slice(-2); return added.length === 2 && added.every(x => x.actualRoute === x.expectedRoute); }"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task SayingAResultIsRight_JoinsUnsavedEditsOfTheProfile_AndAFailureIsNotShownAsDone()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await MockBehindLiveAsync(s);
        await s.OpenAsync("#/use/" + Key);
        await s.Page.Locator("[data-use=try]").ClickAsync();
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(3, new() { Timeout = 60_000 });
        var before = ReadCases(s).Count;
        await s.Page.Locator(".use-line").First.ClickAsync();

        await s.Page.RouteAsync("**/api/tests/**", r => r.FulfillAsync(new() { Status = 400, ContentType = "application/json", Body = """{"error":"disk full"}""" }));
        s.AllowProblem("400");
        await s.Page.Locator("[data-use=right]").ClickAsync();
        Assert.Contains("disk full", await s.Page.ToastAsync());
        await Expect(s.Page.Locator("[data-use=right]")).ToBeVisibleAsync();
        await Expect(s.Page.Locator(".use-mark")).ToHaveCountAsync(0);
        await s.Page.UnrouteAsync("**/api/tests/**");

        await s.Page.EvaluateAsync("async k => { await selectProfile(k, { force: true, keepView: true }); state.doc.profile.description = 'edited'; markDirty(true); }", ProfileKey);
        await s.Page.Locator("[data-use=right]").ClickAsync();
        await Expect(s.Page.Locator(".use-tested")).ToContainTextAsync("未保存の変更があるため");
        Assert.Equal(before, ReadCases(s).Count);
        Assert.Equal(before + 1, await s.EvalAsync<int>("state.doc.testSuite.cases.length"));
        Assert.True(await s.EvalAsync<bool>("state.dirty"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task SayingAResultIsWrong_AsksTheAi_AndSavesOnlyAfterTheReview()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await MockBehindLiveAsync(s);
        var file = Path.Combine(s.Root, "profiles", ProfileKey + ".decision.json");
        var before = await File.ReadAllTextAsync(file);
        var profile = JsonNode.Parse(before)!;
        profile["routes"]![0]!["description"] = "振込先が違うときだけ止める";
        var proposal = new
        {
            type = "proposal", proposalKind = "profile", toolId = "p1", profileKey = ProfileKey, text = "止める条件を減らす", profile,
            testSuite = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(s.Root, "profiles", ProfileKey + ".tests.json")))
        };
        var sent = new List<string>();
        await s.Page.RouteAsync("**/api/chat/backends", r => r.FulfillAsync(new()
        {
            ContentType = "application/json", Body = """[{"id":"mock","name":"Mock","available":true,"allowCustomModel":true}]"""
        }));
        await s.Page.RouteAsync("**/api/chat/send", async r =>
        {
            sent.Add(r.Request.PostData ?? "");
            var json = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            object[] events = [new { type = "chat", chatId = "c1" }, proposal, new { type = "done", ok = true }];
            await r.FulfillAsync(new() { ContentType = "text/event-stream", Body = string.Concat(events.Select(e => $"data: {JsonSerializer.Serialize(e, json)}\n\n")) });
        });

        await s.OpenAsync("#/use/" + Key);
        await s.Page.Locator("[data-use=try]").ClickAsync();
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(3, new() { Timeout = 60_000 });
        await s.Page.Locator(".use-line").First.ClickAsync();
        await s.Page.Locator("[data-use=wrong]").ClickAsync();
        await s.Page.Locator("#useWhy").FillAsync("急がない");
        // The chat was never opened before: its AI list has to load first, and the message must still go out.
        await s.Page.Locator("[data-use=to]").First.ClickAsync();

        await Expect(s.Page.Locator(".chat-proposal-accept")).ToBeVisibleAsync();
        Assert.Contains("急がない", Assert.Single(sent));
        await s.Page.Locator(".chat-proposal-accept").ClickAsync();
        await Expect(s.Page.Locator("#confirmModal .use-changes")).ToContainTextAsync("振込先が違うときだけ止める");
        Assert.Equal(before, await File.ReadAllTextAsync(file));

        // Closing with ✕ is a "no", and the change can still be opened again.
        await s.Page.Locator("#confirmModal .modal-head .icon-btn").ClickAsync();
        Assert.Equal(before, await File.ReadAllTextAsync(file));
        await s.Page.Locator(".chat-proposal-accept").ClickAsync();
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        await Expect(s.Page.Locator(".chat-proposal-done")).ToBeVisibleAsync();
        Assert.Contains("振込先が違うときだけ止める", await File.ReadAllTextAsync(file));

        // Only the corrected item is judged again; the others keep their results.
        await s.Page.Locator("[data-use=recheck]").ClickAsync();
        await Expect(s.Page.Locator("[data-use=recheck]")).ToHaveCountAsync(0, new() { Timeout = 60_000 });
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(3);
        await s.AssertNoProblemsAsync();
    }

    /// <summary>Drops or pastes text files the way Explorer and the clipboard do.</summary>
    private static Task HandOverAsync(AppSession s, string type, params string[] names) => s.Page.EvaluateAsync(
        """
        ([type, names]) => {
          const data = new DataTransfer();
          for (const n of names) data.items.add(new File(['請求元: テスト商店\n請求金額: 1,000円'], n));
          const target = document.querySelector('#pipeUse');
          const init = { bubbles: true, cancelable: true };
          if (type === 'paste') target.dispatchEvent(new ClipboardEvent('paste', { ...init, clipboardData: data }));
          else for (const t of ['dragenter', 'dragover', 'drop']) target.dispatchEvent(new DragEvent(t, { ...init, dataTransfer: data }));
        }
        """, new object[] { type, names });

    [UiFact]
    public async Task DroppedFiles_AreCheckedOnce_AndTheSavedInputStays()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        var sent = await MockBehindLiveAsync(s);
        var file = Path.Combine(s.PipelinesDir, Key + ".pipeline.json");
        var before = await File.ReadAllTextAsync(file);
        await s.OpenAsync("#/use/" + Key);
        await Expect(s.Page.Locator("[data-use=try]")).ToBeVisibleAsync();

        // A kind it does not read is refused by name; nothing runs by dropping alone.
        await HandOverAsync(s, "drop", "photo.png");
        await Expect(s.Page.Locator("[data-use=drop-clear]")).ToHaveCountAsync(0);
        await HandOverAsync(s, "drop", "one.txt", "two.txt");
        await Expect(s.Page.Locator(".use-path")).ToHaveTextAsync("one.txt, two.txt");
        await HandOverAsync(s, "paste", "three.txt");
        await Expect(s.Page.Locator(".use-path")).ToContainTextAsync("three.txt");
        Assert.Empty(sent);
        Assert.Contains("for this check only, 3 files", await s.EvalAsync<string>("editorContext().useContext"));

        await s.Page.Locator("[data-use=run]").ClickAsync();
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(3, new() { Timeout = 60_000 });
        await Expect(s.Page.Locator(".use-list")).ToContainTextAsync("テスト商店");
        Assert.Equal(before, await File.ReadAllTextAsync(file));
        Assert.True(await s.EvalAsync<bool>("!kitPipeline.isDirty()"));

        // Back to the usual folder: it offers to check that one, not "again".
        await Expect(s.Page.Locator(".use-head")).ToContainTextAsync("今回だけ");
        await s.Page.Locator("[data-use=drop-clear]").ClickAsync();
        await Expect(s.Page.Locator("[data-use=run]")).ToContainTextAsync("24");
        await s.Page.Locator("[data-use=run]").ClickAsync();
        await Expect(All(s)).ToContainTextAsync("24", new() { Timeout = 60_000 });
        await Expect(s.Page.Locator(".use-head")).Not.ToContainTextAsync("今回だけ");

        // Later, a newer one-time check does not take the place of the last usual one. (The server judged with Mock.)
        await HandOverAsync(s, "drop", "one.txt");
        await s.Page.Locator("[data-use=run]").ClickAsync();
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(1, new() { Timeout = 60_000 });
        await s.Page.RouteAsync("**/api/pipeline-runs*", async route =>
        {
            var response = await route.FetchAsync();
            await route.FulfillAsync(new() { Response = response, Body = Regex.Replace(await response.TextAsync(), "\"mode\"\\s*:\\s*\"mock\"", "\"mode\":\"live\"") });
        });
        await s.Page.RouteAsync("**/api/pipeline-runs/*", async route =>
        {
            var response = await route.FetchAsync();
            await route.FulfillAsync(new() { Response = response, Body = Regex.Replace(await response.TextAsync(), "\"mode\"\\s*:\\s*\"mock\"", "\"mode\":\"live\"") });
        });
        await s.Page.AddInitScriptAsync("sessionStorage.clear()"); // As after starting the app again.
        await s.OpenAsync("#/use/" + Key);
        await Expect(s.Page.Locator("[data-use=last]")).ToHaveCountAsync(2);
        await Expect(s.Page.Locator(".use-hint:has([data-use=last])").First).ToContainTextAsync("24 件");
        await s.Page.Locator("[data-use=last]").Nth(1).ClickAsync();
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(1);
        await Expect(s.Page.Locator(".use-head")).ToContainTextAsync("今回だけ");
        await Expect(s.Page.Locator("[data-use=run]")).ToContainTextAsync("24"); // Not "again": this would read the usual folder.
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task PastedText_IsShownBeforeItIsUsed()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await MockBehindLiveAsync(s);
        await s.OpenAsync("#/use/" + Key);
        await s.Page.Locator("[data-use=paste]").ClickAsync();
        await s.Page.Locator("#usePaste").FillAsync("請求元: 貼り付け商店\n請求金額: 500円");
        await Expect(s.Page.Locator("[data-use=run], [data-use=try]")).ToHaveCountAsync(0); // It would check the usual folder.
        await s.Page.Locator("[data-use=paste-add]").ClickAsync();
        await Expect(s.Page.Locator(".use-path")).ToHaveTextAsync("貼り付けた文章.txt");
        await s.Page.Locator("[data-use=run]").ClickAsync();
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(1, new() { Timeout = 60_000 });
        await Expect(s.Page.Locator(".use-list")).ToContainTextAsync("貼り付け商店");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task Stop_EndsTheCheck_WithoutAnError()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true);
        await MockBehindLiveAsync(s);
        await s.Page.RouteAsync("**/api/pipelines/run-stream", _ => Task.CompletedTask); // Never answers.
        await s.OpenAsync("#/use/" + Key);
        await s.Page.RunAndWaitForRequestAsync(() => s.Page.Locator("[data-use=try]").ClickAsync(),
            "**/api/pipelines/run-stream", new() { Timeout = 60_000 });
        await s.Page.Locator("[data-use=stop]").ClickAsync();
        await Expect(s.Page.Locator("[data-use=try]")).ToBeEnabledAsync();
        await Expect(s.Page.Locator("[data-use=fix], [data-use=stop]")).ToHaveCountAsync(0);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task UseFitsANarrowWindow()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 375, viewportHeight: 812, openOnUseSide: true);
        await s.OpenAsync("#/use/" + Key);
        await Expect(s.Page.Locator("[data-use=try]")).ToBeVisibleAsync();
        Assert.True(await s.EvalAsync<bool>("document.documentElement.scrollWidth <= innerWidth && document.querySelector('.workspace').scrollWidth <= document.querySelector('.workspace').clientWidth"));
        await s.AssertNoProblemsAsync();
    }

    /// <summary>The switch sits beside the name, does not move when the side changes, and leaves the name readable.</summary>
    [UiFact]
    public async Task TheSideSwitch_StaysBesideTheName()
    {
        foreach (var width in new[] { 1700, 1280, 375 }) await CheckSideSwitchAsync(width);
    }

    private async Task CheckSideSwitchAsync(int width)
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: width, openOnUseSide: true);
        await s.OpenAsync("#/use/" + Key);
        await Expect(s.Page.Locator("#pipeUse")).ToBeVisibleAsync();
        await AssertBesideNameAsync();
        var onUse = await s.Page.Locator("#pipeSides").BoundingBoxAsync();

        await s.Page.Locator("[data-pipe-side=edit]").ClickAsync();
        await Expect(s.Page.Locator("#pipeCanvas")).ToBeVisibleAsync();
        await AssertBesideNameAsync();
        var onEdit = await s.Page.Locator("#pipeSides").BoundingBoxAsync();
        if (width > 1000) Assert.Equal(onUse!.X, onEdit!.X, 0);
        Assert.True(await s.EvalAsync<bool>("document.querySelector('.workspace').scrollWidth <= document.querySelector('.workspace').clientWidth"));
        await s.AssertNoProblemsAsync();

        async Task AssertBesideNameAsync()
        {
            var name = await s.Page.Locator("#pipelineTitle").BoundingBoxAsync();
            var sides = await s.Page.Locator("#pipeSides").BoundingBoxAsync();
            Assert.True(name!.Width > 80, $"The name is only {name.Width}px wide.");
            Assert.InRange(sides!.X - (name.X + name.Width), 0, 24);
        }
    }
}
