using System.IO.Compression;
using System.Text;
using Decision.Core.Chat;
using Decision.Core.Engine;
using Xunit;

namespace Decision.Tests;

public sealed class LocalFileCodecTests
{
    private const string Japanese = "請求書リスクチェック\r\n支払保留の判定です。\r\n";

    static LocalFileCodecTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [Fact]
    public void Decode_Utf8_NoBom()
    {
        var bytes = new UTF8Encoding(false).GetBytes(Japanese);
        var d = TextFileCodec.Decode(bytes);
        Assert.Equal("utf-8", d.Encoding);
        Assert.Equal(Japanese, d.Text);
        Assert.Equal("\r\n", d.NewLine);
        Assert.Equal(bytes, TextFileCodec.Encode(d.Text, d.Encoding, d.NewLine));
    }

    [Fact]
    public void Decode_Utf8Bom_StripsBomAndRoundTrips()
    {
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(new UTF8Encoding(false).GetBytes("あいう\n")).ToArray();
        var d = TextFileCodec.Decode(bytes);
        Assert.Equal("utf-8-bom", d.Encoding);
        Assert.Equal("あいう\n", d.Text);
        Assert.DoesNotContain('\uFEFF', d.Text);
        Assert.Equal("\n", d.NewLine);
        Assert.Equal(bytes, TextFileCodec.Encode(d.Text, d.Encoding, d.NewLine));
    }

    [Theory]
    [InlineData("utf-16le", new byte[] { 0xFF, 0xFE })]
    [InlineData("utf-16be", new byte[] { 0xFE, 0xFF })]
    public void Utf16_RoundTrips(string encoding, byte[] bom)
    {
        var bytes = TextFileCodec.Encode("テスト\nline", encoding, null);
        Assert.Equal(bom, bytes.Take(2).ToArray());
        var d = TextFileCodec.Decode(bytes);
        Assert.Equal(encoding, d.Encoding);
        Assert.Equal("テスト\nline", d.Text);
        Assert.Equal(bytes, TextFileCodec.Encode(d.Text, d.Encoding, d.NewLine));
    }

    [Fact]
    public void Decode_ShiftJis_RoundTripsSameBytes()
    {
        var bytes = Encoding.GetEncoding(932).GetBytes(Japanese);
        var d = TextFileCodec.Decode(bytes);
        Assert.Equal("shift_jis", d.Encoding);
        Assert.Equal(Japanese, d.Text);
        Assert.Equal(bytes, TextFileCodec.Encode(d.Text, d.Encoding, d.NewLine));
    }

    [Theory]
    [InlineData("a\r\nb\r\nc\n", "\r\n")]
    [InlineData("a\nb\nc\r\n", "\n")]
    [InlineData("no breaks", "\n")]
    public void Decode_DetectsDominantNewLine(string text, string expected)
    {
        Assert.Equal(expected, TextFileCodec.Decode(Encoding.UTF8.GetBytes(text)).NewLine);
    }

    [Fact]
    public void Encode_NormalizesNewLines()
    {
        var mixed = "a\r\nb\rc\nd";
        Assert.Equal("a\r\nb\r\nc\r\nd", Encoding.UTF8.GetString(TextFileCodec.Encode(mixed, "utf-8", "\r\n")));
        Assert.Equal("a\nb\nc\nd", Encoding.UTF8.GetString(TextFileCodec.Encode(mixed, "utf-8", "\n")));
        Assert.Equal(mixed, Encoding.UTF8.GetString(TextFileCodec.Encode(mixed, "utf-8", null)));
    }

    [Fact]
    public void Encode_UnknownEncoding_FallsBackToUtf8NoBom()
    {
        Assert.Equal(new byte[] { 0x61 }, TextFileCodec.Encode("a", null, null));
        Assert.Equal(new byte[] { 0x61 }, TextFileCodec.Encode("a", "bogus", null));
    }

    [Fact]
    public void LooksBinary_Cases()
    {
        var random = new byte[512];
        new Random(42).NextBytes(random);
        random[10] = 0;
        Assert.True(TextFileCodec.LooksBinary(random));
        Assert.False(TextFileCodec.LooksBinary(Array.Empty<byte>()));
        Assert.False(TextFileCodec.LooksBinary(Encoding.UTF8.GetBytes(Japanese)));
        Assert.False(TextFileCodec.LooksBinary(Encoding.GetEncoding(932).GetBytes(Japanese)));
        Assert.False(TextFileCodec.LooksBinary(TextFileCodec.Encode("日本語", "utf-16le", null)));
        Assert.True(TextFileCodec.LooksBinary(Enumerable.Repeat((byte)1, 100).ToArray()));
    }

    [Fact]
    public void XlsxReader_ReadsExporterOutput()
    {
        var bytes = SimpleXlsxExporter.ExportTable(
            "Data",
            ["Name", "Qty"],
            [new object?[] { "りんご", 3 }, new object?[] { "pear", 2.5 }]);

        var sheets = XlsxReader.Read(new MemoryStream(bytes));
        var sheet = Assert.Single(sheets);
        Assert.Equal("Data", sheet.Name);
        Assert.Equal(3, sheet.TotalRows);
        Assert.Equal(2, sheet.TotalColumns);
        Assert.False(sheet.Truncated);
        Assert.Equal(["Name", "Qty"], sheet.Rows[0]);
        Assert.Equal(["りんご", "3"], sheet.Rows[1]);
        Assert.Equal(["pear", "2.5"], sheet.Rows[2]);
    }

    [Fact]
    public void XlsxReader_Truncates()
    {
        var rows = Enumerable.Range(1, 10).Select(i => (IReadOnlyList<object?>)new object?[] { i, "x", "y" }).ToList();
        var bytes = SimpleXlsxExporter.ExportTable("T", ["A", "B", "C"], rows);

        var sheet = Assert.Single(XlsxReader.Read(new MemoryStream(bytes), maxRowsPerSheet: 4, maxColumns: 2));
        Assert.True(sheet.Truncated);
        Assert.Equal(11, sheet.TotalRows);
        Assert.Equal(3, sheet.TotalColumns);
        Assert.Equal(4, sheet.Rows.Count);
        Assert.All(sheet.Rows, r => Assert.True(r.Count <= 2));
    }

    [Fact]
    public void XlsxReader_HandBuilt_SharedInlineBoolSkippedCellsAndSecondSheet()
    {
        const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "xl/workbook.xml", $"""
                <workbook xmlns="{main}" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets>
                    <sheet name="First" sheetId="1" r:id="rId5"/>
                    <sheet name="第二" sheetId="2" r:id="rId6"/>
                  </sheets>
                </workbook>
                """);
            Add(zip, "xl/_rels/workbook.xml.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId5" Type="x" Target="worksheets/a.xml"/>
                  <Relationship Id="rId6" Type="x" Target="/xl/worksheets/b.xml"/>
                </Relationships>
                """);
            Add(zip, "xl/sharedStrings.xml", $"""
                <sst xmlns="{main}">
                  <si><t>plain</t></si>
                  <si><r><t>rich </t></r><r><rPr><b/></rPr><t>text</t></r></si>
                </sst>
                """);
            Add(zip, "xl/worksheets/a.xml", $"""
                <worksheet xmlns="{main}"><sheetData>
                  <row r="1"><c r="A1" t="s"><v>0</v></c><c r="C1" t="s"><v>1</v></c></row>
                  <row r="3"><c r="A3" t="inlineStr"><is><t>inline</t></is></c><c r="B3" t="b"><v>1</v></c><c r="C3" t="b"><v>0</v></c><c r="D3"><v>1.5E-3</v></c><c r="E3" t="str"><v>fx</v></c><c r="F3" t="e"><v>#DIV/0!</v></c></row>
                </sheetData></worksheet>
                """);
            Add(zip, "xl/worksheets/b.xml", $"""<worksheet xmlns="{main}"><sheetData/></worksheet>""");
        }

        ms.Position = 0;
        var sheets = XlsxReader.Read(ms);
        Assert.Equal(2, sheets.Count);

        var a = sheets[0];
        Assert.Equal("First", a.Name);
        Assert.Equal(3, a.TotalRows);
        Assert.Equal(6, a.TotalColumns);
        Assert.Equal(["plain", "", "rich text"], a.Rows[0]);
        Assert.Empty(a.Rows[1]);
        Assert.Equal(["inline", "TRUE", "FALSE", "1.5E-3", "fx", "#DIV/0!"], a.Rows[2]);

        var b = sheets[1];
        Assert.Equal("第二", b.Name);
        Assert.Empty(b.Rows);
        Assert.False(b.Truncated);
    }

    [Fact]
    public void XlsxReader_NonXlsx_Throws()
    {
        Assert.Throws<InvalidDataException>(() => XlsxReader.Read(new MemoryStream(Encoding.UTF8.GetBytes("not a zip at all"))));

        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "hello.txt", "hi");
        }

        ms.Position = 0;
        Assert.Throws<InvalidDataException>(() => XlsxReader.Read(ms));
    }

    [Fact]
    public void XlsxReader_RejectsZipBombAndDeepXml()
    {
        const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

        using (var bomb = new MemoryStream())
        {
            using (var zip = new ZipArchive(bomb, ZipArchiveMode.Create, leaveOpen: true))
            {
                Add(zip, "xl/workbook.xml", $"""<workbook xmlns="{main}" xmlns:r="{rel}"><sheets><sheet name="S1" sheetId="1" r:id="rId1"/></sheets></workbook>""");
                Add(zip, "xl/_rels/workbook.xml.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Target="worksheets/sheet1.xml"/></Relationships>""");
                var entry = zip.CreateEntry("xl/worksheets/sheet1.xml", CompressionLevel.Fastest);
                using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                w.Write($"""<worksheet xmlns="{main}"><sheetData><row r="1"><c r="A1" t="inlineStr"><is><t>""");
                var chunk = new string('a', 64 * 1024);
                for (var i = 0; i < 850; i++) w.Write(chunk); // ~53 MB unpacked, tiny compressed.
                w.Write("</t></is></c></row></sheetData></worksheet>");
            }

            bomb.Position = 0;
            Assert.Throws<InvalidDataException>(() => XlsxReader.Read(bomb));
        }

        using (var deep = new MemoryStream())
        {
            using (var zip = new ZipArchive(deep, ZipArchiveMode.Create, leaveOpen: true))
            {
                Add(zip, "xl/workbook.xml", $"""<workbook xmlns="{main}" xmlns:r="{rel}"><sheets><sheet name="S1" sheetId="1" r:id="rId1"/></sheets></workbook>""");
                Add(zip, "xl/_rels/workbook.xml.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Target="worksheets/sheet1.xml"/></Relationships>""");
                var nesting = string.Concat(Enumerable.Repeat("<a>", 400)) + string.Concat(Enumerable.Repeat("</a>", 400));
                Add(zip, "xl/worksheets/sheet1.xml", $"""<worksheet xmlns="{main}">{nesting}</worksheet>""");
            }

            deep.Position = 0;
            Assert.Throws<InvalidDataException>(() => XlsxReader.Read(deep));
        }
    }

    private static void Add(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path);
        using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        w.Write(content);
    }
}
