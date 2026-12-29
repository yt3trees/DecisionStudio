using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>"What is this?": the picture on Home, Ask in bulk, From past decisions and AI watch.</summary>
[Collection(UiCollection.Name)]
public sealed class ExplainTests(BrowserFixture fixture)
{
    private static readonly string[] Views = ["home", "ask", "learn", "guard"];

    private static Task ShotAsync(AppSession s, string name)
        => Environment.GetEnvironmentVariable("DECISION_UI_SHOTS") is { Length: > 0 } dir
            ? s.Page.ScreenshotAsync(new() { Path = Path.Combine(dir, name + ".png") })
            : Task.CompletedTask;

    [UiFact]
    public async Task TheButtonOpensThePictureOfItsScreen_AndClosingGivesTheFocusBack()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var box = s.Page.Locator("#explainModal");
        var titles = new HashSet<string>();
        foreach (var view in Views)
        {
            await s.OpenAsync("#/" + view);
            var button = s.Page.Locator($"#{view}ExplainBtn");
            await Expect(button).ToBeVisibleAsync();
            await Expect(box).ToBeHiddenAsync(); // Never by itself.
            await ShotAsync(s, "closed-" + view);

            await button.ClickAsync();
            await Expect(box.Locator(".ex-steps > li")).ToHaveCountAsync(3);
            await Expect(box.Locator(":focus")).ToHaveCountAsync(1);
            titles.Add(await box.Locator("#explainTitle").InnerTextAsync());
            await ShotAsync(s, "explain-" + view);

            if (view == "home") await box.Locator(".modal-head button").ClickAsync();
            else if (view == "ask") await s.Page.Mouse.ClickAsync(5, 5);
            else await s.Page.Keyboard.PressAsync("Escape");
            await Expect(box).ToBeHiddenAsync();
            await Expect(button).ToBeFocusedAsync();
        }
        Assert.Equal(4, titles.Count);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task AskInBulkStartsFromTheSample_WithItsQuestionsReadyWithoutAnAi()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var drafts = new List<string>();
        await s.Page.RouteAsync("**/api/ask/draft", async route =>
        {
            drafts.Add(route.Request.PostData ?? "");
            await route.FulfillAsync(new() { ContentType = "application/json", Body = """{"question":{"kind":"boolean","name":"","instructions":"q"},"drafted":true,"needsMath":false}""" });
        });
        await s.OpenAsync("#/ask");
        await s.Page.Locator("[data-act=sample]").ClickAsync();
        await Expect(s.Page.Locator("#askGrid tbody tr").First).ToBeVisibleAsync();
        Assert.Matches("^#/ask/", await s.EvalAsync<string>("location.hash"));
        await Expect(s.Page.Locator("#askGrid thead th.ask-q")).ToHaveCountAsync(3);
        await Expect(s.Page.Locator("#askGrid thead th.ask-q").Last).ToContainTextAsync("不満はどのくらい強いですか?");
        Assert.Empty(drafts);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ItFitsOnANarrowScreen_InEnglishToo()
    {
        await using var s = await AppSession.StartAsync(fixture, locale: "en-US", viewportWidth: 390, viewportHeight: 1500);
        foreach (var view in Views)
        {
            await s.OpenAsync("#/" + view);
            await s.Page.Locator($"#{view}ExplainBtn").ClickAsync();
            await Expect(s.Page.Locator("#explainModal .ex-steps > li")).ToHaveCountAsync(3);
            var over = await s.EvalAsync<string>("""
                [...document.querySelectorAll('#explainModal *')].filter(e => e.getBoundingClientRect().right > innerWidth + 1).map(e => e.className || e.tagName).join()
                """);
            Assert.Equal("", over);
            await ShotAsync(s, "narrow-" + view);
            await s.Page.Keyboard.PressAsync("Escape");
        }
        await s.Page.SetViewportSizeAsync(1440, 900);
        foreach (var view in Views)
        {
            await s.OpenAsync("#/" + view);
            await s.EvalAsync<string>("(document.documentElement.dataset.colorMode = 'dark')");
            await s.Page.Locator($"#{view}ExplainBtn").ClickAsync();
            await s.Page.WaitForTimeoutAsync(400); // colours fade in
            await ShotAsync(s, "dark-" + view);
            await s.Page.Keyboard.PressAsync("Escape");
        }
        await s.AssertNoProblemsAsync();
    }
}
