using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class MacBackupAndLockCleanupTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ds-lockclean-{Guid.NewGuid():N}");

    public MacBackupAndLockCleanupTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void ReviewStore_Trim_RemovesLockFilesForPrunedRuns_AndKeepsRemaining()
    {
        var store = new ReviewStore(() => _tempDir);
        for (var i = 0; i < ReviewStore.MaxMockBatches + 3; i++)
        {
            store.Add(new ReviewBatch
            {
                RunId = $"mock-{i:D3}",
                Timestamp = DateTimeOffset.UtcNow.AddMinutes(i),
                PipelineKey = "p",
                PipelineName = "P",
                Mode = "mock",
                Items = [new ReviewItem { Id = "r1", Status = ReviewStatus.Pending, AiRoute = "review" }]
            });
        }

        // Oldest 3 runs must have been pruned along with their .lock files.
        for (var i = 0; i < 3; i++)
        {
            var runId = $"mock-{i:D3}";
            Assert.False(File.Exists(Path.Combine(_tempDir, runId + ".json")));
            Assert.False(File.Exists(Path.Combine(_tempDir, runId + ".lock")));
        }

        // Newest run must still exist.
        var newestId = $"mock-{ReviewStore.MaxMockBatches + 2:D3}";
        Assert.True(File.Exists(Path.Combine(_tempDir, newestId + ".json")));
    }

    [Fact]
    public void MacBackupExclusion_IsSafeNoOpOutsideMacOS()
    {
        var file = Path.Combine(_tempDir, "sample.tmp");
        File.WriteAllText(file, "data");
        // Must never throw on Linux/Windows.
        MacBackupExclusion.ExcludeFromBackup(file);
        MacBackupExclusion.ExcludeFromBackup(null);
        MacBackupExclusion.ExcludeFromBackup(Path.Combine(_tempDir, "does-not-exist"));
    }
}
