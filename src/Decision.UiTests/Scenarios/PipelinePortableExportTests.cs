using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>
/// "Export portable version" in the pipeline studio. Exports in definitions-only mode into the test sandbox,
/// so the runtime (about 430 MB) is never copied and nothing is written outside the temp root.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class PipelinePortableExportTests(BrowserFixture fixture)
{
    private const string ChainSample = "Sample/pr-to-security-chain-sample";

    private static async Task OpenPipelineViewAsync(AppSession s)
    {
        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized && !document.getElementById('pipelineWorkspace').classList.contains('hidden')");
    }

    private static async Task OpenPipelineAsync(AppSession s, string key)
    {
        await s.Page.Locator($"#pipelineTree .tree-item:has(.tree-label[title$=\"{key}\"])").First.ClickAsync();
        await s.Page.WaitForFunctionAsync("k => window.kitPipeline.state.currentKey === k", key);
    }

    private static Task<bool> PipelineDirtyAsync(AppSession s) =>
        s.EvalAsync<bool>("window.chatPipelineBridge.getContext().dirty");

    private static string PipelineFile(AppSession s, string key) =>
        Path.Combine(s.PipelinesDir, key.Replace('/', Path.DirectorySeparatorChar) + ".pipeline.json");

    private static JsonNode ReadPipeline(AppSession s, string key) => JsonNode.Parse(File.ReadAllText(PipelineFile(s, key)))!;

    private static Task<string> T(AppSession s, string key, string paramsJson = "{}") =>
        s.EvalAsync<string>($"t('{key}', {paramsJson})");

    [UiFact]
    public async Task DefinitionsOnlyExport_ListsEveryProfile_WritesTheBundle_AndOffersTheZip()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, ChainSample);
        await Expect(s.Page.Locator("#pipelinePortableBtn")).ToBeEnabledAsync();

        await s.Page.Locator(".pipe-more > summary").ClickAsync();
        await s.Page.Locator("#pipelinePortableBtn").ClickAsync();
        var modal = s.Page.Locator("#pipelinePortableModal");
        await Expect(modal).Not.ToHaveClassAsync(new Regex("\\bhidden\\b"));
        await Expect(modal.Locator(".portable-note.is-warn")).ToHaveCountAsync(0);

        // The preview lists the main profile and the chained ones (same three as the pipeline tree).
        var profileItems = modal.Locator("#portablePreview .portable-sec").First.Locator(".portable-list li");
        await Expect(profileItems).ToHaveCountAsync(3, new() { Timeout = 30_000 });
        await Expect(modal.Locator("#portableExport")).ToBeEnabledAsync();
        var keys = await s.EvalAsync<string[]>(
            "[...document.querySelectorAll('#portablePreview .portable-sec:first-child .portable-list li')].map(li => li.firstChild.textContent.trim())");
        Assert.Contains("Sample/security/agent-safety-gate-ja", keys);

        // Definitions only, into the sandbox. The default folder must also stay out of the repository.
        var defaultOut = await modal.Locator("#portableOutDir").InputValueAsync();
        Assert.False(string.IsNullOrWhiteSpace(defaultOut));
        Assert.False(defaultOut.StartsWith(UiTestEnvironment.RepoRoot, StringComparison.OrdinalIgnoreCase), "default output: " + defaultOut);
        await modal.Locator("input[name=portableMode][value=definitions]").CheckAsync();
        var outDir = Path.Combine(s.Root, "exports", "ui-portable");
        await modal.Locator("#portableOutDir").FillAsync(outDir);
        await Expect(modal.Locator("#portableZip")).ToBeCheckedAsync();

        await modal.Locator("#portableExport").ClickAsync();
        await Expect(modal.Locator(".portable-note.is-ok")).ToBeVisibleAsync(new() { Timeout = 120_000 });
        await Expect(modal.Locator(".portable-note.is-ok")).ToContainTextAsync(outDir);

        Assert.True(File.Exists(Path.Combine(outDir, "run.cmd")));
        Assert.True(File.Exists(Path.Combine(outDir, "portable.json")));
        Assert.True(File.Exists(Path.Combine(outDir, "pipelines", "Sample", "pr-to-security-chain-sample.pipeline.json")));
        foreach (var key in keys)
        {
            Assert.True(File.Exists(Path.Combine(outDir, "profiles", key.Replace('/', Path.DirectorySeparatorChar) + ".decision.json")), "missing profile " + key);
        }

        Assert.False(Directory.Exists(Path.Combine(outDir, "bin")), "definitions only must not bundle the runtime");

        // The zip downloads from the dialog. (The "show folder" button opens Explorer and is not clicked.)
        var download = await s.Page.RunAndWaitForDownloadAsync(() => modal.Locator("#portableDownload").ClickAsync());
        Assert.True(new FileInfo((await download.PathAsync())!).Length > 0);

        await modal.Locator("#portableCloseBtn").ClickAsync();
        await Expect(modal).ToHaveClassAsync(new Regex("\\bhidden\\b"));
        Assert.False(await PipelineDirtyAsync(s), "exporting must not change the pipeline");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task UnsavedEdits_AreFlagged_AndANeverSavedPipelineCannotBeExported()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, ChainSample);

        await s.Page.Locator(".pipe-more > summary").ClickAsync();
        await s.Page.Locator("#pipelineMetaMenu > summary").ClickAsync();
        await s.Page.Locator("#pipelineDescInput").FillAsync("unsaved edit before export");
        Assert.True(await PipelineDirtyAsync(s));

        // The ••• menu is still open from Details, and export lives in it too.
        await s.Page.Locator("#pipelinePortableBtn").ClickAsync();
        var modal = s.Page.Locator("#pipelinePortableModal");
        await Expect(modal.Locator(".portable-note.is-warn")).ToHaveTextAsync(await T(s, "pipe.portableDirtyWarn"));
        await Expect(modal.Locator("#portableExport")).ToBeEnabledAsync(new() { Timeout = 30_000 });
        await s.Page.Keyboard.PressAsync("Escape");
        await Expect(modal).ToHaveClassAsync(new Regex("\\bhidden\\b"));
        Assert.True(await PipelineDirtyAsync(s), "closing the dialog keeps the draft");

        // A pipeline that was never saved has nothing on disk to export.
        await s.Page.Locator("#pipelineTreeHead button[onclick^='newPipelineFromSidebar']").First.ClickAsync();
        if (await s.Page.Locator("#confirmModal").IsVisibleAsync())
        {
            await s.Page.Locator("#confirmModalAltBtn").ClickAsync();
        }

        await s.Page.WaitForFunctionAsync("k => window.kitPipeline.state.currentKey !== k", ChainSample);
        await Expect(s.Page.Locator("#pipelinePortableBtn")).ToBeDisabledAsync();
        Assert.Equal(await T(s, "pipe.portableNeedSave"), await s.Page.Locator("#pipelinePortableBtn").GetAttributeAsync("title"));
        await s.AssertNoProblemsAsync();
    }
}
