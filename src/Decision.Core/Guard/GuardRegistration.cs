using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Decision.Core.Guard;

/// <summary>What registering would do, or did. Problem is a code the screen translates; nothing is written when it is set.</summary>
/// <param name="Status">new (no file yet), add, update, same, remove or absent.</param>
public sealed record GuardRegistrationResult(
    string File, string Status = "", string Before = "", string After = "", string Token = "",
    bool Written = false, string? Problem = null, string? Detail = null, bool HooksDisabled = false);

/// <summary>
/// Puts the guard hook into a Claude Code settings file and takes it out again. Our hooks are the ones whose
/// arguments contain "guard-hook"; everything else in the file stays. A file that cannot be read safely is left alone.
/// </summary>
public sealed class GuardRegistration(string home, string? cliExe, string settingsPath)
{
    public const string HookName = "guard-hook";
    public const string Matcher = "Bash|PowerShell|Write|Edit|MultiEdit|NotebookEdit|WebFetch";
    public const string ScopeAll = "all";
    public const string ScopeProject = "project";
    private const string Event = "PreToolUse";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private bool CliExists => cliExe is not null && System.IO.File.Exists(cliExe);

    private JsonObject Group() => new()
    {
        ["matcher"] = Matcher,
        ["hooks"] = new JsonArray(new JsonObject
        {
            ["type"] = "command",
            ["command"] = cliExe,
            ["args"] = new JsonArray(HookName, "--settings", settingsPath),
            ["timeout"] = 30
        })
    };

    private static bool IsOurs(JsonNode? hook) =>
        hook is JsonObject o && o["args"] is JsonArray args
        && args.Any(a => a is JsonValue v && v.TryGetValue<string>(out var s) && s == HookName);

    public string? FileFor(string scope, string? folder)
    {
        if (scope == ScopeAll) return Path.Combine(home, ".claude", "settings.json");
        var dir = (folder ?? string.Empty).Trim().Trim('"');
        return Path.IsPathFullyQualified(dir) ? Path.Combine(Path.GetFullPath(dir), ".claude", "settings.local.json") : null;
    }

    public GuardRegistrationResult Preview(string scope, string? folder, bool remove = false)
    {
        var file = FileFor(scope, folder);
        if (file is null) return new((folder ?? string.Empty).Trim(), Problem: "notAbsolute");
        var project = scope == ScopeAll ? home : Path.GetDirectoryName(Path.GetDirectoryName(file)!)!;
        if (scope != ScopeAll && !Directory.Exists(project)) return new(file, Problem: "folderNotFound");
        if (!remove && !CliExists) return new(file, Problem: "noCli", Detail: cliExe);

        try
        {
            var bytes = System.IO.File.Exists(file) ? System.IO.File.ReadAllBytes(file) : null;
            var token = bytes is null ? "none" : Convert.ToHexString(SHA256.HashData(bytes));
            var before = bytes is null ? string.Empty : new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('\uFEFF');
            JsonObject root = [];
            if (!string.IsNullOrWhiteSpace(before))
            {
                if (JsonNode.Parse(before) is not JsonObject parsed) return new(file, Problem: "notObject");
                root = parsed;
            }

            var disabled = HooksDisabled(root) || OtherFilesDisableHooks(file, project);
            var original = root.DeepClone();
            if (root.ContainsKey("hooks") && root["hooks"] is not JsonObject) return new(file, Problem: "hooksShape");
            var hooks = root["hooks"] as JsonObject;
            if (hooks is not null && hooks.ContainsKey(Event) && hooks[Event] is not JsonArray) return new(file, Problem: "hooksShape");
            var groups = hooks?[Event] as JsonArray;

            // Take our hooks out, remembering where they were, and drop groups that held nothing else.
            var at = -1;
            for (var i = 0; groups is not null && i < groups.Count; i++)
            {
                if (groups[i] is not JsonObject group || group["hooks"] is not JsonArray list || !list.Any(IsOurs)) continue;
                if (at < 0) at = i;
                for (var j = list.Count - 1; j >= 0; j--)
                {
                    if (IsOurs(list[j])) list.RemoveAt(j);
                }

                if (list.Count == 0) groups.RemoveAt(i--);
            }

            string status;
            if (remove)
            {
                if (at < 0) return new(file, "absent", before, before, token, HooksDisabled: disabled);
                if (groups!.Count == 0) hooks!.Remove(Event);
                if (hooks!.Count == 0) root.Remove("hooks");
                status = "remove";
            }
            else
            {
                if (hooks is null) root["hooks"] = hooks = [];
                if (groups is null) hooks[Event] = groups = [];
                groups.Insert(at < 0 ? groups.Count : Math.Min(at, groups.Count), Group());
                if (JsonNode.DeepEquals(original, root)) return new(file, "same", before, before, token, HooksDisabled: disabled);
                status = bytes is null ? "new" : at < 0 ? "add" : "update";
            }

            var after = root.ToJsonString(Indented).Replace("\r\n", "\n") + "\n";
            if (before.Contains("\r\n")) after = after.Replace("\n", "\r\n");
            return new(file, status, before, after, token, HooksDisabled: disabled);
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
    public GuardRegistrationResult Apply(string scope, string? folder, string? token, bool remove = false)
    {
        var plan = Preview(scope, folder, remove);
        if (plan.Problem is not null) return plan;
        if (plan.Token != token) return plan with { Problem = "changed" };
        if (plan.Status is "same" or "absent") return plan;

        var temp = plan.File + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(plan.File)!);
            System.IO.File.WriteAllText(temp, plan.After, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            // Without a file at review time, one that appeared since must not be replaced.
            System.IO.File.Move(temp, plan.File, overwrite: plan.Status != "new");
            return plan with { Written = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { System.IO.File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return plan with { Problem = "io", Detail = ex.Message };
        }
    }

    /// <summary>
    /// What the file says now: on, off, exeMissing (registered, but the program it names is gone, so nothing is checked),
    /// broken (cannot be read) or folderMissing.
    /// </summary>
    public (string State, bool HooksDisabled) Inspect(string scope, string? folder)
    {
        var file = FileFor(scope, folder);
        if (file is null) return ("folderMissing", false);
        var project = scope == ScopeAll ? home : Path.GetDirectoryName(Path.GetDirectoryName(file)!)!;
        if (scope != ScopeAll && !Directory.Exists(project)) return ("folderMissing", false);
        try
        {
            var others = OtherFilesDisableHooks(file, project);
            if (!System.IO.File.Exists(file)) return ("off", others);
            if (JsonNode.Parse(System.IO.File.ReadAllText(file).TrimStart('\uFEFF')) is not JsonObject root) return ("broken", others);
            var disabled = others || HooksDisabled(root);
            var mine = ((root["hooks"] as JsonObject)?[Event] as JsonArray)?
                .SelectMany(g => (g as JsonObject)?["hooks"] as JsonArray ?? [])
                .Where(IsOurs).OfType<JsonObject>().ToList();
            if (mine is not { Count: > 0 }) return ("off", disabled);
            var runs = mine.Any(h => h["command"] is JsonValue v && v.TryGetValue<string>(out var exe) && System.IO.File.Exists(exe));
            return (runs ? "on" : "exeMissing", disabled);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return ("broken", false);
        }
    }

    private static bool HooksDisabled(JsonObject root) => root["disableAllHooks"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>disableAllHooks in another settings file that applies to the same folder.</summary>
    private bool OtherFilesDisableHooks(string file, string project) => new[]
    {
        Path.Combine(home, ".claude", "settings.json"),
        Path.Combine(project, ".claude", "settings.json"),
        Path.Combine(project, ".claude", "settings.local.json")
    }.Where(f => !f.Equals(file, StringComparison.OrdinalIgnoreCase)).Any(f =>
    {
        try
        {
            return System.IO.File.Exists(f) && JsonNode.Parse(System.IO.File.ReadAllText(f).TrimStart('\uFEFF')) is JsonObject o && HooksDisabled(o);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    });
}
