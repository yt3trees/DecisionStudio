using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>Regression tests for pipeline editor sync bugs (STEP 2 LLM fields, branch editing, previous run, schedule interval).</summary>
[Collection(UiCollection.Name)]
public sealed class PipelineEditorRegressionTests(BrowserFixture fixture)
{
    private const string LlmKey = "Sample/ai/llm-preprocess-extract-sample";
    private const string BranchKey = "Sample/multi-branch-triage-sample";
    private const string PlainKey = "Sample/log-triage-sample";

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

    private static void EditPipelineFile(AppSession s, string key, Action<JsonNode> edit)
    {
        var node = ReadPipeline(s, key);
        edit(node);
        File.WriteAllText(PipelineFile(s, key), node.ToJsonString());
    }

    private static Task SelectNodeAsync(AppSession s, string kind, string arg) =>
        s.EvalAsync<object?>($"(window.selectPipelineNode('{kind}', '{arg}'), null)");

    [UiFact]
    public async Task OpeningAndSaving_KeepsLlmFieldsWithoutAControl_AndClampsConcurrency()
    {
        await using var s = await AppSession.StartAsync(fixture);
        EditPipelineFile(s, LlmKey, p =>
        {
            p["preprocess"]!["llm"]!["effort"] = "high";
            p["preprocess"]!["llm"]!["concurrency"] = 12;
        });
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, LlmKey);
        await SelectNodeAsync(s, "step", "preprocess");

        Assert.False(await PipelineDirtyAsync(s), "opening must not mark the pipeline dirty");
        Assert.Equal("high", await s.EvalAsync<string>("window.kitPipeline.state.pipeline.preprocess.llm.effort"));
        Assert.Equal(8, await s.EvalAsync<int>("window.kitPipeline.state.pipeline.preprocess.llm.concurrency"));
        await Expect(s.Page.Locator("#pipePreLlmConcurrency")).ToHaveValueAsync("8");

        await s.EvalAsync<object?>("(() => { const el = document.getElementById('pipePreLlmNote'); el.value = 'edited note'; el.dispatchEvent(new Event('input', { bubbles: true })); return null; })()");
        Assert.True(await PipelineDirtyAsync(s));
        await s.Page.Locator("#pipelineSaveBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !window.chatPipelineBridge.getContext().dirty");
        var llm = ReadPipeline(s, LlmKey)["preprocess"]!["llm"]!;
        Assert.Equal("high", llm["effort"]!.GetValue<string>());
        Assert.Equal(8, llm["concurrency"]!.GetValue<int>());
        Assert.Equal("edited note", llm["note"]!.GetValue<string>());
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task PickedFolder_IsWhatTheRunReads_AndDoesNotFollowToAnotherPipeline()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var picked = Path.Combine(s.Root, "picked");
        Directory.CreateDirectory(picked);
        await File.WriteAllTextAsync(Path.Combine(picked, "only.txt"), "請求元: 選んだ商店\n請求金額: 100円");
        await s.OpenAsync("#/pipeline/Sample/invoice-risk-batch");
        await Expect(s.Page.Locator("#pipeCanvas")).ToBeVisibleAsync();
        await s.Page.Locator("#batchDirInput").SetInputFilesAsync(picked);
        await Expect(s.Page.Locator("#pipeFolderStagedText")).ToContainTextAsync("代わりに");
        Assert.Contains("instead of input.folderPath", await s.EvalAsync<string>("JSON.stringify(editorContext())"));

        await s.EvalAsync<bool>("runPipelinePreprocessOnly().then(() => true)");
        Assert.Equal("選んだ商店", await s.EvalAsync<string>("kitPipeline.state.previewResult.records.map(r => r.fields.vendor).join()"));

        await s.EvalAsync<bool>("navigateTo('pipeline', 'Sample/expense-claim-batch')");
        Assert.Equal(0, await s.EvalAsync<int>("kitPipeline.state.inlineFiles.length"));
        await Expect(s.Page.Locator("#pipeFolderStagedBadge")).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("hidden"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task DisabledLlmStep_WithOtherSettings_IsNotDeleted()
    {
        await using var s = await AppSession.StartAsync(fixture);
        EditPipelineFile(s, LlmKey, p =>
        {
            var llm = p["preprocess"]!["llm"]!.AsObject();
            llm["enabled"] = false;
            llm["prompt"] = "";
            llm.Remove("outputSchema");
            llm["model"] = "haiku";
            llm["effort"] = "low";
        });
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, LlmKey);
        await SelectNodeAsync(s, "step", "preprocess");
        Assert.False(await PipelineDirtyAsync(s));
        Assert.Equal("haiku", await s.EvalAsync<string>("window.kitPipeline.state.pipeline.preprocess.llm.model"));
        Assert.Equal("low", await s.EvalAsync<string>("window.kitPipeline.state.pipeline.preprocess.llm.effort"));
    }

    [UiFact]
    public Task BranchLabelAndId_CanBeTypedContinuously_InCanvasView() => TypeBranchLabelAndIdAsync("canvas");

    [UiFact]
    public Task BranchLabelAndId_CanBeTypedContinuously_InOutlineView() => TypeBranchLabelAndIdAsync("outline");

    private async Task TypeBranchLabelAndIdAsync(string view)
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, BranchKey);
        await s.EvalAsync<object?>($"(window.setPipelineView('{view}'), null)");
        await SelectNodeAsync(s, "branch", "b0");

        foreach (var field in new[] { "label", "id" })
        {
            var input = s.Page.Locator($"input[oninput^=\"updatePipelineBranchField(0, '{field}'\"]").First;
            await input.ClickAsync();
            await input.FillAsync("");
            await input.PressSequentiallyAsync("abcd");
            await Expect(input).ToBeFocusedAsync();
            await Expect(input).ToHaveValueAsync("abcd");
            Assert.Equal("abcd", await s.EvalAsync<string>($"window.kitPipeline.state.pipeline.branches[0].{field}"));
        }

        Assert.Contains("abcd", await s.Page.Locator("#pipeBranchesBox .pipe-branch-item").First.InnerTextAsync());
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task BranchCondition_MissingOperator_IsNumeric_AndNestedGroupsAreReadOnly()
    {
        await using var s = await AppSession.StartAsync(fixture);
        EditPipelineFile(s, BranchKey, p =>
        {
            var branches = p["branches"]!.AsArray();
            branches[0]!["condition"] = JsonNode.Parse("""{"input":"score","value":5}""");
            branches[1]!["condition"] = JsonNode.Parse(
                """{"all":[{"any":[{"input":"a","operator":"eq","stringValue":"x"},{"input":"b","operator":"eq","stringValue":"y"}]},{"input":"c","operator":"eq","stringValue":"z"}]}""");
        });
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, BranchKey);
        await SelectNodeAsync(s, "branch", "b0");

        var row = s.Page.Locator(".pipe-cond-row").First;
        await Expect(row.Locator("select")).ToHaveValueAsync("gte");
        var value = row.Locator("input[type=number]");
        await Expect(value).ToHaveValueAsync("5");
        await value.FillAsync("6");
        var cond = await s.EvalAsync<string>("JSON.stringify(window.kitPipeline.state.pipeline.branches[0].condition)");
        Assert.Contains("\"value\":6", cond);
        Assert.DoesNotContain("stringValue", cond);

        await SelectNodeAsync(s, "branch", "b1");
        var rows = s.Page.Locator(".pipe-cond-row");
        await Expect(rows).ToHaveCountAsync(2);
        Assert.Equal(0, await rows.Nth(0).Locator("input").CountAsync());
        Assert.Contains(await s.EvalAsync<string>("t('routes.nestedJsonOnly')"), await rows.Nth(0).InnerTextAsync());
        var nested = await s.EvalAsync<string>("JSON.stringify(window.kitPipeline.state.pipeline.branches[1].condition.all[0])");
        Assert.Contains("\"any\"", nested);
        Assert.DoesNotContain("\"input\":\"\"", nested);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task BranchCondition_IsPickedFromTheItemsOfTheRecords()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, BranchKey);
        await SelectNodeAsync(s, "branch", "b1");
        var row = s.Page.Locator("#pipeInspector .pipe-cond-row").First;
        var path = row.Locator("[data-pick=branch]");
        var list = s.Page.Locator("#pickList");

        // Before a test, what the definitions say; the list tells how to get the real ones.
        await path.ClickAsync();
        await Expect(list).ToContainTextAsync("ticketType");
        await Expect(list).ToContainTextAsync(await s.EvalAsync<string>("t('pipe.branchFieldsGuessed')"));
        await path.PressAsync("Escape");
        Assert.False(await PipelineDirtyAsync(s), "looking at the list must not change the pipeline");

        await s.Page.Locator("#pipeDrawer [data-subtab=preview]").ClickAsync();
        await s.Page.Locator("#pipeSubPanel-preview button[onclick^='runPipelinePreprocessOnly']").ClickAsync();
        await s.Page.WaitForFunctionAsync(
            "() => !document.getElementById('scriptConfirmModal').classList.contains('hidden') || window.kitPipeline.state.previewResult");
        if (await s.Page.Locator("#scriptConfirmModal").IsVisibleAsync())
        {
            await s.Page.Locator("#scriptConfirmModal .btn-primary").ClickAsync();
        }

        await s.Page.WaitForFunctionAsync("() => window.kitPipeline.state.previewResult", null, new() { Timeout = 60_000 });
        await SelectNodeAsync(s, "branch", "b1");

        // "claim" belongs to the input that a branch writes after it was chosen.
        await path.ClickAsync();
        await Expect(list).ToContainTextAsync("checks.overLimit");
        await Expect(list).Not.ToContainTextAsync("claim.");
        await path.PressAsync("Escape");

        // The value of a text item is one the records have.
        await Expect(path).ToHaveValueAsync("ticketType");
        await row.Locator("[data-compare-value]").ClickAsync();
        await Expect(list.Locator("[role=option]")).ToHaveTextAsync(["expense", "bug", "inquiry"]);
        await list.Locator("[role=option]").Nth(1).ClickAsync();
        Assert.Contains("\"stringValue\":\"bug\"", await FirstTermAsync(s));

        await path.FillAsync("overLimit");
        await path.PressAsync("Enter");
        await Expect(row.Locator("select[data-compare-value]")).ToHaveValueAsync("true");
        Assert.Equal("{\"input\":\"checks.overLimit\",\"operator\":\"eq\",\"stringValue\":\"true\"}", await FirstTermAsync(s));
        await path.FillAsync("checks.overLimt");
        await Expect(row.Locator(".pick-note")).ToContainTextAsync(await s.EvalAsync<string>("t('pipe.branchFieldUnseen')"));
        await s.AssertNoProblemsAsync();
    }

    private static Task<string> FirstTermAsync(AppSession s) =>
        s.EvalAsync<string>("(c => JSON.stringify({ input: c.input, operator: c.operator, stringValue: c.stringValue, value: c.value }))(window.kitPipeline.state.pipeline.branches[1].condition.all[0])");

    [UiFact]
    public async Task PreviousRun_ListsTheRoutesItsRecordsWentTo()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.Page.RouteAsync("**/api/pipeline-runs/run-1", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "application/json",
            Body = """{"runId":"run-1","records":[{"execution":{"route":"review","routeLabel":"要確認"}},{"execution":{"route":"approve","routeLabel":"承認"}},{"execution":{"route":"review","routeLabel":"要確認"}},{}]}"""
        }));
        EditPipelineFile(s, BranchKey, p =>
        {
            p["input"]!["sourceType"] = "previous-run";
            p["input"]!["previousRunId"] = "run-1";
        });
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, BranchKey);
        await SelectNodeAsync(s, "step", "input");
        var filter = s.Page.Locator("#pipePrevRouteFilter");
        await filter.ClickAsync();
        var options = s.Page.Locator("#pickList [role=option]");
        await Expect(options).ToHaveCountAsync(2);
        await Expect(options.First).ToContainTextAsync("要確認");
        await options.First.ClickAsync();
        await Expect(filter).ToHaveValueAsync("review");
        Assert.Equal("review", await s.EvalAsync<string>("window.kitPipeline.state.pipeline.input.previousRouteFilter"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task PreviousRunId_IsNeverChangedByLoading()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.Page.RouteAsync("**/api/pipeline-runs?limit=50", route => route.FulfillAsync(new()
        {
            Status = 200,
            ContentType = "application/json",
            Body = """[{"runId":"run-other","timestamp":"2026-01-01T00:00:00Z","pipelineName":"other","pipelineKey":"x","processedCount":3}]"""
        }));
        EditPipelineFile(s, BranchKey, p =>
        {
            p["input"]!["sourceType"] = "previous-run";
            p["input"]!["previousRunId"] = "run-gone-123";
        });
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, BranchKey);
        await SelectNodeAsync(s, "step", "input");
        await Expect(s.Page.Locator("#pipePrevRunId")).ToHaveValueAsync("run-gone-123");
        Assert.Equal("run-gone-123", await s.EvalAsync<string>("window.kitPipeline.state.pipeline.input.previousRunId"));
        Assert.False(await PipelineDirtyAsync(s));

        await OpenPipelineAsync(s, PlainKey);
        await SelectNodeAsync(s, "step", "input");
        await s.Page.Locator("#pipeSrcPanel-previous-run").WaitForAsync(new() { State = WaitForSelectorState.Attached });
        Assert.Equal("", await s.EvalAsync<string>("window.kitPipeline.state.pipeline.input.previousRunId || ''"));
        Assert.False(await PipelineDirtyAsync(s), "a pipeline without previousRunId must not get one assigned on load");

        await s.EvalAsync<object?>("(window.setPipelineSourceType('previous-run'), null)");
        await s.Page.Locator("#pipePrevRunId").SelectOptionAsync("run-other");
        Assert.Equal("run-other", await s.EvalAsync<string>("window.kitPipeline.state.pipeline.input.previousRunId"));
        Assert.True(await PipelineDirtyAsync(s));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task CopyToast_ShowsTheTranslatedText_NotAKey()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await s.EvalAsync<object?>(@"(() => {
            Object.defineProperty(navigator, 'clipboard', { value: { writeText: () => Promise.resolve() }, configurable: true });
            const wrap = document.createElement('div'); wrap.className = 'pipe-guide-snip';
            wrap.innerHTML = '<pre>x</pre><button type=""button"" id=""copyProbe"">c</button>';
            document.body.appendChild(wrap);
            window.copyGuideSnippet(document.getElementById('copyProbe'));
            return null;
        })()");
        var toast = await s.Page.ToastAsync();
        Assert.DoesNotContain("common.copied", toast);
        Assert.Contains(await s.EvalAsync<string>("t('toast.copied')"), toast);
    }

    [UiFact]
    public async Task ScheduleInterval_OutOfRangeOrNotANumber_IsFlaggedAndNeverSaved()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, PlainKey);
        var before = await s.EvalAsync<int>("window.kitPipeline.state.pipeline.schedule.intervalMinutes");
        var field = s.Page.Locator("#pipeSchedInterval");

        foreach (var bad in new[] { "20000", "0", "abc", "1.5", "" })
        {
            await s.EvalAsync<object?>($"(() => {{ const el = document.getElementById('pipeSchedInterval'); el.value = '{bad}'; el.dispatchEvent(new Event('input', {{ bubbles: true }})); return null; }})()");
            await Expect(field).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("\\bis-invalid\\b"));
            Assert.Equal(before, await s.EvalAsync<int>("window.kitPipeline.state.pipeline.schedule.intervalMinutes"));
        }

        await s.EvalAsync<object?>("(() => { const el = document.getElementById('pipeSchedInterval'); el.value = '10080'; el.dispatchEvent(new Event('input', { bubbles: true })); return null; })()");
        await Expect(field).Not.ToHaveClassAsync(new System.Text.RegularExpressions.Regex("\\bis-invalid\\b"));
        Assert.Equal(10080, await s.EvalAsync<int>("window.kitPipeline.state.pipeline.schedule.intervalMinutes"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task EditorHeader_FoldsDetailsIntoTheMoreMenu_AndZoomNeverShrinksBelowNinety()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, PlainKey);

        // Details, env, schedule and versions live in the ••• menu; Run sits at the
        // right end of the pipeline actions, and the schedule pill only shows while on.
        await Expect(s.Page.Locator("#pipelineScheduleBtn")).ToBeHiddenAsync();
        Assert.True(await s.EvalAsync<bool>(
            "Boolean(document.querySelector('.pipe-more').compareDocumentPosition(document.getElementById('pipelineRunBtn')) & Node.DOCUMENT_POSITION_FOLLOWING)"));
        await s.Page.Locator(".pipe-more > summary").ClickAsync();
        await Expect(s.Page.Locator("#pipelineMetaMenu > summary")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#pipelineEnvBtn")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#pipelineScheduleMenuBtn")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#pipelineVersionsBtn")).ToBeVisibleAsync();
        await s.Page.Keyboard.PressAsync("Escape");

        // The results drawer's zero counts stay hidden until something has run.
        foreach (var id in new[] { "pipePreviewCount", "pipeResultCount", "pipePostCount", "pipeLogCount" })
            await Expect(s.Page.Locator("#" + id)).ToBeHiddenAsync();

        // Zooming out stops at 90% and folds the nodes instead of shrinking the text.
        await s.EvalAsync<object?>("(setPipelineView('canvas'), zoomPipelineCanvas(-1), zoomPipelineCanvas(-1), null)");
        await Expect(s.Page.Locator("#pipeZoomLabel")).ToHaveTextAsync("90%");
        await Expect(s.Page.Locator("#pipeCanvas")).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("\\bis-compact\\b"));
        Assert.Equal("none", await s.EvalAsync<string>(
            "getComputedStyle(document.querySelector('#pipeCanvas .pc-step .pc-node-sub')).display"));
        await s.AssertNoProblemsAsync();
    }
}
