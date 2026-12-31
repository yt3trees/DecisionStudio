using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Decision.Core.Chat;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Core.Work;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Decision.Tests;

public sealed class HistoryRetentionTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ds-retention-{Guid.NewGuid():N}");

    public HistoryRetentionTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void OcrCacheStore_EvictsOldestByEntryCountByteCapAndAge_AndRemovesStaleTmp()
    {
        var dir = Path.Combine(_tempDir, "ocr-cache");
        var store = new OcrCacheStore(dir, maxEntries: 2, maxTotalBytes: 1024 * 1024, maxAge: TimeSpan.FromDays(30));

        Assert.True(store.Write("k1", new OcrCacheEntry { Text = "first" }));
        File.SetLastWriteTimeUtc(Path.Combine(dir, "k1.json"), DateTime.UtcNow.AddMinutes(-30));

        Assert.True(store.Write("k2", new OcrCacheEntry { Text = "second" }));
        File.SetLastWriteTimeUtc(Path.Combine(dir, "k2.json"), DateTime.UtcNow.AddMinutes(-20));

        var staleTmp = Path.Combine(dir, "stale.json.1234.tmp");
        File.WriteAllText(staleTmp, "partial");
        File.SetLastWriteTimeUtc(staleTmp, DateTime.UtcNow.AddHours(-2));

        Assert.True(store.Write("k3", new OcrCacheEntry { Text = "third" }));

        Assert.False(store.TryRead("k1", out _));
        Assert.True(store.TryRead("k2", out _));
        Assert.True(store.TryRead("k3", out _));
        Assert.False(File.Exists(staleTmp));

        // Byte cap eviction.
        var bigText = new string('x', 500);
        var byteStore = new OcrCacheStore(dir, maxEntries: 10, maxTotalBytes: 700, maxAge: TimeSpan.FromDays(30));
        Assert.True(byteStore.Write("b1", new OcrCacheEntry { Text = bigText }));
        File.SetLastWriteTimeUtc(Path.Combine(dir, "b1.json"), DateTime.UtcNow.AddMinutes(-10));
        Assert.True(byteStore.Write("b2", new OcrCacheEntry { Text = bigText }));

        Assert.False(byteStore.TryRead("b1", out _));
        Assert.True(byteStore.TryRead("b2", out _));

        // Age eviction.
        File.SetLastWriteTimeUtc(Path.Combine(dir, "b2.json"), DateTime.UtcNow.AddDays(-60));
        var (removed, _) = byteStore.Prune(maxAge: TimeSpan.FromDays(30));
        Assert.True(removed >= 1);
        Assert.False(byteStore.TryRead("b2", out _));
    }

    [Fact]
    public async Task QuickInput_PrunesExpiredAndExcess_StrictlyPreservingOpenReviewFolders()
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

        var pipeline = new PipelineDefinition { Id = "p", Name = "P", Input = new PipelineInputConfig { SourceType = "folder" } };
        var oldProtected = Path.GetDirectoryName(await service.StageQuickInputAsync(pipeline, [new() { Name = "a.txt", Data = [1] }]))!;
        var oldUnreferenced = Path.GetDirectoryName(await service.StageQuickInputAsync(pipeline, [new() { Name = "b.txt", Data = [2] }]))!;
        var oldClosedRef = Path.GetDirectoryName(await service.StageQuickInputAsync(pipeline, [new() { Name = "c.txt", Data = [3] }]))!;
        var recent = Path.GetDirectoryName(await service.StageQuickInputAsync(pipeline, [new() { Name = "d.txt", Data = [4] }]))!;

        Directory.SetLastWriteTimeUtc(oldProtected, DateTime.UtcNow.AddDays(-30));
        Directory.SetLastWriteTimeUtc(oldUnreferenced, DateTime.UtcNow.AddDays(-30));
        Directory.SetLastWriteTimeUtc(oldClosedRef, DateTime.UtcNow.AddDays(-30));

        // Open review batch referencing oldProtected.
        service.Reviews.Add(new ReviewBatch
        {
            RunId = "run-open",
            Timestamp = DateTimeOffset.Now,
            PipelineKey = "p",
            PipelineName = "P",
            Mode = "live",
            Pipeline = new PipelineDefinition
            {
                Input = new PipelineInputConfig { FolderPath = Path.Combine(oldProtected, "input") }
            },
            Items = [new ReviewItem { Id = "r1", Status = ReviewStatus.Pending, AiRoute = "review" }]
        });

        // Closed review batch referencing oldClosedRef (may be pruned).
        service.Reviews.Add(new ReviewBatch
        {
            RunId = "run-closed",
            Timestamp = DateTimeOffset.Now,
            PipelineKey = "p",
            PipelineName = "P",
            Mode = "live",
            Pipeline = new PipelineDefinition
            {
                Input = new PipelineInputConfig { FolderPath = Path.Combine(oldClosedRef, "input") }
            },
            Items = [new ReviewItem { Id = "r1", Status = ReviewStatus.Resolved, AiRoute = "review", FinalRoute = "review" }]
        });

        var (removed, _) = service.PruneQuickInput(maxAge: TimeSpan.FromDays(14), maxFolders: 10);

        Assert.Equal(2, removed);
        Assert.True(Directory.Exists(oldProtected));
        Assert.False(Directory.Exists(oldUnreferenced));
        Assert.False(Directory.Exists(oldClosedRef));
        Assert.True(Directory.Exists(recent));

        var usage = service.GetQuickInputUsage();
        Assert.Equal(2, usage.Folders);
        Assert.Equal(1, usage.ProtectedFolders);

        // Fail-safe: unreadable review batch skips pruning.
        File.WriteAllText(Path.Combine(service.Reviews.RootDirectory, "corrupt.json"), "{not-json");
        var (skippedRemoved, _) = service.PruneQuickInput(maxAge: TimeSpan.Zero, maxFolders: 0);
        Assert.Equal(0, skippedRemoved);
        Assert.True(Directory.Exists(recent));
    }

    [Fact]
    public void DeleteProfileAndPipeline_CleansVersions_WhileMovePreservesVersions()
    {
        var profiles = new DecisionProfileStore(Path.Combine(_tempDir, "profiles"));
        var pipelines = new PipelineStore(Path.Combine(_tempDir, "pipelines"));
        var runs = new PipelineRunStore(Path.Combine(_tempDir, "history", "pipeline-runs"));
        var versions = DefinitionVersionStore.Attach(profiles, pipelines, runs);

        profiles.SaveProfile("ops/a", new DecisionProfile { Id = "a", Name = "A" });
        Assert.NotEmpty(versions.List(DefinitionVersionStore.ProfileKind, "ops/a"));

        profiles.MoveProfile("ops/a", "ops/b");
        Assert.Empty(versions.List(DefinitionVersionStore.ProfileKind, "ops/a"));
        Assert.NotEmpty(versions.List(DefinitionVersionStore.ProfileKind, "ops/b"));

        Assert.True(profiles.DeleteProfile("ops/b"));
        Assert.Empty(versions.List(DefinitionVersionStore.ProfileKind, "ops/b"));

        pipelines.SavePipeline("ops/p1", new PipelineDefinition { Id = "p1", Name = "P1" });
        Assert.NotEmpty(versions.List(DefinitionVersionStore.PipelineKind, "ops/p1"));

        pipelines.MovePipeline("ops/p1", "ops/p2");
        Assert.Empty(versions.List(DefinitionVersionStore.PipelineKind, "ops/p1"));
        Assert.NotEmpty(versions.List(DefinitionVersionStore.PipelineKind, "ops/p2"));

        Assert.True(pipelines.DeletePipeline("ops/p2"));
        Assert.Empty(versions.List(DefinitionVersionStore.PipelineKind, "ops/p2"));
    }

    [Fact]
    public async Task DeleteChatSession_DeletesExclusiveAttachmentsOnly_AndStorageCleanupPreservesAskAndChat()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var chatDir = Path.Combine(_tempDir, "history", "chat");
        var settingsPath = Path.Combine(_tempDir, "settings.json");

        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
                builder.UseSetting("ProfilesDir", profilesDir)
                    .UseSetting("HistoryFile", Path.Combine(_tempDir, "history", "execution-history.jsonl"))
                    .UseSetting("SettingsFile", settingsPath)
                    .UseSetting("ChatDir", chatDir));
        using var http = factory.CreateClient();

        var attachRoot = Path.Combine(chatDir, "attachments");
        var exclusiveDir = Path.Combine(attachRoot, "20261201-000001-aaaaaa");
        var sharedDir = Path.Combine(attachRoot, "20261201-000002-bbbbbb");
        Directory.CreateDirectory(exclusiveDir);
        Directory.CreateDirectory(sharedDir);
        var exclusiveFile = Path.Combine(exclusiveDir, "only-c1.txt");
        var sharedFile = Path.Combine(sharedDir, "shared.txt");
        File.WriteAllText(exclusiveFile, "only in chat 1");
        File.WriteAllText(sharedFile, "shared between chat 1 and 2");

        var logs = new ChatLogStore(chatDir);
        logs.Append("chat-1", new { kind = "meta", title = "Chat 1", backend = "mock" });
        logs.Append("chat-1", new
        {
            kind = "user",
            text = "hi",
            attachments = new[]
            {
                new { name = "only-c1.txt", path = exclusiveFile, size = 14 },
                new { name = "shared.txt", path = sharedFile, size = 26 }
            }
        });
        logs.Append("chat-2", new { kind = "meta", title = "Chat 2", backend = "mock" });
        logs.Append("chat-2", new
        {
            kind = "user",
            text = "hello",
            attachments = new[] { new { name = "shared.txt", path = sharedFile, size = 26 } }
        });

        // Also seed ask data and ocr-cache data.
        var askDir = Path.Combine(_tempDir, "history", "ask", "20261201-000001-cccccc");
        Directory.CreateDirectory(askDir);
        File.WriteAllText(Path.Combine(askDir, "work.json"), "{}");
        var ocrDir = Path.Combine(_tempDir, "history", "ocr-cache");
        new OcrCacheStore(ocrDir).Write("old-key", new OcrCacheEntry { Text = "cached" });
        File.SetLastWriteTimeUtc(Path.Combine(ocrDir, "old-key.json"), DateTime.UtcNow.AddDays(-120));

        // Delete chat-1 -> removes exclusiveDir, keeps sharedDir.
        var delResp = await http.DeleteAsync("/api/chat/sessions/chat-1");
        Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);
        Assert.False(Directory.Exists(exclusiveDir));
        Assert.True(Directory.Exists(sharedDir));

        // Storage usage & cleanup never delete ask or remaining chat data.
        var usageResp = await http.GetFromJsonAsync<JsonElement>("/api/storage/usage");
        Assert.True(usageResp.GetProperty("ocrCache").GetProperty("entries").GetInt32() >= 1);
        Assert.True(usageResp.GetProperty("chat").GetProperty("bytes").GetInt64() > 0);
        Assert.True(usageResp.GetProperty("ask").GetProperty("bytes").GetInt64() > 0);

        var cleanupResp = await http.PostAsJsonAsync("/api/storage/cleanup", new { });
        Assert.Equal(HttpStatusCode.OK, cleanupResp.StatusCode);
        var cleanupJson = await cleanupResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, cleanupJson.GetProperty("ocrCache").GetProperty("removed").GetInt32());

        Assert.True(Directory.Exists(askDir));
        Assert.True(File.Exists(Path.Combine(chatDir, "chat-2.jsonl")));
        Assert.True(Directory.Exists(sharedDir));
    }
}
