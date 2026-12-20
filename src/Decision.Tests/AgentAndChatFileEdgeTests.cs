using System.IO.Compression;
using System.Text;
using Decision.Core.Chat;
using Decision.Core.Engine;
using Xunit;

namespace Decision.Tests;

/// <summary>Agent steps may only use file tools; anything else (commands, web, sub-agents) must be refused before it reaches the engine.</summary>
public sealed class AgentToolRuleTests
{
    [Theory]
    [InlineData("WebSearch")]
    [InlineData("Task")]
    [InlineData("Agent")]
    [InlineData("Read,Bash")]
    [InlineData("Read, Bash")]
    [InlineData("Read Bash")]
    [InlineData("Glob(*),Bash")]
    [InlineData("bash")]
    [InlineData("Bash(ls:*)")]
    public void NonFileToolsAreRefused(string rule)
    {
        var (tools, allowed, blocked) = PipelineExecutionService.SplitAgentTools([rule]);
        Assert.Equal([rule], blocked);
        Assert.Empty(tools);
        Assert.Empty(allowed);
    }

    [Theory]
    [InlineData("Read")]
    [InlineData("Glob")]
    [InlineData("Grep")]
    [InlineData("Write(out/**)")]
    [InlineData("Edit")]
    [InlineData("view")]
    [InlineData("apply_patch")]
    public void FileToolsAreKept(string rule)
    {
        var (_, allowed, blocked) = PipelineExecutionService.SplitAgentTools([rule]);
        Assert.Equal([rule], allowed);
        Assert.Empty(blocked);
    }

    [Fact]
    public void ClaudeArgumentsNeverNameACommandTool()
    {
        var (tools, allowed, _) = PipelineExecutionService.SplitAgentTools(["Read,Bash", "Read Bash", "WebSearch", "Grep"]);
        var args = ClaudeCliPipelineAiRunner.BuildArguments(new PipelineAiRequest { Prompt = "p", WorkDirectory = Path.GetTempPath(), Tools = tools, AllowedTools = allowed });
        Assert.DoesNotContain(args, a => a.Contains("Bash", StringComparison.OrdinalIgnoreCase) || a.Contains("WebSearch", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Grep", args[args.ToList().IndexOf("--tools") + 1]);
    }

    [Fact]
    public void ClaudeResultWithAFractionalTurnCountStillParses()
    {
        var r = ClaudeCliPipelineAiRunner.Parse("{\"type\":\"result\",\"subtype\":\"success\",\"result\":\"ok\",\"num_turns\":2.0,\"total_cost_usd\":0.01}", "", 0, 5);
        Assert.True(r.Success, r.Error);
        Assert.Equal("ok", r.Text);
    }

    [Fact]
    public void ClaudeResultWithAHugeTurnCountStillParses()
    {
        var r = ClaudeCliPipelineAiRunner.Parse("{\"type\":\"result\",\"subtype\":\"success\",\"result\":\"ok\",\"num_turns\":99999999999}", "", 0, 5);
        Assert.True(r.Success, r.Error);
    }
}

public sealed class ChatFileEditEdgeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "decision-chatedit-" + Guid.NewGuid().ToString("N"));
    private readonly string _samples;
    private readonly ChatFileService _service;

    public ChatFileEditEdgeTests()
    {
        _samples = Path.Combine(_root, "samples");
        Directory.CreateDirectory(Path.Combine(_root, "profiles"));
        Directory.CreateDirectory(_samples);
        _service = new ChatFileService(ChatFileScope.Create(Path.Combine(_root, "profiles"), Path.Combine(_root, "pipelines"), null));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void WritingOverAFolderIsRefusedInsteadOfThrowing()
    {
        Directory.CreateDirectory(Path.Combine(_samples, "data"));
        var req = new ChatFileEditRequest { Path = "samples/data", Content = "x", ExpectedSha256 = "" };
        var plan = _service.Plan(req);
        Assert.NotNull(plan.Error);
        var applied = _service.Apply(req);
        Assert.False(applied.Ok);
        Assert.True(Directory.Exists(Path.Combine(_samples, "data")));
    }

    [Fact]
    public void OverlappingOccurrencesCountAsAmbiguous()
    {
        File.WriteAllText(Path.Combine(_samples, "a.txt"), "aaa");
        var plan = _service.Plan(new ChatFileEditRequest { Path = "samples/a.txt", Edits = [new ChatFileTextEdit { OldText = "aa", NewText = "b" }] });
        Assert.NotNull(plan.Error);
        Assert.Contains("more than once", plan.Error);
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-8-bom")]
    [InlineData("utf-16le")]
    [InlineData("utf-16be")]
    [InlineData("shift_jis")]
    public void EditsKeepTheEncodingAndLineBreaks(string encoding)
    {
        var path = Path.Combine(_samples, "e.csv");
        File.WriteAllBytes(path, TextFileCodec.Encode("名前,金額\r\n山田,100\r\n", encoding, "\r\n"));
        var req = new ChatFileEditRequest { Path = "samples/e.csv", Edits = [new ChatFileTextEdit { OldText = "山田,100\n", NewText = "山田,200\n佐藤,300\n" }] };
        var plan = _service.Plan(req);
        Assert.Null(plan.Error);
        Assert.Equal(encoding, plan.Encoding);
        req.ExpectedSha256 = plan.CurrentSha256;
        Assert.True(_service.Apply(req).Ok);
        var decoded = TextFileCodec.Decode(File.ReadAllBytes(path));
        Assert.Equal(encoding, decoded.Encoding);
        Assert.Equal("名前,金額\r\n山田,200\r\n佐藤,300\r\n", decoded.Text);
    }

    [Fact]
    public void ShiftJisLossIsWarned()
    {
        File.WriteAllBytes(Path.Combine(_samples, "s.txt"), TextFileCodec.Encode("あいう", "shift_jis", null));
        var plan = _service.Plan(new ChatFileEditRequest { Path = "samples/s.txt", Content = "あいう😀" });
        Assert.Null(plan.Error);
        Assert.Contains(plan.Warnings, w => w.Contains("Shift_JIS"));
    }

    [Fact]
    public void ReadingPagesThroughLinesCoversEveryLineOnce()
    {
        var lines = Enumerable.Range(1, 50).Select(i => "line " + i + new string('x', 30)).ToList();
        File.WriteAllText(Path.Combine(_samples, "long.txt"), string.Join("\n", lines) + "\n");
        var seen = new List<string>();
        int? offset = 1;
        var guard = 0;
        while (offset is not null && guard++ < 100)
        {
            var r = System.Text.Json.JsonSerializer.SerializeToElement(_service.Read("samples/long.txt", maxChars: 200, offsetLine: offset.Value));
            seen.AddRange(r.GetProperty("text").GetString()!.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            var next = r.GetProperty("nextOffsetLine");
            offset = next.ValueKind == System.Text.Json.JsonValueKind.Null ? null : next.GetInt32();
        }
        Assert.Equal(lines, seen);
    }
}

public sealed class TextFileCodecTests
{
    [Fact]
    public void EmptyFileIsUtf8()
    {
        var d = TextFileCodec.Decode([]);
        Assert.Equal("utf-8", d.Encoding);
        Assert.Equal("", d.Text);
        Assert.False(TextFileCodec.LooksBinary([]));
    }

    [Fact]
    public void ShiftJisBytesAreDetected()
    {
        var bytes = TextFileCodec.Encode("請求書 ｶﾅ", "shift_jis", null);
        var d = TextFileCodec.Decode(bytes);
        Assert.Equal("shift_jis", d.Encoding);
        Assert.Equal("請求書 ｶﾅ", d.Text);
        Assert.False(TextFileCodec.LooksBinary(bytes));
    }

    [Fact]
    public void Utf16WithBomIsTextNotBinary()
    {
        var bytes = TextFileCodec.Encode("abc", "utf-16le", null);
        Assert.False(TextFileCodec.LooksBinary(bytes));
        Assert.Equal("abc", TextFileCodec.Decode(bytes).Text);
    }

    [Fact]
    public void NewLineIsNormalisedOnlyWhenAsked()
    {
        Assert.Equal("a\r\nb\r\nc", Encoding.UTF8.GetString(TextFileCodec.Encode("a\nb\r\nc", "utf-8", "\r\n")));
        Assert.Equal("a\nb\r\nc", Encoding.UTF8.GetString(TextFileCodec.Encode("a\nb\r\nc", "utf-8", null)));
    }
}

public sealed class XlsxReaderTests
{
    private static MemoryStream Book(string sheetXml, string? sharedXml = null, string? relsTarget = "worksheets/sheet1.xml")
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string name, string text)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                w.Write(text);
            }
            Put("xl/workbook.xml", "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"データ\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            if (relsTarget is not null)
                Put("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"x\" Target=\"" + relsTarget + "\"/></Relationships>");
            if (sharedXml is not null) Put("xl/sharedStrings.xml", sharedXml);
            Put("xl/worksheets/sheet1.xml", sheetXml);
        }
        ms.Position = 0;
        return ms;
    }

    private const string Ns = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"";

    [Fact]
    public void ReadsSharedRichInlineAndBooleanCells()
    {
        var shared = "<sst " + Ns + "><si><t>名前</t></si><si><r><t>山</t></r><r><t>田</t></r><rPh><t>ヤマダ</t></rPh></si></sst>";
        var sheet = "<worksheet " + Ns + "><sheetData>"
            + "<row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"C1\" t=\"inlineStr\"><is><t>メモ</t></is></c></row>"
            + "<row r=\"3\"><c r=\"A3\" t=\"s\"><v>1</v></c><c r=\"B3\" t=\"b\"><v>1</v></c><c r=\"C3\" t=\"s\"><v>99</v></c></row>"
            + "</sheetData></worksheet>";
        var s = Assert.Single(XlsxReader.Read(Book(sheet, shared)));
        Assert.Equal("データ", s.Name);
        Assert.Equal(3, s.TotalRows);
        Assert.Equal(["名前", "", "メモ"], s.Rows[0]);
        Assert.Empty(s.Rows[1]);
        Assert.Equal(["山田", "TRUE"], s.Rows[2]);
    }

    [Fact]
    public void CellsWithoutReferencesFollowEachOther()
    {
        var sheet = "<worksheet " + Ns + "><sheetData><row><c><v>1</v></c><c><v>2</v></c></row><row><c r=\"B2\"><v>3</v></c><c><v>4</v></c></row></sheetData></worksheet>";
        var s = Assert.Single(XlsxReader.Read(Book(sheet)));
        Assert.Equal(["1", "2"], s.Rows[0]);
        Assert.Equal(["", "3", "4"], s.Rows[1]);
    }

    [Fact]
    public void LimitsRowsAndColumnsAndSaysSo()
    {
        var sheet = "<worksheet " + Ns + "><sheetData><row r=\"1\"><c r=\"A1\"><v>a</v></c><c r=\"XFD1\"><v>z</v></c></row><row r=\"1048576\"><c r=\"A1048576\"><v>last</v></c></row></sheetData></worksheet>";
        var s = Assert.Single(XlsxReader.Read(Book(sheet), maxRowsPerSheet: 5, maxColumns: 3));
        Assert.True(s.Truncated);
        Assert.Equal(1048576, s.TotalRows);
        Assert.Equal(16384, s.TotalColumns);
        Assert.Equal(5, s.Rows.Count);
        Assert.Equal(["a"], s.Rows[0]);
    }

    [Fact]
    public void AbsoluteRelationshipTargetsAndMissingRelsWork()
    {
        var sheet = "<worksheet " + Ns + "><sheetData><row r=\"1\"><c r=\"A1\"><v>x</v></c></row></sheetData></worksheet>";
        Assert.Equal("x", XlsxReader.Read(Book(sheet, relsTarget: "/xl/worksheets/sheet1.xml"))[0].Rows[0][0]);
        Assert.Equal("x", XlsxReader.Read(Book(sheet, relsTarget: null))[0].Rows[0][0]);
    }

    [Fact]
    public void AbsurdColumnLettersDoNotCrash()
    {
        var sheet = "<worksheet " + Ns + "><sheetData><row r=\"1\"><c r=\"ZZZZZZZZZZZZZZ1\"><v>x</v></c><c r=\"A1\"><v>a</v></c></row></sheetData></worksheet>";
        var s = Assert.Single(XlsxReader.Read(Book(sheet)));
        Assert.Equal("a", s.Rows[0][0]);
    }

    [Fact]
    public void DtdIsRejectedAsInvalidData()
    {
        var sheet = "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY e \"boom\">]><worksheet " + Ns + "><sheetData/></worksheet>";
        Assert.Throws<InvalidDataException>(() => XlsxReader.Read(Book(sheet)));
    }

    [Fact]
    public void NotAZipIsInvalidData()
    {
        Assert.Throws<InvalidDataException>(() => XlsxReader.Read(new MemoryStream(Encoding.UTF8.GetBytes("hello"))));
    }
}
