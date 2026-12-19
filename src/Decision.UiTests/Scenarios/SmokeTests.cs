using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

[Collection(UiCollection.Name)]
public sealed class SmokeTests(BrowserFixture fixture)
{
    [UiFact]
    public async Task App_LoadsWithoutErrors()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await Expect(s.Page.Locator("#folderTree")).ToBeVisibleAsync();
        s.AssertNoProblems();
    }
}
