using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>The pipeline studio: open, edit, save, run in Mock mode, look at the results.</summary>
[Collection(UiCollection.Name)]
public sealed class PipelineTests(BrowserFixture fixture)
{
    private static ILocator TreePipeline(IPage page, string key) =>
        page.Locator($"#pipelineTree .tree-item:has(.tree-label[title$=\"{key}\"])");

    private static async Task OpenPipelineViewAsync(AppSession s)
    {
        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized && !document.getElementById('pipelineWorkspace').classList.contains('hidden')");
    }

    private static async Task OpenPipelineAsync(AppSession s, string key)
    {
        await TreePipeline(s.Page, key).First.ClickAsync();
        await s.Page.WaitForFunctionAsync("k => window.kitPipeline.state.currentKey === k", key);
    }

    private static Task<bool> PipelineDirtyAsync(AppSession s) =>
        s.EvalAsync<bool>("window.chatPipelineBridge.getContext().dirty");

    private static string[] SampleKeys(AppSession s) =>
        Directory.EnumerateFiles(s.PipelinesDir, "*.pipeline.json", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(s.PipelinesDir, f).Replace('\\', '/').Replace(".pipeline.json", ""))
            .OrderBy(k => k)
            .ToArray();

    [UiFact]
    public async Task ChainedProfile_OpensInEditorAndReturnsToSource()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        const string key = "Sample/pr-to-security-chain-sample";
        const string profile = "Sample/security/agent-safety-gate-ja";
        var usage = s.Page.Locator("#profileUsage");
        await usage.SelectOptionAsync("unused");
        var row = s.Page.Locator($"#folderTree .tree-label[title$='{profile}']");
        await Expect(row).ToHaveCountAsync(0);
        await usage.SelectOptionAsync("used");
        await Expect(row).ToBeVisibleAsync();
        await OpenPipelineViewAsync(s);
        await s.Page.Locator("#treeFilterInput").FillAsync(key);
        await TreePipeline(s.Page, key).Locator(".tree-caret-btn").ClickAsync();
        await Expect(s.Page.Locator(".tree-child-profile")).ToHaveCountAsync(3);
        await s.Page.Locator($".tree-child-profile .tree-label[title*='{profile}']").ClickAsync();
        await Expect(s.Page.Locator("#pipelineOrigin")).ToBeVisibleAsync();
        // The profile is shown under its pipeline, not in the other list.
        await Expect(s.Page.Locator("#folderTree")).ToBeHiddenAsync();
        await Expect(s.Page.Locator(".tree-child-profile.selected")).ToHaveCountAsync(1);
        await Expect(s.Page.Locator(".tree-child-profile.selected .tree-ref-shared")).ToBeVisibleAsync();
        Assert.Equal("editor", await s.EvalAsync<string>("state.profileMode"));
        Assert.Equal(key, await s.EvalAsync<string>("editorContext().originPipelineKey"));
        await s.Page.Locator("#pipelineOrigin").ClickAsync();
        await s.Page.WaitForFunctionAsync("k => window.kitPipeline.state.currentKey === k", key);
        await Expect(TreePipeline(s.Page, key)).ToHaveClassAsync(new Regex("selected"));

        // Opening another pipeline moves the open branch; the Profiles tab still lists every profile.
        await s.Page.Locator("#treeFilterInput").FillAsync("");
        await TreePipeline(s.Page, key).Locator(".tree-caret-btn").ClickAsync();
        await Expect(s.Page.Locator(".tree-child-profile")).ToHaveCountAsync(0);
        await OpenPipelineAsync(s, "Sample/invoice-risk-batch");
        await Expect(s.Page.Locator(".tree-child-profile")).ToHaveCountAsync(1);
        await s.Page.Locator(".tree-child-profile").ClickAsync();
        await Expect(s.Page.Locator(".tree-child-profile.selected")).ToHaveCountAsync(1);
        await s.Page.Locator("#viewTabProfile").ClickAsync();
        await Expect(s.Page.Locator("#folderTree")).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task SwitchingProfilesOfAPipeline_KeepsTheBackLinkWhileTestsRun()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, "Sample/pr-to-security-chain-sample");
        var children = s.Page.Locator(".tree-child-profile");
        await children.Nth(0).ClickAsync();
        await Expect(s.Page.Locator("#pipelineOrigin")).ToBeVisibleAsync();
        await s.EvalAsync<bool>("(switchMode('try'), true)");

        // Hold the automatic test run: what is on screen now is what the user sees before it ends.
        await s.EvalAsync<bool>(@"(() => {
            const back = document.getElementById('pipelineOrigin');
            window.__backHidden = 0;
            new MutationObserver(() => { if (back.classList.contains('hidden')) window.__backHidden++; })
                .observe(back, { attributes: true, attributeFilter: ['class'] });
            const run = window.autoRunTests;
            window.autoRunTests = async () => { await new Promise(done => { window.__releaseTests = done; }); return run(); };
            return true;
        })()");
        await children.Nth(1).ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.__releaseTests");
        await Expect(s.Page.Locator("#pipelineOrigin")).ToBeVisibleAsync(new() { Timeout = 1_000 });
        await Expect(children.Nth(1)).ToHaveClassAsync(new Regex("selected"), new() { Timeout = 1_000 });
        Assert.Equal("editor", await s.EvalAsync<string>("state.profileMode"));

        // A tab picked in the meantime stays picked.
        await s.EvalAsync<bool>("(switchMode('tests'), window.__releaseTests(), true)");
        await s.Page.WaitForFunctionAsync("() => !state.openingFromPipeline");
        Assert.Equal("tests", await s.EvalAsync<string>("state.profileMode"));
        Assert.Equal(0, await s.EvalAsync<int>("window.__backHidden"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task Home_StartsWithThePipelineList()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync("#/home");
        await Expect(s.Page.Locator("#viewTabPipeline")).ToHaveAttributeAsync("aria-selected", "true");
        await Expect(s.Page.Locator("#pipelineTree .tree-item").First).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#folderTree")).ToBeHiddenAsync();
        Assert.Equal("home", await s.EvalAsync<string>("state.view"));

        // New items go to the list on screen.
        await s.EvalAsync<object?>("(handleCommand('new-folder'), null)");
        Assert.Equal("pipeline", await s.EvalAsync<string>("state.folderModalScope"));
        await s.Page.Keyboard.PressAsync("Escape");
        await s.EvalAsync<object?>("(handleCommand(runShortcut({ ctrlKey: true, key: 'n' })), null)");
        await Expect(s.Page.Locator("#pipelineWorkspace")).ToBeVisibleAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline.state.initialized && !window.kitPipeline.state.emptyState && !window.kitPipeline.state.currentKey");

        // An address typed into the open page, then the same address on a fresh page.
        await s.EvalAsync<object?>("(location.hash = '#/profile/Sample/engineering/bug-triage-ja', null)");
        await Expect(s.Page.Locator("#viewTabProfile")).ToHaveAttributeAsync("aria-selected", "true");
        await s.OpenAsync("?fresh=1#/profile/Sample/engineering/bug-triage-ja");
        await Expect(s.Page.Locator("#viewTabProfile")).ToHaveAttributeAsync("aria-selected", "true");
        await Expect(s.Page.Locator("#folderTree")).ToBeVisibleAsync();
        await s.WaitForProfileAsync("Sample/engineering/bug-triage-ja");
        await s.EvalAsync<object?>("(handleCommand(runShortcut({ ctrlKey: true, key: 'n' })), null)");
        await Expect(s.Page.Locator("#newProfileModal")).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task Shortcuts_ActOnThePipelineOnScreen_NotTheProfileBehindIt()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, "Sample/invoice-risk-batch");
        var writes = new List<string>();
        s.Page.Request += (_, r) => { if (r.Method is "PUT" or "POST") writes.Add(r.Method + " " + new Uri(r.Url).AbsolutePath); };

        await s.EvalAsync<object?>("(handleCommand('run'), handleCommand('run-tests'), null)");
        Assert.False(await s.EvalAsync<bool>("!!state.playAbort"));
        await s.Page.Keyboard.PressAsync("Control+s");
        await s.Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await s.Page.WaitForTimeoutAsync(500);
        Assert.Contains(writes, w => w.Contains("/api/pipelines"));
        Assert.DoesNotContain(writes, w => w.Contains("/api/profiles") || w.Contains("test-run"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task Profile_ShowsItsPipelines_AndAnUnusedOneStartsADraft()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        var tabs = s.Page.Locator(".view-switch .view-tab");
        await Expect(tabs.First).ToHaveAttributeAsync("data-view-tab", "pipeline");

        const string used = "Sample/security/agent-safety-gate-ja";
        await s.SelectProfileAsync(used);
        var links = s.Page.Locator("#profileUsedBy .link-btn");
        await Expect(links.First).ToBeVisibleAsync();
        var target = await s.EvalAsync<string>("pipelinesUsingProfile(state.selectedKey)[0].pipelineKey");
        await links.First.ClickAsync();
        await s.Page.WaitForFunctionAsync("k => window.kitPipeline.state.currentKey === k", target);

        await s.Page.Locator("#viewTabProfile").ClickAsync();
        const string unused = "Sample/engineering/bug-triage";
        await s.SelectProfileAsync(unused);
        await Expect(links).ToHaveCountAsync(1);
        await links.First.ClickAsync();
        await Expect(s.Page.Locator("#pipelineWorkspace")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#pipeProfileSelect")).ToHaveValueAsync(unused);
        Assert.Equal("", await s.EvalAsync<string>("window.kitPipeline.state.currentKey"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task EverySamplePipeline_OpensWithoutErrorsAndStaysClean()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        foreach (var key in SampleKeys(s))
        {
            await OpenPipelineAsync(s, key);
            await Expect(s.Page.Locator("#pipeCanvas")).ToBeVisibleAsync();
            foreach (var tab in new[] { "preview", "results", "post", "logs" })
            {
                await s.Page.Locator($"#pipeDrawer [data-subtab={tab}]").ClickAsync();
                await Expect(s.Page.Locator($"#pipeSubPanel-{tab}")).Not.ToHaveClassAsync(new Regex("\\bhidden\\b"));
            }

            foreach (var step in new[] { "#pipeStepInput", "#pipeStepPreprocess", "#pipeStepDecision", "#pipeStepPost" })
            {
                var summary = s.Page.Locator($"{step} > summary, {step} .pipe-step-summary").First;
                if (await summary.IsVisibleAsync())
                {
                    await summary.ClickAsync();
                }
            }

            Assert.False(await PipelineDirtyAsync(s), $"{key}: opening a pipeline must not make it dirty");
            await Expect(s.Page.Locator("#pipelineDirtyBadge")).ToBeHiddenAsync();
        }

        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task NewPipeline_SaveDuplicateDelete()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await s.Page.Locator("#pipelineTreeHead button[onclick^='newPipelineFromSidebar']").First.ClickAsync();
        // Details lives in the header ••• menu now; a new draft opens it by itself.
        await s.Page.EvaluateAsync("() => { document.querySelector('.pipe-more').open = true; document.getElementById('pipelineMetaMenu').open = true; }");
        await s.Page.Locator("#pipelineNameInput").FillAsync("UI test pipeline");
        await s.Page.Locator("#pipelineKeyInput").FillAsync("ui-tests/new-pipeline");
        await s.Page.Locator("#pipelineDescInput").FillAsync("made by a UI test");
        Assert.True(await PipelineDirtyAsync(s));

        await s.Page.Locator("#pipelineSaveBtn").ClickAsync();
        var file = Path.Combine(s.PipelinesDir, "ui-tests", "new-pipeline.pipeline.json");
        await s.Page.WaitForFunctionAsync("() => !window.chatPipelineBridge.getContext().dirty");
        Assert.True(File.Exists(file));
        Assert.Equal("UI test pipeline", JsonNode.Parse(File.ReadAllText(file))!["name"]!.GetValue<string>());
        await Expect(TreePipeline(s.Page, "ui-tests/new-pipeline")).ToBeVisibleAsync();

        await s.Page.EvaluateAsync("() => { document.querySelector('.pipe-more').open = true; document.getElementById('pipelineMetaMenu').open = true; }");
        await s.Page.Locator("#pipelineDupBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline.state.currentKey !== 'ui-tests/new-pipeline'");
        var dupKey = await s.EvalAsync<string>("window.kitPipeline.state.currentKey");
        Assert.True(File.Exists(Path.Combine(s.PipelinesDir, dupKey.Replace('/', Path.DirectorySeparatorChar) + ".pipeline.json")), "duplicate should be saved as " + dupKey);

        if (await s.Page.Locator("#pipelineMetaMenu").GetAttributeAsync("open") is null)
        {
            await s.Page.EvaluateAsync("() => { document.querySelector('.pipe-more').open = true; document.getElementById('pipelineMetaMenu').open = true; }");
        }

        await s.Page.Locator("#pipelineDelBtn").ClickAsync();
        await s.Page.ConfirmAsync();
        await Expect(TreePipeline(s.Page, dupKey)).ToHaveCountAsync(0);
        Assert.False(File.Exists(Path.Combine(s.PipelinesDir, dupKey.Replace('/', Path.DirectorySeparatorChar) + ".pipeline.json")));
        Assert.True(File.Exists(file));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task OpeningThePipelineView_WithoutALastPipeline_ShowsTheEmptyState_NotADraft()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);

        await Expect(s.Page.Locator("#pipelineEmptyState")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#pipelineWorkspace .pipeline-shell")).ToBeHiddenAsync();
        await Expect(s.Page.Locator("#pipelineSaveBtn")).ToBeDisabledAsync();
        await Expect(s.Page.Locator("#pipelineTree .tree-label:text-is('New Pipeline')")).ToHaveCountAsync(0);
        Assert.True(await s.EvalAsync<bool>("window.kitPipeline.state.emptyState"));

        await s.Page.Locator("#pipelineEmptyNewBtn").ClickAsync();
        await Expect(s.Page.Locator("#pipelineEmptyState")).ToBeHiddenAsync();
        await Expect(s.Page.Locator("#pipelineWorkspace .pipeline-shell")).ToBeVisibleAsync();
        Assert.False(await s.EvalAsync<bool>("window.kitPipeline.state.emptyState"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task LeavingAnUnsavedPipeline_AsksFirst()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        var keys = SampleKeys(s);
        await OpenPipelineAsync(s, keys[0]);
        await s.Page.Locator(".pipe-more > summary").ClickAsync();
        await s.Page.Locator("#pipelineMetaMenu > summary").ClickAsync();
        await s.Page.Locator("#pipelineDescInput").FillAsync("unsaved edit");
        Assert.True(await PipelineDirtyAsync(s));

        await TreePipeline(s.Page, keys[1]).ClickAsync();
        await s.Page.CancelConfirmAsync();
        Assert.Equal(keys[0], await s.EvalAsync<string>("window.kitPipeline.state.currentKey"));
        Assert.True(await PipelineDirtyAsync(s), "cancel keeps the draft");

        await TreePipeline(s.Page, keys[1]).ClickAsync();
        await s.Page.ExpectModalOpenAsync("confirmModal");
        await s.Page.Locator("#confirmModalAltBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("k => window.kitPipeline.state.currentKey === k", keys[1]);
        Assert.DoesNotContain("unsaved edit", File.ReadAllText(Path.Combine(s.PipelinesDir, keys[0] + ".pipeline.json")));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ScriptSourcePipeline_RunsInMock_AndShowsResults()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, "Sample/log-triage-sample");

        await s.Page.Locator("#pipelineRunBtn").ClickAsync();
        // Scripts ask for confirmation before they run.
        var scriptConfirm = s.Page.Locator("#scriptConfirmModal");
        await s.Page.WaitForFunctionAsync(
            "() => !document.getElementById('scriptConfirmModal').classList.contains('hidden') || document.getElementById('pipelineRunBtn').classList.contains('is-busy')",
            null, new() { Timeout = 30_000 });
        if (await scriptConfirm.IsVisibleAsync())
        {
            await s.Page.Locator("#scriptConfirmRunBtn").ClickAsync();
        }

        await s.Page.WaitForFunctionAsync(
            "() => window.kitPipeline.state.runResult?.runId && !document.getElementById('pipelineRunBtn').classList.contains('is-busy')",
            null, new() { Timeout = 60_000 });
        var processed = await s.EvalAsync<int>("window.kitPipeline.state.runResult.processedCount");
        Assert.True(processed > 0, "the sample script should produce records: " + await s.EvalAsync<string>(
            "(() => { const r = window.kitPipeline.state.runResult; return JSON.stringify({ error: r.errorMessage, logs: (r.logs || []).slice(0, 20), problems: r.preprocess }); })()"));
        Assert.Equal(0, await s.EvalAsync<int>("window.kitPipeline.state.runResult.errorCount"));
        await Expect(s.Page.Locator("#pipeSubPanel-results")).Not.ToHaveClassAsync(new Regex("\\bhidden\\b"));
        await Expect(s.Page.Locator("#batchResultsTbody tr")).ToHaveCountAsync(processed);

        // Filtering and searching the result table.
        await s.Page.Locator("#pipeResultSearchInput").FillAsync("zzz-no-such-record");
        await Expect(s.Page.Locator("#batchResultsTbody tr.batch-row-clickable")).ToHaveCountAsync(0);
        await s.Page.Locator("#pipeResultSearchInput").FillAsync("");
        await Expect(s.Page.Locator("#batchResultsTbody tr.batch-row-clickable")).ToHaveCountAsync(processed);

        // Built-in columns have value filters too.
        await s.Page.Locator(".pipe-col-filter-btn[onclick*='meta:status']").ClickAsync();
        await s.Page.Locator("#pipeColFilterPop [data-act=none]").ClickAsync();
        await s.Page.Locator("#pipeColFilterPop [data-act=ok]").ClickAsync();
        await Expect(s.Page.Locator("#batchResultsTbody tr.batch-row-clickable")).ToHaveCountAsync(0);
        await s.Page.Locator(".pipe-col-filter-btn[onclick*='meta:status']").ClickAsync();
        await s.Page.Locator("#pipeColFilterPop [data-act=reset]").ClickAsync();
        await Expect(s.Page.Locator("#batchResultsTbody tr.batch-row-clickable")).ToHaveCountAsync(processed);

        // A table wider than the view gets a scrollbar stuck under it.
        await s.Page.SetViewportSizeAsync(900, 700);
        var bar = s.Page.Locator("#batchResultsWrap + .pipe-hscroll");
        await Expect(bar).ToBeVisibleAsync();
        await bar.EvaluateAsync("b => b.scrollLeft = 120");
        await s.Page.WaitForFunctionAsync("() => document.getElementById('batchResultsWrap').scrollLeft > 0");
        await s.Page.SetViewportSizeAsync(1400, 900);

        // Record detail modal opens and closes.
        await s.Page.Locator("#batchResultsTbody tr.batch-row-clickable").First.ClickAsync();
        await s.Page.ExpectModalOpenAsync("recordDetailModal");
        await s.Page.Keyboard.PressAsync("Escape");
        await s.Page.ExpectModalClosedAsync("recordDetailModal");

        // The run is listed in the run history and CSV export downloads a file.
        await Expect(s.Page.Locator("#pipelineRunHistorySelect option")).Not.ToHaveCountAsync(1);
        var download = await s.Page.RunAndWaitForDownloadAsync(() => s.Page.Locator("#pipeExportCsvBtn").ClickAsync());
        var path = await download.PathAsync();
        Assert.True(new FileInfo(path!).Length > 0);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task FolderPipeline_PreprocessOnly_PreviewsTheSandboxCopyOfTheSamples()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, "Sample/invoice-risk-batch");
        var folder = await s.Page.Locator("#batchFolderPath").InputValueAsync();
        Assert.Equal("samples/invoice-risk/inbox", folder); // Relative: read from the sandbox, checked by the paths below.

        await s.Page.Locator("#pipeDrawer [data-subtab=preview]").ClickAsync();
        await s.Page.Locator("#pipeSubPanel-preview button[onclick^='runPipelinePreprocessOnly']").ClickAsync();
        await s.Page.WaitForFunctionAsync(
            "() => !document.getElementById('scriptConfirmModal').classList.contains('hidden') || window.kitPipeline.state.previewResult",
            null, new() { Timeout = 30_000 });
        if (await s.Page.Locator("#scriptConfirmModal").IsVisibleAsync())
        {
            await s.Page.Locator("#scriptConfirmRunBtn").ClickAsync();
        }

        await s.Page.WaitForFunctionAsync("() => window.kitPipeline.state.previewResult", null, new() { Timeout = 60_000 });
        Assert.True(await s.EvalAsync<bool>("window.kitPipeline.state.previewResult.success"),
            await s.EvalAsync<string>("JSON.stringify(window.kitPipeline.state.previewResult.errorMessage || window.kitPipeline.state.previewResult.logs || '')"));
        var paths = await s.EvalAsync<string[]>("window.kitPipeline.state.previewResult.records.map(r => r.fields.path)");
        Assert.All(paths, p => Assert.StartsWith(s.Root, p, StringComparison.OrdinalIgnoreCase));
        var inbox = Directory.GetFiles(Path.Combine(s.Root, "samples", "invoice-risk", "inbox"), "*.txt").Length;
        await Expect(s.Page.Locator("#pipePreviewTbody tr")).ToHaveCountAsync(inbox);
        Assert.False(await PipelineDirtyAsync(s), "a preview must not change the pipeline");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task PipelineFolder_CreateAndDeleteFromTheSidebar()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await s.Page.Locator("#pipelineTreeHead button[onclick^='openCreateFolderModal']").ClickAsync();
        await s.Page.ExpectModalOpenAsync("folderModal");
        await s.Page.Locator("#folderModalInput").FillAsync("batch/nightly");
        await s.Page.Locator("#folderModalSubmit").ClickAsync();
        await s.Page.ExpectModalClosedAsync("folderModal");
        Assert.True(Directory.Exists(Path.Combine(s.PipelinesDir, "batch", "nightly")));
        var nightly = s.Page.Locator("#pipelineTree .tree-item[aria-expanded]:has(.tree-label[title=\"nightly\"])");
        await Expect(nightly).ToBeVisibleAsync();

        await nightly.HoverAsync();
        await nightly.Locator("button[onclick^='confirmDeleteFolder']").ClickAsync();
        await s.Page.ConfirmAsync();
        await Expect(nightly).ToHaveCountAsync(0);
        Assert.False(Directory.Exists(Path.Combine(s.PipelinesDir, "batch", "nightly")));
        await s.AssertNoProblemsAsync();
    }

    private static ILocator PipelineFolder(IPage page, string name) =>
        page.Locator($"#pipelineTree .tree-item[aria-expanded]:has(.tree-label[title=\"{name}\"])");

    private static string PipelineFile(AppSession s, string key) =>
        Path.Combine(s.PipelinesDir, key.Replace('/', Path.DirectorySeparatorChar) + ".pipeline.json");

    [UiFact]
    public async Task PipelineNamesWithApostropheAndHash_CreateOpenDuplicateMoveDelete()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        const string folder = "it's #1";

        await s.Page.Locator("#pipelineTreeHead button[onclick^='openCreateFolderModal']").ClickAsync();
        await s.Page.Locator("#folderModalInput").FillAsync(folder);
        await s.Page.Locator("#folderModalSubmit").ClickAsync();
        await s.Page.ExpectModalClosedAsync("folderModal");
        await Expect(PipelineFolder(s.Page, folder)).ToBeVisibleAsync();

        // New pipeline from the folder's + button.
        await PipelineFolder(s.Page, folder).HoverAsync();
        await PipelineFolder(s.Page, folder).Locator("button[onclick^='newPipelineFromSidebar']").ClickAsync();
        await Expect(s.Page.Locator("#pipelineKeyInput")).ToHaveValueAsync(new Regex("^" + Regex.Escape(folder) + "/"));
        await s.Page.Locator("#pipelineNameInput").FillAsync("Quoted pipeline");
        await s.Page.Locator("#pipelineKeyInput").FillAsync($"{folder}/quoted");
        await s.Page.Locator("#pipelineSaveBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !window.chatPipelineBridge.getContext().dirty");
        Assert.True(File.Exists(PipelineFile(s, $"{folder}/quoted")));

        // Open it from the tree after switching to another pipeline.
        await OpenPipelineAsync(s, SampleKeys(s).First(k => k.StartsWith("Sample/")));
        await OpenPipelineAsync(s, $"{folder}/quoted");
        await Expect(s.Page.Locator("#pipelineTitle")).ToContainTextAsync("Quoted pipeline");

        // Duplicate, move and delete from the row actions.
        var row = TreePipeline(s.Page, $"{folder}/quoted");
        await row.HoverAsync();
        await row.Locator("button[onclick*=\"'duplicate'\"]").ClickAsync();
        await s.Page.ExpectModalOpenAsync("transferProfileModal");
        await s.Page.Locator("#transferNewId").FillAsync("quoted-copy");
        await s.Page.Locator("#transferModalSubmit").ClickAsync();
        await s.Page.ExpectModalClosedAsync("transferProfileModal");
        Assert.True(File.Exists(PipelineFile(s, $"{folder}/quoted-copy")));

        var copyRow = TreePipeline(s.Page, $"{folder}/quoted-copy");
        await copyRow.HoverAsync();
        await copyRow.Locator("button[onclick*=\"'move'\"]").ClickAsync();
        await s.Page.Locator("#transferFolderSelect").SelectOptionAsync("Sample");
        await s.Page.Locator("#transferModalSubmit").ClickAsync();
        await s.Page.ExpectModalClosedAsync("transferProfileModal");
        Assert.False(File.Exists(PipelineFile(s, $"{folder}/quoted-copy")));
        Assert.True(File.Exists(PipelineFile(s, "Sample/quoted-copy")));

        var movedRow = TreePipeline(s.Page, "Sample/quoted-copy");
        await movedRow.HoverAsync();
        await movedRow.Locator("button[onclick^='confirmDeletePipelineKey']").ClickAsync();
        await s.Page.ConfirmAsync();
        await Expect(movedRow).ToHaveCountAsync(0);
        Assert.False(File.Exists(PipelineFile(s, "Sample/quoted-copy")));

        // Reload: the URL keeps the open pipeline even with ' and # in its key.
        await OpenPipelineAsync(s, $"{folder}/quoted");
        await s.Page.ReloadAsync();
        await s.WaitForAppReadyAsync();
        await s.Page.WaitForFunctionAsync("k => window.kitPipeline?.state?.currentKey === k", $"{folder}/quoted");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task RenamingTheFolderOfAnOpenUnsavedPipeline_KeepsItUnsaved_AndSavesToTheNewPlace()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, "Sample/log-triage-sample");
        await s.Page.Locator(".pipe-more > summary").ClickAsync();
        await s.Page.Locator("#pipelineMetaMenu > summary").ClickAsync();
        await s.Page.Locator("#pipelineDescInput").FillAsync("edited before the rename");
        Assert.True(await PipelineDirtyAsync(s));

        var sample = PipelineFolder(s.Page, "Sample");
        await sample.HoverAsync();
        await sample.Locator("button[onclick^='openRenameFolderModal']").ClickAsync();
        await s.Page.Locator("#folderModalInput").FillAsync("Renamed");
        await s.Page.Locator("#folderModalSubmit").ClickAsync();
        await s.Page.ExpectModalClosedAsync("folderModal");

        Assert.Equal("Renamed/log-triage-sample", await s.EvalAsync<string>("window.kitPipeline.state.currentKey"));
        Assert.True(await PipelineDirtyAsync(s), "the unsaved edit must still count as unsaved after the folder rename");
        await Expect(s.Page.Locator("#pipelineDirtyBadge")).ToBeVisibleAsync();

        await s.Page.Locator("#pipelineSaveBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !window.chatPipelineBridge.getContext().dirty");
        Assert.Contains("edited before the rename", File.ReadAllText(PipelineFile(s, "Renamed/log-triage-sample")));
        Assert.False(Directory.Exists(Path.Combine(s.PipelinesDir, "Sample")), "saving must not bring the old folder back");
        await s.AssertNoProblemsAsync();
    }
}
