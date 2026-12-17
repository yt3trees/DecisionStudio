using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Storage;
using Decision.Mcp;

string? profilesArg = null;
string? pipelinesArg = null;
var defaultMode = Environment.GetEnvironmentVariable("DECISION_MODE") ?? "live";

for (var i = 0; i < args.Length; i++)
{
    if (args[i] is "--profiles" or "-d" && i + 1 < args.Length)
    {
        profilesArg = args[++i];
    }
    else if (args[i] is "--pipelines" && i + 1 < args.Length)
    {
        pipelinesArg = args[++i];
    }
    else if (args[i] is "--mode" or "-m" && i + 1 < args.Length)
    {
        defaultMode = args[++i];
    }
}

var profilesDir = ProfilesPathResolver.Resolve(profilesArg);
var pipelinesDir = pipelinesArg ?? PipelineStore.DefaultDirectoryFor(profilesDir);
var pipelineRunsDir = PipelineRunStore.DefaultDirectoryFor(profilesDir);
var store = new DecisionProfileStore(profilesDir);
var pipelineStore = new PipelineStore(pipelinesDir);
var pipelineRunStore = new PipelineRunStore(pipelineRunsDir);
var scriptService = new ScriptExecutionService();
await using var liveBackend = new CopilotDecisionBackend();
var service = new DecisionExecutionService(store, liveBackend);
var pipelineService = new PipelineExecutionService(store, service, pipelineStore, pipelineRunStore, scriptService);
var server = new McpServerHost(store, service, defaultMode, pipelineStore, pipelineService, pipelineRunStore);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

await server.RunStdioLoopAsync(Console.In, Console.Out, cts.Token);
