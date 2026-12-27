using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>Undo / redo in the pipeline studio: Ctrl+Z, Ctrl+Y, Ctrl+Shift+Z and the toolbar buttons.</summary>
[Collection(UiCollection.Name)]
public sealed class PipelineUndoTests(BrowserFixture fixture)
{
    private const string Key = "Sample/design-review-sample";

    private static async Task<AppSession> OpenAsync(BrowserFixture fixture, string key = Key)
    {
        var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized && !document.getElementById('pipelineWorkspace').classList.contains('hidden')");
        await OpenPipelineAsync(s, key);
        return s;
    }

    private static async Task OpenPipelineAsync(AppSession s, string key)
    {
        await s.Page.Locator($"#pipelineTree .tree-item:has(.tree-label[title$=\"{key}\"])").First.ClickAsync();
        await s.Page.WaitForFunctionAsync("k => window.kitPipeline.state.currentKey === k", key);
    }

    private static Task<int> ActionCountAsync(AppSession s) =>
        s.EvalAsync<int>("window.kitPipeline.state.pipeline.postActions.length");

    private static Task<bool> DirtyAsync(AppSession s) =>
        s.EvalAsync<bool>("window.chatPipelineBridge.getContext().dirty");

    private static Task AddCompletionActionAsync(AppSession s) =>
        s.EvalAsync<object?>("(window.addPipelinePostActionForRoute('complete', '', '', 'script'), null)");

    private static ILocator UndoBtn(AppSession s) => s.Page.Locator("#pipeUndoBtn");

    private static ILocator RedoBtn(AppSession s) => s.Page.Locator("#pipeRedoBtn");

    private static async Task BlurAsync(AppSession s) =>
        await s.EvalAsync<object?>("(document.activeElement?.blur(), null)");

    [UiFact]
    public async Task StructuralEdits_UndoAndRedoOneStepAtATime_WithKeysAndButtons()
    {
        await using var s = await OpenAsync(fixture);
        var n0 = await ActionCountAsync(s);
        await Expect(UndoBtn(s)).ToBeDisabledAsync();
        await Expect(RedoBtn(s)).ToBeDisabledAsync();

        // Two edits in quick succession stay two steps: only typing in one field folds together.
        await AddCompletionActionAsync(s);
        await AddCompletionActionAsync(s);
        Assert.Equal(n0 + 2, await ActionCountAsync(s));
        Assert.True(await DirtyAsync(s));
        await Expect(UndoBtn(s)).ToBeEnabledAsync();

        await s.Page.Keyboard.PressAsync("Control+z");
        Assert.Equal(n0 + 1, await ActionCountAsync(s));
        await s.Page.Keyboard.PressAsync("Control+z");
        Assert.Equal(n0, await ActionCountAsync(s));
        Assert.False(await DirtyAsync(s), "undoing back to the loaded state must clear the unsaved flag");
        await Expect(s.Page.Locator("#pipelineDirtyBadge")).ToBeHiddenAsync();
        await Expect(UndoBtn(s)).ToBeDisabledAsync();
        await Expect(RedoBtn(s)).ToBeEnabledAsync();

        await s.Page.Keyboard.PressAsync("Control+y");
        Assert.Equal(n0 + 1, await ActionCountAsync(s));
        await s.Page.Keyboard.PressAsync("Control+Shift+z");
        Assert.Equal(n0 + 2, await ActionCountAsync(s));
        await Expect(RedoBtn(s)).ToBeDisabledAsync();

        await UndoBtn(s).ClickAsync();
        Assert.Equal(n0 + 1, await ActionCountAsync(s));
        await RedoBtn(s).ClickAsync();
        Assert.Equal(n0 + 2, await ActionCountAsync(s));

        // A new edit after an undo drops the redo branch.
        await UndoBtn(s).ClickAsync();
        await AddCompletionActionAsync(s);
        await Expect(RedoBtn(s)).ToBeDisabledAsync();
        Assert.Equal(n0 + 2, await ActionCountAsync(s));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task UndoingADeletion_BringsTheActionBackOnTheCanvas()
    {
        await using var s = await OpenAsync(fixture);
        var n0 = await ActionCountAsync(s);
        Assert.True(n0 > 0, "the sample pipeline should have post actions");
        var nodes0 = await s.Page.Locator("#pipeCanvas [data-node]").CountAsync();
        var firstId = await s.EvalAsync<string>("window.kitPipeline.state.pipeline.postActions[0].id");

        await s.EvalAsync<object?>("(window.removePipelinePostAction('0'), null)");
        await BlurAsync(s);
        Assert.Equal(n0 - 1, await ActionCountAsync(s));

        await s.Page.Keyboard.PressAsync("Control+z");
        Assert.Equal(n0, await ActionCountAsync(s));
        Assert.Equal(firstId, await s.EvalAsync<string>("window.kitPipeline.state.pipeline.postActions[0].id"));
        await Expect(s.Page.Locator("#pipeCanvas [data-node]")).ToHaveCountAsync(nodes0);
        Assert.False(await DirtyAsync(s));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task TypingInAField_IsOneStep_AndTheFieldKeepsItsOwnUndoWhileFocused()
    {
        await using var s = await OpenAsync(fixture);
        await s.Page.Locator(".pipe-more > summary").ClickAsync();
        await s.Page.Locator("#pipelineMetaMenu > summary").ClickAsync();
        var desc = s.Page.Locator("#pipelineDescInput");
        var original = await desc.InputValueAsync();

        await desc.ClickAsync();
        await desc.PressAsync("End");
        await desc.PressSequentiallyAsync(" typed");
        Assert.Equal(original + " typed", await desc.InputValueAsync());

        // Focus still in the field: the browser's own undo runs, not the pipeline history.
        await s.Page.Keyboard.PressAsync("Control+z");
        await Expect(RedoBtn(s)).ToBeDisabledAsync();

        await desc.FillAsync(original + " typed");
        await BlurAsync(s);
        await s.Page.Keyboard.PressAsync("Control+z");
        await Expect(desc).ToHaveValueAsync(original);
        Assert.Equal(original, await s.EvalAsync<string>("window.kitPipeline.state.pipeline.description"));
        Assert.False(await DirtyAsync(s));

        await s.Page.Keyboard.PressAsync("Control+y");
        await Expect(desc).ToHaveValueAsync(original + " typed");
        Assert.True(await DirtyAsync(s));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task CtrlZ_RightAfterTogglingACheckbox_UndoesTheToggle()
    {
        await using var s = await OpenAsync(fixture);
        await s.EvalAsync<object?>("(window.selectPipelineNode('step', 'preprocess'), null)");
        var box = s.Page.Locator("#pipePreEnabled");
        await Expect(box).ToBeVisibleAsync();
        var before = await box.IsCheckedAsync();

        // No blur: focus stays on the checkbox, which has no undo of its own.
        await box.ClickAsync();
        Assert.Equal(!before, await box.IsCheckedAsync());
        await s.Page.Keyboard.PressAsync("Control+z");
        await Expect(box).ToBeCheckedAsync(new() { Checked = before });
        Assert.False(await DirtyAsync(s));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task UndoWorksInFullScreen()
    {
        await using var s = await OpenAsync(fixture);
        var n0 = await ActionCountAsync(s);
        await s.Page.Locator("#pipeFullscreenBtn").ClickAsync();
        await Expect(s.Page.Locator("#pipeStudio")).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("\\bis-fullscreen\\b"));

        await AddCompletionActionAsync(s);
        await BlurAsync(s);
        await s.Page.Keyboard.PressAsync("Control+z");
        Assert.Equal(n0, await ActionCountAsync(s));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task SavingKeepsTheHistory_OpeningAnotherPipelineClearsIt()
    {
        await using var s = await OpenAsync(fixture);
        var n0 = await ActionCountAsync(s);
        await AddCompletionActionAsync(s);
        await s.Page.Locator("#pipelineSaveBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !window.chatPipelineBridge.getContext().dirty");
        await Expect(UndoBtn(s)).ToBeEnabledAsync();

        await BlurAsync(s);
        await s.Page.Keyboard.PressAsync("Control+z");
        Assert.Equal(n0, await ActionCountAsync(s));
        Assert.True(await DirtyAsync(s), "undoing past a save is an unsaved change");

        await s.Page.Keyboard.PressAsync("Control+y");
        Assert.False(await DirtyAsync(s));

        await OpenPipelineAsync(s, "Sample/log-triage-sample");
        await Expect(UndoBtn(s)).ToBeDisabledAsync();
        await Expect(RedoBtn(s)).ToBeDisabledAsync();
        var json = await s.EvalAsync<string>("JSON.stringify(window.kitPipeline.state.pipeline)");
        await s.Page.Keyboard.PressAsync("Control+z");
        Assert.Equal(json, await s.EvalAsync<string>("JSON.stringify(window.kitPipeline.state.pipeline)"));
        Assert.False(await DirtyAsync(s));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ShortcutsDoNothingWhileAModalIsOpen_OrOnTheProfileScreen()
    {
        await using var s = await OpenAsync(fixture);
        var n0 = await ActionCountAsync(s);
        await AddCompletionActionAsync(s);
        await BlurAsync(s);

        await s.EvalAsync<object?>("(openPipelineEnvModal(), null)");
        await s.Page.ExpectModalOpenAsync("pipelineEnvModal");
        await BlurAsync(s);
        await s.Page.Keyboard.PressAsync("Control+z");
        Assert.Equal(n0 + 1, await ActionCountAsync(s));
        await s.EvalAsync<object?>("(closeModal('pipelineEnvModal'), null)");
        await s.Page.ExpectModalClosedAsync("pipelineEnvModal");

        // Back to the loaded state (clean, so leaving does not ask), with one step left to redo.
        await UndoBtn(s).ClickAsync();
        Assert.Equal(n0, await ActionCountAsync(s));
        await s.Page.Locator("#viewTabProfile").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => document.getElementById('pipelineWorkspace').classList.contains('hidden')");
        await BlurAsync(s);
        await s.Page.Keyboard.PressAsync("Control+y");
        Assert.Equal(n0, await ActionCountAsync(s));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task UndoAfterRenamingTheFolder_KeepsTheNewFolderInTheKey()
    {
        await using var s = await OpenAsync(fixture, "Sample/log-triage-sample");
        await s.Page.Locator(".pipe-more > summary").ClickAsync();
        await s.Page.Locator("#pipelineMetaMenu > summary").ClickAsync();
        var desc = s.Page.Locator("#pipelineDescInput");
        var original = await desc.InputValueAsync();
        await desc.FillAsync("edited before the rename");
        await BlurAsync(s);

        var folder = s.Page.Locator("#pipelineTree .tree-item[aria-expanded]:has(.tree-label[title=\"Sample\"])");
        await folder.HoverAsync();
        await folder.Locator("button[onclick^='openRenameFolderModal']").ClickAsync();
        await s.Page.Locator("#folderModalInput").FillAsync("Renamed");
        await s.Page.Locator("#folderModalSubmit").ClickAsync();
        await s.Page.ExpectModalClosedAsync("folderModal");
        await Expect(s.Page.Locator("#pipelineKeyInput")).ToHaveValueAsync("Renamed/log-triage-sample");

        await BlurAsync(s);
        await s.Page.Keyboard.PressAsync("Control+z");
        await Expect(desc).ToHaveValueAsync(original);
        await Expect(s.Page.Locator("#pipelineKeyInput")).ToHaveValueAsync("Renamed/log-triage-sample");
        Assert.False(await DirtyAsync(s), "the rename itself is saved on disk, so undoing the edit leaves nothing unsaved");
        await s.AssertNoProblemsAsync();
    }
}
