using System.Text;
using Decision.Core.Chat;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Work;
using Xunit;

namespace Decision.Tests;

/// <summary>What Ask in bulk and From past decisions share: reading what was handed over, keeping it, checking questions.</summary>
public sealed class PersonalDataTests
{
    [Theory]
    [InlineData("お客様名", true)]
    [InlineData("顧客名", true)]
    [InlineData("氏名", true)]
    [InlineData("Customer Name", true)]
    [InlineData("メール", true)]
    [InlineData("商品名", false)]
    [InlineData("ファイル名", false)]
    [InlineData("年代", false)]
    [InlineData("本文", false)]
    [InlineData("件名", false)]
    public void ColumnNames(string column, bool personal) =>
        Assert.Equal(personal, Decision.Core.Work.PersonalData.Looks(column, ["あ", "い"]));

    [Fact]
    public void ValuesCountToo_ButNotInsideALongText()
    {
        Assert.True(Decision.Core.Work.PersonalData.Looks("連絡先", ["a@example.com", "090-1234-5678", ""]));
        Assert.False(Decision.Core.Work.PersonalData.Looks("本文", ["折り返しは 090-1234-5678 まで"]));
    }
}

public sealed class WorkBasicsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("work-basics").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string name, string text, Encoding? encoding = null)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, (encoding ?? new UTF8Encoding(false)).GetBytes(text));
        return path;
    }

    [Fact]
    public void AListGivesItsRows_WhateverItsEncodingAndDelimiter()
    {
        _ = TextFileCodec.Decode([]); // Registers the Shift_JIS encoding.
        var csv = TableReader.Read([Write("a.csv", "番号,本文\n1,\"解約, したい\"\n\n2,便利です\n", Encoding.GetEncoding(932))], null, null, 100);
        Assert.Equal(["番号", "本文"], csv.Columns);
        Assert.Equal("解約, したい", csv.Rows[0]["本文"]);
        Assert.Equal(2, csv.Rows.Count);

        var tsv = TableReader.Read([Write("b.tsv", "id\ttext\n1\ta, b\n")], null, null, 100);
        Assert.Equal("a, b", tsv.Rows[0]["text"]);

        var cut = TableReader.Read([Write("c.csv", "id\n1\n2\n3\n")], null, null, 2);
        Assert.True(cut.Truncated);
        Assert.Equal(2, cut.Rows.Count);
    }

    [Fact]
    public void AWorkbookFindsItsHeadings_AndDropsTheHelperFields()
    {
        var path = Path.Combine(_dir, "book.xlsx");
        File.WriteAllBytes(path, SimpleXlsxExporter.ExportTable("Voices", ["id", "text"], [["1", "good"], ["2", "bad"]]));
        var table = TableReader.Read([path], null, null, 100);
        Assert.Equal(["id", "text"], table.Columns);
        Assert.Equal(2, table.Rows.Count);
        Assert.Single(table.Sheets);
    }

    [Fact]
    public void SeveralFilesGiveOneRowEach_AndUnreadableOnesAreNamed()
    {
        var docs = TableReader.Read([Write("a.txt", "one"), Write("b.md", "two"), Write("c.bin", "x"), Write("d.txt", " ")], null, null, 100);
        Assert.Equal("documents", docs.Kind);
        Assert.Equal(["a.txt", "b.md"], docs.Rows.Select(r => (string)r[TableReader.FileNameColumn]!));
        Assert.Equal([("c.bin", "unsupported"), ("d.txt", "empty")], docs.Problems);
    }

    [Fact]
    public async Task WorkIsKeptUnderItsId_AndNoOtherNameIsAccepted()
    {
        var work = new WorkFolder(() => Path.Combine(_dir, "ask"));
        var id = WorkFolder.NewId();
        var paths = await work.StageAsync(id, [new QuickInputFile { Name = "..\\..\\evil.csv", Data = [1] }, new QuickInputFile { Name = "evil.csv", Data = [2] }]);
        Assert.All(paths, p => Assert.StartsWith(work.PathOf(id), p));
        Assert.Equal(2, paths.Distinct().Count());

        work.Save(id, new List<string> { "あ" });
        Assert.Equal(["あ"], work.Load<List<string>>(id)!);
        Assert.Equal([id], work.Ids());
        Assert.Throws<ArgumentException>(() => work.PathOf("../ask"));
        Assert.True(work.Delete(id));
        Assert.Empty(work.Ids());
    }

    [Fact]
    public void ConcurrentSaveLoadDelete_DoNotRaceOrLeaveTempFiles()
    {
        var work = new WorkFolder(() => Path.Combine(_dir, "concurrent"));
        var id = WorkFolder.NewId();
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();

        Parallel.For(0, 60, i =>
        {
            try
            {
                switch (i % 3)
                {
                    case 0:
                        work.Save(id, new List<string> { "item-" + i });
                        break;
                    case 1:
                        _ = work.Load<List<string>>(id);
                        break;
                    default:
                        _ = work.Delete(id);
                        break;
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        });

        Assert.Empty(errors);
        if (Directory.Exists(work.PathOf(id)))
        {
            Assert.Empty(Directory.GetFiles(work.PathOf(id), "*.tmp"));
        }
    }

    [Fact]
    public void AQuestionThatCannotBeAskedIsNamed()
    {
        DecisionQuestionDef Q(string name, string kind, params string[] options) =>
            new() { Name = name, Kind = kind, Instructions = "?", Options = options.Select(o => new DecisionOptionDef { Value = o }).ToList() };
        Assert.Null(QuestionCheck.FirstProblem([Q("a", "boolean"), Q("b", "choice", "x", "y")]));
        Assert.Contains("twice", QuestionCheck.FirstProblem([Q("a", "boolean"), Q("A", "boolean")]));
        Assert.Contains("differ", QuestionCheck.FirstProblem([Q("a", "choice", "x", "X")]));
        Assert.Contains("2 to 20", QuestionCheck.FirstProblem([Q("a", "choice", "x")]));
        Assert.Contains("kind", QuestionCheck.FirstProblem([Q("a", "text")]));
    }

    [Fact]
    public void TheChatIsToldWhatIsOpenOnTheNewScreens()
    {
        var prompt = ChatService.BuildPrompt(new ChatSendRequest { Message = "hi", Editor = new ChatEditorContext { View = "ask", WorkContext = "file=voices.xlsx" } });
        Assert.Contains("\"Ask in bulk\" screen is open", prompt);
        Assert.Contains("file=voices.xlsx", prompt);
        Assert.Contains("propose_questions", ChatService.BuildSystemPrompt());
        Assert.Contains("propose_questions", ChatToolNames.ProposalTools);
    }
}
