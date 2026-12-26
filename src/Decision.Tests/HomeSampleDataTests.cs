using Decision.Core.Work;
using Xunit;

namespace Decision.Tests;

/// <summary>The large sample lists Home offers must stay readable by "Ask in bulk" and fit to show.</summary>
public sealed class HomeSampleDataTests
{
    private static string Find(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, relative);
            if (File.Exists(path)) return path;
        }

        throw new FileNotFoundException(relative);
    }

    [Theory]
    [InlineData("samples/customer-voice/inbox/customer-voices.csv", 1000, "番号,日付,店舗,お客様名,年代,本文")]
    [InlineData("samples/inquiries/inbox/inquiries.csv", 600, "受付番号,日時,お客様名,メール,件名,本文")]
    public void SampleList_HasItsRows_WithFewRepeatedSentences(string file, int rows, string columns)
    {
        var table = TableReader.Read([Find(file)], null, null, 5000);

        Assert.Equal(rows, table.Rows.Count);
        Assert.Equal(columns.Split(','), table.Columns);
        var sentences = table.Rows
            .SelectMany(r => ((string)r["本文"]!).Split(['。', '?', '？', '!'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();
        var repeated = sentences.Count - sentences.Distinct().Count();
        Assert.True(repeated <= sentences.Count / 100, $"{repeated} of {sentences.Count} sentences are repeats");
        if (table.Columns.Contains("メール"))
        {
            Assert.All(table.Rows, r => Assert.Matches(@"@(mail\.)?example\.(com|net|org|jp|co\.jp)$", (string)r["メール"]!));
        }
    }
}
