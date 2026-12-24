using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>
/// Status badges, counters and secondary text stay at 4.5:1 or better on the background they are drawn on,
/// and no visible HTML text is smaller than 12px, in both themes.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class ContrastTests(BrowserFixture fixture)
{
    // Returns one line per problem: the element, the measured ratio or size, and a piece of its text.
    private const string Scan = """
        () => {
          const cv = document.createElement('canvas'); cv.width = cv.height = 1;
          const cx = cv.getContext('2d', { willReadFrequently: true });
          const memo = {};
          const rgba = c => memo[c] ??= (cx.clearRect(0, 0, 1, 1), cx.fillStyle = '#000', cx.fillStyle = c, cx.fillRect(0, 0, 1, 1),
            [...cx.getImageData(0, 0, 1, 1).data].map((v, i) => i < 3 ? v : v / 255));
          const over = (a, b) => { const o = a[3] + b[3] * (1 - a[3]); return o ? [0, 1, 2].map(i => (a[i] * a[3] + b[i] * b[3] * (1 - a[3])) / o).concat(o) : [0, 0, 0, 0]; };
          const lum = c => { const f = v => { v /= 255; return v <= .03928 ? v / 12.92 : ((v + .055) / 1.055) ** 2.4; }; return .2126 * f(c[0]) + .7152 * f(c[1]) + .0722 * f(c[2]); };
          const probe = document.body.appendChild(document.createElement('span'));
          probe.style.color = 'var(--fg-subtle)';
          const subtle = getComputedStyle(probe).color;
          probe.remove();
          const checked = '.badge-success, .badge-pass, .badge-warn, .badge-fail, .badge-danger, .badge-purple, .counter, .pc-route';
          const out = new Set();
          const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
          while (walker.nextNode()) {
            const node = walker.currentNode, text = node.data.trim(), e = node.parentElement;
            if (!text || !e || e.closest('script, style, svg, option, .hidden, [disabled], [aria-disabled=true]')) continue;
            const range = document.createRange(); range.selectNodeContents(node);
            const box = range.getBoundingClientRect();
            if (box.width < 2 || box.height < 2 || !e.checkVisibility({ opacityProperty: true, visibilityProperty: true })) continue;
            const style = getComputedStyle(e), px = parseFloat(style.fontSize);
            const name = e.tagName.toLowerCase() + [...e.classList].map(c => '.' + c).join('') + ' "' + text.slice(0, 30) + '"';
            if (px < 12) out.add(name + ' is ' + px.toFixed(2) + 'px');
            if (!e.closest(checked) && style.color !== subtle) continue;
            let bg = [0, 0, 0, 0], opacity = 1;
            for (let x = e; x; x = x.parentElement) { const s = getComputedStyle(x); bg = over(bg, rgba(s.backgroundColor)); opacity *= +s.opacity; }
            bg = over(bg, [255, 255, 255, 1]);
            let fg = rgba(style.color).slice(); fg[3] *= opacity; fg = over(fg, bg);
            const a = lum(fg), b = lum(bg), ratio = (Math.max(a, b) + .05) / (Math.min(a, b) + .05);
            const large = px >= 24 || (px >= 18.66 && +style.fontWeight >= 700);
            if (ratio < (large ? 3 : 4.5)) out.add(name + ' has contrast ' + ratio.toFixed(2));
          }
          return [...out];
        }
        """;

    [UiFact]
    public Task LightTheme_TextIsReadable_OnResultsTestsAndReviews() => AssertThemeReadableAsync("light");

    [UiFact]
    public Task DarkTheme_TextIsReadable_OnResultsTestsAndReviews() => AssertThemeReadableAsync("dark");

    private async Task AssertThemeReadableAsync(string theme)
    {
        await using var s = await AppSession.StartAsync(fixture);
        var page = s.Page;
        await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.Reduce });
        await page.AddInitScriptAsync($"localStorage.setItem('decision.theme', '{theme}'); localStorage.setItem('ds.pipeResultsView', 'table')");
        await s.OpenAsync();

        await page.Locator("#viewTabPipeline").ClickAsync();
        await page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized && !document.getElementById('pipelineWorkspace').classList.contains('hidden')");
        await page.Locator("#pipelineTree .tree-item:has(.tree-label[title$=\"Sample/invoice-risk-batch\"])").First.ClickAsync();
        await page.WaitForFunctionAsync("() => window.kitPipeline.state.currentKey === 'Sample/invoice-risk-batch'");
        await page.Locator("#pipelineRunBtn").ClickAsync();
        await page.WaitForFunctionAsync("() => window.kitPipeline.state.runResult && !window.kitPipeline.state.abortController");
        await Expect(page.Locator("#batchResultsTbody tr").First).ToBeVisibleAsync();
        await AssertReadableAsync(page, $"{theme}: pipeline results");

        await page.Locator("#viewTabProfile").ClickAsync();
        await s.SelectProfileAsync("Sample/finance/invoice-risk-check-ja");
        await s.SwitchTabAsync("tests");
        await Expect(page.Locator("#testCasesTbody tr").First).ToBeVisibleAsync();
        await AssertReadableAsync(page, $"{theme}: profile tests");

        await page.EvaluateAsync("() => navigateTo('reviews')");
        await page.Locator("[data-review-mode=mock]").ClickAsync();
        await Expect(page.Locator(".rev-row").First).ToBeVisibleAsync();
        await AssertReadableAsync(page, $"{theme}: reviews");
        await s.AssertNoProblemsAsync();
    }

    private static async Task AssertReadableAsync(IPage page, string where)
    {
        // Fading-in elements would be measured half transparent. Scroll-driven animations always count as running.
        await page.WaitForFunctionAsync(
            "() => document.getAnimations().every(a => a.timeline !== document.timeline || a.playState !== 'running' || a.effect.getComputedTiming().endTime === Infinity)");
        var problems = await page.EvaluateAsync<string[]>(Scan);
        Assert.True(problems.Length == 0, $"{where}:\n{string.Join("\n", problems)}");
    }
}
