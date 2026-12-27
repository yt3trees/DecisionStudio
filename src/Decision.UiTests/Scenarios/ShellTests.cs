using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>Everything around the workspaces: history, chat drawer, tour, theme, narrow screens.</summary>
[Collection(UiCollection.Name)]
public sealed class ShellTests(BrowserFixture fixture)
{
    [UiFact]
    public async Task OpeningPipelinesWhileTheAppIsStillLoading_StaysOnPipelines()
    {
        await using var s = await AppSession.StartAsync(fixture);
        // Hold the first suite run, which startup waits for, until the user has moved on.
        var release = new TaskCompletionSource();
        await s.Page.RouteAsync("**/api/test-run-draft", async route =>
        {
            await release.Task;
            await route.FallbackAsync();
        });
        await s.OpenAsync();
        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await Expect(s.Page.Locator("#pipelineWorkspace")).ToBeVisibleAsync();
        release.SetResult();
        await s.Page.WaitForFunctionAsync("() => state.lastSuiteResult");
        await s.Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await s.Page.WaitForTimeoutAsync(500);
        await Expect(s.Page.Locator("#pipelineWorkspace")).ToBeVisibleAsync();
        Assert.Equal("pipeline", await s.EvalAsync<string>("state.view"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task History_ListsMockRuns_AndFilters()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync("Sample/security/agent-safety-gate");
        await s.Page.Locator("#playRunBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => state.lastExecution && !state.playAbort");

        await s.SwitchTabAsync("history");
        await Expect(s.Page.Locator("#historyBody .history-row").First).ToBeVisibleAsync();

        await s.Page.Locator("#historyNavBtn").ClickAsync();
        await Expect(s.Page.Locator("#historyWorkspace")).ToBeVisibleAsync();
        var rows = s.Page.Locator("#historyBody .history-row");
        await Expect(rows.First).ToBeVisibleAsync();
        await rows.First.ClickAsync();
        await s.Page.Locator("#historyKeyword").FillAsync("zzz-no-such-run");
        await Expect(rows).ToHaveCountAsync(0);
        await s.Page.Locator("#historyKeyword").FillAsync("");
        await Expect(rows.First).ToBeVisibleAsync();
        foreach (var option in await s.Page.Locator("#historyModeFilter option").AllAsync())
        {
            await s.Page.Locator("#historyModeFilter").SelectOptionAsync(await option.GetAttributeAsync("value") ?? "");
        }

        // Back to the profile workspace with the same profile.
        await s.Page.Locator("#viewTabProfile").ClickAsync();
        await Expect(s.Page.Locator("#profileWorkspace")).ToBeVisibleAsync();
        Assert.Equal("Sample/security/agent-safety-gate", await s.EvalAsync<string>("state.doc.profileKey"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ChatDrawer_OpensFollowsTheScreenAndCloses_WithoutSending()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync("Sample/security/agent-safety-gate");
        await s.Page.Locator("#profileWorkspace [data-chat-toggle]").ClickAsync();
        await Expect(s.Page.Locator("#chatDrawer")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#chatContext")).ToContainTextAsync("agent-safety-gate");

        var onTry = await s.Page.Locator("#chatContext").InnerTextAsync();
        await s.SwitchTabAsync("editor");
        await Expect(s.Page.Locator("#chatContext")).Not.ToHaveTextAsync(onTry);
        await s.Page.Locator("#editName").FillAsync("draft for the chat");
        await Expect(s.Page.Locator("#chatContext")).ToHaveClassAsync(new Regex("is-dirty"));
        await s.Page.Locator("#saveProfileBtn").ClickAsync();
        await Expect(s.Page.Locator("#chatContext")).Not.ToHaveClassAsync(new Regex("is-dirty"));

        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized");
        await Expect(s.Page.Locator("#chatContext")).ToContainTextAsync(new Regex("pipeline|パイプライン", RegexOptions.IgnoreCase));

        await s.Page.Locator("#chatInput").FillAsync("/");
        await s.Page.Locator("#chatInput").FillAsync("");
        await s.Page.Keyboard.PressAsync("Control+j");
        await Expect(s.Page.Locator("#chatDrawer")).ToBeHiddenAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task HeaderMenus_AreNotCutOff_WhenTheChatPushesTheirButtonsLeft()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.Page.Locator("#profileWorkspace [data-chat-toggle]").ClickAsync();
        await AssertMenuVisibleAsync("#profileWorkspace");

        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized");
        await s.Page.Locator("#pipelineTree .tree-item:has(.tree-label[title$=\"Sample/invoice-risk-batch\"])").First.ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline.state.currentKey === 'Sample/invoice-risk-batch'");
        await AssertMenuVisibleAsync("#pipelineWorkspace");
        await s.AssertNoProblemsAsync();

        async Task AssertMenuVisibleAsync(string workspace)
        {
            var menu = s.Page.Locator($"{workspace} .page-actions details.split-menu");
            await menu.Locator("summary").ClickAsync();
            await s.Page.WaitForTimeoutAsync(200);
            Assert.True(await menu.Locator(".split-pop").EvaluateAsync<bool>("""
                pop => {
                  const r = pop.getBoundingClientRect(), w = pop.closest('.workspace').getBoundingClientRect();
                  return r.width > 0 && r.left >= w.left && r.right <= w.right;
                }
                """), $"the menu in {workspace} is cut off");
            await s.Page.Keyboard.PressAsync("Escape");
        }
    }

    [UiFact]
    public async Task GuidedTour_WalksEveryStep_AndPutsTheScreenBack()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync("Sample/security/agent-safety-gate");
        await s.SwitchTabAsync("tests");

        await s.Page.OpenHelpMenuAsync();
        await s.Page.Locator("#tourNavBtn").ClickAsync();
        var root = s.Page.Locator("#tourRoot");
        await Expect(root).ToBeVisibleAsync();
        for (var i = 0; i < 40 && await root.IsVisibleAsync(); i++)
        {
            await s.Page.Keyboard.PressAsync("ArrowRight");
            await s.Page.WaitForTimeoutAsync(150);
        }

        await Expect(root).ToBeHiddenAsync();
        Assert.Equal("profile", await s.EvalAsync<string>("state.view"));
        Assert.Equal("tests", await s.EvalAsync<string>("state.profileMode"));
        Assert.False(await s.EvalAsync<bool>("document.documentElement.classList.contains('tour-active')"));
        Assert.False(await s.EvalAsync<bool>("state.dirty"), "the tour must not change the profile");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task GuidedTour_EscapeSkips_AndFirstVisitStartsItOnce()
    {
        await using var s = await AppSession.StartAsync(fixture, showTour: true);
        await s.OpenAsync();
        var root = s.Page.Locator("#tourRoot");
        await Expect(root).ToBeVisibleAsync();
        await s.Page.Keyboard.PressAsync("ArrowRight");
        await s.Page.Keyboard.PressAsync("ArrowRight");
        await s.Page.Keyboard.PressAsync("Escape");
        await Expect(root).ToBeHiddenAsync();
        await Expect(s.Page.Locator("#profileWorkspace")).ToBeVisibleAsync();

        await s.Page.ReloadAsync();
        await s.WaitForAppReadyAsync();
        await s.Page.WaitForTimeoutAsync(1200);
        Assert.False(await root.IsVisibleAsync(), "the tour must not come back after it was skipped");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ThemeSwitch_AppliesAndIsRemembered()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        foreach (var theme in new[] { "light", "dark", "system" })
        {
            await s.Page.OpenSettingsAsync();
            await s.Page.Locator($".theme-btn[data-theme={theme}]").ClickAsync();
            await Expect(s.Page.Locator($".theme-btn[data-theme={theme}]")).ToHaveAttributeAsync("aria-checked", "true");
        }

        await s.Page.OpenSettingsAsync();
        await s.Page.Locator(".theme-btn[data-theme=light]").ClickAsync();
        Assert.Equal("light", await s.EvalAsync<string>("document.documentElement.dataset.colorMode"));
        await s.Page.ReloadAsync();
        await s.WaitForAppReadyAsync();
        Assert.Equal("light", await s.EvalAsync<string>("document.documentElement.dataset.colorMode"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task NarrowScreen_MainScreensWorkAndTheSidebarSlidesIn()
    {
        await using var s = await AppSession.StartAsync(fixture, viewportWidth: 390, viewportHeight: 844);
        await s.OpenAsync();
        await Expect(s.Page.Locator("#sidebarOpenBtn")).ToBeVisibleAsync();
        await s.Page.Locator("#sidebarOpenBtn").ClickAsync();
        await Expect(s.Page.Locator("#appShell")).ToHaveClassAsync(new Regex("sidebar-open"));
        await s.Page.TreeProfile("Sample/engineering/bug-triage").ClickAsync();
        await s.WaitForProfileAsync("Sample/engineering/bug-triage");
        await s.Page.Keyboard.PressAsync("Escape");
        await Expect(s.Page.Locator("#appShell")).Not.ToHaveClassAsync(new Regex("sidebar-open"));

        foreach (var tab in new[] { "try", "editor", "tests", "history", "json" })
        {
            await s.SwitchTabAsync(tab);
        }

        await s.SwitchTabAsync("try");
        await s.Page.Locator("#playRunBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => state.lastExecution && !state.playAbort");
        await Expect(s.Page.Locator("#resultPeek")).ToBeVisibleAsync();

        // Nothing may stick out sideways and make the page scroll horizontally.
        var overflow = await s.EvalAsync<int>("document.documentElement.scrollWidth - document.documentElement.clientWidth");
        Assert.True(overflow <= 1, $"page is {overflow}px wider than the screen");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task MovingTheOpenProfileWithUnsavedChanges_DoesNotLeaveACopyBehind()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        const string key = "Sample/engineering/bug-triage";
        await s.SelectProfileAsync(key);
        await s.SwitchTabAsync("editor");
        await s.Page.Locator("#editName").FillAsync("Moved with a draft");

        var row = s.Page.TreeProfile(key);
        await row.HoverAsync();
        await row.Locator(".tree-row-actions button[onclick^='openMoveProfileModal']").ClickAsync();
        await s.Page.Locator("#transferFolderSelect").SelectOptionAsync("Sample/finance");
        await s.Page.Locator("#transferModalSubmit").ClickAsync();

        // The draft moves with the profile and stays unsaved; saving then writes the new file only.
        await s.Page.WaitForFunctionAsync("() => state.doc?.profileKey === 'Sample/finance/bug-triage'");
        await s.Page.ExpectModalClosedAsync("confirmModal");
        await Expect(s.Page.Locator("#editName")).ToHaveValueAsync("Moved with a draft");
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeVisibleAsync();
        await Expect(s.Page.TreeProfile("Sample/finance/bug-triage")).ToHaveClassAsync(new Regex("\\bselected\\b"));
        await s.Page.Locator("#saveProfileBtn").ClickAsync();
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeHiddenAsync();

        var oldFile = Path.Combine(s.ProfilesDir, "Sample", "engineering", "bug-triage.decision.json");
        var newFile = Path.Combine(s.ProfilesDir, "Sample", "finance", "bug-triage.decision.json");
        Assert.False(File.Exists(oldFile), "the moved profile must not be written back to its old place");
        Assert.True(File.Exists(newFile));
        Assert.Equal("Moved with a draft", JsonNode.Parse(File.ReadAllText(newFile))!["name"]!.GetValue<string>());
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task DeleteConfirmation_OpensOnCancel_AndErrorsStayUntilClosed()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();

        // The title names what would be deleted, and Cancel is the chosen button,
        // so pressing Enter cannot delete anything.
        await s.EvalAsync<bool>("confirmDeleteProfile('Sample/engineering/bug-triage'), true");
        await Expect(s.Page.Locator("#confirmModalTitle")).ToContainTextAsync("Sample/engineering/bug-triage");
        await s.Page.WaitForFunctionAsync("() => document.activeElement?.id === 'confirmModalCancelBtn'");
        await s.Page.Keyboard.PressAsync("Enter");
        await s.Page.ExpectModalClosedAsync("confirmModal");
        await Expect(s.Page.TreeProfile("Sample/engineering/bug-triage")).ToBeVisibleAsync();

        // An error does not vanish on a timer; it stays until its close button is pressed.
        await s.EvalAsync<bool>("showToast('boom', true), true");
        await Expect(s.Page.Locator("#toast")).ToBeVisibleAsync();
        Assert.True(await s.EvalAsync<bool>("showToast._until === 0"));
        await s.Page.Locator("#toastClose").ClickAsync();
        await Expect(s.Page.Locator("#toast")).ToBeHiddenAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task Sidebar_StartsWithTheWorkThenTheListThenLookingBack()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.pipelines?.length > 10");

        // Work first, then the pipelines/profiles list, then history, and one row for settings, integration and help.
        var order = await s.EvalAsync<string[]>("""
            [...document.querySelectorAll('#sidebar .sidebar-nav .nav-item, #sidebar .view-switch, #sidebar .sidebar-foot > details > summary')]
              .map(el => el.id || (el.classList.contains('view-switch') ? 'viewSwitch' : 'settings'))
            """);
        Assert.Equal(
            ["homeNavBtn", "askNavBtn", "learnNavBtn", "reviewsNavBtn", "viewSwitch",
             "historyNavBtn", "settings", "integrationMenuBtn", "helpMenuBtn"],
            order);
        await Expect(s.Page.Locator("#reviewsNavBtn #reviewNavCount")).ToHaveCountAsync(1);
        await s.Page.OpenIntegrationMenuAsync();
        await Expect(s.Page.Locator("#guardNavBtn")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#connectorsNavBtn")).ToBeVisibleAsync();

        // A long list keeps its search box; a short one hides it until Ctrl+K.
        await Expect(s.Page.Locator("#sidebarSearch")).ToBeVisibleAsync();
        await s.Page.Locator("#viewTabProfile").ClickAsync();
        await s.EvalAsync<object?>("(state.tree = [{ kind: 'profile', name: 'only', path: 'only' }], renderSidebarChrome(), null)");
        await Expect(s.Page.Locator("#sidebarSearch")).ToBeHiddenAsync();
        await s.Page.Keyboard.PressAsync("Control+k");
        await Expect(s.Page.Locator("#sidebarSearch")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#treeFilterInput")).ToBeFocusedAsync();
        await s.Page.Locator("#homeNavBtn").ClickAsync();
        await Expect(s.Page.Locator("#sidebarSearch")).ToBeHiddenAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task McpModal_ShowsTheSnippetForTheOpenProfile()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync("Sample/engineering/bug-triage");
        await s.Page.OpenIntegrationMenuAsync();
        await s.Page.Locator("#mcpModalBtn").ClickAsync();
        await s.Page.ExpectModalOpenAsync("mcpModal");
        await Expect(s.Page.Locator("#cliSnippetPre")).ToContainTextAsync("Sample/engineering/bug-triage");
        Assert.NotNull(JsonNode.Parse(await s.Page.Locator("#mcpSnippetPre").InnerTextAsync()));
        await s.Page.Keyboard.PressAsync("Escape");
        await s.Page.ExpectModalClosedAsync("mcpModal");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task McpModal_RegistersInAProjectAfterShowingTheChange()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var project = Path.Combine(s.Root, "my-project");
        Directory.CreateDirectory(project);
        var file = Path.Combine(project, ".mcp.json");
        File.WriteAllText(file, """{ "mcpServers": { "other": { "command": "npx" } } }""");
        await s.OpenAsync();
        await s.Page.OpenIntegrationMenuAsync();
        await s.Page.Locator("#mcpModalBtn").ClickAsync();
        await s.Page.Locator("#mcpRegFolder").FillAsync(project);
        await s.Page.Locator("#mcpRegCheck").ClickAsync();
        await Expect(s.Page.Locator("#mcpRegResult .diff-add").First).ToBeVisibleAsync();
        Assert.DoesNotContain("decision-studio", File.ReadAllText(file));
        Assert.Contains("not written yet: add", await s.EvalAsync<string>("editorContext().mcpContext"));

        await s.Page.Locator("#mcpRegApply").ClickAsync();
        await Expect(s.Page.Locator("#mcpRegResult li")).ToHaveCountAsync(2);
        var servers = JsonNode.Parse(File.ReadAllText(file))!["mcpServers"]!;
        Assert.NotNull(servers["other"]);
        Assert.NotNull(servers["decision-studio"]);

        await s.Page.Locator("#mcpRegCheck").ClickAsync();
        await Expect(s.Page.Locator("#mcpRegApply")).ToHaveCountAsync(0);
        await s.Page.Locator("#mcpRegRemove").ClickAsync();
        await s.Page.Locator("#mcpRegApply").ClickAsync();
        await Expect(s.Page.Locator("#mcpRegApply")).ToHaveCountAsync(0);
        Assert.DoesNotContain("decision-studio", File.ReadAllText(file));

        await s.Page.Keyboard.PressAsync("Escape");
        await s.Page.ExpectModalClosedAsync("mcpModal");
        Assert.True(await s.EvalAsync<bool>("editorContext().mcpContext === undefined"));
        await s.AssertNoProblemsAsync();
    }
}
