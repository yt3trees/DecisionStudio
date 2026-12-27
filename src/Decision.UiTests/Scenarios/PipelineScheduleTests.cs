using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>
/// The scheduled-execution dialog. /api/windows-task is answered by the test, so no real Windows task is
/// ever queried, registered or removed on this PC.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class PipelineScheduleTests(BrowserFixture fixture)
{
    private const string Key = "Sample/log-triage-sample";

    private static async Task OpenPipelineViewAsync(AppSession s)
    {
        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized && !document.getElementById('pipelineWorkspace').classList.contains('hidden')");
    }

    private static async Task OpenPipelineAsync(AppSession s, string key)
    {
        await s.Page.Locator($"#pipelineTree .tree-item:has(.tree-label[title$=\"{key}\"])").First.ClickAsync();
        await s.Page.WaitForFunctionAsync("k => window.kitPipeline.state.currentKey === k", key);
    }

    private static Task<bool> PipelineDirtyAsync(AppSession s) =>
        s.EvalAsync<bool>("window.chatPipelineBridge.getContext().dirty");

    private static string PipelineFile(AppSession s, string key) =>
        Path.Combine(s.PipelinesDir, key.Replace('/', Path.DirectorySeparatorChar) + ".pipeline.json");

    private static JsonNode ReadPipeline(AppSession s, string key) => JsonNode.Parse(File.ReadAllText(PipelineFile(s, key)))!;

    private static Task<string> T(AppSession s, string key, string paramsJson = "{}") =>
        s.EvalAsync<string>($"t('{key}', {paramsJson})");

    /// <summary>
    /// Answers /api/windows-task like a task scheduler that starts empty, and records every request. A request
    /// the real endpoint would refuse for its headers fails here too, instead of getting an answer it never would.
    /// </summary>
    private static async Task<List<JsonNode>> FakeWindowsTasksAsync(AppSession s)
    {
        var requests = new List<JsonNode>();
        var registered = false;
        await s.Page.RouteAsync("**/api/windows-task", async route =>
        {
            var headers = route.Request.Headers;
            var isJson = headers.GetValueOrDefault("content-type")?.Split(';')[0].Trim() == "application/json";
            if (!isJson || headers.GetValueOrDefault("x-decision-studio") != "schedule")
            {
                await route.FulfillAsync(new() { Status = isJson ? 403 : 415 });
                return;
            }

            var body = JsonNode.Parse(route.Request.PostData ?? "{}")!;
            lock (requests) requests.Add(body);
            var op = body["operation"]?.GetValue<string>() ?? "status";
            if (op is "create" or "update") registered = true;
            else if (op == "delete") registered = false;
            var minutes = body["schedule"]?["intervalMinutes"]?.GetValue<int>() ?? 60;
            var json = registered
                ? $$"""{"state":"registered","revision":"r1","enabled":true,"minutes":{{minutes}},"mode":"mock","scripts":false,"nextRun":null}"""
                : """{"state":"absent"}""";
            await route.FulfillAsync(new() { Status = 200, ContentType = "application/json", Body = json });
        });
        return requests;
    }

    [UiFact]
    public async Task ScheduleDialog_EditsTheSchedule_AndRegistersAndRemovesTheWindowsTask()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var requests = await FakeWindowsTasksAsync(s);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, Key);
        // While off, the header pill stays hidden and the settings live in the ••• menu.
        await Expect(s.Page.Locator("#pipelineScheduleBtn")).ToBeHiddenAsync();
        await Expect(s.Page.Locator("#pipelineScheduleMenuLabel")).ToHaveTextAsync(await T(s, "pipe.schedBtnOff"));

        await s.Page.Locator(".pipe-more > summary").ClickAsync();
        await s.Page.Locator("#pipelineScheduleMenuBtn").ClickAsync();
        await s.Page.ExpectModalOpenAsync("pipelineScheduleModal");
        await Expect(s.Page.Locator("#winStatus")).ToHaveTextAsync(await T(s, "pipe.win_absent"));
        await Expect(s.Page.Locator("#winSubmit")).ToHaveTextAsync(await T(s, "pipe.winCreate"));
        await Expect(s.Page.Locator("#winRemove")).ToBeHiddenAsync();
        Assert.False(await PipelineDirtyAsync(s), "opening the dialog must not change the pipeline");

        // An interval out of range disables the commands; a valid one shows them for this pipeline.
        await s.Page.Locator("#pipeSchedInterval").FillAsync("0");
        await Expect(s.Page.Locator("#pipeCopyRun")).ToBeDisabledAsync();
        await Expect(s.Page.Locator("#pipeTaskXml")).ToBeDisabledAsync();
        await s.Page.Locator("#pipeSchedInterval").FillAsync("15");
        await Expect(s.Page.Locator("#pipeCopyRun")).ToBeEnabledAsync();
        await Expect(s.Page.Locator("#pipeCliSnippetPre")).ToContainTextAsync("pipeline-run");
        await Expect(s.Page.Locator("#pipeCliSnippetPre")).ToContainTextAsync(Key);
        await Expect(s.Page.Locator("#winSubmit")).ToBeEnabledAsync();

        // The built-in schedule switch shows on the header button and warns about running twice.
        await s.Page.Locator("#pipeSchedEnabled").CheckAsync();
        Assert.True(await PipelineDirtyAsync(s));
        await Expect(s.Page.Locator("#pipelineScheduleBtn")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#pipelineScheduleBtn")).ToHaveClassAsync(new Regex("\\bis-on\\b"));
        await Expect(s.Page.Locator("#pipelineScheduleLabel")).ToHaveTextAsync(await T(s, "pipe.schedBtnOn", "{ n: 15, mode: 'mock' }"));
        await Expect(s.Page.Locator("#winNotice")).ToContainTextAsync(await T(s, "pipe.winDuplicate"));

        // Registering saves the unsaved schedule first, then asks the server with confirmed: true.
        await s.Page.Locator("#winSubmit").ClickAsync();
        await s.Page.ConfirmAsync();
        // The save shows its own toast just before this one.
        await Expect(s.Page.Locator("#toast")).ToContainTextAsync(await T(s, "pipe.winDone_create"));
        await s.Page.WaitForFunctionAsync("() => !window.chatPipelineBridge.getContext().dirty");
        var saved = ReadPipeline(s, Key)["schedule"]!;
        Assert.True(saved["enabled"]!.GetValue<bool>());
        Assert.Equal(15, saved["intervalMinutes"]!.GetValue<int>());
        JsonNode create;
        lock (requests) create = requests.Single(r => r["operation"]!.GetValue<string>() == "create");
        Assert.Equal(Key, create["key"]!.GetValue<string>());
        Assert.True(create["confirmed"]!.GetValue<bool>());
        Assert.Equal(15, create["schedule"]!["intervalMinutes"]!.GetValue<int>());

        await Expect(s.Page.Locator("#winSubmit")).ToHaveTextAsync(await T(s, "pipe.winUpdate"));
        await Expect(s.Page.Locator("#winRemove")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#winStatus")).ToContainTextAsync("15");

        await s.Page.Locator("#winRemove").ClickAsync();
        await s.Page.ConfirmAsync();
        await Expect(s.Page.Locator("#winStatus")).ToHaveTextAsync(await T(s, "pipe.win_absent"));
        await Expect(s.Page.Locator("#winRemove")).ToBeHiddenAsync();
        lock (requests) Assert.Contains(requests, r => r["operation"]!.GetValue<string>() == "delete" && r["confirmed"]!.GetValue<bool>());

        await s.Page.Locator("#pipelineScheduleModal .modal-head .icon-btn").ClickAsync();
        await s.Page.ExpectModalClosedAsync("pipelineScheduleModal");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task UnsavedNewPipeline_CannotRegisterATask_UntilItIsSaved()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var requests = await FakeWindowsTasksAsync(s);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await s.Page.Locator("#pipelineTreeHead button[onclick^='newPipelineFromSidebar']").First.ClickAsync();

        await s.Page.EvaluateAsync("() => { document.querySelector('.pipe-more').open = true; }");
        await s.Page.Locator("#pipelineScheduleMenuBtn").ClickAsync();
        await s.Page.ExpectModalOpenAsync("pipelineScheduleModal");
        await Expect(s.Page.Locator("#winNotice")).ToContainTextAsync(await T(s, "pipe.win_saveFirst"));
        await Expect(s.Page.Locator("#winSubmit")).ToBeHiddenAsync();
        await Expect(s.Page.Locator("#winRemove")).ToBeHiddenAsync();
        lock (requests) Assert.DoesNotContain(requests, r => r["operation"]!.GetValue<string>() != "status");
        await s.AssertNoProblemsAsync();
    }
}
