using System.Text.Json;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>The menu on Ask in bulk and From past decisions that shows and changes the AI that writes for you.</summary>
[Collection(UiCollection.Name)]
public sealed class AiPickerTests(BrowserFixture fixture)
{
    private static Task ShotAsync(AppSession s, string name)
        => Environment.GetEnvironmentVariable("DECISION_UI_SHOTS") is { Length: > 0 } dir
            ? s.Page.ScreenshotAsync(new() { Path = Path.Combine(dir, name + ".png") })
            : Task.CompletedTask;

    private static async Task FakeAisAsync(AppSession s, bool available = true)
    {
        var yes = available ? "true" : "false";
        await s.Page.RouteAsync("**/api/chat/backends", r => r.FulfillAsync(new()
        {
            ContentType = "application/json",
            Body = $$"""[{"id":"claude","name":"Claude Code","available":{{yes}},"allowCustomModel":true},{"id":"copilot","name":"GitHub Copilot","available":{{yes}},"allowCustomModel":false}]"""
        }));
        await s.Page.RouteAsync("**/api/chat/models?backend=*", r => r.FulfillAsync(new()
        {
            ContentType = "application/json", Body = """[{"id":"small","name":"Small"},{"id":"big","name":"Big"}]"""
        }));
    }

    [UiFact]
    public async Task TheAiChosenOnTheScreen_WritesTheQuestion_AndIsTheSameOnTheOtherScreens()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await FakeAisAsync(s);
        var drafts = new List<string>();
        await s.Page.RouteAsync("**/api/ask/draft", async route =>
        {
            drafts.Add(route.Request.PostData ?? "");
            await route.FulfillAsync(new() { ContentType = "application/json", Body = """{"question":{"kind":"boolean","name":"","instructions":"苦情ですか?"},"drafted":true,"needsMath":false}""" });
        });
        await s.OpenAsync("#/ask");
        var label = s.Page.Locator("#askAiLabel");
        await Expect(label).ToHaveTextAsync("Claude Code自動");
        await s.Page.Locator("#askAi summary").ClickAsync();
        await Expect(s.Page.Locator("#askAiMenu .ai-judge")).ToContainTextAsync("GitHub Copilot");
        await Expect(s.Page.Locator("#askAiMenu select")).ToHaveCountAsync(0); // An effort would not be sent from here.
        await ShotAsync(s, "ai-ask");
        await s.Page.Locator("#askAiMenu [data-ai=copilot]").ClickAsync();
        await Expect(label).ToContainTextAsync("GitHub Copilot");
        await s.Page.Locator("#askAiMenu [data-model=big]").ClickAsync();
        await Expect(s.Page.Locator("#askAiMenu")).ToBeHiddenAsync();
        await Expect(label).ToHaveTextAsync("GitHub CopilotBig");

        await s.Page.Locator("#askPaste").FillAsync("会計で 15 分待った\n店員さんが親切だった");
        await s.Page.Locator("[data-form=paste] button").ClickAsync();
        await Expect(s.Page.Locator("#askGrid tbody tr")).ToHaveCountAsync(2);
        await s.EvalAsync<bool>("(document.querySelector('#askBody [data-form] input').focus(), true)");
        await s.Page.Keyboard.TypeAsync("苦情ですか?");
        await s.Page.Keyboard.PressAsync("Enter");
        await Expect(s.Page.Locator("#askGrid thead th.ask-q")).ToHaveCountAsync(1);
        using var body = JsonDocument.Parse(Assert.Single(drafts));
        Assert.Equal(("copilot", "big"), (body.RootElement.GetProperty("engine").GetString(), body.RootElement.GetProperty("model").GetString()));
        await ShotAsync(s, "ai-ask-work");

        await s.OpenAsync("#/learn");
        await Expect(s.Page.Locator("#learnAiLabel")).ToHaveTextAsync("GitHub CopilotBig");
        await s.Page.Locator("#learnAi summary").ClickAsync();
        await ShotAsync(s, "ai-learn");
        await s.Page.Locator("#learnAiMenu [data-judge]").ClickAsync();
        await Expect(s.Page.Locator("#providerModal")).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ItSaysWhenNoAiIsThere_AndTheMenuFitsAPhone()
    {
        await using var s = await AppSession.StartAsync(fixture, locale: "en-US", viewportWidth: 390, viewportHeight: 844);
        await FakeAisAsync(s, available: false);
        foreach (var view in new[] { "ask", "learn" })
        {
            await s.OpenAsync("#/" + view);
            await Expect(s.Page.Locator($"#{view}AiLabel")).ToHaveTextAsync("Not connected");
            await s.Page.Locator($"#{view}Ai summary").ClickAsync();
            await Expect(s.Page.Locator($"#{view}AiMenu")).ToBeVisibleAsync();
            var fits = await s.EvalAsync<bool>($"(r => r.width > 200 && r.top > 0 && r.bottom <= innerHeight && r.left >= 0 && r.right <= innerWidth)(document.getElementById('{view}AiMenu').getBoundingClientRect())");
            await ShotAsync(s, "ai-narrow-" + view);
            Assert.True(fits);
            await s.Page.Keyboard.PressAsync("Escape");
        }
    }
}
