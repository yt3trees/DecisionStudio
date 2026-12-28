using System.Text;
using Decision.Core.Engine;
using Decision.Core.Work;
using SkiaSharp;
using Xunit;

namespace Decision.Tests;

/// <summary>Images and scanned or hybrid PDFs: OCR layout, cache, vision AI reading and the tests around them.</summary>
public sealed class ImageDocumentTextTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("image-document-text").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ---- Helpers ----

    private static byte[] Png(string text, int width = 1200, int height = 300, float fontSize = 64, string family = "Arial")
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

    private sealed class FakeImageReader : IImageTextReader
    {
        public string Text { get; init; } = "画像の本文";
        public string? Problem { get; init; }
        public string? WarningCode { get; init; }
        public string? EngineUsed { get; init; } = "local";
        public int Calls { get; private set; }
        public byte[]? LastBytes { get; private set; }
        public string? LastFileName { get; private set; }

        public Task<ImageOcrStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ImageOcrStatus(true, ["ja"], true, true));

        public Task<ImageReadResult> ReadImageAsync(byte[] imageBytes, string fileName, DocumentReadOptions options, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastBytes = imageBytes;
            LastFileName = fileName;
            return Task.FromResult(new ImageReadResult(Text, Problem, WarningCode, EngineUsed));
        }
    }

    private sealed class VisionFakeRunner : IPipelineAiRunner
    {
        public bool Succeed { get; init; } = true;
        public string Reply { get; init; } = "# Transcribed text";
        public string? Engine { get; private set; }
        public PipelineAiRequest? Request { get; private set; }
        public bool FileExisted { get; private set; }
        public string? WorkDirectory { get; private set; }
        public SKSizeI ImageSize { get; private set; }

        public Task<PipelineAiResult> RunAsync(string engine, PipelineAiRequest request, CancellationToken cancellationToken = default)
        {
            Engine = engine;
            Request = request;
            WorkDirectory = request.WorkDirectory;
            var imagePath = Path.Combine(request.WorkDirectory, "image.png");
            FileExisted = File.Exists(imagePath);
            if (FileExisted)
            {
                using var bitmap = SKBitmap.Decode(imagePath);
                if (bitmap is not null) ImageSize = new SKSizeI(bitmap.Width, bitmap.Height);
            }

            return Task.FromResult(new PipelineAiResult
            {
                Success = Succeed,
                Text = Succeed ? Reply : string.Empty,
                Error = Succeed ? null : "vision failed"
            });
        }
    }

    // ---- 1. Cache ----

    [Fact]
    public void CacheStoresByFileAndMode_AndIgnoresDamagedFiles()
    {
        var directory = Path.Combine(_dir, "cache");
        var bytes = Encoding.UTF8.GetBytes("image-bytes");
        var store = new OcrCacheStore(directory);
        var local = new DocumentReadOptions { ImageMode = ImageReadMode.Local, CacheDirectory = directory };
        var ai = new DocumentReadOptions { ImageMode = ImageReadMode.Ai, AiEngine = "claude", AiModel = "haiku", CacheDirectory = directory };
        var off = new DocumentReadOptions { ImageMode = ImageReadMode.Off, CacheDirectory = directory };

        Assert.True(store.Enabled);
        var localKey = store.KeyFor(bytes, local);
        var aiKey = store.KeyFor(bytes, ai);
        Assert.NotNull(localKey);
        Assert.NotNull(aiKey);
        Assert.NotEqual(localKey, aiKey);
        Assert.Null(store.KeyFor(bytes, off));

        Assert.False(store.TryRead(localKey, out _));
        Assert.True(store.Write(localKey, new OcrCacheEntry { Text = "ローカル", WarningCode = "ocr_no_japanese_pack", EngineUsed = "local" }));
        Assert.True(store.TryRead(localKey, out var hit));
        Assert.Equal("ローカル", hit.Text);
        Assert.Equal("ocr_no_japanese_pack", hit.WarningCode);
        Assert.Equal("local", hit.EngineUsed);

        // Another mode does not see the local result.
        Assert.False(store.TryRead(aiKey, out _));
        Assert.True(store.Write(aiKey, new OcrCacheEntry { Text = "AI", EngineUsed = "ai" }));
        Assert.True(store.TryRead(aiKey, out var aiHit));
        Assert.Equal("AI", aiHit.Text);

        // A damaged file is a miss, not an error.
        File.WriteAllText(Path.Combine(directory, localKey + ".json"), "{not json");
        Assert.False(store.TryRead(localKey, out _));

        // No temporary files are left behind.
        Assert.DoesNotContain(Directory.GetFiles(directory), f => f.EndsWith(".tmp", StringComparison.Ordinal));

        // An empty directory turns caching off.
        var disabled = new OcrCacheStore(null);
        Assert.False(disabled.Enabled);
        Assert.Null(disabled.KeyFor(bytes, local));
        Assert.False(disabled.TryRead(localKey, out _));
        Assert.False(disabled.Write(localKey, new OcrCacheEntry { Text = "x" }));
    }

    [Theory]
    [InlineData("local", ImageReadMode.Local)]
    [InlineData("AI", ImageReadMode.Ai)]
    [InlineData(" off ", ImageReadMode.Off)]
    [InlineData(null, ImageReadMode.Local)]
    [InlineData("unknown", ImageReadMode.Local)]
    public void ImageReadModeIsParsedFromStrings_WithLocalAsDefault(string? value, ImageReadMode expected) =>
        Assert.Equal(expected, ImageReadModes.Parse(value));

    // ---- 2. Layout reconstruction ----

    [Fact]
    public void OcrWordsFormRows_WithTabsBetweenColumns_AndSpacesBetweenWords()
    {
        OcrWord W(string text, double x, double y, double width = 40, double height = 20) => new(text, x, y, width, height);

        var table = new[]
        {
            W("項目", 10, 10, 60), W("金額", 300, 10, 60),
            W("保守", 10, 50, 60), W("1000", 300, 50, 80)
        };

        Assert.Equal("項目\t金額\n保守\t1000", WindowsOcrImageReader.ReconstructText(table));

        // Normal word spacing stays a space; a slightly lower baseline joins the same row.
        var sentence = new[] { W("Invoice", 10, 10, 50), W("2026", 70, 13, 40) };
        Assert.Equal("Invoice 2026", WindowsOcrImageReader.ReconstructText(sentence));

        // Japanese characters sit almost edge to edge, so they must not get spaces between them.
        var japanese = new[] { W("請", 10, 10, 20), W("求", 32, 10, 20), W("書", 54, 10, 20) };
        Assert.Equal("請求書", WindowsOcrImageReader.ReconstructText(japanese));

        // Columns are grouped by Y, not by the order OCR returned them.
        var shuffled = new[] { W("right", 400, 10), W("below", 10, 60), W("left", 10, 10) };
        Assert.Equal("left\tright\nbelow", WindowsOcrImageReader.ReconstructText(shuffled));

        Assert.Equal(string.Empty, WindowsOcrImageReader.ReconstructText([]));
    }

    // ---- 3. DocumentText.ReadAsync with an injected reader ----

    [Fact]
    public async Task ReadAsyncOnAnImage_UsesTheInjectedReader_AndReturnsItsText()
    {
        var path = Path.Combine(_dir, "scan.png");
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
        var reader = new FakeImageReader { Text = "読み取った本文" };

        var result = await DocumentText.ReadAsync(path, new DocumentReadOptions { ImageMode = ImageReadMode.Local, ImageReader = reader });

        Assert.Null(result.Problem);
        Assert.Equal("読み取った本文", result.Text);
        Assert.Equal(1, result.Pages);
        Assert.Equal(1, result.OcrPages);
        Assert.False(result.FromCache);
        Assert.Equal(1, reader.Calls);
        Assert.Equal("scan.png", reader.LastFileName);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, reader.LastBytes);
    }

    [Fact]
    public async Task ReadAsyncOnAnImage_PropagatesTheWarningCode()
    {
        var path = Path.Combine(_dir, "warning.png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var reader = new FakeImageReader { Text = "text", WarningCode = "ocr_no_japanese_pack" };

        var result = await DocumentText.ReadAsync(path, new DocumentReadOptions { ImageReader = reader });

        Assert.Equal("ocr_no_japanese_pack", result.WarningCode);
        Assert.Null(result.Problem);
    }

    [Fact]
    public async Task ReadAsyncOnAnImage_OffLeavesItUnread()
    {
        var path = Path.Combine(_dir, "off.png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var reader = new FakeImageReader();

        var result = await DocumentText.ReadAsync(path, new DocumentReadOptions { ImageMode = ImageReadMode.Off, ImageReader = reader });

        Assert.Equal("image_disabled", result.Problem);
        Assert.Equal(string.Empty, result.Text);
        Assert.Equal(0, reader.Calls);
    }

    [Fact]
    public async Task ReadAsyncOnAnImage_ReportsAProblemFromTheReader()
    {
        var path = Path.Combine(_dir, "unavailable.png");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var reader = new FakeImageReader { Problem = "ocr_unavailable" };

        var result = await DocumentText.ReadAsync(path, new DocumentReadOptions { ImageReader = reader });

        Assert.Equal("ocr_unavailable", result.Problem);
        Assert.Equal(string.Empty, result.Text);
    }

    [Fact]
    public async Task ReadAsyncOnAnImage_SecondRunComesFromTheCache_InEveryModeApartFromOff()
    {
        var directory = Path.Combine(_dir, "image-cache");
        var path = Path.Combine(_dir, "cached.jpg");
        await File.WriteAllBytesAsync(path, [9, 8, 7, 6]);
        var options = new DocumentReadOptions { ImageMode = ImageReadMode.Local, CacheDirectory = directory, ImageReader = new FakeImageReader { Text = "cached text" } };

        var first = await DocumentText.ReadAsync(path, options);
        Assert.False(first.FromCache);
        Assert.Equal("cached text", first.Text);

        // A different reader returning different text proves the cached answer is used.
        var secondOptions = new DocumentReadOptions { ImageMode = ImageReadMode.Local, CacheDirectory = directory, ImageReader = new FakeImageReader { Text = "should not be used" } };
        var second = await DocumentText.ReadAsync(path, secondOptions);
        Assert.True(second.FromCache);
        Assert.Equal("cached text", second.Text);
        Assert.Equal(1, second.OcrPages);

        // AI mode has its own cache entry, so it still asks its reader.
        var aiFake = new FakeImageReader { Text = "ai text" };
        var ai = await DocumentText.ReadAsync(path, new DocumentReadOptions
        {
            ImageMode = ImageReadMode.Ai, CacheDirectory = directory, AiEngine = "claude", AiModel = "m1", ImageReader = aiFake
        });
        Assert.False(ai.FromCache);
        Assert.Equal(1, aiFake.Calls);
        Assert.Equal("ai text", ai.Text);
    }

    [Fact]
    public void ImageExtensionsAreRecognised_AndCanReadKeepsImagesOptIn()
    {
        foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff", ".PNG" })
        {
            Assert.True(DocumentText.IsImage(ext));
            Assert.False(DocumentText.CanRead(ext));
            Assert.True(DocumentText.CanRead(ext, includeImages: true));
            Assert.True(DocumentText.CanReadDocumentOrImage(ext));
        }

        Assert.False(DocumentText.IsImage(".pdf"));
        Assert.False(DocumentText.IsImage(".doc"));
        Assert.True(DocumentText.CanRead(".docx"));
        Assert.True(DocumentText.CanRead(".pdf"));
    }

    // ---- 4. Real Windows OCR ----

    [Fact]
    public async Task LocalWindowsOcrReadsAGeneratedPng()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var reader = new WindowsOcrImageReader();
        var status = await reader.GetStatusAsync();
        if (!status.Available) return; // No OCR language pack on this PC: the screen shows setup instructions instead.

        var path = Path.Combine(_dir, "invoice-ocr.png");
        await File.WriteAllBytesAsync(path, Png("INVOICE 2026", 1200, 300, 72));

        var result = await DocumentText.ReadAsync(path, new DocumentReadOptions
        {
            ImageMode = ImageReadMode.Local,
            ImageReader = reader,
            CacheDirectory = Path.Combine(_dir, "ocr-cache")
        });

        Assert.Null(result.Problem);
        Assert.Contains("2026", result.Text);
        Assert.Equal(1, result.OcrPages);
        if (status.HasJapanese) Assert.Null(result.WarningCode);
        else Assert.Equal("ocr_no_japanese_pack", result.WarningCode);
    }

    [Fact]
    public async Task LocalWindowsOcrReadsJapanese_WhenTheJapanesePackIsInstalled()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var reader = new WindowsOcrImageReader();
        var status = await reader.GetStatusAsync();
        if (!status.Available || !status.HasJapanese) return;

        var path = Path.Combine(_dir, "japanese-ocr.png");
        await File.WriteAllBytesAsync(path, Png("請求書 2026", 1200, 300, 72, "Yu Gothic"));

        var result = await DocumentText.ReadAsync(path, new DocumentReadOptions { ImageMode = ImageReadMode.Local, ImageReader = reader });

        Assert.Null(result.Problem);
        Assert.Contains("2026", result.Text);
        Assert.Contains("請求", result.Text);
    }

    // ---- 5. Vision AI ----

    [Fact]
    public async Task AiVisionReadsWithReadOnlyTools_ResizesAndCleansUp()
    {
        var big = Png("TEXT", 2400, 1200, 100);
        var runner = new VisionFakeRunner { Reply = "# Transcribed" };
        var options = new DocumentReadOptions
        {
            ImageMode = ImageReadMode.Ai,
            AiEngine = "claude",
            AiModel = "haiku",
            AiRunner = runner
        };

        var result = await new AiVisionImageReader().ReadImageAsync(big, "big.png", options);

        Assert.Null(result.Problem);
        Assert.Equal("# Transcribed", result.Text);
        Assert.Equal("ai", result.EngineUsed);

        Assert.Equal("claude", runner.Engine);
        Assert.NotNull(runner.Request);
        Assert.True(runner.FileExisted);
        Assert.Equal(new[] { "Read" }, runner.Request!.Tools);
        Assert.Equal(new[] { "Read" }, runner.Request.AllowedTools);
        Assert.Equal(3, runner.Request.MaxTurns);
        Assert.Equal(120, runner.Request.TimeoutSec);
        Assert.Equal("haiku", runner.Request.Model);
        Assert.Contains("image.png", runner.Request.Prompt);
        Assert.Contains("Markdown", runner.Request.Prompt);

        // Longest side is capped at 1600 and the aspect ratio is kept.
        Assert.Equal(1600, Math.Max(runner.ImageSize.Width, runner.ImageSize.Height));
        Assert.Equal(800, runner.ImageSize.Height);
        Assert.Equal(1600, runner.ImageSize.Width);

        // The throwaway folder is gone once the call is done.
        Assert.NotNull(runner.WorkDirectory);
        Assert.False(Directory.Exists(runner.WorkDirectory!));
    }

    [Fact]
    public async Task AiVisionLeavesSmallImagesAlone_AndReportsFailures()
    {
        var small = Png("TEXT", 400, 200, 32, "Arial");
        var runner = new VisionFakeRunner { Reply = "done" };
        var reader = new AiVisionImageReader();

        var result = await reader.ReadImageAsync(small, "small.png", new DocumentReadOptions { ImageMode = ImageReadMode.Ai, AiRunner = runner });

        Assert.Null(result.Problem);
        Assert.Equal("done", result.Text);
        Assert.Equal(400, runner.ImageSize.Width);
        Assert.Equal(200, runner.ImageSize.Height);

        var failed = await reader.ReadImageAsync(small, "small.png",
            new DocumentReadOptions { ImageMode = ImageReadMode.Ai, AiRunner = new VisionFakeRunner { Succeed = false } });
        Assert.Equal("ai_failed", failed.Problem);

        var unavailable = await reader.ReadImageAsync(small, "small.png", new DocumentReadOptions { ImageMode = ImageReadMode.Ai });
        Assert.Equal("ai_unavailable", unavailable.Problem);
    }

    // ---- 6. Hybrid PDF ----

    [Fact]
    public async Task HybridPdf_OcrsOnlyPagesWithLittleTextAndAnImage()
    {
        var path = WritePdfWithImagePages(_dir, "hybrid.pdf",
            new PdfPageSpec("Normal text page with enough characters", null),
            new PdfPageSpec("WM", "image"),
            new PdfPageSpec("This page has a long text layer of more than twenty characters", "image"));
        var fake = new FakeImageReader { Text = "画像から読んだ本文" };

        var result = await DocumentText.ReadAsync(path, new DocumentReadOptions { ImageMode = ImageReadMode.Local, ImageReader = fake });

        Assert.Null(result.Problem);
        Assert.Equal(3, result.Pages);
        Assert.Equal(1, result.OcrPages);
        Assert.Equal(1, fake.Calls);
        Assert.Contains("Normal text page with enough characters", result.Text);
        Assert.Contains("画像から読んだ本文", result.Text);
        Assert.Contains("This page has a long text layer of more than twenty characters", result.Text);
        // The short watermark is replaced by what the OCR read from the scanned page.
        Assert.DoesNotContain("WM", result.Text);

        // The page passed to the reader is a real rendered PNG.
        Assert.NotNull(fake.LastBytes);
        Assert.True(fake.LastBytes!.Length > 0);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, fake.LastBytes!.Take(4).ToArray());
        Assert.Equal("page-2.png", fake.LastFileName);
    }

    [Fact]
    public async Task HybridPdf_OffKeepsTheOldPlaceholderAndDoesNotOcr()
    {
        var path = WritePdfWithImagePages(_dir, "hybrid-off.pdf",
            new PdfPageSpec("Normal text page with enough characters", null),
            new PdfPageSpec("", "image"));
        var fake = new FakeImageReader();

        var result = await DocumentText.ReadAsync(path, new DocumentReadOptions { ImageMode = ImageReadMode.Off, ImageReader = fake });

        Assert.Null(result.Problem);
        Assert.Equal(0, fake.Calls);
        Assert.Equal(0, result.OcrPages);
        Assert.Contains("Normal text page with enough characters", result.Text);
        Assert.Contains("このページは画像のため読み取れていません", result.Text);
    }

    [Fact]
    public async Task ScannedPdf_UsesOcrText_AndNamesTheProblemWhenOcrCannotRun()
    {
        var path = WritePdfWithImagePages(_dir, "scanned.pdf", new PdfPageSpec("", "image"));
        var fake = new FakeImageReader { Text = "スキャンした本文" };

        var read = await DocumentText.ReadAsync(path, new DocumentReadOptions { ImageMode = ImageReadMode.Local, ImageReader = fake });
        Assert.Null(read.Problem);
        Assert.Equal("スキャンした本文", read.Text);
        Assert.Equal(1, read.OcrPages);

        var unavailable = await DocumentText.ReadAsync(path,
            new DocumentReadOptions { ImageMode = ImageReadMode.Local, ImageReader = new FakeImageReader { Problem = "ocr_unavailable" } });
        Assert.Equal("ocr_unavailable", unavailable.Problem);
        Assert.Equal(string.Empty, unavailable.Text);

        var off = await DocumentText.ReadAsync(path, new DocumentReadOptions { ImageMode = ImageReadMode.Off });
        Assert.Equal("scanned", off.Problem);
    }

    [Fact]
    public async Task HybridPdf_SecondRunIsServedFromTheCache_WhenOcrWasNeeded()
    {
        var directory = Path.Combine(_dir, "pdf-cache");
        var path = WritePdfWithImagePages(_dir, "cached.pdf",
            new PdfPageSpec("Normal text page with enough characters", null),
            new PdfPageSpec("WM", "image"));
        var firstFake = new FakeImageReader { Text = "OCR結果" };

        var first = await DocumentText.ReadAsync(path, new DocumentReadOptions
        {
            ImageMode = ImageReadMode.Local, CacheDirectory = directory, ImageReader = firstFake
        });
        Assert.False(first.FromCache);
        Assert.Equal(1, firstFake.Calls);
        Assert.Equal(1, first.OcrPages);

        var secondFake = new FakeImageReader { Text = "別の結果" };
        var second = await DocumentText.ReadAsync(path, new DocumentReadOptions
        {
            ImageMode = ImageReadMode.Local, CacheDirectory = directory, ImageReader = secondFake
        });
        Assert.True(second.FromCache);
        Assert.Equal(0, secondFake.Calls);
        Assert.Equal(first.Text, second.Text);
        Assert.Equal(1, second.OcrPages);
    }

    // ---- Minimal PDF writer with image XObjects ----

    private sealed record PdfPageSpec(string Text, string? Image);

    private static string WritePdfWithImagePages(string folder, string name, params PdfPageSpec[] pages)
    {
        static string Stream(string content) => $"<< /Length {content.Length} >>\nstream\n{content}\nendstream";
        const string imageStream = "FF0000FF0000FF0000FF0000FF0000FF0000FF0000FF0000FF0000FF0000FF0000FF0000FF0000FF0000FF0000FF0000>";

        // 1 catalog, 2 pages, 3 font, 4 image, then a page and its content each.
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            string.Empty,
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            $"<< /Type /XObject /Subtype /Image /Width 4 /Height 4 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /ASCIIHexDecode /Length {imageStream.Length} >>\nstream\n{imageStream}\nendstream"
        };

        var kids = new List<string>();
        foreach (var page in pages)
        {
            var pageNumber = objects.Count + 1;
            var contentNumber = pageNumber + 1;
            kids.Add($"{pageNumber} 0 R");
            var xobject = page.Image is null ? string.Empty : " /XObject << /Im1 4 0 R >>";
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R >>{xobject} >> /Contents {contentNumber} 0 R >>");
            var content = new StringBuilder();
            if (page.Image is not null) content.Append("q 200 0 0 100 50 650 cm /Im1 Do Q\n");
            if (page.Text.Length > 0) content.Append($"BT /F1 10 Tf 1 0 0 1 50 550 Tm ({page.Text}) Tj ET\n");
            objects.Add(Stream(content.ToString()));
        }

        objects[1] = $"<< /Type /Pages /Kids [{string.Join(' ', kids)}] /Count {pages.Length} >>";

        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var table = pdf.Length;
        pdf.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{table}\n%%EOF\n");

        var path = Path.Combine(folder, name);
        File.WriteAllText(path, pdf.ToString(), Encoding.ASCII);
        return path;
    }
}
