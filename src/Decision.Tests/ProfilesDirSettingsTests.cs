using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Decision.Core.Models;
using Decision.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Decision.Tests;

public sealed class ProfilesDirSettingsTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "decision-profiles-dir-tests-" + Guid.NewGuid().ToString("N"));

    public ProfilesDirSettingsTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void UserSettingsStore_PersistsAndResolvesProfilesDir()
    {
        var settingsFile = Path.Combine(_tempRoot, "settings.json");
        var customDir = Path.Combine(_tempRoot, "custom-profiles");
        var explicitDir = Path.Combine(_tempRoot, "explicit-profiles");

        var settingsStore = new UserSettingsStore(settingsFile);
        Assert.Null(settingsStore.GetProfilesDir());

        settingsStore.SetProfilesDir(customDir);
        Assert.Equal(Path.GetFullPath(customDir), settingsStore.GetProfilesDir());

        // Resolve uses saved user setting when no explicit path or env var overrides it
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DECISION_PROFILES_DIR")))
        {
            Assert.Equal(Path.GetFullPath(customDir), ProfilesPathResolver.Resolve(null, settingsStore));
            Assert.NotEqual(Path.GetFullPath(customDir), ProfilesPathResolver.ResolveDefault());
        }

        // Explicit path still takes precedence over user settings
        Assert.Equal(Path.GetFullPath(explicitDir), ProfilesPathResolver.Resolve(explicitDir, settingsStore));

        // Resetting clears the saved path
        settingsStore.SetProfilesDir(null);
        Assert.Null(settingsStore.GetProfilesDir());
    }

    [Fact]
    public async Task PutProfilesDir_SwitchesStoragePersistsAndResets()
    {
        var defaultDir = Path.Combine(_tempRoot, "default-profiles");
        var customDir = Path.Combine(_tempRoot, "workspace-b", "profiles");
        var settingsFile = Path.Combine(_tempRoot, "settings.json");
        Directory.CreateDirectory(defaultDir);

        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
                builder.UseSetting("ProfilesDir", defaultDir)
                    .UseSetting("SettingsFile", settingsFile));
        using var client = factory.CreateClient();

        // Save a profile in the default folder
        var defaultProfile = CreateSampleProfile("default-check");
        using var saveDefaultRes = await client.PutAsJsonAsync(
            "/api/profiles/default-check",
            new { profile = defaultProfile });
        Assert.Equal(HttpStatusCode.OK, saveDefaultRes.StatusCode);

        // Switch to a new custom folder (not yet created on disk)
        using var switchRes = await client.PutAsJsonAsync(
            "/api/settings/profiles-dir",
            new { path = customDir });
        Assert.Equal(HttpStatusCode.OK, switchRes.StatusCode);
        var switchJson = JsonDocument.Parse(await switchRes.Content.ReadAsStringAsync()).RootElement;
        var meta = switchJson.GetProperty("meta");
        Assert.Equal(Path.GetFullPath(customDir), meta.GetProperty("profilesDir").GetString());
        Assert.Equal(Path.GetFullPath(defaultDir), meta.GetProperty("defaultProfilesDir").GetString());
        Assert.True(meta.GetProperty("isCustomProfilesDir").GetBoolean());
        Assert.Equal(0, switchJson.GetProperty("tree").GetArrayLength());
        Assert.True(Directory.Exists(customDir));

        // Saved into settings.json
        var persisted = new UserSettingsStore(settingsFile).GetProfilesDir();
        Assert.Equal(Path.GetFullPath(customDir), persisted);

        // Saving a profile now writes to customDir, not defaultDir
        var customProfile = CreateSampleProfile("custom-check");
        using var saveCustomRes = await client.PutAsJsonAsync(
            "/api/profiles/custom-check",
            new { profile = customProfile });
        Assert.Equal(HttpStatusCode.OK, saveCustomRes.StatusCode);
        Assert.True(File.Exists(Path.Combine(customDir, "custom-check.decision.json")));
        Assert.False(File.Exists(Path.Combine(defaultDir, "custom-check.decision.json")));

        // Pointing at an existing file is rejected with 400
        var existingFile = Path.Combine(_tempRoot, "not-a-folder.txt");
        File.WriteAllText(existingFile, "hello");
        using var badRes = await client.PutAsJsonAsync(
            "/api/settings/profiles-dir",
            new { path = existingFile });
        Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);

        // Reset back to default (path: null)
        using var resetRes = await client.PutAsJsonAsync(
            "/api/settings/profiles-dir",
            new { path = (string?)null });
        Assert.Equal(HttpStatusCode.OK, resetRes.StatusCode);
        var resetJson = JsonDocument.Parse(await resetRes.Content.ReadAsStringAsync()).RootElement;
        var resetMeta = resetJson.GetProperty("meta");
        Assert.Equal(Path.GetFullPath(defaultDir), resetMeta.GetProperty("profilesDir").GetString());
        Assert.False(resetMeta.GetProperty("isCustomProfilesDir").GetBoolean());
        Assert.Equal(1, resetJson.GetProperty("tree").GetArrayLength());
        Assert.Null(new UserSettingsStore(settingsFile).GetProfilesDir());
    }

    private static DecisionProfile CreateSampleProfile(string id) => new()
    {
        Id = id,
        Name = id,
        ContextKind = "text",
        PrimaryQuestion = "flag",
        Threshold = 0.75,
        WarnBand = 0.15,
        Questions =
        [
            new DecisionQuestionDef
            {
                Kind = "boolean",
                Name = "flag",
                Instructions = "Should this be flagged?"
            }
        ],
        Routes =
        [
            new DecisionRouteDef
            {
                Id = "flagged",
                Label = "Flagged",
                Color = "danger",
                Condition = new DecisionRouteCondition { Question = "flag", Operator = "gte", UseProfileThreshold = true }
            },
            new DecisionRouteDef
            {
                Id = "ok",
                Label = "OK",
                Color = "success",
                Condition = new DecisionRouteCondition { IsDefault = true }
            }
        ]
    };

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors in temp directory.
        }
    }
}
