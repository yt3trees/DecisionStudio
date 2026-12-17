using System.Text.Json;
using System.Text.Json.Serialization;

namespace Decision.Core.Chat;

/// <summary>
/// One event of a chat turn, normalized across backends (Claude Code CLI, GitHub Copilot SDK).
/// Types: session, text, tool, toolResult, proposal, notice, error, done.
/// </summary>
public sealed class ChatEvent
{
    [JsonPropertyName("type")] public string Type { get; init; } = string.Empty;
    [JsonPropertyName("text")] public string? Text { get; init; }
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("model")] public string? Model { get; init; }
    [JsonPropertyName("toolId")] public string? ToolId { get; init; }
    [JsonPropertyName("tool")] public string? Tool { get; init; }
    [JsonPropertyName("input")] public JsonElement? Input { get; init; }
    [JsonPropertyName("ok")] public bool? Ok { get; init; }
    [JsonPropertyName("costUsd")] public double? CostUsd { get; init; }
    [JsonPropertyName("durationMs")] public long? DurationMs { get; init; }
    [JsonPropertyName("chatId")] public string? ChatId { get; init; }
    [JsonPropertyName("title")] public string? Title { get; init; }
    [JsonPropertyName("profileKey")] public string? ProfileKey { get; init; }
    [JsonPropertyName("profile")] public JsonElement? Profile { get; init; }
    [JsonPropertyName("testSuite")] public JsonElement? TestSuite { get; init; }

    public static ChatEvent TextDelta(string text) => new() { Type = "text", Text = text };
    public static ChatEvent Error(string message) => new() { Type = "error", Text = message };
}

/// <summary>How the backend starts the decision-studio MCP server (stdio).</summary>
public sealed record McpLaunchSpec(string Command, IReadOnlyList<string> Args);

public sealed class ChatTurnRequest
{
    public required string Prompt { get; init; }
    public required string SystemPrompt { get; init; }
    public required McpLaunchSpec Mcp { get; init; }
    public required string WorkDirectory { get; init; }
    /// <summary>The backend's own session id from an earlier turn; null starts a new conversation.</summary>
    public string? BackendSessionId { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    /// <summary>Receives raw backend output (stream lines, stderr) for the diagnostic log.</summary>
    public Action<string, string>? Raw { get; init; }
}

public sealed class ChatModelInfo
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("efforts")] public IReadOnlyList<string> Efforts { get; init; } = [];
    [JsonPropertyName("defaultEffort")] public string? DefaultEffort { get; init; }
}

public sealed class ChatBackendStatus
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("available")] public bool Available { get; init; }
    [JsonPropertyName("detail")] public string? Detail { get; init; }
    [JsonPropertyName("allowCustomModel")] public bool AllowCustomModel { get; init; }
}

public interface IChatAgentBackend
{
    string Id { get; }
    Task<ChatBackendStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ChatModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default);
    IAsyncEnumerable<ChatEvent> RunTurnAsync(ChatTurnRequest request, CancellationToken cancellationToken = default);
}

public static class ChatToolNames
{
    public const string ServerKey = "decision-studio";

    /// <summary>Strips the backend prefix: Claude uses mcp__decision-studio__name, Copilot decision-studio-name.</summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;
        foreach (var prefix in new[] { "mcp__" + ServerKey + "__", "mcp:" + ServerKey + "-", ServerKey + "-" })
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal)) return name[prefix.Length..];
        }
        return name;
    }
}
