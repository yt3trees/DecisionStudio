using System.Text.RegularExpressions;
using Decision.Core.Copilot;
using Decision.Core.Models;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>The way from a list on Home to a check that is run again and again, across the screens it passes.</summary>
[Collection(UiCollection.Name)]
public sealed class WholeWayTests(BrowserFixture fixture)
{

    [UiFact]
    public async Task AListPutOnHomeBecomesACheckOfWhatIsNew()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true, liveBackend: new Judge());
        // AppSession blocks Live requests; here they only reach the fake judge.
        await s.Page.RouteAsync(new Regex("/api/(ask/(draft|[^/]+/run-stream)|pipelines/(preprocess|run-stream))$"), route => route.ContinueAsync());
        await s.OpenAsync("#/home");
        await s.Page.Locator("[data-home=paste]").ClickAsync();
        await s.Page.Locator("#homeDrop textarea").First.FillAsync("番号,お客様名,本文\n" + string.Join('\n', Enumerable.Range(1, 12).Select(i => $"{i},山田{i},{(i % 4 == 0 ? "解約したいです" : "とても便利です")} {i}")));
        await s.Page.Locator("#homeQuestions").FillAsync("解約を考えていそうですか?");
        await s.Page.Locator("[data-home=ask]").ClickAsync();
        await Expect(s.Page.Locator("#askGrid tbody tr")).ToHaveCountAsync(12);
        await Expect(s.Page.Locator("#askGrid thead .ask-menu")).ToHaveCountAsync(1);

        await s.Page.Locator("[data-act=run]").ClickAsync();
        await Expect(s.Page.Locator("#confirmModal .send-columns li").Filter(new() { HasText = "お客様名" }).Locator("input")).Not.ToBeCheckedAsync();
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        await Expect(s.Page.Locator(".ask-band b")).ToHaveTextAsync("12 件中 12 件が回答済み");

        await s.Page.Locator("[data-act=every]").ClickAsync();
        await s.Page.Locator("#askEveryName").FillAsync("お客様の声");
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        await s.Page.Locator("[data-act=useIt]").ClickAsync();
        var use = s.Page.Locator("#pipeUse");
        await use.Locator("[data-use=run]").ClickAsync();
        await Expect(use.Locator("[data-use=filter][data-id='']")).ToContainTextAsync("12", new() { Timeout = 30_000 });
        await Expect(use.Locator(".use-tile").Filter(new() { HasText = "3" })).Not.ToHaveCountAsync(0);
        await use.Locator("[data-use=filter][data-id='']").ClickAsync();
        var fine = use.Locator(".use-line").Filter(new() { HasText = "そのままでよい" }).First;
        await Expect(fine).ToContainTextAsync("とても便利です"); // What the row is about, not only its number.
        await Expect(fine).ToContainTextAsync("解約を考えていそうですか?: いいえ");
        await Expect(fine).Not.ToContainTextAsync("迷いました");
        await use.Locator("[data-use=run]").ClickAsync();
        await use.Locator("[data-use=offer-yes]").ClickAsync(new() { Timeout = 30_000 }); // Offered from the second run on.

        // The next check judges everything once to remember it. After that only what arrived.
        await use.Locator("[data-use=run]").ClickAsync();
        await Expect(use.Locator(".use-memory")).ToContainTextAsync("覚えている 12 件", new() { Timeout = 30_000 });
        var inbox = Assert.Single(Directory.GetDirectories(Path.Combine(s.Root, "inbox")));
        await File.WriteAllTextAsync(Path.Combine(inbox, "next.csv"), "番号,お客様名,本文\n13,佐藤,解約したいです 13\n");
        await use.Locator("[data-use=run]").ClickAsync();
        await Expect(use.Locator(".use-results h2").First).ToHaveTextAsync("新しく 1 件届き、あなたが見るのは 1 件です", new() { Timeout = 30_000 });
        await Expect(use.Locator(".use-line")).ToHaveCountAsync(1);
        await s.AssertNoProblemsAsync();
    }

    private sealed class Judge : IDecisionBackend
    {
        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DecisionModelSummary>>([]);

        public Task<DecisionBackendAskResult> AskAsync(string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions,
            string? model = null, int timeoutMs = 5000, string? purpose = null, CancellationToken cancellationToken = default)
        {
            Assert.DoesNotContain("山田", contextText); // The name column was left unticked, all the way through.
            return Task.FromResult(new DecisionBackendAskResult(
                questions.Select(q => q.Kind == "choice"
                    ? new DecisionAnswerDto { Kind = "choice", Name = q.Name, Value = "boolean", Confidence = 0.95, Probabilities = new() { ["boolean"] = 0.95 } } // How to answer a new question.
                    : new DecisionAnswerDto { Kind = "boolean", Name = q.Name, Probability = contextText.Contains("解約したい") ? 0.95 : 0.03 }).ToList(), model, 1));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
