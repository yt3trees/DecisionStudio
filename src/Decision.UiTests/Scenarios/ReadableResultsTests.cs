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
        await Expect(reason.Locator(".rec-reasons > li").First).ToHaveTextAsync("計算区分ごとの上限額を超えている");
        await Expect(reason).ToContainTextAsync("この結論の理由 (3 つ)");
        // The profile names the question that says what the concern is about.
        await Expect(reason.Locator(".rec-reasons > li").Nth(2)).ToContainTextAsync("目的や参加者の説明が曖昧・不自然で、業務との関係を確認できない");
        await Expect(reason.Locator(".rec-reasons > li").Nth(2)).ToContainTextAsync("確信度 60%");
        // What to do next is under the conclusion.
        await Expect(page.Locator(".rec-detail-todo")).ToHaveTextAsync("経理担当が確認する");

        // Every answer with its question and its numbers, once opened. An answer no route reads says so.
        var answers = page.Locator(".rec-answers .rec-qa");
        await Expect(answers).ToHaveCountAsync(3);
        await Expect(answers.First).ToBeHiddenAsync();
        await ShotAsync(s, "detail-closed");
        await page.Locator("summary", new() { HasText = "AI の回答をすべて見る" }).ClickAsync();
        await Expect(answers.First).ToContainTextAsync("「はい」の確率 95.0% (注意 60%、しきい値 75%)");
        await Expect(answers.First.Locator(".result-tag")).ToHaveTextAsync("はい");
        await Expect(answers.Nth(1).Locator(".rec-ans-value")).ToHaveTextAsync("確信度 60%");
        await Expect(answers.Nth(1)).Not.ToContainTextAsync("結論には使っていません");
        await Expect(answers.Nth(2)).ToContainTextAsync("結論には使っていません");
        await Expect(answers.Nth(2).Locator(".result-tag")).ToHaveTextAsync("High");

        var tree = page.Locator(".rec-json-tree");
        // The conclusion and its reasons first, then what it was judged on: the claim, and what a script calculated.
        await Expect(page.Locator(".rec-detail-verdict + .rec-detail-material")).ToHaveCountAsync(1);
        await Expect(page.Locator("#recordDetailVerdict")).ToContainTextAsync("REVIEW (要確認)");
        await Expect(page.Locator(".rec-material-head")).ToHaveTextAsync(["経費申請の内容", "機械チェックの結果計算した結果 (AI は不使用)"]);
        await Expect(tree.First).ToContainTextAsync("接待交際費");
        var check = tree.Nth(1).Locator(".rec-json-row").First;
        await Expect(check).ToContainTextAsync("区分ごとの上限額を超えている");
        await Expect(check.Locator(".result-tag.is-yes")).ToHaveTextAsync("はい");
        // The names of scripts and conditions are only in the tooltip.
        await Expect(check).ToHaveAttributeAsync("title", "checks.overLimit");
        var shown = await page.Locator("#recordDetailBody").InnerTextAsync();
        Assert.All(new[] { "overLimit", "hasConcern", "concernType", "amountYen" }, x => Assert.DoesNotContain(x, shown));
        await Expect(page.Locator(".rec-detail-fields")).ToBeHiddenAsync();
        await ShotAsync(s, "detail");
        await s.EvalAsync<bool>("document.documentElement.setAttribute('data-color-mode', 'dark') ?? true");
        await ShotAsync(s, "detail-dark");

        // Opened in one record, open in the next.
        await page.Locator("summary", new() { HasText = "判定のしくみ" }).ClickAsync();
        await Expect(page.Locator(".rec-how")).ToContainTextAsync("経費精算チェック");
        await page.Locator(".rec-answers summary").First.ClickAsync();
        await Expect(page.Locator(".rec-answers .criteria-list").First).ToBeVisibleAsync();
        await ShotAsync(s, "detail-open");
        await s.EvalAsync<bool>($"openPipelineRecordDetail({at}) ?? true");
        await Expect(page.Locator(".rec-answers .criteria-list").First).ToBeVisibleAsync();

        // Without AI: what the calculation found.
        await s.EvalAsync<bool>($"openPipelineRecordDetail({Records}.findIndex(r => r.source === 'REQ-002')) ?? true");
        await Expect(reason).ToContainTextAsync("この結論の理由");
        await Expect(reason).ToContainTextAsync("同じ内容の申請が過去にある");
        await Expect(page.Locator("#recordDetailVerdict")).ToContainTextAsync("AI は使わず");
        await ShotAsync(s, "detail-no-ai");

        // Checks that an LLM step wrote are not presented as a calculation.
        await s.EvalAsync<bool>($"(kitPipeline.state.pipeline.preprocess.llm = {{ enabled: true, outputSchema: {{ properties: {{ checks: {{}} }} }} }}, openPipelineRecordDetail({at}), true)");
        await Expect(page.Locator(".rec-material-head")).ToHaveCountAsync(0);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ExplainedBy_IsPickedOnTheQuestion_AndFollowsARename()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 1440, viewportHeight: 1000);
        var page = s.Page;
        await s.OpenAsync();
        await s.SelectProfileAsync("Sample/finance/expense-claim-check-ja");
        await s.SwitchTabAsync("editor");
        await s.ShowEditorStepAsync(2);
        const string value = "state.doc.profile.questions[0].explainedBy ?? null";
        Assert.Equal("concernType", await s.EvalAsync<string?>(value));
        var pick = page.Locator("#q-card-0 select[onchange^=updateExplainedBy]");
        await Expect(pick).ToHaveCountAsync(1);
        await Expect(pick.Locator("option")).ToHaveTextAsync(["指定しない (True の基準を出す)", "concernType", "severity"]);
        await Expect(page.Locator("#q-card-1 select[onchange^=updateExplainedBy]")).ToHaveCountAsync(0);

        await s.EvalAsync<bool>("(updateQuestionName(1, 'kindOfConcern'), endQuestionRename(), true)");
        Assert.Equal("kindOfConcern", await s.EvalAsync<string?>(value));
        await Expect(pick).ToHaveValueAsync("kindOfConcern");
        await pick.ScrollIntoViewIfNeededAsync();
        await ShotAsync(s, "explained-by");
        await s.EvalAsync<bool>("(updateExplainedBy(0, ''), 'explainedBy' in state.doc.profile.questions[0])");
        Assert.Null(await s.EvalAsync<string?>(value));
        await s.EvalAsync<bool>("(updateExplainedBy(0, 'kindOfConcern'), removeQuestion(1), true)");
        Assert.Null(await s.EvalAsync<string?>(value));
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
        await UseTests.All(s).ClickAsync(new() { Timeout = 60_000 });
        await Expect(page.Locator(".use-line")).ToHaveCountAsync(7);

        // Only the results that occurred, and all of them.
        Assert.Equal(7, await s.EvalAsync<int>("[...document.querySelectorAll('.use-tile:not([data-id=mine], [data-id=\"\"]) b')].reduce((n, b) => n + Number(b.textContent), 0)"));
        Assert.Equal(0, await s.EvalAsync<int>("[...document.querySelectorAll('.use-tile b')].filter(b => b.textContent === '0').length"));
        await Expect(page.Locator(".use-line", new() { HasText = "展示会ランチ代" })).ToContainTextAsync("同じ内容の申請が過去にある");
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
        await page.Locator(".use-line", new() { HasText = "展示会ランチ代" }).ClickAsync();
        await ShotAsync(s, "use-open");

        // A failure is said before the results.
        await s.EvalAsync<int>(finish.Replace("FAIL", "true"));
        await Expect(rest).ToHaveTextAsync($"ほかに行ったこと: {steps - 1} 件完了");
        await Expect(page.Locator(".use-top .use-done")).ToContainTextAsync("disk full");
        await s.AssertNoProblemsAsync();
    }
}
