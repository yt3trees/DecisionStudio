using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>The full run history lists pipeline runs next to decision rows, and a run row opens its results.</summary>
[Collection(UiCollection.Name)]
public sealed class HistoryPipelineRunTests(BrowserFixture fixture)
{
    [UiFact]
    public async Task PipelineRun_IsListedInTheFullHistory_AndOpensItsResults()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        const string key = "Sample/log-triage-sample";
        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized");
        await s.Page.Locator($"#pipelineTree .tree-item:has(.tree-label[title$=\"{key}\"])").First.ClickAsync();
        await s.Page.WaitForFunctionAsync("k => window.kitPipeline.state.currentKey === k", key);

        await s.Page.Locator("#pipelineRunBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync(
            "() => !document.getElementById('scriptConfirmModal').classList.contains('hidden') || document.getElementById('pipelineRunBtn').classList.contains('is-busy')",
            null, new() { Timeout = 30_000 });
        if (await s.Page.Locator("#scriptConfirmModal").IsVisibleAsync())
        {
            await s.Page.Locator("#scriptConfirmRunBtn").ClickAsync();
        }

        await s.Page.WaitForFunctionAsync(
            "() => window.kitPipeline.state.runResult?.runId && !document.getElementById('pipelineRunBtn').classList.contains('is-busy')",
            null, new() { Timeout = 60_000 });
        var runId = await s.EvalAsync<string>("window.kitPipeline.state.runResult.runId");

        await s.Page.EvaluateAsync("() => navigateTo('history')");
        var runRow = s.Page.Locator("#historyBody .history-run-row");
        await Expect(runRow).ToHaveCountAsync(1);
        await Expect(runRow).ToContainTextAsync("パイプライン実行");
        // The same run also judged records with a profile; those rows are nested under the run, collapsed until it is expanded.
        var childRows = s.Page.Locator("#historyBody .history-child-row");
        await Expect(childRows).ToHaveCountAsync(0);
        await runRow.Locator(".history-run-toggle").ClickAsync();
        await Expect(childRows).Not.ToHaveCountAsync(0);
        await Expect(s.Page.Locator("#historyBody .history-row:not(.history-run-row):not(.history-child-row)")).ToHaveCountAsync(0);

        await s.Page.Locator("#historySourceFilter").SelectOptionAsync("pipeline-run");
        await Expect(s.Page.Locator("#historyBody .history-row:not(.history-run-row)")).ToHaveCountAsync(0);
        await Expect(runRow).ToHaveCountAsync(1);

        await runRow.ClickAsync();
        await s.Page.WaitForFunctionAsync("id => state.view === 'pipeline' && window.kitPipeline.state.currentRunId === id", runId);
        Assert.Equal(key, await s.EvalAsync<string>("window.kitPipeline.state.currentKey"));
        await s.AssertNoProblemsAsync();
    }
}
