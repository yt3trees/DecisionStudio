using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Decision.Core.Chat;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Core.Work;
using Xunit;

namespace Decision.Tests;

/// <summary>Word and PDF files: their text, and reading them as pipeline, bulk and chat input.</summary>
public sealed class DocumentTextTests : IDisposable
{
    /// <summary>The bundled contracts are binary files: a patch or an editor that treats them as text destroys them.</summary>
    [Fact]
    public void EveryBundledContractCanBeRead()
    {
        var dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "samples", "contracts"))) dir = Path.GetDirectoryName(dir) ?? throw new DirectoryNotFoundException("samples/contracts");
        var files = Directory.GetFiles(Path.Combine(dir, "samples", "contracts", "inbox"));
        Assert.Equal(30, files.Length);
        Assert.All(files, f => Assert.Contains("株式会社青葉商事", DocumentText.Read(f).Text));
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("document-text").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private const string Ns = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";

    private string Docx(string name, string body, params (string Part, string Xml)[] parts)
    {
        var path = Path.Combine(_dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Put(string entry, string text)
        {
            using var writer = new StreamWriter(zip.CreateEntry(entry).Open());
            writer.Write(text);
        }

        Put("_rels/.rels", $"<Relationships><Relationship Id=\"r1\" Type=\"{Rel}officeDocument\" Target=\"word/document.xml\"/></Relationships>");
        Put("word/document.xml", $"<w:document xmlns:w=\"{Ns}\" xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\"><w:body>{body}</w:body></w:document>");
        Put("word/_rels/document.xml.rels", "<Relationships>" + string.Concat(parts.Select((p, i) =>
            $"<Relationship Id=\"r{i}\" Type=\"{Rel}{p.Part.TrimEnd('1', '2')}\" Target=\"{p.Part}.xml\"/>")) + "</Relationships>");
        foreach (var (part, xml) in parts) Put($"word/{part}.xml", xml);
        return path;
    }

    private static string P(string text, string properties = "") => $"<w:p>{properties}<w:r><w:t xml:space=\"preserve\">{text}</w:t></w:r></w:p>";

    private static string Cell(string text) => $"<w:tc>{P(text)}</w:tc>";

    [Fact]
    public void WordGivesParagraphsTablesListsNotesAndHeadersOnce()
    {
        string Item(int level) => $"<w:pPr><w:numPr><w:ilvl w:val=\"{level}\"/><w:numId w:val=\"1\"/></w:numPr></w:pPr>";
        var numbering = $"<w:numbering xmlns:w=\"{Ns}\"><w:abstractNum w:abstractNumId=\"0\">"
            + "<w:lvl w:ilvl=\"0\"><w:start w:val=\"1\"/><w:numFmt w:val=\"decimal\"/><w:lvlText w:val=\"第%1条\"/></w:lvl>"
            + "<w:lvl w:ilvl=\"1\"><w:numFmt w:val=\"bullet\"/></w:lvl>"
            + "</w:abstractNum><w:num w:numId=\"1\"><w:abstractNumId w:val=\"0\"/></w:num></w:numbering>";
        var header = $"<w:hdr xmlns:w=\"{Ns}\">{P("社外秘")}</w:hdr>";
        var notes = $"<w:footnotes xmlns:w=\"{Ns}\"><w:footnote w:type=\"separator\" w:id=\"0\">{P("----")}</w:footnote><w:footnote w:id=\"7\">{P("別紙を参照")}</w:footnote></w:footnotes>";
        var body = P("目的", Item(0))
            + P("甲の業務", Item(1))
            + P("支払", Item(0))
            + "<w:p><w:pPr><w:tabs><w:tab w:val=\"left\" w:pos=\"100\"/></w:tabs></w:pPr><w:r><w:t>支払は</w:t></w:r>"
            + "<w:del><w:r><w:delText>60</w:delText><w:tab/></w:r></w:del><w:ins><w:r><w:t>30</w:t></w:r></w:ins><w:r><w:t>日以内</w:t></w:r><w:r><w:footnoteReference w:id=\"7\"/></w:r></w:p>"
            + $"<w:tbl><w:tr>{Cell("項目")}{Cell("金額")}</w:tr><w:sdt><w:sdtContent><w:tr>{Cell("保守")}{Cell("10万円")}</w:tr></w:sdtContent></w:sdt></w:tbl>"
            + $"<mc:AlternateContent><mc:Choice>{P("枠内")}</mc:Choice><mc:Fallback>{P("枠内")}</mc:Fallback></mc:AlternateContent>";

        var read = DocumentText.Read(Docx("a.docx", body, ("numbering", numbering), ("header1", header), ("header2", header), ("footnotes", notes)));

        Assert.Null(read.Problem);
        Assert.Equal("社外秘\n第1条 目的\n  - 甲の業務\n第2条 支払\n支払は30日以内[1]\n項目\t金額\n保守\t10万円\n枠内\n[1] 別紙を参照", read.Text);
    }

    [Fact]
    public void DamagedLockedOversizedAndDeeplyNestedWordFilesAreNamed()
    {
        var broken = Path.Combine(_dir, "broken.docx");
        File.WriteAllText(broken, "not a zip");
        Assert.Equal("unreadable", DocumentText.Read(broken).Problem);

        var locked = Path.Combine(_dir, "locked.docx");
        File.WriteAllBytes(locked, [0xD0, 0xCF, 0x11, 0xE0, .. new byte[100], .. Encoding.Unicode.GetBytes("EncryptedPackage")]);
        Assert.Equal("locked", DocumentText.Read(locked).Problem);

        // Small on disk, 60 MB unpacked.
        Assert.Equal("unreadable", DocumentText.Read(Docx("bomb.docx", P(new string('a', 60 * 1024 * 1024)))).Problem);

        var deep = string.Concat(Enumerable.Repeat("<w:sdt>", 100_000)) + string.Concat(Enumerable.Repeat("</w:sdt>", 100_000));
        Assert.Equal("unreadable", DocumentText.Read(Docx("deep.docx", deep)).Problem);

        var dtd = Docx("dtd.docx", P("x"), ("footnotes", "<!DOCTYPE a [<!ENTITY e \"boom\">]><a>&e;</a>"));
        Assert.Equal("unreadable", DocumentText.Read(dtd).Problem);

        Assert.False(DocumentText.CanRead(".doc"));
    }

    [Fact]
    public void OleEncryptedMarkerAcrossChunkBoundaryAndHugeSparseOleAreHandledSafely()
    {
        // Place the UTF-16LE "EncryptedPackage" marker straddling the 64 KB chunk boundary.
        var boundaryPath = Path.Combine(_dir, "boundary-locked.docx");
        var marker = Encoding.Unicode.GetBytes("EncryptedPackage");
        using (var fs = File.Create(boundaryPath))
        {
            fs.Write([0xD0, 0xCF, 0x11, 0xE0]);
            fs.Position = 64 * 1024 - 10;
            fs.Write(marker);
        }

        Assert.Equal("locked", DocumentText.Read(boundaryPath).Problem);

        // Sparse OLE file larger than 2 GiB (would overflow int / OOM with new byte[stream.Length]).
        var hugeOle = Path.Combine(_dir, "huge-ole.docx");
        using (var fs = File.Create(hugeOle))
        {
            fs.Write([0xD0, 0xCF, 0x11, 0xE0]);
            fs.SetLength(2500L * 1024 * 1024);
        }

        Assert.Equal("unreadable", DocumentText.Read(hugeOle).Problem);
    }

    [Fact]
    public void PdfGivesItsLinesWithoutExtraSpaces_AndPagesAreSeparated()
    {
        var path = TestPdf.WritePages(_dir, "a.pdf",
            [new(50, 700, "業務委託契約書"), new(50, 680, "支払期日は"), new(105, 680, "翌月末日"), new(50, 660, "Net"), new(75, 660, "30"), new(50, 640, "項目"), new(300, 640, "金額")],
            [new(50, 700, "二頁目")]);

        var read = DocumentText.Read(path);

        Assert.Null(read.Problem);
        Assert.Equal(2, read.Pages);
        Assert.Equal("業務委託契約書\n支払期日は翌月末日\nNet 30\n項目 金額\n\n二頁目", read.Text);
    }

    [Fact]
    public void TwoColumnsAreReadOneAfterTheOther_TableRowsStayTogether()
    {
        var page = new List<TestPdf.Line> { new(50, 750, "二段組みの見出しは左右の段をまたいで全体の幅に広がっています") };
        for (var i = 1; i <= 6; i++)
        {
            page.Add(new(50, 750 - i * 20, $"左の段の{i}行目の本文です。続きます"));
            page.Add(new(320, 750 - i * 20, $"右の段の{i}行目の本文です。続きます"));
        }

        page.Add(new(50, 560, "署名欄"));

        var text = DocumentText.Read(TestPdf.Write(_dir, "two.pdf", page)).Text.Split('\n');
        Assert.Equal(14, text.Length);
        Assert.Equal("署名欄", text[13]);
        Assert.StartsWith("二段組み", text[0]);
        Assert.Equal("左の段の6行目の本文です。続きます", text[6]);
        Assert.Equal("右の段の1行目の本文です。続きます", text[7]);

        var table = new List<TestPdf.Line>();
        for (var i = 1; i <= 8; i++)
        {
            table.Add(new(50, 750 - i * 20, $"項目{i}"));
            table.Add(new(320, 750 - i * 20, $"{i}00円"));
        }

        Assert.StartsWith("項目1 100円\n項目2 200円", DocumentText.Read(TestPdf.Write(_dir, "table.pdf", table)).Text);
    }

    [Fact]
    public void PdfWithExtremeCoordinatesDoesNotHangFindGutter()
    {
        var items = Enumerable.Range(0, 10)
            .Select(i => new TestPdf.Line(50, 750 - i * 16, $"line-{i}"))
            .Append(new TestPdf.Line(100_000_000, 750, "far"))
            .ToArray();
        var path = TestPdf.Write(_dir, "extreme.pdf", items);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var read = DocumentText.Read(path);
        sw.Stop();

        Assert.Null(read.Problem);
        Assert.Contains("line-0", read.Text);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Reading took too long: {sw.Elapsed}");
    }

    [Fact]
    public void ScannedProtectedAndDamagedPdfsAreNamed()
    {
        Assert.Equal("scanned", DocumentText.Read(TestPdf.Write(_dir, "scan.pdf", [])).Problem);
        Assert.Equal("locked", DocumentText.Read(TestPdf.Write(_dir, "locked.pdf", [new(50, 700, "秘密")], encrypted: true)).Problem);
        var broken = Path.Combine(_dir, "broken.pdf");
        File.WriteAllText(broken, "%PDF-1.7\nnothing here");
        Assert.Equal("unreadable", DocumentText.Read(broken).Problem);
    }

    private PipelineExecutionService Service()
    {
        var profiles = new DecisionProfileStore(Path.Combine(_dir, "profiles"));
        return new(profiles, new DecisionExecutionService(profiles, new MockDecisionBackend()),
            new PipelineStore(Path.Combine(_dir, "pipelines")), new PipelineRunStore(Path.Combine(_dir, "history", "pipeline-runs")), new ScriptExecutionService());
    }

    private string Inbox()
    {
        var inbox = Path.Combine(_dir, "inbox");
        Directory.CreateDirectory(inbox);
        File.Move(Docx("a.docx", P("自動更新あり")), Path.Combine(inbox, "a.docx"));
        TestPdf.Write(inbox, "b.pdf", [new(50, 700, "自動更新なし")]);
        TestPdf.Write(inbox, "c.pdf", []);
        File.WriteAllText(Path.Combine(inbox, "d.docx"), "damaged");
        return inbox;
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("files")]
    public async Task APipelineReadsWordAndPdf_AndSaysWhichItCouldNot(string source)
    {
        var inbox = Inbox();
        var input = source == "folder"
            ? new PipelineInputConfig { SourceType = "folder", FolderPath = inbox, SearchPattern = "*.pdf;*.docx" }
            : new PipelineInputConfig { SourceType = "files", FilePaths = [.. Directory.GetFiles(inbox).Order()] };

        var result = await Service().PreprocessAsync(new PipelineDefinition { Input = input });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(["a.docx", "b.pdf"], result.Records.Select(r => r.Source));
        Assert.Equal("自動更新あり", result.Records[0].Fields["content"]);
        Assert.False(result.Records[0].Fields.ContainsKey("pages"));
        Assert.Equal(1, result.Records[1].Fields["pages"]);
        Assert.Equal(2, result.SkippedCount);
        Assert.Contains(result.Logs, l => l.Level == "warn" && l.Message.Contains("c.pdf: no text inside"));
        Assert.Contains(result.Logs, l => l.Level == "warn" && l.Message.Contains("d.docx: could not be read"));
    }

    [Fact]
    public async Task TheKeywordFilterSearchesTheReadText_AndTheSizeLimitStillApplies()
    {
        var input = new PipelineInputConfig { SourceType = "folder", FolderPath = Inbox(), SearchPattern = "*.pdf;*.docx", ContentContains = "更新なし" };
        var filtered = await Service().PreprocessAsync(new PipelineDefinition { Input = input });
        Assert.Equal(["b.pdf"], filtered.Records.Select(r => r.Source));

        input.MaxSizeBytes = 10;
        var none = await Service().PreprocessAsync(new PipelineDefinition { Input = input });
        Assert.Empty(none.Records);
        Assert.Equal(4, none.SkippedCount);
    }

    [Fact]
    public async Task APreprocessScriptGetsTheDocumentsAsFiles()
    {
        var result = await Service().PreprocessAsync(new PipelineDefinition
        {
            Input = new() { SourceType = "folder", FolderPath = Inbox(), SearchPattern = "*.pdf;*.docx" },
            Preprocess = new() { Enabled = true, Engine = "powershell", Script = "$InputFiles | ForEach-Object { [PSCustomObject]@{ source = [IO.Path]::GetFileName($_) } }" }
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(["a.docx", "b.pdf", "c.pdf", "d.docx"], result.Records.Select(r => r.Source));
    }

    [Fact]
    public async Task DocumentsPickedInTheBrowserForAFileListAreReadFromTheirBytes()
    {
        var bytes = File.ReadAllBytes(Docx("picked.docx", P("反社条項")));
        var result = await Service().PreprocessAsync(new PipelineDefinition { Input = new() { SourceType = "files" } },
            [new PipelineInlineFile { Name = "picked.docx", Data = bytes }, new PipelineInlineFile { Name = "text-only.pdf", Text = "%PDF" }]);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("反社条項", Assert.Single(result.Records).Fields["content"]);
        Assert.Equal(1, result.SkippedCount);
    }

    [Fact]
    public void AskInBulkGetsOneRowPerDocument()
    {
        var table = TableReader.Read([Docx("a.docx", P("あ")), TestPdf.Write(_dir, "s.pdf", [])], null, null, 10);
        Assert.Equal("あ", Assert.Single(table.Rows)[TableReader.ContentColumn]);
        Assert.Equal([("s.pdf", "scanned")], table.Problems);
    }

    [Fact]
    public void TheChatReadsTheTextOfDocuments_AndCannotEditThem()
    {
        var profiles = Path.Combine(_dir, "profiles");
        Directory.CreateDirectory(profiles);
        var doc = Path.Combine(profiles, "a.docx");
        File.Move(Docx("x.docx", P("一行目") + P("二行目")), doc);
        var service = new ChatFileService(ChatFileScope.Create(profiles, Path.Combine(_dir, "pipelines"), null));

        var read = JsonSerializer.SerializeToNode(service.Read(doc, maxChars: 3))!;
        Assert.Equal("word", (string?)read["kind"]);
        Assert.Equal("一行目\n", (string?)read["text"]);
        Assert.Equal(2, (int?)read["nextOffsetLine"]);

        var pdf = JsonSerializer.SerializeToNode(service.Read(TestPdf.Write(profiles, "s.pdf", [])))!;
        Assert.Equal("scanned", (string?)pdf["problem"]);

        Assert.NotNull(service.Plan(new ChatFileEditRequest { Path = doc, Content = "x" }).Error);
    }

    [Fact]
    public void TheAuthoringGuideAndPromptSayWordAndPdfCanBeRead()
    {
        var profiles = new DecisionProfileStore(Path.Combine(_dir, "profiles"));
        var authoring = new ChatAuthoring(profiles, new DecisionExecutionService(profiles, new MockDecisionBackend()),
            new PipelineStore(Path.Combine(_dir, "pipelines")), Service());
        Assert.Contains("*.docx;*.pdf", authoring.Guide(section: "pipeline"));
        Assert.Contains("*.docx;*.pdf", ChatService.BuildSystemPrompt());
    }
}
