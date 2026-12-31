using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Decision.Core.Chat;

/// <summary>
/// Chat through the GitHub Copilot SDK. The client runs in Empty mode (no built-in features), the only tools
/// are the decision-studio MCP chat tools, and every permission request outside that server is rejected.
/// Sessions stay alive in memory between turns and are resumed by id after a restart.
/// </summary>
public sealed class CopilotChatBackend : IChatAgentBackend, IAsyncDisposable
{
    public const string BackendId = "copilot";

    private static readonly string[] ChatTools = ChatToolNames.AllowedChatTools;

    /// <summary>
    /// The runtime writes a tool result over 20 KB to a temp file and gives the model only a preview. The chat has no tool
    /// that can open that file, and the authoring guide alone is larger, so the limit has to hold every chat tool's result.
    /// </summary>
    public const int MaxToolOutputBytes = 256 * 1024;

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly ConcurrentDictionary<string, LiveSession> _sessions = new();
    private CopilotClient? _client;

    private sealed record LiveSession(CopilotSession Session, string? Model, string? Effort, string McpKey);

    private static string McpKeyOf(ChatTurnRequest request) =>
        request.Direct ? "direct" : string.Join("\0", request.Mcp?.Args ?? []);

    public string Id => BackendId;

    private async Task<CopilotClient> EnsureClientAsync(CancellationToken cancellationToken)
    {
        if (_client is not null) return _client;
        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_client is not null) return _client;
            // Empty mode needs an explicit data directory. Use Copilot's usual one so the signed-in account and
            // saved sessions are the same as for the decision backend.
            var baseDir = Environment.GetEnvironmentVariable("COPILOT_HOME")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot");
            var client = new CopilotClient(new CopilotClientOptions
            {
                Mode = CopilotClientMode.Empty,
                Runtime = RuntimeConnection.ForDefault(baseDir, null)
            });
            await client.StartAsync(cancellationToken);
            _client = client;
            return client;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<ChatBackendStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var models = await ListModelsAsync(cancellationToken);
            return new ChatBackendStatus
            {
                Id = Id, Name = "GitHub Copilot", Available = true, AllowCustomModel = true,
                Detail = $"auto + {models.Count - 1} models"
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ChatBackendStatus { Id = Id, Name = "GitHub Copilot", Available = false, Detail = ex.Message };
        }
    }

    public async Task<IReadOnlyList<ChatModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var client = await EnsureClientAsync(cancellationToken);
        var models = await client.ListModelsAsync(cancellationToken);
        // "auto" lets Copilot pick from the models in the user's plan; some plans list no explicit models at all.
        var result = new List<ChatModelInfo> { new() { Id = "auto", Name = "Auto" } };
        result.AddRange(models
            .Where(m => m.Policy is null || !string.Equals(m.Policy.State.ToString(), "disabled", StringComparison.OrdinalIgnoreCase))
            .Select(m => new ChatModelInfo
            {
                Id = m.Id,
                Name = string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name,
                Efforts = m.SupportedReasoningEfforts?.ToList() ?? [],
                DefaultEffort = m.DefaultReasoningEffort
            }));
        return result;
    }

    private void Configure(SessionOptionsBase options, ChatTurnRequest request)
    {
        options.ClientName = "decision-studio";
        options.Model = string.IsNullOrWhiteSpace(request.Model) || request.Model == "auto" ? null : request.Model;
        options.WorkingDirectory = request.WorkDirectory;
        options.EnableConfigDiscovery = false;
        options.SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Append, Content = request.SystemPrompt };
        options.Instructions = new SessionInstructionOptions { SkipCustomInstructions = true };
        if (!string.IsNullOrWhiteSpace(request.Effort))
        {
            options.Inference = new SessionInferenceOptions { ReasoningEffort = request.Effort };
        }
        if (!request.Direct)
        {
            options.Mcp = new SessionMcpOptions
            {
                Servers = new Dictionary<string, McpServerConfig>
                {
                    [ChatToolNames.ServerKey] = new McpStdioServerConfig
                    {
                        Command = request.Mcp.Command,
                        Args = request.Mcp.Args.ToList(),
                        Tools = ["*"]
                    }
                }
            };
        }
        options.Tools = new SessionToolOptions
        {
            AvailableTools = request.Direct ? [] : ChatTools.Select(t => $"mcp:{ChatToolNames.ServerKey}-{t}").ToList(),
            LargeOutput = new LargeToolOutputConfig { MaxSizeBytes = MaxToolOutputBytes }
        };
        options.Permissions = new SessionPermissionOptions
        {
            OnRequest = (permission, _) => Task.FromResult(
                !request.Direct && permission is PermissionRequestMcp mcp && mcp.ServerName == ChatToolNames.ServerKey && ChatTools.Contains(ChatToolNames.Normalize(mcp.ToolName))
                    ? PermissionDecision.ApproveOnce()
                    : PermissionDecision.Reject("Only the Decision Studio chat tools are allowed in this app."))
        };
        options.Events = new SessionEventOptions { Streaming = true };
    }

    private async Task<CopilotSession> GetSessionAsync(ChatTurnRequest request, CancellationToken cancellationToken)
    {
        var client = await EnsureClientAsync(cancellationToken);
        var id = request.BackendSessionId;
        var mcpKey = McpKeyOf(request);
        if (id is not null && _sessions.TryGetValue(id, out var live))
        {
            if (live.Model == request.Model && live.Effort == request.Effort && live.McpKey == mcpKey) return live.Session;
            // Model, effort, or MCP launch args (such as --chat-allow) changed: reopen with the new options.
            _sessions.TryRemove(id, out _);
            await live.Session.DisposeAsync();
        }

        CopilotSession? session = null;
        if (id is not null)
        {
            try
            {
                var resume = new ResumeSessionOptions();
                Configure(resume, request);
                session = await client.ResumeSessionAsync(id, resume, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                request.Raw?.Invoke("notice", "Resume failed, starting a new Copilot session: " + ex.Message);
            }
        }

        if (session is null)
        {
            var create = new CreateSessionOptions();
            Configure(create, request);
            session = await client.CreateSessionAsync(create, cancellationToken);
        }

        _sessions[session.SessionId] = new LiveSession(session, request.Model, request.Effort, mcpKey);
        return session;
    }

    public async IAsyncEnumerable<ChatEvent> RunTurnAsync(ChatTurnRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(request.WorkDirectory);
        CopilotSession? session = null;
        string? openError = null;
        try
        {
            session = await GetSessionAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            openError = ex.Message;
        }

        if (session is null)
        {
            yield return new ChatEvent
            {
                Type = "done",
                Ok = false,
                Text = ChatText.L($"Copilot session could not start: {openError}", $"Copilot セッションを開始できませんでした: {openError}")
            };
            yield break;
        }

        yield return new ChatEvent { Type = "session", SessionId = session.SessionId, Model = request.Model };

        var channel = Channel.CreateUnbounded<ChatEvent>();
        var started = DateTime.UtcNow;
        var sawDelta = false;
        string? lastError = null;
        using var subscription = session.On<SessionEvent>(evt =>
        {
            try
            {
                request.Raw?.Invoke("event", evt.Type + " " + SafeJson(evt));
            }
            catch
            {
                // Diagnostics must never break the turn.
            }

            switch (evt)
            {
                case AssistantMessageDeltaEvent d when !string.IsNullOrEmpty(d.Data?.DeltaContent):
                    sawDelta = true;
                    channel.Writer.TryWrite(ChatEvent.TextDelta(d.Data!.DeltaContent));
                    break;
                case AssistantMessageEvent m when !sawDelta && !string.IsNullOrEmpty(m.Data?.Content):
                    channel.Writer.TryWrite(ChatEvent.TextDelta(m.Data!.Content));
                    break;
                case AssistantMessageEvent:
                    sawDelta = false; // the next assistant message streams separately
                    break;
                case ToolExecutionStartEvent s when s.Data is not null:
                    channel.Writer.TryWrite(new ChatEvent
                    {
                        Type = "tool",
                        ToolId = s.Data.ToolCallId,
                        Tool = ChatToolNames.Normalize(s.Data.McpToolName ?? s.Data.ToolName),
                        Input = s.Data.Arguments
                    });
                    break;
                case ToolExecutionCompleteEvent c when c.Data is not null:
                    channel.Writer.TryWrite(new ChatEvent
                    {
                        Type = "toolResult",
                        ToolId = c.Data.ToolCallId,
                        Ok = c.Data.Success,
                        Text = c.Data.Success ? c.Data.Result?.Content : c.Data.Error?.Message ?? c.Data.Result?.Content
                    });
                    break;
                case SessionAutoModeResolvedEvent auto when !string.IsNullOrEmpty(auto.Data?.ChosenModel):
                    channel.Writer.TryWrite(new ChatEvent { Type = "session", SessionId = session.SessionId, Model = auto.Data!.ChosenModel });
                    break;
                case AssistantUsageEvent usage when !string.IsNullOrEmpty(usage.Data?.Model):
                    channel.Writer.TryWrite(new ChatEvent { Type = "session", SessionId = session.SessionId, Model = usage.Data!.Model });
                    break;
                case SessionErrorEvent e:
                    lastError = e.Data?.Message ?? ChatText.L("Copilot reported an error.", "Copilot からエラーが報告されました。");
                    break;
                case SessionIdleEvent idle:
                    var aborted = idle.Data?.Aborted == true;
                    channel.Writer.TryWrite(new ChatEvent
                    {
                        Type = "done",
                        Ok = lastError is null && !aborted,
                        Text = aborted ? ChatText.L("Stopped.", "停止しました。") : lastError,
                        SessionId = session.SessionId,
                        DurationMs = (long)(DateTime.UtcNow - started).TotalMilliseconds
                    });
                    channel.Writer.TryComplete();
                    break;
            }
        });

        using var abortOnCancel = cancellationToken.Register(() =>
        {
            _ = session.AbortAsync(CancellationToken.None);
            channel.Writer.TryWrite(new ChatEvent { Type = "done", Ok = false, Text = ChatText.L("Stopped.", "停止しました。"), SessionId = session.SessionId });
            channel.Writer.TryComplete();
        });

        string? sendError = null;
        try
        {
            await session.SendAsync(new MessageOptions { Prompt = request.Prompt }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sendError = ex.Message;
        }

        if (sendError is not null)
        {
            channel.Writer.TryWrite(new ChatEvent { Type = "done", Ok = false, Text = sendError, SessionId = session.SessionId });
            channel.Writer.TryComplete();
        }

        await foreach (var ev in channel.Reader.ReadAllAsync(CancellationToken.None))
        {
            yield return ev;
            if (ev.Type == "done") yield break;
        }
    }

    private static string SafeJson(SessionEvent evt)
    {
        try
        {
            var json = JsonSerializer.Serialize(evt, evt.GetType());
            return json.Length > 4000 ? json[..4000] + "…" : json;
        }
        catch
        {
            return string.Empty;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var live in _sessions.Values)
        {
            try { await live.Session.DisposeAsync(); } catch { }
        }
        _sessions.Clear();
        if (_client is not null)
        {
            await _client.DisposeAsync();
            _client = null;
        }
        _initLock.Dispose();
    }
}
