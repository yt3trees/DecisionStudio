using System.Text;
using Decision.Core.Chat;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

/// <summary>
/// The chat may only write where it is allowed. Windows rewrites some path spellings (trailing dots / spaces,
/// alternate data streams), so the same file must not be reachable through a spelling the checks do not recognise.
/// </summary>
public sealed class ChatFileScopeSecurityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "decision-chatscope-" + Guid.NewGuid().ToString("N"));
    private readonly string _profiles;
    private readonly ChatFileService _service;

    public ChatFileScopeSecurityTests()
    {
        _profiles = Path.Combine(_root, "profiles");
        Directory.CreateDirectory(Path.Combine(_profiles, "ops"));
        Directory.CreateDirectory(Path.Combine(_root, "samples"));
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        File.WriteAllText(Path.Combine(_root, ".git", "config"), "[core]");
        File.WriteAllText(Path.Combine(_profiles, "ops", "gate.decision.json"), "{}");
        File.WriteAllText(Path.Combine(_root, "samples", "note.txt"), "hello");
        _service = new ChatFileService(ChatFileScope.Create(_profiles, Path.Combine(_root, "pipelines"), Path.Combine(_root, "attach")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private ChatFilePlan Plan(string path, string content = "x") => _service.Plan(new ChatFileEditRequest { Path = path, Content = content });

    [Theory]
    [InlineData("profiles/ops/gate.decision.json")]
    [InlineData("profiles/ops/gate.DECISION.JSON")]
    [InlineData("profiles/ops/gate.decision.json.")]
    [InlineData("profiles/ops/gate.decision.json ")]
    [InlineData("profiles/ops/gate.decision.json. . ")]
    [InlineData("profiles/ops/gate.decision.json::$DATA")]
    [InlineData("profiles/ops/new.tests.json:x")]
    [InlineData("samples/tool.exe.")]
    [InlineData("samples/tool.exe::$DATA")]
    [InlineData("samples/tool.dll ")]
    public void ReservedOrBlockedFileNamesCannotBeWrittenUnderAnySpelling(string path)
    {
        var plan = Plan(path);
        Assert.NotNull(plan.Error);
        Assert.Equal("{}", File.ReadAllText(Path.Combine(_profiles, "ops", "gate.decision.json")));
    }

    [Theory]
    [InlineData(".git/config")]
    [InlineData(".git./config")]
    [InlineData(".git /config")]
    [InlineData(".GIT/hooks/pre-commit")]
    [InlineData("samples/../.git/config")]
    public void GitFolderCannotBeWrittenUnderAnySpelling(string path)
    {
        Assert.NotNull(Plan(path).Error);
    }

    [Theory]
    [InlineData(".git./config")]
    [InlineData(".GIT/config")]
    [InlineData("samples/bin./x.txt")]
    public void HiddenFoldersCannotBeReadUnderAnySpelling(string path)
    {
        var full = _service.Scope.Resolve(path);
        Assert.NotNull(_service.Scope.CheckRead(full));
    }

    [Fact]
    public void AlternateDataStreamOfAWorkspaceFileIsRefused()
    {
        // Writing "note.txt:hidden" would hide data in a stream the diff review never shows.
        Assert.NotNull(Plan("samples/note.txt:hidden").Error);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("samples/../../outside.txt")]
    [InlineData("profiles/../../outside.txt")]
    public void TraversalOutOfTheWorkspaceIsRefused(string path)
    {
        Assert.NotNull(Plan(path).Error);
    }

    [Theory]
    [InlineData("profiles/ops/gate.decision.json.")]
    [InlineData("profiles/ops/gate.decision.json::$DATA")]
    public void ApplyRefusesASpellingThatWouldOverwriteAProfile(string path)
    {
        var current = ChatFileService.Sha256Hex(File.ReadAllBytes(Path.Combine(_profiles, "ops", "gate.decision.json")));
        foreach (var expected in new[] { "", current })
        {
            var result = _service.Apply(new ChatFileEditRequest { Path = path, Content = "pwned", ExpectedSha256 = expected });
            Assert.False(result.Ok);
        }
        Assert.Equal("{}", File.ReadAllText(Path.Combine(_profiles, "ops", "gate.decision.json")));
    }

    [Fact]
    public void ApplyRefusesToCreateABlockedExecutableThroughAStreamName()
    {
        var result = _service.Apply(new ChatFileEditRequest { Path = "samples/tool.exe::$DATA", Content = "MZ", ExpectedSha256 = "" });
        Assert.False(result.Ok);
        Assert.False(File.Exists(Path.Combine(_root, "samples", "tool.exe")));
    }

    [Fact]
    public void ReadingIsStillAllowedForOrdinaryFilesAndDrivePathsStillWork()
    {
        var full = _service.Scope.Resolve("samples/note.txt");
        Assert.Null(_service.Scope.CheckRead(full));
        Assert.Null(_service.Scope.CheckWrite(full).Error); // the drive's own ':' is not a stream name
    }

    [Fact]
    public void OrdinaryWorkspaceWriteStillWorks()
    {
        var plan = Plan("samples/new.csv", "a,b\n1,2\n");
        Assert.Null(plan.Error);
        Assert.False(plan.Outside);
        var result = _service.Apply(new ChatFileEditRequest { Path = "samples/new.csv", Content = "a,b\n1,2\n", ExpectedSha256 = "" });
        Assert.True(result.Ok, result.Error);
        Assert.True(File.Exists(Path.Combine(_root, "samples", "new.csv")));
    }

    [Theory]
    [InlineData("settings.json")]
    [InlineData("pipeline-secrets.json")]
    [InlineData("guard-endpoint.json")]
    [InlineData("history/guard/2026-12-27.jsonl")]
    [InlineData("history/chat/log.json")]
    [InlineData("samples/../settings.json")]
    [InlineData("samples/../history/guard/2026-12-27.jsonl")]
    public void FilesUnderBaseDirectoryOutsideWorkspaceRootsCannotBeReadOrCopied(string path)
    {
        Directory.CreateDirectory(Path.Combine(_root, "history", "guard"));
        Directory.CreateDirectory(Path.Combine(_root, "history", "chat"));
        File.WriteAllText(Path.Combine(_root, "settings.json"), "{\"apiKey\":\"TOP_SECRET_VALUE\"}");
        File.WriteAllText(Path.Combine(_root, "pipeline-secrets.json"), "{\"tok\":\"TOP_SECRET_VALUE\"}");
        File.WriteAllText(Path.Combine(_root, "guard-endpoint.json"), "{\"token\":\"TOP_SECRET_VALUE\"}");
        File.WriteAllText(Path.Combine(_root, "history", "guard", "2026-12-27.jsonl"), "{\"cmd\":\"TOP_SECRET_VALUE\"}");
        File.WriteAllText(Path.Combine(_root, "history", "chat", "log.json"), "{\"msg\":\"TOP_SECRET_VALUE\"}");

        var full = _service.Scope.Resolve(path);
        Assert.NotNull(_service.Scope.CheckRead(full, path));

        var readJson = System.Text.Json.JsonSerializer.SerializeToElement(_service.Read(path));
        Assert.True(readJson.TryGetProperty("error", out _));
        Assert.DoesNotContain("TOP_SECRET_VALUE", readJson.GetRawText());

        var copyPlan = _service.Plan(new ChatFileEditRequest { Path = "samples/leaked.txt", CopyFrom = path });
        Assert.NotNull(copyPlan.Error);
    }

    [Fact]
    public void ReadingBaseDirectoryOnlyListsWorkspaceRoots()
    {
        File.WriteAllText(Path.Combine(_root, "settings.json"), "{\"apiKey\":\"secret\"}");
        Directory.CreateDirectory(Path.Combine(_root, "history"));

        var readJson = System.Text.Json.JsonSerializer.SerializeToElement(_service.Read("."));
        Assert.False(readJson.TryGetProperty("error", out _));
        Assert.DoesNotContain("settings.json", readJson.GetRawText());
        Assert.DoesNotContain("history", readJson.GetRawText());
        Assert.Contains("samples", readJson.GetRawText());
    }

    [Fact]
    public void SymlinksAreRejectedForReadCopyPlanAndApply()
    {
        var outsideDir = Path.Combine(Path.GetTempPath(), "decision-chatscope-out-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideDir);
        try
        {
            var secretFile = Path.Combine(outsideDir, "secret.txt");
            File.WriteAllText(secretFile, "TOP_SECRET");

            var fileLink = Path.Combine(_root, "samples", "link.txt");
            var dirLink = Path.Combine(_root, "samples", "linkdir");
            var danglingLink = Path.Combine(_root, "samples", "dangling.txt");
            try
            {
                File.CreateSymbolicLink(fileLink, secretFile);
                Directory.CreateSymbolicLink(dirLink, outsideDir);
                File.CreateSymbolicLink(danglingLink, Path.Combine(outsideDir, "not-yet-created.txt"));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return; // Windows without developer mode / symlink privileges
            }

            // Read through file symlink or directory symlink is blocked.
            var readFileLink = System.Text.Json.JsonSerializer.SerializeToElement(_service.Read("samples/link.txt"));
            Assert.True(readFileLink.TryGetProperty("error", out _));
            Assert.DoesNotContain("TOP_SECRET", readFileLink.GetRawText());

            var readDirLink = System.Text.Json.JsonSerializer.SerializeToElement(_service.Read("samples/linkdir/secret.txt"));
            Assert.True(readDirLink.TryGetProperty("error", out _));
            Assert.DoesNotContain("TOP_SECRET", readDirLink.GetRawText());

            // CopyFrom through symlink is blocked.
            var copyFromLink = _service.Plan(new ChatFileEditRequest { Path = "samples/copied.txt", CopyFrom = "samples/link.txt" });
            Assert.NotNull(copyFromLink.Error);

            // Plan & Apply targeting a file symlink, dangling symlink, or file inside symlinked directory are blocked.
            foreach (var target in new[] { "samples/link.txt", "samples/dangling.txt", "samples/linkdir/new.txt" })
            {
                var plan = _service.Plan(new ChatFileEditRequest { Path = target, Content = "pwned" });
                Assert.NotNull(plan.Error);
                var apply = _service.Apply(new ChatFileEditRequest { Path = target, Content = "pwned", ExpectedSha256 = "" });
                Assert.False(apply.Ok);
            }
            Assert.Equal("TOP_SECRET", File.ReadAllText(secretFile));
            Assert.False(File.Exists(Path.Combine(outsideDir, "not-yet-created.txt")));
            Assert.False(File.Exists(Path.Combine(outsideDir, "new.txt")));
        }
        finally
        {
            try { Directory.Delete(outsideDir, recursive: true); } catch { }
        }
    }
}

/// <summary>Store keys map to files: a key must not reach outside the store or alias another key.</summary>
public sealed class StoreKeyValidationTests
{
    [Theory]
    [InlineData("..")]
    [InlineData("a/../b")]
    [InlineData("a/..b")]
    [InlineData("C:/x")]
    [InlineData("a/b:c")]
    [InlineData("   ")]
    [InlineData("/")]
    [InlineData("ops./job")]       // Windows drops the trailing dot: would alias "ops/job"
    [InlineData("ops /job")]       // same for a trailing space
    [InlineData("ops/job.")]
    [InlineData("ops/job. ")]
    public void InvalidOrAliasingKeysAreRejected(string key)
    {
        Assert.Throws<ArgumentException>(() => PipelineStore.ValidateAndNormalizeKey(key));
        Assert.Throws<ArgumentException>(() => DecisionProfileStore.ValidateAndNormalizeKey(key));
    }

    [Theory]
    [InlineData("ops\\job", "ops/job")]
    [InlineData(" ops/job ", "ops/job")] // the whole key is trimmed
    [InlineData("/ops//job/", "ops/job")]
    [InlineData("ops/job.pipeline.json", "ops/job")]
    [InlineData("業務/請求書 チェック", "業務/請求書 チェック")]
    public void PipelineKeysAreNormalized(string raw, string expected)
    {
        Assert.Equal(expected, PipelineStore.ValidateAndNormalizeKey(raw));
    }
}

/// <summary>The shared execution history file: filters, order, limits, trimming and damaged lines.</summary>
public sealed class ExecutionHistoryStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "decision-history-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_dir, "h", "history.jsonl");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static DecisionExecutionResult Result(string profile, string mode = "mock", string route = "allow") => new()
    {
        ProfileKey = profile, Mode = mode, Route = route, RouteLabel = route.ToUpperInvariant(), RouteColor = "success"
    };

    [Fact]
    public void QueryReturnsNewestFirstAndFiltersCaseInsensitively()
    {
        var store = new ExecutionHistoryStore(FilePath);
        store.Record(Result("ops/a"), "text", "first invoice", "playground");
        store.Record(Result("ops/b", "live", "block"), "text", "second", "pipeline", "batch.csv");
        store.Record(Result("ops/a", "live"), "text", "third", "playground");

        Assert.Equal(["third", "second", "first invoice"], store.Query().Select(e => e.ContextText));
        Assert.Equal(["third", "first invoice"], store.Query(new() { ProfileKey = "OPS/A" }).Select(e => e.ContextText));
        Assert.Equal(["third", "second"], store.Query(new() { Mode = "LIVE" }).Select(e => e.ContextText));
        Assert.Equal(["second"], store.Query(new() { Keyword = "BATCH" }).Select(e => e.ContextText));
        Assert.Equal(["second"], store.Query(new() { Keyword = "block" }).Select(e => e.ContextText));
        Assert.Equal(["third"], store.Query(new() { Limit = 1 }).Select(e => e.ContextText));
        Assert.Equal(3, store.Count());
    }

    [Fact]
    public void DamagedLinesAreSkipped()
    {
        var store = new ExecutionHistoryStore(FilePath);
        store.Record(Result("p"), "text", "ok-1", "playground");
        File.AppendAllText(FilePath, "{\"id\":\"broken\", \"contextText\": \"half" + Environment.NewLine + Environment.NewLine);
        store.Record(Result("p"), "text", "ok-2", "playground");
        Assert.Equal(["ok-2", "ok-1"], store.Query().Select(e => e.ContextText));
    }

    [Fact]
    public void LongContextIsTruncatedWithoutSplittingASurrogatePair()
    {
        var store = new ExecutionHistoryStore(FilePath);
        // An emoji (two UTF-16 units) straddles the cut point.
        var text = new string('a', ExecutionHistoryStore.MaxContextChars - 1) + "😀" + "tail";
        var entry = store.Record(Result("p"), "text", text, "playground");
        Assert.True(entry.ContextTruncated);
        Assert.False(char.IsHighSurrogate(entry.ContextText[^1]), "a lone high surrogate was stored");
        var read = Assert.Single(store.Query());
        Assert.DoesNotContain((char)0xFFFD, read.ContextText);
        Assert.False(char.IsHighSurrogate(read.ContextText[^1]));
    }

    [Fact]
    public void HistoryIsTrimmedToTheNewestEntries()
    {
        var store = new ExecutionHistoryStore(FilePath);
        var lines = Enumerable.Range(0, ExecutionHistoryStore.MaxEntries + 150)
            .Select(i => System.Text.Json.JsonSerializer.Serialize(new ExecutionHistoryEntry { ContextText = "old-" + i },
                new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }));
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllLines(FilePath, lines, new UTF8Encoding(false));

        for (var i = 0; i < 200; i++) store.Record(Result("p"), "text", "new-" + i, "playground"); // the 200th append trims

        Assert.Equal(ExecutionHistoryStore.MaxEntries, store.Count());
        var all = store.Query(new() { Limit = ExecutionHistoryStore.MaxEntries });
        Assert.Equal("new-199", all[0].ContextText);
        Assert.DoesNotContain(all, e => e.ContextText == "old-0");
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(FilePath)!, "*.tmp"));
    }

    [Fact]
    public void ConcurrentAppendsAreNotLost()
    {
        var store = new ExecutionHistoryStore(FilePath);
        Parallel.For(0, 100, i => store.Record(Result("p"), "text", "c-" + i, "playground"));
        Assert.Equal(100, store.Count());
    }

    [Fact]
    public void ClearRemovesEverythingAndEmptyPathIsRejected()
    {
        var store = new ExecutionHistoryStore(FilePath);
        store.Record(Result("p"), "text", "x", "playground");
        store.Clear();
        Assert.Equal(0, store.Count());
        Assert.Throws<ArgumentException>(() => new ExecutionHistoryStore(" "));
    }
}
