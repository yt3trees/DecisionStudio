using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;

var jsonOptions = new JsonSerializerOptions
{
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
};

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    PrintHelp();
    return 0;
}

var command = args[0].ToLowerInvariant();
string? profilesDirArg = null;
string? pipelinesDirArg = null;
string? textArg = null;
string? jsonArg = null;
string? modeArg = null;
double? thresholdArg = null;
string? targetProfile = null;
var dryRun = false;
var allowScripts = false;
string? outputArg = null;

for (var i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--profiles" or "-d" when i + 1 < args.Length:
            profilesDirArg = args[++i];
            break;
        case "--pipelines" when i + 1 < args.Length:
            pipelinesDirArg = args[++i];
            break;
        case "--text" or "-t" when i + 1 < args.Length:
            textArg = args[++i];
            break;
        case "--json" or "-j" when i + 1 < args.Length:
            jsonArg = args[++i];
            break;
        case "--mode" or "-m" when i + 1 < args.Length:
            modeArg = args[++i];
            break;
        case "--threshold" when i + 1 < args.Length && double.TryParse(args[i + 1], out var th):
            thresholdArg = th;
            i++;
            break;
        case "--profile" or "-p" when i + 1 < args.Length:
            targetProfile = args[++i];
            break;
        case "--dry-run":
            dryRun = true;
            break;
        case "--allow-scripts":
            allowScripts = true;
            break;
        case "--output" or "-o" when i + 1 < args.Length:
            outputArg = args[++i];
            break;
        default:
            if (!args[i].StartsWith('-') && targetProfile is null)
            {
                targetProfile = args[i];
            }
            break;
    }
}

var profilesDir = ProfilesPathResolver.Resolve(profilesDirArg);
var pipelinesDir = pipelinesDirArg ?? PipelineStore.DefaultDirectoryFor(profilesDir);
var pipelineRunsDir = PipelineRunStore.DefaultDirectoryFor(profilesDir);
var store = new DecisionProfileStore(profilesDir);
var pipelineStore = new PipelineStore(pipelinesDir);
var pipelineRunStore = new PipelineRunStore(pipelineRunsDir);
var scriptService = new ScriptExecutionService();
var settingsStore = new UserSettingsStore();
await using var liveBackend = new RoutingDecisionBackend(new CopilotDecisionBackend(), new JevDecisionBackend(settingsStore.GetJevApiKey), settingsStore.Load);
var service = new DecisionExecutionService(store, liveBackend);
var pipelineService = new PipelineExecutionService(store, service, pipelineStore, pipelineRunStore, scriptService);

switch (command)
{
    case "list":
    {
        var tree = store.GetTree();
        Console.WriteLine(JsonSerializer.Serialize(tree, jsonOptions));
        return 0;
    }

    case "models":
    {
        var mode = modeArg ?? "live";
        var models = await service.ListModelsAsync(mode);
        Console.WriteLine(JsonSerializer.Serialize(models, jsonOptions));
        return 0;
    }

    case "run":
    {
        if (string.IsNullOrWhiteSpace(targetProfile))
        {
            Console.Error.WriteLine("Error: profileId is required. Example: decision-cli run security/agent-safety-gate --text \"...\"");
            return 2;
        }

        var contextKind = !string.IsNullOrWhiteSpace(jsonArg) ? "json" : "text";
        var contextText = !string.IsNullOrWhiteSpace(jsonArg) ? jsonArg! : (textArg ?? string.Empty);
        if (string.IsNullOrEmpty(contextText) && Console.IsInputRedirected)
        {
            contextText = await Console.In.ReadToEndAsync();
        }

        var mode = modeArg ?? Environment.GetEnvironmentVariable("DECISION_MODE") ?? "live";
        var result = await service.ExecuteProfileAsync(
            targetProfile,
            new DecisionExecutionRequest
            {
                ContextKind = contextKind,
                ContextText = contextText,
                Mode = mode,
                ThresholdOverride = thresholdArg
            });

        Console.WriteLine(JsonSerializer.Serialize(result, jsonOptions));
        return string.IsNullOrEmpty(result.ErrorKind) ? 0 : 1;
    }

    case "test":
    {
        var mode = modeArg ?? Environment.GetEnvironmentVariable("DECISION_MODE") ?? "mock";
        if (!string.IsNullOrWhiteSpace(targetProfile))
        {
            var single = await service.RunTestSuiteAsync(targetProfile, mode, thresholdArg);
            Console.WriteLine(JsonSerializer.Serialize(single, jsonOptions));
            return (single.Failed == 0 && single.Errors == 0) ? 0 : 1;
        }

        var all = await service.RunAllTestSuitesAsync(mode);
        Console.WriteLine(JsonSerializer.Serialize(all, jsonOptions));
        var hasFailures = all.Any(r => r.Failed > 0 || r.Errors > 0);
        return hasFailures ? 1 : 0;
    }

    case "pipelines":
    {
        var list = pipelineStore.ListAllPipelines().Select(d => new
        {
            pipelineKey = d.PipelineKey,
            id = d.Pipeline.Id,
            name = d.Pipeline.Name,
            profileKey = d.Pipeline.ProfileKey,
            sourceType = d.Pipeline.Input.SourceType,
            preprocessEnabled = d.Pipeline.Preprocess.Enabled
        });
        Console.WriteLine(JsonSerializer.Serialize(list, jsonOptions));
        return 0;
    }

    case "pipeline-preprocess":
    {
        if (string.IsNullOrWhiteSpace(targetProfile))
        {
            Console.Error.WriteLine("Error: pipelineKey is required.");
            return 2;
        }

        var doc = pipelineStore.GetPipeline(targetProfile);
        if (doc is null)
        {
            Console.Error.WriteLine($"Error: Pipeline not found: {targetProfile}");
            return 1;
        }

        var preResult = await pipelineService.PreprocessAsync(doc.Pipeline);
        Console.WriteLine(JsonSerializer.Serialize(preResult, jsonOptions));
        return preResult.Success ? 0 : 1;
    }

    case "pipeline-run":
    {
        if (string.IsNullOrWhiteSpace(targetProfile))
        {
            Console.Error.WriteLine("Error: pipelineKey is required.");
            return 2;
        }

        var mode = modeArg ?? Environment.GetEnvironmentVariable("DECISION_MODE") ?? "mock";
        var result = await pipelineService.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = targetProfile,
            Mode = mode,
            ThresholdOverride = thresholdArg,
            DryRun = dryRun,
            AutoRunPostActions = !dryRun,
            AllowAutoScripts = allowScripts
        });

        if (!string.IsNullOrWhiteSpace(outputArg))
        {
            var outPath = Path.GetFullPath(outputArg);
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            var ext = Path.GetExtension(outPath).ToLowerInvariant();
            if (ext == ".xlsx")
            {
                await File.WriteAllBytesAsync(outPath, SimpleXlsxExporter.ExportPipelineRun(result));
            }
            else if (ext == ".csv")
            {
                await File.WriteAllTextAsync(outPath, BuildCsv(result), new UTF8Encoding(true));
            }
            else
            {
                await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(result, jsonOptions), new UTF8Encoding(false));
            }
        }

        Console.WriteLine(JsonSerializer.Serialize(result, jsonOptions));
        return string.IsNullOrEmpty(result.ErrorMessage) && result.ErrorCount == 0 ? 0 : 1;
    }

    case "pipeline-schedule":
    {
        if (string.IsNullOrWhiteSpace(targetProfile))
        {
            Console.Error.WriteLine("Error: pipelineKey is required.");
            return 2;
        }

        var mode = modeArg ?? "mock";
        var exe = Environment.ProcessPath ?? "Decision.Cli.exe";
        var scriptFlag = allowScripts ? " --allow-scripts" : string.Empty;
        var psSnippet = $"""
$action = New-ScheduledTaskAction -Execute '{exe}' -Argument 'pipeline-run "{targetProfile}" --mode {mode}{scriptFlag}'
$trigger = New-ScheduledTaskTrigger -Daily -At 09:00
Register-ScheduledTask -TaskName 'DecisionStudio-{targetProfile.Replace('/', '-')}' -Action $action -Trigger $trigger -Description 'Decision Studio pipeline: {targetProfile}'
""";
        Console.WriteLine(psSnippet);
        return 0;
    }

    default:
        Console.Error.WriteLine($"Unknown command: {command}");
        PrintHelp();
        return 2;
}

static string BuildCsv(PipelineRunResult run)
{
    static string CsvEsc(object? v) => $"\"{Convert.ToString(v, CultureInfo.InvariantCulture)?.Replace("\"", "\"\"")}\"";
    var cols = run.Columns.Where(c => !string.Equals(c, "content", StringComparison.OrdinalIgnoreCase) || run.Columns.Count == 1).ToList();
    var headers = new List<string> { "index", "source" };
    headers.AddRange(cols);
    headers.AddRange(run.QuestionColumns.Select(q => q.Name));
    headers.AddRange(["route", "routeLabel", "primaryProbability", "status", "latencyMs"]);

    var sb = new StringBuilder();
    sb.AppendLine(string.Join(",", headers.Select(CsvEsc)));
    foreach (var r in run.Records)
    {
        var vals = new List<string> { r.Index.ToString(CultureInfo.InvariantCulture), CsvEsc(r.Source) };
        foreach (var c in cols)
        {
            var pRec = new PipelineRecord { Fields = r.Fields, Source = r.Source, Index = r.Index, RecordId = r.RecordId };
            vals.Add(CsvEsc(RecordTemplateRenderer.TryResolveValue(pRec, c, out var v) ? RecordTemplateRenderer.FormatValue(v) : string.Empty));
        }
        foreach (var q in run.QuestionColumns)
        {
            var ans = r.Execution?.Answers.FirstOrDefault(a => string.Equals(a.Name, q.Name, StringComparison.OrdinalIgnoreCase));
            vals.Add(CsvEsc(ans?.Value ?? ans?.Level ?? ans?.Probability?.ToString("0.00", CultureInfo.InvariantCulture) ?? string.Empty));
        }
        vals.Add(CsvEsc(r.Execution?.Route));
        vals.Add(CsvEsc(r.Execution?.RouteLabel));
        vals.Add(r.Execution?.PrimaryProbability?.ToString("0.0000", CultureInfo.InvariantCulture) ?? string.Empty);
        vals.Add(CsvEsc(r.Status));
        vals.Add(r.Execution?.LatencyMs.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
        sb.AppendLine(string.Join(",", vals));
    }
    return sb.ToString();
}

static void PrintHelp()
{
    Console.WriteLine("""
Decision Studio CLI
Usage:
  decision-cli list [--profiles <dir>]
  decision-cli models [--mode live|mock]
  decision-cli run <profileKey|profileId> [--text "<text>" | --json "<json>"] [--mode live|mock] [--threshold 0.75]
  decision-cli test [<profileKey|profileId>] [--mode mock|live] [--threshold 0.75]
  decision-cli pipelines [--profiles <dir>] [--pipelines <dir>]
  decision-cli pipeline-preprocess <pipelineKey>
  decision-cli pipeline-run <pipelineKey> [--mode mock|live] [--dry-run] [--allow-scripts] [--output <file.json|.csv|.xlsx>]
  decision-cli pipeline-schedule <pipelineKey> [--mode mock|live] [--allow-scripts]

Commands:
  list                 Print the profile folder tree as JSON
  models               List available decision models
  run                  Evaluate one input (text, JSON, or stdin) with a profile
  test                 Run the unit test suite of one profile, or of all profiles
  pipelines            List saved pipelines as JSON
  pipeline-preprocess  Run only preprocessing for a pipeline and print extracted records
  pipeline-run         Execute a pipeline (preprocess -> decision -> post-actions)
  pipeline-schedule    Print a Windows Task Scheduler PowerShell command for a pipeline

Options:
  --profiles, -d   Profiles directory (default: auto-detected 'profiles' folder)
  --pipelines      Pipelines directory (default: sibling 'pipelines' folder)
  --text, -t       Text input to evaluate
  --json, -j       JSON input to evaluate (instead of --text)
  --mode, -m       live (GitHub Copilot SDK) or mock (offline); also set via DECISION_MODE
  --threshold      Override the profile's gate threshold (0.0-1.0)
  --dry-run        Preview targets without running AI decisions
  --allow-scripts  Allow configured post-action scripts to execute unattended
  --output, -o     Write pipeline-run output (.json, .csv, or .xlsx)
""");
}
