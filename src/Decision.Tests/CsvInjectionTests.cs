using System.Net;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Decision.Tests;

/// <summary>CSV downloads must not let a cell run as an Excel formula (CSV injection), while plain numbers stay numbers.</summary>
public sealed class CsvInjectionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "decision-csv-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Theory]
    [InlineData("=HYPERLINK(\"http://x\",\"click\")", "\"'=HYPERLINK(\"\"http://x\"\",\"\"click\"\")\"")]
    [InlineData("+cmd|' /C calc'!A0", "\"'+cmd|' /C calc'!A0\"")]
    [InlineData("-2+3", "\"'-2+3\"")]
    [InlineData("@SUM(A1:A2)", "\"'@SUM(A1:A2)\"")]
    [InlineData("\t=1", "\"'\t=1\"")]
    [InlineData("\r=1", "\"'\r=1\"")]
    [InlineData("-5", "\"-5\"")]
    [InlineData("+3.2", "\"+3.2\"")]
    [InlineData("-1.5e3", "\"-1.5e3\"")]
    [InlineData("-.5", "\"-.5\"")]
    [InlineData("a=b", "\"a=b\"")]
    [InlineData("請求書", "\"請求書\"")]
    [InlineData("", "\"\"")]
    public void Escape_GuardsFormulasButKeepsPlainNumbers(string input, string expected)
    {
        Assert.Equal(expected, CsvCell.Escape(input));
    }

    [Fact]
    public void Escape_FormatsNonStringsInvariantly()
    {
        Assert.Equal("\"\"", CsvCell.Escape(null));
        Assert.Equal("\"-3\"", CsvCell.Escape(-3));
        Assert.Equal("\"-0.25\"", CsvCell.Escape(-0.25));
    }

    [Fact]
    public async Task RunCsvDownload_GuardsFormulaCellsFromInputAndLlmOutput()
    {
        var profilesDir = Path.Combine(_root, "profiles");
        Directory.CreateDirectory(profilesDir);
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("ProfilesDir", profilesDir)
                .UseSetting("HistoryFile", Path.Combine(_root, "history.jsonl"))
                .UseSetting("SettingsFile", Path.Combine(_root, "settings.json")));
        using var client = factory.CreateClient();

        var run = new PipelineRunResult
        {
            RunId = "csv-run",
            PipelineKey = "flow",
            Columns = ["comment", "amount"],
            Records =
            [
                new PipelineRecordResult
                {
                    Index = 1,
                    Source = "=1+1.txt",
                    Status = "ok",
                    Fields = new(StringComparer.OrdinalIgnoreCase) { ["comment"] = "=HYPERLINK(\"http://evil\",\"x\")", ["amount"] = "-5" },
                    Note = "@note"
                }
            ]
        };
        factory.Services.GetRequiredService<PipelineRunStore>().SaveRun(run);

        using var res = await client.GetAsync("/api/pipeline-runs/csv-run/export?format=csv");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var text = await res.Content.ReadAsStringAsync();
        Assert.Contains("\"'=HYPERLINK(\"\"http://evil\"\",\"\"x\"\")\"", text);
        Assert.Contains("\"'=1+1.txt\"", text);
        Assert.Contains("\"'@note\"", text);
        Assert.Contains(",\"-5\",", text);
        Assert.DoesNotContain(",\"=", text);
    }
}
