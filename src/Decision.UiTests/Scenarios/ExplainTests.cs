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
    public async Task ThePictureIsThereAtFirst_StaysClosedOnceClosed_AndComesBackWithTheButton()
    {
        await using var s = await AppSession.StartAsync(fixture);
        foreach (var view in Views)
        {
            await s.OpenAsync("#/" + view);
            var box = s.Page.Locator($"#{view}Explain");
            var button = s.Page.Locator($"#{view}ExplainBtn");
            await Expect(box.Locator(".ex-steps > li")).ToHaveCountAsync(3);
            await Expect(button).ToHaveAttributeAsync("aria-expanded", "true");
            await ShotAsync(s, "explain-" + view);

            await box.Locator("[data-explain=close]").ClickAsync();
            await Expect(box).ToBeHiddenAsync();
            await Expect(button).ToBeFocusedAsync();
            await s.OpenAsync("#/" + view);
            await Expect(button).ToHaveAttributeAsync("aria-expanded", "false");
            await Expect(box).ToBeHiddenAsync();
            await ShotAsync(s, "closed-" + view);

            await button.ClickAsync();
            await Expect(box).ToBeVisibleAsync();
        }
    }

    [UiFact]
    public async Task ItMakesWayWhenWorkBegins_AndCanStillBeOpened()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync("#/ask");
        await Expect(s.Page.Locator("#askExplain")).ToBeVisibleAsync();
        await s.Page.Locator("#askPaste").FillAsync("会計で 15 分待った\n店員さんが親切だった");
        await s.Page.Locator("[data-form=paste] button").ClickAsync();
        await Expect(s.Page.Locator("#askGrid tbody tr")).ToHaveCountAsync(2);
        await Expect(s.Page.Locator("#askExplain")).ToBeHiddenAsync();
        await s.Page.Locator("#askExplainBtn").ClickAsync();
        await Expect(s.Page.Locator("#askExplain")).ToBeVisibleAsync();
        await ShotAsync(s, "explain-ask-work");
    }

    [UiFact]
    public async Task AskInBulkStartsFromTheSample_AndOnlyTheWordsOfItsQuestionsGoToAnAi()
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
        await Expect(s.Page.Locator("#askGrid thead th.ask-q").Last).ToHaveTextAsync(new System.Text.RegularExpressions.Regex("^q"));
        Assert.Equal(3, drafts.Count);
        Assert.All(drafts, d => Assert.Contains("\"id\":null", d));
    }

    [UiFact]
    public async Task ItFitsOnANarrowScreen_InEnglishToo()
    {
        await using var s = await AppSession.StartAsync(fixture, locale: "en-US", viewportWidth: 390, viewportHeight: 1500);
        foreach (var view in Views)
        {
            await s.OpenAsync("#/" + view);
            await Expect(s.Page.Locator($"#{view}Explain")).ToContainTextAsync("3");
            var over = await s.EvalAsync<string>($$"""
                [...document.querySelectorAll('#{{view}}Explain, #{{view}}Explain *')].filter(e => e.getBoundingClientRect().right > innerWidth + 1).map(e => e.className || e.tagName).join()
                """);
            Assert.Equal("", over);
            await ShotAsync(s, "narrow-" + view);
        }
        await s.Page.SetViewportSizeAsync(1440, 900);
        foreach (var view in Views)
        {
            await s.OpenAsync("#/" + view);
            await s.EvalAsync<string>("(document.documentElement.dataset.colorMode = 'dark')");
            await Expect(s.Page.Locator($"#{view}Explain")).ToBeVisibleAsync();
            await s.Page.WaitForTimeoutAsync(400); // colours fade in
            await ShotAsync(s, "dark-" + view);
        }
    }
}
