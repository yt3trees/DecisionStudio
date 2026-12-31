using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class AtomicWriteAndLockingTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ds-atomic-{Guid.NewGuid():N}");

    public AtomicWriteAndLockingTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task NewOnlyStore_ConcurrentWritersAcrossSeparateInstances_DoNotLoseUpdatesOrLeaveTmpFiles()
    {
        var dir = Path.Combine(_tempDir, "new-only");
        const int writers = 8;
        const int itemsPerWriter = 15;

        var tasks = Enumerable.Range(0, writers).Select(w => Task.Run(() =>
        {
            var store = new NewOnlyStore(() => dir);
            for (var i = 0; i < itemsPerWriter; i++)
            {
                var key = $"w{w}-i{i}";
                store.Update("ops/shared", m => m.Items[key] = new NewOnlyItem { ContentHash = key, At = DateTimeOffset.UtcNow, RunId = "r1" });
            }
        }));
        await Task.WhenAll(tasks);

        var loaded = new NewOnlyStore(() => dir).Load("ops/shared");
        Assert.Equal(writers * itemsPerWriter, loaded.Items.Count);
        Assert.DoesNotContain(Directory.GetFiles(dir), f => f.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecutionHistoryStore_ConcurrentWritersAcrossSeparateInstances_PreserveAllEntries()
    {
        var file = Path.Combine(_tempDir, "history", "execution-history.jsonl");
        const int writers = 8;
        const int entriesPerWriter = 20;

        var tasks = Enumerable.Range(0, writers).Select(w => Task.Run(() =>
        {
            var store = new ExecutionHistoryStore(file);
            for (var i = 0; i < entriesPerWriter; i++)
            {
                store.Append(new ExecutionHistoryEntry
                {
                    ProfileKey = "p",
                    ContextText = $"w{w}-e{i}",
                    Route = "ok",
                    RouteLabel = "OK"
                });
            }
        }));
        await Task.WhenAll(tasks);

        var reader = new ExecutionHistoryStore(file);
        Assert.Equal(writers * entriesPerWriter, reader.Count());
        Assert.DoesNotContain(Directory.GetFiles(Path.GetDirectoryName(file)!), f => f.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StageQuickInputAsync_RollsBackPartialFolder_WhenSiblingCopyFails()
    {
        var profiles = new DecisionProfileStore(Path.Combine(_tempDir, "profiles"));
        var pipelines = new PipelineStore(Path.Combine(_tempDir, "pipelines"));
        var runs = new PipelineRunStore(Path.Combine(_tempDir, "history", "pipeline-runs"));
        var service = new PipelineExecutionService(
            profiles,
            new DecisionExecutionService(profiles, new MockDecisionBackend()),
            pipelines,
            runs,
            new ScriptExecutionService());

        var usualParent = Path.Combine(_tempDir, "usual");
        var usualInput = Path.Combine(usualParent, "inbox");
        Directory.CreateDirectory(usualInput);
        var hugeSibling = Path.Combine(usualParent, "huge-master.csv");
        using (var fs = File.Create(hugeSibling))
        {
            fs.SetLength(21L * 1024 * 1024); // Exceeds QuickSiblingMaxBytes (20 MB)
        }

        var pipeline = new PipelineDefinition
        {
            Id = "p",
            Name = "P",
            Input = new PipelineInputConfig { SourceType = "folder", FolderPath = usualInput },
            Preprocess = new PipelinePreprocessConfig
            {
                Enabled = true,
                Engine = "python",
                Script = "open('huge-master.csv')"
            }
        };

        await Assert.ThrowsAsync<IOException>(() =>
            service.StageQuickInputAsync(pipeline, [new QuickInputFile { Name = "doc.txt", Data = [1, 2, 3] }]));

        var quickRoot = service.QuickInputRootDirectory;
        if (Directory.Exists(quickRoot))
        {
            Assert.Empty(Directory.GetDirectories(quickRoot));
        }
    }

    [Fact]
    public void ProfileAndPipelineStores_LeaveNoTmpFilesOnAtomicSave()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var pipelinesDir = Path.Combine(_tempDir, "pipelines");
        var profiles = new DecisionProfileStore(profilesDir);
        var pipelines = new PipelineStore(pipelinesDir);

        profiles.SaveProfile("a/b", new DecisionProfile { Id = "b", Name = "B" });
        pipelines.SavePipeline("a/p", new PipelineDefinition { Id = "p", Name = "P" });

        Assert.DoesNotContain(Directory.EnumerateFiles(profilesDir, "*.tmp", SearchOption.AllDirectories), _ => true);
        Assert.DoesNotContain(Directory.EnumerateFiles(pipelinesDir, "*.tmp", SearchOption.AllDirectories), _ => true);
    }
}
