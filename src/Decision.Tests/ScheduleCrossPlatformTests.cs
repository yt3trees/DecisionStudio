using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Decision.Core.Engine;
using Decision.Core.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Decision.Tests;

public sealed class ScheduleCrossPlatformTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("schedule-xplat-tests").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DecisionStudio.slnx"))) dir = dir.Parent;
        dir ??= new DirectoryInfo(Directory.GetCurrentDirectory());
        while (!File.Exists(Path.Combine(dir.FullName, "DecisionStudio.slnx"))) dir = dir.Parent!;
        return Path.Combine(dir.FullName, "src", "Decision.Web", "wwwroot");
    }

    private static Dictionary<string, XElement> ParsePlistDict(string xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore };
        using var sr = new StringReader(xml);
        using var xr = XmlReader.Create(sr, settings);
        var doc = XDocument.Load(xr);
        Assert.Equal("plist", doc.Root?.Name.LocalName);
        var dict = doc.Root!.Element("dict")!;
        var map = new Dictionary<string, XElement>(StringComparer.Ordinal);
        var children = dict.Elements().ToList();
        for (var i = 0; i + 1 < children.Count; i++)
        {
            if (children[i].Name == "key")
            {
                map[children[i].Value] = children[i + 1];
                i++;
            }
        }
        return map;
    }

    [Fact]
    public void LaunchdLabel_IsAsciiSafeAndAvoidsSlashDashCollisions()
    {
        var labelA = ScheduleTemplateBuilder.LaunchdLabel("a/b-c");
        var labelB = ScheduleTemplateBuilder.LaunchdLabel("a-b/c");
        Assert.NotEqual(labelA, labelB);
        Assert.Matches("^[a-z0-9._-]+$", labelA);
        Assert.Matches("^[a-z0-9._-]+$", labelB);

        var labelJp = ScheduleTemplateBuilder.LaunchdLabel("ops/請求書 & O'Brien");
        Assert.StartsWith("com.decisionstudio.pipeline.", labelJp);
        Assert.Matches("^[a-z0-9._-]+$", labelJp);
    }

    [Fact]
    public void BuildLaunchdPlist_IntervalMode_EscapesSpecialCharsAndValidatesXml()
    {
        var schedule = new PipelineScheduleConfig
        {
            Enabled = true,
            IntervalMinutes = 37,
            Mode = "live",
            AllowAutoScripts = true
        };
        // The key itself must stay a valid pipeline path segment on every OS
        // (no <, > or ", which Windows forbids in file names); & and ' still
        // exercise XML escaping, as do the directory arguments below.
        var plist = ScheduleTemplateBuilder.BuildLaunchdPlist(
            "-ops/作業 & O'Brien's Job",
            schedule,
            "/Users/you/my profiles & data",
            "/Users/you/pipelines <prod>",
            "/Users/you/work dir",
            cliExe: "/Applications/Decision Studio.app/Contents/MacOS/Decision.Cli",
            cliProject: null,
            standardOutPath: "/tmp/out.log",
            standardErrorPath: "/tmp/err.log");

        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", plist, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<!DOCTYPE plist", plist);
        var dict = ParsePlistDict(plist);
        Assert.Equal((37 * 60).ToString(), dict["StartInterval"].Value);
        Assert.False(dict.ContainsKey("StartCalendarInterval"));
        Assert.Equal("/Users/you/work dir", dict["WorkingDirectory"].Value);
        Assert.Equal("/tmp/out.log", dict["StandardOutPath"].Value);
        Assert.Equal("/tmp/err.log", dict["StandardErrorPath"].Value);

        var args = dict["ProgramArguments"].Elements("string").Select(e => e.Value).ToList();
        Assert.Equal("/Applications/Decision Studio.app/Contents/MacOS/Decision.Cli", args[0]);
        Assert.Contains("pipeline-run", args);
        Assert.Contains("--profile", args);
        Assert.Contains("-ops/作業 & O'Brien's Job", args);
        Assert.Contains("--mode", args);
        Assert.Contains("live", args);
        Assert.Contains("--exact-key", args);
        Assert.Contains("--allow-scripts", args);
        Assert.Contains("/Users/you/my profiles & data", args);
        Assert.Contains("/Users/you/pipelines <prod>", args);
        Assert.DoesNotContain("Register-ScheduledTask", plist);
        Assert.DoesNotContain("Decision.Cli.exe", plist);

        var envChildren = dict["EnvironmentVariables"].Elements().ToList();
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < envChildren.Count; i += 2)
        {
            if (envChildren[i].Name == "key") env[envChildren[i].Value] = envChildren[i + 1].Value;
        }
        Assert.Contains("/opt/homebrew/bin", env["PATH"]);
        Assert.Contains("/usr/local/bin", env["PATH"]);
        Assert.Contains("/usr/bin", env["PATH"]);
        Assert.EndsWith("UTF-8", env["LANG"], StringComparison.Ordinal);
    }

    [Fact]
    public void BuildLaunchdPlist_CalendarMode_EmitsStartCalendarInterval()
    {
        var schedule = new PipelineScheduleConfig { Mode = "mock", IntervalMinutes = 60, AllowAutoScripts = false };
        var plist = ScheduleTemplateBuilder.BuildLaunchdPlist(
            "Sample/daily-report",
            schedule,
            "/profiles",
            "/pipelines",
            "/work",
            cliExe: null,
            cliProject: "/src/Decision.Cli",
            calendarSchedule: new LaunchdCalendarSchedule(Hour: 9, Minute: 30, Weekday: 1));

        var dict = ParsePlistDict(plist);
        Assert.False(dict.ContainsKey("StartInterval"));
        var cal = dict["StartCalendarInterval"].Elements().ToList();
        Assert.Contains(cal, e => e.Name == "key" && e.Value == "Weekday");
        Assert.Contains(cal, e => e.Name == "integer" && e.Value == "1");
        Assert.Contains(cal, e => e.Name == "key" && e.Value == "Hour");
        Assert.Contains(cal, e => e.Name == "integer" && e.Value == "9");
        Assert.Contains(cal, e => e.Name == "key" && e.Value == "Minute");
        Assert.Contains(cal, e => e.Name == "integer" && e.Value == "30");

        var args = dict["ProgramArguments"].Elements("string").Select(e => e.Value).ToList();
        Assert.Equal("dotnet", args[0]);
        Assert.Equal("run", args[1]);
        Assert.Equal("--project", args[2]);
        Assert.Equal("/src/Decision.Cli", args[3]);
        Assert.Equal("--", args[4]);
        Assert.DoesNotContain("--allow-scripts", args);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(10081)]
    public void BuildLaunchdPlist_InvalidInterval_Throws(int minutes)
    {
        var schedule = new PipelineScheduleConfig { IntervalMinutes = minutes, Mode = "mock" };
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ScheduleTemplateBuilder.BuildLaunchdPlist("ops/job", schedule, "/p", "/q", "/w", "/cli", null));
    }

    [Fact]
    public void BuildPosixRunCommand_UsesSingleQuotesAndPosixOutputPath()
    {
        var cmd = ScheduleTemplateBuilder.BuildPosixRunCommand(
            "-ops/O'Brien's job",
            "live",
            allowAutoScripts: true,
            exactKey: true,
            profilesDir: "/Users/me/my 'profiles'",
            pipelinesDir: "/Users/me/pipelines",
            cliExe: "/opt/Decision.Cli",
            cliProject: null,
            outputPath: ScheduleTemplateBuilder.BuildPosixDefaultOutputPath("ops/job"));

        Assert.StartsWith("'/opt/Decision.Cli' pipeline-run --profile '-ops/O'\\''Brien'\\''s job'", cmd);
        Assert.Contains("--mode live --exact-key", cmd);
        Assert.Contains("--profiles '/Users/me/my '\\''profiles'\\'''", cmd);
        Assert.Contains("--allow-scripts", cmd);
        Assert.Contains("--output './out/ops/job.xlsx'", cmd);
        Assert.DoesNotContain(@".\out\", cmd);
        Assert.DoesNotContain("Register-ScheduledTask", cmd);
        Assert.DoesNotContain("Decision.Cli.exe", cmd);
    }

    [Fact]
    public void BuildCronLine_HandlesExpressibleAndNonExpressibleIntervals()
    {
        Assert.Equal("0 9 * * * run", ScheduleTemplateBuilder.BuildCronLine("run", null));
        Assert.Equal("* * * * * run", ScheduleTemplateBuilder.BuildCronLine("run", 1));
        Assert.Equal("*/15 * * * * run", ScheduleTemplateBuilder.BuildCronLine("run", 15));
        Assert.Equal("0 * * * * run", ScheduleTemplateBuilder.BuildCronLine("run", 60));
        Assert.Equal("0 */6 * * * run", ScheduleTemplateBuilder.BuildCronLine("run", 360));
        Assert.Equal("0 9 * * * run", ScheduleTemplateBuilder.BuildCronLine("run", 1440));
        Assert.Equal("0 9 * * 1 run", ScheduleTemplateBuilder.BuildCronLine("run", 10080));
        Assert.Null(ScheduleTemplateBuilder.BuildCronLine("run", 45));
        Assert.Null(ScheduleTemplateBuilder.BuildCronLine("run", 90));
    }

    private static string DotnetExe()
    {
        if (Environment.ProcessPath is { } proc && Path.GetFileNameWithoutExtension(proc).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return proc;
        }
        return "dotnet";
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(params string[] args)
    {
        var start = new ProcessStartInfo(DotnetExe())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Decision.Cli.dll"));
        foreach (var arg in args) start.ArgumentList.Add(arg);

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(cts.Token);
        return (process.ExitCode, await stdout, await stderr);
    }

    [Fact]
    public async Task CliPipelineSchedule_RespectsOsDefaultAndExplicitFormats()
    {
        var profiles = Path.Combine(_tempDir, "profiles");
        var pipelines = Path.Combine(_tempDir, "pipelines");
        Directory.CreateDirectory(profiles);
        Directory.CreateDirectory(pipelines);

        var (defaultExit, defaultOut, defaultErr) = await RunCliAsync(
            "pipeline-schedule", "ops/daily-check", "--profiles", profiles, "--pipelines", pipelines);
        Assert.True(defaultExit == 0, defaultErr);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Contains("launchctl bootstrap", defaultOut);
            Assert.Contains("StartCalendarInterval", defaultOut);
            Assert.Contains("./out/ops/daily-check.xlsx", defaultOut);
            Assert.DoesNotContain("Register-ScheduledTask", defaultOut);
            Assert.DoesNotContain(@".\out\", defaultOut);
        }

        var (launchdExit, launchdOut, launchdErr) = await RunCliAsync(
            "pipeline-schedule", "ops/daily-check", "--format", "launchd", "--interval-minutes", "15",
            "--mode", "live", "--allow-scripts", "--profiles", profiles, "--pipelines", pipelines);
        Assert.True(launchdExit == 0, launchdErr);
        var xmlStart = launchdOut.IndexOf("<?xml", StringComparison.Ordinal);
        Assert.True(xmlStart >= 0, launchdOut);
        var dict = ParsePlistDict(launchdOut[xmlStart..]);
        Assert.Equal("900", dict["StartInterval"].Value);
        Assert.Contains("*/15 * * * *", launchdOut);

        var (posixExit, posixOut, posixErr) = await RunCliAsync(
            "pipeline-schedule", "ops/daily-check", "--format", "posix", "--profiles", profiles, "--pipelines", pipelines);
        Assert.True(posixExit == 0, posixErr);
        Assert.Contains("--output './out/ops/daily-check.xlsx'", posixOut);
        Assert.DoesNotContain("Register-ScheduledTask", posixOut);

        var (winExit, winOut, winErr) = await RunCliAsync(
            "pipeline-schedule", "ops/daily-check", "--format", "windows", "--interval-minutes", "15",
            "--profiles", profiles, "--pipelines", pipelines);
        Assert.True(winExit == 0, winErr);
        Assert.Contains("Register-ScheduledTask", winOut);

        var (badExit, _, badErr) = await RunCliAsync(
            "pipeline-schedule", "ops/daily-check", "--format", "bogus", "--profiles", profiles, "--pipelines", pipelines);
        Assert.Equal(2, badExit);
        Assert.Contains("--format", badErr);
    }

    [Fact]
    public async Task WebApi_LaunchdPlistEndpointAndMetaPlatform_WorkCorrectly()
    {
        var profilesDir = Path.Combine(_tempDir, "web-profiles");
        var pipelinesDir = Path.Combine(_tempDir, "web-pipelines");
        Directory.CreateDirectory(profilesDir);
        Directory.CreateDirectory(pipelinesDir);

        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
                builder.UseSetting("ProfilesDir", profilesDir)
                    .UseSetting("PipelinesDir", pipelinesDir)
                    .UseSetting("HistoryFile", Path.Combine(_tempDir, "history.jsonl"))
                    .UseSetting("SettingsFile", Path.Combine(_tempDir, "settings.json")));
        using var client = factory.CreateClient();

        // /api/meta reports platform and POSIX cliCommand on non-Windows.
        using (var metaRes = await client.GetAsync("/api/meta"))
        {
            Assert.Equal(HttpStatusCode.OK, metaRes.StatusCode);
            var meta = await metaRes.Content.ReadFromJsonAsync<JsonElement>();
            var expectedPlatform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
            Assert.Equal(expectedPlatform, meta.GetProperty("platform").GetString());
            if (!OperatingSystem.IsWindows())
            {
                Assert.DoesNotContain(@"src\Decision.Cli", meta.GetProperty("cliCommand").GetString());
            }
        }

        // Unknown pipeline returns 404.
        using (var missingRes = await client.GetAsync("/api/pipelines/schedule/launchd-plist/ops%2Fmissing"))
        {
            Assert.Equal(HttpStatusCode.NotFound, missingRes.StatusCode);
        }

        // Invalid traversal key returns 400.
        using (var invalidKeyRes = await client.GetAsync("/api/pipelines/schedule/launchd-plist/..%2Fsecret"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalidKeyRes.StatusCode);
        }

        // Save a pipeline with schedule.
        var pipeline = new PipelineDefinition
        {
            Id = "nightly-check",
            Name = "Nightly & Check",
            ProfileKey = "ops/check",
            Schedule = new PipelineScheduleConfig
            {
                Enabled = true,
                IntervalMinutes = 30,
                Mode = "live",
                AllowAutoScripts = true
            }
        };
        using (var saveRes = await client.PutAsJsonAsync("/api/pipelines/ops%2Fnightly-check", pipeline))
        {
            Assert.Equal(HttpStatusCode.OK, saveRes.StatusCode);
        }

        // Invalid interval returns 400.
        using (var badIntervalRes = await client.GetAsync("/api/pipelines/schedule/launchd-plist/ops%2Fnightly-check?intervalMinutes=0"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badIntervalRes.StatusCode);
        }

        // Plist download returns UTF-8 XML with .plist filename.
        using (var plistRes = await client.GetAsync("/api/pipelines/schedule/launchd-plist/ops%2Fnightly-check"))
        {
            Assert.Equal(HttpStatusCode.OK, plistRes.StatusCode);
            Assert.Equal("application/xml", plistRes.Content.Headers.ContentType?.MediaType);
            Assert.Equal("utf-8", plistRes.Content.Headers.ContentType?.CharSet, ignoreCase: true);
            var fileName = plistRes.Content.Headers.ContentDisposition?.FileNameStar
                ?? plistRes.Content.Headers.ContentDisposition?.FileName;
            Assert.NotNull(fileName);
            Assert.EndsWith(".plist", fileName!.Trim('"'));
            var xml = await plistRes.Content.ReadAsStringAsync();
            var dict = ParsePlistDict(xml);
            Assert.Equal("1800", dict["StartInterval"].Value);
            var args = dict["ProgramArguments"].Elements("string").Select(e => e.Value).ToList();
            Assert.Contains("ops/nightly-check", args);
            Assert.Contains("--exact-key", args);
            Assert.Contains("--allow-scripts", args);
        }

        // JSON preview returns plist, launchctl instructions, POSIX command, and cronLine.
        using (var jsonRes = await client.GetAsync("/api/pipelines/schedule/launchd-plist/ops%2Fnightly-check?intervalMinutes=15&mode=mock&allowAutoScripts=false&format=json"))
        {
            Assert.Equal(HttpStatusCode.OK, jsonRes.StatusCode);
            var json = await jsonRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Contains("launchctl bootstrap", json.GetProperty("launchctl").GetString());
            Assert.Contains("./out/ops/nightly-check.xlsx", json.GetProperty("posixCommand").GetString());
            Assert.StartsWith("*/15 * * * *", json.GetProperty("cronLine").GetString());
            var dict = ParsePlistDict(json.GetProperty("plist").GetString()!);
            Assert.Equal("900", dict["StartInterval"].Value);
        }
    }

    [Fact]
    public void Frontend_ScheduleModal_HidesWindowsOnlyControlsOnNonWindows_AndHasMatchingI18n()
    {
        var www = WwwRoot();
        var html = File.ReadAllText(Path.Combine(www, "index.html"));
        var pipeJs = File.ReadAllText(Path.Combine(www, "pipeline.js"));
        var i18nJs = File.ReadAllText(Path.Combine(www, "i18n.js"));

        Assert.Contains("id=\"pipeOsSchedHeading\"", html);
        Assert.Contains("id=\"pipeWinActions\"", html);
        Assert.Contains("id=\"pipeWinAdvanced\"", html);
        Assert.Contains("id=\"pipePosixSched\"", html);
        Assert.Contains("id=\"pipeLaunchdPlist\"", html);
        Assert.Contains("onclick=\"downloadLaunchdPlist()\"", html);

        Assert.Contains("function isPosixScheduleMode()", pipeJs);
        Assert.Contains("winTask?.state === 'unsupported'", pipeJs);
        Assert.Contains("downloadLaunchdPlist,", pipeJs);
        Assert.Contains("/api/pipelines/schedule/launchd-plist/", pipeJs);
        Assert.Contains("'./out/' + key + '.xlsx'", pipeJs);

        var newKeys = new[]
        {
            "pipe.cliSchedHeadingPosix",
            "pipe.win_unsupported_detail",
            "pipe.launchdCaption",
            "pipe.launchdDownload",
            "pipe.launchdCopy",
            "pipe.launchctlCopy",
            "pipe.launchdHint",
            "pipe.launchdPreview",
            "pipe.launchdSaveFirst",
            "pipe.launchdLoadFailed",
            "pipe.cronHint",
            "pipe.cronUnsupported",
            "pipe.schedRunPosix"
        };

        var jaStart = i18nJs.IndexOf("ja: {", StringComparison.Ordinal);
        Assert.True(jaStart > 0);
        var enSection = i18nJs[..jaStart];
        var jaSection = i18nJs[jaStart..];

        foreach (var key in newKeys)
        {
            var pattern = $"'{Regex.Escape(key)}':\\s*'([^']*)'";
            var enMatch = Regex.Match(enSection, pattern);
            var jaMatch = Regex.Match(jaSection, pattern);
            Assert.True(enMatch.Success, $"Missing en i18n key: {key}");
            Assert.True(jaMatch.Success, $"Missing ja i18n key: {key}");
            Assert.DoesNotMatch(@"[\u3040-\u30ff\u4e00-\u9faf]", enMatch.Groups[1].Value);

            var enPlaceholders = Regex.Matches(enMatch.Groups[1].Value, @"\{\w+\}").Select(m => m.Value).Order();
            var jaPlaceholders = Regex.Matches(jaMatch.Groups[1].Value, @"\{\w+\}").Select(m => m.Value).Order();
            Assert.Equal(enPlaceholders, jaPlaceholders);
        }
    }
}
