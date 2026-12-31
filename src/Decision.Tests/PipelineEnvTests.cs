using System.Net.Http.Json;
using System.Text.Json;
using Decision.Core.Chat;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Portable;
using Decision.Core.Storage;
using Decision.Mcp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Decision.Tests;

public sealed class PipelineEnvTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "decision-pipeline-env-tests-" + Guid.NewGuid().ToString("N"));

    public PipelineEnvTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void PipelineSecretStore_RoundTripEncryption_Move_And_FolderCleanup()
    {
        var secretsPath = Path.Combine(_tempDir, "pipeline-secrets.json");
        var store = new PipelineSecretStore(secretsPath);

        store.ApplyUpdates(
            "finance/monthly",
            new Dictionary<string, string?>
            {
                ["API_TOKEN"] = "super-secret-token-123",
                ["DB_PASS"] = "another-secret-456"
            },
            keepSecretNames: ["API_TOKEN", "DB_PASS"]);

        // On Windows the raw file must not contain plaintext secrets.
        var rawFile = File.ReadAllText(secretsPath);
        if (OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain("super-secret-token-123", rawFile);
            Assert.DoesNotContain("another-secret-456", rawFile);
            Assert.Contains("dpapi:", rawFile);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(secretsPath));
        }

        var loaded = store.GetSecrets("finance/monthly");
        Assert.Equal("super-secret-token-123", loaded["API_TOKEN"]);
        Assert.Equal("another-secret-456", loaded["DB_PASS"]);

        // Prune removed secret names via keepSecretNames.
        store.ApplyUpdates("finance/monthly", new Dictionary<string, string?>(), keepSecretNames: ["API_TOKEN"]);
        Assert.Equal(["API_TOKEN"], store.GetSecretNames("finance/monthly"));

        // Move pipeline and folder.
        store.MovePipeline("finance/monthly", "finance/monthly-v2");
        Assert.Empty(store.GetSecretNames("finance/monthly"));
        Assert.Equal("super-secret-token-123", store.GetSecrets("finance/monthly-v2")["API_TOKEN"]);

        store.MoveFolder("finance", "accounting");
        Assert.Empty(store.GetSecretNames("finance/monthly-v2"));
        Assert.Equal("super-secret-token-123", store.GetSecrets("accounting/monthly-v2")["API_TOKEN"]);

        store.DeleteFolder("accounting");
        Assert.Empty(store.GetSecretNames("accounting/monthly-v2"));
    }

    [Fact]
    public void PipelineSecretStore_DoesNotOverwriteOnCorruptedOrLockedFile_AndSerializesConcurrentUpdates()
    {
        var secretsPath = Path.Combine(_tempDir, "pipeline-secrets-safe.json");
        var storeA = new PipelineSecretStore(secretsPath);
        var storeB = new PipelineSecretStore(secretsPath);

        storeA.SetSecret("finance/a", "TOKEN_A", "secret-a");
        storeA.SetSecret("finance/b", "TOKEN_B", "secret-b");

        // Corrupted JSON must throw on write and preserve the file on disk instead of wiping other pipelines.
        const string corrupted = "{ \"version\": 1, \"pipelines\": { \"finance/a\": ";
        File.WriteAllText(secretsPath, corrupted);
        Assert.Throws<JsonException>(() => storeA.SetSecret("finance/c", "TOKEN_C", "secret-c"));
        Assert.Throws<JsonException>(() => storeA.ApplyUpdates("finance/c", new Dictionary<string, string?> { ["TOKEN_C"] = "secret-c" }));
        Assert.Throws<JsonException>(() => storeA.RemoveSecret("finance/a", "TOKEN_A"));
        Assert.Throws<JsonException>(() => storeA.MovePipeline("finance/a", "finance/a2"));
        Assert.Throws<JsonException>(() => storeA.DeletePipeline("finance/a"));
        Assert.Equal(corrupted, File.ReadAllText(secretsPath));
        Assert.Empty(storeA.GetSecrets("finance/a")); // Read-only lookup still degrades gracefully.

        // Literal "null" JSON must also fail closed on write.
        File.WriteAllText(secretsPath, "null");
        Assert.Throws<InvalidDataException>(() => storeA.SetSecret("finance/c", "TOKEN_C", "secret-c"));
        Assert.Equal("null", File.ReadAllText(secretsPath));

        // Restore valid file and verify an exclusively locked secrets file is not overwritten.
        File.Delete(secretsPath);
        storeA.SetSecret("finance/a", "TOKEN_A", "secret-a");
        var originalJson = File.ReadAllText(secretsPath);
        using (new FileStream(secretsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => storeB.SetSecret("finance/b", "TOKEN_B", "secret-b"));
        }
        Assert.Equal(originalJson, File.ReadAllText(secretsPath));
        Assert.Equal("secret-a", storeA.GetSecrets("finance/a")["TOKEN_A"]);

        // Concurrent updates across separate store instances preserve all pipelines' secrets.
        Parallel.For(0, 12, i =>
        {
            var s = i % 2 == 0 ? storeA : storeB;
            s.SetSecret($"pipe/{i}", "KEY", $"val-{i}");
        });
        Assert.Equal("secret-a", storeA.GetSecrets("finance/a")["TOKEN_A"]);
        for (var i = 0; i < 12; i++)
        {
            Assert.Equal($"val-{i}", storeA.GetSecrets($"pipe/{i}")["KEY"]);
        }
    }

    [Fact]
    public void PipelineEnvHelper_ValidatesNamesReservedDuplicates_And_SanitizesSecrets()
    {
        var validErrors = PipelineEnvHelper.Validate(
        [
            new PipelineEnvVarDef { Name = "TARGET_MONTH", Value = "2026-04" },
            new PipelineEnvVarDef { Name = "API_TOKEN", Secret = true }
        ]);
        Assert.Empty(validErrors);

        var invalidErrors = PipelineEnvHelper.Validate(
        [
            new PipelineEnvVarDef { Name = "1INVALID", Value = "x" },
            new PipelineEnvVarDef { Name = "DECISION_INPUT_FOLDER", Value = "x" },
            new PipelineEnvVarDef { Name = "DUP_KEY", Value = "1" },
            new PipelineEnvVarDef { Name = "dup_key", Value = "2" }
        ]);
        Assert.True(invalidErrors.Count >= 3);

        var store = new PipelineStore(Path.Combine(_tempDir, "pipelines"));
        var saved = store.SavePipeline("env/sample", new PipelineDefinition
        {
            Name = "Env Sample",
            ProfileKey = "demo/profile",
            Env =
            [
                new PipelineEnvVarDef { Name = "TARGET_MONTH", Value = "2026-04" },
                new PipelineEnvVarDef { Name = "API_TOKEN", Value = "should-be-stripped", Secret = true }
            ]
        });

        Assert.NotNull(saved.Pipeline.Env);
        var secretDef = saved.Pipeline.Env!.Single(v => v.Name == "API_TOKEN");
        Assert.True(secretDef.Secret);
        Assert.Null(secretDef.Value);

        var rawJson = File.ReadAllText(Path.Combine(_tempDir, "pipelines", "env", "sample.pipeline.json"));
        Assert.DoesNotContain("should-be-stripped", rawJson);
    }

    [Fact]
    public void PipelineEnvHelper_BlocksDangerousOsAndRuntimeEnvVars()
    {
        var blocked = new[]
        {
            "DYLD_INSERT_LIBRARIES",
            "dyld_library_path",
            "LD_PRELOAD",
            "LD_LIBRARY_PATH",
            "PYTHONPATH",
            "PYTHONSTARTUP",
            "pythonhome",
            "PATH",
            "path",
            "BASH_ENV",
            "ENV",
            "ZDOTDIR",
            "SHELLOPTS",
            "BASHOPTS",
            "PSModulePath",
            "NODE_OPTIONS",
            "NODE_EXTRA_CA_CERTS",
            "SSL_CERT_FILE",
            "REQUESTS_CA_BUNDLE",
            "HTTP_PROXY",
            "https_proxy",
            "ALL_PROXY",
            "NO_PROXY",
            "CUSTOM_PROXY",
            "IFS",
            "CDPATH",
            "PERL5OPT",
            "RUBYOPT",
            "DOTNET_STARTUP_HOOKS",
            "CORECLR_ENABLE_PROFILING",
            "CORECLR_PROFILER",
            "CORECLR_PROFILER_PATH",
            "BASH_FUNC_foo"
        };

        foreach (var name in blocked)
        {
            Assert.True(PipelineEnvHelper.IsReservedName(name), $"Expected '{name}' to be reserved.");
            var errs = PipelineEnvHelper.Validate([new PipelineEnvVarDef { Name = name, Value = "bad" }]);
            Assert.NotEmpty(errs);
        }

        // Legitimate user variables remain allowed.
        var allowed = new[] { "TARGET_MONTH", "API_TOKEN", "GITHUB_TOKEN", "MY_PYTHON_APP", "PROXY_URL" };
        foreach (var name in allowed)
        {
            Assert.False(PipelineEnvHelper.IsReservedName(name), $"Expected '{name}' to be allowed.");
        }

        // PipelineSecretStore also enforces reserved names.
        var secretStore = new PipelineSecretStore(Path.Combine(_tempDir, "reserved-secrets.json"));
        Assert.Throws<ArgumentException>(() => secretStore.SetSecret("demo/pipe", "DYLD_INSERT_LIBRARIES", "/tmp/evil.dylib"));
        Assert.Throws<ArgumentException>(() => secretStore.ApplyUpdates(
            "demo/pipe",
            new Dictionary<string, string?> { ["PYTHONPATH"] = "/tmp/evil" }));
    }

    [Fact]
    public async Task ScriptExecutionService_InjectsEnv_ProtectsReserved_And_MasksSecrets()
    {
        var service = new ScriptExecutionService();
        var inputDir = Path.Combine(_tempDir, "in");
        Directory.CreateDirectory(inputDir);

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["TARGET_MONTH"] = "2026-04",
            ["API_TOKEN"] = "tok_live_987654321",
            ["DECISION_INPUT_FOLDER"] = "C:\\hijacked"
        };

        var script = """
            Write-Host "month=$env:TARGET_MONTH token=$env:API_TOKEN folder=$env:DECISION_INPUT_FOLDER"
            [PSCustomObject]@{
                month = $env:TARGET_MONTH
                tokenLen = ($env:API_TOKEN).Length
                folderMatches = ($env:DECISION_INPUT_FOLDER -eq $InputFolder)
            }
            """;

        var result = await service.RunPreprocessAsync(
            engine: "powershell",
            script: script,
            inputFolder: inputDir,
            inputFiles: [],
            environmentVariables: env,
            secretValues: ["tok_live_987654321"]);

        Assert.True(result.Success, result.ErrorMessage);
        var record = Assert.Single(result.Records);
        Assert.Equal("2026-04", record["month"]?.ToString());
        Assert.Equal("18", record["tokenLen"]?.ToString());
        Assert.Equal("True", record["folderMatches"]?.ToString(), ignoreCase: true);

        // Secret value must be masked in stdout and logs.
        Assert.DoesNotContain("tok_live_987654321", result.Stdout);
        Assert.Contains("token=***", result.Stdout);
        Assert.All(result.Logs, line => Assert.DoesNotContain("tok_live_987654321", line));
    }

    [Fact]
    public async Task ScriptExecutionService_MasksMultilineJsonEscapedAndOutputRecordSecrets()
    {
        var service = new ScriptExecutionService();
        var inputDir = Path.Combine(_tempDir, "in-mask");
        Directory.CreateDirectory(inputDir);

        var pemSecret = "-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG9w0BAQE\n9f8e7d6c5b4a3210secretline\n-----END PRIVATE KEY-----";
        var plusSecret = "tok+live<123>&secret\"quoted";
        var connectorSettings = new System.Text.Json.Nodes.JsonObject
        {
            ["token"] = plusSecret,
            ["pem"] = pemSecret
        }.ToJsonString();

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PEM_KEY"] = pemSecret,
            ["PLUS_SECRET"] = plusSecret,
            ["CONNECTOR_SETTINGS"] = connectorSettings
        };

        var script = """
            import os, sys
            print("PEM_START")
            print(os.environ["PEM_KEY"])
            print("CONNECTOR=" + os.environ["CONNECTOR_SETTINGS"])
            print("ERR=" + os.environ["CONNECTOR_SETTINGS"], file=sys.stderr)
            output_records = [{
                "msg": "leaked " + os.environ["PLUS_SECRET"],
                "nested": {"key": os.environ["PEM_KEY"], "escaped": os.environ["CONNECTOR_SETTINGS"]},
                "items": [os.environ["PLUS_SECRET"], 42]
            }]
            """;

        var result = await service.RunPreprocessAsync(
            engine: "python",
            script: script,
            inputFolder: inputDir,
            inputFiles: [],
            environmentVariables: env,
            secretValues: [pemSecret, plusSecret]);

        Assert.True(result.Success, result.ErrorMessage);

        // Multiline PEM body lines and default JSON-escaped (\u002B, \u003C, \u0026) forms must be masked in stdout and logs.
        var leakedFragments = new[]
        {
            "MIIEvQIBADANBgkqhkiG9w0BAQE",
            "9f8e7d6c5b4a3210secretline",
            "tok+live",
            "tok\\u002Blive",
            "123\\u003E"
        };
        foreach (var fragment in leakedFragments)
        {
            Assert.DoesNotContain(fragment, result.Stdout ?? string.Empty);
            Assert.All(result.Logs, line => Assert.DoesNotContain(fragment, line));
        }

        // Output records from out.json must also have secrets masked while preserving numeric types.
        var record = Assert.Single(result.Records);
        var recordJson = JsonSerializer.Serialize(record);
        foreach (var fragment in leakedFragments)
        {
            Assert.DoesNotContain(fragment, recordJson);
        }
        Assert.Contains("***", record["msg"]?.ToString());
        var items = Assert.IsAssignableFrom<IList<object?>>(record["items"]);
        Assert.Equal("***", items[0]?.ToString());
        Assert.Equal(42L, items[1]);
    }

    [Fact]
    public async Task PipelineExecutionService_ResolvesPlainAndSecretEnv_InPreprocess()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var pipelinesDir = Path.Combine(_tempDir, "pipelines");
        var secretsFile = Path.Combine(_tempDir, "pipeline-secrets.json");
        var inputDir = Path.Combine(_tempDir, "input");
        Directory.CreateDirectory(inputDir);

        var profileStore = new DecisionProfileStore(profilesDir);
        var pipelineStore = new PipelineStore(pipelinesDir);
        var secretStore = new PipelineSecretStore(secretsFile);
        var backend = new MockDecisionBackend();
        var exec = new DecisionExecutionService(profileStore, backend, backend);
        var service = new PipelineExecutionService(
            profileStore,
            exec,
            pipelineStore,
            new PipelineRunStore(Path.Combine(_tempDir, "runs")),
            new ScriptExecutionService(),
            secretStore: secretStore);

        secretStore.SetSecret("monthly/report", "REPORT_KEY", "secret-val-xyz");

        var pipeline = new PipelineDefinition
        {
            Id = "report",
            Name = "Monthly Report",
            ProfileKey = "demo/profile",
            Env =
            [
                new PipelineEnvVarDef { Name = "TARGET_MONTH", Value = "2026-04" },
                new PipelineEnvVarDef { Name = "REPORT_KEY", Secret = true }
            ],
            Input = new PipelineInputConfig { SourceType = "folder", FolderPath = inputDir },
            Preprocess = new PipelinePreprocessConfig
            {
                Enabled = true,
                Engine = "powershell",
                Script = """
                    Write-Host "using $env:REPORT_KEY"
                    [PSCustomObject]@{ month = $env:TARGET_MONTH; hasKey = [bool]$env:REPORT_KEY }
                    """
            }
        };

        var preview = await service.PreprocessAsync(pipeline, pipelineKey: "monthly/report");
        Assert.True(preview.Success, preview.ErrorMessage);
        var rec = Assert.Single(preview.Records);
        Assert.Equal("2026-04", rec.Fields["month"]?.ToString());
        Assert.Equal("True", rec.Fields["hasKey"]?.ToString(), ignoreCase: true);
        Assert.All(preview.Logs, l => Assert.DoesNotContain("secret-val-xyz", l.Message));
    }

    [Fact]
    public async Task PortableExporter_WarnsWhenSecretEnvIsDefined_AndOmitsSecretValues()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var pipelinesDir = Path.Combine(_tempDir, "pipelines");
        var outDir = Path.Combine(_tempDir, "out");
        var profileStore = new DecisionProfileStore(profilesDir);
        var pipelineStore = new PipelineStore(pipelinesDir);

        profileStore.SaveProfile("demo/check", new DecisionProfile
        {
            Id = "check",
            Name = "Check",
            PrimaryQuestion = "ok",
            Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "ok", Instructions = "Is it ok?" }],
            Routes = [new DecisionRouteDef { Id = "pass", Label = "Pass", Condition = new DecisionRouteCondition { IsDefault = true } }]
        });

        pipelineStore.SavePipeline("demo/env-pipe", new PipelineDefinition
        {
            Id = "env-pipe",
            Name = "Env Pipe",
            ProfileKey = "demo/check",
            Env =
            [
                new PipelineEnvVarDef { Name = "TARGET_MONTH", Value = "2026-04" },
                new PipelineEnvVarDef { Name = "API_SECRET", Secret = true }
            ]
        });

        var exporter = new PipelinePortableExporter(profileStore, pipelineStore);
        var analysis = exporter.Analyze("demo/env-pipe");
        Assert.Contains(analysis.Warnings, w => w.Code == "SECRET_ENV_REQUIRED" && w.Message.Contains("API_SECRET"));

        var exported = await exporter.ExportAsync("demo/env-pipe", new PortableExportOptions
        {
            OutputDirectory = outDir,
            IncludeRuntime = false,
            CreateZip = false
        });
        var exportedPipelineJson = File.ReadAllText(Path.Combine(exported.OutputDirectory, "pipelines", "demo", "env-pipe.pipeline.json"));
        Assert.Contains("TARGET_MONTH", exportedPipelineJson);
        Assert.Contains("API_SECRET", exportedPipelineJson);
    }

    [Fact]
    public async Task ChatAndMcp_AcceptPlainEnv_RejectSecretValue_And_GuideMentionsEnv()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var profileStore = new DecisionProfileStore(profilesDir);
        var backend = new MockDecisionBackend();
        var host = new McpServerHost(
            profileStore,
            new DecisionExecutionService(profileStore, backend, backend),
            defaultMode: "mock",
            chatMode: true);

        var guideResp = await host.HandleMessageAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 0,
            method = "tools/call",
            @params = new { name = "get_authoring_guide", arguments = new { } }
        }));
        Assert.NotNull(guideResp);
        Assert.Contains("env", guideResp!);

        // Valid env proposal (plain value + secret without value) succeeds.
        var okReq = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new
            {
                name = "propose_decision_pipeline",
                arguments = new
                {
                    pipelineKey = "env/chat-test",
                    summary = "Add TARGET_MONTH and API_TOKEN",
                    pipeline = new
                    {
                        id = "chat-test",
                        name = "Chat Test",
                        profileKey = "demo/profile",
                        env = new object[]
                        {
                            new { name = "TARGET_MONTH", value = "2026-04", note = "Target month" },
                            new { name = "API_TOKEN", secret = true }
                        }
                    }
                }
            }
        });
        var okResp = await host.HandleMessageAsync(okReq);
        Assert.NotNull(okResp);
        using (var doc = JsonDocument.Parse(okResp!))
        {
            var result = doc.RootElement.GetProperty("result");
            Assert.False(result.GetProperty("isError").GetBoolean());
            var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
            Assert.Contains("\"proposed\":true", text);
        }

        // Proposal with a value on a secret variable must be rejected.
        var badReq = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/call",
            @params = new
            {
                name = "propose_decision_pipeline",
                arguments = new
                {
                    pipelineKey = "env/chat-test",
                    summary = "Leak secret",
                    pipeline = new
                    {
                        id = "chat-test",
                        name = "Chat Test",
                        profileKey = "demo/profile",
                        env = new object[]
                        {
                            new { name = "API_TOKEN", value = "leaked-secret", secret = true }
                        }
                    }
                }
            }
        });
        var badResp = await host.HandleMessageAsync(badReq);
        Assert.NotNull(badResp);
        using (var doc = JsonDocument.Parse(badResp!))
        {
            Assert.True(doc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        }
    }

    [Fact]
    public void PipelineSecretStore_NormalizesDuplicateSlashesAndSuffix_AndMovesOrDeletesNormalizedFolders()
    {
        Assert.Equal("ops/job", PipelineSecretStore.NormalizePipelineKey("  /ops//job.pipeline.json/ "));
        Assert.Equal("ops/sub/job", PipelineSecretStore.NormalizePipelineKey(@"ops\\sub\job.PIPELINE.JSON"));
        Assert.Equal(string.Empty, PipelineSecretStore.NormalizePipelineKey("/.pipeline.json/"));

        var secretsPath = Path.Combine(_tempDir, "pipeline-secrets-norm.json");
        File.WriteAllText(secretsPath, """
            {
              "version": 1,
              "pipelines": {
                "ops//job.pipeline.json": { "TOKEN_A": "plain:alpha" },
                "ops/job": { "TOKEN_B": "plain:beta" }
              }
            }
            """);
        var store = new PipelineSecretStore(secretsPath);
        var loaded = store.GetSecrets("ops/job");
        Assert.Equal("alpha", loaded["TOKEN_A"]);
        Assert.Equal("beta", loaded["TOKEN_B"]);

        store.MoveFolder("ops//", "archive//ops/");
        Assert.Empty(store.GetSecrets("ops/job"));
        Assert.Equal("alpha", store.GetSecrets("archive/ops/job")["TOKEN_A"]);

        store.DeleteFolder("archive//ops");
        Assert.Empty(store.GetSecrets("archive/ops/job"));
    }

    [Fact]
    public async Task ShortKeyScriptTestAndFolderOps_ResolveAndMoveSecrets()
    {
        var profilesDir = Path.Combine(_tempDir, "profiles");
        var secretsFile = Path.Combine(_tempDir, "pipeline-secrets.json");
        var settingsFile = Path.Combine(_tempDir, "settings.json");
        Directory.CreateDirectory(profilesDir);

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ProfilesDir", profilesDir)
                .UseSetting("SettingsFile", settingsFile)
                .UseSetting("PipelineSecretsFile", secretsFile)
                .UseSetting("HistoryFile", Path.Combine(_tempDir, "history.jsonl")));
        using var client = factory.CreateClient();

        using (var saveRes = await client.PutAsJsonAsync("/api/pipelines/ops/job", new
        {
            id = "job",
            name = "Ops Job",
            profileKey = "demo/profile",
            env = new object[] { new { name = "MY_SECRET_TOKEN", secret = true } }
        }))
        {
            saveRes.EnsureSuccessStatusCode();
        }

        using (var secRes = await client.PutAsJsonAsync("/api/pipelines/secrets/ops/job", new
        {
            updates = new Dictionary<string, string?> { ["MY_SECRET_TOKEN"] = "top-secret-xyz-999" },
            keepSecretNames = new[] { "MY_SECRET_TOKEN" }
        }))
        {
            secRes.EnsureSuccessStatusCode();
        }

        // Script test with short key "job" (instead of "ops/job") must still resolve the secret and mask it.
        using (var testRes = await client.PostAsJsonAsync("/api/pipelines/script-test", new
        {
            kind = "preprocess",
            engine = "python",
            pipelineKey = "job",
            script = "import os\nv = os.environ.get('MY_SECRET_TOKEN', '')\noutput_records = [{'ok': v == 'top-secret-xyz-999', 'len': len(v), 'echo': v}]"
        }))
        {
            testRes.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await testRes.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.True(root.GetProperty("success").GetBoolean(), root.ToString());
            var rec = root.GetProperty("sampleRecords")[0];
            Assert.True(rec.GetProperty("ok").GetBoolean(), root.ToString());
            Assert.Equal("***", rec.GetProperty("echo").GetString());
        }

        // Folder rename with duplicate slashes must move secrets cleanly.
        using (var renRes = await client.PostAsJsonAsync("/api/pipeline-folders/rename", new
        {
            sourcePath = "ops//",
            targetPath = "team//ops"
        }))
        {
            renRes.EnsureSuccessStatusCode();
        }
        var secretStore = new PipelineSecretStore(secretsFile);
        Assert.Empty(secretStore.GetSecretNames("ops/job"));
        Assert.Equal("top-secret-xyz-999", secretStore.GetSecrets("team/ops/job")["MY_SECRET_TOKEN"]);

        // Folder delete with duplicate slashes must delete secrets cleanly.
        using (var delRes = await client.DeleteAsync("/api/pipeline-folders?path=team//ops&recursive=true"))
        {
            delRes.EnsureSuccessStatusCode();
        }
        Assert.Empty(secretStore.GetSecretNames("team/ops/job"));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
