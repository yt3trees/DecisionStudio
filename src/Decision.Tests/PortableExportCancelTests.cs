using Decision.Core.Models;
using Decision.Core.Portable;
using Decision.Core.Storage;
using Decision.Web;
using Xunit;

namespace Decision.Tests;

/// <summary>Portable export: cancelling or failing part-way leaves nothing behind, frees the output folder and lets a retry succeed.</summary>
public sealed class PortableExportCancelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "decision-portable-cancel-" + Guid.NewGuid().ToString("N"));
    private readonly DecisionProfileStore _profiles;
    private readonly PipelineStore _pipelines;
    private readonly PipelinePortableExporter _exporter;

    public PortableExportCancelTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "inbox"));
        _profiles = new DecisionProfileStore(Path.Combine(_root, "profiles"));
        _pipelines = new PipelineStore(Path.Combine(_root, "pipelines"));
        _exporter = new PipelinePortableExporter(_profiles, _pipelines);
        _profiles.SaveProfile("gate", new DecisionProfile
        {
            Id = "gate",
            PrimaryQuestion = "hasRisk",
            Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "hasRisk", Instructions = "Risky?" }],
            Routes =
            [
                new DecisionRouteDef { Id = "block", Condition = new DecisionRouteCondition { Question = "hasRisk", Operator = "gte", UseProfileThreshold = true } },
                new DecisionRouteDef { Id = "allow", Condition = new DecisionRouteCondition { IsDefault = true } }
            ]
        });
        _pipelines.SavePipeline("flow", new PipelineDefinition
        {
            Id = "flow",
            ProfileKey = "gate",
            Input = new PipelineInputConfig { SourceType = "folder", FolderPath = Path.Combine(_root, "inbox"), SearchPattern = "*.txt" }
        });
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string OutDir(string name = "bundle") => Path.Combine(_root, "exports", name);

    private static PortableExportOptions Options(string outDir, bool zip = true) =>
        new() { OutputDirectory = outDir, IncludeRuntime = false, CreateZip = zip };

    /// <summary>Reports inline (like the web job store does), so a test can act at an exact phase.</summary>
    private sealed class InlineProgress(Action<PortableExportProgress> onReport) : IProgress<PortableExportProgress>
    {
        public void Report(PortableExportProgress value) => onReport(value);
    }

    private void AssertNothingLeft(string outDir)
    {
        Assert.False(Directory.Exists(outDir), "partial output folder was left behind");
        Assert.False(File.Exists(outDir + ".zip"), "zip was left behind");
        Assert.False(File.Exists(outDir + ".zip.partial"), "temporary zip was left behind");
        Assert.False(PipelinePortableExporter.IsOutputReserved(outDir), "output folder is still reserved");
    }

    [Theory]
    [InlineData("prepare")]
    [InlineData("definitions")]
    [InlineData("docs")]
    [InlineData("zip")]
    public async Task CancellingAtAnyPhaseRemovesEverythingAndRetrySucceeds(string phase)
    {
        var outDir = OutDir();
        using var cts = new CancellationTokenSource();
        var progress = new InlineProgress(p => { if (p.Phase == phase) cts.Cancel(); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _exporter.ExportAsync("flow", Options(outDir), progress, cts.Token));
        AssertNothingLeft(outDir);

        var retry = await _exporter.ExportAsync("flow", Options(outDir));
        Assert.True(File.Exists(Path.Combine(retry.OutputDirectory, "run.cmd")));
        Assert.True(File.Exists(retry.ZipPath));
    }

    [Fact]
    public async Task AlreadyCancelledTokenWritesNothing()
    {
        var outDir = OutDir();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _exporter.ExportAsync("flow", Options(outDir), null, cts.Token));
        AssertNothingLeft(outDir);
    }

    [Fact]
    public async Task CancellingIntoAnExistingEmptyFolderKeepsTheFolderButEmptiesIt()
    {
        var outDir = OutDir("mine");
        Directory.CreateDirectory(outDir);
        using var cts = new CancellationTokenSource();
        var progress = new InlineProgress(p => { if (p.Phase == "docs") cts.Cancel(); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _exporter.ExportAsync("flow", Options(outDir), progress, cts.Token));

        Assert.True(Directory.Exists(outDir), "a folder the user created must not be deleted");
        Assert.Empty(Directory.EnumerateFileSystemEntries(outDir));
        Assert.False(File.Exists(outDir + ".zip"));
        Assert.False(PipelinePortableExporter.IsOutputReserved(outDir));
    }

    [Fact]
    public async Task FailureMidExportCleansUpLikeACancel()
    {
        var outDir = OutDir();
        var progress = new InlineProgress(p => { if (p.Phase == "docs") throw new IOException("disk full"); });

        var ex = await Assert.ThrowsAsync<IOException>(() => _exporter.ExportAsync("flow", Options(outDir), progress));
        Assert.Equal("disk full", ex.Message);
        AssertNothingLeft(outDir);
    }

    [Fact]
    public async Task SecondExportToTheSameFolderIsRefusedWithoutTouchingTheFirst()
    {
        var outDir = OutDir();
        using var atDocs = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var progress = new InlineProgress(p =>
        {
            if (p.Phase != "docs") return;
            atDocs.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        });

        var first = Task.Run(() => _exporter.ExportAsync("flow", Options(outDir, zip: false), progress));
        Assert.True(atDocs.Wait(TimeSpan.FromSeconds(30)), "first export never reached the docs phase");

        Assert.True(PipelinePortableExporter.IsOutputReserved(outDir));
        Assert.True(PipelinePortableExporter.IsOutputReserved(outDir.ToUpperInvariant() + Path.DirectorySeparatorChar));
        var refused = await Assert.ThrowsAsync<PortableExportException>(() =>
            _exporter.ExportAsync("flow", Options(outDir.ToUpperInvariant(), zip: false)));
        Assert.Contains("使用中", refused.Message);

        release.Set();
        var result = await first;
        Assert.True(File.Exists(Path.Combine(result.OutputDirectory, "portable.json")));
        Assert.False(PipelinePortableExporter.IsOutputReserved(outDir));
    }

    [Fact]
    public async Task JobStore_CancelNeverLeavesPartialOutput()
    {
        var store = new PortableExportJobStore();
        Assert.False(store.Cancel("no-such-job"));

        for (var i = 0; i < 5; i++)
        {
            var outDir = OutDir("job" + i);
            var job = store.Start(_exporter, "flow", Options(outDir), outDir);
            Assert.True(store.Cancel(job.Id));
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (job.Status == "running" && DateTime.UtcNow < deadline) await Task.Delay(10);

            Assert.Contains(job.Status, new[] { "cancelled", "completed" });
            if (job.Status == "cancelled")
            {
                AssertNothingLeft(outDir);
            }
            else
            {
                Assert.True(File.Exists(Path.Combine(outDir, "run.cmd")));
            }

            // Cancelling a finished job is accepted and leaves its state alone.
            var status = job.Status;
            Assert.True(store.Cancel(job.Id));
            Assert.Equal(status, job.Status);
        }
    }
}
