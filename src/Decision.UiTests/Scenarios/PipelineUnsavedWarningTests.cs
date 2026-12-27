using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>Reloading or closing the tab warns about unsaved pipeline edits, and only then.</summary>
[Collection(UiCollection.Name)]
public sealed class PipelineUnsavedWarningTests(BrowserFixture fixture)
{
    private const string Key = "Sample/design-review-sample";
    private const string LeaveDialog = @"native dialog \(beforeunload\)";

    private static async Task OpenPipelineAsync(AppSession s)
    {
        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized && !document.getElementById('pipelineWorkspace').classList.contains('hidden')");
        await s.Page.Locator($"#pipelineTree .tree-item:has(.tree-label[title$=\"{Key}\"])").First.ClickAsync();
        await s.Page.WaitForFunctionAsync("k => window.kitPipeline.state.currentKey === k", Key);
    }

    private static Task<bool> DirtyAsync(AppSession s) =>
        s.EvalAsync<bool>("window.chatPipelineBridge.getContext().dirty");

    /// <summary>Types one character at the end of the pipeline name with real input, and returns the new name.</summary>
    private static async Task<string> EditNameAsync(AppSession s)
    {
        await s.Page.Locator(".pipe-more > summary").ClickAsync();
        await s.Page.Locator("#pipelineMetaMenu > summary").ClickAsync();
        var name = s.Page.Locator("#pipelineNameInput");
        var original = await name.InputValueAsync();
        await name.ClickAsync();
        await name.PressAsync("End");
        await name.PressSequentiallyAsync("X");
        await Expect(name).ToHaveValueAsync(original + "X");
        return original + "X";
    }

    /// <summary>
    /// Asks for a reload that the warning must stop. AppSession dismisses the dialog, so the page stays;
    /// Page.ReloadAsync would wait for a navigation that never comes.
    /// </summary>
    private static async Task AssertReloadWarnsAsync(AppSession s)
    {
        s.AllowProblem(LeaveDialog);
        await s.Page.EvaluateAsync("() => { window.__beforeReload = true; setTimeout(() => location.reload(), 0); }");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!s.Problems.Any(p => p.Contains("native dialog (beforeunload)")))
        {
            Assert.True(DateTime.UtcNow < deadline, "reloading with unsaved changes showed no leave warning");
            await Task.Delay(50);
        }

        Assert.True(await s.EvalAsync<bool>("window.__beforeReload === true"), "the dismissed warning must keep the page");
    }

    private static async Task AssertReloadsSilentlyAsync(AppSession s)
    {
        // Let requests of the last action finish, so the reload does not cut them off.
        await s.AssertNoProblemsAsync();
        await s.Page.EvaluateAsync("() => { window.__beforeReload = true; }");
        await s.Page.ReloadAsync();
        Assert.True(await s.EvalAsync<bool>("window.__beforeReload === undefined"), "the page was not reloaded");
        Assert.DoesNotContain(s.Problems, p => p.Contains("beforeunload"));
        await s.WaitForAppReadyAsync();
    }

    [UiFact]
    public async Task EditedPipeline_Reload_Warns_AndKeepsTheEdit()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineAsync(s);
        var edited = await EditNameAsync(s);

        await AssertReloadWarnsAsync(s);
        await Expect(s.Page.Locator("#pipelineNameInput")).ToHaveValueAsync(edited);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task PipelineEditedWhileAnotherScreenIsShowing_Reload_Warns()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineAsync(s);
        // Leaving a clean pipeline does not ask.
        await s.Page.Locator("#viewTabProfile").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => state.view === 'profile' && document.getElementById('pipelineWorkspace').classList.contains('hidden')");

        // What applying an AI chat proposal does to the pipeline behind the current screen.
        await s.Page.EvaluateAsync(
            "k => { const p = window.chatPipelineBridge.getCurrentPipeline(); p.name = 'Edited by AI'; window.chatPipelineBridge.applyProposal(k, p, false); }",
            Key);

        await AssertReloadWarnsAsync(s);
        Assert.Equal("profile", await s.EvalAsync<string>("state.view"));
        Assert.Equal("Edited by AI", await s.EvalAsync<string>("window.kitPipeline.state.pipeline.name"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task PendingSecretOnly_Reload_Warns()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var file = Path.Combine(s.PipelinesDir, "Sample", "design-review-sample.pipeline.json");
        var node = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        node["env"] = JsonNode.Parse("""[{ "name": "API_TOKEN", "secret": true }]""");
        await File.WriteAllTextAsync(file, node.ToJsonString());
        await s.OpenAsync();
        await OpenPipelineAsync(s);
        Assert.False(await DirtyAsync(s));

        // Never saved, so nothing reaches the secret store of this PC.
        await s.Page.Locator(".pipe-more > summary").ClickAsync();
        await s.Page.Locator("#pipelineEnvBtn").ClickAsync();
        var value = s.Page.Locator("#pipeEnvList input[type=password]");
        await value.ClickAsync();
        await value.PressSequentiallyAsync("test-value");
        Assert.True(await DirtyAsync(s));

        await AssertReloadWarnsAsync(s);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task UnchangedPipeline_Reload_DoesNotWarn()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineAsync(s);
        // A real click, or Chromium would not show the dialog even if the page asked for it.
        await s.Page.Locator(".pipe-more > summary").ClickAsync();
        await s.Page.Locator("#pipelineMetaMenu > summary").ClickAsync();
        await s.Page.Locator("#pipelineNameInput").ClickAsync();

        await AssertReloadsSilentlyAsync(s);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task NoPipelineOpened_Reload_DoesNotWarn()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SwitchTabAsync("editor");
        await s.Page.Locator("#editName").ClickAsync();
        Assert.False(await s.EvalAsync<bool>("!!window.kitPipeline.state.initialized"));

        await AssertReloadsSilentlyAsync(s);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task FirstProfileCreatedAfterTheEmptyPipelineScreen_Reload_DoesNotWarn()
    {
        await using var s = await AppSession.StartAsync(fixture, withSamples: false);
        await s.OpenAsync();
        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized && window.kitPipeline.state.emptyState");
        await s.Page.Locator("#viewTabProfile").ClickAsync();

        await s.Page.Locator("#emptyState .btn-primary").ClickAsync();
        await s.Page.ExpectModalOpenAsync("newProfileModal");
        await s.Page.Locator("#newProfName").FillAsync("First profile");
        await s.Page.Locator("#newProfId").FillAsync("first");
        await s.Page.Locator("#newProfileModal button[type=submit]").ClickAsync();
        await s.Page.ExpectModalClosedAsync("newProfileModal");
        await s.WaitForProfileAsync("general/first");
        // The blank draft behind the empty state is offered the new profile, but does not choose it by itself.
        await s.Page.WaitForFunctionAsync("() => !!document.querySelector('#pipeProfileSelect option[value=\"general/first\"]') && !state.dirty");
        Assert.Equal("", await s.EvalAsync<string>("window.kitPipeline.state.pipeline.profileKey || ''"));
        Assert.False(await s.EvalAsync<bool>("window.decisionPipelineUpdateState().dirty"));

        await AssertReloadsSilentlyAsync(s);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task EditedThenSaved_Reload_DoesNotWarn()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineAsync(s);
        await EditNameAsync(s);
        Assert.True(await DirtyAsync(s));
        await s.Page.Locator("#pipelineSaveBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !window.chatPipelineBridge.getContext().dirty");

        await AssertReloadsSilentlyAsync(s);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task EditedThenUndone_Reload_DoesNotWarn()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineAsync(s);
        var edited = await EditNameAsync(s);
        Assert.True(await DirtyAsync(s));

        // Outside a text field, Ctrl+Z is the pipeline history.
        await s.EvalAsync<object?>("(document.activeElement?.blur(), null)");
        await s.Page.Keyboard.PressAsync("Control+z");
        await Expect(s.Page.Locator("#pipelineNameInput")).ToHaveValueAsync(edited[..^1]);
        Assert.False(await DirtyAsync(s));

        await AssertReloadsSilentlyAsync(s);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task EditedProfile_WithNoPipelineOpened_Reload_StillWarns()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SwitchTabAsync("editor");
        var name = s.Page.Locator("#editName");
        var original = await name.InputValueAsync();
        await name.ClickAsync();
        await name.PressAsync("End");
        await name.PressSequentiallyAsync("X");
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeVisibleAsync();
        Assert.False(await s.EvalAsync<bool>("!!window.kitPipeline.state.initialized"));

        await AssertReloadWarnsAsync(s);
        await Expect(name).ToHaveValueAsync(original + "X");
        await s.AssertNoProblemsAsync();
    }

    /// <summary>Opens the profile listed under the pipeline, as from the sidebar, and leaves its name edited.</summary>
    private static async Task<string> EditProfileUnderPipelineAsync(AppSession s, string draft)
    {
        await OpenPipelineAsync(s);
        await s.Page.Locator(".tree-child-profile").First.ClickAsync();
        await Expect(s.Page.Locator("#pipelineOrigin")).ToBeVisibleAsync();
        var name = s.Page.Locator("#editName");
        var original = await name.InputValueAsync();
        await name.FillAsync(draft);
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeVisibleAsync();
        return original;
    }

    private static ILocator PipelineRow(AppSession s) =>
        s.Page.Locator($"#pipelineTree .tree-item:has(.tree-label[title$=\"{Key}\"])").First;

    private static string SavedProfileName(AppSession s, string key) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(s.ProfilesDir, key.Replace('/', Path.DirectorySeparatorChar) + ".decision.json")))!["name"]!.GetValue<string>();

    [UiFact]
    public async Task EditedProfile_ClickingItsPipeline_AsksFirst()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        var original = await EditProfileUnderPipelineAsync(s, "Draft name");
        var profileKey = await s.EvalAsync<string>("state.selectedKey");

        // Cancel: still on the edited profile.
        await PipelineRow(s).ClickAsync();
        await s.Page.CancelConfirmAsync();
        Assert.Equal("profile", await s.EvalAsync<string>("state.view"));
        await Expect(s.Page.Locator("#editName")).ToHaveValueAsync("Draft name");
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeVisibleAsync();

        // Discard: the pipeline opens, and the profile is back to what is saved.
        await PipelineRow(s).ClickAsync();
        await s.Page.ExpectModalOpenAsync("confirmModal");
        await s.Page.Locator("#confirmModalAltBtn").ClickAsync();
        await Expect(s.Page.Locator("#pipelineWorkspace")).ToBeVisibleAsync();
        Assert.False(await s.EvalAsync<bool>("state.dirty"));
        await s.Page.Locator(".tree-child-profile").First.ClickAsync();
        await Expect(s.Page.Locator("#editName")).ToHaveValueAsync(original);
        Assert.Equal(original, SavedProfileName(s, profileKey));

        // Save: written, then the pipeline opens.
        await s.Page.Locator("#editName").FillAsync("Saved on the way out");
        await PipelineRow(s).ClickAsync();
        await s.Page.ExpectModalOpenAsync("confirmModal");
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        await Expect(s.Page.Locator("#pipelineWorkspace")).ToBeVisibleAsync();
        Assert.Equal("Saved on the way out", SavedProfileName(s, profileKey));

        // Nothing left to save: moving between the two does not ask.
        await s.Page.Locator(".tree-child-profile").First.ClickAsync();
        await Expect(s.Page.Locator("#editName")).ToBeVisibleAsync();
        await PipelineRow(s).ClickAsync();
        await Expect(s.Page.Locator("#pipelineWorkspace")).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task EditedProfile_OtherWaysOut_AskToo()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await EditProfileUnderPipelineAsync(s, "Draft name");

        async Task StaysAsync(string way, Func<Task> leave)
        {
            await leave();
            await s.Page.CancelConfirmAsync();
            Assert.True(await s.EvalAsync<bool>("state.view === 'profile' && state.dirty && location.hash.startsWith('#/profile/')"), way);
            await Expect(s.Page.Locator("#editName")).ToHaveValueAsync("Draft name");
        }

        await StaysAsync("home", () => s.Page.Locator("#homeNavBtn").ClickAsync());
        await StaysAsync("reviews", () => s.Page.Locator("#reviewsNavBtn").ClickAsync());
        await StaysAsync("link back", () => s.Page.Locator("#pipelineOrigin").ClickAsync());
        await StaysAsync("new pipeline", () => s.EvalAsync<object?>("(newPipelineFromSidebar(), null)"));
        // The new draft must not have replaced the pipeline behind the profile.
        Assert.Equal(Key, await s.EvalAsync<string>("window.kitPipeline.state.currentKey"));
        await StaysAsync("browser Back", () => s.Page.EvaluateAsync("() => { history.back(); }"));
        await s.AssertNoProblemsAsync();
    }

    /// <summary>Accepting a profile and a pipeline from one answer: both stay unsaved until the user saves them.</summary>
    [UiFact]
    public async Task EditedProfile_ReviewingAPipelineProposal_KeepsTheDraft()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await EditProfileUnderPipelineAsync(s, "Draft name");

        await s.Page.EvaluateAsync(
            """
            k => {
              const pipeline = structuredClone(window.chatPipelineBridge.getCurrentPipeline());
              pipeline.description = 'Changed by AI';
              reviewPipelineProposal({ toolId: 'p1', proposalKind: 'pipeline', pipelineKey: k, pipeline });
            }
            """, Key);
        await Expect(s.Page.Locator("#pipelineWorkspace")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#confirmModal")).ToBeHiddenAsync();
        Assert.True(await s.EvalAsync<bool>("state.dirty && state.doc.profile.name === 'Draft name'"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task NeverSavedProfile_Discarded_GivesWayToASavedOne()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SwitchTabAsync("editor");
        await s.Page.EvaluateAsync(
            """
            () => {
              const profile = structuredClone(state.doc.profile);
              profile.id = 'only-proposed';
              applyChatProposal({ toolId: 'p1', profileKey: 'demo/only-proposed', profile }, { profileId: profile.id, cases: [] }, true);
            }
            """);
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeVisibleAsync();

        await s.Page.Locator("#homeNavBtn").ClickAsync();
        await s.Page.ExpectModalOpenAsync("confirmModal");
        await s.Page.Locator("#confirmModalAltBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => state.view === 'home'");
        Assert.True(await s.EvalAsync<bool>("!state.dirty && state.selectedKey !== 'demo/only-proposed' && state.doc.profileKey === state.selectedKey"));
        await s.AssertNoProblemsAsync();
    }
}
