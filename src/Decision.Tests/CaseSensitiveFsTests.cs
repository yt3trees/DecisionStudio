using System.Reflection;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class CaseSensitiveFsTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ds-casefs-{Guid.NewGuid():N}");

    public CaseSensitiveFsTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static DecisionProfile SimpleProfile() => new()
    {
        Id = "p",
        Name = "P",
        Threshold = 0.5,
        Questions = [new DecisionQuestionDef { Name = "ok", Kind = "boolean", Instructions = "Is it OK?" }],
        Routes = [new DecisionRouteDef { Id = "pass", Label = "Pass", Condition = new DecisionRouteCondition { Question = "ok", Operator = "gte", UseProfileThreshold = true } }]
    };

    [Fact]
    public async Task FolderBatchAndPipeline_MatchUppercaseExtensions_AndPreserveDistinctCaseSiblings()
    {
        var folder = Path.Combine(_tempDir, "case-docs");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "report.txt"), "lower");
        File.WriteAllText(Path.Combine(folder, "Report.txt"), "upper");
        File.WriteAllText(Path.Combine(folder, "INVOICE.TXT"), "caps");

        var onDiskFiles = Directory.GetFiles(folder)
            .Select(Path.GetFileName)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        var isCaseSensitiveFs = onDiskFiles.Count(f => string.Equals(f, "report.txt", StringComparison.OrdinalIgnoreCase)) == 2;

        var profiles = new DecisionProfileStore(Path.Combine(_tempDir, "profiles"));
        var pipelines = new PipelineStore(Path.Combine(_tempDir, "pipelines"));
        var runs = new PipelineRunStore(Path.Combine(_tempDir, "history", "pipeline-runs"));

        var decisionService = new DecisionExecutionService(profiles, new MockDecisionBackend());
        var batchResult = await decisionService.ExecuteFolderForDraftAsync("p", SimpleProfile(), new FolderBatchRequest
        {
            FolderPath = folder,
            SearchPattern = "*.txt",
            DryRun = true
        });

        var batchFiles = batchResult.Items.Select(i => i.RelativePath).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Contains("INVOICE.TXT", batchFiles);
        if (isCaseSensitiveFs)
        {
            Assert.Equal(["INVOICE.TXT", "Report.txt", "report.txt"], batchFiles);
        }
        else
        {
            Assert.Equal(2, batchFiles.Length);
            Assert.Contains(batchFiles, f => string.Equals(f, "report.txt", StringComparison.OrdinalIgnoreCase));
        }

        var pipeService = new PipelineExecutionService(profiles, decisionService, pipelines, runs, new ScriptExecutionService());
        var pipeResult = await pipeService.PreprocessAsync(new PipelineDefinition
        {
            Id = "p",
            Name = "P",
            Input = new PipelineInputConfig
            {
                SourceType = "folder",
                FolderPath = folder,
                SearchPattern = "*.txt"
            }
        });
        Assert.True(pipeResult.Success, pipeResult.ErrorMessage);
        var pipeFiles = pipeResult.Records.Select(r => r.Source).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Contains("INVOICE.TXT", pipeFiles);
        if (isCaseSensitiveFs)
        {
            Assert.Equal(["INVOICE.TXT", "Report.txt", "report.txt"], pipeFiles);
        }
        else
        {
            Assert.Equal(2, pipeFiles.Length);
            Assert.Contains(pipeFiles, f => string.Equals(f, "report.txt", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void FindWorkbooks_MatchesUppercaseExtensionOnCaseSensitiveFs()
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

        var inbox = Path.Combine(_tempDir, "inbox");
        Directory.CreateDirectory(inbox);
        File.WriteAllText(Path.Combine(inbox, "BOOK.XLSX"), "xlsx");
        File.WriteAllText(Path.Combine(inbox, "sheet.xlsm"), "xlsm");

        var found = service.FindWorkbooks().OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Equal(["inbox/BOOK.XLSX", "inbox/sheet.xlsm"], found);
    }

    [Fact]
    public void GetSafeAbsolutePath_UsesCaseSensitiveRootBoundaryCheckOutsideWindows()
    {
        if (OperatingSystem.IsWindows()) return;

        var parent = Path.Combine(_tempDir, "Boundary");
        var root = Path.Combine(parent, "profiles");
        var sibling = Path.Combine(parent, "Profiles");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(sibling);

        var profileStore = new DecisionProfileStore(root);
        var pipelineStore = new PipelineStore(root);

        var profileMethod = typeof(DecisionProfileStore).GetMethod("GetSafeAbsolutePath", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pipelineMethod = typeof(PipelineStore).GetMethod("GetSafeAbsolutePath", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Pointing at sibling "../Profiles/evil.json" must be rejected as escaping "profiles/".
        var profileEx = Assert.Throws<TargetInvocationException>(() => profileMethod.Invoke(profileStore, ["../Profiles/evil.json"]));
        Assert.IsType<InvalidOperationException>(profileEx.InnerException);

        var pipelineEx = Assert.Throws<TargetInvocationException>(() => pipelineMethod.Invoke(pipelineStore, ["../Profiles/evil.json"]));
        Assert.IsType<InvalidOperationException>(pipelineEx.InnerException);

        // Passing an absolute path matching only case-insensitively must also be rejected.
        var absSibling = Path.Combine(sibling, "evil.json");
        var profileEx2 = Assert.Throws<TargetInvocationException>(() => profileMethod.Invoke(profileStore, [absSibling]));
        Assert.IsType<InvalidOperationException>(profileEx2.InnerException);

        var pipelineEx2 = Assert.Throws<TargetInvocationException>(() => pipelineMethod.Invoke(pipelineStore, [absSibling]));
        Assert.IsType<InvalidOperationException>(pipelineEx2.InnerException);
    }

    [Fact]
    public void ResolveKey_ReturnsActualOnDiskCasing()
    {
        var profiles = new DecisionProfileStore(Path.Combine(_tempDir, "profiles"));
        var pipelines = new PipelineStore(Path.Combine(_tempDir, "pipelines"));

        profiles.SaveProfile("Sample/MyItem", SimpleProfile());
        pipelines.SavePipeline("Sample/MyItem", new PipelineDefinition { Id = "MyItem", Name = "My Item", ProfileKey = "Sample/MyItem" });

        Assert.Equal("Sample/MyItem", profiles.ResolveProfileKey("sample/myitem"));
        Assert.Equal("Sample/MyItem", pipelines.ResolvePipelineKey("sample/myitem"));
    }
}
