using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>The main actions of the profile screen stay on screen on a small display.</summary>
[Collection(UiCollection.Name)]
public sealed class ProfileLayoutTests(BrowserFixture fixture)
{
    private const string ProfileKey = "Sample/finance/invoice-risk-check-ja";

    [UiFact]
    public async Task TryTab_InputRunAndFlowFitOnOneScreen()
    {
        await using var s = await OpenAsync();
        var page = s.Page;
        var input = page.Locator("#playContextText");
        var run = page.Locator("#playRunBtn");
        await ExpectFullyInViewportAsync(input);
        await ExpectFullyInViewportAsync(run);
        await ExpectFullyInViewportAsync(page.Locator("#flowSvg"));
        await Expect(page.Locator("#tab-try #tcQuickButtons .tc-pill-btn").First).ToBeVisibleAsync();
        Assert.True(await s.EvalAsync<bool>(
            "(() => { const r = q => document.querySelector(q).getBoundingClientRect(); const input = r('#playContextText'), run = r('#playRunBtn'); return input.bottom <= r('.canvas-card').top && run.left >= input.right && run.width < input.width / 2 && Math.abs(run.bottom - input.bottom) < 2; })()"),
            "the input comes before the flow, with a normal-width run button at its bottom right");

        await s.EvalAsync<object?>("(state.lastExecution = null, null)");
        await run.ClickAsync();
        await page.WaitForFunctionAsync("() => state.lastExecution && !state.playAbort");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task TryTab_InputGrowsWhileInUse_AndAClickOutsideStillLands()
    {
        await using var s = await OpenAsync();
        var page = s.Page;
        const string height = "document.getElementById('playContextText').offsetHeight";
        var rest = await s.EvalAsync<int>(height);
        await page.Locator("#playContextText").ClickAsync();
        await page.WaitForFunctionAsync($"h => {height} > h", rest);

        // The input folds only after the button is released, so the click reaches what was under the pointer.
        var box = (await page.Locator("#playRunBtn").BoundingBoxAsync())!;
        await s.EvalAsync<object?>("(state.lastExecution = null, null)");
        await page.Mouse.MoveAsync(box.X + box.Width / 2, box.Y + box.Height / 2);
        await page.Mouse.DownAsync();
        Assert.True(await s.EvalAsync<int>(height) > rest, "nothing moves while the button is held down");
        await page.Mouse.UpAsync();
        await page.WaitForFunctionAsync("() => state.lastExecution && !state.playAbort");
        await page.WaitForFunctionAsync($"h => {height} === h", rest);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task TryTab_RepeatIsInTheRunMenu_AndNeedsLive()
    {
        await using var s = await OpenAsync();
        var page = s.Page;
        var items = page.Locator("#kitRepeatMenu [data-repeat]");
        await Expect(items.First).ToBeHiddenAsync();
        await page.Locator("#kitRepeatMenu > summary").ClickAsync();
        await Expect(items).ToHaveCountAsync(2);
        await Expect(items.First).ToBeVisibleAsync();
        await Expect(items.First).ToBeDisabledAsync();
        await page.Keyboard.PressAsync("Escape");
        await Expect(items.First).ToBeHiddenAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ThresholdDraft_OffersRevertOnly_AndTheHeaderSaves()
    {
        await using var s = await OpenAsync();
        var page = s.Page;
        var slider = page.Locator("#thresholdSlider");
        await slider.FillAsync("0.3");
        await slider.DispatchEventAsync("input");
        await slider.DispatchEventAsync("change");
        await Expect(page.Locator("#thresholdDraftHint button")).ToHaveCountAsync(1);
        await Expect(page.Locator("#saveProfileBtn")).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("btn-primary"));
        await page.Locator("#thresholdDraftHint button").ClickAsync();
        await Expect(page.Locator("#thresholdDraftHint")).ToBeHiddenAsync();
        Assert.False(await s.EvalAsync<bool>("state.dirty"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task EditTab_HidesTheInput_AndKeepsTheTestCasesOnTheFlow()
    {
        await using var s = await OpenAsync();
        await s.SwitchTabAsync("editor");
        await Expect(s.Page.Locator("#playRunBtn")).ToBeHiddenAsync();
        await Expect(s.Page.Locator("#playContextText")).ToBeHiddenAsync();
        await Expect(s.Page.Locator("#flowCanvasStage #tcQuickButtons .tc-pill-btn").First).ToBeVisibleAsync();
        await s.SwitchTabAsync("try");
        await Expect(s.Page.Locator("#tab-try #tcQuickButtons .tc-pill-btn").First).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task TestsTab_ListsTheCasesFirst_AndJumpsToTheAnalysis()
    {
        await using var s = await OpenAsync();
        var page = s.Page;
        await s.SwitchTabAsync("tests");
        var analysis = page.Locator("#kitTestsInsights");
        await Expect(analysis.Locator(".kit-card").First).ToBeAttachedAsync();
        Assert.True(await s.EvalAsync<bool>(
            "!!(document.getElementById('testCasesTbody').compareDocumentPosition(document.getElementById('kitTestsInsights')) & Node.DOCUMENT_POSITION_FOLLOWING)"),
            "the case list comes before the analysis");
        await ExpectFullyInViewportAsync(page.Locator("#testCasesTbody tr").Nth(2));

        var jump = page.Locator("#kitInsightsBtn");
        await Expect(jump).ToHaveTextAsync("分析を見る");
        await jump.ClickAsync();
        await Expect(page.Locator("#kitScoreTitle")).ToBeFocusedAsync();
        await Expect(page.Locator("#kitScoreTitle")).ToBeInViewportAsync();
        await s.AssertNoProblemsAsync();
    }

    private async Task<AppSession> OpenAsync()
    {
        var s = await AppSession.StartAsync(fixture, viewportWidth: 1280, viewportHeight: 720);
        await s.OpenAsync();
        await s.SelectProfileAsync(ProfileKey);
        return s;
    }

    private static Task ExpectFullyInViewportAsync(ILocator locator) =>
        Expect(locator).ToBeInViewportAsync(new() { Ratio = 0.99f });
}
