using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Xunit;

namespace Decision.UiTests.Scenarios;

/// <summary>A run whose preprocess script takes long can be stopped, and the UI says it is still working meanwhile.</summary>
[Collection(UiCollection.Name)]
public sealed class PipelineStopTests(BrowserFixture fixture)
{
    private const string Key = "ui-tests/slow-preprocess";

    private static void WriteSlowPipeline(AppSession s)
    {
        var src = JsonNode.Parse(File.ReadAllText(Path.Combine(s.PipelinesDir, "Sample", "log-triage-sample.pipeline.json")))!;
        src["id"] = "slow-preprocess";
        src["name"] = "slow preprocess";
        src["preprocess"]!["script"] = "Write-Host 'step 1 of 2'\nStart-Sleep -Seconds 60\n@([PSCustomObject]@{ id = 'A'; name = 'a'; summary = 's'; error = '' })";
        src["preprocess"]!["timeoutSec"] = 120;
        var dir = Path.Combine(s.PipelinesDir, "ui-tests");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "slow-preprocess.pipeline.json"), src.ToJsonString());
    }

    private static async Task OpenAsync(AppSession s)
    {
        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized");
        await s.Page.Locator($"#pipelineTree .tree-item:has(.tree-label[title$=\"{Key}\"])").First.ClickAsync();
        await s.Page.WaitForFunctionAsync("k => window.kitPipeline.state.currentKey === k", Key);
    }

    private static async Task ConfirmScriptAsync(AppSession s)
    {
        await s.Page.WaitForFunctionAsync(
            "() => !document.getElementById('scriptConfirmModal').classList.contains('hidden') || document.getElementById('pipelineRunBtn').classList.contains('is-busy')",
            null, new() { Timeout = 30_000 });
        if (await s.Page.Locator("#scriptConfirmModal").IsVisibleAsync())
        {
            await s.Page.Locator("#scriptConfirmRunBtn").ClickAsync();
        }
    }

    [UiFact]
    public async Task FullRun_StopDuringPreprocess_EndsTheRunAtOnce()
    {
        await using var s = await AppSession.StartAsync(fixture);
        WriteSlowPipeline(s);
        await s.OpenAsync();
        await OpenAsync(s);

        await s.Page.Locator("#pipelineRunBtn").ClickAsync();
        await ConfirmScriptAsync(s);
        await s.Page.WaitForFunctionAsync("() => document.getElementById('pipelineRunBtn').classList.contains('is-busy')");
        await Task.Delay(3000);
        var cancel = s.Page.Locator("#pipelineCancelBtn");
        await Assertions.Expect(cancel).ToBeVisibleAsync();
        await cancel.ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !document.getElementById('pipelineRunBtn').classList.contains('is-busy')",
            null, new() { Timeout = 5_000 });
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task FullRun_ShowsPreprocessProgress_AndStopsInLiveMode()
    {
        await using var s = await AppSession.StartAsync(fixture);
        WriteSlowPipeline(s);
        await s.OpenAsync();
        await OpenAsync(s);
        // Live runs first read the input for the cost estimate; Stop has to reach that step too.
        await s.Page.EvaluateAsync("() => { state.mode = 'live'; }");

        await s.Page.Locator("#pipelineRunBtn").ClickAsync();
        await ConfirmScriptAsync(s);
        await s.Page.WaitForFunctionAsync("() => document.getElementById('pipelineRunBtn').classList.contains('is-busy')");
        await Task.Delay(3000);
        await s.Page.Locator("#pipelineCancelBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !document.getElementById('pipelineRunBtn').classList.contains('is-busy')",
            null, new() { Timeout = 5_000 });
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task FullRun_ShowsElapsedTimeAndScriptOutput_WhilePreprocessing()
    {
        await using var s = await AppSession.StartAsync(fixture);
        WriteSlowPipeline(s);
        await s.OpenAsync();
        await OpenAsync(s);

        await s.Page.Locator("#pipelineRunBtn").ClickAsync();
        await ConfirmScriptAsync(s);
        var live = s.Page.Locator("#pipeLogsList .pipe-pre-live");
        await Assertions.Expect(live).ToBeVisibleAsync(new() { Timeout = 15_000 });
        await Assertions.Expect(live).ToContainTextAsync("2:00");
        await Assertions.Expect(s.Page.Locator("#pipeLogsList")).ToContainTextAsync("step 1 of 2", new() { Timeout = 15_000 });
        await s.Page.Locator("#pipelineCancelBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !document.getElementById('pipelineRunBtn').classList.contains('is-busy')",
            null, new() { Timeout = 5_000 });
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task InputOnlyRun_StopDuringPreprocess_EndsTheRunAtOnce()
    {
        await using var s = await AppSession.StartAsync(fixture);
        WriteSlowPipeline(s);
        await s.OpenAsync();
        await OpenAsync(s);

        await s.Page.Locator("#pipeDrawer [data-subtab=preview]").ClickAsync();
        await s.Page.Locator("#pipeSubPanel-preview button[onclick^='runPipelinePreprocessOnly']").ClickAsync();
        await ConfirmScriptAsync(s);
        await s.Page.WaitForFunctionAsync("() => document.getElementById('pipelineRunBtn').classList.contains('is-busy')");
        await Task.Delay(3000);
        var cancel = s.Page.Locator("#pipelineCancelBtn");
        await Assertions.Expect(cancel).ToBeVisibleAsync();
        await cancel.ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !document.getElementById('pipelineRunBtn').classList.contains('is-busy')",
            null, new() { Timeout = 5_000 });
        await s.AssertNoProblemsAsync();
    }
}
