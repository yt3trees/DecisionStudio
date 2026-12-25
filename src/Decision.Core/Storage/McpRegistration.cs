using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Decision.Core.Storage;

/// <summary>What registering would do, or did. Problem is a code the screen translates; nothing is written when it is set.</summary>
/// <param name="Status">new (no file yet), add, update, same, remove or absent.</param>
/// <param name="Token">Identifies the file as it was read. Writing needs the same token, so only a reviewed change is written.</param>
public sealed record McpRegistrationResult(
    string File, string Status = "", string Before = "", string After = "", string Token = "",
    int OtherServers = 0, bool Written = false, string? Problem = null, string? Detail = null);

/// <summary>
/// Puts this app's MCP server into the .mcp.json of a project folder, which Claude Code, GitHub Copilot CLI and VS Code read.
/// Only the "decision-studio" entry changes. A file that cannot be read safely is left alone.
/// </summary>
public static class McpRegistration
{
    public const string FileName = ".mcp.json";
    public const string ServerName = "decision-studio";
    private const string ServersKey = "mcpServers";

    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        // Paths and names stay readable instead of \uXXXX.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static JsonObject ServerEntry(string command, IEnumerable<string> args) => new()
    {
        ["type"] = "stdio",
        ["command"] = command,
        ["args"] = new JsonArray(args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray())
    };

    public static McpRegistrationResult Preview(string? folder, JsonObject entry, bool remove = false)
    {
        var dir = (folder ?? string.Empty).Trim().Trim('"');
        if (!Path.IsPathFullyQualified(dir)) return new(dir, Problem: "notAbsolute");
        var file = Path.Combine(Path.GetFullPath(dir), FileName);
        if (!Directory.Exists(dir)) return new(file, Problem: "folderNotFound");

        try
        {
            var bytes = File.Exists(file) ? File.ReadAllBytes(file) : null;
            var token = bytes is null ? "none" : Convert.ToHexString(SHA256.HashData(bytes));
            var before = bytes is null ? string.Empty : new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('\uFEFF');
            JsonObject root = [];
            if (!string.IsNullOrWhiteSpace(before))
            {
                if (JsonNode.Parse(before) is not JsonObject parsed) return new(file, Problem: "notObject");
                root = parsed;
            }

            // Copilot also accepts server names at the top level. Adding mcpServers beside them could hide those servers.
            if (!root.ContainsKey(ServersKey) && root.Count > 0) return new(file, Problem: "noServersKey");
            if (root.ContainsKey(ServersKey) && root[ServersKey] is not JsonObject) return new(file, Problem: "noServersKey");
            var servers = root[ServersKey] as JsonObject;
            var current = servers?[ServerName];
            var others = (servers?.Count ?? 0) - (servers?.ContainsKey(ServerName) == true ? 1 : 0);

            string status;
            if (remove)
            {
                if (servers?.ContainsKey(ServerName) != true) return new(file, "absent", before, before, token, others);
                servers.Remove(ServerName);
                status = "remove";
            }
            else
            {
                if (servers is null) root[ServersKey] = servers = [];
                // Settings the user added to the entry, such as env, are kept.
                var next = current is JsonObject existing ? (JsonObject)existing.DeepClone() : [];
                foreach (var (key, value) in entry) next[key] = value?.DeepClone();
                if (JsonNode.DeepEquals(current, next)) return new(file, "same", before, before, token, others);
                status = bytes is null ? "new" : servers.ContainsKey(ServerName) ? "update" : "add";
                servers[ServerName] = next;
            }

            var after = root.ToJsonString(Indented).Replace("\r\n", "\n") + "\n";
            if (before.Contains("\r\n")) after = after.Replace("\n", "\r\n");
            return new(file, status, before, after, token, others);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) // ArgumentException: a key twice, or not UTF-8.
        {
            return new(file, Problem: "invalidJson", Detail: ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(file, Problem: "io", Detail: ex.Message);
        }
    }

    /// <summary>Writes the change the user reviewed. When the file changed since then, nothing is written.</summary>
    public static McpRegistrationResult Apply(string? folder, JsonObject entry, string? token, bool remove = false)
    {
        var plan = Preview(folder, entry, remove);
        if (plan.Problem is not null) return plan;
        if (plan.Token != token) return plan with { Problem = "changed" };
        if (plan.Status is "same" or "absent") return plan;

        var temp = plan.File + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, plan.After, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            // Without a file at review time, one that appeared since must not be replaced.
            File.Move(temp, plan.File, overwrite: plan.Status != "new");
            return plan with { Written = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return plan with { Problem = "io", Detail = ex.Message };
        }
    }
}
