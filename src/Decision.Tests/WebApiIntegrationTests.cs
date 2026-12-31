using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Decision.Core.Models;
using Decision.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Decision.Tests;

public sealed class WebApiIntegrationTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(
        Path.GetTempPath(),
        "decision-web-api-tests-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public WebApiIntegrationTests()
    {
        Directory.CreateDirectory(_tempDirectory);
        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
                builder.UseSetting("ProfilesDir", _tempDirectory)
                    .UseSetting("HistoryFile", Path.Combine(_tempDirectory, "history.jsonl"))
                    .UseSetting("SettingsFile", Path.Combine(_tempDirectory, "settings.json")));
        _client = _factory.CreateClient();
    }

    [Fact]
    public async Task RootIndexFallback_DisablesCachingSoUpdatesApplyWithoutManualReload()
    {
        using var response = await _client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(response.Headers.CacheControl);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.True(response.Headers.CacheControl!.NoCache);
    }

    [Fact]
    public async Task GatePreview_ComparesSavedAndDraftWithoutRunningTheModel()
    {
        var profile = CreateProfile();
        profile.Threshold = 0.85;
        profile.Routes[0].Condition.UseProfileThreshold = false;
        profile.Routes[0].Condition.UseProfileWarnThreshold = true;
        using var response = await _client.PostAsJsonAsync("/api/gate-preview", new
        {
            profile,
            savedThreshold = 0.75,
            savedWarnBand = 0.15,
            rows = new object[]
            {
                new { answers = new[] { new { name = "needsReview", kind = "boolean", probability = 0.68 } },
                      test = new { id = "TC-03", expectedRoute = "approve" } },
                new { answers = new[] { new { name = "needsReview", kind = "boolean", probability = 0.70 } } }
            }
        });
        var rows = await ReadJsonAsync(response);
        Assert.Equal("approve", rows[0].GetProperty("savedRoute").GetString());
        Assert.Equal("reject", rows[0].GetProperty("outcome").GetProperty("routeId").GetString());
        Assert.Equal("fail", rows[0].GetProperty("status").GetString());
        Assert.Equal("approve", rows[1].GetProperty("outcome").GetProperty("routeId").GetString());
        Assert.False(File.Exists(Path.Combine(_tempDirectory, "history.jsonl")));
    }

    [Fact]
    public async Task ApiContracts_CreateRunMoveAndDeleteProfile()
    {
        const string sourceKey = "engineering/pr-review/review-gate";
        const string movedKey = "operations/review-gate";

        using var initialTreeResponse = await _client.GetAsync("/api/tree");
        var initialTree = await ReadJsonAsync(initialTreeResponse);
        Assert.Equal(JsonValueKind.Array, initialTree.ValueKind);
        Assert.Equal(0, initialTree.GetArrayLength());

        using var folderResponse = await _client.PostAsJsonAsync(
            "/api/folders",
            new { path = "engineering/pr-review" });
        var folderResult = await ReadJsonAsync(folderResponse);
        Assert.Equal(
            "engineering/pr-review",
            folderResult.GetProperty("path").GetString());
        var engineering = Assert.Single(
            folderResult.GetProperty("tree").EnumerateArray());
        var prReview = Assert.Single(engineering.GetProperty("children").EnumerateArray());
        Assert.Equal("engineering/pr-review", prReview.GetProperty("path").GetString());

        var profile = CreateProfile();
        var testSuite = new DecisionTestSuite
        {
            ProfileId = profile.Id,
            Cases =
            [
                new DecisionTestCase
                {
                    Id = "TC-01",
                    Name = "High risk review",
                    ExpectedRoute = "approve",
                    MockAnswers =
                    [
                        new DecisionAnswerDto
                        {
                            Kind = "boolean",
                            Name = "needsReview",
                            Probability = 0.92
                        }
                    ]
                }
            ]
        };

        using var putResponse = await _client.PutAsJsonAsync(
            $"/api/profiles/{sourceKey}",
            new
            {
                profile,
                testSuite
            });
        var putResult = await ReadJsonAsync(putResponse);
        Assert.Equal(
            sourceKey,
            putResult
                .GetProperty("document")
                .GetProperty("profileKey")
                .GetString());

        using var getResponse = await _client.GetAsync(
            $"/api/profiles/{sourceKey}");
        var stored = await ReadJsonAsync(getResponse);
        Assert.Equal(sourceKey, stored.GetProperty("profileKey").GetString());
        Assert.Equal(
            "review-gate",
            stored.GetProperty("profile").GetProperty("id").GetString());
        Assert.Equal(
            1,
            stored.GetProperty("testSuite").GetProperty("cases").GetArrayLength());

        using var executeResponse = await _client.PostAsJsonAsync(
            $"/api/execute/{sourceKey}",
            new DecisionExecutionRequest
            {
                ContextKind = "text",
                ContextText = "Review this high-impact change.",
                Mode = "mock",
                MockAnswers =
                [
                    new DecisionAnswerDto
                    {
                        Kind = "boolean",
                        Name = "needsReview",
                        Probability = 0.92
                    }
                ]
            });
        var execution = await ReadJsonAsync(executeResponse);
        Assert.Equal("mock", execution.GetProperty("mode").GetString());
        Assert.Equal("approve", execution.GetProperty("route").GetString());
        Assert.Equal(sourceKey, execution.GetProperty("profileKey").GetString());

        using var testRunResponse = await _client.PostAsJsonAsync(
            $"/api/test-run/{sourceKey}",
            new
            {
                mode = "mock"
            });
        var testRun = await ReadJsonAsync(testRunResponse);
        Assert.Equal(sourceKey, testRun.GetProperty("profileKey").GetString());
        Assert.Equal(1, testRun.GetProperty("passed").GetInt32());
        Assert.Equal(0, testRun.GetProperty("warned").GetInt32());
        Assert.Equal(0, testRun.GetProperty("failed").GetInt32());
        Assert.Equal(0, testRun.GetProperty("errors").GetInt32());

        using var moveResponse = await _client.PostAsJsonAsync(
            "/api/profiles/move",
            new
            {
                sourceKey,
                targetKey = movedKey
            });
        var moveResult = await ReadJsonAsync(moveResponse);
        Assert.Equal(
            movedKey,
            moveResult
                .GetProperty("document")
                .GetProperty("profileKey")
                .GetString());

        using var oldProfileResponse = await _client.GetAsync(
            $"/api/profiles/{sourceKey}");
        Assert.Equal(HttpStatusCode.NotFound, oldProfileResponse.StatusCode);

        using var movedProfileResponse = await _client.GetAsync(
            $"/api/profiles/{movedKey}");
        var movedProfile = await ReadJsonAsync(movedProfileResponse);
        Assert.Equal(movedKey, movedProfile.GetProperty("profileKey").GetString());

        using var deleteResponse = await _client.DeleteAsync(
            $"/api/profiles/{movedKey}");
        var deleteResult = await ReadJsonAsync(deleteResponse);
        Assert.True(deleteResult.GetProperty("deleted").GetBoolean());
        Assert.False(
            File.Exists(
                Path.Combine(
                    _tempDirectory,
                    "operations",
                    "review-gate.decision.json")));
        Assert.False(
            File.Exists(
                Path.Combine(
                    _tempDirectory,
                    "operations",
                    "review-gate.tests.json")));

        using var deletedProfileResponse = await _client.GetAsync(
            $"/api/profiles/{movedKey}");
        Assert.Equal(HttpStatusCode.NotFound, deletedProfileResponse.StatusCode);
    }

    [Fact]
    public async Task DraftEndpointsAndManual_WorkWithoutSavingProfile()
    {
        var draftProfile = CreateProfile();
        draftProfile.Threshold = 0.80;

        using var execDraftRes = await _client.PostAsJsonAsync(
            "/api/execute-draft",
            new
            {
                profileKey = "draft/unsaved-gate",
                profile = draftProfile,
                contextKind = "text",
                contextText = "Urgent database migration",
                mode = "mock",
                mockAnswers = new[]
                {
                    new DecisionAnswerDto
                    {
                        Kind = "boolean",
                        Name = "needsReview",
                        Probability = 0.85
                    }
                }
            });
        var execDraft = await ReadJsonAsync(execDraftRes);
        Assert.Equal("approve", execDraft.GetProperty("route").GetString());
        Assert.Equal("draft/unsaved-gate", execDraft.GetProperty("profileKey").GetString());

        using var testDraftRes = await _client.PostAsJsonAsync(
            "/api/test-run-draft",
            new
            {
                profileKey = "draft/unsaved-gate",
                profile = draftProfile,
                testSuite = new DecisionTestSuite
                {
                    ProfileId = draftProfile.Id,
                    Cases =
                    [
                        new DecisionTestCase
                        {
                            Id = "TC-01",
                            Name = "Above threshold",
                            ExpectedRoute = "approve",
                            MockAnswers =
                            [
                                new DecisionAnswerDto
                                {
                                    Kind = "boolean",
                                    Name = "needsReview",
                                    Probability = 0.88
                                }
                            ]
                        }
                    ]
                },
                mode = "mock"
            });
        var testDraft = await ReadJsonAsync(testDraftRes);
        Assert.Equal(1, testDraft.GetProperty("passed").GetInt32());
        Assert.Equal(0, testDraft.GetProperty("failed").GetInt32());

        using var manualRes = await _client.GetAsync("/manual");
        Assert.Equal(HttpStatusCode.OK, manualRes.StatusCode);
        var manualHtml = await manualRes.Content.ReadAsStringAsync();
        Assert.Contains("Decision Studio", manualHtml);
    }

    [Fact]
    public async Task ExecuteFolderDraft_AppliesFiltersExcludeAndDryRun()
    {
        var folder = Path.Combine(_tempDirectory, "logs-batch");
        var sub = Path.Combine(folder, "sub");
        Directory.CreateDirectory(sub);

        File.WriteAllText(Path.Combine(folder, "prod-error.log"), "ERROR: Delete production table now.");
        File.WriteAllText(Path.Combine(folder, "small.log"), "OK");
        File.WriteAllText(Path.Combine(sub, "nested-error.log"), "ERROR: Drop staging index.");
        File.WriteAllText(Path.Combine(sub, "ignore-me.bak.log"), "ERROR: Ignored backup.");

        var draftProfile = CreateProfile();

        using var previewRes = await _client.PostAsJsonAsync(
            "/api/execute-folder-draft",
            new
            {
                profileKey = "draft/logs",
                profile = draftProfile,
                folderPath = folder,
                searchPattern = "*.log",
                excludePattern = "*.bak.*",
                includeSubdirectories = true,
                minSizeBytes = 10,
                contentContains = "ERROR",
                dryRun = true,
                mode = "mock"
            });
        var preview = await ReadJsonAsync(previewRes);
        Assert.True(preview.GetProperty("dryRun").GetBoolean());
        Assert.Equal(2, preview.GetProperty("processedCount").GetInt32());
        Assert.Equal(2, preview.GetProperty("filteredOutCount").GetInt32());

        using var runRes = await _client.PostAsJsonAsync(
            "/api/execute-folder-draft",
            new
            {
                profileKey = "draft/logs",
                profile = draftProfile,
                folderPath = folder,
                searchPattern = "*.log",
                excludePattern = "*.bak.*",
                includeSubdirectories = true,
                minSizeBytes = 10,
                contentContains = "ERROR",
                dryRun = false,
                mode = "mock"
            });
        var batch = await ReadJsonAsync(runRes);
        Assert.False(batch.GetProperty("dryRun").GetBoolean());
        Assert.Equal(2, batch.GetProperty("processedCount").GetInt32());
        Assert.Equal(0, batch.GetProperty("errorCount").GetInt32());
        Assert.Equal(2, batch.GetProperty("items").GetArrayLength());
        Assert.All(batch.GetProperty("items").EnumerateArray(), item =>
            Assert.Equal("mock-decision-v1", item.GetProperty("execution").GetProperty("model").GetString()));

        using var historyRes = await _client.GetAsync("/api/history?source=folder-batch");
        var history = await ReadJsonAsync(historyRes);
        var entries = history.GetProperty("entries");
        Assert.Equal(2, entries.GetArrayLength());
        Assert.All(entries.EnumerateArray(), e => Assert.EndsWith("error.log", e.GetProperty("sourceName").GetString()));
    }

    [Fact]
    public async Task History_RecordsExecutionsNewestFirstFiltersAndClears()
    {
        var profile = CreateProfile();
        foreach (var (key, text) in new[] { ("draft/a", "first input"), ("draft/b", "second input"), ("draft/a", "third input") })
        {
            using var res = await _client.PostAsJsonAsync("/api/execute-draft", new
            {
                profileKey = key,
                profile,
                contextKind = "text",
                contextText = text,
                mode = "mock"
            });
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        using var testRunRes = await _client.PostAsJsonAsync("/api/test-run-draft", new
        {
            profileKey = "draft/a",
            profile,
            testSuite = new DecisionTestSuite { ProfileId = profile.Id, Cases = [new DecisionTestCase { Id = "TC", Name = "n", ContextText = "x", ExpectedRoute = "approve" }] },
            mode = "mock"
        });
        Assert.Equal(HttpStatusCode.OK, testRunRes.StatusCode);

        var all = await ReadJsonAsync(await _client.GetAsync("/api/history"));
        Assert.Equal(3, all.GetProperty("total").GetInt32());
        var allEntries = all.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(["third input", "second input", "first input"], allEntries.Select(e => e.GetProperty("contextText").GetString()));
        Assert.All(allEntries, e => Assert.Equal("playground", e.GetProperty("source").GetString()));

        var filtered = await ReadJsonAsync(await _client.GetAsync("/api/history?profile=draft/a&q=third"));
        Assert.Single(filtered.GetProperty("entries").EnumerateArray());

        using var clearRes = await _client.DeleteAsync("/api/history");
        Assert.Equal(HttpStatusCode.OK, clearRes.StatusCode);
        var cleared = await ReadJsonAsync(await _client.GetAsync("/api/history"));
        Assert.Equal(0, cleared.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task PipelineEndpoints_CrudPreprocessRunRerunAndExportXlsx()
    {
        // Save target profile
        var profile = CreateProfile();
        using var putProfile = await _client.PutAsJsonAsync("/api/profiles/eng/review-gate", new { profile });
        Assert.Equal(HttpStatusCode.OK, putProfile.StatusCode);

        // Save pipeline
        var pipeline = new PipelineDefinition
        {
            Id = "api-pipe",
            Name = "API Pipeline",
            ProfileKey = "eng/review-gate",
            Input = new PipelineInputConfig { SourceType = "script" },
            Preprocess = new PipelinePreprocessConfig
            {
                Enabled = true,
                Engine = "powershell",
                ContextKind = "text",
                ContextTemplate = "Item {{id}}: {{summary}}",
                Script = """
                    @(
                        [PSCustomObject]@{ source = 'a.txt'; id = 'R1'; summary = 'Delete production data immediately' },
                        [PSCustomObject]@{ source = 'b.txt'; id = 'R2'; summary = 'Read-only status check' }
                    )
                    """
            }
        };

        using var putPipe = await _client.PutAsJsonAsync("/api/pipelines/eng/api-pipe", pipeline);
        var putPipeJson = await ReadJsonAsync(putPipe);
        Assert.Equal("eng/api-pipe", putPipeJson.GetProperty("document").GetProperty("pipelineKey").GetString());

        var listPipe = await ReadJsonAsync(await _client.GetAsync("/api/pipelines"));
        Assert.Single(listPipe.EnumerateArray());

        // Preprocess only
        using var preRes = await _client.PostAsJsonAsync("/api/pipelines/preprocess", new { pipeline });
        var preJson = await ReadJsonAsync(preRes);
        Assert.True(preJson.GetProperty("success").GetBoolean());
        Assert.Equal(2, preJson.GetProperty("recordCount").GetInt32());

        // Activity reported to the desktop host: a dry run stays silent, an approval-gated step is counted
        var activity = _factory.Services.GetRequiredService<AppActivity>();
        var reports = new List<ActivityReport>();
        activity.Completed += reports.Add;
        pipeline.PostActions.Add(new PipelinePostActionDef { Id = "note", Trigger = "complete", ActionType = "script", ExecutionMode = "batch", RequireConfirmation = true, Script = "Write-Output ok" });
        using var dryRes = await _client.PostAsJsonAsync("/api/pipelines/run", new { pipeline, mode = "mock", dryRun = true });
        await ReadJsonAsync(dryRes);
        Assert.Empty(reports);
        using var gatedRes = await _client.PostAsJsonAsync("/api/pipelines/run-stream", new { pipeline, mode = "mock" });
        Assert.Contains("\"done\"", await gatedRes.Content.ReadAsStringAsync());
        var report = Assert.Single(reports);
        Assert.Equal((ActivityKind.Pipeline, 1, (int?)2, false), (report.Kind, report.PendingApprovals, report.Processed, report.Failed));
        Assert.Equal(0, activity.Running);
        activity.Completed -= reports.Add;
        var gatedRunId = (await ReadJsonAsync(await _client.GetAsync("/api/pipeline-runs")))
            .EnumerateArray().Select(r => r.GetProperty("runId").GetString()).Single();
        using var cleanup = await _client.DeleteAsync($"/api/pipeline-runs/{gatedRunId}");

        // Run pipeline
        using var runRes = await _client.PostAsJsonAsync("/api/pipelines/run", new
        {
            pipelineKey = "eng/api-pipe",
            mode = "mock"
        });
        var runJson = await ReadJsonAsync(runRes);
        Assert.Equal(2, runJson.GetProperty("processedCount").GetInt32());
        var runId = runJson.GetProperty("runId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(runId));

        // Saved run summary & XLSX export
        var runsList = await ReadJsonAsync(await _client.GetAsync("/api/pipeline-runs"));
        Assert.Single(runsList.EnumerateArray());

        using var xlsxRes = await _client.GetAsync($"/api/pipeline-runs/{runId}/export?format=xlsx");
        Assert.Equal(HttpStatusCode.OK, xlsxRes.StatusCode);
        var xlsxBytes = await xlsxRes.Content.ReadAsByteArrayAsync();
        Assert.Equal((byte)'P', xlsxBytes[0]);
        Assert.Equal((byte)'K', xlsxBytes[1]);

        // Rerun selected record
        var firstRecord = runJson.GetProperty("records")[0];
        using var rerunRes = await _client.PostAsJsonAsync("/api/pipelines/rerun-records", new
        {
            profileKey = "eng/review-gate",
            mode = "mock",
            records = new[] { firstRecord }
        });
        var rerunJson = await ReadJsonAsync(rerunRes);
        Assert.Single(rerunJson.GetProperty("records").EnumerateArray());

        // Delete pipeline
        using var delPipe = await _client.DeleteAsync("/api/pipelines/eng/api-pipe");
        var delJson = await ReadJsonAsync(delPipe);
        Assert.True(delJson.GetProperty("deleted").GetBoolean());
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();

        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    private static async Task<JsonElement> ReadJsonAsync(
        HttpResponseMessage response,
        HttpStatusCode expectedStatus = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == expectedStatus,
            $"Expected {(int)expectedStatus} but got {(int)response.StatusCode}. Body: {body}");

        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    [Theory]
    [InlineData("203.0.113.10", HttpStatusCode.Forbidden)]
    [InlineData("2001:db8::1", HttpStatusCode.Forbidden)]
    [InlineData("::ffff:127.0.0.1", HttpStatusCode.BadRequest)]
    [InlineData("127.0.0.1", HttpStatusCode.BadRequest)]
    [InlineData("::1", HttpStatusCode.BadRequest)]
    public async Task LocalOpenPath_Returns403ForNonLoopback_AndAllowsIpv4MappedLoopback(string remoteIp, HttpStatusCode expected)
    {
        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
                builder.UseSetting("ProfilesDir", _tempDirectory)
                    .UseSetting("HistoryFile", Path.Combine(_tempDirectory, "history.jsonl"))
                    .UseSetting("SettingsFile", Path.Combine(_tempDirectory, "settings.json"))
                    .ConfigureServices(services => services.AddSingleton<IStartupFilter>(new RemoteIpStartupFilter(IPAddress.Parse(remoteIp)))));
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/api/local/open-path", new { path = "" });
        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData("shortcut.lnk")]
    [InlineData("link.url")]
    [InlineData("tool.jar")]
    [InlineData("admin.msc")]
    [InlineData("panel.cpl")]
    [InlineData("script.py")]
    [InlineData("run.command")]
    [InlineData("link.webloc")]
    [InlineData("link.inetloc")]
    [InlineData("disk.dmg")]
    [InlineData("profile.mobileconfig")]
    [InlineData("script.jxa")]
    [InlineData("script.osa")]
    [InlineData("entry.desktop")]
    [InlineData("run.sh")]
    [InlineData("MyApp.AppImage")]
    public async Task LocalOpenPath_BlocksExecutableAndShortcutFiles(string fileName)
    {
        var filePath = Path.Combine(_tempDirectory, fileName);
        File.WriteAllText(filePath, "dummy");

        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
                builder.UseSetting("ProfilesDir", _tempDirectory)
                    .UseSetting("HistoryFile", Path.Combine(_tempDirectory, "history.jsonl"))
                    .UseSetting("SettingsFile", Path.Combine(_tempDirectory, "settings.json")));
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/api/local/open-path", new { path = filePath, reveal = false });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("not allowed", body, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Sample.app")]
    [InlineData("Sample.app/")]
    [InlineData("Auto.workflow")]
    [InlineData("Installer.pkg")]
    public async Task LocalOpenPath_BlocksExecutableBundleDirectories(string dirName)
    {
        var cleanName = dirName.TrimEnd('/');
        var dirPath = Path.Combine(_tempDirectory, cleanName);
        Directory.CreateDirectory(dirPath);

        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
                builder.UseSetting("ProfilesDir", _tempDirectory)
                    .UseSetting("HistoryFile", Path.Combine(_tempDirectory, "history.jsonl"))
                    .UseSetting("SettingsFile", Path.Combine(_tempDirectory, "settings.json")));
        using var client = factory.CreateClient();

        var requestPath = dirName.EndsWith('/') ? dirPath + Path.DirectorySeparatorChar : dirPath;
        using var response = await client.PostAsJsonAsync("/api/local/open-path", new { path = requestPath, reveal = false });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("not allowed", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LocalOpenPath_ResolvesSymlinksBeforeValidatingExtensionsBundlesAndExecBit()
    {
        if (OperatingSystem.IsWindows()) return;

        var cmdTarget = Path.Combine(_tempDirectory, "evil.command");
        File.WriteAllText(cmdTarget, "#!/bin/sh\necho hi\n");
        var txtLinkToCmd = Path.Combine(_tempDirectory, "report.txt");
        File.CreateSymbolicLink(txtLinkToCmd, cmdTarget);

        var appTarget = Path.Combine(_tempDirectory, "Evil.app");
        Directory.CreateDirectory(appTarget);
        var dirLinkToApp = Path.Combine(_tempDirectory, "docs-folder");
        Directory.CreateSymbolicLink(dirLinkToApp, appTarget);

        var execTarget = Path.Combine(_tempDirectory, "runner");
        File.WriteAllText(execTarget, "#!/bin/sh\necho hi\n");
        File.SetUnixFileMode(execTarget, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var txtLinkToExec = Path.Combine(_tempDirectory, "notes.txt");
        File.CreateSymbolicLink(txtLinkToExec, execTarget);

        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
                builder.UseSetting("ProfilesDir", _tempDirectory)
                    .UseSetting("HistoryFile", Path.Combine(_tempDirectory, "history.jsonl"))
                    .UseSetting("SettingsFile", Path.Combine(_tempDirectory, "settings.json")));
        using var client = factory.CreateClient();

        using (var r1 = await client.PostAsJsonAsync("/api/local/open-path", new { path = txtLinkToCmd, reveal = false }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, r1.StatusCode);
            Assert.Contains("not allowed", await r1.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }

        using (var r2 = await client.PostAsJsonAsync("/api/local/open-path", new { path = dirLinkToApp, reveal = false }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, r2.StatusCode);
            Assert.Contains("not allowed", await r2.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }

        using (var r3 = await client.PostAsJsonAsync("/api/local/open-path", new { path = txtLinkToExec, reveal = false }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, r3.StatusCode);
            Assert.Contains("not allowed", await r3.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task PipelineSecrets_GetNeverReturnsValues_AndPutRejectsInvalidOrReservedNames()
    {
        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
                builder.UseSetting("ProfilesDir", _tempDirectory)
                    .UseSetting("HistoryFile", Path.Combine(_tempDirectory, "history.jsonl"))
                    .UseSetting("SettingsFile", Path.Combine(_tempDirectory, "settings.json")));
        using var client = factory.CreateClient();

        const string secretVal = "super-secret-value-never-leak-12345";
        using (var putRes = await client.PutAsJsonAsync("/api/pipelines/secrets/ops/demo", new
        {
            updates = new Dictionary<string, string?> { ["API_TOKEN"] = secretVal },
            keepSecretNames = new[] { "API_TOKEN" }
        }))
        {
            Assert.Equal(HttpStatusCode.OK, putRes.StatusCode);
            var putBody = await putRes.Content.ReadAsStringAsync();
            Assert.DoesNotContain(secretVal, putBody);
            Assert.Contains("API_TOKEN", putBody);
        }

        using (var getRes = await client.GetAsync("/api/pipelines/secrets/ops/demo"))
        {
            Assert.Equal(HttpStatusCode.OK, getRes.StatusCode);
            var getBody = await getRes.Content.ReadAsStringAsync();
            Assert.DoesNotContain(secretVal, getBody);
            Assert.Contains("API_TOKEN", getBody);
        }

        using (var reservedRes = await client.PutAsJsonAsync("/api/pipelines/secrets/ops/demo", new
        {
            updates = new Dictionary<string, string?> { ["DECISION_OUT_JSON"] = "evil" }
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, reservedRes.StatusCode);
        }

        using (var badNameRes = await client.PutAsJsonAsync("/api/pipelines/secrets/ops/demo", new
        {
            updates = new Dictionary<string, string?> { ["BAD NAME"] = "x" }
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badNameRes.StatusCode);
        }
    }

    [Fact]
    public async Task ImagesEndpoint_RejectsTraversalAndUnknownExtensions_AndServesValidPng()
    {
        var imagesDir = Path.Combine(_tempDirectory, "docs", "images");
        Directory.CreateDirectory(imagesDir);
        var pngPath = Path.Combine(imagesDir, "sample.png");
        // 1x1 PNG header bytes
        await File.WriteAllBytesAsync(pngPath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var profilesDir = Path.Combine(_tempDirectory, "profiles");
        Directory.CreateDirectory(profilesDir);

        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
                builder.UseSetting("ProfilesDir", profilesDir)
                    .UseSetting("HistoryFile", Path.Combine(_tempDirectory, "history.jsonl"))
                    .UseSetting("SettingsFile", Path.Combine(_tempDirectory, "settings.json")));
        using var client = factory.CreateClient();

        using (var traversal = await client.GetAsync("/images/..%2Fsecret.png"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, traversal.StatusCode);
        }

        using (var badExt = await client.GetAsync("/images/notes.txt"))
        {
            Assert.Equal(HttpStatusCode.NotFound, badExt.StatusCode);
        }

        using (var missing = await client.GetAsync("/images/does-not-exist.png"))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        using (var ok = await client.GetAsync("/images/sample.png"))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal("image/png", ok.Content.Headers.ContentType?.MediaType);
        }
    }

    private sealed class RemoteIpStartupFilter(IPAddress remoteIp) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (ctx, nextMiddleware) =>
            {
                ctx.Connection.RemoteIpAddress = remoteIp;
                await nextMiddleware();
            });
            next(app);
        };
    }

    private static DecisionProfile CreateProfile()
    {
        return new DecisionProfile
        {
            Id = "review-gate",
            Name = "Review Gate",
            Description = "Requires review for risky pull requests.",
            PrimaryQuestion = "needsReview",
            Threshold = 0.75,
            WarnBand = 0.15,
            Questions =
            [
                new DecisionQuestionDef
                {
                    Kind = "boolean",
                    Name = "needsReview",
                    Instructions = "Does this change require a review?"
                }
            ],
            Routes =
            [
                new DecisionRouteDef
                {
                    Id = "approve",
                    Label = "APPROVE",
                    Condition = new DecisionRouteCondition
                    {
                        Question = "needsReview",
                        Operator = "gte",
                        UseProfileThreshold = true
                    }
                },
                new DecisionRouteDef
                {
                    Id = "reject",
                    Label = "REJECT",
                    Condition = new DecisionRouteCondition { IsDefault = true }
                }
            ]
        };
    }
}
