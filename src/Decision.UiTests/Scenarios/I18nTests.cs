using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>English and Japanese: same keys in both dictionaries, no raw keys on screen, switching keeps the app working.</summary>
[Collection(UiCollection.Name)]
public sealed class I18nTests(BrowserFixture fixture)
{
    // Lists visible text, titles, placeholders and aria-labels that are exactly a dictionary key (an untranslated string).
    private const string RawKeysOnScreen = """
        (() => {
          const keys = new Set([...Object.keys(I18N.en), ...Object.keys(I18N.ja)]);
          const hits = new Set();
          const visible = el => !!el && el.getClientRects().length > 0 && getComputedStyle(el).visibility !== 'hidden';
          const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
          for (let n = walker.nextNode(); n; n = walker.nextNode()) {
            const text = n.nodeValue.trim();
            if (text && keys.has(text) && visible(n.parentElement)) hits.add(`text "${text}" in <${n.parentElement.tagName.toLowerCase()} id="${n.parentElement.id}">`);
          }
          for (const el of document.querySelectorAll('[title],[placeholder],[aria-label]')) {
            for (const attr of ['title', 'placeholder', 'aria-label']) {
              const v = (el.getAttribute(attr) || '').trim();
              if (v && keys.has(v)) hits.add(`${attr} "${v}" on <${el.tagName.toLowerCase()} id="${el.id}">`);
            }
          }
          return [...hits];
        })()
        """;

    [UiFact]
    public async Task EnglishAndJapaneseDictionaries_HaveTheSameKeys()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        var onlyEn = await s.EvalAsync<string[]>("Object.keys(I18N.en).filter(k => !(k in I18N.ja))");
        var onlyJa = await s.EvalAsync<string[]>("Object.keys(I18N.ja).filter(k => !(k in I18N.en))");
        Assert.True(onlyEn.Length == 0, "Missing in ja: " + string.Join(", ", onlyEn));
        Assert.True(onlyJa.Length == 0, "Missing in en: " + string.Join(", ", onlyJa));
        var emptyValues = await s.EvalAsync<string[]>(
            "['en','ja'].flatMap(l => Object.entries(I18N[l]).filter(([, v]) => typeof v !== 'string' || !v.trim()).map(([k]) => l + ':' + k))");
        Assert.True(emptyValues.Length == 0, "Empty strings: " + string.Join(", ", emptyValues));
    }

    [UiFact]
    public async Task PlaceholdersMatchBetweenLanguages()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        // "{name}" in English must also be in Japanese, or the Japanese text shows a literal "{name}" or loses a value.
        var mismatches = await s.EvalAsync<string[]>("""
            Object.keys(I18N.en).filter(k => k in I18N.ja).filter(k => {
              const ph = v => [...String(v).replace(/\{\{[^}]*\}\}/g, '').matchAll(/\{(\w+)\}/g)].map(m => m[1]).sort().join(',');
              return ph(I18N.en[k]) !== ph(I18N.ja[k]);
            }).map(k => `${k}: en=${I18N.en[k]} | ja=${I18N.ja[k]}`)
            """);
        Assert.True(mismatches.Length == 0, "Placeholder mismatch:\n" + string.Join("\n", mismatches));
    }

    [UiFact]
    public async Task NoRawKeysOnScreen_InEitherLanguage_AcrossTheMainScreens()
    {
        foreach (var locale in new[] { "ja-JP", "en-US" })
        {
            await using var s = await AppSession.StartAsync(fixture, locale: locale);
            await s.OpenAsync();
            var expectedLang = locale.StartsWith("ja") ? "ja" : "en";
            Assert.Equal(expectedLang, await s.EvalAsync<string>("getLang()"));

            var found = new List<string>();
            async Task CheckAsync(string where)
            {
                foreach (var hit in await s.EvalAsync<string[]>(RawKeysOnScreen))
                {
                    found.Add($"[{locale} / {where}] {hit}");
                }
            }

            await s.SelectProfileAsync("Sample/customer-ops/inquiry-routing-andor-ja");
            foreach (var tab in new[] { "try", "editor", "tests", "history", "json" })
            {
                await s.SwitchTabAsync(tab);
                await CheckAsync("profile/" + tab);
            }

            await s.Page.OpenSettingsAsync();
            await CheckAsync("settings menu");
            await s.Page.Keyboard.PressAsync("Escape");

            await s.Page.Locator("#profileTreeHead button[onclick^='openNewProfileModal']").ClickAsync();
            await CheckAsync("new profile modal");
            await s.Page.Keyboard.PressAsync("Escape");

            await s.Page.OpenIntegrationMenuAsync();
            await CheckAsync("integration menu");

            await s.Page.Locator("#mcpModalBtn").ClickAsync();
            await CheckAsync("MCP modal");
            await s.Page.Keyboard.PressAsync("Escape");

            await s.Page.OpenHelpMenuAsync();
            await CheckAsync("help menu");
            await s.Page.Keyboard.PressAsync("Escape");

            await s.Page.Locator("#historyNavBtn").ClickAsync();
            await CheckAsync("history");

            await s.Page.Locator("#viewTabPipeline").ClickAsync();
            await s.Page.WaitForFunctionAsync("() => !document.getElementById('pipelineWorkspace').classList.contains('hidden')");
            await CheckAsync("pipeline");

            Assert.True(found.Count == 0, string.Join("\n", found));
            await s.AssertNoProblemsAsync();
        }
    }

    [UiFact]
    public async Task SwitchingLanguage_RetranslatesTheOpenScreenAndIsRemembered()
    {
        await using var s = await AppSession.StartAsync(fixture, locale: "en-US");
        await s.OpenAsync();
        await s.SelectProfileAsync("Sample/security/agent-safety-gate");
        await s.SwitchTabAsync("editor");
        await Expect(s.Page.Locator("#tabbtn-editor")).ToHaveTextAsync("Edit");

        await s.Page.OpenSettingsAsync();
        await s.Page.Locator(".lang-btn[data-lang=ja]").ClickAsync();
        await Expect(s.Page.Locator("#tabbtn-editor")).ToHaveTextAsync("編集");
        Assert.Equal("ja", await s.EvalAsync<string>("document.documentElement.lang"));
        // Dynamically rendered parts (route cards) follow too.
        await Expect(s.Page.Locator("#routesEditorList")).ToContainTextAsync("agentAction");
        Assert.Empty(await s.EvalAsync<string[]>(RawKeysOnScreen));
        Assert.False(await s.EvalAsync<bool>("state.dirty"), "switching language must not mark the profile dirty");

        await s.Page.ReloadAsync();
        await s.WaitForAppReadyAsync();
        await Expect(s.Page.Locator("#tabbtn-editor")).ToHaveTextAsync("編集");
        await s.AssertNoProblemsAsync();
    }
}
