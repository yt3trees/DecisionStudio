using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Decision.Core.Ask;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Core.Work;
using Decision.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;

namespace Decision.Tests;

/// <summary>Pipeline, Ask and Web API integration for images and scanned PDFs (Phase 2).</summary>
public sealed class ImagePipelineAndApiTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("image-pipeline-api").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ---- Helpers ----

    private static byte[] Png(string text, int width = 1200, int height = 300, float fontSize = 72, string family = "Arial")
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.White);
        using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        using var typeface = SKTypeface.FromFamilyName(family) ?? SKTypeface.Default;
        using var font = new SKFont(typeface, fontSize);
        canvas.DrawText(text, 40, height / 2f + fontSize / 2f, SKTextAlign.Left, font, paint);
        surface.Flush();
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static DecisionProfile SafetyProfile() => new()
    {
        Id = "gate",
        Name = "Gate",
        PrimaryQuestion = "risky",
        Threshold = 0.75,
        WarnBand = 0.15,
        Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "risky", Instructions = "Is this risky?" }],
        Routes =
        [
            new DecisionRouteDef
            {
                Id = "hold",
                Label = "HOLD",
                Condition = new DecisionRouteCondition { Question = "risky", Operator = "gte", UseProfileThreshold = true }
            },
            new DecisionRouteDef
            {
                Id = "allow",
                Label = "ALLOW",
                Condition = new DecisionRouteCondition { IsDefault = true }
            }
        ]
    };

    private static PipelineExecutionService CreatePipelineService(string root, IPipelineAiRunner? ai = null)
    {
        var profiles = new DecisionProfileStore(Path.Combine(root, "profiles"));
        return new PipelineExecutionService(
            profiles,
            new DecisionExecutionService(profiles, new MockDecisionBackend()),
            new PipelineStore(Path.Combine(root, "pipelines")),
            new PipelineRunStore(Path.Combine(root, "history", "pipeline-runs")),
            new ScriptExecutionService(),
            aiRunner: ai);
    }

    private static WebApplicationFactory<Program> CreateFactory(string root, IPipelineAiRunner? ai = null)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder
                .UseSetting("ProfilesDir", root)
                .UseSetting("PipelinesDir", Path.Combine(root, "pipelines"))
                .UseSetting("PipelineRunsDir", Path.Combine(root, "history", "pipeline-runs"))
                .UseSetting("HistoryFile", Path.Combine(root, "history", "history.jsonl"))
                .UseSetting("SettingsFile", Path.Combine(root, "settings.json"))
                .UseSetting("PipelineSecretsFile", Path.Combine(root, "secrets.json"));
            if (ai is not null)
            {
                builder.ConfigureServices(services => services.AddSingleton<IPipelineAiRunner>(ai));
            }
        });
    }

    private sealed class FakeVisionRunner : IPipelineAiRunner
    {
        public string Text { get; init; } = "画像から読み取った本文";
        public int Calls { get; private set; }

        public Task<PipelineAiResult> RunAsync(string engine, PipelineAiRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new PipelineAiResult { Success = true, Text = Text });
        }
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    // ---- 1. Pipeline ----

    [Fact]
    public async Task Pipeline_FolderWithPng_LocalReadsText_AndJudgesInMockMode()
    {
        var status = await CompositeImageTextReader.Shared.GetStatusAsync();
        if (!status.Available) return; // No Windows OCR language pack on this PC.

        var root = Path.Combine(_dir, "pipeline-local");
        var input = Path.Combine(root, "inbox");
        Directory.CreateDirectory(input);
        await File.WriteAllBytesAsync(Path.Combine(input, "invoice.png"), Png("INVOICE 2026"));
        var profiles = new DecisionProfileStore(Path.Combine(root, "profiles"));
        profiles.SaveProfile("gate", SafetyProfile());
        var service = CreatePipelineService(root);
        var pipeline = new PipelineDefinition
        {
            Id = "image-local",
            Name = "Image Local",
            ProfileKey = "gate",
            Input = new PipelineInputConfig
            {
                SourceType = "folder",
                FolderPath = input,
                SearchPattern = "*.png",
                ImageReadMode = "local",
                MaxImagePages = 5
            }
        };

        var pre = await service.PreprocessAsync(pipeline);
        Assert.True(pre.Success, pre.ErrorMessage);
        var record = Assert.Single(pre.Records);
        Assert.Contains("2026", record.Fields["content"]?.ToString());

        var run = await service.ExecutePipelineAsync(new PipelineRunRequest { Pipeline = pipeline, Mode = "mock" });
        Assert.Equal(1, run.TotalRecords);
        Assert.Equal(1, run.ProcessedCount);
        Assert.Equal(0, run.ErrorCount);
        Assert.Single(run.Records);
    }

    [Fact]
    public async Task Pipeline_FolderWithPng_AiMode_UsesTheConfiguredRunner()
    {
        var root = Path.Combine(_dir, "pipeline-ai");
        var input = Path.Combine(root, "inbox");
        Directory.CreateDirectory(input);
        await File.WriteAllBytesAsync(Path.Combine(input, "scan.png"), Png("SCAN TEXT"));
        var profiles = new DecisionProfileStore(Path.Combine(root, "profiles"));
        profiles.SaveProfile("gate", SafetyProfile());
        var runner = new FakeVisionRunner { Text = "AI が読み取った画像の本文" };
        var service = CreatePipelineService(root, runner);
        var pipeline = new PipelineDefinition
        {
            Id = "image-ai",
            Name = "Image AI",
            ProfileKey = "gate",
            Input = new PipelineInputConfig
            {
                SourceType = "folder",
                FolderPath = input,
                SearchPattern = "*.png",
                ImageReadMode = "ai",
                ImageAiEngine = "claude",
                ImageAiModel = "haiku"
            }
        };

        var pre = await service.PreprocessAsync(pipeline);
        Assert.True(pre.Success, pre.ErrorMessage);
        var record = Assert.Single(pre.Records);
        Assert.Contains("AI が読み取った画像の本文", record.Fields["content"]?.ToString());
        Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public async Task Pipeline_ImageReadModeOff_SkipsPngWithWarningLog()
    {
        var root = Path.Combine(_dir, "pipeline-off");
        var input = Path.Combine(root, "inbox");
        Directory.CreateDirectory(input);
        await File.WriteAllBytesAsync(Path.Combine(input, "scan.png"), Png("SCAN"));
        var profiles = new DecisionProfileStore(Path.Combine(root, "profiles"));
        profiles.SaveProfile("gate", SafetyProfile());
        var service = CreatePipelineService(root);
        var pipeline = new PipelineDefinition
        {
            Id = "image-off",
            ProfileKey = "gate",
            Input = new PipelineInputConfig
            {
                SourceType = "folder",
                FolderPath = input,
                SearchPattern = "*.png",
                ImageReadMode = "off"
            }
        };

        var pre = await service.PreprocessAsync(pipeline);

        Assert.True(pre.Success, pre.ErrorMessage);
        Assert.Empty(pre.Records);
        Assert.Equal(1, pre.SkippedCount);
        Assert.Contains(pre.Logs, l => l.Level == "warn" && l.Message.Contains("image_disabled", StringComparison.OrdinalIgnoreCase));
    }

    // ---- 2. Ask in bulk ----

    [Fact]
    public async Task AskService_CreateWithPng_MakesADocumentRowWithExtractedText()
    {
        var root = Path.Combine(_dir, "ask-image");
        var profiles = new DecisionProfileStore(Path.Combine(root, "profiles"));
        var pipelines = new PipelineStore(Path.Combine(root, "pipelines"));
        var runner = new FakeVisionRunner { Text = "画像の本文" };
        var ask = new AskService(
            new WorkFolder(() => Path.Combine(root, "history", "ask")),
            new DecisionExecutionService(profiles, new MockDecisionBackend()),
            runner,
            pipelines,
            profiles);

        var view = await ask.CreateAsync(new AskCreateRequest
        {
            Lang = "ja",
            Files = [new QuickInputFile { Name = "scan.png", Data = Png("SCAN") }],
            ImageReadMode = "ai",
            ImageAiEngine = "claude",
            ImageAiModel = "haiku"
        });

        Assert.Equal("documents", view.Work.Kind);
        Assert.Equal(1, view.Work.Count);
        Assert.Equal("ai", view.Work.ImageReadMode);
        var row = Assert.Single(view.Rows!);
        Assert.Equal("scan.png", row[TableReader.FileNameColumn]?.ToString());
        Assert.Contains("画像の本文", row[TableReader.ContentColumn]?.ToString());
        Assert.Equal(1, runner.Calls);

        var staged = ask.GetStagedFilePath(view.Work.Id, "scan.png");
        Assert.True(File.Exists(staged));
        Assert.Throws<AskException>(() => ask.GetStagedFilePath(view.Work.Id, "../work.json"));
        Assert.Throws<AskException>(() => ask.GetStagedFilePath(view.Work.Id, "..\\work.json"));
        Assert.Throws<AskException>(() => ask.GetStagedFilePath(view.Work.Id, "sub/scan.png"));
        Assert.Throws<FileNotFoundException>(() => ask.GetStagedFilePath(view.Work.Id, "missing.png"));
    }

    // ---- 3. Web API ----

    [Fact]
    public async Task OcrStatusEndpoint_Returns200WithValidShape()
    {
        using var factory = CreateFactory(Path.Combine(_dir, "api-ocr-status"));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/ocr/status");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = await ReadJsonAsync(response);
        Assert.True(root.TryGetProperty("available", out var available));
        Assert.True(available.ValueKind is JsonValueKind.True or JsonValueKind.False);
        Assert.True(root.TryGetProperty("languages", out var languages));
        Assert.Equal(JsonValueKind.Array, languages.ValueKind);
        Assert.True(root.TryGetProperty("hasJapanese", out var hasJapanese));
        Assert.True(hasJapanese.ValueKind is JsonValueKind.True or JsonValueKind.False);
        Assert.True(root.TryGetProperty("hasEnglish", out var hasEnglish));
        Assert.True(hasEnglish.ValueKind is JsonValueKind.True or JsonValueKind.False);
        Assert.True(root.TryGetProperty("reason", out _));
    }

    [Fact]
    public async Task DocumentsExtractEndpoint_ExtractsPng_AndServesTheSecondCallFromCache()
    {
        var runner = new FakeVisionRunner { Text = "Extracted by vision" };
        using var factory = CreateFactory(Path.Combine(_dir, "api-extract"), runner);
        using var client = factory.CreateClient();
        var body = new
        {
            name = "scan.png",
            data = Png("EXTRACT ME"),
            imageReadMode = "ai",
            imageAiEngine = "claude",
            imageAiModel = "haiku"
        };

        using var firstResponse = await client.PostAsJsonAsync("/api/documents/extract", body);
        var first = await ReadJsonAsync(firstResponse);
        Assert.Equal("Extracted by vision", first.GetProperty("text").GetString());
        Assert.Equal(1, first.GetProperty("pages").GetInt32());
        Assert.Equal(1, first.GetProperty("ocrPages").GetInt32());
        Assert.False(first.GetProperty("truncated").GetBoolean());
        Assert.False(first.GetProperty("fromCache").GetBoolean());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("warningCode").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("problem").ValueKind);
        Assert.Equal(1, runner.Calls);

        using var secondResponse = await client.PostAsJsonAsync("/api/documents/extract", body);
        var second = await ReadJsonAsync(secondResponse);
        Assert.True(second.GetProperty("fromCache").GetBoolean());
        Assert.Equal("Extracted by vision", second.GetProperty("text").GetString());
        Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public async Task AskPreviewEndpoint_ReturnsPng_AndRejectsTraversal()
    {
        var runner = new FakeVisionRunner { Text = "staged image" };
        using var factory = CreateFactory(Path.Combine(_dir, "api-ask-preview"), runner);
        using var client = factory.CreateClient();
        var png = Png("PREVIEW");
        using var created = await client.PostAsJsonAsync("/api/ask", new
        {
            lang = "ja",
            files = new[] { new { name = "scan.png", data = png } },
            imageReadMode = "ai"
        });
        var view = await ReadJsonAsync(created);
        var id = view.GetProperty("work").GetProperty("id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(id));

        using var preview = await client.GetAsync($"/api/ask/{id}/preview?file=scan.png");
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("image/png", preview.Content.Headers.ContentType?.MediaType);
        Assert.Equal(png, await preview.Content.ReadAsByteArrayAsync());

        using var escaped = await client.GetAsync($"/api/ask/{id}/preview?file={Uri.EscapeDataString("../work.json")}");
        Assert.True(escaped.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound,
            $"Expected 400 or 404 for traversal, got {(int)escaped.StatusCode}");

        using var nested = await client.GetAsync($"/api/ask/{id}/preview?file={Uri.EscapeDataString("sub/scan.png")}");
        Assert.True(nested.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound,
            $"Expected 400 or 404 for nested traversal, got {(int)nested.StatusCode}");
    }

    [Fact]
    public async Task PipelinePreviewEndpoint_ReturnsImage_AndRejectsTraversalOutsideInputFolder()
    {
        var root = Path.Combine(_dir, "api-pipeline-preview");
        var input = Path.Combine(root, "inbox");
        Directory.CreateDirectory(input);
        var png = Png("PIPELINE PREVIEW");
        await File.WriteAllBytesAsync(Path.Combine(input, "scan.png"), png);
        await File.WriteAllBytesAsync(Path.Combine(root, "secret.png"), Png("SECRET"));
        using var factory = CreateFactory(root);
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<PipelineStore>();
        store.SavePipeline("preview-test", new PipelineDefinition
        {
            Id = "preview-test",
            Name = "Preview Test",
            Input = new PipelineInputConfig { SourceType = "folder", FolderPath = input, SearchPattern = "*.png" }
        });

        using var ok = await client.GetAsync("/api/pipelines/preview?pipelineKey=preview-test&source=scan.png");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("image/png", ok.Content.Headers.ContentType?.MediaType);
        Assert.Equal(png, await ok.Content.ReadAsByteArrayAsync());

        using var traversal = await client.GetAsync(
            "/api/pipelines/preview?pipelineKey=preview-test&source=" + Uri.EscapeDataString("../secret.png"));
        Assert.True(traversal.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound,
            $"Expected 400 or 404 for traversal, got {(int)traversal.StatusCode}");

        using var absolute = await client.GetAsync(
            "/api/pipelines/preview?pipelineKey=preview-test&source=" + Uri.EscapeDataString(Path.Combine(root, "secret.png")));
        Assert.True(absolute.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound,
            $"Expected 400 or 404 for an absolute path, got {(int)absolute.StatusCode}");
    }

    [Fact]
    public async Task PipelinePreviewEndpoint_RejectsSymlinkEscapeInFolderQuickFolderAndFilesMode()
    {
        if (OperatingSystem.IsWindows()) return;

        var root = Path.Combine(_dir, "api-pipeline-preview-symlink");
        var input = Path.Combine(root, "inbox");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(input);
        Directory.CreateDirectory(outside);
        var secretPath = Path.Combine(outside, "secret.png");
        var validPath = Path.Combine(input, "valid.png");
        var png = Png("OK");
        await File.WriteAllBytesAsync(validPath, png);
        await File.WriteAllBytesAsync(secretPath, Png("SECRET"));

        // Direct file symlink and intermediate directory symlink inside input folder.
        File.CreateSymbolicLink(Path.Combine(input, "leak.png"), secretPath);
        Directory.CreateSymbolicLink(Path.Combine(input, "dirlink"), outside);

        using var factory = CreateFactory(root);
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<PipelineStore>();
        store.SavePipeline("sym-folder", new PipelineDefinition
        {
            Id = "sym-folder",
            Name = "Sym Folder",
            Input = new PipelineInputConfig { SourceType = "folder", FolderPath = input, SearchPattern = "*.png" }
        });
        store.SavePipeline("sym-files", new PipelineDefinition
        {
            Id = "sym-files",
            Name = "Sym Files",
            Input = new PipelineInputConfig { SourceType = "files", FilePaths = [Path.Combine(input, "leak.png"), validPath] }
        });

        using var validRes = await client.GetAsync("/api/pipelines/preview?pipelineKey=sym-folder&source=valid.png");
        Assert.Equal(HttpStatusCode.OK, validRes.StatusCode);

        using var fileLinkRes = await client.GetAsync("/api/pipelines/preview?pipelineKey=sym-folder&source=leak.png");
        Assert.Equal(HttpStatusCode.BadRequest, fileLinkRes.StatusCode);

        using var dirLinkRes = await client.GetAsync("/api/pipelines/preview?pipelineKey=sym-folder&source=dirlink/secret.png");
        Assert.Equal(HttpStatusCode.BadRequest, dirLinkRes.StatusCode);

        using var filesModeLinkRes = await client.GetAsync("/api/pipelines/preview?pipelineKey=sym-files&source=leak.png");
        Assert.Equal(HttpStatusCode.BadRequest, filesModeLinkRes.StatusCode);

        // Symlinked quickFolder inside history/quick-input.
        var runs = factory.Services.GetRequiredService<PipelineRunStore>();
        var quickRoot = DefinitionVersionStore.SiblingOfRuns(runs.RootDirectory, "quick-input");
        Directory.CreateDirectory(quickRoot);
        var quickLink = Path.Combine(quickRoot, "escaped-run");
        Directory.CreateSymbolicLink(quickLink, outside);

        using var quickRes = await client.GetAsync(
            "/api/pipelines/preview?quickFolder=" + Uri.EscapeDataString(quickLink) + "&source=secret.png");
        Assert.Equal(HttpStatusCode.BadRequest, quickRes.StatusCode);
    }

    [Fact]
    public async Task AskPreviewEndpoint_RendersPdfPageAsPng_WithTotalPagesHeader()
    {
        using var factory = CreateFactory(Path.Combine(_dir, "api-ask-pdf-preview"));
        using var client = factory.CreateClient();
        var pdfPath = TestPdf.WritePages(_dir, "two-pages.pdf",
            [new TestPdf.Line(50, 700, "Page one")],
            [new TestPdf.Line(50, 700, "Page two")]);
        var pdf = await File.ReadAllBytesAsync(pdfPath);
        using var created = await client.PostAsJsonAsync("/api/ask", new
        {
            lang = "ja",
            files = new[] { new { name = "two-pages.pdf", data = pdf } }
        });
        var view = await ReadJsonAsync(created);
        var id = view.GetProperty("work").GetProperty("id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(id));

        using var page = await client.GetAsync($"/api/ask/{id}/preview?file=two-pages.pdf&page=2");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("image/png", page.Content.Headers.ContentType?.MediaType);
        Assert.Equal("2", page.Headers.TryGetValues("X-Total-Pages", out var values) ? values.First() : null);
        var bytes = await page.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length > 4);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, bytes.Take(4).ToArray());

        using var outOfRange = await client.GetAsync($"/api/ask/{id}/preview?file=two-pages.pdf&page=3");
        Assert.Equal(HttpStatusCode.NotFound, outOfRange.StatusCode);
    }
}
