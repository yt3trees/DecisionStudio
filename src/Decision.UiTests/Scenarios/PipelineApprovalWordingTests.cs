using System.Text.RegularExpressions;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>A held step is worded by the screen, not by the server's English preview.</summary>
[Collection(UiCollection.Name)]
public sealed class PipelineApprovalWordingTests(BrowserFixture fixture)
{
    [UiFact]
    public async Task PostActions_HeldForApproval_AreWordedInJapanese()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var page = s.Page;
        await s.OpenAsync("#/pipeline/Sample/invoice-risk-batch");
        await page.WaitForFunctionAsync("() => window.kitPipeline?.state?.currentKey === 'Sample/invoice-risk-batch'");
        await page.Locator("#pipelineRunBtn").ClickAsync();
        await page.WaitForFunctionAsync("() => window.kitPipeline.state.runResult && !window.kitPipeline.state.abortController", null, new() { Timeout = 60_000 });
        await page.EvaluateAsync("() => openPostActionResult(window.kitPipeline.state.runResult.postActionResults.findIndex(p => p.status === 'pending_approval'))");

        var card = page.Locator("#pipePostResultsList .pipe-post-result-card.is-pending").First;
        await Expect(card).ToBeVisibleAsync();
        await Expect(card.Locator(".panel-head-actions .badge")).ToHaveTextAsync("承認待ち");
        await Expect(card.Locator("pre")).ToHaveTextAsync(new Regex(@"^\d+ 件のレコードが対象です。承認すると実行します。$"));
        await Expect(page.Locator("#pipelineWorkspace")).Not.ToContainTextAsync("Awaiting confirmation");
        await Expect(page.Locator("#pipelineWorkspace")).Not.ToContainTextAsync("実行確認待ち");
        await s.AssertNoProblemsAsync();
    }
}
