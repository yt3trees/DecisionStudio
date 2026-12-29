using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Decision.Core.Chat;

/// <summary>
/// What proposals written as edits build on during one chat turn: the editor's drafts, and the profiles the app already
/// tested for the model (test_draft_profile, or the mock tests of a proposal), so it can propose or fix one without writing it again.
/// </summary>
public sealed class ChatDrafts(ChatEditorContext? editor)
{
    private readonly Dictionary<string, JsonObject> _tested = new(StringComparer.OrdinalIgnoreCase);

    public ChatEditorContext? Editor => editor;

    public static string? NormalizeKey(string? key) =>
        key?.Trim().Replace('\\', '/').Trim('/') is { Length: > 0 } value ? value : null;

    /// <summary>Keeps a complete profile (and its tests) after a test run. The latest draft per key wins.</summary>
    public void Remember(JsonObject input)
    {
        if (input["profile"] is not JsonObject profile) return;
        var draft = new JsonObject { ["profile"] = profile.DeepClone(), ["testSuite"] = input["testSuite"]?.DeepClone() };
        var id = profile["id"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        // A draft tested without profileKey is found by its id, the last segment of the key it is proposed under.
        if ((NormalizeKey(input["profileKey"]?.GetValue<string>()) ?? NormalizeKey(id)) is { } key) _tested[key] = draft;
    }

    public JsonObject? Tested(string key) =>
        _tested.GetValueOrDefault(key) ?? _tested.GetValueOrDefault(key.Split('/')[^1]);
}

/// <summary>
/// The editor state handed to the chat's MCP process. The path is fixed per chat because GitHub Copilot keeps that process
/// (and its launch arguments) alive between turns; the content is rewritten for every turn and removed after it.
/// </summary>
public sealed class ChatDraftFile
{
    [JsonPropertyName("turnId")] public string TurnId { get; set; } = string.Empty;
    [JsonPropertyName("editor")] public ChatEditorContext? Editor { get; set; }

    public static void Write(string path, ChatEditorContext? editor)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Decision.Core.Storage.StoreFileLock.WriteAllTextAtomic(
            path,
            JsonSerializer.Serialize(new ChatDraftFile { TurnId = Guid.NewGuid().ToString("N"), Editor = editor }, ChatJson.Prompt),
            ownerOnly: true);
    }

    public static ChatDraftFile? Read(string? path)
    {
        if (path is null) return null;
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<ChatDraftFile>(File.ReadAllText(path, Encoding.UTF8)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
