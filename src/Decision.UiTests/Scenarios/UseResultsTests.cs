using System.Text.Json;
using Decision.Core.Models;
using Decision.Core.Storage;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>The Use side once there are results: it opens on what waits for a person, and that is decided beside the list.</summary>
[Collection(UiCollection.Name)]
public sealed class UseResultsTests(BrowserFixture fixture)
{
    private const string Key = "intake";

    private static ILocator Use(AppSession s, string act) => s.Page.Locator($"#pipeUse [data-use={act}]");

    private static ILocator Tile(AppSession s, string id) => s.Page.Locator($"[data-use=filter][data-id='{id}']");

    /// <summary>A step that waits for approval. It must never run in these tests.</summary>
    private static List<PipelinePostActionDef> Queued() =>
    [
        new() { Id = "register", Description = "台帳に書く", Trigger = "route", RouteId = "auto", ActionType = "script", ScriptEngine = "pwsh", RequireConfirmation = true, Script = "throw 'must not run'" }
    ];

    private static async Task CheckAsync(AppSession s)
    {
        await s.OpenAsync("#/use/" + Key);
        await Use(s, "run").ClickAsync();
        await Expect(s.Page.Locator(".use-results")).ToBeVisibleAsync(new() { Timeout = 30_000 });
    }

    private static JsonElement Batch(AppSession s) =>
        JsonDocument.Parse(File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(s.Root, "history", "reviews"), "*.json")))).RootElement;

    private static async Task ShotAsync(AppSession s, string name)
    {
        if (Environment.GetEnvironmentVariable("DECISION_UI_SHOTS") is { Length: > 0 } dir) await s.Page.ScreenshotAsync(new() { Path = Path.Combine(dir, name + ".png") });
    }

    [UiFact]
    public async Task ResultsOpenOnWhatWaits_AndAreDecidedBesideTheList()
    {
        await using var s = await NewOnlyTests.StartAsync(fixture, newOnly: false, onAuto: Queued());
        await CheckAsync(s);
        var lines = s.Page.Locator(".use-line");
        var pane = s.Page.Locator(".use-side.is-one");
        await Expect(Tile(s, "mine")).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(lines).ToHaveCountAsync(2);
        await Expect(lines.First).ToHaveAttributeAsync("aria-current", "true");
        await Expect(pane.Locator("h2").First).ToHaveTextAsync("mail-01.txt");
        await Expect(pane.Locator(".use-read")).ToContainTextAsync("注文 1 が届きません");
        await Expect(s.Page.Locator(".use-tile").First).ToHaveCSSAsync("height", "32px");
        Assert.Equal(0, await s.EvalAsync<int>("[...document.querySelectorAll('.use-tile b')].filter(b => b.textContent === '0').length"));
        Assert.True(await s.EvalAsync<bool>("document.querySelector('.use-card').offsetHeight < 60"));
        await ShotAsync(s, "use-results");

        // Nothing is chosen for the person, and a comment stays while another one is looked at.
        await Expect(Use(s, "settle")).ToBeDisabledAsync();
        await s.Page.Locator("#useComment").FillAsync("電話で確認した");
        await lines.Nth(1).ClickAsync();
        await Expect(s.Page.Locator("#useComment")).ToHaveValueAsync("");
        await lines.First.ClickAsync();
        await Expect(s.Page.Locator("#useComment")).ToHaveValueAsync("電話で確認した");

        // Kept: nothing runs. The next one opens with nothing chosen, so a double click cannot decide it too.
        await pane.Locator("input[value=look]").CheckAsync();
        await Expect(pane.Locator("input[value=look]")).ToBeFocusedAsync();
        Assert.Contains("Chosen but not confirmed: route \"look\"", await s.EvalAsync<string>("useChatContext()"));
        await Use(s, "settle").DblClickAsync();
        await Expect(pane.Locator("h2").First).ToHaveTextAsync("mail-02.txt");
        await Expect(lines).ToHaveCountAsync(1);
        await Expect(Use(s, "settle")).ToBeDisabledAsync();
        var first = Batch(s).GetProperty("items")[0];
        Assert.Equal(("resolved", "look", "電話で確認した"), (first.GetProperty("status").GetString(), first.GetProperty("finalRoute").GetString(), first.GetProperty("comment").GetString()));
        Assert.Equal("pending", Batch(s).GetProperty("items")[1].GetProperty("status").GetString());

        // Changed: its step waits for approval instead of running, and all of them are listed again.
        await Expect(pane.Locator(".rev-choice[data-tone=success]")).ToContainTextAsync("承認待ちに追加: 台帳に書く");
        await pane.Locator("input[value=auto]").CheckAsync();
        await Use(s, "settle").ClickAsync();
        await Expect(lines).ToHaveCountAsync(12);
        await Expect(Tile(s, "mine")).ToHaveCountAsync(0);
        await Expect(Tile(s, "")).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(pane.Locator("h2").First).ToHaveTextAsync("mail-02.txt");
        await Expect(pane).ToContainTextAsync("人の判断");
        await Expect(s.Page.Locator(".use-top")).ToContainTextAsync("あなたの判断で、1 件の処理が承認待ちになりました。");
        var approvals = Batch(s).GetProperty("approvals").EnumerateArray().ToList();
        Assert.Equal(2, approvals.Count); // The one of the run, and the one of the decision.
        Assert.All(approvals, a => Assert.Equal("pending", a.GetProperty("status").GetString()));
        await Expect(Use(s, "approve")).ToBeVisibleAsync();
        await ShotAsync(s, "use-decided");
        await Use(s, "reviews").First.ClickAsync();
        await Expect(s.Page.Locator("#reviewList .rev-row")).ToHaveCountAsync(2);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ADecisionMadeInReviews_IsShownHere_AndCannotBeMadeTwice()
    {
        await using var s = await NewOnlyTests.StartAsync(fixture, newOnly: false);
        s.AllowProblem("409");
        await CheckAsync(s);
        var pane = s.Page.Locator(".use-side.is-one");
        await pane.Locator("input[value=look]").CheckAsync();

        // Someone else is faster.
        var runId = Batch(s).GetProperty("runId").GetString();
        async Task DecideElsewhereAsync(string itemId) =>
            Assert.True((await s.Page.APIRequest.PostAsync(s.BaseUrl + "/api/reviews/resolve", new() { DataObject = new { runId, itemId, route = "auto" } })).Ok);
        await DecideElsewhereAsync(Batch(s).GetProperty("items")[0].GetProperty("id").GetString()!);
        await Use(s, "settle").ClickAsync();
        await Expect(s.Page.Locator("#toast")).ToContainTextAsync("先に変更されていました");
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(1);
        await Expect(pane.Locator("h2").First).ToHaveTextAsync("mail-02.txt");
        Assert.Equal("auto", Batch(s).GetProperty("items")[0].GetProperty("finalRoute").GetString());

        // Decided in Reviews in the meantime: coming back shows it.
        await s.EvalAsync<bool>("navigateTo('reviews').then(() => true)");
        await DecideElsewhereAsync(Batch(s).GetProperty("items")[1].GetProperty("id").GetString()!);
        await s.EvalAsync<bool>($"navigateTo('pipeline', '{Key}', 'use').then(() => true)");
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(12);
        await Expect(Tile(s, "mine")).ToHaveCountAsync(0);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ADecisionCanBecomeATest_AndTheMenuHoldsTheRest()
    {
        await using var s = await NewOnlyTests.StartAsync(fixture, newOnly: true);
        await CheckAsync(s);
        var pane = s.Page.Locator(".use-side.is-one");
        await pane.Locator("input[value=auto]").CheckAsync();
        await s.Page.Locator("#useAddTest").CheckAsync();
        await Use(s, "settle").ClickAsync();
        await Expect(s.Page.Locator("#toast")).ToContainTextAsync("「問い合わせの仕分け」のテストに追加しました。");
        var made = Assert.Single(new DecisionProfileStore(s.ProfilesDir).GetProfile("triage")!.TestSuite!.Cases);
        Assert.Equal("auto", made.ExpectedRoute);

        // One line for the next check; what is rarely needed is one press away, and pressing it closes the menu.
        await Expect(Use(s, "run")).ToHaveTextAsync("新しく届いた分をチェック");
        await Expect(Use(s, "recheck-all")).ToBeHiddenAsync();
        await s.Page.Locator(".use-more summary").ClickAsync();
        await Expect(s.Page.Locator(".use-more .use-memory")).ToBeVisibleAsync();
        await Expect(Use(s, "recheck-all")).ToBeVisibleAsync();
        await ShotAsync(s, "use-menu");
        await Use(s, "change-source").ClickAsync();
        await Expect(s.Page.Locator("#useFolder")).ToBeFocusedAsync();
        await Use(s, "folder-cancel").ClickAsync();
        await Expect(Use(s, "change-source")).ToBeHiddenAsync();

        // The spot check takes the pane, one result at a time.
        await Use(s, "spot-start").ClickAsync();
        await Expect(pane.Locator(".use-spot h2")).ToHaveTextAsync("抜き取り確認 1 / 5");
        await Expect(s.Page.Locator(".use-detail")).ToHaveCountAsync(1);
        await Use(s, "spot-close").ClickAsync();
        await Expect(pane.Locator("h2").First).ToHaveTextAsync("mail-02.txt");
        await s.AssertNoProblemsAsync();
    }

    /// <summary>Without room for a pane the result opens under its line, as before, and still decides.</summary>
    [UiFact]
    public async Task OnANarrowScreen_TheResultOpensUnderItsLine()
    {
        await using var s = await NewOnlyTests.StartAsync(fixture, newOnly: false, width: 390);
        await s.Page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await CheckAsync(s);
        await Expect(s.Page.Locator(".use-side")).ToHaveCountAsync(0);
        var open = s.Page.Locator(".use-item.is-open");
        await Expect(open.Locator(".use-line")).ToHaveAttributeAsync("aria-expanded", "true");
        await Expect(open).ToContainTextAsync("mail-01.txt");
        Assert.True(await s.EvalAsync<bool>("document.documentElement.scrollWidth <= innerWidth && document.querySelector('.use-main').scrollWidth <= document.querySelector('.use-main').clientWidth"));
        await ShotAsync(s, "use-narrow-dark");
        await open.Locator("input[value=look]").CheckAsync();
        await Use(s, "settle").ClickAsync();
        await Expect(open).ToContainTextAsync("mail-02.txt");

        // Room for the pane again, as when the chat is closed.
        await s.Page.SetViewportSizeAsync(1280, 720);
        await Expect(s.Page.Locator(".use-side.is-one h2").First).ToHaveTextAsync("mail-02.txt");
        await Expect(s.Page.Locator(".use-item .use-detail")).ToHaveCountAsync(0);
        await ShotAsync(s, "use-1280-dark");
        await s.AssertNoProblemsAsync();
    }

    /// <summary>A comment still being converted (IME) is not broken off, even when something else wants to be drawn.</summary>
    [UiFact]
    public async Task WhileAWordIsConverted_ThePageIsNotDrawnAgain()
    {
        await using var s = await NewOnlyTests.StartAsync(fixture, newOnly: false);
        await CheckAsync(s);
        await s.Page.Locator("#useComment").FocusAsync();
        var kept = await s.Page.EvaluateAsync<bool>("""
            async () => {
              const el = document.getElementById('useComment');
              el.dispatchEvent(new CompositionEvent('compositionstart', { bubbles: true }));
              el.value = 'かくに';
              el.dispatchEvent(new InputEvent('input', { bubbles: true, isComposing: true }));
              kitPipeline.state.runResult.records[5].status = 'error';
              renderUse();
              await new Promise(r => setTimeout(r, 100));
              return el.isConnected && document.querySelectorAll('.use-line').length === 2;
            }
            """);
        Assert.True(kept);
        await s.EvalAsync<bool>("document.getElementById('useComment').dispatchEvent(new CompositionEvent('compositionend', { bubbles: true }))");
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(3);
        await Expect(s.Page.Locator("#useComment")).ToHaveValueAsync("かくに");
        await Expect(s.Page.Locator("#useComment")).ToBeFocusedAsync();
        await s.AssertNoProblemsAsync();
    }
}
