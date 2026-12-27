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
        await Expect(s.Page.Locator("#askGrid thead .ask-q-name")).ToHaveCountAsync(1);

        await Expect(s.Page.Locator("#askGrid thead [data-send-col='お客様名']")).Not.ToBeCheckedAsync();
        await s.Page.Locator("[data-act=run]").ClickAsync();
        await Expect(s.Page.Locator(".ask-band b")).ToHaveTextAsync("12 件中 12 件が回答済み");

        await s.Page.Locator("[data-act=every]").ClickAsync();
        await s.Page.Locator("#askEveryName").FillAsync("お客様の声");
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        await s.Page.Locator("[data-act=useIt]").ClickAsync();
        var use = s.Page.Locator("#pipeUse");
        await use.Locator("[data-use=run]").ClickAsync();
        // The same table as on the screen it was made on: a column per question, the answers in words.
        // It opens on what a person has to look at; clearing that lists everything.
        var rows = use.Locator(".ask-matrix tbody tr");
        await Expect(rows).ToHaveCountAsync(3, new() { Timeout = 30_000 });
        await Expect(use.Locator(".ask-band .ask-tile").Filter(new() { HasText = "あなたが見る 3 件" })).ToHaveCountAsync(1);
        await use.Locator("[data-use=filter][data-id='']").ClickAsync();
        await Expect(rows).ToHaveCountAsync(12);
        await Expect(rows.First).ToContainTextAsync("とても便利です"); // What the row is about, not only its number.
        await Expect(rows.First).Not.ToContainTextAsync("迷いました");
        await Expect(rows.First.Locator(".ask-cell")).ToHaveTextAsync("いいえ");
        await Expect(rows.Nth(3).Locator(".ask-cell")).ToHaveTextAsync("はい");
        // The question has no short name here: its first words head the column in the editor, not "q1".
        await use.Locator("[data-use=table]").ClickAsync();
        await Expect(s.Page.Locator("#batchResultsWrap thead")).ToContainTextAsync("解約を考えて");
        await s.Page.GoBackAsync();
        await use.Locator("[data-use=run]").ClickAsync();
        await use.Locator("[data-use=offer-yes]").ClickAsync(new() { Timeout = 30_000 }); // Offered from the second run on.

        // The next check judges everything once to remember it. After that only what arrived.
        await use.Locator("[data-use=run]").ClickAsync();
        await Expect(use.Locator(".use-memory")).ToContainTextAsync("覚えている 12 件", new() { Timeout = 30_000 });
        var inbox = Assert.Single(Directory.GetDirectories(Path.Combine(s.Root, "inbox")));
        await File.WriteAllTextAsync(Path.Combine(inbox, "next.csv"), "番号,お客様名,本文\n13,佐藤,解約したいです 13\n");
        await use.Locator("[data-use=run]").ClickAsync();
        await Expect(use.Locator(".use-results h2").First).ToHaveTextAsync("新しく 1 件届き、あなたが見るのは 1 件です", new() { Timeout = 30_000 });
        await Expect(rows).ToHaveCountAsync(1);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task DocumentsCheckedAgainShowTheSameTableOfMarks()
    {
        await using var s = await AppSession.StartAsync(fixture, openOnUseSide: true, liveBackend: new Clauses());
        await s.Page.RouteAsync(new Regex("/api/pipelines/(preprocess|run-stream)$"), route => route.ContinueAsync());
        await s.OpenAsync("#/home");
        var key = await s.EvalAsync<string>("""
            (async () => {
              const send = async (method, path, body) => (await fetch('/api/ask' + path, { method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) })).json();
              const file = (name, text) => ({ name, data: btoa(unescape(encodeURIComponent(text))) });
              const { work } = await send('POST', '', { lang: 'ja', files: [file('a.txt', '支払 解除'), file('b.txt', '支払'), file('c.txt', '支払 解除 微妙')] });
              const q = (name, instructions) => ({ kind: 'boolean', name, instructions, whenTrue: '書かれている', whenFalse: '書かれていない' });
              await send('PUT', '/' + work.id, { questions: [q('q1', '支払の条件が書かれていますか?'), q('q2', '解除の条件が書かれていますか?')], labels: { q1: '支払', q2: '解除' } });
              return (await send('POST', `/${work.id}/pipeline`, { name: '契約', lang: 'ja' })).pipelineKey;
            })()
            """);
        await s.OpenAsync("#/use/" + key);
        var use = s.Page.Locator("#pipeUse");
        await use.Locator("[data-use=run]").ClickAsync();
        var rows = use.Locator(".ask-matrix tbody tr");
        await Expect(rows).ToHaveCountAsync(2, new() { Timeout = 30_000 }); // Opens on what a person has to look at: the cross and the unsure.
        await Expect(use.Locator(".ask-band .ask-tile")).ToHaveTextAsync(["あなたが見る 2 件", "迷ったので確認 1 件", "× がある 1 件", "そのままでよい 1 件"]);
        await use.Locator("[data-use=filter][data-id='']").ClickAsync();
        await Expect(rows).ToHaveCountAsync(3);
        await Expect(use.Locator(".ask-matrix thead .ask-q-head")).ToHaveTextAsync(["支払", "解除"]);
        await Expect(use.Locator(".ask-cell")).ToHaveTextAsync(["○", "○", "○", "×", "？", "？"]);
        await Expect(use.Locator(".ask-total")).ToHaveTextAsync("3 件 × 2 観点 = 6 マス。 × 1、？ 2。");

        // A cell opens beside the table with what was asked; the arrow keys move over the cells.
        await use.Locator(".ask-cell").Nth(3).ClickAsync();
        var panel = use.Locator(".ask-detail");
        await Expect(panel.Locator("h2")).ToHaveTextAsync("解除");
        await Expect(panel).ToContainTextAsync("解除の条件が書かれていますか?");
        await Expect(panel).ToContainTextAsync("書かれていない");
        await Expect(panel.Locator(".use-whole h3").First).ToContainTextAsync("× がある");
        await Expect(use.Locator(".ask-cell.is-open")).ToBeFocusedAsync();
        await s.Page.Keyboard.PressAsync("ArrowUp");
        await Expect(use.Locator(".ask-cell").Nth(1)).ToBeFocusedAsync();
        await panel.Locator("[data-use=bad-next]").ClickAsync();
        await Expect(panel.Locator(".ask-doc-title")).ToHaveTextAsync("c.txt");
        await panel.Locator("[data-use=panel-close]").ClickAsync();
        await Expect(panel).ToHaveCountAsync(0);

        // One column: only the documents with a cross there. Excel gets the signs of what is listed.
        await use.Locator(".ask-col-no").ClickAsync();
        await Expect(rows).ToHaveCountAsync(1);
        var body = "";
        await s.Page.RouteAsync("**/api/pipelines/export-xlsx", r => { body = r.Request.PostData!; return r.ContinueAsync(); });
        await s.Page.RunAndWaitForDownloadAsync(() => use.Locator("[data-use=excel]").ClickAsync());
        var screen = System.Text.Json.Nodes.JsonNode.Parse(body)!["screen"]!;
        Assert.Equal(["支払", "解除", "結果"], screen["headers"]!.AsArray().Take(3).Select(x => (string?)x));
        Assert.Equal(["○", "×", "× がある"], screen["rows"]![0]!["values"]!.AsArray().Take(3).Select(x => (string?)x));
        await use.Locator(".ask-col-no").ClickAsync();
        await Expect(rows).ToHaveCountAsync(3);

        // The switch over the results changes how they look and saves that, without judging again.
        var faces = use.Locator("[data-use=face]");
        await Expect(faces).ToHaveTextAsync(["一覧", "○ × の表", "言葉の表"]);
        await Expect(faces.Nth(1)).ToHaveAttributeAsync("aria-pressed", "true");
        async Task<string> SavedAsync() => await s.EvalAsync<string>(
            $"fetch('/api/pipelines/{key}').then(r => r.json()).then(d => (d.document || d).pipeline.tableConfig?.answerTable || '')");
        // It saves by itself, so nothing may flash up as unsaved or changed on the way, however slow saving is.
        await s.Page.RouteAsync("**/api/pipelines/**", async r => { if (r.Request.Method == "PUT") await Task.Delay(400); await r.FallbackAsync(); });
        await s.EvalAsync<bool>("(window.flashed = [], new MutationObserver(() => { const b = document.getElementById('pipeUse'); if (b.querySelector('.use-dirty') || b.textContent.includes('分け方を変えました')) flashed.push(1); }).observe(document.getElementById('pipeUse'), { childList: true, subtree: true }), true)");
        await s.Page.RunAndWaitForResponseAsync(() => faces.Nth(0).ClickAsync(), r => r.Request.Method == "PUT" && r.Url.Contains("/api/pipelines/"));
        await Expect(use.Locator(".use-list > li")).ToHaveCountAsync(3);
        await Expect(use.Locator(".ask-matrix")).ToHaveCountAsync(0);
        await Expect(faces.Nth(0)).ToBeFocusedAsync();
        await Expect(use.Locator(".use-dirty")).ToHaveCountAsync(0);
        await Expect(use).Not.ToContainTextAsync("分け方を変えました");
        Assert.Equal("", await SavedAsync());
        await s.Page.RunAndWaitForResponseAsync(() => faces.Nth(1).ClickAsync(), r => r.Request.Method == "PUT" && r.Url.Contains("/api/pipelines/"));
        await Expect(rows).ToHaveCountAsync(3);
        await Expect(use.Locator(".use-dirty")).ToHaveCountAsync(0);
        await Expect(use).Not.ToContainTextAsync("分け方を変えました");
        Assert.Equal("marks", await SavedAsync());
        Assert.Equal(0, await s.EvalAsync<int>("flashed.length"));

        // The editor names the columns the same way.
        await use.Locator("[data-use=table]").ClickAsync();
        await Expect(s.Page.Locator("#batchResultsWrap thead")).ToContainTextAsync("解除");
        // A heading written later also stands over this earlier run.
        await s.EvalAsync<bool>("(kitPipeline.getProfileByKey(kitPipeline.state.pipeline.profileKey).questions[1].label = '終わり方', clearHandedRecords(), true)");
        await Expect(s.Page.Locator("#batchResultsWrap thead")).ToContainTextAsync("終わり方");
        await s.AssertNoProblemsAsync();
    }

    private sealed class Clauses : IDecisionBackend
    {
        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DecisionModelSummary>>([]);

        public Task<DecisionBackendAskResult> AskAsync(string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions,
            string? model = null, int timeoutMs = 5000, string? purpose = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DecisionBackendAskResult(questions.Select(q => new DecisionAnswerDto
            {
                Kind = "boolean", Name = q.Name,
                Probability = contextText.Contains("微妙") ? 0.6 : contextText.Contains(q.Instructions[..2]) ? 0.97 : 0.02
            }).ToList(), model, 1));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
