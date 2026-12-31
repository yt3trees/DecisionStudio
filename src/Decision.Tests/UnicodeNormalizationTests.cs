using System.Text;
using System.Text.Json;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Portable;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class UnicodeNormalizationTests : IDisposable
{
    private const string NfcName = "業務委託契約書-03-しろくまデザイン.docx";
    private static readonly string NfdName = NfcName.Normalize(NormalizationForm.FormD);
    private const string NfcStem = "業務委託契約書-03-しろくまデザイン";
    private static readonly string NfdStem = NfcStem.Normalize(NormalizationForm.FormD);

    private readonly string _root;

    public UnicodeNormalizationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"ds-nfc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        // Sanity check that our constants genuinely differ in code points.
        Assert.NotEqual(NfcName, NfdName);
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
    public void ReferencesFileName_MatchesAcrossNfcAndNfd()
    {
        var nfcScript = $"Import-Csv '{NfcName}'";
        var nfdScript = $"Import-Csv '{NfdName}'";

        Assert.True(PipelinePortableExporter.ReferencesFileName(nfcScript, NfdName));
        Assert.True(PipelinePortableExporter.ReferencesFileName(nfdScript, NfcName));
        Assert.True(PipelinePortableExporter.ReferencesFileName(nfcScript, NfcName));
        Assert.False(PipelinePortableExporter.ReferencesFileName("Import-Csv 'other.docx'", NfdName));
    }

    [Fact]
    public void NewOnlyStore_MapsNfcAndNfdPipelineKeysToSameFileAndNormalizesItemKeys()
    {
        var dir = Path.Combine(_root, "new-only");
        var store = new NewOnlyStore(() => dir);

        store.Update(NfdStem, mem =>
        {
            mem.Items["s:" + NfdName] = new NewOnlyItem { ContentHash = "abc123", At = DateTimeOffset.UtcNow, RunId = "r1" };
        });

        var loaded = store.Load(NfcStem);
        Assert.True(loaded.Items.ContainsKey("s:" + NfcName));
        Assert.Equal("abc123", loaded.Items["s:" + NfcName].ContentHash);
    }

    [Fact]
    public async Task PipelineAndProfileStores_ResolveNfdFilesByNfcKey()
    {
        var pipelinesDir = Path.Combine(_root, "pipelines");
        var profilesDir = Path.Combine(_root, "profiles");
        Directory.CreateDirectory(pipelinesDir);
        Directory.CreateDirectory(profilesDir);

        var nfdPipelineFile = Path.Combine(pipelinesDir, NfdStem + PipelineStore.PipelineSuffix);
        var nfdProfileFile = Path.Combine(profilesDir, NfdStem + DecisionProfileStore.ProfileSuffix);
        var nfdTestFile = Path.Combine(profilesDir, NfdStem + DecisionProfileStore.TestSuffix);

        await File.WriteAllTextAsync(nfdPipelineFile, JsonSerializer.Serialize(new PipelineDefinition
        {
            Id = NfdStem,
            Name = "NFD Pipeline",
            ProfileKey = NfcStem
        }));
        await File.WriteAllTextAsync(nfdProfileFile, JsonSerializer.Serialize(new DecisionProfile
        {
            Id = NfdStem,
            Name = "NFD Profile"
        }));
        await File.WriteAllTextAsync(nfdTestFile, JsonSerializer.Serialize(new DecisionTestSuite
        {
            ProfileId = NfdStem,
            Cases = [new DecisionTestCase { Id = "t1", ExpectedRoute = "pass" }]
        }));

        var pipelineStore = new PipelineStore(pipelinesDir);
        var profileStore = new DecisionProfileStore(profilesDir);

        var pipe = pipelineStore.GetPipeline(NfcStem);
        Assert.NotNull(pipe);
        Assert.Equal(NfcStem, pipe!.PipelineKey);

        var prof = profileStore.GetProfile(NfcStem);
        Assert.NotNull(prof);
        Assert.Equal(NfcStem, prof!.ProfileKey);
        Assert.Single(prof.TestSuite.Cases);
    }

    [Fact]
    public async Task FolderBatchAndPipeline_MatchAndExcludeNfdFileNamesUsingNfcPatterns()
    {
        var profilesDir = Path.Combine(_root, "profiles");
        var pipelinesDir = Path.Combine(_root, "pipelines");
        var runsDir = Path.Combine(_root, "history", "pipeline-runs");
        var inbox = Path.Combine(_root, "inbox");
        Directory.CreateDirectory(profilesDir);
        Directory.CreateDirectory(pipelinesDir);
        Directory.CreateDirectory(runsDir);
        Directory.CreateDirectory(inbox);

        var nfdTxt = Path.Combine(inbox, NfdStem + ".txt");
        await File.WriteAllTextAsync(nfdTxt, "contract text");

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

        var decisionService = new DecisionExecutionService(profileStore, new MockDecisionBackend());
        var matchRes = await decisionService.ExecuteFolderForDraftAsync("p1", profile, new FolderBatchRequest
        {
            FolderPath = inbox,
            SearchPattern = "*しろくまデザイン*.txt".Normalize(NormalizationForm.FormC),
            Mode = "mock",
            DryRun = true
        });
        Assert.Equal(1, matchRes.TotalMatchedFiles);

        var excludeRes = await decisionService.ExecuteFolderForDraftAsync("p1", profile, new FolderBatchRequest
        {
            FolderPath = inbox,
            SearchPattern = "*.txt",
            ExcludePattern = "*しろくまデザイン*".Normalize(NormalizationForm.FormC),
            Mode = "mock",
            DryRun = true
        });
        Assert.Equal(1, excludeRes.FilteredOutCount);
        Assert.Equal(0, excludeRes.ProcessedCount);

        var pipelineStore = new PipelineStore(pipelinesDir);
        var runStore = new PipelineRunStore(runsDir);
        var pipelineService = new PipelineExecutionService(profileStore, decisionService, pipelineStore, runStore, new ScriptExecutionService());
        var preview = await pipelineService.PreprocessAsync(new PipelineDefinition
        {
            Id = "nfd-pipe",
            Name = "nfd-pipe",
            ProfileKey = "p1",
            Input = new PipelineInputConfig
            {
                SourceType = "folder",
                FolderPath = inbox,
                SearchPattern = "*しろくまデザイン*.txt".Normalize(NormalizationForm.FormC)
            }
        });
        Assert.Single(preview.Records);
    }

    [Fact]
    public async Task NewOnly_MatchesNfdSourceAgainstStoredNfcKey()
    {
        var profilesDir = Path.Combine(_root, "profiles");
        var pipelinesDir = Path.Combine(_root, "pipelines");
        var runsDir = Path.Combine(_root, "history", "pipeline-runs");
        var inbox = Path.Combine(_root, "inbox");
        Directory.CreateDirectory(profilesDir);
        Directory.CreateDirectory(pipelinesDir);
        Directory.CreateDirectory(runsDir);
        Directory.CreateDirectory(inbox);

        await File.WriteAllTextAsync(Path.Combine(inbox, NfdStem + ".txt"), "hello world");

        var profileStore = new DecisionProfileStore(profilesDir);
        profileStore.SaveProfile("p1", new DecisionProfile
        {
            Id = "p1",
            Name = "p1",
            Threshold = 0.5,
            Questions = [new DecisionQuestionDef { Name = "q1", Kind = "boolean", Instructions = "ok?" }],
            Routes = [new DecisionRouteDef { Id = "pass", Label = "pass" }]
        });

        var pipelineStore = new PipelineStore(pipelinesDir);
        var pipeline = new PipelineDefinition
        {
            Id = "nfd-newonly",
            Name = "nfd-newonly",
            ProfileKey = "p1",
            Input = new PipelineInputConfig
            {
                SourceType = "folder",
                FolderPath = inbox,
                SearchPattern = "*.txt",
                NewOnly = new PipelineNewOnlyConfig { Enabled = true }
            }
        };
        pipelineStore.SavePipeline("nfd-newonly", pipeline);

        var runStore = new PipelineRunStore(runsDir);
        var mock = new MockDecisionBackend();
        var decisionService = new DecisionExecutionService(profileStore, mock, mock);
        var service = new PipelineExecutionService(profileStore, decisionService, pipelineStore, runStore, new ScriptExecutionService());

        var first = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "nfd-newonly", Mode = "live" });
        Assert.Single(first.Records);

        // Verify stored memory key is NFC and re-running recognizes the NFD file as known.
        var mem = service.NewOnly.Load("nfd-newonly");
        Assert.Contains("s:" + NfdStem.Normalize(NormalizationForm.FormC) + ".txt", mem.Items.Keys);

        var second = await service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "nfd-newonly", Mode = "live" });
        Assert.Empty(second.Records);
        Assert.Equal(1, second.NewOnly?.KnownCount);
    }
}
