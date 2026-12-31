using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Decision.Core.Storage;

namespace Decision.Core.Chat;

public sealed class ChatSessionSummary
{
    [JsonPropertyName("chatId")] public string ChatId { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("direct")] public bool Direct { get; set; }
    [JsonPropertyName("backend")] public string Backend { get; set; } = string.Empty;
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("effort")] public string? Effort { get; set; }
    [JsonPropertyName("backendSessionId")] public string? BackendSessionId { get; set; }
    [JsonPropertyName("createdAt")] public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("updatedAt")] public DateTimeOffset UpdatedAt { get; set; }
    [JsonPropertyName("turns")] public int Turns { get; set; }
    [JsonPropertyName("costUsd")] public double CostUsd { get; set; }
}

/// <summary>
/// Chat logs under history/chat/:
///   &lt;chatId&gt;.jsonl      conversation log (user / assistant / tool / proposal / error / turn entries)
///   &lt;chatId&gt;.raw.jsonl  diagnostic log (backend command line, raw stream lines, stderr)
/// The first "meta" entry and later "turn" entries carry what is needed to resume the chat.
/// </summary>
public sealed class ChatLogStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _gate = new();

    public string Directory { get; private set; } = string.Empty;

    public ChatLogStore(string directory)
    {
        SetDirectory(directory);
    }

    public void SetDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("Chat log directory must not be empty.", nameof(directory));
        }

        var full = Path.GetFullPath(directory.Trim());
        if (File.Exists(full))
        {
            throw new IOException($"Target path is an existing file: {full}");
        }

        lock (_gate)
        {
            Directory = full;
        }
    }

    public static string DefaultDirectoryFor(string profilesDir)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(profilesDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? profilesDir;
        return Path.Combine(parent, "history", "chat");
    }

    public static bool IsValidChatId(string? chatId) =>
        !string.IsNullOrEmpty(chatId) && chatId.Length <= 64 && chatId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private string PathFor(string chatId, bool raw)
    {
        if (!IsValidChatId(chatId)) throw new ArgumentException("Invalid chat id.", nameof(chatId));
        lock (_gate) return Path.Combine(Directory, chatId + (raw ? ".raw.jsonl" : ".jsonl"));
    }

    public void Append(string chatId, object entry) => Write(chatId, raw: false, entry);

    public void AppendRaw(string chatId, string channel, string text) =>
        Write(chatId, raw: true, new { at = DateTimeOffset.Now, channel, text });

    private void Write(string chatId, bool raw, object entry)
    {
        if (!IsValidChatId(chatId)) throw new ArgumentException("Invalid chat id.", nameof(chatId));
        var node = JsonSerializer.SerializeToNode(entry, entry.GetType(), JsonOptions) as JsonObject ?? new JsonObject();
        if (!node.ContainsKey("at")) node["at"] = DateTimeOffset.Now;
        var line = node.ToJsonString(JsonOptions) + "\n";
        lock (_gate)
        {
            OwnerOnlyStorage.EnsurePrivateDirectory(Directory);
            var path = Path.Combine(Directory, chatId + (raw ? ".raw.jsonl" : ".jsonl"));
            OwnerOnlyStorage.AppendAllTextPrivate(path, line, new UTF8Encoding(false));
        }
    }

    public IReadOnlyList<JsonObject> Read(string chatId)
    {
        if (!IsValidChatId(chatId)) throw new ArgumentException("Invalid chat id.", nameof(chatId));
        var result = new List<JsonObject>();
        string[] lines;
        lock (_gate)
        {
            var path = Path.Combine(Directory, chatId + ".jsonl");
            if (!File.Exists(path)) return [];
            lines = File.ReadAllLines(path, Encoding.UTF8);
        }
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                if (JsonNode.Parse(line) is JsonObject o) result.Add(o);
            }
            catch (JsonException)
            {
                // Skip a torn line; the rest of the log stays usable.
            }
        }
        return result;
    }

    public string? ReadText(string chatId, bool raw)
    {
        var path = PathFor(chatId, raw);
        if (!File.Exists(path)) return null;
        lock (_gate) return File.ReadAllText(path, Encoding.UTF8);
    }

    public ChatSessionSummary? GetSummary(string chatId)
    {
        var entries = Read(chatId);
        return entries.Count == 0 ? null : Summarize(chatId, entries);
    }

    public IReadOnlyList<ChatSessionSummary> List(int limit = 100)
    {
        string dir;
        lock (_gate) dir = Directory;
        if (!System.IO.Directory.Exists(dir)) return [];
        return new DirectoryInfo(dir).EnumerateFiles("*.jsonl")
            .Where(f => !f.Name.EndsWith(".raw.jsonl", StringComparison.OrdinalIgnoreCase))
            .Where(f => IsValidChatId(Path.GetFileNameWithoutExtension(f.Name)))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Take(limit)
            .Select(f => GetSummary(Path.GetFileNameWithoutExtension(f.Name)))
            .Where(s => s is not null)
            .Select(s => s!)
            .ToList();
    }

    public bool Delete(string chatId)
    {
        var deleted = false;
        lock (_gate)
        {
            foreach (var raw in new[] { false, true })
            {
                var path = PathFor(chatId, raw);
                if (File.Exists(path))
                {
                    File.Delete(path);
                    deleted = true;
                }
            }
        }
        return deleted;
    }

    private static ChatSessionSummary Summarize(string chatId, IReadOnlyList<JsonObject> entries)
    {
        var summary = new ChatSessionSummary { ChatId = chatId };
        foreach (var e in entries)
        {
            var at = Date(e["at"]) ?? default;
            if (summary.CreatedAt == default) summary.CreatedAt = at;
            summary.UpdatedAt = at;
            switch (e["kind"]?.GetValue<string>())
            {
                case "meta":
                    summary.Title = Str(e["title"]) ?? summary.Title;
                    summary.Backend = Str(e["backend"]) ?? summary.Backend;
                    break;
                case "turn":
                    summary.Turns++;
                    summary.Backend = Str(e["backend"]) ?? summary.Backend;
                    summary.Model = Str(e["model"]) ?? summary.Model;
                    summary.Effort = Str(e["effort"]);
                    summary.Direct = e["direct"] is JsonValue flag && flag.TryGetValue<bool>(out var direct) && direct;
                    summary.BackendSessionId = Str(e["backendSessionId"]);
                    summary.CostUsd += Num(e["costUsd"]) ?? 0;
                    break;
            }
        }
        return summary;
    }

    // A value of an unexpected type (hand edits, another app version) is ignored instead of failing the whole chat list.
    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static double? Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    private static DateTimeOffset? Date(JsonNode? n) => n is JsonValue v && v.TryGetValue<DateTimeOffset>(out var d) ? d : null;
}
