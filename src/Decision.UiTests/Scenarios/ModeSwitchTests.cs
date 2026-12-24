using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>Switching to Live never spends quota on its own: tests run only when the user asks for it.</summary>
[Collection(UiCollection.Name)]
public sealed class ModeSwitchTests(BrowserFixture fixture)
{
    private const string ProfileKey = "Sample/security/agent-safety-gate";
    private const string LiveModelList = "blocked (live model list)";
    private const string LiveRun = "blocked (live mode run)";

    [UiFact]
    public async Task PipelineScreen_ConfirmingLive_RunsNoTests()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var page = s.Page;
        AllowLiveModelList(s);
        await s.OpenAsync();
        await s.SelectProfileAsync(ProfileKey);
        await page.Locator("#viewTabPipeline").ClickAsync();
        await page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized && !document.getElementById('pipelineWorkspace').classList.contains('hidden')");
        await page.Locator("#pipelineTree .tree-item:has(.tree-label[title$=\"Sample/invoice-risk-batch\"])").First.ClickAsync();
        await page.WaitForFunctionAsync("() => window.kitPipeline.state.currentKey === 'Sample/invoice-risk-batch'");

        await page.Locator("#pipelineWorkspace [data-mode-btn=\"live\"]").ClickAsync();
        await page.ExpectModalOpenAsync("confirmModal");
        await Expect(page.Locator("#confirmModalAltBtn")).ToHaveClassAsync(new Regex("\\bhidden\\b"));
        await page.ConfirmAsync();

        await WaitForProblemAsync(s, LiveModelList);
        await RoundTripAsync(s);
        Assert.Equal("live", await s.EvalAsync<string>("state.mode"));
        await s.AssertNoProblemsAsync();
        Assert.DoesNotContain(s.Problems, p => p.StartsWith(LiveRun, StringComparison.Ordinal));
    }

    [UiFact]
    public async Task ProfileScreen_PrimaryButton_KeepsMockResultsMarked_AndMockRefreshesThem()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var page = s.Page;
        AllowLiveModelList(s);
        await s.OpenAsync();
        await s.SelectProfileAsync(ProfileKey);
        var mockBadge = page.Locator("#suiteSummaryBadges .badge").Filter(new() { HasTextRegex = new Regex("^Mock$") });
        await Expect(mockBadge).ToHaveCountAsync(0);
        await s.EvalAsync<object?>("(window.__suiteBefore = state.lastSuiteResult, null)");

        await page.Locator("#modeLiveBtn").ClickAsync();
        await page.ConfirmAsync();

        await WaitForProblemAsync(s, LiveModelList);
        await RoundTripAsync(s);
        Assert.Equal("live", await s.EvalAsync<string>("state.mode"));
        Assert.DoesNotContain(s.Problems, p => p.StartsWith(LiveRun, StringComparison.Ordinal));
        Assert.True(await s.EvalAsync<bool>("state.lastSuiteResult === window.__suiteBefore"), "the Mock results must be kept");
        await Expect(page.Locator("#suiteSummaryBadges .badge").First).ToHaveTextAsync("Mock");
        await Expect(page.Locator("#suiteSummaryBadges .badge-pass")).ToBeVisibleAsync();

        // Back to Mock: no question asked, and the suite runs again.
        await page.Locator("#modeMockBtn").ClickAsync();
        await page.ExpectModalClosedAsync("confirmModal");
        await page.WaitForFunctionAsync("() => state.lastSuiteResult && state.lastSuiteResult !== window.__suiteBefore");
        Assert.Equal("mock", await s.EvalAsync<string>("state.mode"));
        await Expect(mockBadge).ToHaveCountAsync(0);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ProfileScreen_AltButton_ShowsTheCaseCount_AndRunsTheSuiteOnceInLive()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var page = s.Page;
        AllowLiveModelList(s);
        // The guard aborts the Live run this test asks for.
        s.AllowProblem(@"^blocked \(live mode run\): POST \S+/api/test-run-draft$");
        s.AllowProblem(@"^requestfailed: POST \S+/api/test-run-draft ");
        await s.OpenAsync();
        await s.SelectProfileAsync(ProfileKey);
        var cases = await s.EvalAsync<int>("state.doc.testSuite.cases.length");
        Assert.True(cases > 0, "the sample profile needs test cases");

        await page.Locator("#modeLiveBtn").ClickAsync();
        await page.ExpectModalOpenAsync("confirmModal");
        var alt = page.Locator("#confirmModalAltBtn");
        await Expect(alt).ToBeVisibleAsync();
        await Expect(alt).ToContainTextAsync(new Regex($@"(?<!\d){cases}(?!\d)"));
        await alt.ClickAsync();
        await page.ExpectModalClosedAsync("confirmModal");

        await WaitForProblemAsync(s, LiveRun);
        await RoundTripAsync(s);
        Assert.Equal("live", await s.EvalAsync<string>("state.mode"));
        await s.AssertNoProblemsAsync();
        var run = Assert.Single(s.Problems, p => p.StartsWith(LiveRun, StringComparison.Ordinal));
        Assert.EndsWith("/api/test-run-draft", run);
    }

    [UiFact]
    public async Task ProfileScreen_CancellingLive_StaysOnMock_AndSendsNothing()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var page = s.Page;
        await s.OpenAsync();
        await s.SelectProfileAsync(ProfileKey);

        await page.Locator("#modeLiveBtn").ClickAsync();
        await page.CancelConfirmAsync();

        await RoundTripAsync(s);
        Assert.Equal("mock", await s.EvalAsync<string>("state.mode"));
        // No problem is allowed here, so any blocked Live request fails the test.
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task RerunFailed_IsOffWhileTheResultsComeFromTheOtherMode()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var page = s.Page;
        AllowLiveModelList(s);
        // Make exactly one case fail: the read-only command is allowed, but the case now expects a block.
        var testsFile = Path.Combine(s.ProfilesDir, "Sample", "security", "agent-safety-gate.tests.json");
        var suite = JsonNode.Parse(File.ReadAllText(testsFile))!;
        suite["cases"]!.AsArray().Single(c => c!["id"]!.GetValue<string>() == "TC-02")!["expectedRoute"] = "block";
        File.WriteAllText(testsFile, suite.ToJsonString());
        await s.OpenAsync();
        await s.SelectProfileAsync(ProfileKey);
        Assert.Equal("fail", await s.EvalAsync<string>(
            "state.lastSuiteResult.cases.filter(c => c.status !== 'pass' && c.status !== 'warn').map(c => c.status).join()"));
        // The button sits in a closed menu; enabled and text checks do not need it to be visible.
        var rerun = page.Locator("#rerunFailedTestsBtn");
        await Expect(page.Locator("#rerunFailedCount")).ToHaveTextAsync("1");
        await Expect(rerun).ToBeEnabledAsync();

        await page.Locator("#modeLiveBtn").ClickAsync();
        await page.ConfirmAsync();
        await WaitForProblemAsync(s, LiveModelList);
        await Expect(rerun).ToBeDisabledAsync();
        await s.EvalAsync<object?>("(window.__suiteBefore = state.lastSuiteResult, null)");
        await s.EvalAsync<object?>("rerunFailedTests()");
        await RoundTripAsync(s);
        Assert.DoesNotContain(s.Problems, p => p.StartsWith(LiveRun, StringComparison.Ordinal));
        Assert.True(await s.EvalAsync<bool>("state.lastSuiteResult === window.__suiteBefore"), "the Mock results must be untouched");

        await page.Locator("#modeMockBtn").ClickAsync();
        await Expect(rerun).ToBeEnabledAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task InLive_OpeningChangingAndSavingAProfile_RunsNoTests()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var page = s.Page;
        AllowLiveModelList(s);
        await s.OpenAsync();
        await s.SelectProfileAsync("Sample/finance/invoice-risk-check-ja");
        await page.Locator("#modeLiveBtn").ClickAsync();
        await page.ConfirmAsync();
        await WaitForProblemAsync(s, LiveModelList);

        // Another profile opens without results; the Mock ones of the first profile must not follow it.
        await s.EvalAsync<bool>($"selectProfile('{ProfileKey}')");
        Assert.Equal(ProfileKey, await s.EvalAsync<string>("state.doc.profileKey"));
        Assert.True(await s.EvalAsync<bool>("state.lastSuiteResult === null && state.lastExecution === null"));

        // Saving keeps the results on screen: they are for the definition that was just saved.
        await s.EvalAsync<object?>("""
            (state.lastSuiteResult = window.__suite = { mode: 'live', passed: 1, warned: 0, failed: 0, errors: 0, cases: [] },
             state.doc.profile.description = 'saved in Live', markDirty(), null)
            """);
        Assert.True(await s.EvalAsync<bool>("saveCurrentProfile()"));
        Assert.True(await s.EvalAsync<bool>("state.lastSuiteResult === window.__suite && !state.dirty"));

        // Applying a proposal with other test cases drops them: they would sit next to the wrong cases.
        await s.EvalAsync<object?>("""
            (applyChatProposal({ profileKey: state.doc.profileKey, profile: state.doc.profile, toolId: 'x' },
             { ...state.doc.testSuite, cases: state.doc.testSuite.cases.slice(1) }, false), null)
            """);
        Assert.True(await s.EvalAsync<bool>("state.lastSuiteResult === null"));

        await RoundTripAsync(s);
        Assert.DoesNotContain(s.Problems, p => p.StartsWith(LiveRun, StringComparison.Ordinal));
        await s.AssertNoProblemsAsync();
    }

    /// <summary>The model suggestions load after any switch to Live; the guard aborts that request.</summary>
    private static void AllowLiveModelList(AppSession s)
    {
        s.AllowProblem(@"^blocked \(live model list\): GET \S+/api/models\?");
        s.AllowProblem(@"^requestfailed: GET \S+/api/models\?mode=live ");
        s.AllowProblem(@"^console\.error: Failed to load resource: net::ERR_FAILED$");
    }

    private static async Task WaitForProblemAsync(AppSession s, string prefix)
    {
        var watch = Stopwatch.StartNew();
        while (!s.Problems.Any(p => p.StartsWith(prefix, StringComparison.Ordinal)))
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5),
                $"No \"{prefix}\" request within 5 seconds. Recorded: {string.Join(" | ", s.Problems)}");
            await s.Page.WaitForTimeoutAsync(50);
        }
    }

    /// <summary>A request made now reaches the guard after any request the page had already sent.</summary>
    private static async Task RoundTripAsync(AppSession s) =>
        await s.EvalAsync<int>("fetch('/api/tree').then(r => r.status)");
}
