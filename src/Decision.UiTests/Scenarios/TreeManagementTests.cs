using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>Folders and profiles in the sidebar tree: create, rename, duplicate, move, delete.</summary>
[Collection(UiCollection.Name)]
public sealed class TreeManagementTests(BrowserFixture fixture)
{
    private static string ProfileFile(AppSession s, string key) =>
        Path.Combine(s.ProfilesDir, key.Replace('/', Path.DirectorySeparatorChar) + ".decision.json");

    private static async Task CreateFolderAsync(AppSession s, string path)
    {
        await s.Page.Locator("#profileTreeHead button[onclick^='openCreateFolderModal']").ClickAsync();
        await s.Page.ExpectModalOpenAsync("folderModal");
        await s.Page.Locator("#folderModalInput").FillAsync(path);
        await s.Page.Locator("#folderModalSubmit").ClickAsync();
        await s.Page.ExpectModalClosedAsync("folderModal");
    }

    private static async Task CreateProfileAsync(AppSession s, string folder, string id, string name)
    {
        await s.Page.Locator("#profileTreeHead button[onclick^='openNewProfileModal']").ClickAsync();
        await s.Page.ExpectModalOpenAsync("newProfileModal");
        await Expect(s.Page.Locator("#newProfName")).ToBeFocusedAsync();
        await s.Page.Locator("#newProfFolderSelect").SelectOptionAsync(folder);
        await s.Page.Locator("#newProfName").FillAsync(name);
        await s.Page.Locator("#newProfId").FillAsync(id);
        await s.Page.Locator("#newProfileModal button[type=submit]").ClickAsync();
        await s.Page.ExpectModalClosedAsync("newProfileModal");
        await s.WaitForProfileAsync($"{folder}/{id}");
    }

    private static async Task HoverAndClickRowActionAsync(ILocator row, string onclickPrefix)
    {
        await row.HoverAsync();
        await row.Locator($".tree-row-actions button[onclick^='{onclickPrefix}']").ClickAsync();
    }

    [UiFact]
    public async Task Folder_CreateRenameDelete()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await CreateFolderAsync(s, "team-a/inbox");
        Assert.True(Directory.Exists(Path.Combine(s.ProfilesDir, "team-a", "inbox")));
        await Expect(s.Page.TreeFolder("inbox")).ToBeVisibleAsync();

        await HoverAndClickRowActionAsync(s.Page.TreeFolder("inbox"), "openRenameFolderModal");
        await s.Page.ExpectModalOpenAsync("folderModal");
        await Expect(s.Page.Locator("#folderModalInput")).ToHaveValueAsync("team-a/inbox");
        await s.Page.Locator("#folderModalInput").FillAsync("team-a/archive");
        await s.Page.Locator("#folderModalSubmit").ClickAsync();
        await s.Page.ExpectModalClosedAsync("folderModal");
        Assert.True(Directory.Exists(Path.Combine(s.ProfilesDir, "team-a", "archive")));
        Assert.False(Directory.Exists(Path.Combine(s.ProfilesDir, "team-a", "inbox")));

        // Cancel first, then delete for real.
        await HoverAndClickRowActionAsync(s.Page.TreeFolder("team-a"), "confirmDeleteFolder");
        await s.Page.CancelConfirmAsync();
        Assert.True(Directory.Exists(Path.Combine(s.ProfilesDir, "team-a")));
        await HoverAndClickRowActionAsync(s.Page.TreeFolder("team-a"), "confirmDeleteFolder");
        await s.Page.ConfirmAsync();
        await Expect(s.Page.TreeFolder("team-a")).ToHaveCountAsync(0);
        Assert.False(Directory.Exists(Path.Combine(s.ProfilesDir, "team-a")));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task FolderModal_CancelAndBackdrop_DoNothing()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        var before = Directory.GetDirectories(s.ProfilesDir, "*", SearchOption.AllDirectories).Length;
        await s.Page.Locator("#profileTreeHead button[onclick^='openCreateFolderModal']").ClickAsync();
        await s.Page.Locator("#folderModal .modal-footer .btn-default").ClickAsync();
        await s.Page.ExpectModalClosedAsync("folderModal");
        await s.Page.Locator("#profileTreeHead button[onclick^='openCreateFolderModal']").ClickAsync();
        await s.Page.Locator("#folderModal").ClickAsync(new() { Position = new() { X = 5, Y = 5 } });
        await s.Page.ExpectModalClosedAsync("folderModal");
        await s.Page.Locator("#profileTreeHead button[onclick^='openCreateFolderModal']").ClickAsync();
        await s.Page.Keyboard.PressAsync("Escape");
        await s.Page.ExpectModalClosedAsync("folderModal");
        Assert.Equal(before, Directory.GetDirectories(s.ProfilesDir, "*", SearchOption.AllDirectories).Length);
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task NewProfile_FromEveryTemplate_OpensInTheEditorAndPassesItsSuite()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await CreateFolderAsync(s, "templates");
        await s.Page.Locator("#profileTreeHead button[onclick^='openNewProfileModal']").ClickAsync();
        var templateCount = await s.Page.Locator("#templatePicker > *").CountAsync();
        await s.Page.Locator("#newProfileModal .modal-head .icon-btn").ClickAsync();
        Assert.True(templateCount > 0);

        for (var i = 0; i < templateCount; i++)
        {
            await s.Page.Locator("#profileTreeHead button[onclick^='openNewProfileModal']").ClickAsync();
            await s.Page.ExpectModalOpenAsync("newProfileModal");
        await Expect(s.Page.Locator("#newProfName")).ToBeFocusedAsync();
            await s.Page.Locator("#templatePicker > *").Nth(i).ClickAsync();
            await s.Page.Locator("#newProfFolderSelect").SelectOptionAsync("templates");
            await s.Page.Locator("#newProfName").FillAsync($"Template case {i}");
            var id = await s.Page.Locator("#newProfId").InputValueAsync();
            Assert.False(string.IsNullOrWhiteSpace(id), "the id should be derived from the name");
            await s.Page.Locator("#newProfId").FillAsync($"tpl-{i}");
            await s.Page.Locator("#newProfileModal button[type=submit]").ClickAsync();
            await s.Page.ExpectModalClosedAsync("newProfileModal");
            await s.WaitForProfileAsync($"templates/tpl-{i}");
            await Expect(s.Page.Locator("#tab-editor")).ToHaveClassAsync(new Regex("\\bactive\\b"));
            Assert.True(File.Exists(ProfileFile(s, $"templates/tpl-{i}")));
            Assert.Equal(0, await s.EvalAsync<int>("state.lastSuiteResult.failed + state.lastSuiteResult.errors"));
        }

        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task NewProfile_InANewFolderTypedInTheModal()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.Page.Locator("#profileTreeHead button[onclick^='openNewProfileModal']").ClickAsync();
        await Expect(s.Page.Locator("#newProfName")).ToBeFocusedAsync();
        await s.Page.Locator("#newProfFolderSelect").SelectOptionAsync("__new__");
        await Expect(s.Page.Locator("#newProfCustomFolderWrap")).ToBeVisibleAsync();
        // The app focuses the folder field 20 ms later; typing elsewhere before that would land in it.
        await Expect(s.Page.Locator("#newProfCustomFolder")).ToBeFocusedAsync();
        await s.Page.Locator("#newProfCustomFolder").FillAsync("brand-new/nested");
        await s.Page.Locator("#newProfName").FillAsync("Nested profile");
        await s.Page.Locator("#newProfId").FillAsync("nested-profile");
        await s.Page.Locator("#newProfileModal button[type=submit]").ClickAsync();
        await s.WaitForProfileAsync("brand-new/nested/nested-profile");
        Assert.True(File.Exists(ProfileFile(s, "brand-new/nested/nested-profile")));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task Profile_DuplicateMoveDelete()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        const string source = "Sample/engineering/bug-triage";
        await s.SelectProfileAsync(source);

        await HoverAndClickRowActionAsync(s.Page.TreeProfile(source), "openDuplicateProfileModal");
        await s.Page.ExpectModalOpenAsync("transferProfileModal");
        await s.Page.Locator("#transferNewId").FillAsync("bug-triage-copy");
        await s.Page.Locator("#transferModalSubmit").ClickAsync();
        await s.WaitForProfileAsync("Sample/engineering/bug-triage-copy");
        Assert.True(File.Exists(ProfileFile(s, source)));
        Assert.True(File.Exists(ProfileFile(s, "Sample/engineering/bug-triage-copy")));

        await HoverAndClickRowActionAsync(s.Page.TreeProfile("Sample/engineering/bug-triage-copy"), "openMoveProfileModal");
        await s.Page.Locator("#transferFolderSelect").SelectOptionAsync("Sample/finance");
        await s.Page.Locator("#transferModalSubmit").ClickAsync();
        await s.WaitForProfileAsync("Sample/finance/bug-triage-copy");
        Assert.False(File.Exists(ProfileFile(s, "Sample/engineering/bug-triage-copy")));
        Assert.True(File.Exists(ProfileFile(s, "Sample/finance/bug-triage-copy")));

        await HoverAndClickRowActionAsync(s.Page.TreeProfile("Sample/finance/bug-triage-copy"), "confirmDeleteProfile");
        await s.Page.ConfirmAsync();
        await Expect(s.Page.TreeProfile("Sample/finance/bug-triage-copy")).ToHaveCountAsync(0);
        Assert.False(File.Exists(ProfileFile(s, "Sample/finance/bug-triage-copy")));
        // Deleting the open profile opens another one instead of leaving a dead workspace.
        await s.Page.WaitForFunctionAsync("() => state.doc && state.doc.profileKey !== 'Sample/finance/bug-triage-copy' && state.lastSuiteResult");
        await Expect(s.Page.Locator("#profileTitle")).Not.ToHaveTextAsync("Loading...");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task RenamingTheFolderOfTheOpenProfile_ThenSaving_WritesToTheNewLocation()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await CreateFolderAsync(s, "rename-me");
        await CreateProfileAsync(s, "rename-me", "gate", "Gate");

        await HoverAndClickRowActionAsync(s.Page.TreeFolder("rename-me"), "openRenameFolderModal");
        await s.Page.Locator("#folderModalInput").FillAsync("renamed");
        await s.Page.Locator("#folderModalSubmit").ClickAsync();
        await s.Page.ExpectModalClosedAsync("folderModal");
        await Expect(s.Page.TreeProfile("renamed/gate")).ToHaveClassAsync(new Regex("\\bselected\\b"));

        await s.SwitchTabAsync("editor");
        await s.Page.Locator("#editName").FillAsync("Gate after rename");
        await s.Page.Locator("#saveProfileBtn").ClickAsync();
        await Expect(s.Page.Locator("#dirtyBadge")).ToBeHiddenAsync();

        Assert.Equal("Gate after rename", JsonNode.Parse(File.ReadAllText(ProfileFile(s, "renamed/gate")))!["name"]!.GetValue<string>());
        Assert.False(Directory.Exists(Path.Combine(s.ProfilesDir, "rename-me")), "saving must not bring the old folder back");
        Assert.Equal("renamed/gate", await s.EvalAsync<string>("state.doc.profileKey"));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task NamesWithApostropheHashAndAmpersand_WorkInTheTree()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        foreach (var folder in new[] { "it's", "R&D #1", "100% done" })
        {
            await CreateFolderAsync(s, folder);
            await Expect(s.Page.TreeFolder(folder)).ToBeVisibleAsync();
            await CreateProfileAsync(s, folder, "gate", "Gate in " + folder);
            await Expect(s.Page.Locator("#profileTitle")).ToHaveTextAsync("Gate in " + folder);

            // Collapse and expand the folder, then reopen the profile from the tree.
            await s.Page.TreeFolder(folder).ClickAsync();
            await s.Page.TreeFolder(folder).ClickAsync();
            await s.SelectProfileAsync($"{folder}/gate");

            await s.SwitchTabAsync("editor");
            await s.Page.Locator("#editDescription").FillAsync("saved");
            await s.Page.Locator("#saveProfileBtn").ClickAsync();
            await Expect(s.Page.Locator("#dirtyBadge")).ToBeHiddenAsync();
            Assert.Equal("saved", JsonNode.Parse(File.ReadAllText(ProfileFile(s, $"{folder}/gate")))!["description"]!.GetValue<string>());

            // The URL hash brings the same profile back after a reload.
            await s.Page.ReloadAsync();
            await s.WaitForAppReadyAsync();
            await s.WaitForProfileAsync($"{folder}/gate");
        }

        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task EmptyWorkspace_ShowsEmptyState_AndCreatesTheFirstProfile()
    {
        await using var s = await AppSession.StartAsync(fixture, withSamples: false);
        await s.OpenAsync();
        await Expect(s.Page.Locator("#emptyState")).ToBeVisibleAsync();
        await s.Page.Locator("#emptyState .btn-primary").ClickAsync();
        await s.Page.ExpectModalOpenAsync("newProfileModal");
        await Expect(s.Page.Locator("#newProfName")).ToBeFocusedAsync();
        await s.Page.Locator("#newProfName").FillAsync("First");
        await s.Page.Locator("#newProfId").FillAsync("first");
        await s.Page.Locator("#newProfileModal button[type=submit]").ClickAsync();
        await s.WaitForProfileAsync("general/first");
        await Expect(s.Page.Locator("#emptyState")).ToBeHiddenAsync();
        await s.AssertNoProblemsAsync();
    }
}
