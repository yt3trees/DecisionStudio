using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>The Connectors screen lists what can be used and adds it to a pipeline as an unsaved change.</summary>
[Collection(UiCollection.Name)]
public sealed class ConnectorsScreenTests(BrowserFixture fixture)
{
    private const string SampleKey = "Sample/excel/excel-connector-sample";
    private const string TargetKey = "Sample/log-triage-sample";

    private static ILocator Card(AppSession s, string id) => s.Page.Locator($".con-card[data-connector={id}]");

    private static async Task OpenScreenAsync(AppSession s)
    {
        await s.OpenAsync();
        await s.Page.Locator("#connectorsNavBtn").ClickAsync();
        await Expect(Card(s, "excel")).ToBeVisibleAsync();
    }

    private static Task<string> PipelineAsync(AppSession s) => s.EvalAsync<string>("JSON.stringify(window.chatPipelineBridge.getContext().pipeline)");

    [UiFact]
    public async Task Screen_ListsConnectorsUsageAndBrokenOnes()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var broken = Path.Combine(s.Root, "connectors", "broken");
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "connector.json"), """{ "id": "other", "name": "<img src=x>" }""");
        await OpenScreenAsync(s);

        await Expect(s.Page.Locator(".con-card")).ToHaveCountAsync(7);
        await Expect(Card(s, "slack").Locator("[data-add]")).ToHaveCountAsync(1);
        await Expect(s.Page.Locator(".con-problem")).ToContainTextAsync("broken");
        Assert.Contains("cannot load: broken", await s.EvalAsync<string>("editorContext().connectorContext"));

        await s.Page.Locator(".con-problem [data-act=fix]").ClickAsync();
        await Expect(s.Page.Locator("#chatInput")).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("broken"));
        await s.EvalAsync<object?>("(toggleChat(false), null)");

        await Card(s, "excel").Locator("summary").First.ClickAsync();
        await Card(s, "excel").Locator($"[data-open-pipeline='{SampleKey}']").ClickAsync();
        await Expect(s.Page.Locator("#pipelineWorkspace")).ToBeVisibleAsync();
        await s.Page.GoBackAsync();
        await Expect(s.Page.Locator("#connectorsWorkspace")).ToBeVisibleAsync();
        await s.Page.ReloadAsync();
        await s.WaitForAppReadyAsync();
        await Expect(Card(s, "teams")).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task Add_PutsTheConnectorIntoTheEditorWithoutSaving()
    {
        await using var s = await AppSession.StartAsync(fixture);
        var file = Path.Combine(s.PipelinesDir, TargetKey + ".pipeline.json");
        var before = File.ReadAllText(file);
        await OpenScreenAsync(s);

        await Card(s, "slack").Locator("[data-add=output]").ClickAsync();
        await s.Page.Locator("#connectorPickSearch").FillAsync("log-triage");
        await s.Page.Locator($"#connectorPickList [data-key='{TargetKey}']").ClickAsync();
        await Expect(s.Page.Locator("#pipelineWorkspace")).ToBeVisibleAsync();
        await Expect(s.Page.Locator(".pipe-connector-form").Last).ToContainTextAsync("webhookUrl");
        var added = JsonNode.Parse(await PipelineAsync(s))!["postActions"]!.AsArray().Last()!;
        Assert.Equal("slack", added["connector"]!["id"]!.GetValue<string>());
        Assert.Equal("complete", added["trigger"]!.GetValue<string>());
        Assert.True(added["requireConfirmation"]!.GetValue<bool>());
        Assert.Equal(before, File.ReadAllText(file));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task UseAsInput_StartsANewPipeline_AndKeepsExistingSettings()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await OpenScreenAsync(s);
        await Card(s, "excel").Locator("[data-add=input]").ClickAsync();
        await s.Page.Locator("#connectorPickNew").ClickAsync();
        await Expect(s.Page.Locator("#pipeConnectorForm")).ToContainTextAsync("headerRow");
        Assert.Equal("connector", JsonNode.Parse(await PipelineAsync(s))!["input"]!["sourceType"]!.GetValue<string>());

        await s.Page.Locator("#connectorsNavBtn").ClickAsync();
        await s.Page.Locator("#confirmModalAltBtn").ClickAsync();
        await Card(s, "excel").Locator("[data-add=input]").ClickAsync();
        await s.Page.Locator($"#connectorPickList [data-key='{SampleKey}']").ClickAsync();
        await Expect(s.Page.Locator("#pipeConnectorForm input").First).ToHaveValueAsync("samples/bug-triage-excel/inbox/bug-reports.xlsx");
        await s.AssertNoProblemsAsync();
    }
}
