using System.Text.Json.Serialization;

namespace Decision.Core.Models;

public sealed class PipelineDefinition
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("profileKey")]
    public string ProfileKey { get; set; } = string.Empty;

    /// <summary>
    /// Optional deterministic branches evaluated right after Step 2 (preprocess) without calling any AI model.
    /// When non-empty, each record takes the first enabled branch whose condition matches.
    /// Each branch may target its own decision profile or leave profileKey empty to skip AI completely.
    /// </summary>
    [JsonPropertyName("branches")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PipelineBranchDef>? Branches { get; set; }

    [JsonIgnore]
    public bool HasBranches => Branches is { Count: > 0 };

    [JsonPropertyName("input")]
    public PipelineInputConfig Input { get; set; } = new();

    [JsonPropertyName("preprocess")]
    public PipelinePreprocessConfig Preprocess { get; set; } = new();

    [JsonPropertyName("postActions")]
    public List<PipelinePostActionDef> PostActions { get; set; } = [];

    [JsonPropertyName("tableConfig")]
    public PipelineTableConfig TableConfig { get; set; } = new();

    [JsonPropertyName("schedule")]
    public PipelineScheduleConfig Schedule { get; set; } = new();

    /// <summary>
    /// How many records are judged at the same time (the decision step and chained profiles).
    /// Null uses <see cref="PipelineConcurrency.Default"/>; values are clamped to 1..<see cref="PipelineConcurrency.Max"/>.
    /// </summary>
    [JsonPropertyName("concurrency")]
    public int? Concurrency { get; set; }

    /// <summary>Free-text memos for the input, preprocess, decision and post-process steps. Never sent to a model.</summary>
    [JsonPropertyName("stepNotes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PipelineStepNotes? StepNotes { get; set; }

    /// <summary>
    /// Pipeline-scoped environment variables injected only into preprocess and post-action scripts during execution.
    /// Entries marked <see cref="PipelineEnvVarDef.Secret"/> never store their value in the pipeline JSON;
    /// the actual secret value is stored encrypted locally via <c>PipelineSecretStore</c>.
    /// </summary>
    [JsonPropertyName("env")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PipelineEnvVarDef>? Env { get; set; }
}

/// <summary>One environment variable entry for a pipeline's script steps.</summary>
public sealed class PipelineEnvVarDef
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Plain value for non-secret variables. Always null on disk when <see cref="Secret"/> is true.</summary>
    [JsonPropertyName("value")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Value { get; set; }

    /// <summary>When true, the value is stored locally encrypted in PipelineSecretStore instead of .pipeline.json.</summary>
    [JsonPropertyName("secret")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Secret { get; set; }

    /// <summary>Optional memo explaining what this variable is used for. Never sent to scripts.</summary>
    [JsonPropertyName("note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }
}

public static class PipelineEnvHelper
{
    public static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "DECISION_INPUT_FOLDER",
        "DECISION_INPUT_FILES_JSON",
        "DECISION_INPUT_RECORDS_JSON",
        "DECISION_OUT_JSON",
        "PYTHONUTF8",
        "PYTHONIOENCODING",
        // Dangerous OS, shell, loader, runtime, TLS/CA, and proxy environment variables
        "PATH",
        "PATHEXT",
        "IFS",
        "CDPATH",
        "SHELL",
        "COMSPEC",
        "BASH_ENV",
        "ENV",
        "ZDOTDIR",
        "FPATH",
        "SHELLOPTS",
        "BASHOPTS",
        "PROMPT_COMMAND",
        "PS4",
        "GLOBIGNORE",
        "EXECIGNORE",
        "PSModulePath",
        "PSExecutionPolicyPreference",
        "NODE_OPTIONS",
        "NODE_PATH",
        "NODE_EXTRA_CA_CERTS",
        "NODE_TLS_REJECT_UNAUTHORIZED",
        "PERL5OPT",
        "PERL5LIB",
        "PERL5DB",
        "RUBYOPT",
        "RUBYLIB",
        "RUBYPATH",
        "JAVA_TOOL_OPTIONS",
        "_JAVA_OPTIONS",
        "JDK_JAVA_OPTIONS",
        "DOTNET_STARTUP_HOOKS",
        "DOTNET_ADDITIONAL_DEPS",
        "DOTNET_SHARED_STORE",
        "DOTNET_HOST_PATH",
        "CORECLR_ENABLE_PROFILING",
        "COMPlus_EnableDiagnostics",
        "SSL_CERT_FILE",
        "SSL_CERT_DIR",
        "REQUESTS_CA_BUNDLE",
        "CURL_CA_BUNDLE",
        "OPENSSL_CONF",
        "OPENSSL_MODULES",
        "OPENSSL_ENGINES",
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "ALL_PROXY",
        "FTP_PROXY",
        "NO_PROXY",
        "GIT_SSH",
        "GIT_SSH_COMMAND",
        "GIT_ASKPASS",
        "GIT_EXEC_PATH",
        "GIT_CONFIG_GLOBAL",
        "GIT_CONFIG_SYSTEM",
        "SSH_ASKPASS"
    };

    private static readonly string[] ReservedPrefixes =
    [
        "DYLD_",
        "LD_",
        "PYTHON",
        "CORECLR_PROFILER",
        "BASH_FUNC_"
    ];

    private static readonly string[] ReservedSuffixes =
    [
        "_PROXY"
    ];

    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var s = name.Trim();
        if (s.Length > 128) return false;
        if (!(char.IsAsciiLetter(s[0]) || s[0] == '_')) return false;
        for (var i = 1; i < s.Length; i++)
        {
            var c = s[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_')) return false;
        }
        return true;
    }

    public static bool IsReservedName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var trimmed = name.Trim();
        if (ReservedNames.Contains(trimmed)) return true;
        foreach (var prefix in ReservedPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        foreach (var suffix in ReservedSuffixes)
        {
            if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// Cleans env definitions for persistence in .pipeline.json.
    /// Guarantees secret entries never persist plain values on disk.
    /// </summary>
    public static List<PipelineEnvVarDef>? SanitizeForStorage(List<PipelineEnvVarDef>? env)
    {
        if (env is null || env.Count == 0) return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleaned = new List<PipelineEnvVarDef>();
        foreach (var item in env)
        {
            if (item is null) continue;
            var name = (item.Name ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(name) || !seen.Add(name)) continue;
            cleaned.Add(new PipelineEnvVarDef
            {
                Name = name,
                Value = item.Secret ? null : (item.Value ?? string.Empty),
                Secret = item.Secret,
                Note = string.IsNullOrWhiteSpace(item.Note) ? null : item.Note.Trim()
            });
        }
        return cleaned.Count == 0 ? null : cleaned;
    }

    /// <summary>Validates pipeline env definitions and returns error messages (empty when valid).</summary>
    public static List<string> Validate(List<PipelineEnvVarDef>? env, bool rejectSecretValue = false)
    {
        var errors = new List<string>();
        if (env is null || env.Count == 0) return errors;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < env.Count; i++)
        {
            var item = env[i];
            if (item is null) continue;
            var name = (item.Name ?? string.Empty).Trim();
            if (!IsValidName(name))
            {
                errors.Add($"env[{i}].name '{item.Name}' is invalid. Use letters, digits, and underscores starting with a letter or '_'.");
                continue;
            }
            if (IsReservedName(name))
            {
                errors.Add($"env[{i}].name '{name}' is reserved by Decision Studio.");
            }
            if (!seen.Add(name))
            {
                errors.Add($"env[{i}].name '{name}' is duplicated.");
            }
            if (rejectSecretValue && item.Secret && !string.IsNullOrEmpty(item.Value))
            {
                errors.Add($"env[{i}] ('{name}') is marked secret; do not put secret values in pipeline JSON.");
            }
        }
        return errors;
    }
}

/// <summary>Memos people leave on the pipeline's fixed steps. Display only: the run ignores them.</summary>
public sealed class PipelineStepNotes
{
    [JsonPropertyName("input")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Input { get; set; }

    [JsonPropertyName("preprocess")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Preprocess { get; set; }

    [JsonPropertyName("decision")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Decision { get; set; }

    [JsonPropertyName("post")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Post { get; set; }
}

/// <summary>Bounds for judging pipeline records in parallel.</summary>
public static class PipelineConcurrency
{
    public const int Default = 4;
    public const int Max = 64;

    public static int Resolve(int? value) => Math.Clamp(value ?? Default, 1, Max);
}

public sealed class PipelineInputConfig
{
    [JsonPropertyName("sourceType")]
    public string SourceType { get; set; } = "folder";

    [JsonPropertyName("folderPath")]
    public string FolderPath { get; set; } = string.Empty;

    [JsonPropertyName("filePaths")]
    public List<string> FilePaths { get; set; } = [];

    /// <summary>sourceType "connector": which connector loads the records.</summary>
    [JsonPropertyName("connector")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Decision.Core.Connectors.PipelineConnectorConfig? Connector { get; set; }

    [JsonPropertyName("previousRunId")]
    public string? PreviousRunId { get; set; }

    [JsonPropertyName("previousRouteFilter")]
    public string? PreviousRouteFilter { get; set; }

    [JsonPropertyName("searchPattern")]
    public string SearchPattern { get; set; } = "*.txt;*.md;*.json;*.log;*.csv";

    [JsonPropertyName("excludePattern")]
    public string? ExcludePattern { get; set; } = Decision.Core.Engine.MacMetadataFiles.DefaultExcludePattern;

    [JsonPropertyName("includeSubdirectories")]
    public bool IncludeSubdirectories { get; set; }

    [JsonPropertyName("expandStructuredFiles")]
    public bool ExpandStructuredFiles { get; set; } = true;

    [JsonPropertyName("minSizeBytes")]
    public long? MinSizeBytes { get; set; }

    [JsonPropertyName("maxSizeBytes")]
    public long? MaxSizeBytes { get; set; } = 5L * 1024 * 1024;

    [JsonPropertyName("modifiedWithinHours")]
    public double? ModifiedWithinHours { get; set; }

    [JsonPropertyName("contentContains")]
    public string? ContentContains { get; set; }

    [JsonPropertyName("maxRecords")]
    public int MaxRecords { get; set; } = 500;

    [JsonPropertyName("maxCharsPerRecord")]
    public int MaxCharsPerRecord { get; set; } = 32000;

    /// <summary>Judge a record longer than maxCharsPerRecord in parts instead of cutting it off.</summary>
    [JsonPropertyName("splitLong")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SplitLong { get; set; }

    /// <summary>Judge only what is new or changed since the last Live run.</summary>
    [JsonPropertyName("newOnly")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PipelineNewOnlyConfig? NewOnly { get; set; }

    /// <summary>How images and scanned PDF pages are read: "local" (default), "ai", or "off".</summary>
    [JsonPropertyName("imageReadMode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImageReadMode { get; set; }

    /// <summary>The AI engine for image reading in "ai" mode: "claude" or "copilot".</summary>
    [JsonPropertyName("imageAiEngine")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImageAiEngine { get; set; }

    /// <summary>The model for image reading in "ai" mode.</summary>
    [JsonPropertyName("imageAiModel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImageAiModel { get; set; }

    /// <summary>How many image or scanned PDF pages are sent to OCR at most. Default 50.</summary>
    [JsonPropertyName("maxImagePages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxImagePages { get; set; }
}

public sealed class PipelineNewOnlyConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    /// <summary>The field that tells one item apart. Empty: the file for one-item-per-file input, else the content itself.</summary>
    [JsonPropertyName("keyField")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? KeyField { get; set; }
}

/// <summary>What a run that judged only the new items saw. Null on every other run.</summary>
public sealed class PipelineNewOnlyRun
{
    [JsonPropertyName("newCount")]
    public int NewCount { get; set; }

    [JsonPropertyName("changedCount")]
    public int ChangedCount { get; set; }

    /// <summary>Skipped because they were judged before.</summary>
    [JsonPropertyName("knownCount")]
    public int KnownCount { get; set; }

    /// <summary>Items are remembered that were judged in another way than now.</summary>
    [JsonPropertyName("rulesChanged")]
    public bool RulesChanged { get; set; }

    /// <summary>Records of this run a person looks at: those that ask for one, and errors.</summary>
    [JsonPropertyName("seenCount")]
    public int SeenCount { get; set; }

    [JsonPropertyName("recheckAll")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RecheckAll { get; set; }
}

public sealed class PipelineNewOnlyStatus
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("remembered")]
    public int Remembered { get; set; }

    [JsonPropertyName("lastRunAt")]
    public DateTimeOffset? LastRunAt { get; set; }

    [JsonPropertyName("rulesChanged")]
    public bool RulesChanged { get; set; }

    [JsonPropertyName("maxRecords")]
    public int MaxRecords { get; set; }

    [JsonPropertyName("days")]
    public List<PipelineNewOnlyDay> Days { get; set; } = [];
}

public sealed class PipelineNewOnlyDay
{
    [JsonPropertyName("date")]
    public string Date { get; set; } = string.Empty;

    [JsonPropertyName("arrived")]
    public int Arrived { get; set; }

    [JsonPropertyName("seen")]
    public int Seen { get; set; }
}

public sealed class PipelinePreprocessConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("engine")]
    public string Engine { get; set; } = "powershell";

    [JsonPropertyName("script")]
    public string Script { get; set; } = string.Empty;

    [JsonPropertyName("scriptFile")]
    public string? ScriptFile { get; set; }

    [JsonPropertyName("timeoutSec")]
    public int TimeoutSec { get; set; } = 60;

    [JsonPropertyName("contextKind")]
    public string ContextKind { get; set; } = "text";

    [JsonPropertyName("contextTemplate")]
    public string ContextTemplate { get; set; } = string.Empty;

    /// <summary>
    /// Optional per-record LLM extraction step that runs after input loading (and any preprocess script),
    /// writing structured fields before contextTemplate and branches are evaluated.
    /// </summary>
    [JsonPropertyName("llm")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PipelinePreprocessLlmConfig? Llm { get; set; }
}

/// <summary>
/// Per-record LLM extraction step in Step 2 (preprocess). No tools; extracts structured fields
/// via outputSchema (or writes text to outputField) before Step 3 decision and branches.
/// </summary>
public sealed class PipelinePreprocessLlmConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    /// <summary>"claude" (Claude Code CLI) or "copilot" (GitHub Copilot SDK).</summary>
    [JsonPropertyName("engine")]
    public string Engine { get; set; } = "claude";

    [JsonPropertyName("model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }

    [JsonPropertyName("effort")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Effort { get; set; }

    /// <summary>{{field}} template rendered per record (e.g. {{content}}, {{_json}}).</summary>
    [JsonPropertyName("prompt")]
    public string Prompt { get; set; } = string.Empty;

    [JsonPropertyName("systemPrompt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SystemPrompt { get; set; }

    /// <summary>Optional record field that receives the raw reply text (default "llmOutput" when outputSchema is omitted).</summary>
    [JsonPropertyName("outputField")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutputField { get; set; }

    /// <summary>Records sent to the model at the same time (1..8, default 2).</summary>
    [JsonPropertyName("concurrency")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Concurrency { get; set; }

    [JsonPropertyName("timeoutSec")]
    public int TimeoutSec { get; set; } = 90;

    /// <summary>
    /// JSON Schema the answer must match. Each top-level property of an object answer becomes a record field
    /// available to contextTemplate, branches, and Step 3 profiles.
    /// </summary>
    [JsonPropertyName("outputSchema")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.Nodes.JsonObject? OutputSchema { get; set; }

    /// <summary>Text used instead of calling the model in mock mode. When empty and outputSchema is set, placeholder JSON is generated.</summary>
    [JsonPropertyName("mockOutput")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MockOutput { get; set; }

    /// <summary>Free-text memo for editors. Never sent to a model.</summary>
    [JsonPropertyName("note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }
}

public sealed class PipelinePostActionDef
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("trigger")]
    public string Trigger { get; set; } = "route";

    [JsonPropertyName("routeId")]
    public string? RouteId { get; set; }

    [JsonPropertyName("actionType")]
    public string ActionType { get; set; } = "none";

    [JsonPropertyName("executionMode")]
    public string ExecutionMode { get; set; } = "batch";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("requireConfirmation")]
    public bool RequireConfirmation { get; set; } = true;

    [JsonPropertyName("targetProfileKey")]
    public string? TargetProfileKey { get; set; }

    [JsonPropertyName("contextTemplate")]
    public string? ContextTemplate { get; set; }

    [JsonPropertyName("scriptEngine")]
    public string ScriptEngine { get; set; } = "powershell";

    [JsonPropertyName("script")]
    public string? Script { get; set; }

    [JsonPropertyName("scriptFile")]
    public string? ScriptFile { get; set; }

    [JsonPropertyName("timeoutSec")]
    public int TimeoutSec { get; set; } = 60;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>Free-text memo shown on the flow. Display only: never run or sent to a model.</summary>
    [JsonPropertyName("note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }

    /// <summary>Settings for actionType "llm": one prompt per record (per-item) or one for all matching records (batch), no tools.</summary>
    [JsonPropertyName("llm")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PipelineLlmConfig? Llm { get; set; }

    /// <summary>Settings for actionType "connector": write to Excel, post to Teams / Slack, or run a custom connector.</summary>
    [JsonPropertyName("connector")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Decision.Core.Connectors.PipelineConnectorConfig? Connector { get; set; }

    /// <summary>Settings for actionType "agent": one Claude Code or Copilot run over all matching records, with allowed tools only.</summary>
    [JsonPropertyName("agent")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PipelineAgentConfig? Agent { get; set; }

    [JsonPropertyName("postActions")]
    public List<PipelinePostActionDef> PostActions { get; set; } = [];
}

/// <summary>
/// An LLM step that writes text, never decides a route. Per-item output goes into the record field
/// <see cref="OutputField"/>, so later post-actions, the results table and exports can use it.
/// </summary>
public sealed class PipelineLlmConfig
{
    /// <summary>"claude" (Claude Code CLI) or "copilot" (GitHub Copilot SDK).</summary>
    [JsonPropertyName("engine")]
    public string Engine { get; set; } = "claude";

    [JsonPropertyName("model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }

    [JsonPropertyName("effort")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Effort { get; set; }

    /// <summary>{{field}} template. Per-item: the record's fields and _route/_routeLabel/_answers. Batch: {{_records}} (JSON) and {{_count}}.</summary>
    [JsonPropertyName("prompt")]
    public string Prompt { get; set; } = string.Empty;

    [JsonPropertyName("systemPrompt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SystemPrompt { get; set; }

    /// <summary>Per-item only: the record field that receives the text.</summary>
    [JsonPropertyName("outputField")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutputField { get; set; }

    /// <summary>Records sent to the model at the same time in per-item mode (1..8, default 2).</summary>
    [JsonPropertyName("concurrency")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Concurrency { get; set; }

    /// <summary>
    /// JSON Schema the answer must match (type, required, properties, items, enum, additionalProperties: false).
    /// Claude Code enforces it with --json-schema; Copilot is asked for it and the reply is checked (one retry).
    /// Each top-level property of an object answer becomes a record field.
    /// </summary>
    [JsonPropertyName("outputSchema")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.Nodes.JsonObject? OutputSchema { get; set; }

    /// <summary>Text used instead of calling the model in mock mode. It is a {{field}} template too.</summary>
    [JsonPropertyName("mockOutput")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MockOutput { get; set; }

    public const int DefaultConcurrency = 2;
    public const int MaxConcurrency = 8;
}

/// <summary>
/// A Claude Code or GitHub Copilot run over the matching records. The records are written to records.json in a run folder
/// under <see cref="WorkDirectory"/>; the agent may use only <see cref="AllowedTools"/> inside that directory.
/// </summary>
public sealed class PipelineAgentConfig
{
    /// <summary>"claude" (Claude Code CLI) or "copilot" (GitHub Copilot SDK).</summary>
    [JsonPropertyName("engine")]
    public string Engine { get; set; } = "claude";

    [JsonPropertyName("model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }

    [JsonPropertyName("effort")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Effort { get; set; }

    /// <summary>{{field}} template with {{_recordsFile}}, {{_runDir}}, {{_workDir}} and {{_count}}.</summary>
    [JsonPropertyName("task")]
    public string Task { get; set; } = string.Empty;

    [JsonPropertyName("systemPrompt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SystemPrompt { get; set; }

    /// <summary>Folder the agent works in. A relative path is resolved against the folder that holds pipelines/.</summary>
    [JsonPropertyName("workDirectory")]
    public string WorkDirectory { get; set; } = string.Empty;

    /// <summary>Record field that receives the agent's final reply on every matching record (default "agentOutput").</summary>
    [JsonPropertyName("outputField")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutputField { get; set; }

    /// <summary>JSON Schema for the agent's final reply; its top-level properties are written to every matching record.</summary>
    [JsonPropertyName("outputSchema")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.Nodes.JsonObject? OutputSchema { get; set; }

    /// <summary>Tools the agent may use, in Claude Code style: "Read", "Glob", "Grep", "Write(out/**)", "Edit". Bash and other code-running tools are refused. For Copilot they map to view/glob/grep/create/edit.</summary>
    [JsonPropertyName("allowedTools")]
    public List<string> AllowedTools { get; set; } = ["Read", "Glob", "Grep"];

    [JsonPropertyName("maxTurns")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxTurns { get; set; }

    [JsonPropertyName("maxBudgetUsd")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? MaxBudgetUsd { get; set; }

    [JsonPropertyName("mockOutput")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MockOutput { get; set; }

    public const int DefaultMaxTurns = 20;

    /// <summary>Tools that run commands or code. The agent step never allows them.</summary>
    public static readonly string[] BlockedTools = ["Bash", "PowerShell", "BashOutput", "KillShell", "WebFetch", "NotebookEdit"];

    /// <summary>What "*" or "all" in allowedTools stands for: every file tool, inside the work folder only.</summary>
    public static readonly string[] AllFileTools = ["Read", "Glob", "Grep", "Write", "Edit"];

    /// <summary>The only tool names an agent step accepts (Claude Code names and their Copilot equivalents). Anything else is refused.</summary>
    public static readonly string[] FileToolNames = ["Read", "Glob", "Grep", "Write", "Edit", "MultiEdit", "LS", "view", "glob", "grep", "create", "edit", "apply_patch", "str_replace_editor"];
}

public sealed class PipelineBranchDef
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("color")]
    public string Color { get; set; } = "info";

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    /// <summary>Free-text memo shown on the flow. Display only: never run or sent to a model.</summary>
    [JsonPropertyName("note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Deterministic condition evaluated against the preprocessed record fields (and JSON context if applicable).
    /// Supports input dot-paths, numeric/string operators, nested all/any, and isDefault. Never calls a model.
    /// </summary>
    [JsonPropertyName("condition")]
    public DecisionRouteCondition Condition { get; set; } = new();

    /// <summary>
    /// Decision profile for records matched by this branch.
    /// Leave null or empty to skip AI judgement completely and flow directly into this branch's postActions.
    /// </summary>
    [JsonPropertyName("profileKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileKey { get; set; }

    /// <summary>Optional contextKind override ("text" | "json") for this branch's profile.</summary>
    [JsonPropertyName("contextKind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContextKind { get; set; }

    /// <summary>Optional {{field}} template override for this branch's profile.</summary>
    [JsonPropertyName("contextTemplate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContextTemplate { get; set; }

    [JsonPropertyName("postActions")]
    public List<PipelinePostActionDef> PostActions { get; set; } = [];

    [JsonIgnore]
    public bool SkipsAi => string.IsNullOrWhiteSpace(ProfileKey);
}

public sealed class PipelineTableConfig
{
    [JsonPropertyName("hiddenColumns")]
    public List<string> HiddenColumns { get; set; } = [];

    [JsonPropertyName("columnOrder")]
    public List<string> ColumnOrder { get; set; } = [];

    /// <summary>Result-table columns pinned to the left edge, in order. Ids are "in:&lt;field&gt;" or "q:&lt;question&gt;".</summary>
    [JsonPropertyName("pinnedColumns")]
    public List<string> PinnedColumns { get; set; } = [];

    /// <summary>
    /// How the Use side shows the results: "marks" is a table of records against questions with a circle or a cross,
    /// "words" the same table with the answers written out, empty a list with one result per record.
    /// </summary>
    [JsonPropertyName("answerTable")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnswerTable { get; set; }
}

public sealed class PipelineScheduleConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("intervalMinutes")]
    public int IntervalMinutes { get; set; } = 60;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("allowAutoScripts")]
    public bool AllowAutoScripts { get; set; }
}

public sealed class StoredPipelineDocument
{
    [JsonPropertyName("pipelineKey")]
    public string PipelineKey { get; set; } = string.Empty;

    [JsonPropertyName("folderPath")]
    public string FolderPath { get; set; } = string.Empty;

    [JsonPropertyName("pipeline")]
    public PipelineDefinition Pipeline { get; set; } = new();
}

public sealed class PipelineRecord
{
    [JsonPropertyName("recordId")]
    public string RecordId { get; set; } = string.Empty;

    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    [JsonPropertyName("fields")]
    public Dictionary<string, object?> Fields { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("contextKind")]
    public string ContextKind { get; set; } = "text";

    [JsonPropertyName("contextText")]
    public string ContextText { get; set; } = string.Empty;

    [JsonPropertyName("contextPreview")]
    public string ContextPreview { get; set; } = string.Empty;

    [JsonPropertyName("truncated")]
    public bool Truncated { get; set; }

    /// <summary>Judged in parts of this many characters when it is longer (input.splitLong).</summary>
    [JsonPropertyName("splitAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SplitAt { get; set; }

    [JsonPropertyName("branchId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchId { get; set; }

    [JsonPropertyName("branchLabel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchLabel { get; set; }

    [JsonPropertyName("branchColor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchColor { get; set; }

    [JsonPropertyName("branchProfileKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchProfileKey { get; set; }

    [JsonPropertyName("branchSkippedAi")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? BranchSkippedAi { get; set; }

    /// <summary>What of the prepared input does not match the inputSchema of the profile that will judge it. Null when it matches or no AI judges it.</summary>
    [JsonPropertyName("inputProblems")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<InputProblem>? InputProblems { get; set; }
}

public sealed class PipelineLogEntry
{
    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;

    [JsonPropertyName("level")]
    public string Level { get; set; } = "info";

    [JsonPropertyName("stage")]
    public string Stage { get; set; } = "input";

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}

public sealed class PipelinePreprocessResult
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("recordCount")]
    public int RecordCount { get; set; }

    [JsonPropertyName("columns")]
    public List<string> Columns { get; set; } = [];

    [JsonPropertyName("records")]
    public List<PipelineRecord> Records { get; set; } = [];

    [JsonPropertyName("logs")]
    public List<PipelineLogEntry> Logs { get; set; } = [];

    [JsonPropertyName("durationMs")]
    public long DurationMs { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("filteredOutCount")]
    public int FilteredOutCount { get; set; }

    [JsonPropertyName("skippedCount")]
    public int SkippedCount { get; set; }

    [JsonPropertyName("llmCostUsd")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? LlmCostUsd { get; set; }

    [JsonPropertyName("llmErrorCount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int LlmErrorCount { get; set; }

    /// <summary>An OCR note about how images and scanned pages were read (e.g. ocr_no_japanese_pack).</summary>
    [JsonPropertyName("ocrWarning")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OcrWarning { get; set; }
}

public sealed class PipelineChainedResult
{
    [JsonPropertyName("actionId")]
    public string ActionId { get; set; } = string.Empty;

    [JsonPropertyName("targetProfileKey")]
    public string TargetProfileKey { get; set; } = string.Empty;

    [JsonPropertyName("targetProfileName")]
    public string? TargetProfileName { get; set; }

    [JsonPropertyName("execution")]
    public DecisionExecutionResult Execution { get; set; } = new();
}

public sealed class PipelineRecordResult
{
    /// <summary>Judged again because its content changed (input.newOnly).</summary>
    [JsonPropertyName("changed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Changed { get; set; }

    [JsonPropertyName("recordId")]
    public string RecordId { get; set; } = string.Empty;

    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    [JsonPropertyName("fields")]
    public Dictionary<string, object?> Fields { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("contextKind")]
    public string ContextKind { get; set; } = "text";

    [JsonPropertyName("contextText")]
    public string ContextText { get; set; } = string.Empty;

    [JsonPropertyName("contextPreview")]
    public string ContextPreview { get; set; } = string.Empty;

    [JsonPropertyName("truncated")]
    public bool Truncated { get; set; }

    /// <summary>Judged in parts of this many characters when it is longer (input.splitLong).</summary>
    [JsonPropertyName("splitAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SplitAt { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = "ok";

    [JsonPropertyName("note")]
    public string? Note { get; set; }

    [JsonPropertyName("branchId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchId { get; set; }

    [JsonPropertyName("branchLabel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchLabel { get; set; }

    [JsonPropertyName("branchColor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchColor { get; set; }

    [JsonPropertyName("profileKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileKey { get; set; }

    [JsonPropertyName("skippedAi")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SkippedAi { get; set; }

    /// <summary>For a dry run, which has no execution: see <see cref="PipelineRecord.InputProblems"/>.</summary>
    [JsonPropertyName("inputProblems")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<InputProblem>? InputProblems { get; set; }

    [JsonPropertyName("execution")]
    public DecisionExecutionResult? Execution { get; set; }

    [JsonPropertyName("chainedResults")]
    public List<PipelineChainedResult> ChainedResults { get; set; } = [];

    /// <summary>What a person decided about this record in the review inbox. Steps follow this route, not the AI's.</summary>
    [JsonPropertyName("review")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PipelineRecordReview? Review { get; set; }
}

public sealed class PipelinePostActionRunResult
{
    [JsonPropertyName("actionId")]
    public string ActionId { get; set; } = string.Empty;

    [JsonPropertyName("branchId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchId { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("trigger")]
    public string Trigger { get; set; } = "route";

    [JsonPropertyName("routeId")]
    public string? RouteId { get; set; }

    [JsonPropertyName("actionType")]
    public string ActionType { get; set; } = "none";

    [JsonPropertyName("executionMode")]
    public string ExecutionMode { get; set; } = "batch";

    [JsonPropertyName("targetRecordCount")]
    public int TargetRecordCount { get; set; }

    [JsonPropertyName("targetRecordIds")]
    public List<string> TargetRecordIds { get; set; } = [];

    [JsonPropertyName("status")]
    public string Status { get; set; } = "ok";

    [JsonPropertyName("exitCode")]
    public int? ExitCode { get; set; }

    [JsonPropertyName("durationMs")]
    public long DurationMs { get; set; }

    [JsonPropertyName("outputPreview")]
    public string? OutputPreview { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("scriptPreview")]
    public string? ScriptPreview { get; set; }

    [JsonPropertyName("targetProfileKey")]
    public string? TargetProfileKey { get; set; }

    /// <summary>Full text an llm (batch) or agent step returned.</summary>
    [JsonPropertyName("outputText")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutputText { get; set; }

    /// <summary>Per-item llm step: the record field it wrote.</summary>
    [JsonPropertyName("outputField")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutputField { get; set; }

    /// <summary>llm and agent steps: the record fields written with an answer of its own for each record.</summary>
    [JsonPropertyName("recordFields")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? RecordFields { get; set; }

    [JsonPropertyName("costUsd")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CostUsd { get; set; }

    /// <summary>Agent step: the run folder that holds records.json.</summary>
    [JsonPropertyName("workDirectory")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkDirectory { get; set; }

    [JsonPropertyName("logs")]
    public List<string> Logs { get; set; } = [];
}

public sealed class PipelineInlineFile
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("relativePath")]
    public string RelativePath { get; set; } = string.Empty;

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    /// <summary>The bytes of the file, so one that is not UTF-8 text survives. Text is used without them.</summary>
    [JsonPropertyName("data")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? Data { get; set; }

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("lastModifiedMs")]
    public long? LastModifiedMs { get; set; }
}

public sealed class PipelineRunRequest
{
    [JsonPropertyName("pipelineKey")]
    public string? PipelineKey { get; set; }

    [JsonPropertyName("pipeline")]
    public PipelineDefinition? Pipeline { get; set; }

    [JsonPropertyName("profile")]
    public DecisionProfile? Profile { get; set; }

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("thresholdOverride")]
    public double? ThresholdOverride { get; set; }

    [JsonPropertyName("dryRun")]
    public bool DryRun { get; set; }

    [JsonPropertyName("autoRunPostActions")]
    public bool AutoRunPostActions { get; set; } = true;

    [JsonPropertyName("allowAutoScripts")]
    public bool AllowAutoScripts { get; set; }

    /// <summary>A few records tried from Home while a pipeline is being made: they do not enter the review inbox.</summary>
    [JsonPropertyName("trial")]
    public bool Trial { get; set; }

    /// <summary>The preloaded records came from files handed over once, not from the saved input.</summary>
    [JsonPropertyName("oneOff")]
    public bool OneOff { get; set; }

    /// <summary>With input.newOnly: judge the remembered items again too.</summary>
    [JsonPropertyName("recheckAll")]
    public bool RecheckAll { get; set; }

    /// <summary>Started by a schedule, not by a person. A scheduled run that finds nothing new leaves no run behind.</summary>
    [JsonIgnore]
    public bool Scheduled { get; set; }

    [JsonPropertyName("approvedActionIds")]
    public List<string>? ApprovedActionIds { get; set; }

    [JsonPropertyName("preloadedRecords")]
    public List<PipelineRecord>? PreloadedRecords { get; set; }

    [JsonPropertyName("selectedRecordIds")]
    public List<string>? SelectedRecordIds { get; set; }

    [JsonPropertyName("inlineFiles")]
    public List<PipelineInlineFile>? InlineFiles { get; set; }

    /// <summary>
    /// "claude" or "copilot". When set, every llm / agent post-action runs on this engine instead of the one in its own config
    /// (the stored pipeline is not changed). Null or empty keeps each step's configured engine.
    /// </summary>
    [JsonPropertyName("aiEngineOverride")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AiEngineOverride { get; set; }
}

public sealed class PipelineQuestionColumn
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("instructions")]
    public string Instructions { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; set; }
}

public sealed class PipelineRunResult
{
    [JsonPropertyName("runId")]
    public string RunId { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;

    [JsonPropertyName("pipelineKey")]
    public string PipelineKey { get; set; } = string.Empty;

    [JsonPropertyName("pipelineName")]
    public string PipelineName { get; set; } = string.Empty;

    [JsonPropertyName("profileKey")]
    public string ProfileKey { get; set; } = string.Empty;

    [JsonPropertyName("profileId")]
    public string ProfileId { get; set; } = string.Empty;

    [JsonPropertyName("profileName")]
    public string ProfileName { get; set; } = string.Empty;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("dryRun")]
    public bool DryRun { get; set; }

    [JsonPropertyName("threshold")]
    public double Threshold { get; set; }

    /// <summary>Run on files handed over once: its results are not those of the usual input.</summary>
    [JsonPropertyName("oneOff")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OneOff { get; set; }

    /// <summary>An OCR note about how images and scanned pages were read (e.g. ocr_no_japanese_pack).</summary>
    [JsonPropertyName("ocrWarning")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OcrWarning { get; set; }

    /// <summary>How many records were judged at the same time in this run.</summary>
    [JsonPropertyName("concurrency")]
    public int Concurrency { get; set; } = 1;

    [JsonPropertyName("durationMs")]
    public long DurationMs { get; set; }

    [JsonPropertyName("columns")]
    public List<string> Columns { get; set; } = [];

    [JsonPropertyName("questionColumns")]
    public List<PipelineQuestionColumn> QuestionColumns { get; set; } = [];

    [JsonPropertyName("totalRecords")]
    public int TotalRecords { get; set; }

    [JsonPropertyName("processedCount")]
    public int ProcessedCount { get; set; }

    [JsonPropertyName("skippedCount")]
    public int SkippedCount { get; set; }

    [JsonPropertyName("filteredOutCount")]
    public int FilteredOutCount { get; set; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; set; }

    [JsonPropertyName("routeCounts")]
    public Dictionary<string, int> RouteCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("records")]
    public List<PipelineRecordResult> Records { get; set; } = [];

    [JsonPropertyName("postActionResults")]
    public List<PipelinePostActionRunResult> PostActionResults { get; set; } = [];

    [JsonPropertyName("logs")]
    public List<PipelineLogEntry> Logs { get; set; } = [];

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    [JsonPropertyName("newOnly")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PipelineNewOnlyRun? NewOnly { get; set; }

    [JsonPropertyName("hasBranches")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasBranches { get; set; }

    [JsonPropertyName("unmatchedCount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int UnmatchedCount { get; set; }

    [JsonPropertyName("branchSummaries")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PipelineBranchRunSummary>? BranchSummaries { get; set; }

    /// <summary>Version of the pipeline that ran (see DefinitionVersionStore).</summary>
    [JsonPropertyName("pipelineHash")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PipelineHash { get; set; }

    /// <summary>Version of every profile that judged records, by profile key.</summary>
    [JsonPropertyName("profileHashes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? ProfileHashes { get; set; }
}

public sealed class PipelineBranchRunSummary
{
    [JsonPropertyName("branchId")]
    public string BranchId { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("color")]
    public string Color { get; set; } = "info";

    [JsonPropertyName("profileKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileKey { get; set; }

    [JsonPropertyName("profileName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileName { get; set; }

    [JsonPropertyName("skippedAi")]
    public bool SkippedAi { get; set; }

    [JsonPropertyName("threshold")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Threshold { get; set; }

    [JsonPropertyName("recordCount")]
    public int RecordCount { get; set; }

    [JsonPropertyName("processedCount")]
    public int ProcessedCount { get; set; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; set; }

    [JsonPropertyName("routeCounts")]
    public Dictionary<string, int> RouteCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("questionColumns")]
    public List<PipelineQuestionColumn> QuestionColumns { get; set; } = [];
}

public sealed class PipelineRunSummary
{
    [JsonPropertyName("runId")]
    public string RunId { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; set; }

    [JsonPropertyName("pipelineKey")]
    public string PipelineKey { get; set; } = string.Empty;

    [JsonPropertyName("pipelineName")]
    public string PipelineName { get; set; } = string.Empty;

    [JsonPropertyName("profileKey")]
    public string ProfileKey { get; set; } = string.Empty;

    [JsonPropertyName("profileName")]
    public string ProfileName { get; set; } = string.Empty;

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("totalRecords")]
    public int TotalRecords { get; set; }

    [JsonPropertyName("processedCount")]
    public int ProcessedCount { get; set; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; set; }

    [JsonPropertyName("routeCounts")]
    public Dictionary<string, int> RouteCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("durationMs")]
    public long DurationMs { get; set; }

    [JsonPropertyName("hasBranches")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasBranches { get; set; }

    [JsonPropertyName("newOnly")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PipelineNewOnlyRun? NewOnly { get; set; }

    [JsonPropertyName("branchCount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int BranchCount { get; set; }

    /// <summary>Run on files handed over once: its results are not those of the usual input.</summary>
    [JsonPropertyName("oneOff")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OneOff { get; set; }

    /// <summary>Per-branch counts (no question columns) so a run list can show "要対応 12 · 要確認 18" without loading the run.</summary>
    [JsonPropertyName("branches")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PipelineBranchRunSummary>? Branches { get; set; }
}

public sealed class PipelineRecordRerunRequest
{
    [JsonPropertyName("profileKey")]
    public string ProfileKey { get; set; } = string.Empty;

    [JsonPropertyName("profile")]
    public DecisionProfile? Profile { get; set; }

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("thresholdOverride")]
    public double? ThresholdOverride { get; set; }

    [JsonPropertyName("contextTemplate")]
    public string? ContextTemplate { get; set; }

    [JsonPropertyName("contextKind")]
    public string? ContextKind { get; set; }

    /// <summary>Records judged at the same time; null uses the default.</summary>
    [JsonPropertyName("concurrency")]
    public int? Concurrency { get; set; }

    [JsonPropertyName("records")]
    public List<PipelineRecord> Records { get; set; } = [];
}

public sealed class PipelinePostActionExecuteRequest
{
    [JsonPropertyName("action")]
    public PipelinePostActionDef Action { get; set; } = new();

    [JsonPropertyName("records")]
    public List<PipelineRecordResult> Records { get; set; } = [];

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "mock";

    [JsonPropertyName("thresholdOverride")]
    public double? ThresholdOverride { get; set; }

    [JsonPropertyName("pipelineKey")]
    public string? PipelineKey { get; set; }

    /// <summary>Records judged at the same time by a chained profile; null uses the default.</summary>
    [JsonPropertyName("concurrency")]
    public int? Concurrency { get; set; }

    [JsonPropertyName("runId")]
    public string? RunId { get; set; }

    [JsonPropertyName("parentActionId")]
    public string? ParentActionId { get; set; }

    [JsonPropertyName("branchId")]
    public string? BranchId { get; set; }

    [JsonPropertyName("env")]
    public List<PipelineEnvVarDef>? Env { get; set; }

    /// <summary>
    /// The caller approves a waiting step (rather than running a configured step again on purpose), so the request is
    /// refused when the review inbox already ran or rejected that step.
    /// </summary>
    [JsonPropertyName("approvesPending")]
    public bool ApprovesPending { get; set; }
}

public sealed class PipelinePreprocessRequest
{
    /// <summary>Count what a new-only run would judge: known records are left out and no LLM is asked.</summary>
    [JsonPropertyName("newOnly")]
    public bool NewOnly { get; set; }

    [JsonPropertyName("pipeline")]
    public PipelineDefinition Pipeline { get; set; } = new();

    [JsonPropertyName("pipelineKey")]
    public string? PipelineKey { get; set; }

    [JsonPropertyName("inlineFiles")]
    public List<PipelineInlineFile>? InlineFiles { get; set; }

    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    /// <summary>The profile open in the editor with its unsaved edits, used for the input check instead of the saved one.</summary>
    [JsonPropertyName("profile")]
    public DecisionProfile? Profile { get; set; }

    [JsonPropertyName("profileKey")]
    public string? ProfileKey { get; set; }
}

public sealed class PipelineXlsxExportRequest
{
    [JsonPropertyName("run")]
    public PipelineRunResult Run { get; set; } = new();

    [JsonPropertyName("visibleColumns")]
    public List<string>? VisibleColumns { get; set; }

    /// <summary>The rows as a screen shows them. Without it every record is written, in the order of the run.</summary>
    [JsonPropertyName("screen")]
    public PipelineXlsxScreen? Screen { get; set; }
}

/// <summary>Which records a screen shows, in its order, and the columns only that screen can word (result, reason).</summary>
public sealed class PipelineXlsxScreen
{
    [JsonPropertyName("headers")]
    public List<string> Headers { get; set; } = [];

    [JsonPropertyName("rows")]
    public List<PipelineXlsxScreenRow> Rows { get; set; } = [];
}

public sealed class PipelineXlsxScreenRow
{
    [JsonPropertyName("recordId")]
    public string RecordId { get; set; } = string.Empty;

    [JsonPropertyName("values")]
    public List<string?> Values { get; set; } = [];
}
