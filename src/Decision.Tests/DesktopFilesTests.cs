using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Decision.Web;
using Xunit;

namespace Decision.Tests;

public sealed class DesktopFilesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("desktop-files-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string WriteBytes(string name, byte[] bytes)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string WriteText(string name, string text)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return path;
    }

    private string WriteDocx(string name, string paragraph)
    {
        const string ns = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
        var path = Path.Combine(_root, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Put(string entry, string text)
        {
            using var writer = new StreamWriter(zip.CreateEntry(entry).Open(), new UTF8Encoding(false));
            writer.Write(text);
        }

        Put("_rels/.rels", $"<Relationships><Relationship Id=\"r1\" Type=\"{rel}officeDocument\" Target=\"word/document.xml\"/></Relationships>");
        Put("word/document.xml", $"<w:document xmlns:w=\"{ns}\"><w:body><w:p><w:r><w:t>{paragraph}</w:t></w:r></w:p></w:body></w:document>");
        return path;
    }

    private string WriteXlsx(string name, string cellText)
    {
        const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        var path = Path.Combine(_root, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Put(string entry, string text)
        {
            using var writer = new StreamWriter(zip.CreateEntry(entry).Open(), new UTF8Encoding(false));
            writer.Write(text);
        }

        Put("_rels/.rels", $"<Relationships><Relationship Id=\"r1\" Type=\"{rel}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
        Put("xl/workbook.xml", $"<workbook xmlns=\"{main}\" xmlns:r=\"{rel}\"><sheets><sheet name=\"Sheet1\" sheetId=\"1\" r:id=\"s1\"/></sheets></workbook>");
        Put("xl/_rels/workbook.xml.rels", $"<Relationships><Relationship Id=\"s1\" Type=\"{rel}/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
        Put("xl/worksheets/sheet1.xml", $"<worksheet xmlns=\"{main}\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>{cellText}</t></is></c></row></sheetData></worksheet>");
        return path;
    }

    [Fact]
    public async Task ReadAsync_ReadsTextAndBinaryImagesProperly()
    {
        var txtPath = WriteText("note.txt", "こんにちは");
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF, 0xFE };
        var pngPath = WriteBytes("photo.png", pngBytes);

        var items = await DesktopFiles.ReadAsync([txtPath, pngPath]);
        Assert.Equal(2, items.Count);

        var txt = JsonDocument.Parse(JsonSerializer.Serialize(items[0])).RootElement;
        Assert.Equal("note.txt", txt.GetProperty("name").GetString());
        Assert.Equal("こんにちは", txt.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, txt.GetProperty("data").ValueKind);

        var img = JsonDocument.Parse(JsonSerializer.Serialize(items[1])).RootElement;
        Assert.Equal("photo.png", img.GetProperty("name").GetString());
        Assert.Equal(string.Empty, img.GetProperty("text").GetString());
        Assert.Equal(pngBytes, Convert.FromBase64String(img.GetProperty("data").GetString()!));
    }

    [Fact]
    public async Task ReadAsync_ReadsDocxAndXlsxWithExtractedTextAndBase64Bytes()
    {
        var docxPath = WriteDocx("contract.docx", "秘密保持条項");
        var xlsxPath = WriteXlsx("claims.xlsx", "出張費精算");
        var items = await DesktopFiles.ReadAsync([docxPath, xlsxPath]);
        Assert.Equal(2, items.Count);

        var docx = JsonDocument.Parse(JsonSerializer.Serialize(items[0])).RootElement;
        Assert.Equal("contract.docx", docx.GetProperty("name").GetString());
        Assert.Contains("秘密保持条項", docx.GetProperty("text").GetString());
        Assert.Equal(File.ReadAllBytes(docxPath), Convert.FromBase64String(docx.GetProperty("data").GetString()!));

        var xlsx = JsonDocument.Parse(JsonSerializer.Serialize(items[1])).RootElement;
        Assert.Equal("claims.xlsx", xlsx.GetProperty("name").GetString());
        Assert.Contains("出張費精算", xlsx.GetProperty("text").GetString());
        Assert.Equal(File.ReadAllBytes(xlsxPath), Convert.FromBase64String(xlsx.GetProperty("data").GetString()!));
    }

    [Fact]
    public async Task ReadAsync_CorruptedDocxDoesNotThrowAndMissingFileThrows()
    {
        var broken = WriteText("broken.docx", "not a zip archive");
        var items = await DesktopFiles.ReadAsync([broken]);
        var item = JsonDocument.Parse(JsonSerializer.Serialize(Assert.Single(items))).RootElement;
        Assert.Equal("broken.docx", item.GetProperty("name").GetString());
        Assert.Equal(string.Empty, item.GetProperty("text").GetString());
        Assert.Equal(File.ReadAllBytes(broken), Convert.FromBase64String(item.GetProperty("data").GetString()!));

        var missing = Path.Combine(_root, "does-not-exist.txt");
        await Assert.ThrowsAsync<FileNotFoundException>(() => DesktopFiles.ReadAsync([missing]));
    }

    [Fact]
    public void Read_EnforcesFileCountLimit()
    {
        var path = WriteText("one.txt", "a");
        var paths = Enumerable.Repeat(path, DesktopFiles.MaxFiles + 1).ToList();
        Assert.Throws<InvalidOperationException>(() => DesktopFiles.Read(paths));
    }

    [Fact]
    public async Task ReadAsync_EnforcesSingleImageSizeLimit()
    {
        var bigPng = Path.Combine(_root, "big.png");
        using (var fs = File.Create(bigPng))
        {
            fs.SetLength(DesktopFiles.MaxFileBytes + 1);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => DesktopFiles.ReadAsync([bigPng]));
    }

    [Fact]
    public async Task ReadAsync_EnforcesTotalSizeLimitBeforeReadingContents()
    {
        var files = new List<string>();
        // 11 * 5 MB = 55 MB > 50 MB total cap (even though each file is individually within MaxFileBytes).
        for (var i = 0; i < 11; i++)
        {
            var path = Path.Combine(_root, $"part-{i}.txt");
            using (var fs = File.Create(path))
            {
                fs.SetLength(DesktopFiles.MaxFileBytes);
            }

            files.Add(path);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => DesktopFiles.ReadAsync(files));
    }

    [Theory]
    [InlineData("en-US", "Approval needed before running", "Expense flow: 2 step(s) waiting for approval.", "Run failed", "Expense flow", "Review the AI proposal", "3 proposal(s) waiting for review.", "Run completed", "Expense flow: 5 processed, 1 error(s).")]
    [InlineData("ja-JP", "実行前の確認が必要です", "Expense flow: 2 件の処理が承認待ちです。", "実行に失敗しました", "Expense flow", "AI の提案を確認してください", "3 件の提案が確認待ちです。", "実行が完了しました", "Expense flow: 5 件を処理しました (エラー 1 件)。")]
    public void ShellTextNotification_CoversAllStatusBranches(
        string cultureName,
        string pendingTitle, string pendingBody,
        string failedTitle, string failedBody,
        string proposalTitle, string proposalBody,
        string doneTitle, string doneBody)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo(cultureName);
        try
        {
            var pending = ShellText.Notification(new ActivityReport(ActivityKind.Pipeline, "Expense flow", PendingApprovals: 2));
            Assert.Equal((pendingTitle, pendingBody), pending);

            var failed = ShellText.Notification(new ActivityReport(ActivityKind.Pipeline, "Expense flow", Failed: true));
            Assert.Equal((failedTitle, failedBody), failed);

            var proposals = ShellText.Notification(new ActivityReport(ActivityKind.Chat, "Expense flow", Proposals: 3));
            Assert.Equal((proposalTitle, proposalBody), proposals);

            var done = ShellText.Notification(new ActivityReport(ActivityKind.Pipeline, "Expense flow", Processed: 5, Errors: 1));
            Assert.Equal((doneTitle, doneBody), done);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Theory]
    [InlineData("en-US", ActivityKind.Decision, "Run completed", "Decision")]
    [InlineData("en-US", ActivityKind.Batch, "Run completed", "Folder batch")]
    [InlineData("en-US", ActivityKind.Test, "Run completed", "Tests")]
    [InlineData("en-US", ActivityKind.Preprocess, "Run completed", "Preprocess")]
    [InlineData("en-US", ActivityKind.PostAction, "Run completed", "Post-action")]
    [InlineData("en-US", ActivityKind.Chat, "Run completed", "AI chat")]
    [InlineData("en-US", ActivityKind.Pipeline, "Run completed", "Pipeline")]
    [InlineData("ja-JP", ActivityKind.Decision, "実行が完了しました", "判定")]
    [InlineData("ja-JP", ActivityKind.Batch, "実行が完了しました", "フォルダ一括判定")]
    [InlineData("ja-JP", ActivityKind.Test, "実行が完了しました", "テスト")]
    [InlineData("ja-JP", ActivityKind.Preprocess, "実行が完了しました", "前処理")]
    [InlineData("ja-JP", ActivityKind.PostAction, "実行が完了しました", "後続処理")]
    [InlineData("ja-JP", ActivityKind.Chat, "実行が完了しました", "AI チャット")]
    [InlineData("ja-JP", ActivityKind.Pipeline, "実行が完了しました", "パイプライン")]
    public void ShellTextNotification_FallsBackToActivityKindWhenNameAndProcessedAreMissing(
        string cultureName, ActivityKind kind, string expectedTitle, string expectedBody)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo(cultureName);
        try
        {
            var result = ShellText.Notification(new ActivityReport(kind, Name: "   ", Processed: null));
            Assert.Equal((expectedTitle, expectedBody), result);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
