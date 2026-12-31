using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class UserSettingsStoragePathTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("settings-path-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ResolveDefaultDirectory_UsesApplicationSupportOnMacAndLocalAppDataElsewhere()
    {
        var macDir = UserSettingsStore.ResolveDefaultDirectory(
            isMacOs: true,
            localAppData: "/Users/alice/.local/share",
            userProfile: "/Users/alice",
            baseDirectory: "/app");
        Assert.Equal(Path.Combine("/Users/alice", "Library", "Application Support", "DecisionStudio"), macDir);

        var linuxDir = UserSettingsStore.ResolveDefaultDirectory(
            isMacOs: false,
            localAppData: "/home/alice/.local/share",
            userProfile: "/home/alice",
            baseDirectory: "/app");
        Assert.Equal(Path.Combine("/home/alice/.local/share", "DecisionStudio"), linuxDir);

        var winDir = UserSettingsStore.ResolveDefaultDirectory(
            isMacOs: false,
            localAppData: @"C:\Users\alice\AppData\Local",
            userProfile: @"C:\Users\alice",
            baseDirectory: @"C:\app");
        Assert.Equal(Path.Combine(@"C:\Users\alice\AppData\Local", "DecisionStudio"), winDir);

        var fallbackDir = UserSettingsStore.ResolveDefaultDirectory(
            isMacOs: true,
            localAppData: null,
            userProfile: null,
            baseDirectory: "/app");
        Assert.Equal("/app", fallbackDir);
    }

    [Fact]
    public void MigrateLegacyFileIfNeeded_CopiesWithOwnerOnlyPermissionsAndDoesNotOverwrite()
    {
        var legacy = Path.Combine(_root, "legacy", "settings.json");
        var target = Path.Combine(_root, "app-support", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(legacy, "{\"decisionProvider\":\"openai\"}");

        Assert.True(UserSettingsStore.MigrateLegacyFileIfNeeded(legacy, target));
        Assert.True(File.Exists(target));
        Assert.True(File.Exists(legacy)); // Copy, not move.
        Assert.Equal("{\"decisionProvider\":\"openai\"}", File.ReadAllText(target));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(target));
        }

        // Never overwrite an existing target file.
        File.WriteAllText(target, "{\"decisionProvider\":\"jev\"}");
        File.WriteAllText(legacy, "{\"decisionProvider\":\"copilot\"}");
        Assert.False(UserSettingsStore.MigrateLegacyFileIfNeeded(legacy, target));
        Assert.Equal("{\"decisionProvider\":\"jev\"}", File.ReadAllText(target));

        // Same path or missing legacy file returns false.
        Assert.False(UserSettingsStore.MigrateLegacyFileIfNeeded(target, target));
        Assert.False(UserSettingsStore.MigrateLegacyFileIfNeeded(Path.Combine(_root, "missing.json"), Path.Combine(_root, "new.json")));
    }
}
