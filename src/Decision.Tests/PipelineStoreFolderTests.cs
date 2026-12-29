using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class PipelineStoreFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ds-pipe-folders-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static PipelineDefinition Sample(string name) => new() { Name = name, ProfileKey = "p" };

    [Fact]
    public void ListFolders_IncludesEmptyAndNestedFolders()
    {
        var store = new PipelineStore(_root);
        store.CreateFolder("ops/daily");
        store.SavePipeline("security/gate", Sample("Gate"));

        Assert.Equal(["ops", "ops/daily", "security"], store.ListFolders());
    }

    [Fact]
    public void MovePipeline_MovesFileAndUpdatesId()
    {
        var store = new PipelineStore(_root);
        store.SavePipeline("old", Sample("Old"));

        var moved = store.MovePipeline("old", "team/renamed");

        Assert.Equal("team/renamed", moved.PipelineKey);
        Assert.Equal("team", moved.FolderPath);
        Assert.Equal("renamed", moved.Pipeline.Id);
        Assert.Null(store.GetPipeline("old"));
        Assert.Single(store.ListAllPipelines());
    }

    [Fact]
    public void MovePipeline_SameName_KeepsFileContentUntouched()
    {
        var store = new PipelineStore(_root);
        const string json = "{\n  \"id\": \"keep\",\n  \"name\": \"日本語の名前\",\n  \"profileKey\": \"p\"\n}";
        File.WriteAllText(Path.Combine(_root, "keep.pipeline.json"), json);

        store.MovePipeline("keep", "team/keep");

        Assert.Equal(json, File.ReadAllText(Path.Combine(_root, "team", "keep.pipeline.json")));
        Assert.False(File.Exists(Path.Combine(_root, "keep.pipeline.json")));
    }

    [Fact]
    public void MovePipeline_RejectsExistingTarget()
    {
        var store = new PipelineStore(_root);
        store.SavePipeline("a", Sample("A"));
        store.SavePipeline("b", Sample("B"));

        Assert.Throws<InvalidOperationException>(() => store.MovePipeline("a", "b"));
    }

    [Fact]
    public void RenameFolder_MovesContainedPipelines()
    {
        var store = new PipelineStore(_root);
        store.SavePipeline("old/x", Sample("X"));

        store.RenameFolder("old", "new/sub");

        Assert.NotNull(store.GetPipeline("new/sub/x"));
        Assert.DoesNotContain("old", store.ListFolders());
    }

    [Fact]
    public void RenameFolder_RejectsMoveIntoItself()
    {
        var store = new PipelineStore(_root);
        store.CreateFolder("a");

        Assert.Throws<InvalidOperationException>(() => store.RenameFolder("a", "a/b"));
    }

    [Fact]
    public void DeleteFolder_RecursiveRemovesPipelines()
    {
        var store = new PipelineStore(_root);
        store.SavePipeline("tmp/x", Sample("X"));

        Assert.True(store.DeleteFolder("tmp", recursive: true));
        Assert.Empty(store.ListAllPipelines());
        Assert.False(store.DeleteFolder("tmp", recursive: true));
    }

    [Fact]
    public void FolderPaths_CannotEscapeRoot()
    {
        var store = new PipelineStore(_root);

        Assert.ThrowsAny<ArgumentException>(() => store.CreateFolder("../outside"));
    }

    [Fact]
    public void CorruptPipelineJson_IsSkippedWithoutBreakingListAll()
    {
        var store = new PipelineStore(_root);
        store.SavePipeline("ops/valid", Sample("Valid"));
        Directory.CreateDirectory(Path.Combine(_root, "ops"));
        File.WriteAllText(Path.Combine(_root, "ops", "corrupt.pipeline.json"), "{ invalid json");

        var all = store.ListAllPipelines();
        Assert.Equal(["ops/valid"], all.Select(p => p.PipelineKey));
        Assert.Null(store.GetPipeline("ops/corrupt"));
        Assert.NotNull(store.GetPipeline("ops/valid"));
        Assert.Equal("ops/valid", store.ResolvePipelineKey("valid"));
    }
}
