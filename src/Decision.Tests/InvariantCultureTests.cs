using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Decision.Core.Engine;
using Decision.Core.Guard;
using Decision.Core.Models;
using Decision.Core.Portable;
using Decision.Core.Storage;
using Decision.Core.Work;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Decision.Tests;

public sealed class InvariantCultureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ds-culture-{Guid.NewGuid():N}");

    public InvariantCultureTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private static T WithCulture<T>(CultureInfo culture, Func<T> action)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            return action();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static void WithCulture(CultureInfo culture, Action action) =>
        WithCulture(culture, () => { action(); return 0; });

    private static CultureInfo CommaDecimalCulture() => CultureInfo.GetCultureInfo("de-DE");

    private static CultureInfo JapaneseImperialCulture()
    {
        var culture = (CultureInfo)CultureInfo.GetCultureInfo("ja-JP").Clone();
        culture.DateTimeFormat.Calendar = new JapaneseCalendar();
        return culture;
    }

    private static CultureInfo ThaiBuddhistCulture()
    {
        var culture = (CultureInfo)CultureInfo.GetCultureInfo("th-TH").Clone();
        culture.DateTimeFormat.Calendar = new ThaiBuddhistCalendar();
        return culture;
    }

    private static string ReadSheet1Xml(byte[] xlsxBytes)
    {
        using var ms = new MemoryStream(xlsxBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var entry = zip.GetEntry("xl/worksheets/sheet1.xml");
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private sealed class RequestCultureStartupFilter(CultureInfo culture) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (_, nextMiddleware) =>
            {
                var previous = CultureInfo.CurrentCulture;
                try
                {
                    CultureInfo.CurrentCulture = culture;
                    await nextMiddleware();
                }
                finally
                {
                    CultureInfo.CurrentCulture = previous;
                }
            });
            next(app);
        };
    }

    private static readonly Regex TimestampIdRegex = new("^[0-9]{8}-[0-9]{6}-[0-9a-f]{6}$", RegexOptions.Compiled);

    [Fact]
    public void SimpleXlsxExporter_ExportTable_UsesDotDecimalsUnderCommaCulture()
    {
        var bytes = WithCulture(CommaDecimalCulture(), () =>
            SimpleXlsxExporter.ExportTable(
                "Results",
                ["Name", "Amount", "Ratio"],
                [["alpha", 12.345, 0.875m]]));

        var xml = ReadSheet1Xml(bytes);
        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        var cols = doc.Descendants(ns + "col").ToList();
        Assert.NotEmpty(cols);
        foreach (var col in cols)
        {
            var width = col.Attribute("width")?.Value;
            Assert.NotNull(width);
            Assert.DoesNotContain(',', width);
            Assert.True(double.TryParse(width, NumberStyles.Float, CultureInfo.InvariantCulture, out _),
                $"Invalid OOXML column width: '{width}'");
        }

        var numericValues = doc.Descendants(ns + "c")
            .Where(c => c.Attribute("t")?.Value == "n")
            .Select(c => c.Element(ns + "v")?.Value)
            .ToList();
        Assert.Contains("12.345", numericValues);
        Assert.Contains("0.875", numericValues);
        Assert.DoesNotContain(numericValues, v => v is not null && v.Contains(','));
    }

    [Fact]
    public void SimpleXlsxExporter_ExportPipelineRun_FormatsAnswersAndWidthsInvariantlyUnderCommaCulture()
    {
        var run = new PipelineRunResult
        {
            RunId = "run-culture",
            PipelineKey = "p",
            Columns = ["title"],
            QuestionColumns =
            [
                new PipelineQuestionColumn { Name = "flag", Kind = "boolean" },
                new PipelineQuestionColumn { Name = "risk", Kind = "score" },
                new PipelineQuestionColumn { Name = "other", Kind = "custom" }
            ],
            Records =
            [
                new PipelineRecordResult
                {
                    Index = 1,
                    RecordId = "r1",
                    Source = "a.txt",
                    Status = "ok",
                    Fields = new(StringComparer.OrdinalIgnoreCase) { ["title"] = "Sample item" },
                    Execution = new DecisionExecutionResult
                    {
                        Route = "accept",
                        RouteLabel = "Accept",
                        PrimaryProbability = 0.755,
                        LatencyMs = 42,
                        Answers =
                        [
                            new DecisionAnswerDto { Name = "flag", Kind = "boolean", Probability = 0.755 },
                            new DecisionAnswerDto { Name = "risk", Kind = "score", Level = "high", Score = 0.85 },
                            new DecisionAnswerDto { Name = "other", Kind = "custom", Probability = 0.42 }
                        ]
                    }
                }
            ]
        };

        var bytes = WithCulture(CommaDecimalCulture(), () => SimpleXlsxExporter.ExportPipelineRun(run));
        var xml = ReadSheet1Xml(bytes);
        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        foreach (var width in doc.Descendants(ns + "col").Select(c => c.Attribute("width")?.Value))
        {
            Assert.NotNull(width);
            Assert.DoesNotContain(',', width);
            Assert.Matches("^[0-9]+\\.[0-9]$", width);
        }

        var texts = doc.Descendants(ns + "t").Select(t => t.Value).ToList();
        Assert.Contains("75.5%", texts);
        Assert.Contains("high (0.85)", texts);
        Assert.Contains("0.42", texts);
        Assert.DoesNotContain("75,5%", texts);
        Assert.DoesNotContain("high (0,85)", texts);

        var numericValues = doc.Descendants(ns + "c")
            .Where(c => c.Attribute("t")?.Value == "n")
            .Select(c => c.Element(ns + "v")?.Value)
            .ToList();
        Assert.Contains("0.755", numericValues);
    }

    [Fact]
    public async Task RunCsvExport_FormatsBooleanAndScoreInvariantlyUnderCommaCulture()
    {
        var profilesDir = Path.Combine(_root, "csv-profiles");
        Directory.CreateDirectory(profilesDir);
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("ProfilesDir", profilesDir)
                .UseSetting("HistoryFile", Path.Combine(_root, "csv-history.jsonl"))
                .UseSetting("SettingsFile", Path.Combine(_root, "csv-settings.json"))
                .ConfigureServices(s => s.AddSingleton<IStartupFilter>(new RequestCultureStartupFilter(CommaDecimalCulture()))));
        using var client = factory.CreateClient();

        var run = new PipelineRunResult
        {
            RunId = "csv-culture-run",
            PipelineKey = "flow",
            Columns = ["title"],
            QuestionColumns =
            [
                new PipelineQuestionColumn { Name = "flag", Kind = "boolean" },
                new PipelineQuestionColumn { Name = "risk", Kind = "score" }
            ],
            Records =
            [
                new PipelineRecordResult
                {
                    Index = 1,
                    Source = "a.txt",
                    Status = "ok",
                    Fields = new(StringComparer.OrdinalIgnoreCase) { ["title"] = "Item" },
                    Execution = new DecisionExecutionResult
                    {
                        Route = "accept",
                        RouteLabel = "Accept",
                        PrimaryProbability = 0.755,
                        LatencyMs = 15,
                        Answers =
                        [
                            new DecisionAnswerDto { Name = "flag", Kind = "boolean", Probability = 0.755 },
                            new DecisionAnswerDto { Name = "risk", Kind = "score", Level = "high", Score = 0.85 }
                        ]
                    }
                }
            ]
        };
        factory.Services.GetRequiredService<PipelineRunStore>().SaveRun(run);

        using var res = await client.GetAsync("/api/pipeline-runs/csv-culture-run/export?format=csv");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var csv = await res.Content.ReadAsStringAsync();

        Assert.Contains("\"75.5%\"", csv);
        Assert.Contains("\"high (0.85)\"", csv);
        Assert.Contains(",0.7550,", csv);
        Assert.DoesNotContain("75,5%", csv);
        Assert.DoesNotContain("0,85", csv);
    }

    [Fact]
    public void DecisionExecutionService_EvaluateTestCase_UsesDotDecimalsUnderCommaCulture()
    {
        WithCulture(CommaDecimalCulture(), () =>
        {
            var routeMismatch = DecisionExecutionService.EvaluateTestCase(
                new DecisionTestCase { Id = "t1", ExpectedRoute = "accept" },
                new DecisionExecutionResult { Route = "reject", PrimaryProbability = 0.42 });
            Assert.Contains("p=0.42", routeMismatch.Message);

            var belowMin = DecisionExecutionService.EvaluateTestCase(
                new DecisionTestCase { Id = "t2", ExpectedRoute = "accept", MinProbability = 0.70 },
                new DecisionExecutionResult { Route = "accept", PrimaryProbability = 0.42 });
            Assert.Contains("0.42 < min 0.70", belowMin.Message);

            var aboveMax = DecisionExecutionService.EvaluateTestCase(
                new DecisionTestCase { Id = "t3", ExpectedRoute = "accept", MaxProbability = 0.80 },
                new DecisionExecutionResult { Route = "accept", PrimaryProbability = 0.95 });
            Assert.Contains("0.95 > max 0.80", aboveMax.Message);

            var boundaryWarn = DecisionExecutionService.EvaluateTestCase(
                new DecisionTestCase { Id = "t4", ExpectedRoute = "accept" },
                new DecisionExecutionResult { Route = "accept", PrimaryProbability = 0.51, Threshold = 0.50, WarnThreshold = 0.30 });
            Assert.Equal("warn", boundaryWarn.Status);
            Assert.Contains("p=0.51", boundaryWarn.Message);
            Assert.Contains("±0.05", boundaryWarn.Message);

            var pass = DecisionExecutionService.EvaluateTestCase(
                new DecisionTestCase { Id = "t5", ExpectedRoute = "accept" },
                new DecisionExecutionResult { Route = "accept", PrimaryProbability = 0.85, Threshold = 0.50, WarnThreshold = 0.30 });
            Assert.Equal("pass", pass.Status);
            Assert.Contains("p=0.85", pass.Message);
        });
    }

    [Theory]
    [MemberData(nameof(NonGregorianCultures))]
    public void WorkFolder_NewId_UsesGregorianDigitsUnderNonGregorianCalendar(CultureInfo culture)
    {
        var expectedPrefix = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-";
        var work = new WorkFolder(() => Path.Combine(_root, "work-" + culture.Name));

        WithCulture(culture, () =>
        {
            var id = WorkFolder.NewId();
            Assert.Matches(TimestampIdRegex, id);
            Assert.StartsWith(expectedPrefix, id, StringComparison.Ordinal);
            Assert.EndsWith(id, work.PathOf(id), StringComparison.Ordinal);
        });
    }

    [Theory]
    [MemberData(nameof(NonGregorianCultures))]
    public void PipelineRunStore_SaveRun_GeneratesGregorianRunIdUnderNonGregorianCalendar(CultureInfo culture)
    {
        var expectedPrefix = DateTimeOffset.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-";
        var store = new PipelineRunStore(Path.Combine(_root, "runs-" + culture.Name));
        var run = new PipelineRunResult { PipelineKey = "p" };

        WithCulture(culture, () => store.SaveRun(run));

        Assert.Matches(TimestampIdRegex, run.RunId);
        Assert.StartsWith(expectedPrefix, run.RunId, StringComparison.Ordinal);
        Assert.NotNull(store.GetRun(run.RunId));
    }

    [Theory]
    [MemberData(nameof(NonGregorianCultures))]
    public async Task GuardEndpoints_Log_ParsesAndFormatsGregorianDateUnderNonGregorianCalendar(CultureInfo culture)
    {
        var guardRoot = Path.Combine(_root, "guard-" + culture.Name);
        var profilesDir = Path.Combine(guardRoot, "profiles");
        Directory.CreateDirectory(profilesDir);
        var settingsPath = Path.Combine(guardRoot, "settings.json");
        var historyFile = Path.Combine(guardRoot, "history.jsonl");
        var logDir = Path.Combine(guardRoot, "guard");
        new UserSettingsStore(settingsPath).Update(s => s.Guard = new GuardSettings { LogDir = logDir });

        var log = new GuardLog(() => logDir);
        var targetDate = DateOnly.FromDateTime(DateTime.Now).AddDays(-2);
        var targetDateText = targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        log.Add(new GuardLogEntry
        {
            Time = new DateTimeOffset(targetDate.ToDateTime(new TimeOnly(10, 30)), TimeSpan.Zero),
            Command = "echo ok",
            Decision = "pass"
        });

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("ProfilesDir", profilesDir)
                .UseSetting("HistoryFile", historyFile)
                .UseSetting("SettingsFile", settingsPath)
                .ConfigureServices(s => s.AddSingleton<IStartupFilter>(new RequestCultureStartupFilter(culture))));
        using var client = factory.CreateClient();

        using var res = await client.GetAsync($"/api/guard/log?date={targetDateText}");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());

        Assert.Equal(targetDateText, json.RootElement.GetProperty("date").GetString());
        var days = json.RootElement.GetProperty("days").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains(targetDateText, days);
        Assert.Equal(1, json.RootElement.GetProperty("entries").GetArrayLength());
    }

    [Theory]
    [MemberData(nameof(NonGregorianCultures))]
    public void PortableTemplates_Readme_FormatsExportedAtInGregorian(CultureInfo culture)
    {
        var exportedAt = new DateTimeOffset(2026, 4, 15, 9, 8, 7, TimeSpan.FromHours(9));
        var plan = new PortableExportPlan { PipelineKey = "p", PipelineName = "P" };
        var manifest = new PortableManifest { PipelineId = "p", ExportedAt = exportedAt };

        var readme = WithCulture(culture, () => PortableTemplates.Readme(plan, manifest));
        Assert.Contains("出力日時: 2026-04-15 09:08:07", readme);
    }

    public static TheoryData<CultureInfo> NonGregorianCultures() =>
    [
        JapaneseImperialCulture(),
        ThaiBuddhistCulture()
    ];
}
