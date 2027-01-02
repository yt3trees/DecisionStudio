using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Decision.Core.Chat;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Portable;
using Decision.Core.Storage;

namespace Decision.Mcp;

public sealed partial class McpServerHost
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Tool results are read by a model: Japanese text as \uXXXX escapes costs several tokens per character.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly ChatAuthoring _authoring;
    private static string ProposalResponse(JsonNode? id, ProposalCheck check) =>
        BuildToolTextSuccess(id, check.Text, check.IsError);

    private readonly DecisionProfileStore _store;
    private readonly DecisionExecutionService _executionService;
    private readonly PipelineStore _pipelineStore;
    private readonly PipelineRunStore _pipelineRunStore;
    private readonly PipelineExecutionService _pipelineService;
    private readonly ScriptDependencyService _scriptDependencies = new();
    private readonly string _defaultMode;
    private readonly bool _chatMode;
    private readonly string? _chatAttachmentsDir;
    private readonly IReadOnlyList<string> _chatAllowedPaths;
    private readonly string? _chatDraftPath;
    private readonly List<string> _allowedRoots;
    private readonly bool _allowScripts;
    private ChatDrafts? _chatDrafts;
    private string? _chatDraftTurn;

    // Tools that the in-app chat may use. The chat never writes files: it proposes changes and
    // the user applies them in the GUI and saves there.
    public static readonly IReadOnlySet<string> ChatTools = new HashSet<string>(ChatToolNames.AllowedChatTools, StringComparer.Ordinal);

    public McpServerHost(
        DecisionProfileStore store,
        DecisionExecutionService executionService,
        string defaultMode = "live",
        PipelineStore? pipelineStore = null,
        PipelineExecutionService? pipelineService = null,
        PipelineRunStore? pipelineRunStore = null,
        bool chatMode = false,
        string? chatAttachmentsDir = null,
        IReadOnlyList<string>? chatAllowedPaths = null,
        string? chatDraftPath = null,
        IReadOnlyList<string>? allowedRoots = null,
        bool? allowScripts = null)
    {
        _chatDraftPath = chatDraftPath;
        _chatAttachmentsDir = chatAttachmentsDir;
        _chatAllowedPaths = chatAllowedPaths ?? [];
        _store = store;
        _executionService = executionService;
        _chatMode = chatMode;
        _defaultMode = string.Equals(defaultMode, "mock", StringComparison.OrdinalIgnoreCase) ? "mock" : "live";
        _pipelineStore = pipelineStore ?? new PipelineStore(PipelineStore.DefaultDirectoryFor(store.RootDirectory));
        _pipelineRunStore = pipelineRunStore ?? new PipelineRunStore(PipelineRunStore.DefaultDirectoryFor(store.RootDirectory));
        _pipelineService = pipelineService ?? new PipelineExecutionService(
            _store,
            _executionService,
            _pipelineStore,
            _pipelineRunStore,
            new ScriptExecutionService());
        _authoring = new ChatAuthoring(_store, _executionService, _pipelineStore, _pipelineService);
        _allowedRoots = BuildAllowedRoots(_store.RootDirectory, _pipelineStore.RootDirectory, allowedRoots);
        _allowScripts = allowScripts ?? IsEnvTrue("DECISION_MCP_ALLOW_SCRIPTS");
    }

    private static bool IsEnvTrue(string name)
    {
        var value = Environment.GetEnvironmentVariable(name)?.Trim();
        return string.Equals(value, "1", StringComparison.Ordinal)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static StringComparison McpPathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static List<string> BuildAllowedRoots(string profilesDir, string pipelinesDir, IReadOnlyList<string>? extraRoots)
    {
        var set = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        void AddRoot(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            var full = Path.GetFullPath(p.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrEmpty(full)) set.Add(full);
        }

        var fullProfiles = Path.GetFullPath(profilesDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        AddRoot(fullProfiles);
        AddRoot(pipelinesDir);
        if (string.Equals(Path.GetFileName(fullProfiles), "profiles", StringComparison.OrdinalIgnoreCase))
        {
            AddRoot(Path.GetDirectoryName(fullProfiles));
        }

        if (extraRoots is not null)
        {
            foreach (var extra in extraRoots) AddRoot(extra);
        }

        return [.. set];
    }

    private bool IsUnderAllowedRoot(string fullPath, out string? matchedRoot)
    {
        var normalized = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var root in _allowedRoots)
        {
            if (string.Equals(normalized, root, McpPathComparison)
                || (normalized.Length > root.Length
                    && normalized.StartsWith(root, McpPathComparison)
                    && normalized[root.Length] == Path.DirectorySeparatorChar))
            {
                matchedRoot = root;
                return true;
            }
        }

        matchedRoot = null;
        return false;
    }

    /// <summary>
    /// In external MCP mode, restricts file/folder access to the workspace (profiles/pipelines roots)
    /// and any roots explicitly granted via --allowed-root or DECISION_MCP_ALLOWED_PATHS.
    /// </summary>
    private void EnsureAllowedExternalPath(string rawPath, string purpose)
    {
        if (_chatMode) return;
        if (string.IsNullOrWhiteSpace(rawPath)) return;

        var candidate = _pipelineStore.ResolveInputPath(rawPath.Trim());
        if (CrossPlatformPath.IsForeignWindowsRooted(candidate))
        {
            throw new UnauthorizedAccessException(
                $"Windows path for {purpose} cannot be accessed on this OS: {candidate}");
        }
        var resolved = Path.GetFullPath(candidate);
        if (!IsUnderAllowedRoot(resolved, out var matchedRoot))
        {
            throw new UnauthorizedAccessException(
                $"Path for {purpose} is outside the allowed MCP workspace roots. Set DECISION_MCP_ALLOWED_PATHS or pass --allowed-root to allow wider access.");
        }

        // Check symlink targets strictly below matchedRoot so system prefixes like macOS /var -> /private/var still work.
        var current = resolved.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        while (matchedRoot is not null && current.Length > matchedRoot.Length
            && current.StartsWith(matchedRoot, McpPathComparison)
            && current[matchedRoot.Length] == Path.DirectorySeparatorChar)
        {
            try
            {
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (info.LinkTarget is not null)
                {
                    var target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target is null || !IsUnderAllowedRoot(target.FullName, out _))
                    {
                        throw new UnauthorizedAccessException(
                            $"Symbolic link for {purpose} escapes the allowed MCP workspace roots.");
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException)
            {
                throw new UnauthorizedAccessException($"Cannot verify path for {purpose} inside allowed MCP workspace roots.");
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, McpPathComparison)) break;
            current = parent;
        }
    }

    public async Task RunStdioLoopAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var response = await HandleMessageAsync(line, cancellationToken);
            if (response is not null)
            {
                await output.WriteLineAsync(response);
                await output.FlushAsync(cancellationToken);
            }
        }
    }

    public async Task<string?> HandleMessageAsync(string rawJson, CancellationToken cancellationToken = default)
    {
        JsonNode? id = null;
        try
        {
            var doc = JsonNode.Parse(rawJson)?.AsObject();
            if (doc is null)
            {
                return BuildError(null, -32700, "Invalid JSON payload.");
            }

            id = doc["id"]?.DeepClone();
            var method = doc["method"]?.GetValue<string>();
            var @params = doc["params"] as JsonObject;

            if (string.IsNullOrWhiteSpace(method))
            {
                return id is null ? null : BuildError(id, -32600, "Missing method.");
            }

            if (method.StartsWith("notifications/", StringComparison.Ordinal))
            {
                return null;
            }

            return method switch
            {
                "initialize" => BuildSuccess(id, BuildInitializeResult(_chatMode, @params)),
                "ping" => BuildSuccess(id, new JsonObject()),
                "tools/list" => BuildSuccess(id, BuildToolsListResult(_chatMode)),
                "tools/call" => await HandleToolCallAsync(id, @params, cancellationToken),
                _ => BuildError(id, -32601, $"Method not found: {method}")
            };
        }
        catch (Exception ex)
        {
            return BuildError(id, -32603, ex.Message);
        }
    }

    private static JsonObject BuildInitializeResult(bool chatMode, JsonObject? @params)
    {
        // Answer with the client's protocol version when it is one we know, so newer clients do not drop the server.
        var requested = @params?["protocolVersion"]?.GetValue<string>();
        var version = requested is "2024-11-05" or "2025-03-26" or "2025-06-18" ? requested : "2024-11-05";
        if (chatMode)
        {
            return new JsonObject
            {
                ["protocolVersion"] = version,
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                ["serverInfo"] = new JsonObject { ["name"] = "decision-studio-mcp", ["version"] = "0.3.0" },
                ["instructions"] =
                    "Decision Studio in-app chat. You cannot save files. Read profiles/pipelines with list/get tools, " +
                    "check new profile drafts with test_draft_profile (mode='mock'), and hand finished edits to the user with " +
                    "propose_decision_profile, propose_decision_pipeline, or propose_try_input. " +
                    "Read attachments and local files with read_local_file and propose file changes or placements with propose_file_edit. " +
                    "The user reviews the diff in the GUI and saves it there."
            };
        }

        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "decision-studio-mcp",
                ["version"] = "0.4.0"
            },
            ["instructions"] =
                "Decision Studio MCP server: asks parallel questions (boolean/choice/score) about an input text or JSON, " +
                "gets a probability for each answer, and picks an action using a gate threshold and routes evaluated top to bottom. " +
                "To judge something: find the profile with list_decision_profiles, read what input it expects with get_decision_profile(view='contract'), then call run_decision_profile and follow agentAction. " +
                "To check files or text the user names with a saved pipeline, pass them to run_decision_pipeline as inputFiles or inputText; the saved input stays as it is. " +
                "Before creating or editing a profile, call get_authoring_guide (section='profile', or 'pipeline' for a pipeline) and list_decision_profiles. " +
                "Change an existing definition with edits instead of sending all of it again. " +
                "After saving with save_decision_profile, verify the unit tests with run_decision_tests (mode='mock') and fix any warnings."
        };
    }

    private static JsonObject BuildToolsListResult(bool chatMode)
    {
        var all = BuildAllTools();
        if (!chatMode)
        {
            return all;
        }

        var tools = new JsonArray();
        foreach (var tool in all["tools"]!.AsArray().ToList())
        {
            if (ChatTools.Contains(tool!["name"]!.GetValue<string>()))
            {
                tools.Add(ForChat(tool.DeepClone().AsObject()));
            }
        }

        var draftProperties = new Func<JsonObject>(() => new JsonObject
        {
            ["profileKey"] = new JsonObject { ["type"] = "string", ["description"] = "Key in folder/id form (e.g. finance/invoice-risk-check). Use the current key when editing an existing profile." },
            ["profile"] = new JsonObject { ["type"] = "object", ["description"] = "Complete DecisionProfile JSON (id, name, description, primaryQuestion, threshold, warnBand, questions, routes). For a new profile; leave it out when you send edits or fromTestedDraft." },
            ["testSuite"] = new JsonObject { ["type"] = "object", ["description"] = "Complete unit test suite (profileId, cases[]), with the existing cases you keep. Leave it out with edits unless you replace the whole suite." },
            ["edits"] = EditsSchema("Changes to the existing profile instead of profile, applied in order to the open draft (or the saved file). Paths start with profile. or testSuite., e.g. profile.threshold, profile.questions[name=hasRisk].instructions, profile.routes[id=review].label, testSuite.cases[+]."),
            ["fromTestedDraft"] = new JsonObject { ["type"] = "boolean", ["description"] = "Start from this profile as last tested or proposed in this turn, instead of sending it again. Combine with edits to fix it." }
        });

        var testProps = draftProperties();
        testProps["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("mock", "live"), ["description"] = "Execution mode (default: mock)" };
        tools.Add(new JsonObject
        {
            ["name"] = "test_draft_profile",
            ["description"] = "Runs the unit tests against an unsaved draft profile and returns PASS / WARN / FAIL plus validation warnings. Give profileKey and one of profile, edits or fromTestedDraft. Nothing is written to disk.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("profileKey"),
                ["properties"] = testProps
            }
        });

        var proposeProps = draftProperties();
        proposeProps["summary"] = new JsonObject { ["type"] = "string", ["description"] = "One or two sentences, in the user's language, on what changed and why" };
        tools.Add(new JsonObject
        {
            ["name"] = "propose_decision_profile",
            ["description"] = "Hands a profile (and its unit tests) to the user as a proposal. Give exactly one of edits (preferred for an existing profile), fromTestedDraft (after test_draft_profile) or the complete profile. It runs the mock tests and returns the cases that did not pass. The GUI shows the diff; the user applies and saves it. Nothing is written to disk. Call it once per finished proposal.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("profileKey", "summary"),
                ["properties"] = proposeProps
            }
        });

        tools.Add(new JsonObject
        {
            ["name"] = "propose_decision_pipeline",
            ["description"] = "Hands a pipeline definition to the user as a proposal: edits (preferred for an existing pipeline) or the complete definition (.pipeline.json: input, preprocess script/template, profileKey or conditional branches[], postActions, tableConfig, schedule). The GUI shows the diff and applies it to the Pipeline editor as unsaved edits. Nothing is written to disk.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("pipelineKey", "summary"),
                ["properties"] = new JsonObject
                {
                    ["pipelineKey"] = new JsonObject { ["type"] = "string", ["description"] = "Pipeline key (e.g. design-review or folder/design-review). Use the current key when editing an existing pipeline." },
                    ["pipeline"] = new JsonObject { ["type"] = "object", ["description"] = "Complete PipelineDefinition JSON (id, name, description, profileKey, optional branches[], input, preprocess, postActions, tableConfig, schedule, concurrency, stepNotes). For a new pipeline; leave it out when you send edits." },
                    ["edits"] = EditsSchema("Changes to the existing pipeline instead of pipeline, applied in order to the open draft (or the saved file). Paths start at the pipeline root, e.g. preprocess.script, branches[id=review].label, postActions[+]."),
                    ["userAskedNoApproval"] = new JsonObject { ["type"] = "string", ["description"] = "Leave out normally. Only when the user said a connector step must write or send without approval (requireConfirmation false): their words, quoted. Asking for a notification or a write-back is not that." },
                    ["summary"] = new JsonObject { ["type"] = "string", ["description"] = "One or two sentences, in the user's language, on what changed and why" }
                }
            }
        });

        tools.Add(new JsonObject
        {
            ["name"] = "propose_try_input",
            ["description"] = "Hands sample input (contextKind and contextText) for the Profile screen's Try tab to the user as a proposal. The user reviews and applies it to the Try input box.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("contextText", "summary"),
                ["properties"] = new JsonObject
                {
                    ["profileKey"] = new JsonObject { ["type"] = "string", ["description"] = "Optional target profile key (defaults to the currently open profile)" },
                    ["contextKind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("text", "json"), ["description"] = "Input type: 'text' or 'json' (default: 'text')" },
                    ["contextText"] = new JsonObject { ["type"] = "string", ["description"] = "The input text or JSON string to put into the Try tab" },
                    ["summary"] = new JsonObject { ["type"] = "string", ["description"] = "One or two sentences, in the user's language, describing this sample input" }
                }
            }
        });

        tools.Add(new JsonObject
        {
            ["name"] = "read_local_file",
            ["description"] = "Reads a local file for the chat: text / CSV / JSON (decoded, with encoding and line range), xlsx (cell text per sheet), PDF and Word .docx / .docm (text), or a folder listing. Readable: the workspace (folder that holds profiles), chat attachments, and paths the user wrote in this chat. Relative paths start at the folder that holds profiles (e.g. samples/data.csv).",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("path"),
                ["properties"] = new JsonObject
                {
                    ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Absolute path, or a path relative to the folder that holds profiles" },
                    ["offsetLine"] = new JsonObject { ["type"] = "integer", ["description"] = "Text files: first line to return (default 1); use nextOffsetLine from a truncated result" },
                    ["maxChars"] = new JsonObject { ["type"] = "integer", ["description"] = "Text files: most characters to return (default 60000, max 200000)" },
                    ["maxRowsPerSheet"] = new JsonObject { ["type"] = "integer", ["description"] = "xlsx: most rows per sheet (default 200)" },
                    ["asDocument"] = new JsonObject { ["type"] = "boolean", ["description"] = "xlsx: true reads the whole workbook as one text, sheet by sheet with its text boxes, as Ask in bulk judges it. For specifications laid out on merged cells; offsetLine and maxChars apply" }
                }
            }
        });

        tools.Add(new JsonObject
        {
            ["name"] = "propose_file_edit",
            ["description"] = "Hands a local file change to the user as a proposal: edit or create a text file, or place (copy) an attachment or other readable file at a path. The GUI shows the diff; the file is written only when the user approves it. Nothing is written to disk by this tool. Give exactly one of content, edits or copyFrom. Writable: the profiles, pipelines and samples folders; outside them only paths the user wrote in this chat (the user confirms). Not for *.decision.json / *.tests.json / *.pipeline.json (use the dedicated propose tools); xlsx cannot be edited as text.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("path", "summary"),
                ["properties"] = new JsonObject
                {
                    ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Target file: absolute, or relative to the folder that holds profiles (e.g. samples/orders.csv, profiles/finance/rates.csv)" },
                    ["content"] = new JsonObject { ["type"] = "string", ["description"] = "Complete new text of the file (new file or full rewrite). The existing encoding and line breaks are kept." },
                    ["edits"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "Replacements in an existing text file, applied in order. Each oldText must occur exactly once.",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["required"] = new JsonArray("oldText", "newText"),
                            ["properties"] = new JsonObject
                            {
                                ["oldText"] = new JsonObject { ["type"] = "string" },
                                ["newText"] = new JsonObject { ["type"] = "string" }
                            }
                        }
                    },
                    ["copyFrom"] = new JsonObject { ["type"] = "string", ["description"] = "Readable file to place at path unchanged (attachments, xlsx and other binaries)" },
                    ["summary"] = new JsonObject { ["type"] = "string", ["description"] = "One or two sentences, in the user's language, on what changes and why" }
                }
            }
        });

        tools.Add(new JsonObject
        {
            ["name"] = "propose_questions",
            ["description"] = "Proposes questions for the screen that is open: Ask in bulk (each question becomes a column answered for every row) or From past decisions (exactly one question: the criteria). The user takes them with a button; nothing is judged by this tool.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("questions", "summary"),
                ["properties"] = new JsonObject
                {
                    ["questions"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["minItems"] = 1,
                        ["maxItems"] = 40,
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["required"] = new JsonArray("name", "kind", "instructions"),
                            ["properties"] = new JsonObject
                            {
                                ["name"] = new JsonObject { ["type"] = "string", ["description"] = "Short id: letters, digits, _ or -. The same name as a question on screen changes that question." },
                                ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("boolean", "choice", "score") },
                                ["instructions"] = new JsonObject { ["type"] = "string", ["description"] = "The question, in the user's language" },
                                ["whenTrue"] = new JsonObject { ["type"] = "string", ["description"] = "boolean: what in the row makes the answer yes" },
                                ["whenFalse"] = new JsonObject { ["type"] = "string", ["description"] = "boolean: what makes it no" },
                                ["options"] = new JsonObject
                                {
                                    ["type"] = "array",
                                    ["description"] = "choice: 2 to 20 options",
                                    ["items"] = new JsonObject { ["type"] = "object", ["required"] = new JsonArray("value"), ["properties"] = new JsonObject { ["value"] = new JsonObject { ["type"] = "string" }, ["description"] = new JsonObject { ["type"] = "string" } } }
                                },
                                ["levels"] = new JsonObject
                                {
                                    ["type"] = "array",
                                    ["description"] = "score: 2 to 10 levels, lowest first",
                                    ["items"] = new JsonObject { ["type"] = "object", ["required"] = new JsonArray("label"), ["properties"] = new JsonObject { ["label"] = new JsonObject { ["type"] = "string" }, ["description"] = new JsonObject { ["type"] = "string" } } }
                                }
                            }
                        }
                    },
                    ["summary"] = new JsonObject { ["type"] = "string", ["description"] = "One sentence, in the user's language" }
                }
            }
        });

        tools.Add(new JsonObject
        {
            ["name"] = "ask_user_choice",
            ["description"] = "Shows the user one question with answer buttons in the chat (they can also type an answer). Use it for the interview on Home, one question per reply, and end the reply right after it.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("question", "options"),
                ["properties"] = new JsonObject
                {
                    ["question"] = new JsonObject { ["type"] = "string", ["description"] = "One short question in the user's language" },
                    ["why"] = new JsonObject { ["type"] = "string", ["description"] = "One short sentence: why it matters, or an example of a typed answer" },
                    ["options"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["minItems"] = 1,
                        ["maxItems"] = 6,
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["required"] = new JsonArray("label"),
                            ["properties"] = new JsonObject
                            {
                                ["label"] = new JsonObject { ["type"] = "string", ["description"] = "The button text; it is sent back as the user's answer" },
                                ["hint"] = new JsonObject { ["type"] = "string", ["description"] = "What choosing it means" },
                                ["attach"] = new JsonObject { ["type"] = "boolean", ["description"] = "true: the button opens the file picker and sends the chosen files" }
                            }
                        }
                    },
                    ["plan"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "What is settled so far, in the user's language. Home draws it as the flow being made.",
                        ["properties"] = new JsonObject
                        {
                            ["name"] = new JsonObject { ["type"] = "string" },
                            ["source"] = new JsonObject { ["type"] = "string" },
                            ["checks"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                            ["judge"] = new JsonObject { ["type"] = "string" },
                            ["outcomes"] = new JsonObject
                            {
                                ["type"] = "array",
                                ["items"] = new JsonObject
                                {
                                    ["type"] = "object",
                                    ["required"] = new JsonArray("label"),
                                    ["properties"] = new JsonObject
                                    {
                                        ["label"] = new JsonObject { ["type"] = "string" },
                                        ["color"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("danger", "warn", "success", "info", "purple") }
                                    }
                                }
                            },
                            ["unsure"] = new JsonObject { ["type"] = "string" },
                            ["after"] = new JsonObject { ["type"] = "string" }
                        }
                    }
                }
            }
        });

        return new JsonObject { ["tools"] = tools };
    }

    private static JsonObject EditsSchema(string description) =>
        EditList(description, " They do not build on earlier proposals the user has not applied.");

    private static JsonObject SavedEditsSchema(string description) =>
        EditList(description, " If one edit fails, nothing is saved.");

    private static JsonObject EditList(string description, string rule) => new()
    {
        ["type"] = "array",
        ["description"] = description + " Each item has a path and exactly one of oldText with newText (inside a string field; oldText must occur once), value (any JSON) or remove. Array steps: [n], [id=x], [name=x], [+] (append a value)." + rule,
        ["items"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("path"),
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string" },
                ["oldText"] = new JsonObject { ["type"] = "string" },
                ["newText"] = new JsonObject { ["type"] = "string" },
                ["value"] = new JsonObject { ["description"] = "Any JSON value" },
                ["remove"] = new JsonObject { ["type"] = "boolean" }
            }
        }
    };

    /// <summary>The chat's list tools return keys and names only, so their descriptions point to the get tools for details.</summary>
    private static JsonObject ForChat(JsonObject tool)
    {
        if (tool["name"]!.GetValue<string>() is "list_decision_profiles" or "list_decision_pipelines" or "get_decision_profile")
        {
            tool["inputSchema"]!["properties"]!.AsObject().Remove("detail");
            tool["inputSchema"]!["properties"]!.AsObject().Remove("view");
        }

        switch (tool["name"]!.GetValue<string>())
        {
            case "list_decision_profiles":
                tool["description"] = "Lists saved profiles: profileKey, name, description, contextKind. Use get_decision_profile for questions, routes and inputSchema.";
                break;
            case "list_decision_pipelines":
                tool["description"] = "Lists saved pipelines: pipelineKey, name, description, and referencedProfileKeys (every profile the pipeline uses).";
                break;
            case "run_decision_profile":
                tool["description"] = tool["description"]!.GetValue<string>().Replace("(get_decision_profile with view='contract')", "(get_decision_profile)");
                break;
            case "get_authoring_guide":
                tool["inputSchema"]!["properties"]!["section"]!["description"] = "Return only what profile or pipeline authoring needs (default: all). Prefer one section: it is much shorter.";
                break;
        }
        return tool;
    }

    /// <summary>The editor drafts of the current turn. Drafts tested in an earlier turn are dropped, as in ChatService.</summary>
    private ChatDrafts Drafts()
    {
        var file = ChatDraftFile.Read(_chatDraftPath);
        if (_chatDrafts is null || file?.TurnId != _chatDraftTurn)
        {
            _chatDrafts = new ChatDrafts(file?.Editor);
            _chatDraftTurn = file?.TurnId;
        }
        return _chatDrafts;
    }

    private async Task<string> HandleProposeAsync(JsonNode? id, string name, JsonObject args, CancellationToken cancellationToken)
    {
        var drafts = Drafts();
        var (input, error) = _authoring.ExpandEdits(name, args, drafts);
        if (input is null) return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error }, JsonOptions), isError: true);
        var check = await _authoring.CheckAsync(name, input, ChatFiles(), cancellationToken);
        if (name == "propose_decision_profile" && !check.IsError) drafts.Remember(input);
        return ProposalResponse(id, check);
    }

    private ChatFileService ChatFiles() => new(ChatFileScope.Create(_store.RootDirectory, _pipelineStore.RootDirectory, _chatAttachmentsDir, _chatAllowedPaths));

    private string HandleReadLocalFile(JsonNode? id, JsonObject args)
    {
        var path = args["path"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(path)) return BuildToolTextSuccess(id, "{\"error\":\"path is required\"}", isError: true);
        try
        {
            var maxChars = Math.Clamp(args["maxChars"]?.GetValue<int>() ?? 60_000, 1_000, 200_000);
            var offset = Math.Max(1, args["offsetLine"]?.GetValue<int>() ?? 1);
            var rows = Math.Clamp(args["maxRowsPerSheet"]?.GetValue<int>() ?? 200, 1, 2_000);
            var result = ChatFiles().Read(path, maxChars, offset, rows, args["asDocument"]?.GetValue<bool>() ?? false);
            var json = JsonSerializer.Serialize(result, JsonOptions);
            return BuildToolTextSuccess(id, json, isError: json.StartsWith("{\"error\"", StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions), isError: true);
        }
    }

    private static JsonObject BuildAllTools()
    {
        var tools = new JsonArray
        {
            new JsonObject
            {
                ["name"] = "get_authoring_guide",
                ["description"] = "Returns the Decision Studio overview, the profile JSON schema, the three question kinds (boolean/choice/score), how to write route conditions, the unit test format, and a set of sample templates. Call this first before creating or editing a profile.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["template"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray("all", "safety-gate", "category-routing", "review-score-gate", "simple-yesno"),
                            ["description"] = "Template to return (default: all)"
                        },
                        ["section"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray("all", "profile", "pipeline"),
                            ["description"] = "What you are about to write: a profile (default) or a pipeline. all returns both and is long."
                        }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "list_decision_profiles",
                ["description"] = "Lists Decision Studio profiles: profileKey, name, description and contextKind. For the input a profile expects and what its routes tell you to do, call get_decision_profile(view='contract').",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["folder"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Optional folder path filter (e.g. security, engineering)"
                        },
                        ["detail"] = DetailSchema("full adds questions, routes and inputSchema of every profile (long; combine it with folder). Default: summary")
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "run_decision_profile",
                ["description"] = "Runs a decision profile and returns the probability distribution for each question and the selected route from the threshold gate. Check the profile's contextKind and inputSchema (get_decision_profile with view='contract') first and send input in that shape. The result's inputWarnings lists format or schema mismatches; when it is present, fix the input and run again before acting on the route. Act on the result's agentAction: proceed (continue), ask_human (pause and ask the user, citing routeLabel and routeDescription) or stop (do not continue). agentAction is also set when the judgement fails (errorKind), from the profile's onErrorAction (default stop). When agentAction is absent, follow routeDescription.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("profileId"),
                    ["properties"] = new JsonObject
                    {
                        ["profileId"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Profile ID or folder-qualified key (e.g. security/agent-safety-gate or agent-safety-gate)"
                        },
                        ["text"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Context to evaluate. It is read with the profile's contextKind, so JSON text sent to a JSON profile is read as JSON."
                        },
                        ["json"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "JSON string context to evaluate (use instead of text)"
                        },
                        ["mode"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray("live", "mock"),
                            ["description"] = "Execution mode (default: server setting)"
                        },
                        ["thresholdOverride"] = new JsonObject
                        {
                            ["type"] = "number",
                            ["description"] = "Temporarily override the gate threshold (0.0-1.0)"
                        }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "get_decision_profile",
                ["description"] = "Returns a decision profile: with view='contract' only what a caller needs (contextKind, inputSchema, questions, routes with agentAction, onErrorAction), otherwise its complete configuration JSON and unit tests for reviewing or editing it.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("profileId"),
                    ["properties"] = new JsonObject
                    {
                        ["profileId"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Profile ID or folder-qualified key (e.g. security/agent-safety-gate)"
                        },
                        ["view"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray("full", "contract"),
                            ["description"] = "contract: what you need to run it. full (default): everything, to edit it"
                        }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "save_decision_profile",
                ["description"] = "Creates or updates a decision profile and its unit tests on disk. Send edits to change an existing profile, or the complete profile for a new one.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("profileKey"),
                    ["properties"] = new JsonObject
                    {
                        ["profileKey"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Destination key in folder/id form (e.g. finance/invoice-risk-check)"
                        },
                        ["profile"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["description"] = "Complete DecisionProfile JSON (id, name, description, primaryQuestion, threshold, warnBand, questions, routes). Leave it out when you send edits."
                        },
                        ["testSuite"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["description"] = "Optional complete unit test suite (profileId, cases[]); it replaces the saved one"
                        },
                        ["edits"] = SavedEditsSchema("Changes to the saved profile instead of profile, applied in order. Paths start with profile. or testSuite., e.g. profile.threshold, profile.questions[name=hasRisk].instructions, testSuite.cases[+].")
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "run_decision_tests",
                ["description"] = "Runs the unit test suite of a decision profile and returns PASS / WARN / FAIL results.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("profileId"),
                    ["properties"] = new JsonObject
                    {
                        ["profileId"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Profile ID or folder-qualified key"
                        },
                        ["mode"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray("mock", "live"),
                            ["description"] = "Execution mode (default: mock)"
                        },
                        ["thresholdOverride"] = new JsonObject
                        {
                            ["type"] = "number",
                            ["description"] = "Temporarily override the gate threshold (0.0-1.0)"
                        }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "run_decision_folder",
                ["description"] = "Runs a profile against every matching file in a local folder (with filters) and returns the route per file plus a summary, files that need attention first. Use dryRun=true to preview the target files only.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("profileId", "folderPath"),
                    ["properties"] = new JsonObject
                    {
                        ["profileId"] = new JsonObject { ["type"] = "string", ["description"] = "Profile ID or folder-qualified key" },
                        ["folderPath"] = new JsonObject { ["type"] = "string", ["description"] = "Absolute path of the local folder" },
                        ["searchPattern"] = new JsonObject { ["type"] = "string", ["description"] = "Include patterns, separated by ; (default: *.txt;*.md;*.json;*.log;*.csv)" },
                        ["excludePattern"] = new JsonObject { ["type"] = "string", ["description"] = "Exclude patterns, separated by ; (e.g. *.bak;node_modules;bin)" },
                        ["includeSubdirectories"] = new JsonObject { ["type"] = "boolean", ["description"] = "Include subfolders (default: false)" },
                        ["minSizeBytes"] = new JsonObject { ["type"] = "integer", ["description"] = "Minimum file size in bytes" },
                        ["maxSizeBytes"] = new JsonObject { ["type"] = "integer", ["description"] = "Maximum file size in bytes" },
                        ["modifiedWithinHours"] = new JsonObject { ["type"] = "number", ["description"] = "Only files modified within the last N hours" },
                        ["contentContains"] = new JsonObject { ["type"] = "string", ["description"] = "Only files whose content contains this string (case-insensitive)" },
                        ["dryRun"] = new JsonObject { ["type"] = "boolean", ["description"] = "If true, return the list of target files without calling the AI" },
                        ["maxFiles"] = new JsonObject { ["type"] = "integer", ["description"] = "Maximum number of files to process (1-200, default: 50)" },
                        ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("live", "mock") },
                        ["detail"] = DetailSchema("full adds every probability, a text preview and the file details (long). Default: summary")
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "ask_decision_adhoc",
                ["description"] = "Sends ad-hoc questions (boolean / choice / score) directly to the decision model without a saved profile and returns their probabilities.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("text", "questions"),
                    ["properties"] = new JsonObject
                    {
                        ["text"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Text context to evaluate"
                        },
                        ["questions"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["description"] = "Array of DecisionQuestionDef (kind, name, instructions, options/levels)"
                        },
                        ["mode"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray("live", "mock")
                        }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "list_decision_pipelines",
                ["description"] = "Lists saved Decision Studio pipelines: pipelineKey, name, description, sourceType (files or text can be handed over to folder and files) and referencedProfileKeys.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["folder"] = new JsonObject { ["type"] = "string", ["description"] = "Optional folder path filter" },
                        ["detail"] = DetailSchema("full adds id, profileKey, branch and post-action counts. Default: summary")
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "get_decision_pipeline",
                ["description"] = "Returns the full JSON definition of a saved pipeline.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("pipelineKey"),
                    ["properties"] = new JsonObject
                    {
                        ["pipelineKey"] = new JsonObject { ["type"] = "string", ["description"] = "Pipeline key or ID" }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "save_decision_pipeline",
                ["description"] = "Creates or updates a pipeline (.pipeline.json) on disk: input source, PowerShell/Python preprocess script, {{field}} prompt template, target profileKey (or deterministic branches[]), and postActions. Send edits to change an existing pipeline, or the complete pipeline for a new one.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("pipelineKey"),
                    ["properties"] = new JsonObject
                    {
                        ["pipelineKey"] = new JsonObject { ["type"] = "string", ["description"] = "Pipeline key (e.g. design-review)" },
                        ["pipeline"] = new JsonObject { ["type"] = "object", ["description"] = "Complete PipelineDefinition JSON. Leave it out when you send edits." },
                        ["edits"] = SavedEditsSchema("Changes to the saved pipeline instead of pipeline, applied in order. Paths start at the pipeline root, e.g. preprocess.script, branches[id=review].label, postActions[+].")
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "run_decision_pipeline",
                ["description"] = "Runs a saved pipeline (preprocess -> decision -> postActions) on its saved input, or only this time on inputFiles / inputText. Returns counts and the records that need attention first. Use dryRun=true to preview the records without judging them, or trial=true to judge up to 3 of them without post-actions.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("pipelineKey"),
                    ["properties"] = new JsonObject
                    {
                        ["pipelineKey"] = new JsonObject { ["type"] = "string", ["description"] = "Pipeline key or ID" },
                        ["dryRun"] = new JsonObject { ["type"] = "boolean", ["description"] = "Preview preprocessed records only (default: false)" },
                        ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("live", "mock") },
                        ["allowScripts"] = new JsonObject { ["type"] = "boolean", ["description"] = "Allow post-action scripts to run automatically (default: false)" },
                        ["inputFiles"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Absolute paths of files to check this time instead of the saved input (a folder stands for the matching files directly in it). For pipelines that read files. They are copied; the definition does not change." },
                        ["inputText"] = new JsonObject { ["type"] = "string", ["description"] = "Text to check this time instead of the saved input, read like a file. Can be combined with inputFiles." },
                        ["inputTextName"] = new JsonObject { ["type"] = "string", ["description"] = "File name for inputText when the type matters, e.g. claims.csv (default: input.json for JSON, input.txt otherwise)" },
                        ["trial"] = new JsonObject { ["type"] = "boolean", ["description"] = "Judge up to 3 records spread over the input. Post-actions do not run and nothing enters the review inbox (default: false)" },
                        ["recheckAll"] = new JsonObject { ["type"] = "boolean", ["description"] = "For a pipeline with input.newOnly: judge the records judged before too. Only when the user asks, it spends AI calls again (default: false)" },
                        ["resultLimit"] = new JsonObject { ["type"] = "integer", ["description"] = "How many records to return in the summary (0-200, default 20). All records are processed either way" },
                        ["detail"] = DetailSchema("full returns every record with its fields, text and probabilities (long). Default: summary")
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "list_pipeline_runs",
                ["description"] = "Lists recent saved pipeline runs. With runId: the results of that run, or with recordId too, one record in full (fields, text, answers, reasons).",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["pipelineKey"] = new JsonObject { ["type"] = "string", ["description"] = "Optional pipeline key filter" },
                        ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "Maximum entries to return (default: 20)" },
                        ["runId"] = new JsonObject { ["type"] = "string", ["description"] = "Return the results of this run" },
                        ["recordId"] = new JsonObject { ["type"] = "string", ["description"] = "With runId: return this record in full" },
                        ["resultLimit"] = new JsonObject { ["type"] = "integer", ["description"] = "With runId: how many records to return (0-200, default 20)" }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "list_connectors",
                ["description"] = "Lists the connectors a pipeline can use as its input (input.sourceType 'connector') or as a post-action (actionType 'connector'), with their settings. Built in: excel, teams, slack; custom ones live in connectors/<id>/. Read-only.",
                ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }
            },
            new JsonObject
            {
                ["name"] = "list_pending_reviews",
                ["description"] = "Lists what waits for a person in the review inbox: records whose route asks for a human, and post-actions waiting for approval. Give runId and id for one item's input and answers. Read-only: only a person can decide, on the Reviews (確認待ち) screen.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("live", "mock") },
                        ["pipelineKey"] = new JsonObject { ["type"] = "string", ["description"] = "Optional pipeline key filter" },
                        ["includeClosed"] = new JsonObject { ["type"] = "boolean", ["description"] = "Also list decided items (default: false)" },
                        ["runId"] = new JsonObject { ["type"] = "string", ["description"] = "With id: return that one item in full" },
                        ["id"] = new JsonObject { ["type"] = "string", ["description"] = "Item id from the list" }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "list_definition_versions",
                ["description"] = "Lists saved versions of a profile or pipeline, newest first: hash, savedAt, source (save, external edit, or unsaved draft that was run).",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("profile", "pipeline") },
                        ["key"] = new JsonObject { ["type"] = "string", ["description"] = "profileKey or pipelineKey" }
                    },
                    ["required"] = new JsonArray("kind", "key")
                }
            },
            new JsonObject
            {
                ["name"] = "get_definition_version",
                ["description"] = "Returns one saved version of a profile or pipeline with its full definition. Use a hash from list_definition_versions, or profileHash / pipelineHash from a result.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("profile", "pipeline") },
                        ["key"] = new JsonObject { ["type"] = "string", ["description"] = "profileKey or pipelineKey" },
                        ["hash"] = new JsonObject { ["type"] = "string" }
                    },
                    ["required"] = new JsonArray("kind", "key", "hash")
                }
            },
            new JsonObject
            {
                ["name"] = "check_script_dependencies",
                ["description"] = "Lists the PowerShell modules (Import-Module, #Requires, cmdlets such as Import-Excel) or Python packages (import) a pipeline script uses, and whether each is installed for the engine that runs it. Read-only: it never installs. Give either script, or pipelineKey to check the saved preprocess and post-action scripts.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["engine"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("powershell", "pwsh", "python"), ["description"] = "Script engine (default powershell)" },
                        ["script"] = new JsonObject { ["type"] = "string", ["description"] = "Script text to check" },
                        ["pipelineKey"] = new JsonObject { ["type"] = "string", ["description"] = "Check every script of this saved pipeline instead" }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "preview_pipeline_export",
                ["description"] = "Read-only preview of exporting a saved pipeline as a portable bundle for other people (the pipeline, the profiles it references, optional tests / sample input, optional runtime). Returns the profiles and files that would be included, warnings to fix first (e.g. absolute paths in scripts), post-actions that need approval, llm / agent steps, what the recipient needs, runtime availability and the default output folder. Writes nothing. The user exports from the GUI button 'Export portable version'.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("pipelineKey"),
                    ["properties"] = new JsonObject
                    {
                        ["pipelineKey"] = new JsonObject { ["type"] = "string", ["description"] = "Saved pipeline key or ID" },
                        ["includeRuntime"] = new JsonObject { ["type"] = "boolean", ["description"] = "Also report the runtime (Decision.Cli.exe) that the full version would bundle (default: true). Never fails when the runtime is missing: runtime.found is false." },
                        ["includeTests"] = new JsonObject { ["type"] = "boolean", ["description"] = "Include the profiles' unit tests (default: true)" },
                        ["includeSampleInput"] = new JsonObject { ["type"] = "boolean", ["description"] = "Include the files of the pipeline's input folder (default: false; may contain confidential data)" }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "export_pipeline_portable",
                ["description"] = "WRITES a portable bundle (folder, optionally zip) of a saved pipeline and the profiles it references to disk, so it can be run on another PC with run.cmd. Not available in the in-app chat. The output folder must be new or empty and outside the profiles / pipelines folders. definitionsOnly=true leaves out the bundled runtime (the recipient needs Decision Studio's CLI separately). Call preview_pipeline_export first and fix its warnings.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("pipelineKey"),
                    ["properties"] = new JsonObject
                    {
                        ["pipelineKey"] = new JsonObject { ["type"] = "string", ["description"] = "Saved pipeline key or ID" },
                        ["outputDirectory"] = new JsonObject { ["type"] = "string", ["description"] = "Output folder (default: exports/<pipelineId>-portable-<timestamp> beside the pipelines folder)" },
                        ["definitionsOnly"] = new JsonObject { ["type"] = "boolean", ["description"] = "Leave out the runtime (default: false = full version with bin/)" },
                        ["includeTests"] = new JsonObject { ["type"] = "boolean", ["description"] = "Include the profiles' unit tests (default: true)" },
                        ["includeSampleInput"] = new JsonObject { ["type"] = "boolean", ["description"] = "Copy the input folder's files into input/ (default: false; may contain confidential data)" },
                        ["createZip"] = new JsonObject { ["type"] = "boolean", ["description"] = "Also create <output folder>.zip (default: true)" }
                    }
                }
            }
        };

        return new JsonObject { ["tools"] = tools };
    }

    private async Task<string> HandleToolCallAsync(JsonNode? id, JsonObject? @params, CancellationToken cancellationToken)
    {
        var toolName = @params?["name"]?.GetValue<string>();
        var args = @params?["arguments"] as JsonObject ?? new JsonObject();

        if (_chatMode && (toolName is null || !ChatTools.Contains(toolName)))
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = $"Tool not available in the in-app chat: {toolName}" }, JsonOptions), isError: true);
        }

        return toolName switch
        {
            "test_draft_profile" when _chatMode => await HandleTestDraftAsync(id, args, cancellationToken),
            string name when _chatMode && ChatToolNames.ProposalTools.Contains(name) =>
                await HandleProposeAsync(id, name, args, cancellationToken),
            "read_local_file" when _chatMode => HandleReadLocalFile(id, args),
            "get_authoring_guide" => BuildToolTextSuccess(id, _authoring.Guide((args["template"]?.GetValue<string>() ?? "all").Trim().ToLowerInvariant(),
                (args["section"]?.GetValue<string>() ?? (_chatMode ? "all" : "profile")).Trim().ToLowerInvariant()), false),
            "list_decision_profiles" => HandleListProfiles(id, args),
            "get_decision_profile" => HandleGetProfile(id, args),
            "save_decision_profile" => HandleSaveProfile(id, args),
            "run_decision_profile" => await HandleRunProfileAsync(id, args, cancellationToken),
            "run_decision_tests" => await HandleRunTestsAsync(id, args, cancellationToken),
            "run_decision_folder" => await HandleRunFolderAsync(id, args, cancellationToken),
            "ask_decision_adhoc" => await HandleAskAdhocAsync(id, args, cancellationToken),
            "list_decision_pipelines" => HandleListPipelines(id, args),
            "get_decision_pipeline" => HandleGetPipeline(id, args),
            "save_decision_pipeline" => HandleSavePipeline(id, args),
            "run_decision_pipeline" => await HandleRunPipelineAsync(id, args, cancellationToken),
            "list_pipeline_runs" => HandleListPipelineRuns(id, args),
            "list_connectors" or "list_pending_reviews" or "list_definition_versions" or "get_definition_version" => HandleReadInbox(id, toolName, args),
            "check_script_dependencies" => await HandleCheckScriptDependenciesAsync(id, args, cancellationToken),
            "preview_pipeline_export" => HandlePreviewPipelineExport(id, args),
            // Writes to disk: never reachable from the in-app chat (also blocked by the ChatTools check above).
            "export_pipeline_portable" when !_chatMode => await HandleExportPipelinePortableAsync(id, args, cancellationToken),
            _ => BuildError(id, -32602, $"Unknown tool: {toolName}")
        };
    }

    private string HandleListProfiles(JsonNode? id, JsonObject args)
    {
        var folderFilter = args["folder"]?.GetValue<string>()?.Trim().Replace('\\', '/').Trim('/');
        var all = _store.ListAllProfiles();
        if (!string.IsNullOrEmpty(folderFilter))
        {
            all = all.Where(p =>
                string.Equals(p.FolderPath, folderFilter, StringComparison.OrdinalIgnoreCase) ||
                p.FolderPath.StartsWith(folderFilter + "/", StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (_chatMode)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(all.Select(p => new
            {
                profileKey = p.ProfileKey, name = p.Profile.Name, description = p.Profile.Description, contextKind = p.Profile.ContextKind
            }), JsonOptions), isError: false);
        }

        if (!IsFull(args))
        {
            return ToolJson(id, all.Select(p => new { p.ProfileKey, p.Profile.Name, p.Profile.Description, p.Profile.ContextKind }));
        }

        var payload = all.Select(p => new
        {
            profileKey = p.ProfileKey,
            folder = p.FolderPath,
            id = p.Profile.Id,
            name = p.Profile.Name,
            description = p.Profile.Description,
            contextKind = p.Profile.ContextKind,
            inputSchema = p.Profile.InputSchema,
            threshold = p.Profile.Threshold,
            questions = p.Profile.Questions.Select(q => new { q.Name, q.Kind, q.Instructions }),
            routes = p.Profile.Routes.Select(r => new { r.Id, r.Label, agentAction = r.AgentAction }),
            onErrorAction = AgentActions.Normalize(p.Profile.OnErrorAction) ?? AgentActions.DefaultOnError,
            testCaseCount = p.TestSuite.Cases.Count
        });

        return BuildToolTextSuccess(id, JsonSerializer.Serialize(payload, JsonOptions), isError: false);
    }

    private async Task<string> HandleRunProfileAsync(JsonNode? id, JsonObject args, CancellationToken cancellationToken)
    {
        var profileId = (args["profileId"] ?? args["profileKey"])?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return BuildToolTextSuccess(id, "{\"error\":\"profileId is required\"}", isError: true);
        }

        var jsonCtx = args["json"]?.GetValue<string>();
        var textCtx = args["text"]?.GetValue<string>();
        // "text" leaves the kind to the profile's contextKind, so JSON passed as text still reaches a JSON profile as JSON.
        string? contextKind = !string.IsNullOrWhiteSpace(jsonCtx) ? "json" : null;
        var contextText = !string.IsNullOrWhiteSpace(jsonCtx) ? jsonCtx! : (textCtx ?? string.Empty);

        var mode = args["mode"]?.GetValue<string>() ?? _defaultMode;
        double? thresholdOverride = args["thresholdOverride"]?.GetValue<double>();

        try
        {
            var result = await _executionService.ExecuteProfileAsync(
                profileId,
                new DecisionExecutionRequest
                {
                    ContextKind = contextKind ?? string.Empty,
                    ContextText = contextText,
                    Mode = mode,
                    ThresholdOverride = thresholdOverride
                },
                cancellationToken);

            var hasError = !string.IsNullOrEmpty(result.ErrorKind);
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(result, JsonOptions), isError: hasError);
        }
        catch (FileNotFoundException ex)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions), isError: true);
        }
    }

    private static bool SameKey(string? a, string? b) =>
        ChatDrafts.NormalizeKey(a) is { } key && string.Equals(key, ChatDrafts.NormalizeKey(b), StringComparison.OrdinalIgnoreCase);

    private string HandleGetProfile(JsonNode? id, JsonObject args)
    {
        var profileId = (args["profileId"] ?? args["profileKey"])?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return BuildToolTextSuccess(id, "{\"error\":\"profileId is required\"}", isError: true);
        }

        // Edits apply to the unsaved draft, so a chat that reads the profile again must see that draft too.
        if (_chatMode && Drafts().Editor is { Dirty: true, Profile: not null } editor && SameKey(editor.SelectedKey, _authoring.FullProfileKey(profileId, editor)))
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { profileKey = editor.SelectedKey, unsaved = true, profile = editor.Profile, testSuite = editor.TestSuite }, JsonOptions), isError: false);
        }

        var doc = _store.GetProfile(profileId);
        if (doc is null)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = $"Decision profile not found: {profileId}" }, JsonOptions), isError: true);
        }

        if (!_chatMode && args["view"]?.GetValue<string>() == "contract")
        {
            return ToolJson(id, new
            {
                doc.ProfileKey, doc.Profile.Name, doc.Profile.Description, doc.Profile.ContextKind, doc.Profile.InputSchema,
                questions = doc.Profile.Questions.Select(q => new { q.Name, q.Kind, q.Instructions }),
                routes = doc.Profile.Routes.Select(r => new { r.Id, r.Label, r.Description, r.AgentAction }),
                onErrorAction = AgentActions.Normalize(doc.Profile.OnErrorAction) ?? AgentActions.DefaultOnError
            });
        }

        return BuildToolTextSuccess(id, JsonSerializer.Serialize(doc, JsonOptions), isError: false);
    }

    private string HandleSaveProfile(JsonNode? id, JsonObject args)
    {
        var profileKey = (args["profileKey"] ?? args["profileId"])?.GetValue<string>();
        var (input, editError) = ExpandSaveEdits("propose_decision_profile", "profileKey", profileKey, "profile", args);
        if (editError is not null) return ToolJson(id, new { error = editError }, isError: true);
        // Edits outside the tests leave the tests file alone.
        if (args["edits"] is JsonArray edits && args["testSuite"] is null
            && !edits.Any(e => e?["path"]?.GetValue<string>().TrimStart().StartsWith("testSuite", StringComparison.OrdinalIgnoreCase) == true))
        {
            input!.Remove("testSuite");
        }
        args = input!;
        profileKey = (args["profileKey"] ?? args["profileId"])?.GetValue<string>();
        var profileNode = args["profile"];
        if (string.IsNullOrWhiteSpace(profileKey) || profileNode is null)
        {
            return BuildToolTextSuccess(id, "{\"error\":\"profileKey and profile (or edits) are required\"}", isError: true);
        }

        try
        {
            var profile = JsonSerializer.Deserialize<DecisionProfile>(profileNode.ToJsonString(), JsonOptions);
            if (profile is null)
            {
                return BuildToolTextSuccess(id, "{\"error\":\"Invalid profile object\"}", isError: true);
            }

            DecisionTestSuite? suite = null;
            if (args["testSuite"] is JsonNode suiteNode)
            {
                suite = JsonSerializer.Deserialize<DecisionTestSuite>(suiteNode.ToJsonString(), JsonOptions);
            }

            var saved = _store.SaveProfile(profileKey, profile, suite);
            var warnings = ChatAuthoring.ValidateProfile(saved.Profile, saved.TestSuite);
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new
            {
                saved = true,
                profileKey = saved.ProfileKey,
                id = saved.Profile.Id,
                name = saved.Profile.Name,
                questionCount = saved.Profile.Questions.Count,
                routeCount = saved.Profile.Routes.Count,
                testCaseCount = saved.TestSuite.Cases.Count,
                warnings,
                nextStep = warnings.Count > 0
                    ? "Review the warnings, fix them if needed, and verify with run_decision_tests(mode='mock')."
                    : "Call run_decision_tests(profileId='" + saved.ProfileKey + "', mode='mock') to confirm the tests pass."
            }, JsonOptions), isError: false);
        }
        catch (Exception ex)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions), isError: true);
        }
    }

    /// <summary>Turns edits into the complete definition to save. The saved file is the base: outside the in-app chat there is no draft.</summary>
    private (JsonObject? Input, string? Error) ExpandSaveEdits(string tool, string keyName, string? key, string body, JsonObject args)
    {
        if (args["edits"] is null) return (args, null);
        if (args["edits"] is not JsonArray) return (null, "edits must be an array.");
        if (args[body] is not null) return (null, $"Send either edits or the complete {body}, not both.");
        var input = (JsonObject)args.DeepClone();
        input[keyName] = key;
        input.Remove("fromTestedDraft");
        var (expanded, error) = _authoring.ExpandEdits(tool, input, new ChatDrafts(null));
        return (expanded, error?.Replace("Nothing was proposed.", "Nothing was saved.").Replace("Nothing was changed.", "Nothing was saved.")
            .Replace("the current editor draft, not to proposals that were not applied", "the saved definition"));
    }

    private async Task<string> HandleTestDraftAsync(JsonNode? id, JsonObject args, CancellationToken cancellationToken)
    {
        var drafts = Drafts();
        var (input, editError) = _authoring.ExpandEdits("test_draft_profile", args, drafts);
        var (profile, suite, error) = input is null ? (null, new DecisionTestSuite(), editError) : ChatAuthoring.ReadDraft(input);
        if (profile is null)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error }, JsonOptions), isError: true);
        }

        var key = args["profileKey"]?.GetValue<string>();
        var mode = args["mode"]?.GetValue<string>() ?? "mock";
        try
        {
            var result = await _executionService.RunTestSuiteForDraftAsync(
                string.IsNullOrWhiteSpace(key) ? profile.Id : key, profile, suite, mode, null, cancellationToken);
            drafts.Remember(input!);
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { warnings = ChatAuthoring.ValidateProfile(profile, suite), result = ChatAuthoring.CompactTests(result), nextStep = ChatAuthoring.TestedDraftHint }, JsonOptions), isError: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions), isError: true);
        }
    }

    private async Task<string> HandleRunTestsAsync(JsonNode? id, JsonObject args, CancellationToken cancellationToken)
    {
        var profileId = (args["profileId"] ?? args["profileKey"])?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return BuildToolTextSuccess(id, "{\"error\":\"profileId is required\"}", isError: true);
        }

        var mode = args["mode"]?.GetValue<string>() ?? "mock";
        double? thresholdOverride = args["thresholdOverride"]?.GetValue<double>();

        try
        {
            var result = await _executionService.RunTestSuiteAsync(profileId, mode, thresholdOverride, cancellationToken);
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(_chatMode ? ChatAuthoring.CompactTests(result) : result, JsonOptions), isError: false);
        }
        catch (FileNotFoundException ex)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions), isError: true);
        }
    }

    private async Task<string> HandleRunFolderAsync(JsonNode? id, JsonObject args, CancellationToken cancellationToken)
    {
        var profileId = (args["profileId"] ?? args["profileKey"])?.GetValue<string>();
        var folderPath = args["folderPath"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(profileId) || string.IsNullOrWhiteSpace(folderPath))
        {
            return BuildToolTextSuccess(id, "{\"error\":\"profileId and folderPath are required\"}", isError: true);
        }

        var doc = _store.GetProfile(profileId);
        if (doc is null)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = $"Decision profile not found: {profileId}" }, JsonOptions), isError: true);
        }

        try
        {
            EnsureAllowedExternalPath(folderPath, "run_decision_folder");
            var batchRequest = new FolderBatchRequest
            {
                FolderPath = folderPath,
                SearchPattern = args["searchPattern"]?.GetValue<string>() ?? "*.txt;*.md;*.json;*.log;*.csv",
                ExcludePattern = args["excludePattern"]?.GetValue<string>(),
                IncludeSubdirectories = args["includeSubdirectories"]?.GetValue<bool>() ?? false,
                MinSizeBytes = args["minSizeBytes"]?.GetValue<long>(),
                MaxSizeBytes = args["maxSizeBytes"]?.GetValue<long>(),
                ModifiedWithinHours = args["modifiedWithinHours"]?.GetValue<double>(),
                ContentContains = args["contentContains"]?.GetValue<string>(),
                DryRun = args["dryRun"]?.GetValue<bool>() ?? false,
                MaxFiles = args["maxFiles"]?.GetValue<int>() ?? 50,
                Mode = args["mode"]?.GetValue<string>() ?? _defaultMode
            };

            var result = await _executionService.ExecuteFolderForDraftAsync(
                doc.ProfileKey,
                doc.Profile,
                batchRequest,
                cancellationToken);
            return IsFull(args)
                ? BuildToolTextSuccess(id, JsonSerializer.Serialize(result, JsonOptions), isError: false)
                : ToolJson(id, CompactFolder(result));
        }
        catch (Exception ex)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions), isError: true);
        }
    }

    private async Task<string> HandleAskAdhocAsync(JsonNode? id, JsonObject args, CancellationToken cancellationToken)
    {
        var text = args["text"]?.GetValue<string>() ?? string.Empty;
        var mode = args["mode"]?.GetValue<string>() ?? _defaultMode;
        var questionsNode = args["questions"];
        if (questionsNode is null)
        {
            return BuildToolTextSuccess(id, "{\"error\":\"questions array is required\"}", isError: true);
        }

        var questions = JsonSerializer.Deserialize<List<DecisionQuestionDef>>(questionsNode.ToJsonString(), JsonOptions);
        if (questions is null || questions.Count == 0)
        {
            return BuildToolTextSuccess(id, "{\"error\":\"questions must contain at least one question\"}", isError: true);
        }

        var result = await _executionService.ExecuteAdhocAsync("text", text, questions, mode, cancellationToken: cancellationToken);
        return BuildToolTextSuccess(id, JsonSerializer.Serialize(result, JsonOptions), isError: false);
    }

    private static IEnumerable<string> ProfileReferences(PipelineDefinition pipeline)
    {
        static IEnumerable<string> Chained(IEnumerable<PipelinePostActionDef> actions)
        {
            foreach (var action in actions)
            {
                if (string.Equals(action.ActionType, "profile", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(action.TargetProfileKey))
                    yield return action.TargetProfileKey;
                foreach (var key in Chained(action.PostActions ?? [])) yield return key;
            }
        }

        if (!pipeline.HasBranches && !string.IsNullOrWhiteSpace(pipeline.ProfileKey))
            yield return pipeline.ProfileKey;
        foreach (var branch in pipeline.Branches ?? [])
        {
            if (!string.IsNullOrWhiteSpace(branch.ProfileKey)) yield return branch.ProfileKey;
            foreach (var key in Chained(branch.PostActions)) yield return key;
        }
        foreach (var key in Chained(pipeline.PostActions)) yield return key;
    }

    private string HandleListPipelines(JsonNode? id, JsonObject args)
    {
        var folder = ChatDrafts.NormalizeKey(args["folder"]?.GetValue<string>());
        var all = _pipelineStore.ListAllPipelines()
            .Where(d => folder is null || d.PipelineKey.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase));
        if (_chatMode)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(all
                .Select(d => new
                {
                    pipelineKey = d.PipelineKey, name = d.Pipeline.Name, description = d.Pipeline.Description,
                    referencedProfileKeys = ProfileReferences(d.Pipeline).Distinct()
                }), JsonOptions), isError: false);
        }

        if (!IsFull(args))
        {
            return ToolJson(id, all.Select(d => new
            {
                d.PipelineKey, d.Pipeline.Name, d.Pipeline.Description, d.Pipeline.Input.SourceType,
                referencedProfileKeys = ProfileReferences(d.Pipeline).Distinct()
            }));
        }

        var payload = all.Select(d => new
        {
            pipelineKey = d.PipelineKey,
            id = d.Pipeline.Id,
            name = d.Pipeline.Name,
            description = d.Pipeline.Description,
            profileKey = d.Pipeline.ProfileKey,
            referencedProfileKeys = ProfileReferences(d.Pipeline).Distinct(),
            hasBranches = d.Pipeline.HasBranches,
            branchCount = d.Pipeline.Branches?.Count ?? 0,
            sourceType = d.Pipeline.Input.SourceType,
            preprocessEnabled = d.Pipeline.Preprocess.Enabled,
            postActionCount = d.Pipeline.PostActions.Count + (d.Pipeline.Branches?.Sum(b => b.PostActions.Count) ?? 0)
        });
        return BuildToolTextSuccess(id, JsonSerializer.Serialize(payload, JsonOptions), isError: false);
    }

    private static bool BoolArg(JsonObject args, string name, bool fallback)
        => args[name] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;

    private string HandlePreviewPipelineExport(JsonNode? id, JsonObject args)
    {
        var key = (args["pipelineKey"] ?? args["id"])?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(key))
        {
            return BuildToolTextSuccess(id, "{\"error\":\"pipelineKey is required\"}", isError: true);
        }

        try
        {
            var plan = new PipelinePortableExporter(_store, _pipelineStore).Analyze(key.Trim(), new PortableExportOptions
            {
                IncludeRuntime = BoolArg(args, "includeRuntime", true),
                IncludeTests = BoolArg(args, "includeTests", true),
                IncludeSampleInput = BoolArg(args, "includeSampleInput", false)
            });
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(PortableAnalysisView.From(plan), JsonOptions), isError: false);
        }
        catch (PortableExportException ex)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions), isError: true);
        }
    }

    private async Task<string> HandleExportPipelinePortableAsync(JsonNode? id, JsonObject args, CancellationToken cancellationToken)
    {
        var key = (args["pipelineKey"] ?? args["id"])?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(key))
        {
            return BuildToolTextSuccess(id, "{\"error\":\"pipelineKey is required\"}", isError: true);
        }

        try
        {
            var outDir = args["outputDirectory"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(outDir))
            {
                EnsureAllowedExternalPath(outDir, "export_pipeline_portable");
            }
            var options = new PortableExportOptions
            {
                OutputDirectory = string.IsNullOrWhiteSpace(outDir) ? null : outDir.Trim(),
                IncludeRuntime = !BoolArg(args, "definitionsOnly", false),
                IncludeTests = BoolArg(args, "includeTests", true),
                IncludeSampleInput = BoolArg(args, "includeSampleInput", false),
                CreateZip = BoolArg(args, "createZip", true)
            };
            var result = await new PipelinePortableExporter(_store, _pipelineStore).ExportAsync(key.Trim(), options, null, cancellationToken);
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new
            {
                exported = true,
                outputDirectory = result.OutputDirectory,
                zipPath = result.ZipPath,
                totalBytes = result.TotalBytes,
                includesRuntime = options.IncludeRuntime,
                profiles = result.Plan.Profiles.Select(p => p.Key),
                warnings = result.Plan.Warnings,
                approvalActions = result.Plan.ApprovalActions,
                requirements = result.Plan.Requirements
            }, JsonOptions), isError: false);
        }
        catch (PortableExportException ex)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions), isError: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions), isError: true);
        }
    }

    private string HandleGetPipeline(JsonNode? id, JsonObject args)
    {
        var key = (args["pipelineKey"] ?? args["id"])?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(key))
        {
            return BuildToolTextSuccess(id, "{\"error\":\"pipelineKey is required\"}", isError: true);
        }

        if (_chatMode && Drafts().Editor is { PipelineDirty: true, Pipeline: not null } editor && SameKey(editor.PipelineKey, _authoring.FullPipelineKey(key, editor)))
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { pipelineKey = editor.PipelineKey, unsaved = true, pipeline = editor.Pipeline }, JsonOptions), isError: false);
        }

        var doc = _pipelineStore.GetPipeline(key);
        if (doc is null)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = $"Pipeline not found: {key}" }, JsonOptions), isError: true);
        }

        return BuildToolTextSuccess(id, JsonSerializer.Serialize(doc, JsonOptions), isError: false);
    }

    private string HandleSavePipeline(JsonNode? id, JsonObject args)
    {
        var key = (args["pipelineKey"] ?? args["id"])?.GetValue<string>();
        var (input, editError) = ExpandSaveEdits("propose_decision_pipeline", "pipelineKey", key, "pipeline", args);
        if (editError is not null) return ToolJson(id, new { error = editError }, isError: true);
        key = (input!["pipelineKey"] ?? input["id"])?.GetValue<string>();
        var node = input["pipeline"];
        if (string.IsNullOrWhiteSpace(key) || node is null)
        {
            return BuildToolTextSuccess(id, "{\"error\":\"pipelineKey and pipeline (or edits) are required\"}", isError: true);
        }

        try
        {
            var pipeline = JsonSerializer.Deserialize<PipelineDefinition>(node.ToJsonString(), JsonOptions);
            if (pipeline is null)
            {
                return BuildToolTextSuccess(id, "{\"error\":\"Invalid pipeline object\"}", isError: true);
            }

            var envErrors = PipelineEnvHelper.Validate(pipeline.Env, rejectSecretValue: true);
            if (_pipelineService.FindInlineConnectorSecret(pipeline) is { } secretError) envErrors.Add(secretError);
            if (envErrors.Count > 0)
            {
                return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = string.Join(" ", envErrors) }, JsonOptions), isError: true);
            }

            if (!_chatMode && pipeline.Input is not null)
            {
                if (!string.IsNullOrWhiteSpace(pipeline.Input.FolderPath))
                {
                    EnsureAllowedExternalPath(pipeline.Input.FolderPath, "save_decision_pipeline input.folderPath");
                }
                foreach (var fp in pipeline.Input.FilePaths ?? [])
                {
                    if (!string.IsNullOrWhiteSpace(fp))
                    {
                        EnsureAllowedExternalPath(fp, "save_decision_pipeline input.filePaths");
                    }
                }
            }

            var saved = _pipelineStore.SavePipeline(key, pipeline);
            var warnings = _pipelineService.ValidatePipeline(saved.Pipeline);
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new
            {
                saved = true,
                pipelineKey = saved.PipelineKey,
                id = saved.Pipeline.Id,
                name = saved.Pipeline.Name,
                profileKey = saved.Pipeline.ProfileKey,
                warnings
            }, JsonOptions), isError: false);
        }
        catch (Exception ex)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions), isError: true);
        }
    }

    private async Task<string> HandleRunPipelineAsync(JsonNode? id, JsonObject args, CancellationToken cancellationToken)
    {
        var key = (args["pipelineKey"] ?? args["id"])?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(key))
        {
            return BuildToolTextSuccess(id, "{\"error\":\"pipelineKey is required\"}", isError: true);
        }

        try
        {
            var allowScripts = args["allowScripts"]?.GetValue<bool>() ?? false;
            if (!_chatMode && allowScripts && !_allowScripts)
            {
                return BuildToolTextSuccess(id, JsonSerializer.Serialize(new
                {
                    error = "allowScripts=true is disabled in external MCP mode. Set DECISION_MCP_ALLOW_SCRIPTS=1 or pass --allow-scripts to permit automatic script execution."
                }, JsonOptions), isError: true);
            }

            var dryRun = args["dryRun"]?.GetValue<bool>() ?? false;
            var trial = args["trial"]?.GetValue<bool>() ?? false;
            var files = await HandedOverAsync(args, key, cancellationToken);
            var resolvedKey = _pipelineStore.ResolvePipelineKey(key) ?? key;
            if (!_chatMode && files is null)
            {
                var savedInput = _pipelineStore.GetPipeline(resolvedKey)?.Pipeline.Input;
                if (savedInput is not null)
                {
                    if (!string.IsNullOrWhiteSpace(savedInput.FolderPath))
                    {
                        EnsureAllowedExternalPath(savedInput.FolderPath, "run_decision_pipeline input.folderPath");
                    }
                    foreach (var fp in savedInput.FilePaths ?? [])
                    {
                        if (!string.IsNullOrWhiteSpace(fp))
                        {
                            EnsureAllowedExternalPath(fp, "run_decision_pipeline input.filePaths");
                        }
                    }
                }
            }
            var request = new PipelineRunRequest
            {
                // The full key, so that the run shows up in the history of the pipeline.
                PipelineKey = resolvedKey,
                DryRun = dryRun,
                Mode = args["mode"]?.GetValue<string>() ?? _defaultMode,
                AutoRunPostActions = !dryRun,
                AllowAutoScripts = allowScripts,
                Trial = trial,
                RecheckAll = args["recheckAll"]?.GetValue<bool>() ?? false
            };
            var result = files is null && !trial
                ? await _pipelineService.ExecutePipelineAsync(request, cancellationToken)
                : await _pipelineService.ExecuteHandedOverAsync(request, files, cancellationToken);

            var hasErr = !string.IsNullOrEmpty(result.ErrorMessage);
            return IsFull(args)
                ? BuildToolTextSuccess(id, JsonSerializer.Serialize(result, JsonOptions), isError: hasErr)
                : ToolJson(id, CompactRun(result, args, trial, saved: !dryRun && !hasErr), isError: hasErr);
        }
        catch (Exception ex)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions), isError: true);
        }
    }

    private string HandleReadInbox(JsonNode? id, string name, JsonObject args)
    {
        try
        {
            return BuildToolTextSuccess(id, _authoring.ReadInbox(name, args)!, isError: false);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException or FormatException)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions), isError: true);
        }
    }

    private string HandleListPipelineRuns(JsonNode? id, JsonObject args)
    {
        var key = args["pipelineKey"]?.GetValue<string>();
        if (args["runId"]?.GetValue<string>() is { Length: > 0 } runId)
        {
            if (_pipelineRunStore.GetRun(runId) is not { } run) return ToolJson(id, new { error = $"Run not found: {runId}" }, isError: true);
            if (args["recordId"]?.GetValue<string>() is not { Length: > 0 } recordId) return ToolJson(id, CompactRun(run, args));
            return run.Records.FirstOrDefault(r => string.Equals(r.RecordId, recordId, StringComparison.OrdinalIgnoreCase)) is { } record
                ? BuildToolTextSuccess(id, JsonSerializer.Serialize(record, JsonOptions), isError: false)
                : ToolJson(id, new { error = $"Record '{recordId}' is not in run {runId}." }, isError: true);
        }

        var limit = args["limit"]?.GetValue<int>() ?? 20;
        var summaries = _pipelineRunStore.ListSummaries(key, limit);
        return BuildToolTextSuccess(id, JsonSerializer.Serialize(summaries, JsonOptions), isError: false);
    }

    private async Task<string> HandleCheckScriptDependenciesAsync(JsonNode? id, JsonObject args, CancellationToken cancellationToken)
    {
        var scripts = new List<(string Where, string Engine, string Script)>();
        var pipelineKey = args["pipelineKey"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(pipelineKey))
        {
            var pipeline = _pipelineStore.GetPipeline(pipelineKey)?.Pipeline;
            if (pipeline is null) return BuildToolTextSuccess(id, $"Pipeline not found: {pipelineKey}", isError: true);
            if (pipeline.Preprocess is { Enabled: true } pre && !string.IsNullOrWhiteSpace(pre.Script))
            {
                scripts.Add(("preprocess", pre.Engine, pre.Script));
            }
            void Walk(IEnumerable<PipelinePostActionDef> actions, string prefix)
            {
                foreach (var a in actions)
                {
                    if (a.ActionType == "script" && !string.IsNullOrWhiteSpace(a.Script)) scripts.Add(($"{prefix}{a.Id}", a.ScriptEngine, a.Script));
                    Walk(a.PostActions, $"{prefix}{a.Id}/");
                }
            }
            Walk(pipeline.PostActions, "postActions/");
            foreach (var branch in pipeline.Branches ?? [])
            {
                Walk(branch.PostActions, $"branches/{branch.Id}/postActions/");
            }
        }
        else
        {
            scripts.Add(("script", args["engine"]?.GetValue<string>() ?? "powershell", args["script"]?.GetValue<string>() ?? string.Empty));
        }

        var results = new List<object>();
        foreach (var (where, engine, script) in scripts)
        {
            var check = await _scriptDependencies.CheckAsync(engine, script, refresh: false, cancellationToken);
            results.Add(new { where, engine = check.Engine, dependencies = check.Dependencies, missingCount = check.MissingCount, errorMessage = check.ErrorMessage });
        }
        var payload = new
        {
            scripts = results,
            note = "Missing libraries are installed by the user with the Install button on the libraries bar above the script in the GUI script editor. Do not try to install them yourself."
        };
        return BuildToolTextSuccess(id, JsonSerializer.Serialize(payload, JsonOptions), isError: false);
    }

    private static string BuildToolTextSuccess(JsonNode? id, string text, bool isError)
    {
        var result = new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text
                }
            },
            ["isError"] = isError
        };
        return BuildSuccess(id, result);
    }

    private static string BuildSuccess(JsonNode? id, JsonNode result)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["result"] = result
        };
        return envelope.ToJsonString();
    }

    private static string BuildError(JsonNode? id, int code, string message)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        return envelope.ToJsonString();
    }
}
