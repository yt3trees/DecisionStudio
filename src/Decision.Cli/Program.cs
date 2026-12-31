using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Guard;
using Decision.Core.Models;
using Decision.Core.Portable;
using Decision.Core.Storage;

// Before anything else: the hook reads JSON from stdin and must print nothing but JSON.
if (args.Length > 0 && args[0].Equals(GuardRegistration.HookName, StringComparison.OrdinalIgnoreCase))
{
    await GuardHookCli.RunAsync(args);
}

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
int? intervalMinutes = null;
string? formatArg = null;
double? thresholdArg = null;
string? targetProfile = null;
var dryRun = false;
var allowScripts = false;
var exactKey = false;
string? outputArg = null;
string? inputArg = null;
string? aiEngineArg = null;
string? bundleArg = null;
string? exportOutArg = null;
string? approveArg = null;
var approveAll = false;
var recheckAll = false;
var assumeYes = false;
var definitionsOnly = false;
var noTests = false;
var includeInputSamples = false;
var noZip = false;
var positionals = new List<string>();

for (var i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--interval-minutes" when command == "pipeline-schedule":
            if (++i >= args.Length || !int.TryParse(args[i], out var minutes) || minutes is < 1 or > 10080)
            {
                Console.Error.WriteLine("Error: --interval-minutes requires an integer from 1 to 10080.");
                return 2;
            }
            intervalMinutes = minutes;
            break;
        case "--format" when command == "pipeline-schedule":
            if (++i >= args.Length)
            {
                Console.Error.WriteLine("Error: --format requires windows, launchd, or posix.");
                return 2;
            }
            formatArg = args[i].Trim().ToLowerInvariant();
            if (formatArg is not ("windows" or "launchd" or "posix"))
            {
                Console.Error.WriteLine("Error: --format must be windows, launchd, or posix.");
                return 2;
            }
            break;
        case "--input" when i + 1 < args.Length:
            inputArg = args[++i];
            break;
        case "--ai-engine" when i + 1 < args.Length:
            aiEngineArg = args[++i];
            break;
        case "--bundle" when i + 1 < args.Length:
            bundleArg = args[++i];
            break;
        case "--out" when i + 1 < args.Length:
            exportOutArg = args[++i];
            break;
        case "--approve" when i + 1 < args.Length:
            approveArg = args[++i];
            break;
        case "--approve-all":
            approveAll = true;
            break;
        case "--recheck-all":
            recheckAll = true;
            break;
        case "--yes" or "-y":
            assumeYes = true;
            break;
        case "--definitions-only":
            definitionsOnly = true;
            break;
        case "--no-tests":
            noTests = true;
            break;
        case "--include-input-samples":
            includeInputSamples = true;
            break;
        case "--no-zip":
            noZip = true;
            break;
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
        case "--threshold":
            if (++i >= args.Length
                || !double.TryParse(args[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var th)
                || !double.IsFinite(th)
                || th is < 0 or > 1)
            {
                Console.Error.WriteLine("Error: --threshold requires a number between 0 and 1.");
                return 2;
            }
            thresholdArg = th;
            break;
        case "--profile" or "-p" when i + 1 < args.Length:
            targetProfile = args[++i];
            break;
        case "--dry-run":
            dryRun = true;
            break;
        case "--exact-key":
            exactKey = true;
            break;
        case "--allow-scripts":
            allowScripts = true;
            break;
        case "--output" or "-o" when i + 1 < args.Length:
            outputArg = args[++i];
            break;
        default:
            if (!args[i].StartsWith('-'))
            {
                positionals.Add(args[i]);
                if (targetProfile is null)
                {
                    targetProfile = args[i];
                }
            }
            break;
    }
}

// ポータブル版の実行は、インストール済みアプリの設定やプロファイルのフォルダを一切使わない。
// そのため、設定ストアなどを作る前に、bundle 基準の別構成で処理する
if (command == "portable-run")
{
    return await PortableCli.RunAsync(bundleArg, positionals, inputArg, aiEngineArg, assumeYes, modeArg ?? "live", recheckAll);
}

var profilesDir = ProfilesPathResolver.Resolve(profilesDirArg);
var pipelinesDir = pipelinesDirArg ?? PipelineStore.DefaultDirectoryFor(profilesDir);
var pipelineRunsDir = PipelineRunStore.DefaultDirectoryFor(profilesDir);
var store = new DecisionProfileStore(profilesDir);
var pipelineStore = new PipelineStore(pipelinesDir);
var pipelineRunStore = new PipelineRunStore(pipelineRunsDir);
var scriptService = new ScriptExecutionService();
var settingsStore = new UserSettingsStore();
await using var liveBackend = RoutingDecisionBackend.CreateDefault(settingsStore);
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
        if (!string.IsNullOrWhiteSpace(aiEngineArg) && !PipelineAiEngines.IsKnown(aiEngineArg))
        {
            Console.Error.WriteLine("Error: --ai-engine must be claude or copilot.");
            return 2;
        }

        if (exactKey && !string.Equals(pipelineStore.ResolvePipelineKey(targetProfile), targetProfile, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"Error: No saved pipeline at exact key: {targetProfile}");
            return 2;
        }
        var runRequest = new PipelineRunRequest
        {
            PipelineKey = targetProfile,
            Mode = mode,
            ThresholdOverride = thresholdArg,
            DryRun = dryRun,
            AutoRunPostActions = !dryRun,
            AllowAutoScripts = allowScripts,
            RecheckAll = recheckAll,
            // Registered tasks always pass --exact-key; a person typing the command does not.
            Scheduled = exactKey,
            AiEngineOverride = string.IsNullOrWhiteSpace(aiEngineArg) ? null : aiEngineArg.Trim().ToLowerInvariant()
        };

        var needsDefinition = !string.IsNullOrWhiteSpace(inputArg) || approveAll;
        if (needsDefinition)
        {
            var doc = pipelineStore.GetPipeline(targetProfile);
            if (doc is null)
            {
                Console.Error.WriteLine($"Error: Pipeline not found: {targetProfile}");
                return 1;
            }

            // 保存済みの定義は変えず、複製に入力フォルダを反映して渡す (プロファイルはキーで引くので影響しない)
            var clone = PipelineStore.CloneDefinition(doc.Pipeline);
            if (!string.IsNullOrWhiteSpace(inputArg) && PortableConnectors.IsConnectorInput(clone.Input))
            {
                // コネクタ入力はフォルダ入力に変えない。Excel だけはブックを差し替えられる
                var workbook = Path.GetFullPath(inputArg.Trim().Trim('"'));
                if (!PortableConnectors.IsExcel(clone.Input.Connector))
                {
                    Console.Error.WriteLine($"Error: This pipeline reads through the connector '{clone.Input.Connector?.Id}', so --input cannot be used.");
                    return 2;
                }
                if (!File.Exists(workbook) || !PortableConnectors.IsWorkbook(workbook))
                {
                    Console.Error.WriteLine($"Error: --input must be an existing workbook (.xlsx / .xlsm) for an Excel input: {workbook}");
                    return 2;
                }
                var dataRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(pipelineStore.RootDirectory)))!;
                PortableConnectors.RedirectWorkbook(clone, dataRoot, workbook);
            }
            else if (!string.IsNullOrWhiteSpace(inputArg))
            {
                clone.Input.FolderPath = Path.GetFullPath(inputArg.Trim().Trim('"'));
                clone.Input.FilePaths = [];
                if (!string.Equals(clone.Input.SourceType, "script", StringComparison.OrdinalIgnoreCase))
                {
                    clone.Input.SourceType = "folder";
                }
            }

            runRequest.Pipeline = clone;
            var approved = new List<string>();
            if (approveAll)
            {
                approved.AddRange(PortablePipelineWalker.AllActions(clone).Select(a => a.Id));
            }
            if (!string.IsNullOrWhiteSpace(approveArg))
            {
                approved.AddRange(approveArg.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
            if (approved.Count > 0)
            {
                runRequest.ApprovedActionIds = approved.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
        }
        else if (!string.IsNullOrWhiteSpace(approveArg))
        {
            runRequest.ApprovedActionIds = approveArg.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }

        var result = await pipelineService.ExecutePipelineAsync(runRequest);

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

        var mode = modeArg?.ToLowerInvariant() ?? "mock";
        if (mode is not ("mock" or "live"))
        {
            Console.Error.WriteLine("Error: --mode must be mock or live.");
            return 2;
        }
        try
        {
            targetProfile = PipelineStore.ValidateAndNormalizeKey(targetProfile);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        var format = formatArg ?? (OperatingSystem.IsWindows() ? "windows" : "launchd");
        var exe = Environment.ProcessPath ?? (OperatingSystem.IsWindows() ? "Decision.Cli.exe" : "Decision.Cli");
        var isDotnetHost = Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        var cliDllPath = isDotnetHost ? typeof(Program).Assembly.Location : null;
        var cliExe = isDotnetHost ? null : exe;
        var workingDir = Directory.GetCurrentDirectory();

        if (format == "windows")
        {
            var psSnippet = ScheduleTemplateBuilder.BuildWindowsPowerShellSchedule(
                targetProfile,
                mode,
                allowScripts,
                exactKey,
                store.RootDirectory,
                pipelineStore.RootDirectory,
                workingDir,
                exe,
                cliDllPath,
                intervalMinutes);
            Console.WriteLine(psSnippet);
            return 0;
        }

        var posixCmd = ScheduleTemplateBuilder.BuildPosixRunCommand(
            targetProfile,
            mode,
            allowScripts,
            exactKey,
            store.RootDirectory,
            pipelineStore.RootDirectory,
            cliExe,
            cliProject: null,
            cliDllPath: cliDllPath,
            outputPath: ScheduleTemplateBuilder.BuildPosixDefaultOutputPath(targetProfile));

        if (format == "posix")
        {
            Console.WriteLine(posixCmd);
            return 0;
        }

        var label = ScheduleTemplateBuilder.LaunchdLabel(targetProfile);
        var plistPath = ScheduleTemplateBuilder.LaunchdPlistPath(targetProfile);
        var sched = new PipelineScheduleConfig
        {
            Enabled = true,
            IntervalMinutes = intervalMinutes ?? 1440,
            Mode = mode,
            AllowAutoScripts = allowScripts
        };
        var calendar = intervalMinutes is null ? new LaunchdCalendarSchedule(Hour: 9, Minute: 0) : null;
        var plist = ScheduleTemplateBuilder.BuildLaunchdPlist(
            targetProfile,
            sched,
            store.RootDirectory,
            pipelineStore.RootDirectory,
            workingDir,
            cliExe,
            cliProject: null,
            cliDllPath: cliDllPath,
            dotnetExe: isDotnetHost ? exe : null,
            calendarSchedule: calendar);
        var posixScheduleCmd = ScheduleTemplateBuilder.BuildPosixRunCommand(
            targetProfile,
            mode,
            allowScripts,
            exactKey,
            store.RootDirectory,
            pipelineStore.RootDirectory,
            cliExe,
            cliProject: null,
            cliDllPath: cliDllPath);
        var cronLine = ScheduleTemplateBuilder.BuildCronLine(posixScheduleCmd, intervalMinutes);

        Console.WriteLine($"# Save the plist below to: {plistPath}");
        Console.WriteLine($"# Manual POSIX run: {posixCmd}");
        Console.WriteLine();
        foreach (var line in ScheduleTemplateBuilder.BuildLaunchctlInstructions(label, plistPath).Split('\n'))
        {
            Console.WriteLine(line.StartsWith('#') ? line : "# " + line);
        }
        if (cronLine is not null)
        {
            Console.WriteLine();
            Console.WriteLine($"# cron alternative: {cronLine}");
        }
        Console.WriteLine();
        Console.WriteLine(plist);
        return 0;
    }

    case "export-pipeline":
    {
        if (string.IsNullOrWhiteSpace(targetProfile))
        {
            Console.Error.WriteLine("Error: pipelineKey is required.");
            return 2;
        }

        return await PortableCli.ExportAsync(store, pipelineStore, targetProfile, exportOutArg, definitionsOnly, noTests, includeInputSamples, noZip);
    }

    default:
        Console.Error.WriteLine($"Unknown command: {command}");
        PrintHelp();
        return 2;
}

static string BuildCsv(PipelineRunResult run)
{
    static string CsvEsc(object? v) => CsvCell.Escape(v);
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
                           [--input <dir>] [--ai-engine claude|copilot] [--approve <id[,id...]>] [--approve-all] [--recheck-all]
  decision-cli pipeline-schedule <pipelineKey> [--mode mock|live] [--allow-scripts] [--interval-minutes 1..10080] [--format windows|launchd|posix]
  decision-cli export-pipeline <pipelineKey> [--out <dir>] [--definitions-only] [--no-tests] [--include-input-samples] [--no-zip]
  decision-cli portable-run --bundle <dir> [<input folder|files...>] [--input <dir>] [--ai-engine claude|copilot] [--yes] [--mode live|mock]

Commands:
  list                 Print the profile folder tree as JSON
  models               List available decision models
  run                  Evaluate one input (text, JSON, or stdin) with a profile
  test                 Run the unit test suite of one profile, or of all profiles
  pipelines            List saved pipelines as JSON
  pipeline-preprocess  Run only preprocessing for a pipeline and print extracted records
  pipeline-run         Execute a pipeline (preprocess -> decision -> post-actions)
  pipeline-schedule    Print OS scheduler setup (Windows Task Scheduler, macOS launchd plist, or POSIX CLI command; default: daily 09:00)
  export-pipeline      Export one pipeline and its profiles as a self-contained portable folder (+ zip)
  portable-run         Run an exported portable folder (used by its run.cmd; asks which AI to use and for approvals)

Options:
  --profiles, -d   Profiles directory (default: auto-detected 'profiles' folder)
  --pipelines      Pipelines directory (default: sibling 'pipelines' folder)
  --exact-key      Require the full saved pipeline key without falling back to a matching id.
  --text, -t       Text input to evaluate
  --json, -j       JSON input to evaluate (instead of --text)
  --mode, -m       live (GitHub Copilot SDK) or mock (offline); also set via DECISION_MODE
  --threshold      Override the profile's gate threshold (0.0-1.0)
  --dry-run        Preview targets without running AI decisions
  --allow-scripts  Allow configured post-action scripts to execute unattended
  --output, -o     Write pipeline-run output (.json, .csv, or .xlsx)
  --input          pipeline-run / portable-run: read this folder instead of the pipeline's input folder (Excel input: a workbook)
  --ai-engine      Run every llm / agent post-action on claude or copilot (instead of each step's own engine)
  --approve        pipeline-run: approve these post-action ids (comma separated) that require confirmation
  --recheck-all    pipeline-run / portable-run: with input.newOnly, judge the items judged before too
  --approve-all    pipeline-run: approve every post-action that requires confirmation (scripts, agents and connectors run)
  --out            export-pipeline: output folder (default: <data folder>/exports/<id>-portable-<timestamp>)
  --definitions-only  export-pipeline: do not bundle Decision.Cli.exe (the recipient needs the app or DECISION_CLI_PATH)
  --no-tests       export-pipeline: leave out the profiles' unit tests
  --include-input-samples  export-pipeline: copy the original input folder's files into input/ (may hold sensitive data)
  --no-zip         export-pipeline: do not create the .zip
  --bundle         portable-run: the exported folder (has portable.json)
  --yes, -y        portable-run: approve every post-action that requires confirmation without asking
""");
}
