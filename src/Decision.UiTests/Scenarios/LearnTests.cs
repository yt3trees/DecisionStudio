using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>From past decisions. No AI that writes is available here, so the criteria are written by hand; checks are answered by Mock.</summary>
[Collection(UiCollection.Name)]
public sealed class LearnScreenTests(BrowserFixture fixture)
{
    /// <summary>Judges with Mock on the server while the page asks for a live check. Returns the bodies the page sent.</summary>
    private static async Task<List<string>> MockBehindLiveAsync(AppSession s)
    {
        var sent = new List<string>();
        await s.Page.RouteAsync(new Regex("/api/learn/[^/]+/run-stream$"), async route =>
        {
            var body = route.Request.PostData ?? "";
            sent.Add(body);
            var response = await route.FetchAsync(new() { PostData = Encoding.UTF8.GetBytes(body.Replace("\"live\"", "\"mock\"")) });
            await route.FulfillAsync(new() { Response = response });
        });
        return sent;
    }

    private static async Task WriteAndCheckAsync(AppSession s)
    {
        await s.Page.Locator("[data-learn=sample]").ClickAsync();
        await s.Page.Locator("[data-learn=byHand]").ClickAsync();
        var hints = s.Page.Locator("[data-edit=hint]");
        await Expect(hints).ToHaveCountAsync(3);
        // Moving on stays pressable with fields empty: it says what is missing and goes to that field.
        await Expect(s.Page.Locator("[data-learn=next]")).ToBeEnabledAsync();
        await s.Page.Locator("[data-learn=next]").ClickAsync();
        await Expect(s.Page.Locator("#learnMissing")).ToBeVisibleAsync();
        await Expect(hints.First).ToBeFocusedAsync();
        await hints.Nth(0).FillAsync("仕事が止まっている、至急と書かれている");
        await hints.Nth(1).FillAsync("使い方の質問や依頼");
        await hints.Nth(2).FillAsync("お礼や自動の連絡");
        await s.Page.Locator("[data-learn=next]").ClickAsync();
        await s.Page.Locator("[data-learn=run]").ClickAsync();
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        await Expect(s.Page.Locator("#learnSlider")).ToBeVisibleAsync(new() { Timeout = 90_000 });
    }

    [UiFact]
    public async Task TheSampleGoesAllTheWayToAScreenThatTakesNewLists()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var sent = await MockBehindLiveAsync(s);
        await s.OpenAsync("#/learn");
        await s.Page.Locator("[data-learn=sample]").ClickAsync();
        await s.Page.Locator("[data-step='1'] h2 button").ClickAsync(); // Done already, so it is folded.
        await Expect(s.Page.Locator("#learnDecision")).ToHaveValueAsync("対応");
        await Expect(s.Page.Locator(".learn-kinds li")).ToHaveCountAsync(3);
        Assert.Matches("^#/learn/[0-9]{8}-", await s.EvalAsync<string>("location.hash"));
        await s.Page.Locator("[data-learn=new]").ClickAsync();
        await s.Page.Locator(".learn-earlier-open").First.ClickAsync();
        await s.Page.Locator("[data-learn=byHand]").WaitForAsync();
        await s.Page.Locator("[data-learn=new]").ClickAsync();

        await WriteAndCheckAsync(s);
        Assert.All(sent, b => Assert.Contains("\"mode\":\"live\"", b));
        var sentence = s.Page.Locator(".learn-sentence");
        await Expect(sentence).ToContainTextAsync("件");

        // The slider changes the numbers without redrawing itself.
        await s.Page.Locator("#learnSlider").FocusAsync();
        await s.Page.Keyboard.PressAsync("Home");
        await Expect(sentence).ToContainTextAsync("200 件すべてをあなたが見ます");
        await s.Page.Keyboard.PressAsync("End");
        await Expect(sentence).ToContainTextAsync("任せる");
        await Expect(s.Page.Locator("#learnSlider")).ToBeFocusedAsync();

        // Disagreements start at three; the rest are one press away. The slider and saving sit in the bottom bar.
        Assert.True(await s.Page.Locator(".learn-differ li").CountAsync() <= 3);
        await Expect(s.Page.Locator(".learn-desk #learnSlider")).ToBeVisibleAsync();
        await Expect(s.Page.Locator(".learn-desk [data-learn=save]")).ToBeVisibleAsync();
        if (await s.Page.Locator("#learnShowRest").CountAsync() > 0)
        {
            await s.Page.Locator("#learnShowRest").ClickAsync();
            Assert.True(await s.Page.Locator(".learn-differ li").CountAsync() > 3);
            await s.Page.Locator("#learnShowRest").ClickAsync();
            Assert.True(await s.Page.Locator(".learn-differ li").CountAsync() <= 3);
        }
        var first = s.Page.Locator(".learn-differ li").First;
        await first.Locator("[data-verdict=ai]").ClickAsync();
        await Expect(first.Locator("[data-verdict=ai]")).ToHaveAttributeAsync("aria-pressed", "true");
        await first.Locator("[data-verdict=past]").ClickAsync();
        await Expect(s.Page.Locator("[data-learn=revise]")).ToBeDisabledAsync(); // No AI to write with.
        Assert.Contains("disagreements", await s.EvalAsync<string>("editorContext().workContext"));

        var words = await s.Page.Locator("#learnBody .learn-slider-label, #learnBody .learn-note, #learnBody h2, #learnBody .learn-save").AllInnerTextsAsync();
        Assert.DoesNotMatch("プロファイル|パイプライン|ルート|しきい値|確信度|JSON|スキーマ", string.Join(" ", words));

        await s.Page.Locator("#learnName").FillAsync("問い合わせの仕分け");
        await s.Page.Locator("[data-learn=save]").ClickAsync();
        await Expect(s.Page.Locator("#pipeUse")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        Assert.StartsWith("#/use/", await s.EvalAsync<string>("location.hash"));
        Assert.True(File.Exists(Path.Combine(s.PipelinesDir, "問い合わせの仕分け.pipeline.json")));
        Assert.True(File.Exists(Path.Combine(s.ProfilesDir, "問い合わせの仕分け.tests.json")));
        Assert.True(Directory.Exists(Path.Combine(s.Root, "inbox", "問い合わせの仕分け")));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task AListThatCannotBeUsedSaysWhatToDo()
    {
        await using var s = await AppSession.StartAsync(fixture, withSamples: false);
        s.AllowProblem("400.*/api/learn|status of 400");
        await s.OpenAsync("#/learn");
        await s.Page.EvaluateAsync("() => window.handOver.open('learn', { files: [new File(['hello'], 'memo.txt')] })");
        await Expect(s.Page.Locator(".learn-error")).ToContainTextAsync("Excel か CSV を渡してください");
        await s.Page.Locator("[data-learn=sample]").ClickAsync();
        await Expect(s.Page.Locator(".learn-error")).ToContainTextAsync("見本がありません");

        // Too few rows to check with: the reason is shown and nothing can be started.
        await s.Page.EvaluateAsync("() => window.handOver.open('learn', { text: '本文,対応\\na,x\\nb,y\\nc,x\\nd,y' })");
        await Expect(s.Page.Locator(".learn-error")).ToContainTextAsync("10 件以上");
        await Expect(s.Page.Locator("[data-step='2'] h2 button")).ToBeDisabledAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ANarrowDarkScreenFits_AndTypingSurvivesARedraw()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 390, viewportHeight: 844);
        await MockBehindLiveAsync(s);
        await s.Page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await s.OpenAsync("#/learn");
        const string fits = "document.documentElement.scrollWidth <= 390 && [...document.querySelectorAll('#learnBody *')].every(e => e.closest('.learn-columns small') || e.getBoundingClientRect().right <= 391)";
        Assert.True(await s.EvalAsync<bool>(fits));
        await s.Page.Locator("[data-learn=sample]").ClickAsync();
        await s.Page.Locator("[data-learn=byHand]").ClickAsync();
        var question = s.Page.Locator("#learnQuestion");
        await question.FillAsync("どう対応しますか?");
        await s.EvalAsync<string>("setLanguage('en'), 'ok'");
        await Expect(question).ToHaveValueAsync("どう対応しますか?");
        await s.EvalAsync<string>("setLanguage('ja'), 'ok'");
        Assert.True(await s.EvalAsync<bool>(fits));
        await s.Page.Locator("[data-learn=new]").ClickAsync();
        await WriteAndCheckAsync(s);
        Assert.True(await s.EvalAsync<bool>(fits));
        await s.AssertNoProblemsAsync();
    }
}
