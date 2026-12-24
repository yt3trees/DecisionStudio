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
    public async Task TryTab_RunButtonStaysOnScreen_AndHidesNothingAtTheEnd()
    {
        await using var s = await OpenAsync();
        var page = s.Page;
        var run = page.Locator("#playRunBtn");
        await ExpectFullyInViewportAsync(run);

        // A tall flow pushes the whole input card below the screen; the button must not go with it.
        await s.EvalAsync<object?>("(document.getElementById('flowCanvasStage').style.minHeight = '900px', null)");
        await ExpectFullyInViewportAsync(run);
        await Expect(page.Locator("#playContextText")).Not.ToBeInViewportAsync();

        await s.EvalAsync<object?>("(document.querySelector('.workspace').scrollTop = 1e6, null)");
        await ExpectFullyInViewportAsync(run);
        Assert.True(await s.EvalAsync<bool>(
            "(() => { const bar = document.getElementById('runBar').getBoundingClientRect(); return ['#playContextText', '#kitRepeatRow'].every(q => { const r = document.querySelector(q).getBoundingClientRect(); return r.bottom <= bar.top || r.top >= bar.bottom; }); })()"),
            "the run bar must not cover the input or the repeat row at the end of the page");

        await s.EvalAsync<object?>("(state.lastExecution = null, null)");
        await run.ClickAsync();
        await page.WaitForFunctionAsync("() => state.lastExecution && !state.playAbort");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task EditTab_HasNoRunBar()
    {
        await using var s = await OpenAsync();
        await s.SwitchTabAsync("editor");
        await Expect(s.Page.Locator("#playRunBtn")).ToBeHiddenAsync();
        await Expect(s.Page.Locator("#runBar")).ToBeHiddenAsync();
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
