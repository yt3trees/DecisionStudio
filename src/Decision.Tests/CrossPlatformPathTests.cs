using Decision.Core.Chat;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Portable;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class CrossPlatformPathTests : IDisposable
{
    private readonly string _dataRoot;
    private readonly string _profilesDir;
    private readonly string _pipelinesDir;
    private readonly string _runsDir;

    public CrossPlatformPathTests()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"ds-xpath-{Guid.NewGuid():N}");
        _profilesDir = Path.Combine(_dataRoot, "profiles");
        _pipelinesDir = Path.Combine(_dataRoot, "pipelines");
        _runsDir = Path.Combine(_dataRoot, "history", "pipeline-runs");
        Directory.CreateDirectory(_profilesDir);
        Directory.CreateDirectory(_pipelinesDir);
        Directory.CreateDirectory(_runsDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dataRoot))
                Directory.Delete(_dataRoot, recursive: true);
        }
        catch
        {
            // Ignore cleanup errors on temp dir.
        }
    }

    [Theory]
    [InlineData(@"C:\Users\alice\inbox", true, false)]
    [InlineData("C:/Users/alice/inbox", true, false)]
    [InlineData(@"d:\data\file.txt", true, false)]
    [InlineData(@"\\server\share\inbox", false, true)]
    [InlineData(@"samples\customer-voice\inbox", false, false)]
    [InlineData("samples/customer-voice/inbox", false, false)]
    [InlineData("C:relative.txt", false, false)]
    public void ClassifiesWindowsRootedPaths(string path, bool isDrive, bool isUnc)
    {
        Assert.Equal(isDrive, CrossPlatformPath.IsWindowsDrivePath(path));
        Assert.Equal(isUnc, CrossPlatformPath.IsWindowsUncPath(path));
        // IsAnyRootedPath also honours the host OS: a drive-relative path
        // ("C:relative.txt") is rooted on Windows but plain relative on Unix.
        Assert.Equal(isDrive || isUnc || Path.IsPathRooted(path), CrossPlatformPath.IsAnyRootedPath(path));
    }

    [Fact]
    public void ResolveInputPath_NormalizesRelativeBackslashesAndPreservesWindowsAbsoluteOnNonWindows()
    {
        var store = new PipelineStore(_pipelinesDir);
        var expected = Path.Combine(_dataRoot, "samples", "customer-voice", "inbox");
        Assert.Equal(expected, store.ResolveInputPath(@"samples\customer-voice\inbox"));
        Assert.Equal(expected, store.ResolveInputPath("\"samples\\customer-voice\\inbox\""));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(@"C:\Users\alice\inbox", store.ResolveInputPath(@"C:\Users\alice\inbox"));
            Assert.Equal("C:/Users/alice/inbox", store.ResolveInputPath("C:/Users/alice/inbox"));
            Assert.Equal(@"\\server\share\inbox", store.ResolveInputPath(@"\\server\share\inbox"));
        }
    }

    [Fact]
    public void PortableConnectorsAndRunner_ResolveRelativeBackslashesAndPreserveWindowsAbsolute()
    {
        var expected = Path.Combine(_dataRoot, "samples", "book.xlsx");
        Assert.Equal(expected, PortableConnectors.ResolvePath(@"samples\book.xlsx", _dataRoot));
        Assert.Equal(expected, PortableRunner.ResolveInputPath(@"samples\book.xlsx", _dataRoot));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(@"C:\work\book.xlsx", PortableConnectors.ResolvePath(@"C:\work\book.xlsx", _dataRoot));
            Assert.Equal("D:/work/book.xlsx", PortableConnectors.ResolvePath("D:/work/book.xlsx", _dataRoot));
            Assert.Equal(@"\\fileserver\share\book.xlsx", PortableConnectors.ResolvePath(@"\\fileserver\share\book.xlsx", _dataRoot));

            Assert.Equal(@"C:\work\book.xlsx", PortableRunner.ResolveInputPath(@"C:\work\book.xlsx", _dataRoot));
            Assert.Equal(@"\\fileserver\share\book.xlsx", PortableRunner.ResolveInputPath(@"\\fileserver\share\book.xlsx", _dataRoot));
        }
    }

    [Fact]
    public void ChatFileScope_ResolveNormalizesRelativeBackslashesAndRejectsForeignWindowsRooted()
    {
        var scope = ChatFileScope.Create(_profilesDir, _pipelinesDir, null);
        var expected = Path.Combine(_dataRoot, "samples", "voice.csv");
        Assert.Equal(expected, scope.Resolve(@"samples\voice.csv"));

        if (!OperatingSystem.IsWindows())
        {
            var winPath = scope.Resolve(@"C:\Users\alice\secret.txt");
            Assert.Equal(@"C:\Users\alice\secret.txt", winPath);
            Assert.NotNull(scope.CheckRead(winPath));

            var uncPath = scope.Resolve(@"\\server\share\secret.txt");
            Assert.Equal(@"\\server\share\secret.txt", uncPath);
            Assert.NotNull(scope.CheckRead(uncPath));
        }
    }

    [Fact]
    public void ResolveScriptText_ResolvesRelativePathsAgainstDataRoot()
    {
        var scriptDir = Path.Combine(_dataRoot, "scripts");
        Directory.CreateDirectory(scriptDir);
        var scriptPath = Path.Combine(scriptDir, "prep.ps1");
        File.WriteAllText(scriptPath, "Write-Output 'ok'");

        var profileStore = new DecisionProfileStore(_profilesDir);
        var pipelineStore = new PipelineStore(_pipelinesDir);
        var runStore = new PipelineRunStore(_runsDir);
        var execService = new DecisionExecutionService(profileStore, new MockDecisionBackend());
        var service = new PipelineExecutionService(profileStore, execService, pipelineStore, runStore, new ScriptExecutionService());

        Assert.Equal("Write-Output 'ok'", service.ResolveScriptText(null, @"scripts\prep.ps1"));
        Assert.Equal("Write-Output 'ok'", service.ResolveScriptText(null, "scripts/prep.ps1"));
        Assert.Equal("inline", service.ResolveScriptText("inline", @"scripts\prep.ps1"));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Null(service.ResolveScriptText(null, @"C:\missing\prep.ps1"));
            Assert.Null(service.ResolveScriptText(null, @"\\server\share\prep.ps1"));
        }
    }

    [Fact]
    public void PipelinePortableExporter_InlineScript_FindsRelativeBackslashUnderDataRoot()
    {
        var scriptDir = Path.Combine(_dataRoot, "scripts");
        Directory.CreateDirectory(scriptDir);
        File.WriteAllText(Path.Combine(scriptDir, "action.ps1"), "# from dataRoot");

        var pipelineStore = new PipelineStore(_pipelinesDir);
        var profileStore = new DecisionProfileStore(_profilesDir);
        var pipeline = new Decision.Core.Models.PipelineDefinition
        {
            Id = "demo",
            Name = "demo",
            ProfileKey = "test/p",
            Preprocess = new Decision.Core.Models.PipelinePreprocessConfig
            {
                Enabled = true,
                ScriptFile = @"scripts\action.ps1"
            }
        };
        pipelineStore.SavePipeline("demo", pipeline);
        profileStore.SaveProfile("test/p", new Decision.Core.Models.DecisionProfile { Id = "p", Name = "p" });

        var exporter = new PipelinePortableExporter(profileStore, pipelineStore);
        var plan = exporter.Analyze("demo");
        Assert.DoesNotContain(plan.Warnings, w => w.Code == "SCRIPT_FILE_MISSING");
        Assert.Contains(plan.Warnings, w => w.Code == "SCRIPT_FILE_INLINED");
    }
}
