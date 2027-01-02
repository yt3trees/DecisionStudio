using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Decision.Core.Ask;
using Decision.Core.Connectors;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Portable;
using Decision.Core.Storage;
using Decision.Core.Work;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Decision.Tests;

public sealed class MacBugFixRegressionTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ds-macfix-{Guid.NewGuid():N}");

    public MacBugFixRegressionTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DecisionStudio.slnx"))) dir = dir.Parent;
        dir ??= new DirectoryInfo(Directory.GetCurrentDirectory());
        while (!File.Exists(Path.Combine(dir.FullName, "DecisionStudio.slnx"))) dir = dir.Parent!;
        return dir.FullName;
    }

    private PipelineExecutionService CreatePipelineService(string dataRoot)
    {
        var profiles = new DecisionProfileStore(Path.Combine(dataRoot, "profiles"));
        var pipelines = new PipelineStore(Path.Combine(dataRoot, "pipelines"));
        var runs = new PipelineRunStore(Path.Combine(dataRoot, "history", "pipeline-runs"));
        return new PipelineExecutionService(
            profiles,
            new DecisionExecutionService(profiles, new MockDecisionBackend()),
            pipelines,
            runs,
            new ScriptExecutionService());
    }

    [Fact]
    public void CopilotPipelineAiRunner_IsAllowedPath_HandlesMacVarAliasAndRejectsInnerSymlink()
    {
        if (!OperatingSystem.IsMacOS()) return;

        var rawTempRoot = Path.Combine(Path.GetTempPath(), $"ds-copilot-root-{Guid.NewGuid():N}");
        var outsideDir = Path.Combine(Path.GetTempPath(), $"ds-copilot-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rawTempRoot);
        Directory.CreateDirectory(outsideDir);
        try
        {
            var dataFile = Path.Combine(rawTempRoot, "data.txt");
            var outsideFile = Path.Combine(outsideDir, "secret.txt");
            File.WriteAllText(dataFile, "ok");
            File.WriteAllText(outsideFile, "secret");

            var rootWithVar = rawTempRoot.StartsWith("/private/var/", StringComparison.Ordinal)
                ? rawTempRoot["/private".Length..]
                : rawTempRoot;
            var realFile = new FileInfo(dataFile).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? dataFile;
            if (rootWithVar.StartsWith("/var/", StringComparison.Ordinal) && !realFile.StartsWith("/private/var/", StringComparison.Ordinal))
            {
                realFile = "/private" + rootWithVar + "/data.txt";
            }

            Assert.True(CopilotPipelineAiRunner.IsAllowedPath(rootWithVar, realFile, ["**"]));

            var linkPath = Path.Combine(rawTempRoot, "escape-link.txt");
            File.CreateSymbolicLink(linkPath, outsideFile);
            Assert.False(CopilotPipelineAiRunner.IsAllowedPath(rootWithVar, linkPath, ["**"]));
        }
        finally
        {
            try { Directory.Delete(rawTempRoot, recursive: true); } catch { }
            try { Directory.Delete(outsideDir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("Boom\r\nC:\\tmp\\abc\\run.ps1:10 char:1\r\n+ Invoke-Foo", "Boom")]
    [InlineData("Boom\n/tmp/abc/run.ps1:10 char:1\n+ Invoke-Foo", "Boom")]
    [InlineData("Clean error", "Clean error")]
    public void BuiltInError_StripsWindowsAndPosixRunPs1StackTraces(string raw, string expected)
    {
        var method = typeof(PipelineExecutionService).GetMethod("BuiltInError", BindingFlags.Static | BindingFlags.NonPublic)!;
        var actual = (string?)method.Invoke(null, [raw]);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task MacMetadataFiles_AreIgnoredInHomeSamplesAndAskService()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var pipelinesDir = Path.Combine(_tempDir, "pipelines");
        var contractsDir = Path.Combine(_tempDir, "samples", "contracts");
        var inboxDir = Path.Combine(contractsDir, "inbox");
        Directory.CreateDirectory(profilesDir);
        Directory.CreateDirectory(pipelinesDir);
        Directory.CreateDirectory(inboxDir);
        File.WriteAllText(Path.Combine(contractsDir, "checklist.txt"), "1. Is there a termination clause?");
        File.WriteAllText(Path.Combine(inboxDir, ".DS_Store"), "meta");
        File.WriteAllText(Path.Combine(inboxDir, "._contract.txt"), "appledouble");

        // HomeEndpoints excludes contracts sample when inbox contains only macOS metadata files.
        using (var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("ProfilesDir", profilesDir)
            .UseSetting("PipelinesDir", pipelinesDir)
            .UseSetting("HistoryFile", Path.Combine(_tempDir, "history.jsonl"))
            .UseSetting("SettingsFile", Path.Combine(_tempDir, "settings.json"))))
        using (var client = factory.CreateClient())
        {
            var before = await client.GetFromJsonAsync<JsonElement>("/api/home/samples");
            Assert.DoesNotContain(before.GetProperty("available").EnumerateArray(), x => x.GetString() == "samples/contracts/inbox");

            File.WriteAllText(Path.Combine(inboxDir, "real.txt"), "Contract body");
            var after = await client.GetFromJsonAsync<JsonElement>("/api/home/samples");
            Assert.Contains(after.GetProperty("available").EnumerateArray(), x => x.GetString() == "samples/contracts/inbox");
            File.Delete(Path.Combine(inboxDir, "real.txt"));
        }

        // AskService rejects a sample folder containing only macOS metadata files.
        var profileStore = new DecisionProfileStore(profilesDir);
        var pipelineStore = new PipelineStore(pipelinesDir);
        var decisions = new DecisionExecutionService(profileStore, new MockDecisionBackend());
        var ask = new AskService(new WorkFolder(() => Path.Combine(_tempDir, "work")), decisions, new PipelineAiRunner(), pipelineStore, profileStore);

        var ex = await Assert.ThrowsAsync<AskException>(() => ask.CreateAsync(new AskCreateRequest { Sample = "samples/contracts/inbox" }));
        Assert.Equal("badSample", ex.Code);
    }

    [Fact]
    public async Task MacMetadataFiles_AreIgnoredInPortableRunnerAndLoadHandedOverFiles()
    {
        // PortableRunner empty folder check ignores .DS_Store.
        var bundleDir = Path.Combine(_tempDir, "bundle");
        var bundleInput = Path.Combine(bundleDir, "input");
        Directory.CreateDirectory(Path.Combine(bundleDir, "profiles"));
        Directory.CreateDirectory(Path.Combine(bundleDir, "pipelines"));
        Directory.CreateDirectory(bundleInput);
        File.WriteAllText(Path.Combine(bundleInput, ".DS_Store"), "meta");

        var manifest = new PortableManifest { PipelineKey = "p", PipelineId = "p", PipelineName = "P" };
        File.WriteAllText(Path.Combine(bundleDir, PipelinePortableExporter.ManifestFileName), JsonSerializer.Serialize(manifest));
        var bundlePipelines = new PipelineStore(Path.Combine(bundleDir, "pipelines"));
        bundlePipelines.SavePipeline("p", new PipelineDefinition
        {
            Id = "p",
            Name = "P",
            Input = new PipelineInputConfig { SourceType = "folder", FolderPath = "input", SearchPattern = "*" }
        });

        await using (var runner = new PortableRunner(bundleDir, new MockDecisionBackend()))
        {
            var outcome = await runner.RunAsync(new PortableRunOptions { Mode = "mock" });
            Assert.NotNull(outcome.ErrorMessage);
            Assert.Contains("入力フォルダが空です", outcome.ErrorMessage);

            // PortableRunner Excel workbook discovery ignores ._book.xlsx.
            var excelDir = Path.Combine(_tempDir, "excel-drop");
            Directory.CreateDirectory(excelDir);
            File.WriteAllText(Path.Combine(excelDir, "book.xlsx"), "real");
            File.WriteAllText(Path.Combine(excelDir, "._book.xlsx"), "appledouble");

            var excelPipe = new PipelineDefinition
            {
                Id = "x",
                Input = new PipelineInputConfig
                {
                    SourceType = "connector",
                    Connector = new PipelineConnectorConfig { Id = "excel", Settings = [] }
                }
            };
            var applyInput = typeof(PortableRunner).GetMethod("ApplyInput", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var err = (string?)applyInput.Invoke(runner, [excelPipe, (IReadOnlyList<string>)[excelDir], _tempDir]);
            Assert.Null(err);
            Assert.Equal(Path.Combine(excelDir, "book.xlsx"), excelPipe.Input.Connector!.Text("path"));
        }

        // LoadHandedOverFilesAsync ignores .DS_Store and ._foo.xlsx.
        var handedDir = Path.Combine(_tempDir, "handed");
        Directory.CreateDirectory(handedDir);
        File.WriteAllText(Path.Combine(handedDir, ".DS_Store"), "meta");
        var xlsxPipe = new PipelineDefinition { Input = new PipelineInputConfig { SourceType = "folder", SearchPattern = "*.xlsx" } };

        await Assert.ThrowsAsync<ArgumentException>(() => PipelineExecutionService.LoadHandedOverFilesAsync(xlsxPipe, [handedDir]));

        File.WriteAllText(Path.Combine(handedDir, "._foo.xlsx"), "appledouble");
        File.WriteAllText(Path.Combine(handedDir, "real.xlsx"), "real");
        var loaded = await PipelineExecutionService.LoadHandedOverFilesAsync(xlsxPipe, [handedDir]);
        Assert.Equal(["real.xlsx"], loaded.Select(f => f.Name));
    }

    [Fact]
    public void CrossPlatformPath_AndPortableExporterRuntimeWarning_HandleNonWindowsCleanly()
    {
        if (OperatingSystem.IsWindows()) return;

        var dataRoot = Path.Combine(_tempDir, "data");
        Directory.CreateDirectory(Path.Combine(dataRoot, "profiles"));
        Directory.CreateDirectory(Path.Combine(dataRoot, "pipelines"));
        var service = CreatePipelineService(dataRoot);

        var resolveDataPath = typeof(PipelineExecutionService).GetMethod("ResolveDataPath", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var resolved = (string)resolveDataPath.Invoke(service, [@"C:\work\out"])!;
        Assert.Equal(@"C:\work\out", resolved);

        var profiles = new DecisionProfileStore(Path.Combine(dataRoot, "profiles"));
        var pipelines = new PipelineStore(Path.Combine(dataRoot, "pipelines"));
        profiles.SaveProfile("t/p", new DecisionProfile { Id = "p", Name = "P" });
        pipelines.SavePipeline("t/pipe", new PipelineDefinition
        {
            Id = "pipe",
            Name = "Pipe",
            ProfileKey = "t/p",
            PostActions =
            [
                new PipelinePostActionDef
                {
                    Id = "agent1",
                    ActionType = "agent",
                    Agent = new PipelineAgentConfig { WorkDirectory = @"C:\work\out" }
                }
            ]
        });

        var exporter = new PipelinePortableExporter(profiles, pipelines);
        var plan = exporter.Analyze("t/pipe", new PortableExportOptions { IncludeRuntime = true });
        Assert.DoesNotContain(plan.Warnings, w => w.Code == "WORKDIR_TOO_BROAD");

        var runtimeWarning = Assert.Single(plan.Warnings, w => w.Code == "RUNTIME_NOT_FOUND");
        Assert.DoesNotContain("publish-mac.sh", runtimeWarning.Message, StringComparison.Ordinal);
        Assert.Contains("Windows 専用", runtimeWarning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExcelImportExcelSamplePipeline_DoesNotDependOnColorTranslatorOrSystemDrawingAssembly()
    {
        var path = Path.Combine(RepoRoot(), "pipelines", "Sample", "excel", "excel-to-excel-importexcel.pipeline.json");
        var json = File.ReadAllText(path);
        Assert.DoesNotContain("System.Drawing.ColorTranslator", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Add-Type -AssemblyName System.Drawing", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("C:x")]
    [InlineData("run<1")]
    [InlineData("run>1")]
    [InlineData("run:1")]
    [InlineData("run\"1")]
    [InlineData("run|1")]
    [InlineData("run?1")]
    [InlineData("run*1")]
    [InlineData("run\n1")]
    [InlineData("run\01")]
    [InlineData("..")]
    public void PipelineRunStore_ValidateRunId_RejectsReservedCharactersOnAllOses(string badRunId)
    {
        var store = new PipelineRunStore(Path.Combine(_tempDir, "runs"));
        Assert.Throws<ArgumentException>(() => store.SaveRun(new PipelineRunResult { RunId = badRunId }));
    }
}
