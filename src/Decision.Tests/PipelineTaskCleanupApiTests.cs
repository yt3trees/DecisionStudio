using System.Net.Http.Json;
using System.Text.Json;
using Decision.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Decision.Tests;

/// <summary>Deleting or re-keying a pipeline must remove its old Windows task (faked here: the real Task Scheduler is never touched).</summary>
public sealed class PipelineTaskCleanupApiTests : IDisposable
{
    private sealed class FakeCleaner : IPipelineTaskCleaner
    {
        public List<string> Keys { get; } = [];
        public bool Throws { get; set; }
        public PipelineTaskCleanup RemoveForKeys(IReadOnlyCollection<string> pipelineKeys)
        {
            Keys.AddRange(pipelineKeys);
            return Throws
                ? new PipelineTaskCleanup(0, ["access denied"])
                : new PipelineTaskCleanup(pipelineKeys.Count, []);
        }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "decision-task-cleanup-" + Guid.NewGuid().ToString("N"));
    private readonly FakeCleaner _cleaner = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public PipelineTaskCleanupApiTests()
    {
        Directory.CreateDirectory(_dir);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ProfilesDir", _dir)
                .UseSetting("HistoryFile", Path.Combine(_dir, "history.jsonl"))
                .UseSetting("SettingsFile", Path.Combine(_dir, "settings.json"));
            builder.ConfigureServices(s => s.AddSingleton<IPipelineTaskCleaner>(_cleaner));
        });
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private async Task SaveAsync(string key)
    {
        using var response = await _client.PutAsJsonAsync("/api/pipelines/" + key, new { name = key });
        response.EnsureSuccessStatusCode();
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonDocument.Parse(text).RootElement;
    }

    [Fact]
    public async Task DeletingAPipelineRemovesItsTask()
    {
        await SaveAsync("ops/job");
        var body = await ReadAsync(await _client.DeleteAsync("/api/pipelines/ops/job"));
        Assert.Equal(["ops/job"], _cleaner.Keys);
        Assert.True(body.GetProperty("windowsTaskRemoved").GetBoolean());
        Assert.False(body.TryGetProperty("windowsTaskWarning", out _));
    }

    [Fact]
    public async Task DeletingAMissingPipelineDoesNotTouchTasks()
    {
        using var response = await _client.DeleteAsync("/api/pipelines/ops/none");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(_cleaner.Keys);
    }

    [Fact]
    public async Task CleanupFailureDoesNotFailTheDeleteAndIsReportedAsWarning()
    {
        _cleaner.Throws = true;
        await SaveAsync("ops/job");
        var body = await ReadAsync(await _client.DeleteAsync("/api/pipelines/ops/job"));
        Assert.True(body.GetProperty("deleted").GetBoolean());
        Assert.False(body.GetProperty("windowsTaskRemoved").GetBoolean());
        Assert.Equal("access denied", body.GetProperty("windowsTaskWarning").GetString());
    }

    [Fact]
    public async Task MovingToANewKeyRemovesTheOldKeysTask()
    {
        await SaveAsync("ops/job");
        var body = await ReadAsync(await _client.PostAsJsonAsync("/api/pipelines/move",
            new { sourceKey = "ops/job", targetKey = "ops/renamed" }));
        Assert.Equal(["ops/job"], _cleaner.Keys);
        Assert.True(body.GetProperty("windowsTaskRemoved").GetBoolean());
    }

    [Fact]
    public async Task FolderDeleteAndRenameRemoveTasksOfEveryContainedPipeline()
    {
        await SaveAsync("team/a");
        await SaveAsync("team/sub/b");
        await SaveAsync("other/c");

        await ReadAsync(await _client.PostAsJsonAsync("/api/pipeline-folders/rename",
            new { sourcePath = "team", targetPath = "squad" }));
        Assert.Equal(["team/a", "team/sub/b"], _cleaner.Keys.Order().ToArray());

        _cleaner.Keys.Clear();
        var body = await ReadAsync(await _client.DeleteAsync("/api/pipeline-folders?path=squad&recursive=true"));
        Assert.True(body.GetProperty("windowsTaskRemoved").GetBoolean());
        // Keys are captured before the folder is touched, so they are the keys that were registered under (the renamed) squad.
        Assert.Equal(["squad/a", "squad/sub/b"], _cleaner.Keys.Order().ToArray());
        Assert.DoesNotContain("other/c", _cleaner.Keys);
    }
}
