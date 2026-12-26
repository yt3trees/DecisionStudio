using System.Text.Json.Nodes;

namespace Decision.Core.Guard;

/// <summary>What the guard does, kept in the user settings so the hook (a separate process) reads the same choices.</summary>
public sealed class GuardSettings
{
    public const string WhenClosedLeave = "leave";
    public const string WhenClosedJudge = "judge";

    /// <summary>Profile that judges. Null takes the sample safety gate, or the built-in one.</summary>
    public string? ProfileKey { get; set; }

    /// <summary>Answer "allow" (no confirmation) when judged safe. Off by default.</summary>
    public bool SkipConfirm { get; set; }

    public string WhenClosed { get; set; } = WhenClosedLeave;

    /// <summary>"ja" or "en": the language of the reasons shown in Claude Code.</summary>
    public string Language { get; set; } = "ja";

    public Dictionary<string, GuardRuleSetting> Rules { get; set; } = [];
    public List<GuardCustomRule> Custom { get; set; } = [];

    /// <summary>Where the hook was registered from this app. The settings files themselves say whether it still is.</summary>
    public List<GuardTarget> Targets { get; set; } = [];

    // The hook runs inside somebody's project, so it must not look for these from its working folder:
    // a repository could then bring its own rules that let everything through.
    public string? ProfilesDir { get; set; }
    public string? LogDir { get; set; }
}

public sealed class GuardRuleSetting
{
    public bool Enabled { get; set; } = true;
    public string? Action { get; set; }
}

public sealed class GuardCustomRule
{
    public string Id { get; set; } = string.Empty;
    public string Pattern { get; set; } = string.Empty;
    public string Action { get; set; } = GuardDecision.Ask;
    public bool Enabled { get; set; } = true;
}

/// <param name="Scope">"project" (folder/.claude/settings.local.json) or "all" (~/.claude/settings.json).</param>
public sealed record GuardTarget(string Scope, string? Folder);

public static class GuardDecision
{
    /// <summary>Nothing is answered: Claude Code asks as it usually would.</summary>
    public const string Pass = "pass";
    public const string Allow = "allow";
    public const string Ask = "ask";
    public const string Deny = "deny";
}

public static class GuardBasis
{
    public const string Fixed = "fixed";
    public const string Fast = "fast";
    public const string Ai = "ai";
    public const string Error = "error";
}

/// <summary>One tool call about to be made.</summary>
public sealed class GuardCall
{
    public string ToolName { get; set; } = string.Empty;
    public JsonObject? ToolInput { get; set; }
    public string? Cwd { get; set; }
    public string? ProjectDir { get; set; }
}

public sealed class GuardVerdict
{
    public string Decision { get; set; } = GuardDecision.Ask;
    public string Basis { get; set; } = GuardBasis.Error;
    public string Reason { get; set; } = string.Empty;
    public string? RuleId { get; set; }
    public long Ms { get; set; }
}

public sealed class GuardLogEntry
{
    public DateTimeOffset Time { get; set; }
    public string Folder { get; set; } = string.Empty;
    public string Tool { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public string Decision { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string Basis { get; set; } = string.Empty;
    public string? RuleId { get; set; }
    public long Ms { get; set; }
}
