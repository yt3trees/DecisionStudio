using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Decision.Core.Chat;

/// <summary>What the GUI shows right now. Sent with every message so the agent edits the user's draft, not a stale file.</summary>
public sealed class ChatEditorContext
{
    [JsonPropertyName("selectedKey")] public string? SelectedKey { get; set; }
    [JsonPropertyName("dirty")] public bool Dirty { get; set; }
    [JsonPropertyName("profile")] public JsonElement? Profile { get; set; }
    [JsonPropertyName("testSuite")] public JsonElement? TestSuite { get; set; }
}

public sealed class ChatSendRequest
{
    [JsonPropertyName("chatId")] public string? ChatId { get; set; }
    [JsonPropertyName("backend")] public string Backend { get; set; } = ClaudeCliChatBackend.BackendId;
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("effort")] public string? Effort { get; set; }
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
    [JsonPropertyName("lang")] public string? Lang { get; set; }
    [JsonPropertyName("editor")] public ChatEditorContext? Editor { get; set; }
}

public sealed class ChatService
{
    private readonly IReadOnlyDictionary<string, IChatAgentBackend> _backends;
    private readonly ChatLogStore _logs;
    private readonly Func<McpLaunchSpec> _mcp;
    private readonly string _workRoot;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turnLocks = new();

    public ChatService(IEnumerable<IChatAgentBackend> backends, ChatLogStore logs, Func<McpLaunchSpec> mcp, string workRoot)
    {
        _backends = backends.ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);
        _logs = logs;
        _mcp = mcp;
        _workRoot = workRoot;
    }

    public ChatLogStore Logs => _logs;

    public IReadOnlyCollection<IChatAgentBackend> Backends => _backends.Values.ToList();

    public IChatAgentBackend? GetBackend(string id) => _backends.GetValueOrDefault(id);

    public async IAsyncEnumerable<ChatEvent> SendAsync(ChatSendRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Message))
        {
            yield return new ChatEvent { Type = "done", Ok = false, Text = "Message is empty." };
            yield break;
        }

        if (!_backends.TryGetValue(request.Backend ?? string.Empty, out var backend))
        {
            yield return new ChatEvent { Type = "done", Ok = false, Text = $"Unknown chat backend: {request.Backend}" };
            yield break;
        }

        var isNew = !ChatLogStore.IsValidChatId(request.ChatId) || _logs.GetSummary(request.ChatId!) is null;
        var chatId = isNew ? $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}" : request.ChatId!;
        var summary = isNew ? null : _logs.GetSummary(chatId);
        var title = summary?.Title is { Length: > 0 } t ? t : MakeTitle(request.Message);

        var gate = _turnLocks.GetOrAdd(chatId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, cancellationToken))
        {
            yield return new ChatEvent { Type = "done", Ok = false, Text = "A reply is still running in this chat." };
            yield break;
        }

        try
        {
            if (isNew)
            {
                _logs.Append(chatId, new { kind = "meta", title, backend = backend.Id });
            }

            yield return new ChatEvent { Type = "chat", ChatId = chatId, Title = title };

            // The backend's own session only continues on the same backend; switching backends starts a fresh conversation there.
            var backendSessionId = summary is not null && string.Equals(summary.Backend, backend.Id, StringComparison.OrdinalIgnoreCase)
                ? summary.BackendSessionId
                : null;
            if (summary is not null && backendSessionId is null && summary.Turns > 0)
            {
                yield return new ChatEvent { Type = "notice", Text = "backendSwitched" };
            }

            var prompt = BuildPrompt(request);
            _logs.Append(chatId, new { kind = "user", text = request.Message, editorKey = request.Editor?.SelectedKey, editorDirty = request.Editor?.Dirty });

            var turn = new ChatTurnRequest
            {
                Prompt = prompt,
                SystemPrompt = BuildSystemPrompt(),
                Mcp = _mcp(),
                WorkDirectory = Path.Combine(_workRoot, backend.Id),
                BackendSessionId = backendSessionId,
                Model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim(),
                Effort = string.IsNullOrWhiteSpace(request.Effort) ? null : request.Effort.Trim(),
                Raw = (channel, text) =>
                {
                    try { _logs.AppendRaw(chatId, channel, text); } catch (IOException) { }
                }
            };
            _logs.AppendRaw(chatId, "prompt", prompt);

            var assistant = new StringBuilder();
            var tools = new Dictionary<string, string>();
            string? sessionId = backendSessionId;
            string? actualModel = null;
            ChatEvent? done = null;

            await using var e = backend.RunTurnAsync(turn, cancellationToken).GetAsyncEnumerator(CancellationToken.None);
            while (true)
            {
                ChatEvent ev;
                try
                {
                    if (!await e.MoveNextAsync()) break;
                    ev = e.Current;
                }
                catch (Exception ex)
                {
                    ev = new ChatEvent { Type = "done", Ok = false, Text = ex.Message };
                }

                switch (ev.Type)
                {
                    case "session":
                        sessionId = ev.SessionId ?? sessionId;
                        actualModel = ev.Model ?? actualModel;
                        break;
                    case "text":
                        assistant.Append(ev.Text);
                        break;
                    case "tool":
                        FlushAssistant(chatId, assistant);
                        if (ev.ToolId is not null) tools[ev.ToolId] = ev.Tool ?? string.Empty;
                        _logs.Append(chatId, new { kind = "tool", toolId = ev.ToolId, tool = ev.Tool, input = ev.Input });
                        break;
                    case "toolResult":
                        _logs.Append(chatId, new { kind = "toolResult", toolId = ev.ToolId, ok = ev.Ok, text = Truncate(ev.Text, 4000) });
                        break;
                    case "error":
                        _logs.Append(chatId, new { kind = "error", text = ev.Text });
                        break;
                }

                if (ev.Type == "done")
                {
                    done = ev;
                    break;
                }

                yield return ev;

                // A proposal is the tool call's arguments; surface it once the tool has validated it.
                if (ev.Type == "toolResult" && ev.Ok == true && ev.ToolId is not null
                    && tools.TryGetValue(ev.ToolId, out var toolName) && toolName == "propose_decision_profile")
                {
                    var proposal = PendingProposal(chatId, ev.ToolId);
                    if (proposal is not null)
                    {
                        _logs.Append(chatId, new { kind = "proposal", toolId = ev.ToolId, profileKey = proposal.ProfileKey, text = proposal.Text, profile = proposal.Profile, testSuite = proposal.TestSuite });
                        yield return proposal;
                    }
                }
            }

            FlushAssistant(chatId, assistant);
            done ??= new ChatEvent { Type = "done", Ok = false, Text = cancellationToken.IsCancellationRequested ? "Stopped." : "The reply ended unexpectedly." };
            sessionId = done.SessionId ?? sessionId;
            _logs.Append(chatId, new
            {
                kind = "turn",
                backend = backend.Id,
                model = turn.Model,
                actualModel,
                effort = turn.Effort,
                backendSessionId = sessionId,
                ok = done.Ok,
                error = done.Ok == true ? null : done.Text,
                costUsd = done.CostUsd,
                durationMs = done.DurationMs
            });
            yield return new ChatEvent { Type = "done", Ok = done.Ok, Text = done.Text, CostUsd = done.CostUsd, DurationMs = done.DurationMs, SessionId = sessionId, Model = actualModel, ChatId = chatId };
        }
        finally
        {
            gate.Release();
        }
    }

    private ChatEvent? PendingProposal(string chatId, string toolId)
    {
        // Read the arguments back from the tool entry we just logged; this keeps one code path for both backends.
        var entry = _logs.Read(chatId).LastOrDefault(x => x["kind"]?.GetValue<string>() == "tool" && x["toolId"]?.GetValue<string>() == toolId);
        if (entry?["input"] is not System.Text.Json.Nodes.JsonObject input) return null;
        var key = input["profileKey"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(key) || input["profile"] is not System.Text.Json.Nodes.JsonObject profile) return null;
        return new ChatEvent
        {
            Type = "proposal",
            ToolId = toolId,
            ProfileKey = key.Trim().Replace('\\', '/').Trim('/'),
            Text = input["summary"]?.GetValue<string>(),
            Profile = JsonDocument.Parse(profile.ToJsonString()).RootElement.Clone(),
            TestSuite = input["testSuite"] is System.Text.Json.Nodes.JsonObject suite ? JsonDocument.Parse(suite.ToJsonString()).RootElement.Clone() : null
        };
    }

    private void FlushAssistant(string chatId, StringBuilder assistant)
    {
        if (assistant.Length == 0) return;
        _logs.Append(chatId, new { kind = "assistant", text = assistant.ToString() });
        assistant.Clear();
    }

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max] + "…";

    private static string MakeTitle(string message)
    {
        var line = message.Trim().Split('\n')[0].Trim();
        return line.Length <= 60 ? line : line[..60] + "…";
    }

    public static string BuildPrompt(ChatSendRequest request)
    {
        var sb = new StringBuilder();
        var editor = request.Editor;
        sb.AppendLine("[Screen]");
        if (editor?.SelectedKey is { Length: > 0 } key)
        {
            sb.AppendLine($"Selected profile: {key}");
            if (editor.Dirty && editor.Profile is not null)
            {
                sb.AppendLine("The user has UNSAVED edits. Use this draft (not the saved file) as the base for any change:");
                sb.AppendLine("```json");
                sb.AppendLine(JsonSerializer.Serialize(new { profile = editor.Profile, testSuite = editor.TestSuite }));
                sb.AppendLine("```");
            }
            else
            {
                sb.AppendLine("No unsaved edits. Read it with get_decision_profile when you need its contents.");
            }
        }
        else
        {
            sb.AppendLine("No profile is selected.");
        }
        sb.AppendLine($"UI language: {(request.Lang == "ja" ? "Japanese" : "English")}");
        sb.AppendLine();
        sb.AppendLine("[Message]");
        sb.Append(request.Message.Trim());
        return sb.ToString();
    }

    public static string BuildSystemPrompt() =>
        """
        You are the assistant built into Decision Studio, a desktop/web app for designing AI decision flows.
        A decision profile asks parallel questions (boolean / choice / score) about an input, applies a gate
        (threshold / warnBand) to the primary question, and picks the first matching route from top to bottom.

        # How the app works with you
        - Each user message starts with a [Screen] block: the profile the user has open, and their unsaved draft if any.
          "this profile" means that one. When a draft is present, base every change on it.
        - You cannot save files. To create or change a profile:
          1. Read get_authoring_guide (once per conversation) and, for edits, the current profile.
          2. Build the complete profile JSON and its unit tests (keep the user's existing cases unless asked otherwise;
             give 2-4 cases with expectedRoute and deterministic mockAnswers).
          3. Check it with test_draft_profile (mode "mock") and fix warnings or failures.
          4. Hand it over with propose_decision_profile exactly once, with a short summary.
          The app shows the user a diff; they apply it and save it themselves. Do not claim it is saved.
        - Keep the profile id equal to the last segment of profileKey. For a new profile, choose a folder that fits
          the existing ones (list_decision_profiles).
        - Run live mode only when the user asks: it calls a real model and costs money.

        # Style
        - Answer in the UI language given in [Screen], briefly. Ask a short clarifying question when the business
          rule is unclear instead of guessing.
        - Refer to questions and routes by their name / id.
        """;
}
