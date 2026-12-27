using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>Whether what reaches a profile has the shape it declares: where the two are connected, and beside the results.</summary>
[Collection(UiCollection.Name)]
public sealed class InputMatchTests(BrowserFixture fixture)
{
    private const string Key = "Sample/multi-branch-triage-sample";

    // The key the profile reads is renamed, and the amount becomes text.
    private const string Break = """
        (() => {
          const box = document.getElementById('pipePreScript');
          box.value = box.value.replace('overLimit = $overLimit', 'limitOver = $overLimit').replace('amountYen = $_.amount', 'amountYen = "$($_.amount)"');
          box.dispatchEvent(new Event('input', { bubbles: true }));
          return box.value.includes('limitOver') && box.value.includes('"$($_.amount)"');
        })()
        """;

    private static Task ShotAsync(AppSession s, string name) =>
        Environment.GetEnvironmentVariable("DECISION_UI_SHOTS") is { Length: > 0 } dir
            ? s.Page.ScreenshotAsync(new() { Path = Path.Combine(dir, name + ".png") })
            : Task.CompletedTask;

    [UiFact]
    public async Task Branch_TellsWhichFieldsArrive_AndTheResultsWarn()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 1600, viewportHeight: 1000);
        var page = s.Page;
        await s.OpenAsync("#/pipeline/" + Key);
        await page.Locator("#pipeCanvas [onclick*=\"selectPipelineNode('branch', 'b2')\"]").First.ClickAsync();

        // Only the profile that takes JSON has something to compare.
        var tag = page.Locator("#pipeCanvas [data-match]");
        await Expect(tag).ToHaveTextAsync("入力 未確認");
        var panel = page.Locator("[data-input-match='2']");
        await Expect(panel).ToContainTextAsync("まだ確かめていません");
        await panel.GetByRole(AriaRole.Button, new() { Name = "前処理テストで確かめる" }).ClickAsync();
        await Expect(tag).ToHaveTextAsync("入力 ✓", new() { Timeout = 60_000 });
        await Expect(panel).ToContainTextAsync("合っています (1 件で確認)");
        var limit = panel.Locator("[data-match-path='checks.overLimit']");
        await Expect(limit).ToContainTextAsync("区分ごとの上限額を超えている");
        await Expect(limit.Locator("td").Nth(1)).ToHaveTextAsync("はい");
        await Expect(limit.Locator("td").Nth(2)).ToHaveTextAsync("✓");
        // The part of a description written for the AI is in the tooltip only.
        var purpose = panel.Locator("[data-match-path='claim.purpose'] td").First;
        await Expect(purpose.Locator("span")).ToHaveTextAsync("目的");
        await Expect(purpose.Locator("span")).ToHaveAttributeAsync("title", new System.Text.RegularExpressions.Regex("書く決まり"));
        await panel.ScrollIntoViewIfNeededAsync();
        await ShotAsync(s, "match-ok");

        // A change puts it back to "not checked", and the next test names what broke.
        Assert.True(await s.EvalAsync<bool>(Break));
        await Expect(tag).ToHaveTextAsync("入力 未確認");
        await Expect(panel).ToContainTextAsync("前に確かめた後で変更がありました");
        await panel.GetByRole(AriaRole.Button, new() { Name = "前処理テストで確かめる" }).ClickAsync();
        await Expect(tag).ToHaveTextAsync("入力 ⚠ 2", new() { Timeout = 60_000 });
        await Expect(limit.Locator("td").Nth(2)).ToContainTextAsync("届いていません");
        await Expect(panel.Locator("[data-match-path='claim.amountYen'] td").Nth(2)).ToContainTextAsync("数値のはずが、文字で届きました");
        Assert.Contains("checks.overLimit missing", await s.EvalAsync<string>("chatPipelineBridge.getContext().inputCheck"));
        await panel.ScrollIntoViewIfNeededAsync();
        await ShotAsync(s, "match-bad");

        await page.Locator("#pipelineWorkspace .page-actions .split-btn button").First.ClickAsync();
        await page.WaitForFunctionAsync("() => window.kitPipeline.state.runResult && !window.kitPipeline.state.abortController");
        var banner = page.Locator("#pipeResultsMatchBanner");
        await Expect(banner).ToContainTextAsync("1 件で、入力がプロファイルの受け取る形と合っていません");
        await Expect(page.Locator("#batchResultsTbody .match-mark")).ToHaveCountAsync(1);
        await ShotAsync(s, "match-results");
        await s.EvalAsync<bool>("openPipelineRecordDetail(kitPipeline.state.runResult.records.findIndex(r => r.source === 'REQ-004')) ?? true");
        await Expect(page.Locator(".match-record li")).ToHaveCountAsync(2);
        await Expect(page.Locator(".match-record")).ToContainTextAsync("区分ごとの上限額を超えている (checks.overLimit): 届いていません");
        await ShotAsync(s, "match-detail");
        await page.Keyboard.PressAsync("Escape");
        await banner.GetByRole(AriaRole.Button).ClickAsync();
        Assert.Equal("b2", await s.EvalAsync<string>("kitPipeline.state.sel.path"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task UseSide_WarnsAndLeadsToTheConnection()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 1600, viewportHeight: 1000, openOnUseSide: true);
        var page = s.Page;
        await UseTests.MockBehindLiveAsync(s);
        await s.OpenAsync("#/use/" + Key);
        await page.Locator("[data-use=run]").First.ClickAsync();
        await UseTests.All(s).ClickAsync(new() { Timeout = 60_000 });
        await Expect(page.Locator(".use-line")).ToHaveCountAsync(7);
        await Expect(page.Locator(".use-match")).ToHaveCountAsync(0);

        await s.EvalAsync<bool>("""
            (() => {
              const r = kitPipeline.state.runResult.records.find(x => x.source === 'REQ-004');
              r.execution.inputProblems = [{ path: 'checks.overLimit', code: 'missing' }];
              renderUse();
              return true;
            })()
            """);
        await Expect(page.Locator(".use-match")).ToContainTextAsync("区分ごとの上限額を超えている (checks.overLimit): 届いていません");
        await page.Locator(".use-line", new() { HasText = "高額会食費の申請" }).ClickAsync();
        await Expect(page.Locator(".match-record")).ToBeVisibleAsync();
        await ShotAsync(s, "match-use");
        await page.Locator("[data-use=fix-input]").ClickAsync();
        await Expect(page.Locator("[data-input-match='2']")).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }
}
