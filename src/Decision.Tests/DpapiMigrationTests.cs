using System.Text.Json;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class DpapiMigrationTests : IDisposable
{
    private readonly string _root;

    public DpapiMigrationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"ds-dpapi-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    [Fact]
    public void PipelineSecretStore_FlagsDpapiSecretsForReentryWithoutDeletingOnNonWindows()
    {
        if (OperatingSystem.IsWindows()) return;

        var secretsFile = Path.Combine(_root, "pipeline-secrets.json");
        const string rawDpapi = "dpapi:AQAAANCMnd8BFdERjHoAwE/Cl+sBAAAAFakeWindowsBlob==";
        File.WriteAllText(secretsFile, JsonSerializer.Serialize(new
        {
            version = 1,
            pipelines = new Dictionary<string, Dictionary<string, string>>
            {
                ["finance/monthly"] = new()
                {
                    ["WIN_TOKEN"] = rawDpapi,
                    ["UNIX_TOKEN"] = "plain:hello-unix"
                }
            }
        }));

        var store = new PipelineSecretStore(secretsFile);
        var (usable, needsReentry) = store.GetSecretStatus("finance/monthly");

        Assert.Contains("UNIX_TOKEN", usable);
        Assert.DoesNotContain("WIN_TOKEN", usable);
        Assert.Equal(["UNIX_TOKEN"], store.GetSecretNames("finance/monthly"));

        Assert.Contains("WIN_TOKEN", needsReentry);
        Assert.DoesNotContain("UNIX_TOKEN", needsReentry);
        Assert.Equal(["WIN_TOKEN"], store.GetUnreadableSecretNames("finance/monthly"));

        var decrypted = store.GetSecrets("finance/monthly");
        Assert.Equal("hello-unix", decrypted["UNIX_TOKEN"]);
        Assert.False(decrypted.ContainsKey("WIN_TOKEN"));

        // Keeping the name in ApplyUpdates preserves the raw dpapi value on disk.
        store.ApplyUpdates("finance/monthly", null, keepSecretNames: ["WIN_TOKEN", "UNIX_TOKEN"]);
        using (var doc = JsonDocument.Parse(File.ReadAllText(secretsFile)))
        {
            Assert.Equal(rawDpapi, doc.RootElement.GetProperty("pipelines").GetProperty("finance/monthly").GetProperty("WIN_TOKEN").GetString());
        }

        // Re-entering replaces the unreadable entry with a usable value.
        store.ApplyUpdates("finance/monthly", new Dictionary<string, string?> { ["WIN_TOKEN"] = "fresh-token" }, keepSecretNames: ["WIN_TOKEN", "UNIX_TOKEN"]);
        Assert.Empty(store.GetUnreadableSecretNames("finance/monthly"));
        Assert.Equal("fresh-token", store.GetSecrets("finance/monthly")["WIN_TOKEN"]);
    }

    [Fact]
    public void UserSettingsStore_FlagsDpapiKeysAndPreservesRawValuesAcrossUnrelatedUpdates()
    {
        if (OperatingSystem.IsWindows()) return;

        var settingsFile = Path.Combine(_root, "settings.json");
        const string rawJev = "dpapi:JEV_FAKE_BLOB";
        const string rawOpenAi = "dpapi:OPENAI_FAKE_BLOB";
        const string rawFoundry = "dpapi:FOUNDRY_FAKE_BLOB";
        File.WriteAllText(settingsFile, JsonSerializer.Serialize(new
        {
            decisionProvider = "copilot",
            jevApiKey = rawJev,
            openAiApiKey = rawOpenAi,
            foundryApiKey = rawFoundry
        }));

        var store = new UserSettingsStore(settingsFile);
        var loaded = store.Load();
        Assert.Null(loaded.JevApiKey);
        Assert.Null(loaded.OpenAiApiKey);
        Assert.Null(loaded.FoundryApiKey);

        var needing = store.GetKeysNeedingReentry();
        Assert.Contains("jev", needing);
        Assert.Contains("openai", needing);
        Assert.Contains("foundry", needing);

        // Unrelated update must NOT silently erase raw dpapi values from disk.
        store.Update(s => s.DecisionProvider = "openai");
        var afterUnrelated = File.ReadAllText(settingsFile);
        Assert.Contains(rawJev, afterUnrelated);
        Assert.Contains(rawOpenAi, afterUnrelated);
        Assert.Contains(rawFoundry, afterUnrelated);

        // Replacing one key updates only that key while keeping others intact.
        store.Update(s => s.JevApiKey = "new-jev-key");
        var afterReplace = File.ReadAllText(settingsFile);
        Assert.Contains("new-jev-key", afterReplace);
        Assert.DoesNotContain(rawJev, afterReplace);
        Assert.Contains(rawOpenAi, afterReplace);
        Assert.Contains(rawFoundry, afterReplace);
        Assert.DoesNotContain("jev", store.GetKeysNeedingReentry());
        Assert.Contains("openai", store.GetKeysNeedingReentry());

        // Explicit clear removes the unreadable key.
        store.Update(s => s.OpenAiApiKey = null, clearJev: false, clearOpenAi: true, clearFoundry: false);
        var afterClear = File.ReadAllText(settingsFile);
        Assert.DoesNotContain(rawOpenAi, afterClear);
        Assert.Contains(rawFoundry, afterClear);
    }
}
