using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>Opening results one after another keeps the board still and the expanded results open.</summary>
[Collection(UiCollection.Name)]
public sealed class PipelineResultSelectionTests(BrowserFixture fixture)
{
    [UiFact]
    public async Task Board_SelectingResults_KeepsCardsStill_AndEscClosesOnlyTheDetail()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var page = s.Page;
        await page.AddInitScriptAsync("localStorage.setItem('ds.pipeResultsView', 'board')");
        await s.OpenAsync();
        await page.Locator("#viewTabPipeline").ClickAsync();
        await page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized && !document.getElementById('pipelineWorkspace').classList.contains('hidden')");
        await page.Locator("#pipelineTree .tree-item:has(.tree-label[title$=\"Sample/invoice-risk-batch\"])").First.ClickAsync();
        await page.WaitForFunctionAsync("() => window.kitPipeline.state.currentKey === 'Sample/invoice-risk-batch'");
        await page.Locator("#pipelineWorkspace .page-actions .split-btn button").First.ClickAsync();
        await page.WaitForFunctionAsync("() => window.kitPipeline.state.runResult && !window.kitPipeline.state.abortController");
        var cards = page.Locator(".kit-bcard[data-idx]");
        await Expect(cards.First).ToBeVisibleAsync();

        var drawer = page.Locator("#pipeDrawer");
        var detail = page.Locator("#recordDetailModal");
        await page.Locator("#pipeResultsExpand").ClickAsync();
        await Expect(drawer).ToHaveClassAsync(new Regex("is-expanded"));

        // Only the selection moves: the cards are not rebuilt, so none of them jumps.
        await page.EvaluateAsync("() => document.querySelectorAll('.kit-bcard').forEach(c => { c.kept = true; })");
        await cards.First.ClickAsync();
        await Expect(detail).ToBeVisibleAsync();
        await page.Keyboard.PressAsync("ArrowRight");
        await Expect(cards.Nth(1)).ToHaveClassAsync(new Regex("is-selected"));
        await Expect(page.Locator(".kit-bcard.is-selected")).ToHaveCountAsync(1);
        Assert.True(await page.EvaluateAsync<bool>("() => [...document.querySelectorAll('.kit-bcard')].every(c => c.kept)"));

        await page.Keyboard.PressAsync("Escape");
        await Expect(detail).ToBeHiddenAsync();
        await Expect(drawer).ToHaveClassAsync(new Regex("is-expanded"));
        await page.Keyboard.PressAsync("Escape");
        await Expect(drawer).Not.ToHaveClassAsync(new Regex("is-expanded"));
        await s.AssertNoProblemsAsync();
    }
}
