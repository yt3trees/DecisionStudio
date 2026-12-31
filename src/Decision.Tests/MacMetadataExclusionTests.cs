using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class MacMetadataExclusionTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ds-macmeta-{Guid.NewGuid():N}");

    public MacMetadataExclusionTests() => Directory.CreateDirectory(_tempDir);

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
    public void DefaultExcludePatterns_IncludeMacMetadataAndICloud()
    {
        var folderReq = new FolderBatchRequest();
        var pipeInput = new PipelineInputConfig();
        Assert.Contains(".DS_Store", folderReq.ExcludePattern);
        Assert.Contains("._*", folderReq.ExcludePattern);
        Assert.Contains("*.icloud", folderReq.ExcludePattern);
        Assert.Contains(".DS_Store", pipeInput.ExcludePattern);
        Assert.Contains("._*", pipeInput.ExcludePattern);
        Assert.Contains("*.icloud", pipeInput.ExcludePattern);
    }

    [Fact]
    public void FindWorkbooks_ExcludesAppleDoubleAndOfficeLockFiles()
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
        File.WriteAllText(Path.Combine(inbox, "book.xlsx"), "real");
        File.WriteAllText(Path.Combine(inbox, "._book.xlsx"), "appledouble");
        File.WriteAllText(Path.Combine(inbox, "~$book.xlsx"), "lock");

        var found = service.FindWorkbooks();
        Assert.Equal(["inbox/book.xlsx"], found);
    }

    [Theory]
    [InlineData("*", "")]
    [InlineData("*.txt;*.pdf", "*.bak")]
    public async Task ExecuteFolderForDraftAsync_ExcludesMacMetadataAndWarnsOnICloud(string searchPattern, string excludePattern)
    {
        var folder = Path.Combine(_tempDir, "docs");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "normal.txt"), "hello world");
        File.WriteAllText(Path.Combine(folder, ".DS_Store"), "finder");
        File.WriteAllText(Path.Combine(folder, "._invoice.pdf"), "appledouble");
        File.WriteAllText(Path.Combine(folder, ".report.pdf.icloud"), "placeholder");

        var profiles = new DecisionProfileStore(Path.Combine(_tempDir, "profiles"));
        var service = new DecisionExecutionService(profiles, new MockDecisionBackend());
        var result = await service.ExecuteFolderForDraftAsync("p", SimpleProfile(), new FolderBatchRequest
        {
            FolderPath = folder,
            SearchPattern = searchPattern,
            ExcludePattern = excludePattern,
            DryRun = true
        });

        Assert.Equal(["normal.txt"], result.Items.Select(i => i.RelativePath).ToArray());
        Assert.NotNull(result.Warnings);
        Assert.Contains(result.Warnings!, w => w.Contains(".report.pdf.icloud", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PipelinePreprocess_ExcludesMacMetadataAndLogsICloudWarning()
    {
        var folder = Path.Combine(_tempDir, "pipe-docs");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "normal.txt"), "hello world");
        File.WriteAllText(Path.Combine(folder, ".DS_Store"), "finder");
        File.WriteAllText(Path.Combine(folder, "._invoice.pdf"), "appledouble");
        File.WriteAllText(Path.Combine(folder, ".report.pdf.icloud"), "placeholder");

        var profiles = new DecisionProfileStore(Path.Combine(_tempDir, "profiles"));
        var pipelines = new PipelineStore(Path.Combine(_tempDir, "pipelines"));
        var runs = new PipelineRunStore(Path.Combine(_tempDir, "history", "pipeline-runs"));
        var service = new PipelineExecutionService(
            profiles,
            new DecisionExecutionService(profiles, new MockDecisionBackend()),
            pipelines,
            runs,
            new ScriptExecutionService());

        var result = await service.PreprocessAsync(new PipelineDefinition
        {
            Id = "p",
            Name = "P",
            Input = new PipelineInputConfig
            {
                SourceType = "folder",
                FolderPath = folder,
                SearchPattern = "*",
                ExcludePattern = "" // Even empty exclude pattern must exclude macOS metadata.
            }
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, result.RecordCount);
        Assert.Equal("normal.txt", result.Records[0].Source);
        Assert.Contains(result.Logs, l => l.Level == "warn" && l.Message.Contains(".report.pdf.icloud", StringComparison.OrdinalIgnoreCase));
    }
}
