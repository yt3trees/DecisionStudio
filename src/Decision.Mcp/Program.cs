using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Storage;
using Decision.Mcp;

string? profilesArg = null;
string? pipelinesArg = null;
var defaultMode = Environment.GetEnvironmentVariable("DECISION_MODE") ?? "live";
var chatMode = false;
string? chatAttachments = null;
var chatAllowed = new List<string>();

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
    else if (args[i] is "--chat-attachments" && i + 1 < args.Length)
    {
        chatAttachments = args[++i];
    }
    else if (args[i] is "--chat-allow" && i + 1 < args.Length)
    {
        chatAllowed.Add(args[++i]);
    }
    else if (args[i] is "--chat")
    {
        chatMode = true;
    }
}

var profilesDir = ProfilesPathResolver.Resolve(profilesArg);
var pipelinesDir = pipelinesArg ?? PipelineStore.DefaultDirectoryFor(profilesDir);
var pipelineRunsDir = PipelineRunStore.DefaultDirectoryFor(profilesDir);
var store = new DecisionProfileStore(profilesDir);
var pipelineStore = new PipelineStore(pipelinesDir);
var pipelineRunStore = new PipelineRunStore(pipelineRunsDir);
var scriptService = new ScriptExecutionService();
var settingsStore = new UserSettingsStore();
await using var liveBackend = RoutingDecisionBackend.CreateDefault(settingsStore);
var service = new DecisionExecutionService(store, liveBackend);
var pipelineService = new PipelineExecutionService(store, service, pipelineStore, pipelineRunStore, scriptService);
var server = new McpServerHost(store, service, defaultMode, pipelineStore, pipelineService, pipelineRunStore, chatMode, chatAttachments, chatAllowed);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

// MCP messages are UTF-8 JSON. Console.In/Out use the console code page on Windows (e.g. CP932),
// which corrupts non-ASCII text such as Japanese profile names.
var utf8 = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
using var stdin = new StreamReader(Console.OpenStandardInput(), utf8);
await using var stdout = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
await server.RunStdioLoopAsync(stdin, stdout, cts.Token);
