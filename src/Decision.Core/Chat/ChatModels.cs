using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Decision.Core.Chat;

/// <summary>Localized user-facing messages for chat setup and runtime errors.</summary>
internal static class ChatText
{
    public static string McpExecutableName => OperatingSystem.IsWindows() ? "Decision.Mcp.exe" : "Decision.Mcp";

    public static string L(string en, string ja) =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ja", StringComparison.OrdinalIgnoreCase) ? ja : en;
}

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
    [JsonPropertyName("proposalKind")] public string? ProposalKind { get; init; }
    [JsonPropertyName("profileKey")] public string? ProfileKey { get; init; }
    [JsonPropertyName("profile")] public JsonElement? Profile { get; init; }
    [JsonPropertyName("testSuite")] public JsonElement? TestSuite { get; init; }
    [JsonPropertyName("pipelineKey")] public string? PipelineKey { get; init; }
    [JsonPropertyName("pipeline")] public JsonElement? Pipeline { get; init; }
    [JsonPropertyName("contextKind")] public string? ContextKind { get; init; }
    [JsonPropertyName("contextText")] public string? ContextText { get; init; }
    /// <summary>File proposals: target path as the model wrote it, and one of content / edits / copyFrom.</summary>
    [JsonPropertyName("filePath")] public string? FilePath { get; init; }
    [JsonPropertyName("fileContent")] public string? FileContent { get; init; }
    [JsonPropertyName("fileEdits")] public JsonElement? FileEdits { get; init; }
    [JsonPropertyName("copyFrom")] public string? CopyFrom { get; init; }
    /// <summary>ask_user_choice: question, why, options and the plan so far (what Home draws). propose_questions: the questions.</summary>
    [JsonPropertyName("question")] public JsonElement? Question { get; init; }

    public static ChatEvent TextDelta(string text) => new() { Type = "text", Text = text };
    public static ChatEvent Error(string message) => new() { Type = "error", Text = message };
}

/// <summary>How the backend starts the decision-studio MCP server (stdio).</summary>
public sealed record McpLaunchSpec(string Command, IReadOnlyList<string> Args);

public sealed record ChatTurnRequest
{
    public required string Prompt { get; init; }
    public required string SystemPrompt { get; init; }
    public bool Direct { get; init; }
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

public sealed record ChatToolDescriptor(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("access")] string Access);

public static class ChatToolNames
{
    public const string ServerKey = "decision-studio";

    /// <summary>Catalog of tools allowed in the in-app chat, shared by backends, MCP server, and the GUI.</summary>
    public static readonly ChatToolDescriptor[] Catalog =
    [
        new("list_decision_profiles", "profile", "read"),
        new("get_decision_profile", "profile", "read"),
        new("run_decision_profile", "profile", "run"),
        new("run_decision_tests", "profile", "run"),
        new("test_draft_profile", "profile", "run"),
        new("propose_decision_profile", "profile", "propose"),
        new("propose_try_input", "profile", "propose"),
        new("list_decision_pipelines", "pipeline", "read"),
        new("get_decision_pipeline", "pipeline", "read"),
        new("list_pipeline_runs", "pipeline", "read"),
        new("list_pending_reviews", "pipeline", "read"),
        new("list_definition_versions", "pipeline", "read"),
        new("get_definition_version", "pipeline", "read"),
        new("list_connectors", "pipeline", "read"),
        new("check_script_dependencies", "pipeline", "read"),
        new("preview_pipeline_export", "pipeline", "read"),
        new("propose_decision_pipeline", "pipeline", "propose"),
        new("read_local_file", "file", "read"),
        new("propose_file_edit", "file", "propose"),
        new("get_authoring_guide", "guide", "read"),
        new("ask_user_choice", "guide", "propose"),
        new("propose_questions", "guide", "propose")
    ];

    /// <summary>Tools allowed in the in-app chat across all backends and the MCP server.</summary>
    public static readonly string[] AllowedChatTools = Catalog.Select(t => t.Name).ToArray();

    /// <summary>Tools whose validated arguments become a proposal card in the GUI.</summary>
    public static readonly string[] ProposalTools =
    [
        "propose_decision_profile",
        "propose_decision_pipeline",
        "propose_try_input",
        "propose_file_edit",
        "ask_user_choice",
        "propose_questions"
    ];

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
