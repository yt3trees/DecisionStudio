using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>Profile editor STEP 4 (escalation to another model) and STEP 5 (input format, input schema, failures).</summary>
[Collection(UiCollection.Name)]
public sealed class ProfileAgentStepsTests(BrowserFixture fixture)
{
    private const string GateKey = "Sample/security/agent-safety-gate";
    private const string InvoiceKey = "Sample/finance/invoice-risk-check-ja";

    private static string ProfileFile(AppSession s, string key) => Path.Combine(s.ProfilesDir, key.Replace('/', Path.DirectorySeparatorChar) + ".decision.json");

    private static JsonNode ReadProfile(AppSession s, string key) => JsonNode.Parse(File.ReadAllText(ProfileFile(s, key)))!;

    private static Task<string> T(AppSession s, string key, string paramsJson = "{}") =>
        s.EvalAsync<string>($"t('{key}', {paramsJson})");

    private static async Task SaveAsync(AppSession s)
    {
        await s.Page.Locator("#saveProfileBtn").ClickAsync();
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeHiddenAsync();
    }

    /// <summary>The leaves of a condition: the condition itself, or the terms of its any/all group.</summary>
    private static IEnumerable<JsonNode> Leaves(JsonNode condition) =>
        condition["any"] is JsonArray any ? any.Select(x => x!)
        : condition["all"] is JsonArray all ? all.Select(x => x!)
        : [condition];

    [UiFact]
    public async Task Escalation_EnableEditSaveReloadAndDisable()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(GateKey);
        await s.SwitchTabAsync("editor");
        await s.ShowEditorStepAsync(4);
        var toggle = s.Page.Locator("#escalationEnabled");
        var editor = s.Page.Locator("#escalationEditor");
        await Expect(toggle).Not.ToBeCheckedAsync();
        await Expect(editor).ToBeEmptyAsync();

        // Turning it on fills a default condition: confidence below 0.8 on the routed questions.
        await toggle.CheckAsync();
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeVisibleAsync();
        await Expect(editor.Locator("input[type=number]").First).ToHaveValueAsync("0.8");
        var condition = JsonNode.Parse(await s.EvalAsync<string>("JSON.stringify(state.doc.profile.escalation.condition)"))!;
        Assert.All(Leaves(condition), leaf =>
        {
            Assert.Equal("confidence", leaf["field"]!.GetValue<string>());
            Assert.Equal("lt", leaf["operator"]!.GetValue<string>());
        });

        // Without a model (or with the profile's own model) the second answer would be the same.
        await Expect(editor.Locator(".route-card-warning")).ToContainTextAsync(await T(s, "step4.sameModel"));
        var modelInput = editor.Locator("input[data-pick-list=modelSuggestions]");
        await modelInput.FillAsync("jev-latest");
        // The warning follows the model as it is typed, and the field keeps focus.
        await Expect(editor.Locator(".route-card-warning")).ToHaveCountAsync(0);
        await Expect(modelInput).ToBeFocusedAsync();
        await modelInput.FillAsync("");
        await Expect(editor.Locator(".route-card-warning")).ToContainTextAsync(await T(s, "step4.sameModel"));
        await modelInput.FillAsync("jev-latest");
        await editor.Locator("input:not([data-pick]):not([type=number])").First.FillAsync("迷ったときだけ再判定");
        var cutoff = editor.Locator("input[type=number]").First;
        await cutoff.FillAsync("0.7");
        await cutoff.PressAsync("Tab");
        await Expect(editor.Locator(".route-card-warning")).ToHaveCountAsync(0);

        await SaveAsync(s);
        var saved = ReadProfile(s, GateKey)["escalation"]!;
        Assert.Equal("jev-latest", saved["model"]!.GetValue<string>());
        Assert.Equal("迷ったときだけ再判定", saved["description"]!.GetValue<string>());
        Assert.Equal(0.7, Leaves(saved["condition"]!).First()["value"]!.GetValue<double>(), 3);

        await s.Page.ReloadAsync();
        await s.WaitForAppReadyAsync();
        await s.WaitForProfileAsync(GateKey);
        await s.SwitchTabAsync("editor");
        await s.ShowEditorStepAsync(4);
        await Expect(toggle).ToBeCheckedAsync();
        await Expect(editor.Locator("input[data-pick-list=modelSuggestions]")).ToHaveValueAsync("jev-latest");
        await Expect(editor.Locator(".route-card-warning")).ToHaveCountAsync(0);

        await toggle.UncheckAsync();
        await Expect(editor).ToBeEmptyAsync();
        await SaveAsync(s);
        Assert.Null(ReadProfile(s, GateKey)["escalation"]);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task InputSchema_WarnsAboutMissingAndUndeclaredPaths_GeneratesFromTheSample_AndSaves()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(InvoiceKey);
        await s.SwitchTabAsync("editor");
        await s.ShowEditorStepAsync(5);
        await s.Page.Locator("[data-schema-view=json]").ClickAsync();
        var schemaText = s.Page.Locator("#inputSchemaText");
        var warnings = s.Page.Locator("#inputContractWarnings");
        await Expect(schemaText).ToContainTextAsync("bankMatchesMaster");
        await Expect(warnings).Not.ToContainTextAsync("checks.bankMatchesMaster");

        // Broken JSON is reported and the profile keeps its schema.
        await schemaText.FillAsync("{ \"type\": ");
        await Expect(s.Page.Locator("#inputSchemaStatus")).ToContainTextAsync("⚠");
        Assert.True(await s.EvalAsync<bool>("!!state.doc.profile.inputSchema.properties.checks"));

        await schemaText.FillAsync("[]");
        await Expect(s.Page.Locator("#inputSchemaStatus")).ToContainTextAsync(await T(s, "step5.notObject"));

        // No schema while routes read checks.*: the editor says which paths need one.
        await schemaText.FillAsync("");
        Assert.False(await s.EvalAsync<bool>("'inputSchema' in state.doc.profile"));
        await Expect(warnings).ToContainTextAsync("checks.bankMatchesMaster");

        // A schema that does not declare what the routes read.
        await schemaText.FillAsync("{ \"type\": \"object\", \"properties\": { \"body\": { \"type\": \"string\", \"description\": \"kept\" } } }");
        await Expect(warnings).ToContainTextAsync(await T(s, "step5.undeclared", "{ path: 'checks.bankMatchesMaster' }"));

        // Taking the fields from the JSON test case declares every checks.* field and keeps what was written.
        await s.Page.Locator("#inputContractEditor button[onclick^='generateInputSchemaFromSample']").ClickAsync();
        Assert.Matches(@"\d", await s.Page.ToastAsync());
        Assert.Equal("kept", await s.EvalAsync<string>("state.doc.profile.inputSchema.properties.body.description"));
        Assert.True(await s.EvalAsync<bool>("!!state.doc.profile.inputSchema.properties.checks.properties.bankMatchesMaster"));
        await Expect(warnings).Not.ToContainTextAsync("checks.bankMatchesMaster");

        await s.Page.Locator("#saveProfileBtn").ClickAsync();
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeHiddenAsync();
        var saved = ReadProfile(s, InvoiceKey);
        Assert.Equal("json", saved["contextKind"]!.GetValue<string>());
        Assert.NotNull(saved["inputSchema"]!["properties"]!["checks"]!["properties"]!["bankMatchesMaster"]);

        // Switching the input to text flags that the schema is only checked for JSON input.
        await s.Page.Locator("#inputContractEditor select[onchange^='setProfileContextKind']").SelectOptionAsync("text");
        await Expect(warnings).ToContainTextAsync(await T(s, "step5.schemaNeedsJson"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task OnErrorAction_IsSetFromStep5_AndRemovedWhenCleared()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(GateKey);
        await s.SwitchTabAsync("editor");
        await s.ShowEditorStepAsync(5);
        var onError = s.Page.Locator("#inputContractEditor select[onchange^='setProfileOnErrorAction']");
        await onError.SelectOptionAsync("ask_human");
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeVisibleAsync();
        await SaveAsync(s);
        Assert.Equal("ask_human", ReadProfile(s, GateKey)["onErrorAction"]!.GetValue<string>());

        await onError.SelectOptionAsync("");
        await SaveAsync(s);
        Assert.Null(ReadProfile(s, GateKey)["onErrorAction"]);
        await s.AssertNoProblemsAsync();
    }
}
