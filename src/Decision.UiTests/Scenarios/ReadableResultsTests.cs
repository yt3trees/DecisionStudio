using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>Results are told in the words of the profile, not in field names and conditions.</summary>
[Collection(UiCollection.Name)]
public sealed class ReadableResultsTests(BrowserFixture fixture)
{
    private const string Key = "Sample/multi-branch-triage-sample";
    private const string Records = "kitPipeline.state.runResult.records";

    private static Task ShotAsync(AppSession s, string name) =>
        Environment.GetEnvironmentVariable("DECISION_UI_SHOTS") is { Length: > 0 } dir
            ? s.Page.ScreenshotAsync(new() { Path = Path.Combine(dir, name + ".png") })
            : Task.CompletedTask;

    [UiFact]
    public async Task RecordDetail_TellsWhatDecided_AndNamesTheInput()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 1440, viewportHeight: 1000);
        var page = s.Page;
        await s.OpenAsync("#/pipeline/" + Key);
        await page.Locator("#pipelineWorkspace .page-actions .split-btn button").First.ClickAsync();
        await page.WaitForFunctionAsync("() => window.kitPipeline.state.runResult && !window.kitPipeline.state.abortController");

        // The checks are listed by name and without a color: "the amounts match" is not a warning.
        var checks = page.Locator("#batchResultsTbody tr").First.Locator(".pipe-json-chip").First;
        await Expect(checks).ToHaveTextAsync("はい: 申請額が領収書の金額と一致する");
        await Expect(checks).ToHaveClassAsync("pipe-json-chip ");
        await Expect(page.Locator("#pipeResultsThead")).ToContainTextAsync("前処理で計算した検査結果");
        await ShotAsync(s, "table");

        var at = await s.EvalAsync<int>(Records + ".findIndex(r => r.recordId && r.source === 'REQ-004')");
        // As a live model answered: above the limit, and the explanation is vague.
        await s.EvalAsync<bool>($$"""
            (() => {
              const ex = {{Records}}[{{at}}].execution;
              Object.assign(ex, { route: 'review', routeLabel: 'REVIEW (要確認)', routeColor: 'warn', primaryProbability: 0.95 });
              ex.answers = [
                { kind: 'boolean', name: 'hasConcern', probability: 0.95 },
                { kind: 'choice', name: 'concernType', value: 'vague-explanation', confidence: 0.47, probabilities: { 'personal-use': 0.34, 'vague-explanation': 0.6, 'excessive-entertainment': 0.04, none: 0.02 } },
                { kind: 'score', name: 'severity', level: 'High', score: 2.47, confidence: 0.51, probabilities: { Low: 0.04, Medium: 0.45, High: 0.51 } }];
              openPipelineRecordDetail({{at}});
              return true;
            })()
            """);
        var reason = page.Locator("#recordDetailReason");
        await Expect(reason.Locator(".rec-reasons > li")).ToHaveCountAsync(3);
        await Expect(reason.Locator(".rec-reasons > li").First).ToContainTextAsync("区分ごとの上限額を超えている: はい");
        await Expect(reason.Locator(".rec-reasons > li").Nth(2).Locator(".rec-ans-value")).ToHaveTextAsync("はい 95%");
        await Expect(reason).ToContainTextAsync("「はい」の確率 95.0% (注意 60%、しきい値 75%)");
        // Each answer once, with the probability its list of choices shows.
        await Expect(page.Locator(".rec-answers .rec-ans")).ToHaveCountAsync(2);
        await Expect(page.Locator(".rec-answers .rec-ans-value").First).ToHaveTextAsync("60%");

        var tree = page.Locator(".rec-json-tree");
        // The conclusion and its reasons first, then what it was judged on: the claim, and what a script calculated.
        await Expect(page.Locator(".rec-detail-verdict + .rec-detail-material")).ToHaveCountAsync(1);
        await Expect(page.Locator("#recordDetailVerdict")).ToContainTextAsync("REVIEW (要確認)");
        await Expect(page.Locator(".rec-material-head")).ToHaveTextAsync(["経費申請の内容", "機械チェックの結果計算した結果 (AI は不使用)"]);
        await Expect(tree.First).ToContainTextAsync("接待交際費");
        var check = tree.Nth(1).Locator(".rec-json-row").First;
        await Expect(check).ToContainTextAsync("区分ごとの上限額を超えている");
        await Expect(check.Locator(".rec-json-bool")).ToHaveTextAsync("はい");
        // The names of scripts and conditions are only in the tooltip.
        await Expect(check).ToHaveAttributeAsync("title", "checks.overLimit");
        var shown = await page.Locator("#recordDetailBody").InnerTextAsync();
        Assert.All(new[] { "overLimit", "hasConcern", "concernType", "amountYen" }, x => Assert.DoesNotContain(x, shown));
        await Expect(page.Locator(".rec-detail-fields")).ToBeHiddenAsync();
        await ShotAsync(s, "detail");
        await s.EvalAsync<bool>("document.documentElement.setAttribute('data-color-mode', 'dark') ?? true");
        await ShotAsync(s, "detail-dark");

        // Opened in one record, open in the next.
        await page.Locator(".rec-answers summary").First.ClickAsync();
        await Expect(page.Locator(".rec-answers .criteria-list").First).ToBeVisibleAsync();
        await ShotAsync(s, "detail-open");
        await s.EvalAsync<bool>($"openPipelineRecordDetail({at}) ?? true");
        await Expect(page.Locator(".rec-answers .criteria-list").First).ToBeVisibleAsync();

        // Without AI: what the calculation found.
        await s.EvalAsync<bool>($"openPipelineRecordDetail({Records}.findIndex(r => r.source === 'REQ-002')) ?? true");
        await Expect(reason).ToContainTextAsync("この分岐になった理由");
        await Expect(reason).ToContainTextAsync("同じ内容の申請が過去にある: はい");
        await Expect(page.Locator("#recordDetailVerdict")).ToContainTextAsync("AI は使わず");
        await ShotAsync(s, "detail-no-ai");

        // Checks that an LLM step wrote are not presented as a calculation.
        await s.EvalAsync<bool>($"(kitPipeline.state.pipeline.preprocess.llm = {{ enabled: true, outputSchema: {{ properties: {{ checks: {{}} }} }} }}, openPipelineRecordDetail({at}), true)");
        await Expect(page.Locator(".rec-material-head")).ToHaveCountAsync(0);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task UseSide_PutsTheResultsBeforeFinishedSteps()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 1600, viewportHeight: 1000, openOnUseSide: true);
        var page = s.Page;
        await UseTests.MockBehindLiveAsync(s);
        await s.OpenAsync("#/use/" + Key);
        await page.Locator("[data-use=run]").First.ClickAsync();
        await Expect(page.Locator(".use-line")).ToHaveCountAsync(7, new() { Timeout = 60_000 });

        // Only the results that occurred, and all of them.
        Assert.Equal(7, await s.EvalAsync<int>("[...document.querySelectorAll('.use-tile b')].slice(1).reduce((n, b) => n + Number(b.textContent), 0)"));
        Assert.Equal(0, await s.EvalAsync<int>("[...document.querySelectorAll('.use-tile b')].filter(b => b.textContent === '0').length"));
        await Expect(page.Locator(".use-line", new() { HasText = "展示会ランチ代" })).ToContainTextAsync("同じ内容の申請が過去にある: はい");
        // Not every field of this condition has a description, so the branch speaks for itself.
        await Expect(page.Locator(".use-line", new() { HasText = "取引先訪問の電車代" })).ToContainTextAsync("3,000円未満かつ領収書ありの経費");

        const string finish = """
            (() => {
              const all = kitPipeline.state.runResult.postActionResults;
              all.forEach((p, i) => { p.status = 'ok'; p.outputText = p.outputPreview = ''; p.logs = []; });
              if (FAIL) Object.assign(all[0], { status: 'error', errorMessage: 'disk full' });
              renderUse();
              return all.length;
            })()
            """;
        var steps = await s.EvalAsync<int>(finish.Replace("FAIL", "false"));
        var rest = page.Locator(".use-rest summary");
        await Expect(rest).ToHaveTextAsync($"チェックの後に行ったこと: {steps} 件完了");
        await Expect(page.Locator(".use-done")).ToBeHiddenAsync();
        Assert.True(await s.EvalAsync<bool>("!!(document.querySelector('.use-results').compareDocumentPosition(document.querySelector('.use-rest')) & Node.DOCUMENT_POSITION_FOLLOWING)"));
        await ShotAsync(s, "use");

        // A failure is said before the results.
        await s.EvalAsync<int>(finish.Replace("FAIL", "true"));
        await Expect(rest).ToHaveTextAsync($"ほかに行ったこと: {steps - 1} 件完了");
        await Expect(page.Locator(".use-main > section:not(.use-results) .use-done")).ToContainTextAsync("disk full");
        await s.AssertNoProblemsAsync();
    }
}
