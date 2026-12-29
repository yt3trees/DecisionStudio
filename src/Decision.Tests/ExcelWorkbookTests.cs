using System.IO.Compression;
using System.Text;
using Decision.Core.Connectors;
using Decision.Core.Work;
using Xunit;

namespace Decision.Tests;

public sealed class ExcelWorkbookTests : IDisposable
{
    private const string Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private readonly string _dir = Directory.CreateTempSubdirectory("excel-wb-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string S(string cellRef, string text, int? style = null) =>
        $"<c r=\"{cellRef}\"{(style is null ? "" : $" s=\"{style}\"")} t=\"inlineStr\"><is><t>{text}</t></is></c>";

    private static string N(string cellRef, string value, int? style = null) =>
        $"<c r=\"{cellRef}\"{(style is null ? "" : $" s=\"{style}\"")}><v>{value}</v></c>";

    private static string Row(int r, params string[] cells) => $"<row r=\"{r}\" spans=\"1:9\">{string.Concat(cells)}</row>";

    private const string Styles = $"""
        <styleSheet xmlns="{Ns}"><numFmts count="2"><numFmt numFmtId="164" formatCode="yyyy/mm/dd hh:mm"/><numFmt numFmtId="165" formatCode="0.0&quot;days&quot;;[Red]\-0"/></numFmts>
        <cellXfs count="6"><xf numFmtId="0"/><xf numFmtId="0" fontId="1"/><xf numFmtId="14"/><xf numFmtId="164"/><xf numFmtId="165"/><xf numFmtId="20"/></cellXfs></styleSheet>
        """;

    private const string OtherSheet = $"<worksheet xmlns=\"{Ns}\"><sheetData><row r=\"1\"><c r=\"A1\"><f>1+1</f><v>2</v></c></row></sheetData></worksheet>";

    private string Create(string rows, string name = "book.xlsx", string workbookPr = "")
    {
        var path = Path.Combine(_dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Add(string entry, string content)
        {
            using var w = new StreamWriter(zip.CreateEntry(entry).Open(), new UTF8Encoding(false));
            w.Write(content);
        }

        Add("xl/workbook.xml", $"<workbook xmlns=\"{Ns}\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">{workbookPr}<sheets><sheet name=\"Data\" sheetId=\"1\" r:id=\"rId1\"/><sheet name=\"Other\" sheetId=\"2\" r:id=\"rId2\"/></sheets></workbook>");
        Add("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"rId2\" Target=\"/xl/worksheets/sheet2.xml\"/></Relationships>");
        Add("xl/styles.xml", Styles);
        Add("xl/worksheets/sheet1.xml", $"<worksheet xmlns=\"{Ns}\"><dimension ref=\"A1:D3\"/><sheetData>{rows}</sheetData></worksheet>");
        Add("xl/worksheets/sheet2.xml", OtherSheet);
        return path;
    }

    private string Basic(string name = "book.xlsx") => Create(
        Row(1, S("A1", "id", 1), S("B1", "title", 1), S("C1", "total", 1)) +
        Row(2, S("A2", "K1"), S("B2", "first", 4), "<c r=\"C2\"><f>1+2</f><v>3</v></c>") +
        Row(3, S("A3", "K2"), S("B3", "second")) +
        Row(5, S("A5", "K3")) +
        Row(6, S("A6", "K3")), name);

    private static string Entry(string path, string name)
    {
        using var zip = ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry(name)!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static ExcelRowUpdate Update(string key, params (string, object?)[] values) =>
        new(key, null, null, key, values.ToDictionary(v => v.Item1, v => v.Item2));

    private static List<Dictionary<string, object?>> Read(string path, string? sheet = null) =>
        ExcelWorkbook.ReadRows(path, sheet, 1, 100);

    [Fact]
    public void ReadsTypedValuesDatesAndHeaders()
    {
        var path = Create(
            Row(1, S("A1", " name "), S("B1", "name"), S("D1", "d"), S("E1", "dt"), S("F1", "t"), S("G1", "n"), S("H1", "custom")) +
            Row(2, S("A2", "x"), N("B2", "42"), N("C2", "0.30000000000000004"), N("D2", "45000", 2), N("E2", "45000.5", 3), N("F2", "0.25", 5), "<c r=\"G2\" t=\"b\"><v>1</v></c>", N("H2", "3", 4), "<c r=\"I2\" t=\"e\"><v>#N/A</v></c>") +
            Row(3, "<c r=\"A3\" s=\"1\"/>") +
            Row(4, S("A4", "y")));

        var rows = Read(path);

        Assert.Equal(2, rows.Count);
        var r = rows[0];
        Assert.Equal("x", r["NAME"]);
        Assert.Equal(42L, r["name_2"]);
        Assert.Equal(0.3, r["column3"]);
        Assert.Equal("2023-03-15", r["d"]);
        Assert.Equal("2023-03-15 12:00:00", r["dt"]);
        Assert.Equal("06:00:00", r["t"]);
        Assert.Equal(true, r["n"]);
        Assert.Equal(3L, r["custom"]);
        Assert.Equal("#N/A", r["column9"]);
        Assert.Equal(2L, r["_row"]);
        Assert.Equal("book.xlsx#Data!2", r["source"]);
        Assert.Null(rows[1]["d"]);
        Assert.Equal(16, ((string)r["_rowHash"]!).Length);
    }

    [Fact]
    public void HonoursDate1904AndTrimLimit()
    {
        var path = Create(Row(1, S("A1", "d")) + Row(2, N("A2", "1", 2)) + Row(3, N("A3", "2", 2)) + Row(4, N("A4", "3", 2)), workbookPr: "<workbookPr date1904=\"1\"/>");

        var rows = ExcelWorkbook.ReadRows(path, "data", 1, 1);

        Assert.Equal(2, rows.Count);
        Assert.Equal("1904-01-02", rows[0]["d"]);
    }

    [Fact]
    public void RejectsBadInput()
    {
        var path = Basic();
        var ex = Assert.Throws<InvalidDataException>(() => Read(path, "nope"));
        Assert.Contains("Data, Other", ex.Message);
        Assert.Throws<InvalidDataException>(() => Read(Path.Combine(_dir, "a.csv")));
        Assert.Throws<FileNotFoundException>(() => Read(Path.Combine(_dir, "none.xlsx")));
        Assert.Throws<InvalidDataException>(() => ExcelWorkbook.WriteRows(path, path, null, 1, "missing", [], false));
    }

    [Fact]
    public void WritesByKeyKeepingEverythingElse()
    {
        var path = Basic();
        var original = File.ReadAllBytes(path);
        var target = Path.Combine(_dir, "out", "result.xlsx");

        var result = ExcelWorkbook.WriteRows(path, target, null, 1, "id",
        [
            Update("K1", ("title", "=SUM(A1)"), ("total", 99), ("route", "a\nb"), ("ok", true)),
            Update("K2", ("title", null), ("route", 1.5)),
            Update("K3", ("title", "dup")),
            Update("K9", ("title", "none")),
            Update("K2", ("title", "again")),
        ], backup: true);

        Assert.Equal(2, result.Updated);
        Assert.Equal(["route", "ok"], result.AddedColumns);
        Assert.Equal(4, result.Problems.Count);
        Assert.Contains(result.Problems, p => p.Contains("formula"));
        Assert.Contains(result.Problems, p => p.Contains("several rows"));
        Assert.Contains(result.Problems, p => p.Contains("not found"));
        Assert.Contains(result.Problems, p => p.Contains("another record"));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(["out", "book.xlsx"], Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName).OrderByDescending(n => n));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(target)!));

        var rows = Read(target);
        Assert.Equal("=SUM(A1)", rows[0]["title"]);
        Assert.Equal(3L, rows[0]["total"]);
        Assert.Equal("a\nb", rows[0]["route"]);
        Assert.Equal(true, rows[0]["ok"]);
        Assert.Null(rows[1]["title"]);
        Assert.Equal(1.5, rows[1]["route"]);

        Assert.Equal(OtherSheet, Entry(target, "xl/worksheets/sheet2.xml"));
        Assert.Equal(Styles, Entry(target, "xl/styles.xml"));
        var sheet = Entry(target, "xl/worksheets/sheet1.xml");
        Assert.Contains("<c r=\"D1\" t=\"inlineStr\" s=\"1\">", sheet);
        Assert.Contains("<c r=\"B2\" s=\"4\" t=\"inlineStr\">", sheet);
        Assert.Contains("<f>1+2</f>", sheet);
        Assert.Contains("<dimension ref=\"A1:E3\"", sheet);
        Assert.Contains("<row r=\"2\">", sheet);
        Assert.Contains("</sheets><calcPr fullCalcOnLoad=\"1\"", Entry(target, "xl/workbook.xml"));
    }

    [Fact]
    public void RowHashGuardsAndBackup()
    {
        var path = Basic();
        var original = File.ReadAllBytes(path);
        var rows = Read(path);
        ExcelRowUpdate ByRow(int i, string? hash) =>
            new("r" + i, (int)(long)rows[i]["_row"]!, hash, null, new Dictionary<string, object?> { ["title"] = "new" });

        var none = ExcelWorkbook.WriteRows(path, path, null, 1, null, [ByRow(0, "stale")], backup: true);
        Assert.Equal(0, none.Updated);
        Assert.Contains("changed since", Assert.Single(none.Problems));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(_dir));

        var missing = Path.Combine(_dir, "never.xlsx");
        ExcelWorkbook.WriteRows(path, missing, null, 1, null, [ByRow(0, "stale")], backup: false);
        Assert.False(File.Exists(missing));

        var done = ExcelWorkbook.WriteRows(path, path, null, 1, null, [ByRow(1, (string)rows[1]["_rowHash"]!)], backup: true);
        Assert.Equal(1, done.Updated);
        Assert.Equal("new", Read(path)[1]["title"]);
        var copy = Assert.Single(Directory.GetFiles(_dir, "book.bak-*.xlsx"));
        Assert.Equal(original, File.ReadAllBytes(copy));
    }

    [Fact]
    public void LockedWorkbookCanBeReadButNotWritten()
    {
        var path = Basic();
        using var excel = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);

        Assert.Equal(4, Read(path).Count);
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var ex = Assert.Throws<IOException>(() => ExcelWorkbook.WriteRows(path, path, null, 1, "id", [Update("K1", ("title", "x"))], backup: true));
        Assert.Contains("Close the workbook", ex.Message);
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void ClipsLongTextWithoutSplittingSurrogates()
    {
        var path = Basic();

        ExcelWorkbook.WriteRows(path, path, null, 1, "id", [Update("K1", ("title", new string('a', 32766) + "😀\u0001"))], backup: false);

        Assert.Equal(new string('a', 32766), Read(path)[0]["title"]);
    }

    [Fact]
    public void RoundTripsSampleWorkbook()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "samples")))
        {
            dir = dir.Parent;
        }

        var root = dir?.FullName ?? Directory.GetCurrentDirectory();
        var sample = Path.Combine(root, "samples", "bug-triage-excel", "inbox", "bug-reports.xlsx");
        if (!File.Exists(sample))
        {
            return;
        }

        var rows = ExcelWorkbook.ReadRows(sample, null, 1, 100);
        Assert.NotEmpty(rows);
        var target = Path.Combine(_dir, "sample-out.xlsx");
        var first = rows[0];
        var result = ExcelWorkbook.WriteRows(sample, target, null, 1, null,
            [new("1", (int)(long)first["_row"]!, (string)first["_rowHash"]!, null, new Dictionary<string, object?> { ["判定"] = "高" })], backup: false);

        Assert.Equal(1, result.Updated);
        Assert.Equal("高", ExcelWorkbook.ReadRows(target, null, 1, 100)[0]["判定"]);
    }

    [Fact]
    public void DescribeReadRowsAndTableReader_RejectZipBombAndDeepXml()
    {
        var bombPath = Path.Combine(_dir, "bomb.xlsx");
        using (var zip = ZipFile.Open(bombPath, ZipArchiveMode.Create))
        {
            void Put(string entry, string xml)
            {
                using var w = new StreamWriter(zip.CreateEntry(entry).Open(), new UTF8Encoding(false));
                w.Write(xml);
            }

            Put("xl/workbook.xml", $"""<workbook xmlns="{Ns}" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="data" sheetId="1" r:id="rId1"/></sheets></workbook>""");
            Put("xl/_rels/workbook.xml.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Target="worksheets/sheet1.xml"/></Relationships>""");
            using var w = new StreamWriter(zip.CreateEntry("xl/worksheets/sheet1.xml", CompressionLevel.Fastest).Open(), new UTF8Encoding(false));
            w.Write($"""<worksheet xmlns="{Ns}"><sheetData><row r="1"><c r="A1" t="inlineStr"><is><t>""");
            var chunk = new string('x', 64 * 1024);
            for (var i = 0; i < 850; i++) w.Write(chunk);
            w.Write("</t></is></c></row></sheetData></worksheet>");
        }

        Assert.True(new FileInfo(bombPath).Length < 1024 * 1024);
        Assert.Throws<InvalidDataException>(() => ExcelWorkbook.Describe(bombPath, null, 1));
        Assert.Throws<InvalidDataException>(() => ExcelWorkbook.ReadRows(bombPath, null, 1, 10));
        Assert.Throws<InvalidDataException>(() => TableReader.Read([bombPath], null, null, 10));

        var deepPath = Path.Combine(_dir, "deep.xlsx");
        using (var zip = ZipFile.Open(deepPath, ZipArchiveMode.Create))
        {
            void Put(string entry, string xml)
            {
                using var w = new StreamWriter(zip.CreateEntry(entry).Open(), new UTF8Encoding(false));
                w.Write(xml);
            }

            Put("xl/workbook.xml", $"""<workbook xmlns="{Ns}" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="data" sheetId="1" r:id="rId1"/></sheets></workbook>""");
            Put("xl/_rels/workbook.xml.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Target="worksheets/sheet1.xml"/></Relationships>""");
            var nesting = string.Concat(Enumerable.Repeat("<a>", 400)) + string.Concat(Enumerable.Repeat("</a>", 400));
            Put("xl/worksheets/sheet1.xml", $"""<worksheet xmlns="{Ns}">{nesting}</worksheet>""");
        }

        Assert.Throws<InvalidDataException>(() => ExcelWorkbook.Describe(deepPath, null, 1));
        Assert.Throws<InvalidDataException>(() => ExcelWorkbook.ReadRows(deepPath, null, 1, 10));
        Assert.Throws<InvalidDataException>(() => TableReader.Read([deepPath], null, null, 10));
    }
}
