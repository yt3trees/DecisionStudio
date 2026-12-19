using System.Text.Json;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>Browsing profiles, switching tabs and running in Mock mode.</summary>
[Collection(UiCollection.Name)]
public sealed class ProfileWorkspaceTests(BrowserFixture fixture)
{
    private static readonly string[] Tabs = ["try", "editor", "tests", "history", "json"];

    [UiFact]
    public async Task EverySampleProfile_OpensAndRendersEveryTabWithoutErrors()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        var keys = await s.ProfileKeysAsync();
        Assert.True(keys.Length >= 10, "expected the sample profiles in the tree");

        foreach (var key in keys)
        {
            await s.SelectProfileAsync(key);
            await Expect(s.Page.Locator("#profileTitle")).Not.ToHaveTextAsync("Loading...");
            foreach (var tab in Tabs)
            {
                await s.SwitchTabAsync(tab);
            }

            await s.SwitchTabAsync("try");
            Assert.False(await s.EvalAsync<bool>("state.dirty"), $"{key}: opening tabs must not mark the profile dirty");
        }

        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task EverySampleSuite_PassesInMockMode()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        foreach (var key in await s.ProfileKeysAsync())
        {
            await s.SelectProfileAsync(key);
            var summary = await s.EvalAsync<JsonElement>(
                "({ cases: state.doc.testSuite?.cases?.length || 0, passed: state.lastSuiteResult.passed, warned: state.lastSuiteResult.warned, failed: state.lastSuiteResult.failed, errors: state.lastSuiteResult.errors })");
            var cases = summary.GetProperty("cases").GetInt32();
            var passed = summary.GetProperty("passed").GetInt32();
            var warned = summary.GetProperty("warned").GetInt32();
            Assert.True(
                summary.GetProperty("failed").GetInt32() == 0 && summary.GetProperty("errors").GetInt32() == 0 && passed + warned == cases,
                $"{key}: {summary}");
            await Expect(s.Page.Locator("#tabTestCount")).ToHaveTextAsync(cases.ToString());
            await Expect(s.Page.Locator("#suiteSummaryBadges")).ToContainTextAsync($"PASS {passed}");
        }

        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task PlaygroundRun_InMockMode_ShowsTheRouteOfTheExecution()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        const string key = "Sample/security/agent-safety-gate";
        await s.SelectProfileAsync(key);

        var pills = s.Page.Locator("#tcQuickButtons .tc-pill-btn");
        var count = await pills.CountAsync();
        Assert.True(count > 0);
        for (var i = 0; i < count; i++)
        {
            await pills.Nth(i).ClickAsync();
            await Expect(pills.Nth(i)).ToHaveAttributeAsync("aria-pressed", "true");
            // Selecting a case shows its suite result (mockAnswers), which must be the expected route.
            var expected = await s.Page.EvaluateAsync<string>("i => state.doc.testSuite.cases[i].expectedRoute", i);
            Assert.Equal(expected, await s.EvalAsync<string?>("state.lastExecution?.route ?? null"));
            await s.Page.EvaluateAsync("() => { state.lastExecution = null; }");
            await s.Page.Locator("#playRunBtn").ClickAsync();
            await s.Page.WaitForFunctionAsync("() => state.lastExecution && !state.playAbort");
            // Running uses the keyword-based Mock simulator (not mockAnswers): any defined route is valid.
            Assert.True(await s.EvalAsync<bool>("state.doc.profile.routes.some(r => r.id === state.lastExecution.route)"),
                "the run should end on one of the profile's routes");
            var routeLabel = await s.EvalAsync<string>("state.lastExecution.routeLabel || state.lastExecution.route");
            Assert.False(string.IsNullOrWhiteSpace(routeLabel));
            await Expect(s.Page.Locator("#playRouteBadge")).ToContainTextAsync(routeLabel);
            await Expect(s.Page.Locator("#playRunBtn")).ToBeEnabledAsync();
        }

        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task PlaygroundRun_WithEmptyInput_DoesNotBreakTheScreen()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync("Sample/security/agent-safety-gate");
        await s.Page.Locator("#playContextText").FillAsync("");
        await s.Page.Locator("#playRunBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !state.playAbort");
        await Expect(s.Page.Locator("#playRunBtn")).ToBeEnabledAsync();
        // An empty input may be refused by the server; it must surface as a toast, not as a broken page.
        s.AllowProblem(@"http 400: POST .*/api/execute-draft");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task TestsTab_RunAndFilter()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync("Sample/finance/invoice-risk-check-ja");
        await s.SwitchTabAsync("tests");
        var caseCount = await s.EvalAsync<int>("state.doc.testSuite.cases.length");

        await s.Page.Locator("#runTestsHeaderBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => state.lastSuiteResult");
        await Expect(s.Page.Locator("#testCasesTbody > tr.test-case-row").First).ToBeVisibleAsync();

        await Expect(s.Page.Locator("#testFilterAllCount")).ToHaveTextAsync(caseCount.ToString());
        await Expect(s.Page.Locator("#testFilterFailCount")).ToHaveTextAsync("0");
        await s.Page.Locator("#testFilterBar button:has(#testFilterFailCount)").ClickAsync();
        await s.Page.Locator("#testFilterBar button:has(#testFilterAllCount)").ClickAsync();
        await Expect(s.Page.Locator("#rerunFailedTestsBtn")).ToBeDisabledAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task LiveMode_AsksFirst_AndCancelKeepsMock()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.Page.Locator("#modeLiveBtn").ClickAsync();
        await s.Page.CancelConfirmAsync();
        Assert.Equal("mock", await s.EvalAsync<string>("state.mode"));
        await Expect(s.Page.Locator("#modeMockBtn")).ToHaveAttributeAsync("aria-pressed", "true");

        // Closing with the ✕ button must also keep Mock.
        await s.Page.Locator("#modeLiveBtn").ClickAsync();
        await s.Page.ExpectModalOpenAsync("confirmModal");
        await s.Page.Locator("#confirmModal .modal-head .icon-btn").ClickAsync();
        await s.Page.ExpectModalClosedAsync("confirmModal");
        Assert.Equal("mock", await s.EvalAsync<string>("state.mode"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ThresholdSlider_PreviewsGateImpactWithoutSaving()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync("Sample/security/agent-safety-gate");
        var saved = await s.EvalAsync<double>("Number(state.doc.profile.threshold)");
        var slider = s.Page.Locator("#thresholdSlider");
        await slider.FillAsync("0.30");
        await slider.DispatchEventAsync("input");
        await slider.DispatchEventAsync("change");
        await Expect(s.Page.Locator("#thresholdValue")).ToContainTextAsync("0.30");
        Assert.Equal(0.30, await s.EvalAsync<double>("Number(state.doc.profile.threshold)"), 3);
        Assert.True(await s.EvalAsync<bool>("state.dirty"), "a threshold change is an unsaved change");
        var onDisk = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(s.ProfilesDir, "Sample", "security", "agent-safety-gate.decision.json")));
        Assert.Equal(saved, onDisk.RootElement.GetProperty("threshold").GetDouble(), 3);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task FlowNodes_CanBeSelectedAndCleared()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync("Sample/customer-ops/inquiry-routing-andor-ja");
        var nodes = s.Page.Locator("#flowSvg [data-node]:visible");
        var count = await nodes.CountAsync();
        Assert.True(count > 0, "the flow diagram should have nodes");
        for (var i = 0; i < Math.Min(count, 12); i++)
        {
            await nodes.Nth(i).ClickAsync();
        }

        Assert.True(await s.EvalAsync<bool>("!!state.flowSelection"), "clicking a node should select it");

        // Focus mode: the first Escape clears the selection, the second leaves focus mode.
        await s.Page.Locator("#flowFocus").ClickAsync();
        Assert.True(await s.EvalAsync<bool>("state.flowFocused"));
        await Expect(s.Page.Locator("#flowCollapseBtn")).ToBeHiddenAsync();
        await s.Page.Keyboard.PressAsync("Escape");
        Assert.False(await s.EvalAsync<bool>("!!state.flowSelection"));
        Assert.True(await s.EvalAsync<bool>("state.flowFocused"));
        await s.Page.Keyboard.PressAsync("Escape");
        Assert.False(await s.EvalAsync<bool>("state.flowFocused"));
        Assert.False(await s.EvalAsync<bool>("document.querySelector('.page-head').inert"), "leaving focus mode must make the page usable again");

        await s.Page.Locator("#flowCollapseBtn").ClickAsync();
        await Expect(s.Page.Locator(".canvas-card")).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("is-collapsed"));
        await s.Page.Locator("#flowCollapseBtn").ClickAsync();
        await Expect(s.Page.Locator(".canvas-card")).Not.ToHaveClassAsync(new System.Text.RegularExpressions.Regex("is-collapsed"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task UrlHash_ReopensTheSameProfileAfterReload()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        const string key = "Sample/engineering/bug-triage";
        await s.SelectProfileAsync(key);
        await s.Page.ReloadAsync();
        await s.WaitForAppReadyAsync();
        await s.WaitForProfileAsync(key);
        await Expect(s.Page.TreeProfile(key)).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("\\bselected\\b"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task KeyboardShortcuts_SearchAndSidebar()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.Page.Keyboard.PressAsync("Control+k");
        await Expect(s.Page.Locator("#treeFilterInput")).ToBeFocusedAsync();
        await s.Page.Keyboard.TypeAsync("bug");
        await Expect(s.Page.Locator("#folderTree .tree-item:not([aria-expanded])")).ToHaveCountAsync(2);
        await s.Page.Locator("#treeFilterInput").FillAsync("no-such-profile-xyz");
        await Expect(s.Page.Locator("#folderTree")).Not.ToContainTextAsync("Sample");
        await s.Page.Locator("#treeFilterInput").FillAsync("");
        await Expect(s.Page.TreeProfile("Sample/security/agent-safety-gate")).ToBeVisibleAsync();

        await s.Page.Locator("body").ClickAsync(new() { Position = new() { X = 700, Y = 5 } });
        await s.Page.Keyboard.PressAsync("Control+b");
        await Expect(s.Page.Locator("#appShell")).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("sidebar-collapsed"));
        await s.Page.Keyboard.PressAsync("Control+b");
        await Expect(s.Page.Locator("#appShell")).Not.ToHaveClassAsync(new System.Text.RegularExpressions.Regex("sidebar-collapsed"));
        await s.AssertNoProblemsAsync();
    }
}
