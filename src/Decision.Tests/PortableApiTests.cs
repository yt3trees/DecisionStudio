using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Decision.Core.Chat;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Mcp;
using Decision.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Decision.Tests;

/// <summary>Portable export: REST endpoints, MCP tools and AI chat wiring.</summary>
public sealed class PortableApiTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "decision-portable-api-" + Guid.NewGuid().ToString("N"));
    private readonly string _profilesDir;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public PortableApiTests()
    {
        _profilesDir = Path.Combine(_root, "profiles");
        Directory.CreateDirectory(_profilesDir);
        Directory.CreateDirectory(Path.Combine(_root, "inbox"));
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("ProfilesDir", _profilesDir)
                .UseSetting("HistoryFile", Path.Combine(_root, "history.jsonl"))
                .UseSetting("SettingsFile", Path.Combine(_root, "settings.json")));
        _client = _factory.CreateClient();
        Seed(_factory.Services.GetRequiredService<DecisionProfileStore>(), _factory.Services.GetRequiredService<PipelineStore>());
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { }
        try { foreach (var z in Directory.EnumerateFiles(Path.GetTempPath(), "decision-portable-api-*.zip")) File.Delete(z); } catch { }
    }

    private void Seed(DecisionProfileStore profiles, PipelineStore pipelines)
    {
        profiles.SaveProfile("gate", new DecisionProfile
        {
            Id = "gate",
            Name = "Gate",
            PrimaryQuestion = "hasRisk",
            Threshold = 0.75,
            WarnBand = 0.15,
            Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "hasRisk", Instructions = "Risky?" }],
            Routes =
            [
                new DecisionRouteDef { Id = "block", Label = "BLOCK", Color = "danger", Condition = new DecisionRouteCondition { Question = "hasRisk", Operator = "gte", UseProfileThreshold = true } },
                new DecisionRouteDef { Id = "allow", Label = "ALLOW", Color = "success", Condition = new DecisionRouteCondition { IsDefault = true } }
            ]
        });
        pipelines.SavePipeline("flow", new PipelineDefinition
        {
            Id = "flow",
            Name = "Flow",
            ProfileKey = "gate",
            Input = new PipelineInputConfig { SourceType = "folder", FolderPath = Path.Combine(_root, "inbox"), SearchPattern = "*.txt" },
            PostActions =
            [
                new PipelinePostActionDef { Id = "note", Trigger = "complete", ActionType = "script", ExecutionMode = "batch", RequireConfirmation = true, Script = "Write-Output 'C:\\data\\x'" }
            ]
        });
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task Analyze_ReturnsProfilesFilesAndWarnings_AndNeverFailsWithoutRuntime()
    {
        using var res = await _client.PostAsJsonAsync("/api/pipelines/portable/analyze",
            new { pipelineKey = "flow", includeRuntime = true, includeTests = true, includeSampleInput = false });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await Json(res);
        Assert.Equal("flow", body.GetProperty("pipelineKey").GetString());
        Assert.Equal("gate", Assert.Single(body.GetProperty("profiles").EnumerateArray()).GetProperty("key").GetString());
        Assert.True(body.GetProperty("files").GetArrayLength() > 0);
        Assert.False(string.IsNullOrEmpty(body.GetProperty("files")[0].GetProperty("destination").GetString()));
        Assert.Equal("note", Assert.Single(body.GetProperty("approvalActions").EnumerateArray()).GetProperty("id").GetString());
        Assert.True(body.GetProperty("warnings").GetArrayLength() >= 1); // absolute path in the script
        Assert.False(string.IsNullOrEmpty(body.GetProperty("defaultOutputDirectory").GetString()));
        var runtime = body.GetProperty("runtime");
        if (!runtime.GetProperty("found").GetBoolean()) Assert.Equal(0, runtime.GetProperty("sizeBytes").GetInt64());
        Assert.True(body.GetProperty("requirements").TryGetProperty("needsCopilotLogin", out _));
    }

    [Fact]
    public async Task Analyze_UnknownPipeline_Is400()
    {
        using var res = await _client.PostAsJsonAsync("/api/pipelines/portable/analyze", new { pipelineKey = "nope" });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.True((await Json(res)).TryGetProperty("error", out _));
    }

    [Fact]
    public async Task Export_DefinitionsOnly_CompletesAndOffersZipDownload()
    {
        var outDir = Path.Combine(_root, "out", "bundle");
        using var start = await _client.PostAsJsonAsync("/api/pipelines/portable/export",
            new { pipelineKey = "flow", includeRuntime = false, includeTests = true, outputDirectory = outDir, createZip = true });
        Assert.Equal(HttpStatusCode.Accepted, start.StatusCode);
        var jobId = (await Json(start)).GetProperty("jobId").GetString()!;

        JsonElement job = default;
        for (var i = 0; i < 200; i++)
        {
            using var poll = await _client.GetAsync($"/api/pipelines/portable/export/{jobId}");
            Assert.Equal(HttpStatusCode.OK, poll.StatusCode);
            job = await Json(poll);
            if (job.GetProperty("status").GetString() != "running") break;
            await Task.Delay(50);
        }
        Assert.Equal("completed", job.GetProperty("status").GetString());
        Assert.Equal("done", job.GetProperty("phase").GetString());
        Assert.True(File.Exists(Path.Combine(outDir, "portable.json")));
        Assert.True(File.Exists(Path.Combine(outDir, "run.cmd")));
        var zip = job.GetProperty("zipPath").GetString()!;
        Assert.True(File.Exists(zip));

        using var dl = await _client.GetAsync($"/api/pipelines/portable/export/{jobId}/download");
        Assert.Equal(HttpStatusCode.OK, dl.StatusCode);
        Assert.Equal("application/zip", dl.Content.Headers.ContentType?.MediaType);
        var bytes = await dl.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length > 100);
        Assert.Equal((byte)'P', bytes[0]);
        File.Delete(zip);

        // reveal goes through the injectable launcher and only for the job's own folder
        var jobs = _factory.Services.GetRequiredService<PortableExportJobStore>();
        string? launched = null;
        jobs.FolderLauncher = p => { launched = p; return true; };
        using var reveal = await _client.PostAsync($"/api/pipelines/portable/export/{jobId}/reveal", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.OK, reveal.StatusCode);
        Assert.Equal(Path.GetFullPath(outDir), launched);
    }

    [Fact]
    public async Task Export_ValidationFailures_Are400()
    {
        using var missing = await _client.PostAsJsonAsync("/api/pipelines/portable/export", new { pipelineKey = "nope", includeRuntime = false });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        var inside = Path.Combine(_profilesDir, "bundle");
        using var bad = await _client.PostAsJsonAsync("/api/pipelines/portable/export",
            new { pipelineKey = "flow", includeRuntime = false, outputDirectory = inside });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var nonEmpty = Path.Combine(_root, "full");
        Directory.CreateDirectory(nonEmpty);
        File.WriteAllText(Path.Combine(nonEmpty, "a.txt"), "x");
        using var full = await _client.PostAsJsonAsync("/api/pipelines/portable/export",
            new { pipelineKey = "flow", includeRuntime = false, outputDirectory = nonEmpty });
        Assert.Equal(HttpStatusCode.BadRequest, full.StatusCode);
    }

    [Fact]
    public async Task UnknownJob_StatusDownloadAndReveal_Are404()
    {
        using var s = await _client.GetAsync("/api/pipelines/portable/export/nojob");
        Assert.Equal(HttpStatusCode.NotFound, s.StatusCode);
        using var d = await _client.GetAsync("/api/pipelines/portable/export/nojob/download");
        Assert.Equal(HttpStatusCode.NotFound, d.StatusCode);
        using var r = await _client.PostAsync("/api/pipelines/portable/export/nojob/reveal", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
    }

    [Fact]
    public void PhaseMapping_UsesContractNames()
    {
        Assert.Equal("copy-runtime", PortableExportJobStore.MapPhase("runtime"));
        Assert.Equal("copy-definitions", PortableExportJobStore.MapPhase("definitions"));
        Assert.Equal("copy-definitions", PortableExportJobStore.MapPhase("files"));
        Assert.Equal("zip", PortableExportJobStore.MapPhase("zip"));
        Assert.Equal("done", PortableExportJobStore.MapPhase("done"));
    }

    // ---------------------------------------------------------------- chat

    [Fact]
    public void Chat_AllowsPreviewButNotExport_AndPromptsMentionIt()
    {
        Assert.Contains("preview_pipeline_export", ChatToolNames.AllowedChatTools);
        Assert.DoesNotContain("export_pipeline_portable", ChatToolNames.AllowedChatTools);
        Assert.DoesNotContain("export_pipeline_portable", ChatToolNames.ProposalTools);
        Assert.Contains("preview_pipeline_export", ChatService.BuildSystemPrompt());

        var prompt = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "配布したい",
            Editor = new ChatEditorContext { View = "pipeline", PipelineKey = "flow", PortableExportOpen = true, PortableExportOptions = "mode=definitions; includeTests=true" }
        });
        Assert.Contains("dialog is OPEN", prompt);
        Assert.Contains("mode=definitions", prompt);
        var closed = ChatService.BuildPrompt(new ChatSendRequest { Message = "x", Editor = new ChatEditorContext { View = "pipeline", PipelineKey = "flow" } });
        Assert.DoesNotContain("dialog is OPEN", closed);
    }

    // ---------------------------------------------------------------- MCP

    private McpServerHost NewHost(bool chat)
    {
        var store = _factory.Services.GetRequiredService<DecisionProfileStore>();
        var pipelines = _factory.Services.GetRequiredService<PipelineStore>();
        var backend = new MockDecisionBackend();
        return new McpServerHost(store, new DecisionExecutionService(store, backend, backend), "mock", pipelines, chatMode: chat);
    }

    private static async Task<JsonElement> Call(McpServerHost host, string tool, object args)
    {
        var raw = await host.HandleMessageAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments = args } }));
        using var doc = JsonDocument.Parse(raw!);
        return doc.RootElement.Clone();
    }

    private static JsonElement ToolPayload(JsonElement response, out bool isError)
    {
        var result = response.GetProperty("result");
        isError = result.TryGetProperty("isError", out var e) && e.GetBoolean();
        using var doc = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task Mcp_PreviewReturnsAnalysisShape_AndGuideDescribesPortableExport()
    {
        var host = NewHost(chat: false);
        var payload = ToolPayload(await Call(host, "preview_pipeline_export", new { pipelineKey = "flow" }), out var isError);
        Assert.False(isError);
        Assert.Equal("flow", payload.GetProperty("pipelineKey").GetString());
        Assert.Equal("gate", payload.GetProperty("profiles")[0].GetProperty("key").GetString());
        Assert.True(payload.GetProperty("files")[0].TryGetProperty("destination", out _));
        Assert.True(payload.TryGetProperty("defaultOutputDirectory", out _));
        Assert.True(payload.GetProperty("runtime").TryGetProperty("found", out _));

        var guide = ToolPayload(await Call(host, "get_authoring_guide", new { section = "pipeline" }), out _);
        Assert.True(guide.TryGetProperty("portableExport", out var pe));
        Assert.Contains("Export portable version", pe.GetProperty("summary").GetString());
        Assert.Contains("llm / agent", pe.GetProperty("aiChoice").GetString());
    }

    [Fact]
    public async Task Mcp_ExportWritesBundleOutsideChat_AndChatCannotCallIt()
    {
        var outDir = Path.Combine(_root, "mcp-out", "b");
        var payload = ToolPayload(await Call(NewHost(false), "export_pipeline_portable",
            new { pipelineKey = "flow", outputDirectory = outDir, definitionsOnly = true, createZip = false }), out var isError);
        Assert.False(isError);
        Assert.True(payload.GetProperty("exported").GetBoolean());
        Assert.True(File.Exists(Path.Combine(outDir, "portable.json")));

        var chatHost = NewHost(chat: true);
        var list = await chatHost.HandleMessageAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        Assert.Contains("preview_pipeline_export", list);
        Assert.DoesNotContain("export_pipeline_portable", list);
        var blockedDir = Path.Combine(_root, "mcp-out", "blocked");
        ToolPayload(await Call(chatHost, "export_pipeline_portable", new { pipelineKey = "flow", outputDirectory = blockedDir, definitionsOnly = true }), out var chatError);
        Assert.True(chatError);
        Assert.False(Directory.Exists(blockedDir));
    }
}
