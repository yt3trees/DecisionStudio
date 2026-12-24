using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>STEP 2 "LLM structured extraction" (preprocess.llm). Mock mode only: the engine is never started.</summary>
[Collection(UiCollection.Name)]
public sealed class PipelinePreprocessLlmTests(BrowserFixture fixture)
{
    private const string Key = "Sample/ai/llm-preprocess-extract-sample";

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

    private static async Task RunPreprocessPreviewAsync(AppSession s)
    {
        await s.Page.Locator("#pipeDrawer [data-subtab=preview]").ClickAsync();
        await s.Page.Locator("#pipeSubPanel-preview button[onclick^='runPipelinePreprocessOnly']").ClickAsync();
        await s.Page.WaitForFunctionAsync(
            "() => !document.getElementById('scriptConfirmModal').classList.contains('hidden') || window.kitPipeline.state.previewResult",
            null, new() { Timeout = 30_000 });
        if (await s.Page.Locator("#scriptConfirmModal").IsVisibleAsync())
        {
            await s.Page.Locator("#scriptConfirmRunBtn").ClickAsync();
        }

        await s.Page.WaitForFunctionAsync("() => window.kitPipeline.state.previewResult", null, new() { Timeout = 60_000 });
    }

    [UiFact]
    public async Task MockPreview_FillsTheExtractedFields_AsColumns()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, Key);
        await s.EvalAsync<object?>("(window.selectPipelineNode('step', 'preprocess'), null)");
        await s.Page.Locator(".pre-tabs [data-pre=llm]").ClickAsync();
        await Expect(s.Page.Locator("#pipePreLlmEnabled")).ToBeCheckedAsync();
        await Expect(s.Page.Locator("#pipePreLlmBox")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#pipePreLlmModel")).ToHaveValueAsync("haiku");

        await RunPreprocessPreviewAsync(s);
        Assert.True(await s.EvalAsync<bool>("window.kitPipeline.state.previewResult.success"),
            await s.EvalAsync<string>("JSON.stringify(window.kitPipeline.state.previewResult.errorMessage || window.kitPipeline.state.previewResult.logs || '')"));
        var columns = await s.EvalAsync<string[]>("window.kitPipeline.state.previewResult.columns");
        Assert.Contains("topic", columns);
        Assert.Contains("summary", columns);
        var summaries = await s.EvalAsync<string[]>("window.kitPipeline.state.previewResult.records.map(r => String(r.fields.summary ?? ''))");
        Assert.Equal(4, summaries.Length);
        Assert.All(summaries, v => Assert.Matches("^\\[mock\\] INQ-10\\d ", v));
        await Expect(s.Page.Locator("#pipePreviewTbody tr")).ToHaveCountAsync(4);
        await Expect(s.Page.Locator("#pipePreviewThead")).ToContainTextAsync("summary");
        Assert.False(await PipelineDirtyAsync(s), "a preview must not change the pipeline");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task Template_OffersExtractedFieldsBeforeAnyRun_AndListsTheOnesLeftOut()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, Key);
        await s.EvalAsync<object?>("(window.selectPipelineNode('step', 'preprocess'), null)");
        await s.Page.Locator(".pre-tabs [data-pre=llm]").ClickAsync();
        await Expect(s.Page.Locator("#pipePreLlmFields")).ToContainTextAsync("{{topic}}");

        await s.Page.Locator(".pre-tabs [data-pre=template]").ClickAsync();
        var unused = s.Page.Locator("#pipeTplUnused");
        var template = s.Page.Locator("#pipeContextTemplate");
        await Expect(unused).ToBeHiddenAsync();

        await template.FillAsync("{{ Topic }} {{content}}");
        await Expect(unused).ToContainTextAsync("{{summary}}");
        await Expect(unused).Not.ToContainTextAsync("{{topic}}");
        await s.Page.Locator("#pipeFieldChips .pipe-field-chip", new() { HasTextString = "{{summary}}" }).ClickAsync();
        await Expect(unused).Not.ToContainTextAsync("{{summary}}");

        // {{_json}} and a blank template both pass every field.
        await template.FillAsync("{{_json}}");
        await Expect(unused).ToBeHiddenAsync();
        await template.FillAsync("");
        await Expect(unused).ToBeHiddenAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task EditingTheExtraction_RejectsBadSchema_AndSavesTheSettings()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineViewAsync(s);
        await OpenPipelineAsync(s, Key);
        await s.EvalAsync<object?>("(window.selectPipelineNode('step', 'preprocess'), null)");
        await s.Page.Locator(".pre-tabs [data-pre=llm]").ClickAsync();
        // A narrow panel shows the prompt and the schema on separate tabs.
        var schemaTab = s.Page.Locator(".llm-tabs [data-llm=schema]");
        if (await schemaTab.IsVisibleAsync())
        {
            await schemaTab.ClickAsync();
        }

        var schemaBox = s.Page.Locator("#pipePreLlmOutputSchema");
        var original = await schemaBox.InputValueAsync();

        // A broken schema is flagged and the last valid schema is kept in the draft.
        await schemaBox.FillAsync("{ \"type\": \"object\", ");
        await Expect(s.Page.Locator("#pipePreLlmSchemaErr")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#pipePreLlmSchemaErr")).ToHaveTextAsync(await T(s, "pipe.chkBadPreLlmSchema"));
        Assert.True(await s.EvalAsync<bool>("!!window.kitPipeline.state.pipeline.preprocess.llm.outputSchema.properties.topic"));

        var schema = JsonNode.Parse(original)!.AsObject();
        schema["properties"]!.AsObject()["language"] = new JsonObject { ["type"] = "string" };
        await schemaBox.FillAsync(schema.ToJsonString());
        await Expect(s.Page.Locator("#pipePreLlmSchemaErr")).ToBeHiddenAsync();
        await s.Page.Locator("#pipePreLlmModel").FillAsync("sonnet");
        await s.Page.Locator("#pipePreLlmConcurrency").FillAsync("3");
        await s.Page.Locator("#pipePreLlmBox summary[data-i18n='pipe.preLlmAdvanced']").ClickAsync();
        await s.Page.Locator("#pipePreLlmOutputField").FillAsync("extracted");
        Assert.True(await PipelineDirtyAsync(s));

        await s.Page.Locator("#pipelineSaveBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !window.chatPipelineBridge.getContext().dirty");
        var llm = ReadPipeline(s, Key)["preprocess"]!["llm"]!;
        Assert.True(llm["enabled"]!.GetValue<bool>());
        Assert.Equal("sonnet", llm["model"]!.GetValue<string>());
        Assert.Equal(3, llm["concurrency"]!.GetValue<int>());
        Assert.Equal("extracted", llm["outputField"]!.GetValue<string>());
        Assert.NotNull(llm["outputSchema"]!["properties"]!["language"]);
        Assert.NotNull(llm["outputSchema"]!["properties"]!["topic"]);
        Assert.StartsWith("{", llm["mockOutput"]!.GetValue<string>());

        // Switching it off hides the settings but keeps them, so turning it back on restores them.
        await s.Page.Locator("#pipePreLlmEnabled").UncheckAsync();
        await Expect(s.Page.Locator("#pipePreLlmBox")).ToBeHiddenAsync();
        await s.Page.Locator("#pipelineSaveBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !window.chatPipelineBridge.getContext().dirty");
        llm = ReadPipeline(s, Key)["preprocess"]!["llm"]!;
        Assert.False(llm["enabled"]!.GetValue<bool>());
        Assert.Equal("sonnet", llm["model"]!.GetValue<string>());

        await s.Page.Locator("#pipePreLlmEnabled").CheckAsync();
        await Expect(s.Page.Locator("#pipePreLlmBox")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#pipePreLlmModel")).ToHaveValueAsync("sonnet");
        await s.AssertNoProblemsAsync();
    }
}
