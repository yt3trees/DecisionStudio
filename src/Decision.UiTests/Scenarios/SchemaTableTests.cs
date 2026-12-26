using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>STEP 5: the fields of the input are edited in a table, without touching JSON.</summary>
[Collection(UiCollection.Name)]
public sealed class SchemaTableTests(BrowserFixture fixture)
{
    private const string Key = "Sample/finance/expense-claim-check-ja";
    private const string Schema = "state.doc.profile.inputSchema";

    private static Task ShotAsync(AppSession s, string name) =>
        Environment.GetEnvironmentVariable("DECISION_UI_SHOTS") is { Length: > 0 } dir
            ? s.Page.ScreenshotAsync(new() { Path = Path.Combine(dir, name + ".png") })
            : Task.CompletedTask;

    private static ILocator Cell(AppSession s, string field, params string[] path) =>
        s.Page.Locator($"#inputContractEditor tr[data-schema-path='{System.Text.Json.JsonSerializer.Serialize(path)}'] [data-schema={field}]");

    private async Task<AppSession> OpenAsync()
    {
        var s = await AppSession.StartAsync(fixture, viewportWidth: 1440, viewportHeight: 1000);
        await s.OpenAsync();
        await s.SelectProfileAsync(Key);
        await s.SwitchTabAsync("editor");
        await s.ShowEditorStepAsync(5);
        return s;
    }

    [UiFact]
    public async Task Description_IsEditedInTheTable_AndNothingElseChanges()
    {
        await using var s = await OpenAsync();
        var before = JsonNode.Parse(await s.EvalAsync<string>($"JSON.stringify({Schema})"))!;
        var description = Cell(s, "description", "checks", "overLimit");
        await Expect(description).ToHaveValueAsync("区分ごとの上限額を超えている");
        await Expect(Cell(s, "null", "checks", "overLimit")).ToBeCheckedAsync();
        await Expect(Cell(s, "required", "checks", "overLimit")).ToBeCheckedAsync();
        await ShotAsync(s, "schema-table");

        await description.FillAsync("上限額を超えている");
        await Expect(description).ToBeFocusedAsync();
        await s.Page.Locator("#saveProfileBtn").ClickAsync();
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeHiddenAsync();
        before["properties"]!["checks"]!["properties"]!["overLimit"]!["description"] = "上限額を超えている";
        Assert.Equal(before.ToJsonString(), await s.EvalAsync<string>(
            $"fetch('/api/profiles/{Key}').then(r => r.json()).then(d => JSON.stringify((d.document || d).profile.inputSchema))") is { } saved
            ? JsonNode.Parse(saved)!.ToJsonString() : null);

        // The JSON view shows the same schema, and text that does not parse keeps the table away.
        await s.Page.Locator("[data-schema-view=json]").ClickAsync();
        await Expect(s.Page.Locator("#inputSchemaText")).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("\"上限額を超えている\""));
        await s.Page.Locator("#inputSchemaText").FillAsync("{");
        await s.EvalAsync<bool>("(renderInputContractEditor(true), true)");
        await Expect(s.Page.Locator("[data-schema-view=table]")).ToBeDisabledAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task Fields_AreAddedRenamedRetypedAndRemoved()
    {
        await using var s = await OpenAsync();
        var page = s.Page;
        await Cell(s, "add", "checks").ClickAsync();
        var name = Cell(s, "name", "checks", "field1");
        await Expect(name).ToBeFocusedAsync();
        // Renaming and going straight to the description keeps the typing in the right field.
        await name.FillAsync("night");
        await Cell(s, "description", "checks", "field1").ClickAsync();
        await page.Keyboard.TypeAsync("深夜の利用");
        await Cell(s, "type", "checks", "night").SelectOptionAsync("boolean");
        await Expect(Cell(s, "type", "checks", "night")).ToBeFocusedAsync();
        await Cell(s, "null", "checks", "night").CheckAsync();
        await Cell(s, "required", "checks", "night").CheckAsync();
        Assert.Equal("""{"type":["boolean","null"],"description":"深夜の利用"}""", await s.EvalAsync<string>(
            $"(n => JSON.stringify({{ type: n.type, description: n.description }}))({Schema}.properties.checks.properties.night)"));
        Assert.True(await s.EvalAsync<bool>($"{Schema}.properties.checks.required.includes('night')"));

        // A name that is taken goes back to what it was.
        await Cell(s, "name", "checks", "night").FillAsync("overLimit");
        await page.Keyboard.PressAsync("Enter");
        await Expect(Cell(s, "name", "checks", "night")).ToHaveValueAsync("night");

        // Dropping the fields inside a group is asked first. Cancel leaves the type as it was.
        await Cell(s, "type", "checks").SelectOptionAsync("string");
        await Expect(page.Locator("#confirmModal")).ToBeVisibleAsync();
        await page.Keyboard.PressAsync("Escape");
        await Expect(Cell(s, "type", "checks")).ToHaveValueAsync("object");
        Assert.True(await s.EvalAsync<bool>($"!!{Schema}.properties.checks.properties.overLimit"));

        await Cell(s, "remove", "checks", "night").ClickAsync();
        await Expect(Cell(s, "name", "checks", "night")).ToHaveCountAsync(0);
        Assert.False(await s.EvalAsync<bool>($"{Schema}.properties.checks.required.includes('night')"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task AiProposal_PointsAtTheRow()
    {
        await using var s = await OpenAsync();
        Assert.Equal("[\"checks\",\"overLimit\"]", await s.EvalAsync<string>(
            "chatChangeTarget('profile', ['profile','inputSchema','properties','checks','properties','overLimit','description'])?.dataset.schemaPath"));
    }
}
