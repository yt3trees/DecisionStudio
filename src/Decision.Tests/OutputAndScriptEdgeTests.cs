using System.IO.Compression;
using System.Xml.Linq;
using Decision.Core.Chat;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

/// <summary>Excel output: the cells must keep the text users put in (emoji, symbols) and the file must stay valid.</summary>
public sealed class XlsxExportEdgeTests
{
    private static List<List<string>> ReadBack(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        return XlsxReader.Read(ms, 100)[0].Rows.Select(r => r.ToList()).ToList();
    }

    private static string SheetXml(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes));
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        return reader.ReadToEnd();
    }

    [Fact]
    public void EmojiAndOtherNonBmpCharactersAreKept()
    {
        var bytes = SimpleXlsxExporter.ExportTable("T", ["メモ 📝"], [["承認 ✅ 😀 𠮷野家"]]);
        XDocument.Parse(SheetXml(bytes)); // still well-formed XML
        var rows = ReadBack(bytes);
        Assert.Equal("メモ 📝", rows[0][0]);
        Assert.Equal("承認 ✅ 😀 𠮷野家", rows[1][0]);
    }

    [Fact]
    public void ControlCharactersAndLoneSurrogatesAreDroppedButXmlStaysValid()
    {
        var text = "a" + (char)0x01 + "b" + (char)0xD800 + "c<&>\"'";
        var bytes = SimpleXlsxExporter.ExportTable("T", ["h"], [[text]]);
        XDocument.Parse(SheetXml(bytes));
        Assert.Equal("abc<&>\"'", ReadBack(bytes)[1][0]);
    }

    [Fact]
    public void VeryLongTextIsCutWithoutSplittingAnEmoji()
    {
        var text = new string('x', 31999) + "😀" + "tail";
        var bytes = SimpleXlsxExporter.ExportTable("T", ["h"], [[text]]);
        XDocument.Parse(SheetXml(bytes));
        var cell = ReadBack(bytes)[1][0];
        Assert.True(cell.Length <= 32000);
        Assert.False(char.IsHighSurrogate(cell[^1]));
    }

    [Fact]
    public void NumbersAreNumericCellsAndNonFiniteValuesAreText()
    {
        var bytes = SimpleXlsxExporter.ExportTable("T", ["a", "b", "c", "d"], [[1, 2.5, double.NaN, 3m]]);
        var xml = SheetXml(bytes);
        Assert.Contains("<c r=\"A2\" t=\"n\"><v>1</v>", xml);
        Assert.Contains("<c r=\"B2\" t=\"n\"><v>2.5</v>", xml);
        Assert.Contains("<c r=\"C2\" t=\"inlineStr\">", xml);
        Assert.Contains("<c r=\"D2\" t=\"n\"><v>3</v>", xml);
    }

    [Fact]
    public void ColumnNamesPastZAreCorrect()
    {
        var headers = Enumerable.Range(0, 28).Select(i => "h" + i).ToList();
        var row = Enumerable.Range(0, 28).Select(i => (object?)i).ToList();
        var xml = SheetXml(SimpleXlsxExporter.ExportTable("T", headers, [row]));
        Assert.Contains("r=\"Z2\"", xml);
        Assert.Contains("r=\"AA2\"", xml);
        Assert.Contains("r=\"AB2\"", xml);
        Assert.Contains("<autoFilter ref=\"A1:AB2\"/>", xml);
    }
}

/// <summary>Script wrappers must pass paths to the user's script exactly, whatever characters the path holds.</summary>
public sealed class ScriptWrapperQuotingTests : IDisposable
{
    [Theory]
    [InlineData(0, 60)]
    [InlineData(600, 600)]
    [InlineData(99999, 3600)]
    public void ScriptTimeoutHonoursConfiguredSeconds(int configured, int expected) =>
        Assert.Equal(expected, ScriptExecutionService.ResolveTimeoutSec(configured));

    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var d in _dirs) try { Directory.Delete(d, true); } catch { }
    }

    private string MakeDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "decision-quote-" + Guid.NewGuid().ToString("N")[..6], name);
        Directory.CreateDirectory(dir);
        _dirs.Add(Path.GetDirectoryName(dir)!);
        File.WriteAllText(Path.Combine(dir, "a.txt"), "hello");
        return dir;
    }

    [Theory]
    [InlineData("O'Brien")]
    [InlineData("O’Brien")]           // U+2019: PowerShell treats it as a single quote too
    [InlineData("x‘y‚z‛w")]          // U+2018, U+201A, U+201B
    [InlineData("請求書 $(1+1) `n")]
    public async Task PowerShellReceivesTheInputFolderExactly(string name)
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = MakeDir(name);
        var service = new ScriptExecutionService();
        var result = await service.RunPreprocessAsync("powershell", "[pscustomobject]@{ folder = $InputFolder }", dir);
        Assert.True(result.Success, result.ErrorMessage + "\n" + result.Stdout);
        Assert.Equal(dir, Assert.Single(result.Records)["folder"]?.ToString());
    }

    [Theory]
    [InlineData("O’Brien")]
    [InlineData("請求書 q")]
    public async Task PythonReceivesTheInputFolderExactly(string name)
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = MakeDir(name);
        var service = new ScriptExecutionService();
        var result = await service.RunPreprocessAsync("python", "output_records = [{'folder': InputFolder}]", dir);
        if (!result.Success && (result.ErrorMessage ?? "").Contains("not found", StringComparison.OrdinalIgnoreCase)) return; // no Python here
        Assert.True(result.Success, result.ErrorMessage + "\n" + result.Stdout);
        Assert.Equal(dir, Assert.Single(result.Records)["folder"]?.ToString());
    }
}

/// <summary>Chat log listing must survive a hand-edited or torn log.</summary>
public sealed class ChatLogStoreEdgeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "decision-chatlog-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData("a.b")]
    [InlineData("")]
    public void InvalidChatIdsAreRejected(string id)
    {
        var store = new ChatLogStore(_dir);
        Assert.False(ChatLogStore.IsValidChatId(id));
        Assert.Throws<ArgumentException>(() => store.Append(id, new { kind = "user" }));
    }

    [Fact]
    public void OneMalformedLogDoesNotBreakTheChatList()
    {
        var store = new ChatLogStore(_dir);
        store.Append("good", new { kind = "meta", title = "Good chat", backend = "claude" });
        store.Append("good", new { kind = "turn", backend = "claude", model = "sonnet", costUsd = 0.5 });
        Directory.CreateDirectory(_dir);
        // Values of an unexpected type, e.g. from hand editing or another app version.
        File.WriteAllText(Path.Combine(_dir, "odd.jsonl"),
            "{\"kind\":\"meta\",\"title\":123,\"at\":\"2026-01-01T00:00:00+00:00\"}\n" +
            "{\"kind\":\"turn\",\"costUsd\":\"free\",\"at\":\"not a date\"}\n");

        var list = store.List();
        var good = Assert.Single(list, s => s.ChatId == "good");
        Assert.Equal("Good chat", good.Title);
        Assert.Equal(1, good.Turns);
        Assert.Equal(0.5, good.CostUsd);
    }
}

/// <summary>Pipeline run snapshots: ids map to file names.</summary>
public sealed class PipelineRunStoreEdgeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "decision-runs-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:x")]
    public void TraversalRunIdsAreRejectedEverywhere(string id)
    {
        var store = new PipelineRunStore(_dir);
        Assert.Throws<ArgumentException>(() => store.SaveRun(new PipelineRunResult { RunId = id }));
        Assert.Null(store.GetRun(id));
        Assert.False(store.DeleteRun(id));
    }

    [Fact]
    public void RunIdWithTrailingDotDoesNotAliasAnotherRun()
    {
        var store = new PipelineRunStore(_dir);
        store.SaveRun(new PipelineRunResult { RunId = "run1", PipelineKey = "a" });
        Assert.Null(store.GetRun("run1."));
        Assert.Equal("a", store.GetRun(" run1 ")?.PipelineKey);
    }

    [Fact]
    public void ConcurrentSaveRunFromMultipleInstancesUsesUniqueTempFiles()
    {
        var storeA = new PipelineRunStore(_dir);
        var storeB = new PipelineRunStore(_dir);
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();

        Parallel.For(0, 40, i =>
        {
            try
            {
                var store = (i & 1) == 0 ? storeA : storeB;
                store.SaveRun(new PipelineRunResult { RunId = "shared-run", PipelineKey = "p-" + i });
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        });

        Assert.Empty(errors);
        Assert.NotNull(storeA.GetRun("shared-run"));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public async Task ScriptExecutionService_Timeout_ReturnsSnapshotWithoutCollectionModified()
    {
        var svc = new ScriptExecutionService();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var result = await svc.RunPostActionAsync(
            engine: "python",
            script: "import sys, time\nfor i in range(50):\n    print(f'line {i}', flush=True)\n    time.sleep(0.05)\n",
            records: [],
            timeoutSec: 5,
            cancellationToken: cts.Token);

        Assert.False(result.Success);
        Assert.Contains("cancelled", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        // Iterating the returned snapshot must never throw InvalidOperationException.
        var count = result.Logs.ToList().Count;
        Assert.True(count >= 0);
    }
}
