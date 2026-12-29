using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Decision.Core.Chat;
using Decision.Core.Models;
using Decision.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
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
    public async Task UserSettingsStore_DoesNotOverwriteOnCorruptedOrLockedFile_AndSerializesConcurrentUpdates()
    {
        var settingsFile = Path.Combine(_tempRoot, "settings-safe.json");
        var storeA = new UserSettingsStore(settingsFile);
        var storeB = new UserSettingsStore(settingsFile);

        storeA.Update(s =>
        {
            s.JevApiKey = "jev-secret-keep";
            s.OpenAiApiKey = "openai-secret-keep";
        });

        // Corrupted JSON must throw on write and preserve the file on disk instead of wiping other keys.
        const string corrupted = "{ \"JevApiKey\": \"jev-secret-keep\"";
        File.WriteAllText(settingsFile, corrupted);
        Assert.Throws<JsonException>(() => storeA.Update(s => s.DecisionProvider = "jev"));
        Assert.Throws<JsonException>(() => storeA.SetProfilesDir(Path.Combine(_tempRoot, "p")));
        Assert.Throws<JsonException>(() => storeA.SetDecisionProvider("openai"));
        Assert.Equal(corrupted, File.ReadAllText(settingsFile));
        Assert.Null(storeA.Load().JevApiKey); // Read-only Load still degrades gracefully.

        // Literal "null" JSON must also fail closed on write.
        File.WriteAllText(settingsFile, "null");
        Assert.Throws<InvalidDataException>(() => storeA.Update(s => s.DecisionProvider = "jev"));
        Assert.Equal("null", File.ReadAllText(settingsFile));

        // Restore valid file and verify an exclusively locked settings file is not overwritten.
        File.Delete(settingsFile);
        storeA.Update(s => s.JevApiKey = "jev-secret-keep");
        var originalJson = File.ReadAllText(settingsFile);
        using (new FileStream(settingsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => storeB.Update(s => s.OpenAiApiKey = "should-not-wipe"));
        }
        Assert.Equal(originalJson, File.ReadAllText(settingsFile));
        Assert.Equal("jev-secret-keep", storeA.GetJevApiKey());

        // Brief contention on the .lock file waits and succeeds cleanly.
        var lockFile = settingsFile + ".lock";
        var holdLock = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var releaseTask = Task.Run(async () =>
        {
            await Task.Delay(120);
            holdLock.Dispose();
        });
        storeB.Update(s => s.OpenAiApiKey = "openai-added");
        await releaseTask;
        var afterLock = storeA.Load();
        Assert.Equal("jev-secret-keep", afterLock.JevApiKey);
        Assert.Equal("openai-added", afterLock.OpenAiApiKey);

        // Concurrent writes through separate store instances must not clobber each other.
        var t1 = Task.Run(() =>
        {
            for (var i = 0; i < 15; i++) storeA.Update(s => s.JevDefaultModel = $"jev-1.{i}.0");
        });
        var t2 = Task.Run(() =>
        {
            for (var i = 0; i < 15; i++) storeB.Update(s => s.FoundryDefaultDeployment = $"dep-{i}");
        });
        await Task.WhenAll(t1, t2);
        var finalSettings = storeA.Load();
        Assert.Equal("jev-secret-keep", finalSettings.JevApiKey);
        Assert.Equal("openai-added", finalSettings.OpenAiApiKey);
        Assert.Equal("jev-1.14.0", finalSettings.JevDefaultModel);
        Assert.Equal("dep-14", finalSettings.FoundryDefaultDeployment);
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

    [Fact]
    public async Task PutProfilesDir_RollsBackOnSiblingFailure_AndUpdatesChatLogStore()
    {
        var defaultRoot = Path.Combine(_tempRoot, "ws-default");
        var defaultDir = Path.Combine(defaultRoot, "profiles");
        var blockedRoot = Path.Combine(_tempRoot, "ws-blocked");
        var blockedDir = Path.Combine(blockedRoot, "profiles");
        var validRoot = Path.Combine(_tempRoot, "ws-valid");
        var validDir = Path.Combine(validRoot, "profiles");
        var settingsFile = Path.Combine(_tempRoot, "settings-rollback.json");
        Directory.CreateDirectory(defaultDir);
        Directory.CreateDirectory(blockedRoot);
        // Existing regular file at sibling "pipelines" path must fail without moving DecisionProfileStore.
        File.WriteAllText(Path.Combine(blockedRoot, "pipelines"), "not a directory");

        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
                builder.UseSetting("ProfilesDir", defaultDir)
                    .UseSetting("SettingsFile", settingsFile));
        using var client = factory.CreateClient();

        var chatLogs = factory.Services.GetRequiredService<ChatLogStore>();
        var chatService = factory.Services.GetRequiredService<ChatService>();
        var initialChatDir = chatLogs.Directory;

        // Failed switch must leave profiles dir, chat dir, and settings untouched.
        using (var failRes = await client.PutAsJsonAsync("/api/settings/profiles-dir", new { path = blockedDir }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, failRes.StatusCode);
        }
        using (var metaRes = await client.GetAsync("/api/meta"))
        {
            metaRes.EnsureSuccessStatusCode();
            using var metaDoc = JsonDocument.Parse(await metaRes.Content.ReadAsStringAsync());
            Assert.Equal(Path.GetFullPath(defaultDir), metaDoc.RootElement.GetProperty("profilesDir").GetString());
        }
        Assert.Equal(initialChatDir, chatLogs.Directory);
        Assert.Null(new UserSettingsStore(settingsFile).GetProfilesDir());

        // Rollback when settings.json persistence fails after switching stores.
        File.WriteAllText(settingsFile, "{ invalid json");
        using (var settingsFailRes = await client.PutAsJsonAsync("/api/settings/profiles-dir", new { path = validDir }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, settingsFailRes.StatusCode);
        }
        using (var metaRes = await client.GetAsync("/api/meta"))
        {
            metaRes.EnsureSuccessStatusCode();
            using var metaDoc = JsonDocument.Parse(await metaRes.Content.ReadAsStringAsync());
            Assert.Equal(Path.GetFullPath(defaultDir), metaDoc.RootElement.GetProperty("profilesDir").GetString());
        }
        Assert.Equal(initialChatDir, chatLogs.Directory);
        File.Delete(settingsFile);

        // Successful switch must also move ChatLogStore and ChatService.AttachmentsDirectory.
        using (var okRes = await client.PutAsJsonAsync("/api/settings/profiles-dir", new { path = validDir }))
        {
            Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
        }
        var expectedChatDir = Path.GetFullPath(Path.Combine(validRoot, "history", "chat"));
        Assert.Equal(expectedChatDir, chatLogs.Directory);
        Assert.Equal(Path.Combine(expectedChatDir, "attachments"), chatService.AttachmentsDirectory);
    }

    [Fact]
    public void UserSettingsStore_ProtectsApiKeyFilesWithOwnerOnlyPermissionsOrDpapi()
    {
        var settingsFile = Path.Combine(_tempRoot, "settings-perms.json");
        var store = new UserSettingsStore(settingsFile);
        store.Update(s =>
        {
            s.JevApiKey = "jev-key-abc";
            s.OpenAiApiKey = "sk-key-def";
            s.FoundryApiKey = "az-key-ghi";
        });

        var raw = File.ReadAllText(settingsFile);
        if (OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain("jev-key-abc", raw);
            Assert.DoesNotContain("sk-key-def", raw);
            Assert.DoesNotContain("az-key-ghi", raw);
            Assert.Contains("dpapi:", raw);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(settingsFile));
        }

        var reloaded = store.Load();
        Assert.Equal("jev-key-abc", reloaded.JevApiKey);
        Assert.Equal("sk-key-def", reloaded.OpenAiApiKey);
        Assert.Equal("az-key-ghi", reloaded.FoundryApiKey);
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
