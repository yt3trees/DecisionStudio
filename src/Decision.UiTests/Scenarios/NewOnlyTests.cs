using System.Text.RegularExpressions;
using Decision.Core.Copilot;
using Decision.Core.Models;
using Decision.Core.Storage;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>Judging only what has arrived, and the spot check. A fake judge stands in for the AI, so runs stay Live.</summary>
[Collection(UiCollection.Name)]
public sealed class NewOnlyTests(BrowserFixture fixture)
{
    private const string Key = "intake";

    private Task<AppSession> StartAsync(bool newOnly = true, bool useSide = true, int files = 12, int width = 1440) => StartAsync(fixture, newOnly, useSide, files, width);

    /// <summary>A folder of inquiries, of which the first two are for a person. onAuto are the steps after "auto".</summary>
    internal static async Task<AppSession> StartAsync(BrowserFixture fixture, bool newOnly, bool useSide = true, int files = 12, int width = 1440, List<PipelinePostActionDef>? onAuto = null)
    {
        var s = await AppSession.StartAsync(fixture, openOnUseSide: useSide, viewportWidth: width, liveBackend: new Judge());
        new DecisionProfileStore(s.ProfilesDir).SaveProfile("triage", new DecisionProfile
        {
            Id = "triage", Name = "問い合わせの仕分け", Threshold = 0.75,
            Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "urgent", Instructions = "急ぎですか?", WhenTrue = "今日中の対応を求めている" }],
            Routes =
            [
                new DecisionRouteDef { Id = "look", Label = "担当者が確認", Color = "danger", AgentAction = "ask_human", Condition = new DecisionRouteCondition { Question = "urgent", Operator = "gte", UseProfileThreshold = true } },
                new DecisionRouteDef { Id = "auto", Label = "自動で受付", Color = "success", AgentAction = "proceed", Condition = new DecisionRouteCondition { IsDefault = true } }
            ]
        }, null);
        var inbox = Path.Combine(s.Root, "inbox");
        Directory.CreateDirectory(inbox);
        for (var i = 1; i <= files; i++)
            File.WriteAllText(Path.Combine(inbox, $"mail-{i:00}.txt"), i <= 2 ? $"至急お願いします。注文 {i} が届きません。URGENT" : $"注文 {i} の領収書を送ってください。");
        new PipelineStore(s.PipelinesDir).SavePipeline(Key, new PipelineDefinition
        {
            Id = Key, Name = "問い合わせの受付", ProfileKey = "triage", PostActions = onAuto ?? [],
            Input = new PipelineInputConfig { FolderPath = inbox, SearchPattern = "*.txt", NewOnly = newOnly ? new PipelineNewOnlyConfig { Enabled = true } : null }
        });
        // The guard of AppSession blocks Live requests; here they only reach the fake judge.
        await s.Page.RouteAsync(new Regex("/api/pipelines/(preprocess|run-stream|run)$"), route => route.ContinueAsync());
        return s;
    }

    private static ILocator Use(AppSession s, string act) => s.Page.Locator($"#pipeUse [data-use={act}]");

    private static Task<bool> FitsAsync(AppSession s) =>
        s.EvalAsync<bool>("document.querySelector('.use-main').scrollWidth <= document.querySelector('.use-main').clientWidth && document.documentElement.scrollWidth <= innerWidth");

    [UiFact]
    public async Task OnlyWhatArrivedIsJudged_AndEverythingCanBeDoneAgain()
    {
        await using var s = await StartAsync();
        await s.OpenAsync("#/use/" + Key);
        await Expect(Use(s, "run")).ToHaveTextAsync("新しく届いた分をチェック");
        await Expect(s.Page.Locator(".use-memory")).ToContainTextAsync("まだ覚えている件はない");
        await Use(s, "run").ClickAsync();
        await Expect(s.Page.Locator(".use-results h2")).ToHaveTextAsync("新しく 12 件届き、あなたが見るのは 2 件です");
        await Expect(s.Page.Locator(".use-memory")).ToContainTextAsync("覚えている 12 件は飛ばします");

        await Use(s, "run").ClickAsync();
        await Expect(s.Page.Locator(".use-nothing")).ToContainTextAsync("前に判定した 12 件は飛ばしました");
        await Expect(s.Page.Locator(".use-results")).ToHaveCountAsync(0);

        File.WriteAllText(Path.Combine(s.Root, "inbox", "mail-13.txt"), "住所を変えたいです。");
        File.WriteAllText(Path.Combine(s.Root, "inbox", "mail-03.txt"), "注文 3 の領収書を、宛名を変えて送ってください。");
        await Use(s, "run").ClickAsync();
        await Expect(s.Page.Locator(".use-results h2")).ToHaveTextAsync("新しく 2 件届き、あなたが見るのは 0 件です");
        await Expect(s.Page.Locator(".use-results .use-head")).ToContainTextAsync("うち中身が変わったもの 1 件");
        await Expect(s.Page.Locator(".use-line .use-who em")).ToHaveTextAsync("中身が変わりました");
        Assert.Contains("13 remembered", await s.EvalAsync<string>("editorContext().useContext"));

        await s.Page.Locator(".use-more summary").ClickAsync();
        await Use(s, "recheck-all").ClickAsync();
        await Expect(s.Page.Locator("#confirmModal")).ToContainTextAsync("13 件も含めて");
        await s.Page.Locator("#confirmModal #confirmModalOkBtn").ClickAsync();
        await Expect(s.Page.Locator("[data-use=filter][data-id=''] b")).ToHaveTextAsync("13");
        await Expect(s.Page.Locator(".use-results h2")).ToHaveTextAsync("結果");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task TheSpotCheckAsksAboutFive_OneAtATime_OnANarrowDarkScreen()
    {
        await using var s = await StartAsync(width: 390);
        await s.Page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await s.OpenAsync("#/use/" + Key);
        await Use(s, "run").ClickAsync();
        await Expect(Use(s, "spot-start")).ToHaveTextAsync("AI に任せた 10 件から 5 件だけ確かめる");
        await Use(s, "spot-start").ClickAsync();
        var seen = new List<string>();
        for (var i = 1; i <= 5; i++)
        {
            await Expect(s.Page.Locator(".use-spot h2")).ToHaveTextAsync($"抜き取り確認 {i} / 5");
            seen.Add(await s.Page.Locator(".use-spot > p b").InnerTextAsync());
            Assert.True(await FitsAsync(s));
            await s.Page.Locator(".use-spot [data-use=right]").ClickAsync();
            await s.Page.Locator(".use-spot [data-use=spot-next]").ClickAsync();
        }

        Assert.Equal(5, seen.Distinct().Count());
        Assert.DoesNotContain("mail-01.txt", seen);
        await Expect(s.Page.Locator(".use-spot")).ToContainTextAsync("5 件とも合っていました");
        Assert.True(await FitsAsync(s));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ChangedRulesAreAskedAbout_AndTheLastDaysAreDrawn()
    {
        await using var s = await StartAsync();
        await s.OpenAsync("#/use/" + Key);
        await Use(s, "run").ClickAsync();
        await Expect(s.Page.Locator(".use-results")).ToBeVisibleAsync();

        var profiles = new DecisionProfileStore(s.ProfilesDir);
        var profile = profiles.GetProfile("triage")!.Profile;
        profile.Threshold = 0.95;
        profiles.SaveProfile("triage", profile, null);
        await s.OpenAsync("#/use/" + Key);
        await Expect(s.Page.Locator("#pipeUse .home-card").First).ToContainTextAsync("前に判定した 12 件もやり直しますか?");
        await Use(s, "accept-rules").ClickAsync();
        await Expect(Use(s, "accept-rules")).ToHaveCountAsync(0);
        await Expect(s.Page.Locator(".use-days")).ToHaveCountAsync(0); // One day of history is not a trend.

        await s.Page.RouteAsync(new Regex("/api/pipelines/new-only/"), route => route.FulfillAsync(new()
        {
            ContentType = "application/json",
            Body = """{"enabled":true,"remembered":53,"lastRunAt":"2026-12-25T09:00:00+09:00","rulesChanged":false,"maxRecords":500,"days":[{"date":"2026-12-24","arrived":41,"seen":3},{"date":"2026-12-25","arrived":12,"seen":2}]}"""
        }));
        await s.OpenAsync("#/use/" + Key);
        await Expect(s.Page.Locator(".use-days li")).ToHaveCountAsync(2);
        await Expect(s.Page.Locator(".use-days li").First).ToHaveAttributeAsync("aria-label", "12/24: 届いた 41 件、あなたが見る 3 件");
        Assert.True(await FitsAsync(s));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task AfterTheSecondRun_NewOnlyIsOfferedOnce()
    {
        await using var s = await StartAsync(newOnly: false);
        await s.OpenAsync("#/use/" + Key);
        await Use(s, "run").ClickAsync();
        await Expect(s.Page.Locator(".use-results")).ToBeVisibleAsync();
        await Expect(s.Page.Locator(".use-offer")).ToHaveCountAsync(0);
        await Use(s, "run").ClickAsync();
        await Expect(s.Page.Locator(".use-offer")).ToContainTextAsync("次から新しい分だけにしますか?");
        await Use(s, "offer-yes").ClickAsync();
        await Expect(Use(s, "run")).ToHaveTextAsync("新しく届いた分をチェック");
        await Expect(s.Page.Locator(".use-offer")).ToHaveCountAsync(0);
        Assert.True(new PipelineStore(s.PipelinesDir).GetPipeline(Key)!.Pipeline.Input.NewOnly!.Enabled);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task TheEditorTurnsItOn_FromTheInputStepAndTheSchedule()
    {
        await using var s = await StartAsync(newOnly: false, useSide: false);
        await s.OpenAsync("#/pipeline/" + Key);
        var box = s.Page.Locator("#pipeNewOnly");
        await Expect(s.Page.Locator("#pipelineTitle")).ToHaveTextAsync("問い合わせの受付");
        await s.EvalAsync<bool>("(openPipelineScheduleModal(), true)");
        await Expect(s.Page.Locator("#pipeSchedRecheck")).ToContainTextAsync("毎回すべてを判定し直します");
        await s.Page.Locator("#pipeSchedRecheck button").ClickAsync();
        await Expect(s.Page.Locator("#pipeSchedRecheck")).ToBeHiddenAsync();
        await s.EvalAsync<bool>("(closeModal('pipelineScheduleModal'), true)");
        await Expect(box).ToBeCheckedAsync();
        await Expect(s.Page.Locator("#pipeCanvas")).ToContainTextAsync("新着だけ");
        await s.EvalAsync<bool>("(selectPipelineNode('step', 'input'), true)");
        await s.Page.Locator("#pipeNewOnlyKey").FillAsync("問い合わせ番号");
        await s.EvalAsync<bool>("saveCurrentPipeline().then(() => true)");
        var saved = new PipelineStore(s.PipelinesDir).GetPipeline(Key)!.Pipeline.Input.NewOnly!;
        Assert.Equal((true, "問い合わせ番号"), (saved.Enabled, saved.KeyField));
        await Expect(s.Page.Locator("#pipeNewOnlyMemory")).ToHaveTextAsync("まだ何も覚えていません。");
        await s.AssertNoProblemsAsync();
    }

    private sealed class Judge : IDecisionBackend
    {
        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DecisionModelSummary>>([]);

        public Task<DecisionBackendAskResult> AskAsync(string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions,
            string? model = null, int timeoutMs = 5000, string? purpose = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DecisionBackendAskResult(
                [new DecisionAnswerDto { Kind = "boolean", Name = "urgent", Probability = contextText.Contains("URGENT") ? 0.9 : 0.1 }], model, 1));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
