using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Decision.Core.Ask;
using Decision.Core.Chat;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Core.Work;
using Xunit;

namespace Decision.Tests;

/// <summary>Excel workbooks written as documents (design specifications), and lists that stay lists.</summary>
public sealed class ExcelDocumentTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("excel-document").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private sealed record Sheet(string Name, string Rows, string After = "", string Cols = "", string? State = null, string? Drawing = null, string Prolog = "");

    private static string Lines(params string[] parts) => string.Join("\r\n", parts);

    private string Book(string name, Sheet[] sheets, string? styles = null, string? shared = null)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Put(string entry, string text)
        {
            using var writer = new StreamWriter(zip.CreateEntry(entry).Open(), new UTF8Encoding(false));
            writer.Write(text);
        }

        string Link(string id, string type, string target) => $"<Relationship Id=\"{id}\" Type=\"{Rel}/{type}\" Target=\"{target}\"/>";

        Put("_rels/.rels", $"<Relationships>{Link("r1", "officeDocument", "xl/workbook.xml")}</Relationships>");
        Put("xl/workbook.xml", Lines($"<workbook xmlns=\"{Main}\" xmlns:r=\"{Rel}\">", "<sheets>",
            Lines([.. sheets.Select((s, i) => $"<sheet name=\"{s.Name}\" sheetId=\"{i + 1}\" r:id=\"s{i}\"{(s.State is null ? "" : $" state=\"{s.State}\"")}/>")]),
            "</sheets>", "</workbook>"));
        var links = sheets.Select((_, i) => Link($"s{i}", "worksheet", $"worksheets/sheet{i + 1}.xml")).ToList();
        if (styles is not null)
        {
            links.Add(Link("st", "styles", "styles.xml"));
            Put("xl/styles.xml", $"<styleSheet xmlns=\"{Main}\">\r\n{styles}\r\n</styleSheet>");
        }

        if (shared is not null)
        {
            links.Add(Link("ss", "sharedStrings", "sharedStrings.xml"));
            Put("xl/sharedStrings.xml", $"<sst xmlns=\"{Main}\">\r\n{shared}\r\n</sst>");
        }

        Put("xl/_rels/workbook.xml.rels", $"<Relationships>{string.Concat(links)}</Relationships>");
        for (var i = 0; i < sheets.Length; i++)
        {
            var s = sheets[i];
            Put($"xl/worksheets/sheet{i + 1}.xml", Lines($"{s.Prolog}<worksheet xmlns=\"{Main}\">", s.Cols, "<sheetData>", s.Rows, "</sheetData>", s.After, "</worksheet>"));
            if (s.Drawing is null) continue;
            Put($"xl/worksheets/_rels/sheet{i + 1}.xml.rels", $"<Relationships>{Link("d", "drawing", $"../drawings/drawing{i + 1}.xml")}</Relationships>");
            Put($"xl/drawings/drawing{i + 1}.xml", Lines(
                "<xdr:wsDr xmlns:xdr=\"http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\">",
                s.Drawing, "</xdr:wsDr>"));
        }

        return path;
    }

    private static string C(string at, string text, int style = 0) => $"<c r=\"{at}\" s=\"{style}\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{text}</t></is></c>";

    private static string V(string at, string value, int style = 0, string attributes = "") => $"<c r=\"{at}\" s=\"{style}\"{attributes}><v>{value}</v></c>";

    private static string Row(int number, params string[] cells) => $"<row r=\"{number}\">{string.Concat(cells)}</row>";

    private static string Merged(params string[] areas) => $"<mergeCells>{string.Concat(areas.Select(a => $"<mergeCell ref=\"{a}\"/>"))}</mergeCells>";

    private string Simple(string name, params string[] cellsOfRowOne) =>
        Book(name, [new("s", Row(1, [.. cellsOfRowOne.Select((t, i) => C($"{(char)('A' + i)}1", t))]))]);

    private string List(string name) => Book(name, [new("s", Lines(Row(1, C("A1", "番号"), C("B1", "内容")), Row(2, V("A2", "1"), C("B2", "解約したい")), Row(3, V("A3", "2"), C("B3", "便利です"))))]);

    // ---- layout ----

    [Fact]
    public void GridPaperIsReadLineByLine_WithoutRunsOfTabs()
    {
        var path = Book("grid.xlsx", [new("仕様", Lines(
                Row(1, C("A1", "1. 概要"), "<c r=\"B1\"/>", "<c r=\"C1\"/>"),
                Row(2, "<c r=\"A2\"/>", C("B2", "本システムは受注データを取り込み、"), "<c r=\"C2\"/>"),
                Row(3, C("B3", "請求書を作成する。")),
                Row(4, "<c r=\"A4\"/>", "<c r=\"B4\"/>"),
                Row(5, C("A5", "作成者"), "<c r=\"D5\"/>", C("H5", "山田"))),
            Merged("A1:F1", "B2:AD2", "B3:AD3", "A5:G5", "H5:M5"), "<cols><col min=\"1\" max=\"40\" width=\"2.5\" customWidth=\"1\"/></cols>")]);

        var read = DocumentText.Read(path);

        Assert.Null(read.Problem);
        Assert.Equal("=== 仕様 ===\n1. 概要\n本システムは受注データを取り込み、\n請求書を作成する。\n\n作成者\t山田", read.Text);
    }

    [Fact]
    public void TableWithoutAutoFilterAndLowercaseOrAbsoluteMergeRefsDoNotCrash()
    {
        var path = Path.Combine(_dir, "table-no-autofilter.xlsx");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            void Put(string entry, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(entry).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }

            Put("_rels/.rels", $"<Relationships><Relationship Id=\"r1\" Type=\"{Rel}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            Put("xl/workbook.xml", $"<workbook xmlns=\"{Main}\" xmlns:r=\"{Rel}\"><sheets><sheet name=\"s\" sheetId=\"1\" r:id=\"s0\"/></sheets></workbook>");
            Put("xl/_rels/workbook.xml.rels", $"<Relationships><Relationship Id=\"s0\" Type=\"{Rel}/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            Put("xl/worksheets/sheet1.xml", Lines(
                $"<worksheet xmlns=\"{Main}\">",
                "<sheetData>",
                Row(1, C("B1", "分類"), C("E1", "値")),
                Row(2, C("B2", "顧客"), C("E2", "A")),
                Row(3, "<c r=\"E3\"/>", C("F3", "B")),
                "</sheetData>",
                Merged("b2:$d$3", "e1:f1"),
                "</worksheet>"));
            Put("xl/worksheets/_rels/sheet1.xml.rels", $"<Relationships><Relationship Id=\"t1\" Type=\"{Rel}/table\" Target=\"../tables/table1.xml\"/></Relationships>");
            Put("xl/tables/table1.xml", $"<table xmlns=\"{Main}\" ref=\"B1:F3\"><tableColumns count=\"2\"><tableColumn id=\"1\" name=\"分類\"/><tableColumn id=\"2\" name=\"値\"/></tableColumns><filterColumn colId=\"0\"/></table>");
        }

        var read = DocumentText.Read(path);
        Assert.Null(read.Problem);
        Assert.Contains("顧客", read.Text);
        // Merged range b2:$d$3 spans rows 2-3 and columns B-D, so row 3 gets treated as part of that merged block (not missing col B).
        Assert.Contains("B", read.Text);
    }

    [Fact]
    public void ATableOnGridColumnsKeepsItsColumns()
    {
        var path = Book("table.xlsx", [new("項目", Lines(
                Row(1, C("B1", "分類"), C("E1", "項目"), C("I1", "型")),
                Row(2, C("B2", "顧客"), C("E2", "氏名"), C("I2", "文字")),
                Row(3, "<c r=\"E3\"/>", C("I3", "文字")),
                Row(4, C("B4", "注文"), C("E4", "番号\r\n(自動)"), C("I4", "数値")),
                Row(6, C("A6", "備考"), C("C6", "一行目\r\n二行目"))),
            Merged("B1:D1", "E1:H1", "I1:J1", "B2:D3", "E2:H2", "B4:D4")),
            new("二段", Lines(
                Row(1, C("B1", "No"), C("E1", "名前"), C("I1", "値")),
                Row(3, C("B3", "1"), C("E3", "a"), C("I3", "x")),
                Row(5, C("B5", "2"), C("E5", "b"), C("I5", "y"))),
            Merged("B1:D2", "E1:H2", "I1:J2", "B3:D4", "E3:H4", "I3:J4", "B5:D6", "E5:H6", "I5:J6"))]);

        Assert.Equal(
            "=== 項目 ===\n分類\t項目\t型\n顧客\t氏名\t文字\n顧客\t\t文字\n注文\t番号 (自動)\t数値\n\n備考\t一行目\n二行目\n\n"
            + "=== 二段 ===\nNo\t名前\t値\n1\ta\tx\n2\tb\ty",
            DocumentText.Read(path).Text);
    }

    [Fact]
    public void HiddenPartsAreLeftOutAndSaid_FilteredAndFoldedRowsAreRead()
    {
        var path = Book("sheets.xlsx",
        [
            new("表紙", Row(1, C("A1", "設計書"))),
            new("旧版", Row(1, C("A1", "古い秘密")), State: "hidden"),
            new("一覧", Lines(Row(1, C("A1", "見える"), C("C1", "隠し列の値")), "<row r=\"2\" hidden=\"1\">" + C("A2", "隠し行の値") + "</row>", Row(3, C("A3", "次の行"))),
                Cols: "<cols><col min=\"3\" max=\"3\" hidden=\"1\"/></cols>"),
            new("絞込", Lines(Row(1, C("A1", "区分")), "<row r=\"2\" hidden=\"1\">" + C("A2", "絞り込みで隠れた行") + "</row>", Row(3, C("A3", "残り"))),
                "<autoFilter ref=\"A1:A3\"><filterColumn colId=\"0\"/></autoFilter>"),
            new("折り畳み", Lines(Row(1, C("A1", "章")), "<row r=\"2\" hidden=\"1\" outlineLevel=\"1\">" + C("A2", "畳んだ中身") + "</row>"))
        ]);

        var text = DocumentText.Read(path).Text;

        var order = new[] { "=== 表紙 ===", "=== 旧版 ===", "=== 一覧 ===", "=== 絞込 ===", "=== 折り畳み ===" }.Select(h => text.IndexOf(h, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);
        Assert.Contains("=== 旧版 ===\n(非表示のシートのため読み込んでいません", text);
        Assert.DoesNotContain("古い秘密", text);
        Assert.DoesNotContain("隠し列の値", text);
        Assert.DoesNotContain("隠し行の値", text);
        Assert.Contains("見える\n次の行\n(非表示の行・列は読み込んでいません", text);
        Assert.Contains("区分\n絞り込みで隠れた行\n残り", text);
        Assert.Contains("章\n畳んだ中身", text);
    }

    [Fact]
    public void ValuesAreReadAsTheSheetShowsThem()
    {
        var styles = Lines(
            "<numFmts><numFmt numFmtId=\"164\" formatCode=\"000000\"/><numFmt numFmtId=\"165\" formatCode=\"0&quot;桁&quot;\"/></numFmts>",
            "<fonts><font/><font><strike/></font></fonts>",
            "<cellXfs><xf numFmtId=\"0\" fontId=\"0\"/><xf numFmtId=\"14\" fontId=\"0\"/><xf numFmtId=\"9\" fontId=\"0\"/><xf numFmtId=\"164\" fontId=\"0\"/>",
            "<xf numFmtId=\"165\" fontId=\"0\"/><xf numFmtId=\"3\" fontId=\"0\"/><xf numFmtId=\"0\" fontId=\"1\"/></cellXfs>");
        var shared = Lines(
            "<si><t>東京</t><rPh sb=\"0\" eb=\"2\"><t>トウキョウ</t></rPh></si>",
            "<si><r><rPr><strike/></rPr><t>旧仕様</t></r><r><t>新仕様</t></r></si>");
        var path = Book("values.xlsx", [new("値", Lines(
            Row(1, V("A1", "46113", 1)),
            Row(2, "<c r=\"A2\"><f>1+1</f><v>2</v></c>"),
            Row(3, "<c r=\"A3\"><f>A1+B1</f></c>"),
            Row(4, V("A4", "0.1", 2)),
            Row(5, V("A5", "1", 3)),
            Row(6, V("A6", "12", 4)),
            Row(7, V("A7", "1000", 5)),
            Row(8, V("A8", "1", 0, " t=\"b\"")),
            Row(9, V("A9", "#N/A", 0, " t=\"e\"")),
            Row(10, V("A10", "0", 0, " t=\"s\"")),
            Row(11, C("A11", "取り消した値", 6)),
            Row(12, V("A12", "1", 0, " t=\"s\""))))], styles, shared);

        var text = DocumentText.Read(path).Text;

        Assert.StartsWith("=== 値 ===\n2026-04-01\n2\n=A1+B1\n10%\n000001\n12桁\n1,000\nTRUE\n#N/A\n東京\n", text);
        Assert.Contains("新仕様", text);
        Assert.DoesNotContain("旧仕様", text);
        Assert.DoesNotContain("取り消した値", text);
        Assert.DoesNotContain("トウキョウ", text);
        Assert.Contains("(取り消し線の文字は読み込んでいません", text);
    }

    private static string Anchor(int row, string content) =>
        $"<xdr:twoCellAnchor><xdr:from><xdr:col>1</xdr:col><xdr:row>{row}</xdr:row></xdr:from>\r\n{content}\r\n</xdr:twoCellAnchor>";

    private static string Shape(string text) => $"<xdr:sp><xdr:nvSpPr><xdr:cNvPr id=\"1\" name=\"x\"/></xdr:nvSpPr><xdr:txBody><a:p><a:r><a:t>{text}</a:t></a:r></a:p></xdr:txBody></xdr:sp>";

    [Fact]
    public void TextInShapesFollowsTheCells()
    {
        var drawing = Lines(
            Anchor(12, $"<mc:AlternateContent><mc:Choice Requires=\"a14\">{Shape("選択側")}</mc:Choice><mc:Fallback>{Shape("代替側")}</mc:Fallback></mc:AlternateContent>"),
            Anchor(2, Shape("開始")),
            Anchor(8, $"<xdr:grpSp>{Shape("グループ内")}</xdr:grpSp>"));
        var path = Book("shapes.xlsx", [new("図", Row(20, C("A20", "セルの本文")), Drawing: drawing)]);

        Assert.Equal("=== 図 ===\nセルの本文\n\n(図形の中の文字 / text in shapes)\n開始\nグループ内\n選択側", DocumentText.Read(path).Text);
    }

    [Fact]
    public void LockedDamagedDtdDeepAndOversizedWorkbooksAreNamed()
    {
        var locked = Path.Combine(_dir, "locked.xlsx");
        File.WriteAllBytes(locked, [0xD0, 0xCF, 0x11, 0xE0, .. new byte[100], .. Encoding.Unicode.GetBytes("EncryptedPackage")]);
        Assert.Equal("locked", DocumentText.Read(locked).Problem);

        var garbage = Path.Combine(_dir, "garbage.xlsx");
        File.WriteAllText(garbage, "not a zip");
        Assert.Equal("unreadable", DocumentText.Read(garbage).Problem);

        var row = Row(1, C("A1", "x"));
        Assert.Equal("unreadable", DocumentText.Read(Book("dtd.xlsx", [new("s", row, Prolog: "<!DOCTYPE worksheet [<!ENTITY e \"boom\">]>\r\n")])).Problem);

        var deep = string.Concat(Enumerable.Repeat("<a>", 100_000)) + string.Concat(Enumerable.Repeat("</a>", 100_000));
        Assert.Equal("unreadable", DocumentText.Read(Book("deep.xlsx", [new("s", deep)])).Problem);

        var huge = new string('a', 51 * 1024 * 1024);
        Assert.Equal("unreadable", DocumentText.Read(Book("shared.xlsx", [new("s", row)], shared: $"<si><t>{huge}</t></si>")).Problem);

        var partial = DocumentText.Read(Book("second.xlsx", [new("一枚目", Row(1, C("A1", "残る本文"))), new("二枚目", Row(1, C("A1", huge)))]));
        Assert.Null(partial.Problem);
        Assert.True(partial.Truncated);
        Assert.Contains("=== 一枚目 ===\n残る本文", partial.Text);
    }

    [Fact]
    public void APictureOnlyWorkbookIsScanned_AndAnEmptyOneHasNoText()
    {
        var picture = Book("picture.xlsx", [new("図", "", Drawing: Anchor(0, "<xdr:pic/>"))]);
        Assert.Equal("scanned", DocumentText.Read(picture).Problem);

        var empty = Book("empty.xlsx", [new("s", "")]);
        var read = DocumentText.Read(empty);
        Assert.Equal(("", null), (read.Text, read.Problem));
        var table = TableReader.Read([empty], null, null, 10, asDocuments: true);
        Assert.Empty(table.Rows);
        Assert.Equal([("empty.xlsx", "empty")], table.Problems);
    }

    // ---- as a list or as documents ----

    [Fact]
    public void OneWorkbookIsAList_UnlessAskedForAsDocumentsOrGivenWithOtherFiles()
    {
        var a = List("a.xlsx");
        var list = TableReader.Read([a], null, null, 10);
        Assert.Equal(("table", 2), (list.Kind, list.Rows.Count));

        var one = TableReader.Read([a], null, null, 10, asDocuments: true);
        Assert.Equal("documents", one.Kind);
        Assert.Contains("解約したい", (string)Assert.Single(one.Rows)[TableReader.ContentColumn]!);

        Assert.Equal(2, TableReader.Read([a, List("b.xlsx")], null, null, 10).Rows.Count);

        var note = Path.Combine(_dir, "note.txt");
        File.WriteAllText(note, "メモ本文");
        var mixed = TableReader.Read([a, note], null, null, 10);
        Assert.Equal(["a.xlsx", "note.txt"], mixed.Rows.Select(r => r[TableReader.FileNameColumn]));
        Assert.Empty(mixed.Problems);
    }

    [Fact]
    public void OnlyAFreelyLaidOutWorkbookIsSuggestedAsADocument()
    {
        bool Suggested(string name, string rows, params string[] merged) =>
            TableReader.Read([Book(name, [new("s", rows, merged.Length == 0 ? "" : Merged(merged))])], null, null, 10).LooksLikeDocument;

        var rows = Lines(Row(1, C("A1", "分類"), C("B1", "項目")), Row(2, C("A2", "a"), C("B2", "b")), Row(3, C("B3", "c")), Row(4, C("B4", "d")));
        Assert.False(Suggested("plain.xlsx", rows));
        Assert.False(Suggested("grouped.xlsx", rows, "A2:A4", "A5:A6", "A7:A8")); // A category merged down a list.
        Assert.True(Suggested("across.xlsx", rows, "B2:F2", "B3:F3", "B4:F4"));
        Assert.True(Suggested("unnamed.xlsx", Lines(Row(1, C("A1", "表"), C("C1", "紙")), Row(2, C("A2", "a"), C("B2", "b"), C("D2", "c")))));
    }

    // ---- ask in bulk ----

    private AskService Ask(out DecisionProfileStore profiles, out PipelineStore pipelines, FakeAiRunner? writer = null)
    {
        profiles = new DecisionProfileStore(Path.Combine(_dir, "profiles"));
        pipelines = new PipelineStore(Path.Combine(_dir, "pipelines"));
        return new AskService(new WorkFolder(() => Path.Combine(_dir, "history", "ask")),
            new DecisionExecutionService(profiles, new MockDecisionBackend()), writer ?? new FakeAiRunner(), pipelines, profiles);
    }

    private static AskCreateRequest Upload(params string[] paths) => new()
    {
        Lang = "ja", Files = [.. paths.Select(p => new QuickInputFile { Name = Path.GetFileName(p), Data = File.ReadAllBytes(p) })]
    };

    private static DecisionQuestionDef Question => new() { Kind = "boolean", Name = "q1", Instructions = "解約の話?" };

    [Fact]
    public async Task AskTakesWorkbooksAsDocuments_AndAListCanBeReadEitherWay()
    {
        var ask = Ask(out _, out _);
        var two = await ask.CreateAsync(Upload(List("a.xlsx"), List("b.xlsx")));
        Assert.Equal(("documents", 2), (two.Work.Kind, two.Work.Count));

        var cover = await ask.CreateAsync(Upload(Simple("cover.xlsx", "基本設計書")));
        Assert.Equal(("documents", 1), (cover.Work.Kind, cover.Work.Count));

        var id = (await ask.CreateAsync(Upload(List("list.xlsx")))).Work.Id;
        ask.Update(id, new AskUpdateRequest { Questions = [Question] });
        await ask.RunAsync(id, new AskRunRequest(), (_, _) => Task.CompletedTask, CancellationToken.None);
        Assert.NotEmpty(ask.Get(id).Answers);

        var whole = ask.Reread(id, null, null, asDocument: true);
        Assert.Equal(("documents", 1), (whole.Work.Kind, whole.Work.Count));
        Assert.Equal(["q1"], whole.Work.Questions.Select(q => q.Name));
        Assert.Empty(whole.Answers);

        var back = ask.Reread(id, null, null);
        Assert.Equal(("table", 2), (back.Work.Kind, back.Work.Count));
        Assert.Equal(["q1"], back.Work.Questions.Select(q => q.Name));
    }

    [Fact]
    public async Task AQuoteIsFoundAcrossCellsAndRows_AndAnInventedOneIsNot()
    {
        var writer = new FakeAiRunner();
        var ask = Ask(out _, out _, writer);
        var path = Book("terms.xlsx", [new("条件", Lines(Row(1, C("A1", "支払期日は"), C("B1", "翌月末日")), Row(2, C("A2", "とする。"))))]);
        var id = (await ask.CreateAsync(Upload(path))).Work.Id;
        ask.Reread(id, null, null, asDocument: true); // Two rows under headings would be a list.
        ask.Update(id, new AskUpdateRequest { Questions = [Question] });
        var request = new AskFindRequest { Row = 0, Question = "q1", Engine = "claude" };

        writer.Answer = """{"quotes":["支払期日は翌月末日とする。"],"note":""}""";
        var found = await ask.FindAsync(id, request);
        Assert.Equal(["支払期日は\t翌月末日\nとする。"], found.Passages.Select(p => p.Text));

        writer.Answer = """{"quotes":["支払期日は7日後とする。"],"note":"7日後です。"}""";
        var none = await ask.FindAsync(id, request);
        Assert.Empty(none.Passages);
        Assert.Null(none.Note);
    }

    [Fact]
    public async Task APipelineSavedFromDocumentsReadsAWorkbookAsOneRecord()
    {
        var ask = Ask(out var profiles, out var pipelines);
        var id = (await ask.CreateAsync(Upload(List("a.xlsx"), List("b.xlsx")))).Work.Id;
        ask.Update(id, new AskUpdateRequest { Questions = [Question] });
        var saved = ask.MakePipeline(id, new AskPipelineRequest { Name = "books" });
        var definition = pipelines.GetPipeline(saved.PipelineKey)!.Pipeline;
        Assert.Contains("*.xlsx;*.xlsm", definition.Input.SearchPattern);
        Assert.False(definition.Input.ExpandStructuredFiles);

        var inbox = Path.Combine(_dir, "inbox", "books");
        Assert.Equal(["a.xlsx", "b.xlsx"], Directory.GetFiles(inbox).Select(Path.GetFileName).Order()); // As they came in, not as text.
        foreach (var file in Directory.GetFiles(inbox)) File.Delete(file);
        var dropped = List(Path.Combine("inbox", "books", "new.xlsx"));
        var service = new PipelineExecutionService(profiles, new DecisionExecutionService(profiles, new MockDecisionBackend()),
            pipelines, new PipelineRunStore(Path.Combine(_dir, "history", "pipeline-runs")), new ScriptExecutionService());
        var result = await service.PreprocessAsync(definition);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(DocumentText.Read(dropped).Text, Assert.Single(result.Records).Fields["content"]);
    }

    // ---- pipelines ----

    private PipelineExecutionService Service()
    {
        var profiles = new DecisionProfileStore(Path.Combine(_dir, "profiles"));
        return new(profiles, new DecisionExecutionService(profiles, new MockDecisionBackend()),
            new PipelineStore(Path.Combine(_dir, "pipelines")), new PipelineRunStore(Path.Combine(_dir, "history", "pipeline-runs")), new ScriptExecutionService());
    }

    [Fact]
    public async Task APipelineStillReadsRows_OrNothingUnlessTheWorkbookIsNamed_AndScriptsGetPaths()
    {
        List(Path.Combine("in", "a.xlsx"));
        var inbox = Path.Combine(_dir, "in");
        PipelineInputConfig Input(string pattern, bool expand) => new() { SourceType = "folder", FolderPath = inbox, SearchPattern = pattern, ExpandStructuredFiles = expand };

        var rows = await Service().PreprocessAsync(new PipelineDefinition { Input = Input("*.xlsx", true) });
        Assert.Equal(2, rows.Records.Count);

        var unnamed = await Service().PreprocessAsync(new PipelineDefinition { Input = Input("*.*", false) });
        Assert.Empty(unnamed.Records);
        Assert.Equal(1, unnamed.SkippedCount);

        var script = await Service().PreprocessAsync(new PipelineDefinition
        {
            Input = Input("*.xlsx", false),
            Preprocess = new() { Enabled = true, Engine = "powershell", Script = "$InputFiles | ForEach-Object { [PSCustomObject]@{ path = \"$_\" } }" }
        });
        Assert.True(script.Success, script.ErrorMessage);
        Assert.EndsWith("a.xlsx", (string?)Assert.Single(script.Records).Fields["path"]?.ToString());
    }

    [Fact]
    public async Task AWorkbookPickedInTheBrowserIsReadAsADocument()
    {
        var path = List("picked.xlsx");
        var result = await Service().PreprocessAsync(
            new PipelineDefinition { Input = new() { SourceType = "files", ExpandStructuredFiles = false } },
            [new PipelineInlineFile { Name = "picked.xlsx", Data = File.ReadAllBytes(path) }]);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(DocumentText.Read(path).Text, Assert.Single(result.Records).Fields["content"]);
    }

    // ---- chat ----

    [Fact]
    public void TheChatReadsAWorkbookAsSheetsOrAsOneText_AndTheGuideSaysHowPipelinesChoose()
    {
        var profilesDir = Path.Combine(_dir, "profiles");
        var path = List(Path.Combine("profiles", "a.xlsx"));
        var chat = new ChatFileService(ChatFileScope.Create(profilesDir, Path.Combine(_dir, "pipelines"), null));

        var sheets = JsonSerializer.SerializeToNode(chat.Read(path))!;
        Assert.Equal("xlsx", (string?)sheets["kind"]);
        Assert.NotNull(sheets["sheets"]);
        Assert.Null(sheets["text"]);

        var text = JsonSerializer.SerializeToNode(chat.Read(path, asDocument: true))!;
        Assert.Contains("解約したい", (string?)text["text"]);
        Assert.Null(text["sheets"]);

        var profiles = new DecisionProfileStore(profilesDir);
        var guide = new ChatAuthoring(profiles, new DecisionExecutionService(profiles, new MockDecisionBackend()),
            new PipelineStore(Path.Combine(_dir, "pipelines")), Service()).Guide(section: "pipeline");
        Assert.Contains("expandStructuredFiles", guide);
        Assert.Contains("each workbook is one record", guide);
    }

    private sealed class FakeAiRunner : IPipelineAiRunner
    {
        public string Answer { get; set; } = "{}";

        public Task<PipelineAiResult> RunAsync(string engine, PipelineAiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PipelineAiResult { Success = true, Text = Answer });
    }
}
