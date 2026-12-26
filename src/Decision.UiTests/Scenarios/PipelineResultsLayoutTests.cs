using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>The results table shows without scrolling, and a record says why it got its route.</summary>
[Collection(UiCollection.Name)]
public sealed class PipelineResultsLayoutTests(BrowserFixture fixture)
{
    private const string Pipeline = "Sample/invoice-risk-batch";

    [UiFact]
    public async Task Rows_AreVisibleWithBannerAndTrail_AtTheStandardDrawerHeight()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var page = s.Page;
        await RunPipelineAsync(s);

        await page.EvaluateAsync("() => window.selectPipelineRecord(0)");
        await Expect(page.Locator("#pipeTrail")).ToBeVisibleAsync();
        await Expect(page.Locator("#pipeResultsPendingBanner")).ToBeVisibleAsync();
        await Expect(page.Locator("#kitRunProgress")).ToBeEmptyAsync();

        // The header and three rows sit inside the drawer and above the trail strip.
        Assert.True(await page.EvaluateAsync<bool>("""
            () => {
              const rect = q => document.querySelector(q).getBoundingClientRect();
              const body = rect('#pipeDrawer .pipe-drawer-body');
              const bottom = Math.min(body.bottom, rect('#pipeTrail').top);
              return rect('#pipeResultsThead').top >= body.top && rect('#batchResultsTbody tr:nth-child(3)').bottom <= bottom + 0.5;
            }
            """));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task BranchedRun_KeepsChipsOnOneLine_AndTheHeaderAboveTheTrail()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 1280, viewportHeight: 720);
        var page = s.Page;
        await RunPipelineAsync(s, "Sample/multi-branch-triage-sample");

        await page.EvaluateAsync("() => window.selectPipelineRecord(0)");
        await Expect(page.Locator("#pipeTrail")).ToBeVisibleAsync();
        await Expect(page.Locator("#pipeResultsPendingBanner")).ToBeVisibleAsync();

        Assert.True(await page.EvaluateAsync<bool>("""
            () => {
              const rect = q => document.querySelector(q).getBoundingClientRect();
              return rect('#pipeResultsThead').top >= rect('#pipeDrawer .pipe-drawer-body').top
                && rect('#pipeResultsThead').bottom <= rect('#pipeTrail').top + 0.5;
            }
            """));
        Assert.Equal(1, await page.EvaluateAsync<int>("() => new Set([...document.querySelectorAll('.pipe-branch-filter-bar button')].map(b => b.offsetTop)).size"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task Distribution_StartsClosed_AndStaysOpenAfterReload()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var page = s.Page;
        await RunPipelineAsync(s);

        var toggle = page.Locator("#kitHistToggle");
        var hist = page.Locator("#kitHist");
        await Expect(toggle).ToHaveAttributeAsync("aria-expanded", "false");
        await Expect(hist).ToBeHiddenAsync();
        await toggle.ClickAsync();
        await Expect(toggle).ToHaveAttributeAsync("aria-expanded", "true");
        await Expect(hist.Locator(".kit-hist")).ToBeVisibleAsync();

        await s.OpenAsync();
        await OpenPipelineAsync(s);
        await LoadSavedRunAsync(s);
        await Expect(toggle).ToHaveAttributeAsync("aria-expanded", "true");
        await Expect(hist.Locator(".kit-hist")).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task SummaryRoute_FiltersTheTable_AndASecondPressClearsIt()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var page = s.Page;
        await RunPipelineAsync(s);

        var rows = page.Locator("#batchResultsTbody tr");
        var total = await page.EvaluateAsync<int>("() => window.kitPipeline.state.runResult.records.length");
        var hold = await page.EvaluateAsync<int>("() => window.kitPipeline.state.runResult.routeCounts.hold");
        var chip = page.Locator("#batchSummaryBar [data-route=\"hold\"]");
        await Expect(rows).ToHaveCountAsync(total);
        await Expect(chip).ToContainTextAsync("HOLD (支払保留)");

        await chip.ClickAsync();
        await Expect(chip).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(rows).ToHaveCountAsync(hold);
        await Expect(chip).ToBeFocusedAsync();

        await chip.ClickAsync();
        await Expect(chip).ToHaveAttributeAsync("aria-pressed", "false");
        await Expect(rows).ToHaveCountAsync(total);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task RecordReason_ComesFromTheVersionThatJudged()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var page = s.Page;
        await RunPipelineAsync(s);

        var reason = page.Locator("#recordDetailReason");
        var how = page.Locator("#recordDetailModal .rec-how");
        await OpenFirstHoldRecordAsync(s);
        await Expect(reason).ToContainTextAsync("この結論の理由");
        await Expect(how).ToContainTextAsync("input.checks.bankMatchesMaster");

        // Change the condition after the run, save, and reload so that nothing is cached.
        await page.EvaluateAsync("""
            async () => {
              const url = '/api/profiles/Sample/finance/invoice-risk-check-ja';
              const doc = await (await fetch(url)).json();
              doc.profile.routes[0].condition.any.push({ input: 'checks.addedLater', operator: 'eq', stringValue: 'true' });
              const res = await fetch(url, { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ profile: doc.profile, testSuite: doc.testSuite }) });
              if (!res.ok) throw new Error(await res.text());
            }
            """);
        await s.OpenAsync();
        await OpenPipelineAsync(s);
        await LoadSavedRunAsync(s);
        await OpenFirstHoldRecordAsync(s);
        await Expect(how).ToContainTextAsync("input.checks.bankMatchesMaster");
        await Expect(how).Not.ToContainTextAsync("addedLater");
        await s.AssertNoProblemsAsync();
    }

    private static async Task OpenPipelineAsync(AppSession s, string key = Pipeline)
    {
        var page = s.Page;
        await page.Locator("#viewTabPipeline").ClickAsync();
        await page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized && !document.getElementById('pipelineWorkspace').classList.contains('hidden')");
        await page.Locator($"#pipelineTree .tree-item:has(.tree-label[title$=\"{key}\"])").First.ClickAsync();
        await page.WaitForFunctionAsync("k => window.kitPipeline.state.currentKey === k", key);
    }

    private static async Task RunPipelineAsync(AppSession s, string key = Pipeline)
    {
        await s.OpenAsync();
        await OpenPipelineAsync(s, key);
        await s.Page.Locator("#pipelineWorkspace .page-actions .split-btn button").First.ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline.state.runResult && !window.kitPipeline.state.abortController");
        await Expect(s.Page.Locator("#batchResultsTbody tr").Nth(2)).ToBeVisibleAsync();
    }

    private static async Task LoadSavedRunAsync(AppSession s)
    {
        var page = s.Page;
        await page.Locator("#pipeDrawer [data-subtab=\"results\"]").ClickAsync();
        var options = page.Locator("#pipelineRunHistorySelect option");
        await Expect(options.Nth(1)).ToBeAttachedAsync();
        await page.Locator("#pipelineRunHistorySelect").SelectOptionAsync((await options.Nth(1).GetAttributeAsync("value"))!);
        await Expect(page.Locator("#batchResultsTbody tr").Nth(2)).ToBeVisibleAsync();
    }

    private static async Task OpenFirstHoldRecordAsync(AppSession s)
    {
        await s.Page.Locator("#batchResultsTbody tr")
            .Filter(new() { HasTextRegex = new Regex("HOLD") }).First
            .Locator("td.mono").First.ClickAsync();
        await Expect(s.Page.Locator("#recordDetailModal")).ToBeVisibleAsync();
    }
}
