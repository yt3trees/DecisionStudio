using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Decision.Core.Chat;

/// <summary>Offline backend for tests and demos: echoes the message and proposes a profile when asked to.</summary>
public sealed class MockChatBackend : IChatAgentBackend
{
    public const string BackendId = "mock";

    public string Id => BackendId;

    public Task<ChatBackendStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ChatBackendStatus { Id = Id, Name = "Mock", Available = true, Detail = "Offline echo backend", AllowCustomModel = true });

    public Task<IReadOnlyList<ChatModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ChatModelInfo>>([new ChatModelInfo { Id = "mock-chat", Name = "Mock chat" }]);

    public async IAsyncEnumerable<ChatEvent> RunTurnAsync(ChatTurnRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var sessionId = request.BackendSessionId ?? "mock-" + Guid.NewGuid().ToString("N")[..8];
        request.Raw?.Invoke("stdout", "mock turn " + sessionId);
        yield return new ChatEvent { Type = "session", SessionId = sessionId, Model = request.Model ?? "mock-chat" };
        var message = request.Prompt[(request.Prompt.IndexOf("[Message]", StringComparison.Ordinal) + 9)..].Trim();
        foreach (var word in ("Echo: " + message).Split(' '))
        {
            await Task.Delay(5, cancellationToken);
            yield return ChatEvent.TextDelta(word + " ");
        }

        if (message.Contains("ask-choice", StringComparison.OrdinalIgnoreCase))
        {
            var input = JsonSerializer.SerializeToElement(new
            {
                question = "Mock question?",
                why = "Mock reason",
                options = new object[] { new { label = "First", hint = "Mock hint" }, new { label = "My file", attach = true } },
                plan = new { name = "Mock plan", source = "Mock source", outcomes = new[] { new { label = "Good", color = "success" } } }
            });
            yield return new ChatEvent { Type = "tool", ToolId = "mock-tool-ask", Tool = "ask_user_choice", Input = input };
            yield return new ChatEvent { Type = "toolResult", ToolId = "mock-tool-ask", Ok = true, Text = "{\"shown\":true}" };
        }
        else if (message.Contains("propose-pipeline", StringComparison.OrdinalIgnoreCase))
        {
            var input = JsonSerializer.SerializeToElement(new
            {
                pipelineKey = "mock-pipe",
                summary = "Mock pipeline proposal",
                pipeline = new
                {
                    id = "mock-pipe",
                    name = "Mock pipeline",
                    profileKey = "mock/mock-proposal",
                    input = new { sourceType = "folder", folderPath = "C:\\Temp", searchPattern = "*.txt" },
                    preprocess = new { enabled = false, engine = "powershell", script = "", contextKind = "text", contextTemplate = "" },
                    postActions = Array.Empty<object>(),
                    schedule = new { enabled = false, intervalMinutes = 60, mode = "mock", allowAutoScripts = false }
                }
            });
            yield return new ChatEvent { Type = "tool", ToolId = "mock-tool-pipe", Tool = "propose_decision_pipeline", Input = input };
            yield return new ChatEvent { Type = "toolResult", ToolId = "mock-tool-pipe", Ok = true, Text = "{\"proposed\":true}" };
        }
        else if (message.Contains("propose-file", StringComparison.OrdinalIgnoreCase))
        {
            // With an attachment: place it under samples/chat-mock/. Without: create a small text file there.
            var attachment = request.Prompt.Split('\n')
                .SkipWhile(l => !l.StartsWith("[Attachments]", StringComparison.Ordinal))
                .Select(l => l.Trim())
                .FirstOrDefault(l => l.StartsWith("- ", StringComparison.Ordinal) && l.Contains("): ", StringComparison.Ordinal));
            var source = attachment?[(attachment.IndexOf("): ", StringComparison.Ordinal) + 3)..].Trim();
            var input = source is not null
                ? JsonSerializer.SerializeToElement(new { path = "samples/chat-mock/" + Path.GetFileName(source), copyFrom = source, summary = "Mock: place the attachment in samples/chat-mock/" })
                : JsonSerializer.SerializeToElement(new { path = "samples/chat-mock/note.txt", content = "Mock file proposal\nサンプル\n", summary = "Mock: create samples/chat-mock/note.txt" });
            yield return new ChatEvent { Type = "tool", ToolId = "mock-tool-file", Tool = "propose_file_edit", Input = input };
            yield return new ChatEvent { Type = "toolResult", ToolId = "mock-tool-file", Ok = true, Text = "{\"proposed\":true}" };
        }
        else if (message.Contains("propose-try", StringComparison.OrdinalIgnoreCase))
        {
            var input = JsonSerializer.SerializeToElement(new
            {
                profileKey = "mock/mock-proposal",
                contextKind = "text",
                contextText = "サンプル入力テキスト",
                summary = "Mock try input proposal"
            });
            yield return new ChatEvent { Type = "tool", ToolId = "mock-tool-try", Tool = "propose_try_input", Input = input };
            yield return new ChatEvent { Type = "toolResult", ToolId = "mock-tool-try", Ok = true, Text = "{\"proposed\":true}" };
        }
        else if (message.Contains("propose", StringComparison.OrdinalIgnoreCase))
        {
            var input = JsonSerializer.SerializeToElement(new
            {
                profileKey = "mock/mock-proposal",
                summary = "Mock proposal",
                profile = new
                {
                    id = "mock-proposal",
                    name = "Mock proposal",
                    primaryQuestion = "isRisky",
                    threshold = 0.7,
                    warnBand = 0.1,
                    questions = new object[] { new { kind = "boolean", name = "isRisky", instructions = "Is it risky?" } },
                    routes = new object[]
                    {
                        new { id = "stop", label = "STOP", color = "danger", condition = new { question = "isRisky", @operator = "gte", useProfileThreshold = true } },
                        new { id = "go", label = "GO", color = "success", condition = new { isDefault = true } }
                    }
                },
                testSuite = new { profileId = "mock-proposal", cases = Array.Empty<object>() }
            });
            yield return new ChatEvent { Type = "tool", ToolId = "mock-tool-1", Tool = "propose_decision_profile", Input = input };
            yield return new ChatEvent { Type = "toolResult", ToolId = "mock-tool-1", Ok = true, Text = "{\"proposed\":true}" };
        }

        yield return new ChatEvent { Type = "done", Ok = true, SessionId = sessionId, CostUsd = 0, DurationMs = 1 };
    }
}
