using System.Text.Json.Nodes;
using Decision.Core.Connectors;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Portable;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

/// <summary>コネクタを使うパイプラインのポータブル出力と、実行前の入力の差し替え。コネクタ自体は動かさない。</summary>
public sealed class PortableConnectorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "decision-pconn-" + Guid.NewGuid().ToString("N"));
    private readonly DecisionProfileStore _profiles;
    private readonly PipelineStore _pipelines;
    private readonly PipelinePortableExporter _exporter;

    public PortableConnectorTests()
    {
        Directory.CreateDirectory(_root);
        _profiles = new DecisionProfileStore(Path.Combine(_root, "profiles"));
        _pipelines = new PipelineStore(Path.Combine(_root, "pipelines"));
        _exporter = new PipelinePortableExporter(_profiles, _pipelines);
        _profiles.SaveProfile("gate", new DecisionProfile
        {
            Id = "gate",
            Name = "gate",
            PrimaryQuestion = "hasRisk",
            Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "hasRisk", Instructions = "Is this risky?" }],
            Routes = [new DecisionRouteDef { Id = "allow", Label = "ALLOW", Color = "success", Condition = new DecisionRouteCondition { IsDefault = true } }]
        });
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static PipelineConnectorConfig Config(string id, params (string Name, string Value)[] settings)
    {
        var json = new JsonObject();
        foreach (var (name, value) in settings) json[name] = value;
        return new PipelineConnectorConfig { Id = id, Settings = json };
    }

    private static PipelinePostActionDef Action(string id, PipelineConnectorConfig config, bool confirm = false, bool enabled = true) => new()
    {
        Id = id,
        Trigger = "complete",
        ActionType = "connector",
        RequireConfirmation = confirm,
        Enabled = enabled,
        Connector = config
    };

    private void Save(PipelineConnectorConfig? input, params PipelinePostActionDef[] actions)
    {
        _pipelines.SavePipeline("flow", new PipelineDefinition
        {
            Id = "flow",
            Name = "flow",
            ProfileKey = "gate",
            Input = input is null
                ? new PipelineInputConfig { SourceType = "folder", FolderPath = Path.Combine(_root, "inbox") }
                : new PipelineInputConfig { SourceType = "connector", Connector = input },
            PostActions = [.. actions]
        });
    }

    private string Write(string relative, string text = "x")
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private async Task<(string Bundle, PortableExportPlan Plan, PipelineDefinition Pipeline)> Export(bool sample = false)
    {
        var result = await _exporter.ExportAsync("flow", new PortableExportOptions
        {
            OutputDirectory = Path.Combine(_root, "exports", Guid.NewGuid().ToString("N")),
            IncludeRuntime = false,
            CreateZip = false,
            IncludeSampleInput = sample
        });
        var pipeline = new PipelineStore(Path.Combine(result.OutputDirectory, "pipelines")).GetPipeline("flow")!.Pipeline;
        return (result.OutputDirectory, result.Plan, pipeline);
    }

    [Fact]
    public async Task ExcelInput_StaysConnector_AndCopiesTheWorkbookOnlyWithSamples()
    {
        var book = Write("data/bugs.xlsx");
        Save(Config("excel", ("path", book)));

        var (bundle, plan, pipeline) = await Export();
        Assert.Equal("connector", pipeline.Input.SourceType);
        Assert.Equal("input/bugs.xlsx", pipeline.Input.Connector!.Text("path"));
        Assert.False(File.Exists(Path.Combine(bundle, "input", "bugs.xlsx")));
        Assert.Contains(plan.Warnings, w => w.Code == "CONNECTOR_WORKBOOK_REQUIRED" && w.Message.Contains("input/bugs.xlsx"));

        var (withSample, samplePlan, _) = await Export(sample: true);
        Assert.True(File.Exists(Path.Combine(withSample, "input", "bugs.xlsx")));
        Assert.Contains(samplePlan.Warnings, w => w.Code == "SAMPLE_INPUT_INCLUDED");
        var guide = File.ReadAllText(Path.Combine(withSample, "AGENTS.md"));
        Assert.Contains("Excel ブック `input/bugs.xlsx`", guide);
        Assert.Contains("input/bugs.xlsx", File.ReadAllText(Path.Combine(withSample, "README.txt")));
    }

    [Fact]
    public async Task ExcelOutputs_AreRewrittenWithUniqueWorkbookAndOutputNames()
    {
        var book = Write("a/book.xlsx");
        var other = Write("b/book.xlsx");
        Save(Config("excel", ("path", "a/book.xlsx")),
            Action("same", Config("excel", ("path", book))),
            Action("other", Config("excel", ("path", other), ("outputPath", Path.Combine(_root, "x", "report.xlsx")))),
            Action("clash", Config("excel", ("path", other), ("outputPath", "y/report.xlsx"))),
            Action("over", Config("excel", ("path", book), ("overwriteSource", "true"))),
            Action("second", Config("excel", ("path", book))));

        var (_, plan, pipeline) = await Export();
        var settings = pipeline.PostActions.ToDictionary(a => a.Id, a => a.Connector!);

        Assert.Equal("input/book.xlsx", settings["same"].Text("path"));
        Assert.Equal("output/book-result.xlsx", settings["same"].Text("outputPath"));
        Assert.Equal("input/book-2.xlsx", settings["other"].Text("path"));
        Assert.Equal("output/report.xlsx", settings["other"].Text("outputPath"));
        Assert.Equal("output/report-2.xlsx", settings["clash"].Text("outputPath"));
        Assert.Equal(string.Empty, settings["over"].Text("outputPath"));
        Assert.Equal("output/book-result-2.xlsx", settings["second"].Text("outputPath"));
        Assert.Single(plan.Warnings, w => w.Code == "CONNECTOR_WORKBOOK_REQUIRED" && w.ActionId == "other");
    }

    [Fact]
    public async Task CustomConnector_IsCopiedOnce_AndAbsolutePathsAreWarned()
    {
        Write("connectors/db/connector.json", """{ "id": "db", "kinds": ["input", "output"], "script": "run.ps1", "settings": [ { "name": "file" } ] }""");
        Write("connectors/db/run.ps1", "Get-Content C:\\data\\x.csv");
        Write("connectors/db/lib/helper.ps1");
        Write("connectors/db/node_modules/dep.js");
        Write("connectors/db/__pycache__/a.pyc");
        Write("connectors/db/.git/config");
        Save(Config("db"), Action("out", Config("db", ("file", "C:\\share\\y.csv"))), Action("gone", Config("nothing")));

        var (bundle, plan, pipeline) = await Export();

        Assert.Equal("connector", pipeline.Input.SourceType);
        Assert.Equal("C:\\share\\y.csv", pipeline.PostActions[0].Connector!.Text("file"));
        var copied = plan.Files.Where(f => f.RelativeDest.StartsWith("connectors/")).Select(f => f.RelativeDest).Order().ToList();
        Assert.Equal(["connectors/db/connector.json", "connectors/db/lib/helper.ps1", "connectors/db/run.ps1"], copied);
        Assert.True(File.Exists(Path.Combine(bundle, "connectors", "db", "run.ps1")));
        Assert.Single(plan.Warnings, w => w.Code == "ABSOLUTE_PATH_IN_SCRIPT");
        Assert.Single(plan.Warnings, w => w.Code == "ABSOLUTE_PATH_IN_SETTING" && w.ActionId == "out");
        Assert.Contains(plan.Warnings, w => w.Code == "CONNECTOR_MISSING" && w.Message.Contains("nothing"));
    }

    [Fact]
    public async Task ConnectorActions_NeedApprovalOnlyWhenEnabledAndConfirmed()
    {
        Save(null,
            Action("ask", Config("slack"), confirm: true),
            Action("auto", Config("slack")),
            Action("off", Config("slack"), confirm: true, enabled: false));

        var (bundle, plan, _) = await Export();

        var approval = Assert.Single(plan.ApprovalActions);
        Assert.Equal(("ask", "connector"), (approval.Id, approval.ActionType));
        Assert.Contains("`ask` (コネクタ)", File.ReadAllText(Path.Combine(bundle, "CLAUDE.md")));
        Assert.Contains("ask (コネクタ)", File.ReadAllText(Path.Combine(bundle, "README.txt")));
    }

    private async Task<PortableRunOutcome> Run(string bundle, params string[] inputs)
    {
        await using var runner = new PortableRunner(bundle, new MockDecisionBackend());
        return await runner.RunAsync(new PortableRunOptions { Mode = "mock", InputPaths = [.. inputs] });
    }

    [Fact]
    public async Task Runner_ExcelInput_RejectsAMissingOrAmbiguousWorkbook()
    {
        Save(Config("excel", ("path", Write("data/bugs.xlsx"))));
        var (bundle, _, _) = await Export();

        Assert.Contains("Excel ブックが見つかりません", (await Run(bundle)).ErrorMessage);
        Directory.CreateDirectory(Path.Combine(_root, "empty"));
        Assert.Contains("ありません", (await Run(bundle, Path.Combine(_root, "empty"))).ErrorMessage);
        Write("two/a.xlsx");
        Write("two/b.xlsm");
        Assert.Contains("複数", (await Run(bundle, Path.Combine(_root, "two"))).ErrorMessage);
        Assert.Contains("ブック 1 つ", (await Run(bundle, Path.Combine(_root, "two", "a.xlsx"), Path.Combine(_root, "two", "b.xlsm"))).ErrorMessage);
        Assert.Contains(".xlsx", (await Run(bundle, Write("a.txt"))).ErrorMessage);
    }

    [Fact]
    public async Task Runner_OtherConnectorInput_RejectsInputPaths()
    {
        Write("connectors/db/connector.json", """{ "id": "db", "kinds": ["input"], "script": "run.ps1" }""");
        Write("connectors/db/run.ps1");
        Save(Config("db"));
        var (bundle, _, _) = await Export();

        var outcome = await Run(bundle, Write("a.txt"));

        Assert.Null(outcome.Result);
        Assert.Contains("コネクタ 'db' で読み込む", outcome.ErrorMessage);
    }

    [Fact]
    public void RedirectWorkbook_MovesTheInputAndTheOutputsOfTheSameWorkbook()
    {
        var pipeline = new PipelineDefinition
        {
            Input = new PipelineInputConfig { SourceType = "connector", Connector = Config("excel", ("path", "input/a.xlsx")) },
            PostActions =
            [
                Action("same", Config("excel", ("path", Path.Combine(_root, "input", "a.xlsx")))),
                Action("other", Config("excel", ("path", "input/b.xlsx")))
            ]
        };
        var given = Path.Combine(_root, "given.xlsx");

        PortableConnectors.RedirectWorkbook(pipeline, _root, given);

        Assert.Equal(given, pipeline.Input.Connector!.Text("path"));
        Assert.Equal(given, pipeline.PostActions[0].Connector!.Text("path"));
        Assert.Equal("input/b.xlsx", pipeline.PostActions[1].Connector!.Text("path"));
    }
}
