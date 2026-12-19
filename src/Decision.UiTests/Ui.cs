using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests;

/// <summary>Small steps shared by the scenarios. Selectors follow index.html and app.js.</summary>
internal static class Ui
{
    public static ILocator TreeProfile(this IPage page, string key) =>
        page.Locator($"#folderTree .tree-item:has(.tree-label[title$=\"{key}\"])");

    public static ILocator TreeFolder(this IPage page, string name) =>
        page.Locator("#folderTree .tree-item[aria-expanded]").Filter(new() { Has = page.Locator($".tree-label[title=\"{name}\"]") });

    /// <summary>Clicks a profile in the tree and waits until it is loaded and its suite has run.</summary>
    public static async Task SelectProfileAsync(this AppSession s, string key)
    {
        await s.Page.TreeProfile(key).First.ClickAsync();
        await s.WaitForProfileAsync(key);
    }

    public static async Task WaitForProfileAsync(this AppSession s, string key)
    {
        try
        {
            await s.Page.WaitForFunctionAsync(
                "k => state.doc?.profileKey === k && state.lastSuiteResult",
                key);
        }
        catch (TimeoutException e)
        {
            var now = await s.EvalAsync<string>(
                "JSON.stringify({ key: state.doc?.profileKey, selected: state.selectedKey, suite: !!state.lastSuiteResult, dirty: state.dirty, toast: document.getElementById('toast').textContent, modals: [...document.querySelectorAll('.modal-backdrop:not(.hidden)')].map(m => m.id) })");
            throw new TimeoutException($"Profile {key} did not load. Now: {now}. Problems: {string.Join(" | ", s.Problems)}", e);
        }
    }

    public static async Task SwitchTabAsync(this AppSession s, string tab)
    {
        await s.Page.Locator($"#tabbtn-{tab}").ClickAsync();
        await Expect(s.Page.Locator($"#tab-{tab}")).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("\\bactive\\b"));
    }

    public static async Task<string[]> ProfileKeysAsync(this AppSession s) =>
        await s.EvalAsync<string[]>(
            "(() => { const out = []; const walk = ns => (ns || []).forEach(n => n.kind === 'folder' ? walk(n.children) : out.push(n.path)); walk(state.tree); return out; })()");

    public static ILocator Modal(this IPage page, string id) => page.Locator($"#{id}");

    public static async Task ExpectModalOpenAsync(this IPage page, string id) =>
        await Expect(page.Locator($"#{id}")).Not.ToHaveClassAsync(new System.Text.RegularExpressions.Regex("\\bhidden\\b"));

    public static async Task ExpectModalClosedAsync(this IPage page, string id) =>
        await Expect(page.Locator($"#{id}")).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("\\bhidden\\b"));

    public static async Task ConfirmAsync(this IPage page)
    {
        await page.ExpectModalOpenAsync("confirmModal");
        await page.Locator("#confirmModalOkBtn").ClickAsync();
        await page.ExpectModalClosedAsync("confirmModal");
    }

    public static async Task CancelConfirmAsync(this IPage page)
    {
        await page.ExpectModalOpenAsync("confirmModal");
        await page.Locator("#confirmModal .modal-footer .btn-default").First.ClickAsync();
        await page.ExpectModalClosedAsync("confirmModal");
    }

    public static async Task<string> ToastAsync(this IPage page)
    {
        var toast = page.Locator("#toast");
        await Expect(toast).Not.ToHaveClassAsync(new System.Text.RegularExpressions.Regex("\\bhidden\\b"));
        return await toast.InnerTextAsync();
    }

    public static async Task OpenSettingsAsync(this IPage page)
    {
        var menu = page.Locator("#settingsMenu");
        if (await menu.GetAttributeAsync("open") is null)
        {
            await menu.Locator("summary").ClickAsync();
        }
    }
}
