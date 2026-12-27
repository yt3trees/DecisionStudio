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
        await s.Page.OpenIntegrationMenuAsync();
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
        await Expect(s.Page.Locator(".pipe-connector-form").Last).ToContainTextAsync("Webhook URL");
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
        await Expect(s.Page.Locator("#pipeConnectorForm")).ToContainTextAsync("*");
        Assert.Equal("connector", JsonNode.Parse(await PipelineAsync(s))!["input"]!["sourceType"]!.GetValue<string>());

        await s.Page.OpenIntegrationMenuAsync();
        await s.Page.Locator("#connectorsNavBtn").ClickAsync();
        await s.Page.Locator("#confirmModalAltBtn").ClickAsync();
        await Card(s, "excel").Locator("[data-add=input]").ClickAsync();
        await s.Page.Locator($"#connectorPickList [data-key='{SampleKey}']").ClickAsync();
        await Expect(s.Page.Locator("#pipeConnectorForm input").First).ToHaveValueAsync("samples/bug-triage-excel/inbox/bug-reports.xlsx");
        await s.AssertNoProblemsAsync();
    }

    private static async Task<JsonNode> OutputSettingsAsync(AppSession s) =>
        JsonNode.Parse(await PipelineAsync(s))!["postActions"]!.AsArray().Last()!["connector"]!["settings"]!;

    private static ILocator Form(AppSession s) => s.Page.Locator(".cf-root[data-side=output]").Last;

    /// <summary>A new pipeline that reads the given workbook, with an output of the given connector selected.</summary>
    private static async Task AddOutputAsync(AppSession s, string connector)
    {
        await s.Page.OpenIntegrationMenuAsync();
        await s.Page.Locator("#connectorsNavBtn").ClickAsync();
        if (await s.Page.Locator("#confirmModalAltBtn").IsVisibleAsync()) await s.Page.Locator("#confirmModalAltBtn").ClickAsync();
        await Card(s, connector).Locator("[data-add=output]").ClickAsync();
        await s.Page.Locator($"#connectorPickList [data-key='{SampleKey}']").ClickAsync();
        await Expect(Form(s)).ToBeVisibleAsync();
    }

    private static void WriteBook(AppSession s, string relative)
    {
        var path = Path.Combine(s.Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Decision.Core.Engine.SimpleXlsxExporter.ExportTable("List", ["Title of the report", "", ""],
            [["", "", ""], ["ID", "Subject", "Result"], ["A-1", "Broken", "old"]]));
    }

    [UiFact]
    public async Task ExcelForm_PicksHeaderColumnsAndDestinationWithoutTypingTemplates()
    {
        await using var s = await AppSession.StartAsync(fixture);
        WriteBook(s, "samples/bug-triage-excel/inbox/bug-reports.xlsx");
        await OpenScreenAsync(s);
        await AddOutputAsync(s, "excel");
        var form = Form(s);
        await Expect(form.Locator(".cf-linked")).ToBeVisibleAsync();
        Assert.Contains("= {{_routeLabel}}", (await OutputSettingsAsync(s))["columns"]!.GetValue<string>());

        // The sheet of the saved settings is not in this workbook. Choosing another finds the headings under the title.
        await s.EvalAsync<object?>("(selectPipelineNode('step', 'input'), null)");
        var input = s.Page.Locator("#pipeConnectorForm");
        await input.Locator("[data-cf-sheet]").SelectOptionAsync("List");
        await Expect(input.Locator("tr.is-header")).ToContainTextAsync("Subject");
        var output = await OutputSettingsAsync(s); // follows the input
        Assert.Equal("List", output["sheet"]!.GetValue<string>());
        Assert.Equal(3, output["headerRow"]!.GetValue<int>());

        await input.Locator("[data-cf-header='1']").ClickAsync();
        await Expect(input.Locator("tr.is-header")).ToContainTextAsync("Title of the report");
        Assert.Null((await OutputSettingsAsync(s))["headerRow"]);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ExcelForm_EditsColumnsAsRows()
    {
        await using var s = await AppSession.StartAsync(fixture);
        WriteBook(s, "samples/bug-triage-excel/inbox/bug-reports.xlsx");
        await OpenScreenAsync(s);
        await AddOutputAsync(s, "excel");
        var form = Form(s);

        await form.Locator("[data-cf-act=addCol]").ClickAsync();
        await form.Locator("[data-cf-col='1']").FillAsync("Area");
        await form.Locator("[data-cf-value=c1]").SelectOptionAsync("{{_answer.area}}");
        await Expect(form.Locator("[data-cf-col='1']")).ToHaveValueAsync("Area");
        Assert.EndsWith("\nArea = {{_answer.area}}", (await OutputSettingsAsync(s))["columns"]!.GetValue<string>());

        await form.Locator("[data-cf-value=c1]").SelectOptionAsync("custom");
        await form.Locator("[data-cf-text=c1]").FillAsync("AI: ");
        await form.Locator("[data-cf-insert=c1]").SelectOptionAsync("{{_routeLabel}}");
        Assert.EndsWith("\nArea = AI: {{_routeLabel}}", (await OutputSettingsAsync(s))["columns"]!.GetValue<string>());
        await Expect(form.Locator(".cf-preview thead")).ToContainTextAsync("Area");

        await form.Locator("[data-cf-remove='0']").ClickAsync();
        Assert.Equal("Area = AI: {{_routeLabel}}", (await OutputSettingsAsync(s))["columns"]!.GetValue<string>());

        await form.Locator("[data-cf-radio=save][value=fixed]").CheckAsync();
        Assert.StartsWith("samples/bug-triage-excel/inbox/bug-reports_", (await OutputSettingsAsync(s))["outputPath"]!.GetValue<string>());
        await form.Locator("[data-cf-radio=save][value=overwrite]").CheckAsync();
        var set = await OutputSettingsAsync(s);
        Assert.True(set["overwriteSource"]!.GetValue<bool>());
        Assert.Null(set["outputPath"]);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task OtherForms_ShowOnlyWhatTheChoiceNeeds()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await OpenScreenAsync(s);
        await AddOutputAsync(s, "github");
        var form = Form(s);
        await Expect(form.Locator("[data-cf-value=number]")).ToBeVisibleAsync();
        await Expect(form.Locator("[data-cf-set=title]")).ToHaveCountAsync(0);
        await form.Locator("[data-cf-set=action]").SelectOptionAsync("create-issue");
        await Expect(form.Locator("[data-cf-set=title]")).ToBeVisibleAsync();
        await Expect(form.Locator("[data-cf-value=number]")).ToHaveCountAsync(0);
        await form.Locator("[data-cf-set=repository]").FillAsync("https://github.com/owner/name/issues/3");
        await form.Locator("[data-cf-set=repository]").BlurAsync();
        await Expect(form.Locator("[data-cf-set=repository]")).ToHaveValueAsync("owner/name");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task SqlServerForm_ListsTheNamesOfTheStatement()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await OpenScreenAsync(s);
        await AddOutputAsync(s, "sqlserver");
        var form = Form(s);
        await form.Locator("[data-cf-set=statement]").FillAsync("UPDATE T SET Result = @result, Score = @score, At = @@DBTS WHERE Mail = 'a@b'");
        await form.Locator("[data-cf-set=statement]").BlurAsync();
        await Expect(form.Locator("code.cf-map-name")).ToHaveTextAsync(["@result", "@score"]);
        await Expect(form.Locator("[data-cf-value='p.result']")).ToHaveValueAsync("{{_routeLabel}}");
        await form.Locator("[data-cf-value='p.score']").SelectOptionAsync("{{_primaryProbability}}");
        Assert.Equal("result = {{_routeLabel}}\nscore = {{_primaryProbability}}", (await OutputSettingsAsync(s))["parameters"]!.GetValue<string>());
        await s.AssertNoProblemsAsync();
    }
}
