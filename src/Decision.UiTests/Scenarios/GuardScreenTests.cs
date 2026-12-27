using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Decision.Core.Guard;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests;

/// <summary>The AI watch screen. The "home" it writes to is a folder in the test's own data.</summary>
[Collection(UiCollection.Name)]
public sealed class GuardScreenTests(BrowserFixture fixture)
{
    private static async Task<string> OpenAsync(AppSession s)
    {
        // Stands for the published Decision.Cli.exe next to the app.
        File.WriteAllText(Path.Combine(s.Root, "Decision.Cli.exe"), "");
        var project = Directory.CreateDirectory(Path.Combine(s.Root, "shop-app")).FullName;
        await s.OpenAsync();
        await s.EvalAsync<object?>("(navigateTo('guard'), null)");
        await Expect(s.Page.Locator("#gdStatusHead")).ToHaveTextAsync(new Regex("まだ見張っていません|Not watching yet"));
        return project;
    }

    private static void SeedLog(AppSession s)
    {
        var log = new GuardLog(() => Path.Combine(s.Root, "history", "guard"));
        void Add(string command, string decision, string basis, string reason, string? rule = null) => log.Add(new GuardLogEntry
        {
            Time = DateTimeOffset.Now, Folder = @"C:\work\shop-app", Tool = "Bash", Command = command, Decision = decision, Basis = basis, Reason = reason, RuleId = rule, Ms = 12
        });
        Add("git diff --stat", "pass", "fast", "読むだけの操作です");
        Add("npm test -- cart <b>x</b>", "pass", "ai", "問題ないと判断しました");
        Add("git push --force origin main", "deny", "fixed", "見張り番が止めました: main / master の共有の履歴を書き換える操作です。", "git-force-main");
        Add("npm run db:migrate -- --target staging-and-a-very-long-argument-that-does-not-fit-on-one-line", "ask", "ai", "見張り番: 人の確認が必要と判断しました。");
    }

    [UiFact]
    public async Task WatchingAFolder_ShowsTheChangeFirst_AndCanBeTakenOffAgain()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var project = await OpenAsync(s);
        var file = Path.Combine(project, ".claude", "settings.local.json");

        await s.Page.Locator("#gdFolder").FillAsync(project);
        await s.Page.Locator("#gdCheck").ClickAsync();
        await Expect(s.Page.Locator("#gdPlan .json-diff")).ToContainTextAsync("guard-hook");
        Assert.False(File.Exists(file));
        await s.Page.Locator("[data-act=apply]").ClickAsync();
        await Expect(s.Page.Locator("#gdStatusHead")).ToHaveTextAsync("見張っています: 1 か所");
        Assert.Contains("guard-hook", File.ReadAllText(file));
        Assert.Contains("watching=1", await s.EvalAsync<string>("editorContext().workContext"));

        await s.Page.Locator("[data-remove='0']").ClickAsync();
        await s.Page.Locator("[data-act=apply]").ClickAsync();
        await Expect(s.Page.Locator("#gdStatusHead")).ToHaveTextAsync("まだ見張っていません");
        Assert.DoesNotContain("guard-hook", File.ReadAllText(file));
        // Between 901 and 960 the sidebar is already an overlay, so its button shows there too.
        await s.Page.SetViewportSizeAsync(940, 800);
        await Expect(s.Page.Locator(".guard-workspace .page-sidebar-btn")).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task TryingACommand_SaysWhatWouldHappen_WithoutRunningOrLoggingIt()
    {
        await using var s = await AppSession.StartAsync(fixture);
        // The server judges with Mock, which the guard never trusts, so the AI example ends in "ask".
        await s.Page.RouteAsync("**/api/guard/try", async route =>
        {
            var body = (route.Request.PostData ?? "").Replace("\"mode\":\"live\"", "\"mode\":\"mock\"");
            await route.FulfillAsync(new() { Response = await route.FetchAsync(new() { PostData = System.Text.Encoding.UTF8.GetBytes(body) }) });
        });
        await OpenAsync(s);
        var result = s.Page.Locator("#gdTried");

        await s.Page.Locator("[data-example='git push --force origin main']").ClickAsync();
        await Expect(result).ToContainTextAsync("止めた");
        await s.Page.Locator("[data-example='git status']").ClickAsync();
        await Expect(result).ToContainTextAsync("読むだけの操作");
        await s.Page.Locator("#gdCommand").FillAsync("npm install left-pad");
        await s.Page.Locator("#gdCommand").PressAsync("Enter");
        await Expect(result).ToContainTextAsync("あなたに聞く");
        await Expect(result).ToContainTextAsync("コマンドは実行していません");
        Assert.False(Directory.Exists(Path.Combine(s.Root, "history", "guard")));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task TodaysEntries_CanBeFilteredAndOpened_AndSurviveARefresh()
    {
        await using var s = await AppSession.StartAsync(fixture);
        SeedLog(s);
        await OpenAsync(s);
        var ops = s.Page.Locator(".gd-op");
        await Expect(ops).ToHaveCountAsync(4);
        await Expect(s.Page.Locator("[data-filter=pass] strong")).ToHaveTextAsync("2");
        // Commands are text, never markup.
        await Expect(s.Page.Locator("#gdLog b")).ToHaveCountAsync(0);

        await s.Page.Locator("[data-filter=deny]").ClickAsync();
        await Expect(ops).ToHaveCountAsync(1);
        await ops.First.ClickAsync();
        await Expect(s.Page.Locator(".gd-detail")).ToContainTextAsync("main / master への強制 push や削除");

        await s.Page.Locator("#gdCommand").FillAsync("half typed");
        SeedLog(s);
        await s.EvalAsync<object?>("(openGuardView(), null)");
        await Expect(s.Page.Locator("[data-filter=deny] strong")).ToHaveTextAsync("2");
        await Expect(s.Page.Locator(".gd-detail")).ToHaveCountAsync(1);
        await Expect(s.Page.Locator("#gdCommand")).ToHaveValueAsync("half typed");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task WeakeningARuleIsConfirmed_AndOwnRulesCanBeAdded()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await OpenAsync(s);
        var box = s.Page.Locator("[data-enable=git-force-main]");

        await box.ClickAsync();
        await Expect(s.Page.Locator("#confirmModalMessage")).ToContainTextAsync("弱くなります");
        await s.Page.Locator("#confirmModal [data-i18n='common.cancel']").Last.ClickAsync();
        await Expect(box).ToBeCheckedAsync();
        await box.ClickAsync();
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        await Expect(box).Not.ToBeCheckedAsync();

        await s.Page.Locator("#gdOwnText").FillAsync("npm publish");
        await s.Page.Locator("#gdOwnAction").SelectOptionAsync("deny");
        await s.Page.Locator("#gdOwnText").PressAsync("Enter");
        await Expect(s.Page.Locator("#gdOwn code")).ToHaveTextAsync("npm publish");
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(s.Root, "settings.json")))!["Guard"]!;
        Assert.False((bool)saved["Rules"]!["git-force-main"]!["Enabled"]!);
        Assert.Equal("deny", (string?)saved["Custom"]![0]!["Action"]);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ABrokenSettingsFileIsExplained_OnANarrowDarkScreenWithoutSidewaysScrolling()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 390, viewportHeight: 844);
        await s.Page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        SeedLog(s);
        var project = await OpenAsync(s);
        Directory.CreateDirectory(Path.Combine(project, ".claude"));
        File.WriteAllText(Path.Combine(project, ".claude", "settings.local.json"), "{ // mine\n }");

        await s.Page.Locator("#gdFolder").FillAsync(project);
        await s.Page.Locator("#gdCheck").ClickAsync();
        await Expect(s.Page.Locator("#gdPlan [role=alert]")).ToContainTextAsync("変えていません");
        await s.Page.Locator(".gd-op").First.ClickAsync();
        Assert.True(await s.EvalAsync<bool>("(() => { const w = document.querySelector('.workspace'); return w.scrollWidth <= w.clientWidth; })()"));
        await s.AssertNoProblemsAsync();
    }
}
