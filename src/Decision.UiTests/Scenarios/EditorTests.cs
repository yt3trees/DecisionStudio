using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>Editing a profile: unsaved state, saving, leaving with changes, the JSON tab.</summary>
[Collection(UiCollection.Name)]
public sealed class EditorTests(BrowserFixture fixture)
{
    private const string Key = "Sample/security/agent-safety-gate";
    private const string OtherKey = "Sample/engineering/bug-triage";

    private static string ProfileFile(AppSession s, string key) => Path.Combine(s.ProfilesDir, key.Replace('/', Path.DirectorySeparatorChar) + ".decision.json");

    private static JsonNode ReadProfile(AppSession s, string key) => JsonNode.Parse(File.ReadAllText(ProfileFile(s, key)))!;

    [UiFact]
    public async Task EditName_ShowsUnsaved_SaveClearsIt_AndPersists()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(Key);
        await s.SwitchTabAsync("editor");
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeHiddenAsync();

        await s.Page.Locator("#editName").FillAsync("Renamed gate");
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#editorUnsavedBanner")).ToBeVisibleAsync();
        await Expect(s.Page.Locator("#profileTitle")).ToHaveTextAsync("Renamed gate");

        await s.Page.Locator("#saveProfileBtn").ClickAsync();
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeHiddenAsync();
        Assert.Equal("Renamed gate", ReadProfile(s, Key)["name"]!.GetValue<string>());
        await Expect(s.Page.TreeProfile(Key)).ToContainTextAsync("Renamed gate");

        await s.Page.ReloadAsync();
        await s.WaitForAppReadyAsync();
        await s.WaitForProfileAsync(Key);
        await Expect(s.Page.Locator("#profileTitle")).ToHaveTextAsync("Renamed gate");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task CtrlS_SavesFromTheEditor()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(Key);
        await s.SwitchTabAsync("editor");
        await s.Page.Locator("#editDescription").FillAsync("saved with the keyboard");
        await s.Page.Keyboard.PressAsync("Control+s");
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeHiddenAsync();
        Assert.Equal("saved with the keyboard", ReadProfile(s, Key)["description"]!.GetValue<string>());
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task LeavingWithUnsavedChanges_AsksFirst()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(Key);
        await s.SwitchTabAsync("editor");
        await s.Page.Locator("#editName").FillAsync("Draft name");

        // Cancel: stay on the edited profile with the draft intact.
        await s.Page.TreeProfile(OtherKey).ClickAsync();
        await s.Page.CancelConfirmAsync();
        Assert.Equal(Key, await s.EvalAsync<string>("state.doc.profileKey"));
        await Expect(s.Page.Locator("#editName")).ToHaveValueAsync("Draft name");
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeVisibleAsync();

        // Discard: move on, and the file keeps its original name.
        var original = ReadProfile(s, Key)["name"]!.GetValue<string>();
        await s.Page.TreeProfile(OtherKey).ClickAsync();
        await s.Page.ExpectModalOpenAsync("confirmModal");
        await s.Page.Locator("#confirmModalAltBtn").ClickAsync();
        await s.WaitForProfileAsync(OtherKey);
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeHiddenAsync();
        Assert.Equal(original, ReadProfile(s, Key)["name"]!.GetValue<string>());

        // Coming back shows the saved profile, not the discarded draft.
        await s.SelectProfileAsync(Key);
        await Expect(s.Page.Locator("#profileTitle")).ToHaveTextAsync(original);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task LeavingWithUnsavedChanges_SaveChoice_SavesThenMoves()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(Key);
        await s.SwitchTabAsync("editor");
        await s.Page.Locator("#editName").FillAsync("Saved on the way out");
        await s.Page.TreeProfile(OtherKey).ClickAsync();
        await s.Page.ExpectModalOpenAsync("confirmModal");
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        await s.WaitForProfileAsync(OtherKey);
        Assert.Equal("Saved on the way out", ReadProfile(s, Key)["name"]!.GetValue<string>());
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task RouteAgentAction_AndOnErrorAction_SurviveSaveAndReload()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(OtherKey);
        await s.SwitchTabAsync("editor");
        await s.ShowEditorStepAsync(3);

        var routeSelects = s.Page.Locator("#routesEditorList select[onchange^='updateRouteAgentAction']");
        var routeCount = await routeSelects.CountAsync();
        Assert.True(routeCount > 0);
        var actions = new[] { "stop", "ask_human", "proceed" };
        for (var i = 0; i < routeCount; i++)
        {
            await routeSelects.Nth(i).SelectOptionAsync(actions[i % actions.Length]);
        }

        var onError = s.Page.Locator("#inputContractEditor select[onchange^='setProfileOnErrorAction']");
        await s.ShowEditorStepAsync(5);
        await onError.SelectOptionAsync("ask_human");
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeVisibleAsync();

        // The JSON tab shows the same values, and going back keeps them.
        await s.SwitchTabAsync("json");
        var json = JsonNode.Parse(await s.Page.Locator("#profileRawJson").InputValueAsync())!;
        Assert.Equal("ask_human", json["onErrorAction"]!.GetValue<string>());
        Assert.Equal("stop", json["routes"]![0]!["agentAction"]!.GetValue<string>());
        await s.SwitchTabAsync("editor");
        await Expect(routeSelects.Nth(0)).ToHaveValueAsync("stop");

        await s.Page.Locator("#saveProfileBtn").ClickAsync();
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeHiddenAsync();
        var saved = ReadProfile(s, OtherKey);
        Assert.Equal("ask_human", saved["onErrorAction"]!.GetValue<string>());
        for (var i = 0; i < routeCount; i++)
        {
            Assert.Equal(actions[i % actions.Length], saved["routes"]![i]!["agentAction"]!.GetValue<string>());
        }

        await s.Page.ReloadAsync();
        await s.WaitForAppReadyAsync();
        await s.WaitForProfileAsync(OtherKey);
        await s.SwitchTabAsync("editor");
        await Expect(routeSelects.Nth(0)).ToHaveValueAsync("stop");
        await Expect(onError).ToHaveValueAsync("ask_human");

        // Clearing the choice removes the property instead of saving an empty string.
        await s.ShowEditorStepAsync(3);
        await routeSelects.Nth(0).SelectOptionAsync("");
        await s.Page.Locator("#saveProfileBtn").ClickAsync();
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeHiddenAsync();
        Assert.Null(ReadProfile(s, OtherKey)["routes"]![0]!["agentAction"]);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task JsonTab_InvalidJsonIsRejected_ValidJsonIsAppliedAfterReview()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(Key);
        await s.SwitchTabAsync("json");
        var raw = s.Page.Locator("#profileRawJson");
        var original = await raw.InputValueAsync();

        await raw.FillAsync("{ \"questions\": [ ");
        await Expect(s.Page.Locator("#profileJsonStatus")).ToHaveClassAsync(new Regex("is-invalid"));
        await Expect(s.Page.Locator("#applyProfileJsonBtn")).ToBeDisabledAsync();
        Assert.False(await s.EvalAsync<bool>("state.dirty"));

        await raw.FillAsync("{ \"name\": \"no questions\" }");
        await Expect(s.Page.Locator("#profileJsonStatus")).ToHaveClassAsync(new Regex("is-invalid"));

        var node = JsonNode.Parse(original)!;
        node["description"] = "edited in the JSON tab";
        await raw.FillAsync(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        await Expect(s.Page.Locator("#profileJsonStatus")).ToHaveClassAsync(new Regex("is-valid"));
        await s.Page.Locator("#applyProfileJsonBtn").ClickAsync();
        await s.Page.ExpectModalOpenAsync("confirmModal");
        await Expect(s.Page.Locator("#confirmModalMessage .json-diff")).ToContainTextAsync("edited in the JSON tab");
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        await Expect(s.Page.Locator("#profileDesc")).ToHaveTextAsync("edited in the JSON tab");
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeVisibleAsync();
        await s.SwitchTabAsync("editor");
        await Expect(s.Page.Locator("#editDescription")).ToHaveValueAsync("edited in the JSON tab");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task JsonTab_InvalidDraftDoesNotStickToTheNextProfile()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(Key);
        await s.SwitchTabAsync("json");
        await s.Page.Locator("#profileRawJson").FillAsync("{ broken");
        await Expect(s.Page.Locator("#applyProfileJsonBtn")).ToBeDisabledAsync();

        await s.SelectProfileAsync(OtherKey);
        await s.SwitchTabAsync("json");
        var text = await s.Page.Locator("#profileRawJson").InputValueAsync();
        Assert.Contains("\"bug-triage\"", text);
        await Expect(s.Page.Locator("#profileJsonStatus")).Not.ToHaveClassAsync(new Regex("is-invalid"));
        await Expect(s.Page.Locator("#applyProfileJsonBtn")).ToBeEnabledAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task QuestionsAndRoutes_AddAndRemove_KeepTheFlowConsistent()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(Key);
        await s.SwitchTabAsync("editor");
        await s.ShowEditorStepAsync(2);
        var questionsBefore = await s.EvalAsync<int>("state.doc.profile.questions.length");
        var routesBefore = await s.EvalAsync<int>("state.doc.profile.routes.length");

        foreach (var kind in new[] { "boolean", "choice", "score" })
        {
            await s.Page.Locator($"button[onclick=\"addQuestion('{kind}')\"]").ClickAsync();
        }

        Assert.Equal(questionsBefore + 3, await s.EvalAsync<int>("state.doc.profile.questions.length"));
        await s.ShowEditorStepAsync(3);
        await s.Page.Locator("button[onclick^='addRoute']").First.ClickAsync();
        Assert.Equal(routesBefore + 1, await s.EvalAsync<int>("state.doc.profile.routes.length"));
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeVisibleAsync();

        // The flow diagram must keep rendering with the new, still empty items.
        await Expect(s.Page.Locator("#flowSvg [data-node]").First).ToBeVisibleAsync();
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task RenamingAQuestion_FollowsEscalation_AndNeverMergesWithAnotherQuestionMidTyping()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(Key);
        await s.SwitchTabAsync("editor");
        await s.ShowEditorStepAsync(2);
        await s.EvalAsync<bool>(@"(() => {
            state.doc.profile.escalation = { model: 'jev-latest', condition: { any: [
                { question: 'riskLevel', field: 'confidence', operator: 'lt', value: 0.8 },
                { question: 'isDestructive', field: 'confidence', operator: 'lt', value: 0.8 } ] } };
            renderEscalationEditor();
            return true; })()");

        var name = s.Page.Locator("#q-card-2 input[oninput^='updateQuestionName']");
        // One input event that lands exactly on another question's name, then more typing.
        await name.FillAsync("isDestructive");
        await name.PressSequentiallyAsync("2");
        Assert.Equal("isDestructive2", await s.EvalAsync<string>("state.doc.profile.questions[2].name"));
        Assert.Equal("isDestructive2", await s.EvalAsync<string>("state.doc.profile.escalation.condition.any[0].question"));
        Assert.Equal("isDestructive", await s.EvalAsync<string>("state.doc.profile.escalation.condition.any[1].question"));
        Assert.Equal("isDestructive", await s.EvalAsync<string>("state.doc.profile.primaryQuestion"));
        Assert.Equal("isDestructive2", await s.Page.Locator("#escalationEditor select.mono").First.InputValueAsync());

        // A fresh edit session after blur renames again from the current name.
        await s.ShowEditorStepAsync(1);
        await s.Page.Locator("#editName").FocusAsync();
        await s.ShowEditorStepAsync(2);
        await name.FillAsync("severity");
        Assert.Equal("severity", await s.EvalAsync<string>("state.doc.profile.escalation.condition.any[0].question"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task EscalationOnAnUnknownQuestion_IsShownWithAWarning_NotAsTheFirstQuestion()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(Key);
        await s.SwitchTabAsync("editor");
        await s.EvalAsync<bool>(@"(() => {
            state.doc.profile.escalation = { model: 'jev-latest', condition: { question: 'ghost', field: 'confidence', operator: 'lt', value: 0.8 } };
            renderEscalationEditor();
            return true; })()");
        await Expect(s.Page.Locator("#escalationEditor select.mono").First).ToHaveValueAsync("ghost");
        await Expect(s.Page.Locator("#escalationEditor .route-card-warning").First).ToContainTextAsync("ghost");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task JsonTab_ShowsEditsMadeElsewhere_AndKeepsAnUnappliedDraft()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(Key);
        await s.SwitchTabAsync("editor");
        await s.ShowEditorStepAsync(2);
        await s.Page.Locator("#q-card-0 textarea[oninput^='updateProfileNote']").FillAsync("memo from the editor");
        await s.SwitchTabAsync("json");
        var raw = s.Page.Locator("#profileRawJson");
        Assert.Contains("memo from the editor", await raw.InputValueAsync());

        // Applying other JSON edits must not revert the memo.
        var node = JsonNode.Parse(await raw.InputValueAsync())!;
        node["description"] = "draft text";
        await raw.FillAsync(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        // A background edit while a draft is pending does not clobber the draft.
        await s.EvalAsync<bool>("(() => { state.doc.profile.name = 'Changed'; markDirty(true); return true; })()");
        Assert.Contains("draft text", await raw.InputValueAsync());
        await s.Page.Locator("#applyProfileJsonBtn").ClickAsync();
        await s.Page.ExpectModalOpenAsync("confirmModal");
        await s.Page.Locator("#confirmModalOkBtn").ClickAsync();
        Assert.Equal("memo from the editor", await s.EvalAsync<string>("state.doc.profile.questions[0].note"));
        Assert.Equal("draft text", await s.EvalAsync<string>("state.doc.profile.description"));

        // Without a draft the tab follows later edits (no stale text).
        await s.SwitchTabAsync("editor");
        await s.Page.Locator("#q-card-0 textarea[oninput^='updateProfileNote']").FillAsync("second memo");
        await s.SwitchTabAsync("json");
        Assert.Contains("second memo", await raw.InputValueAsync());
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task InvalidInputSchemaText_IsKeptVisible_AndBlocksSaving()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(Key);
        await s.SwitchTabAsync("editor");
        await s.ShowEditorStepAsync(5);
        var original = ReadProfile(s, Key)["name"]!.GetValue<string>();
        await s.EvalAsync<bool>("(() => { setProfileContextKind('json'); return true; })()");
        var schema = s.Page.Locator("#inputSchemaText");
        await schema.FillAsync("{ \"type\": ");
        await Expect(s.Page.Locator("#inputSchemaStatus")).ToContainTextAsync("JSON");

        // Re-rendering while the box is not focused keeps the draft and its warning.
        await s.ShowEditorStepAsync(1);
        await s.Page.Locator("#editName").FillAsync("Edited while schema is broken");
        await s.EvalAsync<bool>("(() => { renderRoutesEditor(); return true; })()");
        await Expect(schema).ToHaveValueAsync("{ \"type\": ");
        await Expect(s.Page.Locator("#inputSchemaStatus")).ToContainTextAsync("JSON");

        await s.Page.Locator("#saveProfileBtn").ClickAsync();
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeVisibleAsync();
        Assert.Equal(original, ReadProfile(s, Key)["name"]!.GetValue<string>());

        await s.ShowEditorStepAsync(5);
        await schema.FillAsync("{ \"type\": \"object\", \"properties\": {} }");
        await s.Page.Locator("#saveProfileBtn").ClickAsync();
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeHiddenAsync();
        Assert.Equal("Edited while schema is broken", ReadProfile(s, Key)["name"]!.GetValue<string>());
        Assert.Equal("object", ReadProfile(s, Key)["inputSchema"]!["type"]!.GetValue<string>());
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task EditingARouteInputPath_RefreshesTheStep5Warnings()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.SelectProfileAsync(Key);
        await s.SwitchTabAsync("editor");
        await s.ShowEditorStepAsync(3);
        await s.EvalAsync<bool>(@"(() => {
            const p = state.doc.profile;
            p.contextKind = 'json';
            p.inputSchema = { type: 'object', properties: { checks: { type: 'object', properties: { ok: { type: 'boolean' } } } } };
            p.routes[0].condition = { input: 'checks.ok', operator: 'eq', stringValue: 'true' };
            renderRoutesEditor();
            return true; })()");
        var warnings = s.Page.Locator("#inputContractWarnings");
        await Expect(warnings).Not.ToContainTextAsync("checks.nope");
        await s.Page.Locator("#r-card-0 input[oninput*=\"'input'\"]").FillAsync("checks.nope");
        await Expect(warnings).ToContainTextAsync("checks.nope");
        await s.AssertNoProblemsAsync();
    }
}
