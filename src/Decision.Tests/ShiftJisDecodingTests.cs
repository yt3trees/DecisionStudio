using System.Text;
using Decision.Core.Chat;
using Decision.Core.Connectors;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Portable;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class ShiftJisDecodingTests : IDisposable
{
    private const string SampleJapanese = "日本語の請求書チェック：株式会社テスト（①）";
    private readonly string _root;
    private readonly Encoding _cp932;

    public ShiftJisDecodingTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _cp932 = Encoding.GetEncoding(932);
        _root = Path.Combine(Path.GetTempPath(), $"ds-sjis-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    [Fact]
    public async Task ExecuteFolderForDraftAsync_DecodesShiftJisAndUtf8WithoutReplacementChars()
    {
        var profilesDir = Path.Combine(_root, "profiles");
        var inbox = Path.Combine(_root, "inbox");
        Directory.CreateDirectory(profilesDir);
        Directory.CreateDirectory(inbox);

        var sjisFile = Path.Combine(inbox, "a-sjis.txt");
        var utf8File = Path.Combine(inbox, "b-utf8.txt");
        await File.WriteAllBytesAsync(sjisFile, _cp932.GetBytes(SampleJapanese));
        await File.WriteAllBytesAsync(utf8File, new UTF8Encoding(false).GetBytes(SampleJapanese));

        var profileStore = new DecisionProfileStore(profilesDir);
        var profile = new DecisionProfile
        {
            Id = "p1",
            Name = "p1",
            Threshold = 0.5,
            Questions = [new DecisionQuestionDef { Name = "q1", Kind = "boolean", Instructions = "ok?" }],
            Routes = [new DecisionRouteDef { Id = "pass", Label = "pass" }]
        };
        profileStore.SaveProfile("p1", profile);

        var service = new DecisionExecutionService(profileStore, new MockDecisionBackend());
        var result = await service.ExecuteFolderForDraftAsync("p1", profile, new FolderBatchRequest
        {
            FolderPath = inbox,
            SearchPattern = "*.txt",
            ContentContains = "請求書チェック",
            Mode = "mock",
            DryRun = true
        });

        Assert.Equal(2, result.ProcessedCount);
        Assert.Equal(0, result.FilteredOutCount);
        foreach (var item in result.Items)
        {
            Assert.DoesNotContain('\uFFFD', item.ContextPreview);
            Assert.Contains("請求書チェック", item.ContextPreview);
        }
    }

    [Fact]
    public void ResolveScriptText_DecodesShiftJisAndUtf8()
    {
        var profilesDir = Path.Combine(_root, "profiles");
        var pipelinesDir = Path.Combine(_root, "pipelines");
        var runsDir = Path.Combine(_root, "history", "pipeline-runs");
        var scriptsDir = Path.Combine(_root, "scripts");
        Directory.CreateDirectory(profilesDir);
        Directory.CreateDirectory(pipelinesDir);
        Directory.CreateDirectory(runsDir);
        Directory.CreateDirectory(scriptsDir);

        var sjisScript = Path.Combine(scriptsDir, "sjis.ps1");
        var utf8Script = Path.Combine(scriptsDir, "utf8.ps1");
        var content = $"Write-Output '{SampleJapanese}'";
        File.WriteAllBytes(sjisScript, _cp932.GetBytes(content));
        File.WriteAllBytes(utf8Script, new UTF8Encoding(false).GetBytes(content));

        var profileStore = new DecisionProfileStore(profilesDir);
        var pipelineStore = new PipelineStore(pipelinesDir);
        var runStore = new PipelineRunStore(runsDir);
        var service = new PipelineExecutionService(
            profileStore,
            new DecisionExecutionService(profileStore, new MockDecisionBackend()),
            pipelineStore,
            runStore,
            new ScriptExecutionService());

        var decodedSjis = service.ResolveScriptText(null, sjisScript);
        var decodedUtf8 = service.ResolveScriptText(null, utf8Script);

        Assert.Equal(content, decodedSjis);
        Assert.Equal(content, decodedUtf8);
        Assert.DoesNotContain('\uFFFD', decodedSjis!);
    }

    [Fact]
    public void ConnectorCatalog_ReadScript_DecodesShiftJisAndUtf8()
    {
        var connDir = Path.Combine(_root, "connectors", "sjis-conn");
        Directory.CreateDirectory(connDir);
        var content = $"# {SampleJapanese}";
        File.WriteAllBytes(Path.Combine(connDir, "run-sjis.ps1"), _cp932.GetBytes(content));
        File.WriteAllBytes(Path.Combine(connDir, "run-utf8.ps1"), new UTF8Encoding(false).GetBytes(content));

        var sjisText = ConnectorCatalog.ReadScript(new ConnectorManifest { Directory = connDir, Script = "run-sjis.ps1" });
        var utf8Text = ConnectorCatalog.ReadScript(new ConnectorManifest { Directory = connDir, Script = "run-utf8.ps1" });

        Assert.Equal(content, sjisText);
        Assert.Equal(content, utf8Text);
        Assert.DoesNotContain('\uFFFD', sjisText);
    }

    [Fact]
    public async Task PipelinePortableExporter_InlineScript_DecodesShiftJisWithoutReplacementChars()
    {
        var profilesDir = Path.Combine(_root, "profiles");
        var pipelinesDir = Path.Combine(_root, "pipelines");
        var scriptsDir = Path.Combine(_root, "scripts");
        var exportDir = Path.Combine(_root, "export");
        Directory.CreateDirectory(profilesDir);
        Directory.CreateDirectory(pipelinesDir);
        Directory.CreateDirectory(scriptsDir);

        var content = $"Write-Output '{SampleJapanese}'";
        var scriptPath = Path.Combine(scriptsDir, "prep-sjis.ps1");
        File.WriteAllBytes(scriptPath, _cp932.GetBytes(content));

        var profileStore = new DecisionProfileStore(profilesDir);
        var pipelineStore = new PipelineStore(pipelinesDir);
        profileStore.SaveProfile("p1", new DecisionProfile { Id = "p1", Name = "p1" });
        pipelineStore.SavePipeline("sjis-pipe", new PipelineDefinition
        {
            Id = "sjis-pipe",
            Name = "sjis-pipe",
            ProfileKey = "p1",
            Preprocess = new PipelinePreprocessConfig
            {
                Enabled = true,
                ScriptFile = "scripts/prep-sjis.ps1"
            }
        });

        var exporter = new PipelinePortableExporter(profileStore, pipelineStore);
        var result = await exporter.ExportAsync("sjis-pipe", new PortableExportOptions
        {
            OutputDirectory = exportDir,
            IncludeRuntime = false,
            CreateZip = false
        });

        var exported = await File.ReadAllTextAsync(Path.Combine(result.OutputDirectory, "pipelines", "sjis-pipe.pipeline.json"), Encoding.UTF8);
        Assert.Contains(SampleJapanese, exported);
        Assert.DoesNotContain('\uFFFD', exported);
    }
}
