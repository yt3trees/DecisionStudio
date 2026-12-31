using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>The page as the Mac app shows it: Mac keys, and the bridge script taken from the Swift source.</summary>
[Collection(UiCollection.Name)]
public sealed class MacShellTests(BrowserFixture fixture)
{
    private const string MacPlatform = "Object.defineProperty(navigator, 'platform', { get: () => 'MacIntel' });";

    private static string Swift => File.ReadAllText(
        Path.Combine(UiTestEnvironment.RepoRoot, "mac", "Sources", "PageController.swift")).Replace("\r\n", "\n");

    /// <summary>What the Mac app injects, with a stand-in for WebKit that records the messages.</summary>
    private static string Bridge(string baseUrl)
    {
        var url = new Uri(baseUrl);
        var script = Regex.Match(Swift, "let bridge = \"\"\"\n(.*?)\n\\s*\"\"\"", RegexOptions.Singleline).Groups[1].Value
            .Replace("\\(url.scheme?.lowercased() ?? \"http\")", url.Scheme.ToLowerInvariant())
            .Replace("\\(url.host ?? \"\")", url.Host)
            .Replace("\\(url.port ?? 0)", url.Port.ToString())
            .Replace("\\(Self.handlerName)", "decisionDesktop")
            .Replace("\\(eventLiteral)", "'__decisionDesktopEvent_test'")
            .Replace("\\(tokenScript)", "");
        Assert.Contains("postMessage", script);
        Assert.DoesNotContain("\\(", script);
        return "window.sent = []; window.webkit = { messageHandlers: { decisionDesktop: { postMessage: m => window.sent.push(m) } } };" + script;
    }

    [UiFact]
    public async Task Bridge_CarriesRequestsRepliesErrorsAndMenuCommands()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.Page.AddInitScriptAsync(MacPlatform + Bridge(s.BaseUrl));
        await s.OpenAsync();
        Assert.True(await s.EvalAsync<bool>("isDesktop && document.documentElement.classList.contains('is-desktop')"));

        await s.EvalAsync<object?>("void (window.answer = desktopRequest('pickFolder', { initial: undefined, title: 'x' }))");
        Assert.Equal("pickFolder|x|false", await s.EvalAsync<string>(
            "(() => { const m = sent.find(x => x.type === 'pickFolder'); return [m.type, m.title, 'initial' in m].join('|'); })()"));
        Assert.False(await s.EvalAsync<bool>("'__decisionDesktopReceive' in window"));
        Assert.Equal("/Users/me/メモ", await s.EvalAsync<string>(
            "(document.dispatchEvent(new CustomEvent('__decisionDesktopEvent_test', { detail: { id: sent.find(x => x.type === 'pickFolder').id, result: '/Users/me/メモ' } })), window.answer)"));

        Assert.Equal("nope", await s.EvalAsync<string>(
            "(() => { const p = desktopRequest('openFiles').catch(e => e.message); const m = sent.filter(x => x.type === 'openFiles').at(-1); document.dispatchEvent(new CustomEvent('__decisionDesktopEvent_test', { detail: { id: m.id, error: 'nope' } })); return p; })()"));

        var collapsed = "document.getElementById('appShell').classList.contains('sidebar-collapsed')";
        var before = await s.EvalAsync<bool>(collapsed);
        await s.EvalAsync<object?>("document.dispatchEvent(new CustomEvent('__decisionDesktopEvent_test', { detail: { command: 'toggle-sidebar' } }))");
        Assert.Equal(!before, await s.EvalAsync<bool>(collapsed));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task DesktopBridge_OpeningPipelineAndProfile_DoesNotRecurseOnWindowStateSync()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.Page.AddInitScriptAsync(MacPlatform + Bridge(s.BaseUrl));
        await s.OpenAsync();
        Assert.True(await s.EvalAsync<bool>("isDesktop"));

        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized && !document.getElementById('pipelineWorkspace').classList.contains('hidden')");
        await s.Page.Locator("#pipelineTree .tree-item[data-tree-kind='pipeline']").First.ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !!window.kitPipeline?.state?.currentKey");

        await s.Page.Locator("#viewTabProfile").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => state.view === 'profile'");
        var secondProfile = s.Page.Locator("#folderTree .tree-item[data-tree-kind='profile']").Nth(1);
        await secondProfile.ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !!state.doc?.profileKey");

        Assert.True(await s.EvalAsync<bool>("sent.some(m => m && m.type === 'windowState')"));
        Assert.False(await s.EvalAsync<bool>("window.decisionPipelineUpdateState().dirty"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task Bridge_IsNotGivenToAnotherOrigin()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.Page.AddInitScriptAsync(Bridge("http://127.0.0.1:1/"));
        await s.OpenAsync();
        Assert.False(await s.EvalAsync<bool>("isDesktop || '__decisionDesktopReceive' in window"));
    }

    [UiFact]
    public async Task UnsavedCheck_SeesAnEditedProfile()
    {
        var expression = Regex.Match(Swift, "evaluateJavaScript\\(\"(.+?)\"\\)").Groups[1].Value;
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        Assert.False(await s.EvalAsync<bool>(expression));

        await s.EvalAsync<object?>("void (state.dirty = true)");
        Assert.True(await s.EvalAsync<bool>(expression));
        await s.EvalAsync<object?>("void (state.dirty = false)");
        Assert.False(await s.EvalAsync<bool>(expression));

        await s.EvalAsync<object?>("void (window.__origPipeUpdateState = window.decisionPipelineUpdateState, window.decisionPipelineUpdateState = () => ({ dirty: true }))");
        try
        {
            Assert.True(await s.EvalAsync<bool>(expression));
        }
        finally
        {
            await s.EvalAsync<object?>("void (window.decisionPipelineUpdateState = window.__origPipeUpdateState, delete window.__origPipeUpdateState)");
        }
        Assert.False(await s.EvalAsync<bool>(expression));
    }

    [UiFact]
    public async Task MacKeys_WorkWithCmd_AndLeaveHideAndMinimizeToTheSystem()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.Page.AddInitScriptAsync(MacPlatform);
        await s.OpenAsync();
        Assert.Contains("Cmd+B", await s.EvalAsync<string>("t('sidebar.closeTitle')"));
        Assert.Contains("Cmd+Shift+Z", await s.EvalAsync<string>("t('pipe.redo')"));
        Assert.Contains("Option+F", await s.EvalAsync<string>("t('pipe.editorFormatTitle')"));
        Assert.Contains("Cmd+J", await s.EvalAsync<string>("t('chat.openTitle')"));
        Assert.DoesNotContain("Ctrl", await s.EvalAsync<string>("t('pipe.cvZoomIn') + t('header.saveTitle') + t('tour.tree.body')"));
        Assert.DoesNotContain("Ctrl", await s.EvalAsync<string>(
            "[...document.querySelectorAll('kbd, .chat-composer-hint')].map(e => e.textContent).join()"));
        Assert.Equal("Cmd K", await s.EvalAsync<string>("document.querySelector('#sidebarSearch kbd').textContent"));

        // dispatchEvent returns false when the page took the key.
        Task<bool> Left(string init) => s.EvalAsync<bool>(
            $"document.body.dispatchEvent(new KeyboardEvent('keydown', {{ bubbles: true, cancelable: true, {init} }}))");
        Assert.True(await Left("key: 'h', metaKey: true"));
        Assert.True(await Left("key: 'm', metaKey: true"));
        Assert.True(await Left("key: 'h', metaKey: true, altKey: true"));
        Assert.False(await Left("key: 'k', metaKey: true"));
        await Expect(s.Page.Locator("#treeFilterInput")).ToBeFocusedAsync();
    }

    [UiFact]
    public async Task OtherSystems_KeepCtrl()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.Page.AddInitScriptAsync("Object.defineProperty(navigator, 'platform', { get: () => 'Win32' });");
        await s.OpenAsync();
        Assert.Contains("Ctrl+B", await s.EvalAsync<string>("t('sidebar.closeTitle')"));
        Assert.False(await s.EvalAsync<bool>(
            "document.body.dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, cancelable: true, key: 'h', ctrlKey: true }))"));
    }
}
