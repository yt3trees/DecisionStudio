using Decision.Core.Chat;
using Decision.Core.Guard;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class OwnerOnlyStorageTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "decision-owner-only-tests-" + Guid.NewGuid().ToString("N"));

    public OwnerOnlyStorageTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void LogsAndHistory_UseOwnerOnlyPermissionsOnUnix()
    {
        if (OperatingSystem.IsWindows()) return;

        var chatDir = Path.Combine(_tempDir, "chat");
        var chatLogs = new ChatLogStore(chatDir);
        chatLogs.Append("chat1", new { role = "user", text = "hello" });
        chatLogs.AppendRaw("chat1", "stdout", "raw line");
        Assert.Equal(OwnerOnlyStorage.OwnerDirMode, File.GetUnixFileMode(chatDir));
        Assert.Equal(OwnerOnlyStorage.OwnerFileMode, File.GetUnixFileMode(Path.Combine(chatDir, "chat1.jsonl")));
        Assert.Equal(OwnerOnlyStorage.OwnerFileMode, File.GetUnixFileMode(Path.Combine(chatDir, "chat1.raw.jsonl")));

        var runsDir = Path.Combine(_tempDir, "runs");
        var runStore = new PipelineRunStore(runsDir);
        runStore.SaveRun(new PipelineRunResult { RunId = "run-001", PipelineKey = "demo/pipe" });
        Assert.Equal(OwnerOnlyStorage.OwnerDirMode, File.GetUnixFileMode(runsDir));
        Assert.Equal(OwnerOnlyStorage.OwnerFileMode, File.GetUnixFileMode(Path.Combine(runsDir, "run-001.json")));

        var histDir = Path.Combine(_tempDir, "hist");
        var histPath = Path.Combine(histDir, "execution-history.jsonl");
        var histStore = new ExecutionHistoryStore(histPath);
        histStore.Append(new ExecutionHistoryEntry { ProfileKey = "demo/profile", Route = "pass" });
        Assert.Equal(OwnerOnlyStorage.OwnerDirMode, File.GetUnixFileMode(histDir));
        Assert.Equal(OwnerOnlyStorage.OwnerFileMode, File.GetUnixFileMode(histPath));

        var guardDir = Path.Combine(_tempDir, "guard");
        var guardLog = new GuardLog(() => guardDir);
        var now = DateTimeOffset.Now;
        guardLog.Add(new GuardLogEntry { Time = now, Tool = "Bash", Decision = GuardDecision.Pass, Basis = GuardBasis.Fast });
        Assert.Equal(OwnerOnlyStorage.OwnerDirMode, File.GetUnixFileMode(guardDir));
        var guardFile = Path.Combine(guardDir, now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ".jsonl");
        Assert.Equal(OwnerOnlyStorage.OwnerFileMode, File.GetUnixFileMode(guardFile));
    }

    [Fact]
    public void HostProcessAndClaudeCli_EnforcePrivatePermissionsAndRedaction()
    {
        var root = FindRoot();
        var hostSwift = File.ReadAllText(Path.Combine(root, "mac", "Sources", "HostProcess.swift"));
        Assert.Contains("0o700", hostSwift);
        Assert.Contains("0o600", hostSwift);
        Assert.Contains("setAttributes(fileAttrs, ofItemAtPath: logURL.path)", hostSwift);

        var claudeCs = File.ReadAllText(Path.Combine(root, "src", "Decision.Core", "Chat", "ClaudeCliChatBackend.cs"));
        Assert.Contains("SecretRedactor.Redact(text)", claudeCs);
        Assert.DoesNotContain("request.Raw?.Invoke(", claudeCs);
    }

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DecisionStudio.slnx"))) dir = dir.Parent;
        return dir!.FullName;
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
