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
string? textArg = null;
string? jsonArg = null;
string? modeArg = null;
double? thresholdArg = null;
string? targetProfile = null;

for (var i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--profiles" or "-d" when i + 1 < args.Length:
            profilesDirArg = args[++i];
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
        default:
            if (!args[i].StartsWith('-') && targetProfile is null)
            {
                targetProfile = args[i];
            }
            break;
    }
}

var profilesDir = ProfilesPathResolver.Resolve(profilesDirArg);
var store = new DecisionProfileStore(profilesDir);
await using var liveBackend = new CopilotDecisionBackend();
var service = new DecisionExecutionService(store, liveBackend);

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

    default:
        Console.Error.WriteLine($"Unknown command: {command}");
        PrintHelp();
        return 2;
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

Commands:
  list     Print the profile folder tree as JSON
  models   List available decision models
  run      Evaluate one input (text, JSON, or stdin) with a profile
  test     Run the unit test suite of one profile, or of all profiles

Options:
  --profiles, -d   Profiles directory (default: auto-detected 'profiles' folder)
  --text, -t       Text input to evaluate
  --json, -j       JSON input to evaluate (instead of --text)
  --mode, -m       live (GitHub Copilot SDK) or mock (offline); also set via DECISION_MODE
  --threshold      Override the profile's gate threshold (0.0-1.0)
""");
}
