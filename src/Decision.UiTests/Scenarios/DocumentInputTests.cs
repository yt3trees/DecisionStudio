using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>Word and PDF files as the input of a pipeline, on both sides of it.</summary>
[Collection(UiCollection.Name)]
public sealed class DocumentInputTests(BrowserFixture fixture)
{
    private const string Key = "documents";

    private static async Task<AppSession> StartAsync(BrowserFixture fixture, int width = 1440, int height = 900, bool openOnUseSide = true)
    {
        var s = await AppSession.StartAsync(fixture, viewportWidth: width, viewportHeight: height, openOnUseSide: openOnUseSide);
        var inbox = Path.Combine(s.Root, "contracts");
        Directory.CreateDirectory(inbox);
        foreach (var file in Contracts(".docx").Take(2).Concat(Contracts(".pdf").Take(1))) File.Copy(file, Path.Combine(inbox, Path.GetFileName(file)));
        await File.WriteAllTextAsync(Path.Combine(s.PipelinesDir, Key + ".pipeline.json"),
            """
            { "id": "documents", "name": "契約書のチェック", "description": "Word と PDF の契約書を読みます。",
              "profileKey": "Sample/customer-ops/inquiry-routing-ja",
              "input": { "sourceType": "folder", "folderPath": "INBOX", "searchPattern": "*.docx;*.pdf" } }
            """.Replace("INBOX", inbox.Replace('\\', '/')));
        return s;
    }

    private static IEnumerable<string> Contracts(string extension) =>
        Directory.GetFiles(Path.Combine(UiTestEnvironment.RepoRoot, "samples", "contracts", "inbox"), "*" + extension).Order(StringComparer.Ordinal);

    private static Task DropAsync(AppSession s, string file) => s.Page.EvaluateAsync(
        """
        ([name, base64]) => {
          const data = new DataTransfer();
          data.items.add(new File([Uint8Array.from(atob(base64), c => c.charCodeAt(0))], name));
          for (const type of ['dragenter', 'dragover', 'drop'])
            document.querySelector('#pipeUse').dispatchEvent(new DragEvent(type, { bubbles: true, cancelable: true, dataTransfer: data }));
        }
        """, new object[] { Path.GetFileName(file), Convert.ToBase64String(File.ReadAllBytes(file)) });

    [UiFact]
    public async Task UseReadsTheWordAndPdfFilesOfItsFolder()
    {
        await using var s = await StartAsync(fixture);
        await UseTests.MockBehindLiveAsync(s);
        await s.OpenAsync("#/use/" + Key);
        await Expect(s.Page.Locator("[data-use=run]")).ToContainTextAsync("3");
        await s.Page.Locator("[data-use=run]").ClickAsync();
        await UseTests.All(s).ClickAsync(new() { Timeout = 60_000 });
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(3);
        var content = await s.EvalAsync<string>("kitPipeline.state.runResult.records.map(r => r.fields.content).join('\\n')");
        Assert.True(content.Split("株式会社青葉商事").Length > 3, content);
        Assert.Equal(2, await s.EvalAsync<int>("kitPipeline.state.runResult.records.find(r => r.source.endsWith('.pdf')).fields.pages"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ALongFileSaysThatOnlyItsStartWasJudged_UntilItIsJudgedInParts()
    {
        await using var s = await StartAsync(fixture, openOnUseSide: false);
        var inbox = Path.Combine(s.Root, "long");
        Directory.CreateDirectory(inbox);
        await File.WriteAllTextAsync(Path.Combine(inbox, "spec.txt"), string.Concat(Enumerable.Repeat(new string('あ', 99) + "\n", 200)));
        await File.WriteAllTextAsync(Path.Combine(s.PipelinesDir, "long.pipeline.json"),
            """
            { "id": "long", "name": "長い設計書", "profileKey": "Sample/customer-ops/inquiry-routing-ja",
              "input": { "sourceType": "folder", "folderPath": "INBOX", "searchPattern": "*.txt", "maxCharsPerRecord": 9000 } }
            """.Replace("INBOX", inbox.Replace('\\', '/')));
        await UseTests.MockBehindLiveAsync(s);

        await s.OpenAsync("#/use/long");
        await s.Page.Locator("[data-use=run]").ClickAsync();
        await Expect(s.Page.Locator(".use-long")).ToContainTextAsync("長いため先頭だけを判定しています", new() { Timeout = 30_000 });

        await s.Page.Locator("[data-pipe-side=edit]").ClickAsync();
        await s.EvalAsync<bool>("(() => { const box = document.getElementById('pipeSplitLong'); box.checked = true; box.dispatchEvent(new Event('change')); return true; })()");
        Assert.True(await s.EvalAsync<bool>("kitPipeline.state.pipeline.input.splitLong"));
        await s.EvalAsync<bool>("(() => { const box = document.getElementById('pipeSplitLong'); box.checked = false; box.dispatchEvent(new Event('change')); return true; })()");
        Assert.False(await s.EvalAsync<bool>("'splitLong' in JSON.parse(JSON.stringify(kitPipeline.state.pipeline.input))"));
        await s.EvalAsync<bool>("(() => { const box = document.getElementById('pipeSplitLong'); box.checked = true; box.dispatchEvent(new Event('change')); return true; })()");

        await s.Page.Locator("[data-pipe-side=use]").ClickAsync();
        await s.Page.Locator("[data-use=run]").ClickAsync();
        await Expect(s.Page.Locator(".use-long")).ToHaveCountAsync(0, new() { Timeout = 30_000 });
        await s.Page.Locator(".use-line").ClickAsync();
        await Expect(s.Page.Locator("#pipeUse")).ToContainTextAsync("3 つに分けて判定しました", new() { Timeout = 30_000 });
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ADroppedPdfIsCheckedOnce()
    {
        await using var s = await StartAsync(fixture);
        await UseTests.MockBehindLiveAsync(s);
        await s.OpenAsync("#/use/" + Key);
        await Expect(s.Page.Locator("[data-use=run]")).ToBeVisibleAsync();
        var pdf = Contracts(".pdf").Last();
        await DropAsync(s, pdf);
        await Expect(s.Page.Locator(".use-path")).ToHaveTextAsync(Path.GetFileName(pdf));
        await s.Page.Locator("[data-use=run]").ClickAsync();
        await Expect(s.Page.Locator(".use-line")).ToHaveCountAsync(1, new() { Timeout = 60_000 });
        Assert.Contains("いなほ広告", await s.EvalAsync<string>("kitPipeline.state.runResult.records[0].fields.content"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task TheEditorSaysWordAndPdfCanBeRead() => await CheckHintAsync(1440, 900, "light");

    [UiFact]
    public async Task TheHintFitsANarrowDarkWindow() => await CheckHintAsync(390, 844, "dark");

    private async Task CheckHintAsync(int width, int height, string theme)
    {
        await using var s = await StartAsync(fixture, width, height, openOnUseSide: false);
        await s.OpenAsync("#/pipeline/" + Key);
        await s.Page.EvaluateAsync($"document.querySelector('.theme-btn[data-theme={theme}]')?.click()");
        await Expect(s.Page.Locator("#pipeCanvas")).ToBeVisibleAsync();
        await s.Page.Locator("#pipeCanvas [data-node]").First.ClickAsync();
        var hint = s.Page.Locator("#batchPatternHint");
        await Expect(hint).ToHaveTextAsync("Word、PDF、Excel も読めます: *.pdf;*.docx;*.xlsx");
        await hint.ScrollIntoViewIfNeededAsync();
        Assert.True(await s.EvalAsync<bool>("(() => { const r = document.getElementById('batchPatternHint').getBoundingClientRect(); return r.left >= 0 && r.right <= innerWidth; })()"));
        await s.AssertNoProblemsAsync();
    }
}
