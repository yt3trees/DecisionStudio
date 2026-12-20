using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Decision.Core.Chat;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Portable;
using Decision.Core.Storage;

namespace Decision.Mcp;

public sealed class McpServerHost
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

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
        IReadOnlyList<string>? chatAllowedPaths = null)
    {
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
                    "check profile drafts with test_draft_profile (mode='mock'), and hand finished edits to the user with " +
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
                ["version"] = "0.2.0"
            },
            ["instructions"] =
                "Decision Studio MCP server: asks parallel questions (boolean/choice/score) about an input text or JSON, " +
                "gets a probability for each answer, and picks an action using a gate threshold and routes evaluated top to bottom. " +
                "Before creating or editing a profile, always call get_authoring_guide and list_decision_profiles to review the structure, schema, and existing examples. " +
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
                tools.Add(tool.DeepClone());
            }
        }

        var draftProperties = new Func<JsonObject>(() => new JsonObject
        {
            ["profileKey"] = new JsonObject { ["type"] = "string", ["description"] = "Key in folder/id form (e.g. finance/invoice-risk-check). Use the current key when editing an existing profile." },
            ["profile"] = new JsonObject { ["type"] = "object", ["description"] = "Complete DecisionProfile JSON (id, name, description, primaryQuestion, threshold, warnBand, questions, routes)" },
            ["testSuite"] = new JsonObject { ["type"] = "object", ["description"] = "Complete unit test suite (profileId, cases[]). Include the existing cases you keep." }
        });

        var testProps = draftProperties();
        testProps["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("mock", "live"), ["description"] = "Execution mode (default: mock)" };
        tools.Add(new JsonObject
        {
            ["name"] = "test_draft_profile",
            ["description"] = "Runs the unit tests against an unsaved draft profile and returns PASS / WARN / FAIL plus validation warnings. Nothing is written to disk.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("profile"),
                ["properties"] = testProps
            }
        });

        var proposeProps = draftProperties();
        proposeProps["summary"] = new JsonObject { ["type"] = "string", ["description"] = "One or two sentences, in the user's language, on what changed and why" };
        tools.Add(new JsonObject
        {
            ["name"] = "propose_decision_profile",
            ["description"] = "Hands a complete profile (and its unit tests) to the user as a proposal. The GUI shows the diff; the user applies and saves it. Nothing is written to disk. Call it once per finished proposal, after test_draft_profile.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("profileKey", "profile", "summary"),
                ["properties"] = proposeProps
            }
        });

        tools.Add(new JsonObject
        {
            ["name"] = "propose_decision_pipeline",
            ["description"] = "Hands a complete pipeline definition (.pipeline.json: input, preprocess script/template, profileKey or conditional branches[], postActions, tableConfig, schedule) to the user as a proposal. The GUI shows the diff and applies it to the Pipeline editor as unsaved edits. Nothing is written to disk.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("pipelineKey", "pipeline", "summary"),
                ["properties"] = new JsonObject
                {
                    ["pipelineKey"] = new JsonObject { ["type"] = "string", ["description"] = "Pipeline key (e.g. design-review or folder/design-review). Use the current key when editing an existing pipeline." },
                    ["pipeline"] = new JsonObject { ["type"] = "object", ["description"] = "Complete PipelineDefinition JSON (id, name, description, profileKey, optional branches[], input, preprocess, postActions, tableConfig, schedule, concurrency, stepNotes)" },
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
            ["description"] = "Reads a local file for the chat: text / CSV / JSON (decoded, with encoding and line range), xlsx (cell text per sheet), or a folder listing. Readable: the workspace (folder that holds profiles), chat attachments, and paths the user wrote in this chat. Relative paths start at the folder that holds profiles (e.g. samples/data.csv).",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("path"),
                ["properties"] = new JsonObject
                {
                    ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Absolute path, or a path relative to the folder that holds profiles" },
                    ["offsetLine"] = new JsonObject { ["type"] = "integer", ["description"] = "Text files: first line to return (default 1); use nextOffsetLine from a truncated result" },
                    ["maxChars"] = new JsonObject { ["type"] = "integer", ["description"] = "Text files: most characters to return (default 60000, max 200000)" },
                    ["maxRowsPerSheet"] = new JsonObject { ["type"] = "integer", ["description"] = "xlsx: most rows per sheet (default 200)" }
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

        return new JsonObject { ["tools"] = tools };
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
            var result = ChatFiles().Read(path, maxChars, offset, rows);
            var json = JsonSerializer.Serialize(result, JsonOptions);
            return BuildToolTextSuccess(id, json, isError: json.StartsWith("{\"error\"", StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }), isError: true);
        }
    }

    private string HandleProposeFileEdit(JsonNode? id, JsonObject args)
    {
        try
        {
            var request = JsonSerializer.Deserialize<ChatFileEditRequest>(args.ToJsonString(), JsonOptions) ?? new ChatFileEditRequest();
            if (string.IsNullOrWhiteSpace(args["summary"]?.GetValue<string>()))
                return BuildToolTextSuccess(id, "{\"error\":\"summary is required\"}", isError: true);
            var plan = ChatFiles().Plan(request);
            if (plan.Error is not null)
                return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = plan.Error, path = plan.Path }, JsonOptions), isError: true);
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new
            {
                proposed = true,
                path = plan.Path,
                displayPath = plan.DisplayPath,
                mode = plan.Mode,
                exists = plan.Exists,
                outsideWorkspace = plan.Outside,
                binary = plan.Binary,
                encoding = plan.Encoding,
                size = plan.AfterSize,
                warnings = plan.Warnings,
                note = "Shown to the user as a proposal with a diff. Nothing is written until the user approves it in the GUI."
            }, JsonOptions), isError: false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }), isError: true);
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
                        }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "list_decision_profiles",
                ["description"] = "Lists Decision Studio profiles organized in folders, including folder path, questions, route definitions, and the input each expects (contextKind and inputSchema, a JSON Schema of the JSON input).",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["folder"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Optional folder path filter (e.g. security, engineering)"
                        }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "run_decision_profile",
                ["description"] = "Runs a decision profile and returns the probability distribution for each question and the selected route from the threshold gate. Check the profile's contextKind and inputSchema (list_decision_profiles) first and send input in that shape. The result's inputWarnings lists format or schema mismatches; when it is present, fix the input and run again before acting on the route. Act on the result's agentAction: proceed (continue), ask_human (pause and ask the user, citing routeLabel and routeDescription) or stop (do not continue). agentAction is also set when the judgement fails (errorKind), from the profile's onErrorAction (default stop). When agentAction is absent, follow routeDescription.",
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
                ["description"] = "Returns the configuration JSON and unit test definitions of a decision profile. Use it to review an existing profile together with the user.",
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
                        }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "save_decision_profile",
                ["description"] = "Creates or updates a decision profile and its unit tests. Changes appear in the Decision Studio web GUI immediately.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("profileKey", "profile"),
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
                            ["description"] = "DecisionProfile JSON (id, name, description, primaryQuestion, threshold, warnBand, questions, routes)"
                        },
                        ["testSuite"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["description"] = "Optional unit test suite (profileId, cases[])"
                        }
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
                ["description"] = "Runs a profile against every matching file in a local folder (with filters) and returns the route per file plus a summary. Use dryRun=true to preview the target files only.",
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
                        ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("live", "mock") }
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
                ["description"] = "Lists saved Decision Studio pipelines (*.pipeline.json), including input source, preprocess settings, target profile, and post-actions.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject()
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
                ["description"] = "Creates or updates a pipeline (.pipeline.json) with input source, PowerShell/Python preprocess script, {{field}} prompt template, target profileKey (or deterministic branches[]), and postActions.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("pipelineKey", "pipeline"),
                    ["properties"] = new JsonObject
                    {
                        ["pipelineKey"] = new JsonObject { ["type"] = "string", ["description"] = "Pipeline key (e.g. design-review)" },
                        ["pipeline"] = new JsonObject { ["type"] = "object", ["description"] = "PipelineDefinition JSON" }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "run_decision_pipeline",
                ["description"] = "Runs a saved pipeline (preprocess -> decision -> postActions). Use dryRun=true to preview extracted records without calling the AI.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("pipelineKey"),
                    ["properties"] = new JsonObject
                    {
                        ["pipelineKey"] = new JsonObject { ["type"] = "string", ["description"] = "Pipeline key or ID" },
                        ["dryRun"] = new JsonObject { ["type"] = "boolean", ["description"] = "Preview preprocessed records only (default: false)" },
                        ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("live", "mock") },
                        ["allowScripts"] = new JsonObject { ["type"] = "boolean", ["description"] = "Allow post-action scripts to run automatically (default: false)" }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "list_pipeline_runs",
                ["description"] = "Lists recent saved pipeline run summaries.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["pipelineKey"] = new JsonObject { ["type"] = "string", ["description"] = "Optional pipeline key filter" },
                        ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "Maximum entries to return (default: 20)" }
                    }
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
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = $"Tool not available in the in-app chat: {toolName}" }), isError: true);
        }

        return toolName switch
        {
            "test_draft_profile" when _chatMode => await HandleTestDraftAsync(id, args, cancellationToken),
            "propose_decision_profile" when _chatMode => await HandleProposeProfileAsync(id, args, cancellationToken),
            "propose_decision_pipeline" when _chatMode => HandleProposePipeline(id, args),
            "propose_try_input" when _chatMode => HandleProposeTryInput(id, args),
            "read_local_file" when _chatMode => HandleReadLocalFile(id, args),
            "propose_file_edit" when _chatMode => HandleProposeFileEdit(id, args),
            "get_authoring_guide" => HandleGetAuthoringGuide(id, args),
            "list_decision_profiles" => HandleListProfiles(id, args),
            "get_decision_profile" => HandleGetProfile(id, args),
            "save_decision_profile" => HandleSaveProfile(id, args),
            "run_decision_profile" => await HandleRunProfileAsync(id, args, cancellationToken),
            "run_decision_tests" => await HandleRunTestsAsync(id, args, cancellationToken),
            "run_decision_folder" => await HandleRunFolderAsync(id, args, cancellationToken),
            "ask_decision_adhoc" => await HandleAskAdhocAsync(id, args, cancellationToken),
            "list_decision_pipelines" => HandleListPipelines(id),
            "get_decision_pipeline" => HandleGetPipeline(id, args),
            "save_decision_pipeline" => HandleSavePipeline(id, args),
            "run_decision_pipeline" => await HandleRunPipelineAsync(id, args, cancellationToken),
            "list_pipeline_runs" => HandleListPipelineRuns(id, args),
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
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }), isError: true);
        }
    }

    private string HandleGetProfile(JsonNode? id, JsonObject args)
    {
        var profileId = (args["profileId"] ?? args["profileKey"])?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return BuildToolTextSuccess(id, "{\"error\":\"profileId is required\"}", isError: true);
        }

        var doc = _store.GetProfile(profileId);
        if (doc is null)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = $"Decision profile not found: {profileId}" }), isError: true);
        }

        return BuildToolTextSuccess(id, JsonSerializer.Serialize(doc, JsonOptions), isError: false);
    }

    private string HandleSaveProfile(JsonNode? id, JsonObject args)
    {
        var profileKey = (args["profileKey"] ?? args["profileId"])?.GetValue<string>();
        var profileNode = args["profile"];
        if (string.IsNullOrWhiteSpace(profileKey) || profileNode is null)
        {
            return BuildToolTextSuccess(id, "{\"error\":\"profileKey and profile are required\"}", isError: true);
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
            var warnings = ValidateProfile(saved.Profile, saved.TestSuite);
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
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }), isError: true);
        }
    }

    private string HandleGetAuthoringGuide(JsonNode? id, JsonObject args)
    {
        var templateFilter = (args["template"]?.GetValue<string>() ?? "all").Trim().ToLowerInvariant();
        var templates = new Dictionary<string, object>
        {
            ["safety-gate"] = new
            {
                description = "Three-level gate for risky or destructive operations (danger / warn / success)",
                profile = new
                {
                    id = "example-safety-gate",
                    name = "Risk Gate",
                    description = "Block high risk, send borderline cases to a human, and let safe cases pass automatically",
                    contextKind = "text",
                    primaryQuestion = "hasRisk",
                    threshold = 0.75,
                    warnBand = 0.15,
                    questions = new object[]
                    {
                        new { kind = "boolean", name = "hasRisk", instructions = "Is this likely to be high risk, destructive, or a serious violation?", whenTrue = "It involves an irreversible change, deletion, a leak of confidential data, or a policy violation", whenFalse = "It is read-only or safe to run as part of normal operations" },
                        new { kind = "score", name = "severity", instructions = "Rate the impact on a three-level scale.", levels = new[] { new { label = "Low", description = "Minor" }, new { label = "Medium", description = "Moderate" }, new { label = "High", description = "Severe" } } }
                    },
                    routes = new object[]
                    {
                        new { id = "block", label = "BLOCK", color = "danger", description = "At or above the threshold: deny", condition = new { question = "hasRisk", @operator = "gte", useProfileThreshold = true } },
                        new { id = "review", label = "REVIEW", color = "warn", description = "Borderline: ask a human", condition = new { question = "hasRisk", @operator = "gte", useProfileWarnThreshold = true } },
                        new { id = "allow", label = "ALLOW", color = "success", description = "Safe: continue automatically", condition = new { isDefault = true } }
                    }
                }
            },
            ["category-routing"] = new
            {
                description = "Route to one of several categories (eq conditions on a choice question)",
                profile = new
                {
                    id = "example-triage",
                    name = "Inquiry Category Routing",
                    description = "Classify a message and route it to the team that owns that category",
                    contextKind = "text",
                    primaryQuestion = "isUrgent",
                    threshold = 0.75,
                    warnBand = 0.15,
                    questions = new object[]
                    {
                        new { kind = "boolean", name = "isUrgent", instructions = "Is this urgent and does it need an immediate response?", whenTrue = "Outage, service down, imminent deadline, or complaint", whenFalse = "Routine inquiry" },
                        new { kind = "choice", name = "category", instructions = "Choose the matching category.", options = new[] { new { value = "billing", description = "Billing and payments" }, new { value = "bug", description = "Bugs and outages" }, new { value = "general", description = "General questions" } } }
                    },
                    routes = new object[]
                    {
                        new { id = "escalate", label = "Urgent escalation", color = "danger", description = "Handle urgent cases first", condition = new { question = "isUrgent", @operator = "gte", useProfileThreshold = true } },
                        new { id = "billing-team", label = "Billing team", color = "purple", description = "Send to the billing team", condition = new { question = "category", @operator = "eq", stringValue = "billing" } },
                        new { id = "dev-team", label = "Engineering team", color = "warn", description = "Send to the team that handles bugs", condition = new { question = "category", @operator = "eq", stringValue = "bug" } },
                        new { id = "support", label = "General support", color = "info", description = "Everything else, handled normally", condition = new { isDefault = true } }
                    }
                }
            },
            ["review-score-gate"] = new
            {
                description = "Gate for PRs or documents that combines a quality score with a blocker check",
                profile = new
                {
                    id = "example-review-gate",
                    name = "Quality Review Gate",
                    description = "Reject on serious defects or low quality; approve when good",
                    contextKind = "text",
                    primaryQuestion = "hasBlocker",
                    threshold = 0.70,
                    warnBand = 0.15,
                    questions = new object[]
                    {
                        new { kind = "boolean", name = "hasBlocker", instructions = "Is there a serious problem that should block merging or publishing?", whenTrue = "There is a security vulnerability, data corruption, or an unmet requirement", whenFalse = "No serious problems found" },
                        new { kind = "score", name = "quality", instructions = "Rate the overall quality on a three-level scale (1 = low, 3 = high).", levels = new[] { new { label = "Low", description = "Needs changes" }, new { label = "Medium", description = "Mostly good" }, new { label = "High", description = "High quality" } } }
                    },
                    routes = new object[]
                    {
                        new { id = "reject", label = "Reject", color = "danger", description = "Serious problem found", condition = new { question = "hasBlocker", @operator = "gte", useProfileThreshold = true } },
                        new { id = "revise", label = "Needs improvement", color = "warn", description = "Low quality score (<= 1.8)", condition = new { question = "quality", @operator = "lte", value = 1.8 } },
                        new { id = "approve", label = "Approve", color = "success", description = "No problems", condition = new { isDefault = true } }
                    }
                }
            },
            ["simple-yesno"] = new
            {
                description = "Minimal two-way Yes/No gate",
                profile = new
                {
                    id = "example-yesno",
                    name = "Simple Yes/No Check",
                    description = "Minimal setup: one question and a threshold that splits into two routes",
                    contextKind = "text",
                    primaryQuestion = "matchesRule",
                    threshold = 0.75,
                    warnBand = 0.10,
                    questions = new object[]
                    {
                        new { kind = "boolean", name = "matchesRule", instructions = "Does the input match the rule?", whenTrue = "It meets the rule's conditions", whenFalse = "It does not match" }
                    },
                    routes = new object[]
                    {
                        new { id = "matched", label = "YES (matched)", color = "info", description = "At or above the threshold", condition = new { question = "matchesRule", @operator = "gte", useProfileThreshold = true } },
                        new { id = "unmatched", label = "NO (not matched)", color = "success", description = "Everything else", condition = new { isDefault = true } }
                    }
                }
            }
        };

        var selectedTemplates = templateFilter == "all" || !templates.ContainsKey(templateFilter)
            ? templates
            : new Dictionary<string, object> { [templateFilter] = templates[templateFilter] };

        var guide = new
        {
            overview = "Decision Studio works in four stages: (1) Input (text/json) -> (2) Decision Questions (boolean/choice/score, evaluated in parallel) -> (3) Gate (threshold / warnBand) -> (4) Routes (evaluated top to bottom; the first match wins). Names, descriptions, and question instructions can be written in any language; the model answers in the same structured format regardless.",
            profilesDirectory = _store.RootDirectory,
            recommendedWorkflow = new[]
            {
                "1. Ask the user about the business rules, what is being evaluated, and the actions for each route",
                "2. Check the existing folder structure (e.g. security, engineering, daily-ops) with list_decision_profiles",
                "3. Save the profile and its unit tests (testSuite: at least 2-3 cases) with save_decision_profile",
                "4. Confirm the unit tests PASS with run_decision_tests(profileId, mode='mock')",
                "5. To try real files in a local folder, check the target files with run_decision_folder(dryRun=true), then run again with dryRun=false"
            },
            questionKinds = new
            {
                boolean = "Returns the probability of YES (0.0-1.0). Specific whenTrue and whenFalse descriptions improve accuracy.",
                choice = "Picks one of options[] and returns value and confidence. Each option is { value, description }.",
                score = "Rates on levels[] (ordered low to high) and returns level and score (1.0-N.0). Each level is { label, description }."
            },
            routeConditions = new
            {
                evaluationOrder = "routes[] are evaluated from the top and the first match wins. Put { \"isDefault\": true } last.",
                threshold = "{ \"question\": \"<qName>\", \"operator\": \"gte\", \"useProfileThreshold\": true }",
                warn = "{ \"question\": \"<qName>\", \"operator\": \"gte\", \"useProfileWarnThreshold\": true }",
                numericCustom = "{ \"question\": \"<qName>\", \"operator\": \"gte|gt|lte|lt|eq|neq\", \"value\": 0.8 }",
                stringCustom = "{ \"question\": \"<choiceOrScoreQName>\", \"operator\": \"eq|neq\", \"stringValue\": \"billing\" }",
                and = "{ \"all\": [ <condition>, <condition>, ... ] } matches when every sub-condition matches",
                or = "{ \"any\": [ <condition>, <condition>, ... ] } matches when at least one sub-condition matches",
                andOrExample = "{ \"all\": [ { \"question\": \"needsEscalation\", \"operator\": \"gte\", \"useProfileThreshold\": true }, { \"any\": [ { \"question\": \"urgency\", \"operator\": \"eq\", \"stringValue\": \"High\" }, { \"question\": \"category\", \"operator\": \"eq\", \"stringValue\": \"billing\" } ] } ] }",
                andOrNotes = "Sub-conditions use the same leaf form and can nest all/any. If a node has both all and any, both must hold.",
                uncertainty = "{ \"question\": \"<qName>\", \"field\": \"confidence|margin|tied\", \"operator\": \"lt\", \"value\": 0.7 } compares how sure the model is instead of its value. field: value (default: boolean probability / score value / choice confidence), confidence (top answer certainty; boolean = max(p, 1-p)), margin (top-1 minus top-2 probability; boolean = |2p-1|), tied (1 when tied, else 0). Use it for an 'unsure -> review' route placed before the value-based routes.",
                inputValue = "{ \"input\": \"checks.totalMatches\", \"operator\": \"eq\", \"stringValue\": \"false\" } reads a field of a JSON input (dot path, array indexes allowed) instead of an answer, with no model involved. Operators: eq/neq/contains/not_contains for stringValue, gte/gt/lte/lt/eq/neq for numeric value. Booleans compare as \"true\"/\"false\" strings or 1/0, arrays by length (e.g. { \"input\": \"checks.missingFields\", \"operator\": \"gte\", \"value\": 1 }), missing or null never matches. In profile routes this works when the input is JSON (contextKind json); in pipeline branches[] it reads preprocessed record.fields (and _source/_recordId/_index) plus JSON contextText.",
                deterministicFirst = "Decision models are weak at arithmetic, counting, date comparison and duplicate detection. Compute those in pipeline preprocessing, put the results into the JSON input (e.g. checks.*), and route on them with input conditions (or pipeline branches[] before Step 3). Ask the model only for judgement (suspicious wording, intent, category).",
                defaultRoute = "{ \"isDefault\": true }",
                colors = new[] { "danger", "warn", "success", "info", "purple" }
            },
            escalation = new
            {
                overview = "Optional profile.escalation: accept when confident, escalate when unsure. When the first answers match escalation.condition, the same questions are asked again with escalation.model and the route is decided on the second answers. The result carries escalation { escalated, initialModel, initialRoute, initialAnswers, initialDecisionConfidence }. If the second call fails, the first answers are kept.",
                example = "\"escalation\": { \"model\": \"jev-latest or a stronger Copilot decision model\", \"condition\": { \"any\": [ { \"question\": \"hasRisk\", \"field\": \"confidence\", \"operator\": \"lt\", \"value\": 0.8 } ] } }",
                pickingTheCutoff = "run_decision_tests returns calibration { overallAccuracy, accuracyAtCoverage80, points[{coverage, accuracy, cutoff}], recommendations[{targetAccuracy, cutoff, coverage}] } ranked by decisionConfidence (the lowest confidence among answers the routes read). Escalate below the recommended cutoff. Measure in live mode; mock answers are synthetic. Re-measure when the model changes.",
                mockTests = "Test cases may add mockEscalationAnswers (DecisionAnswerDto[]) returned by the escalation model in mock mode."
            },
            inputContract = new
            {
                overview = "profile.contextKind (text | json) says how the input is read; profile.inputSchema (optional, JSON profiles) describes the JSON input with a JSON Schema subset: type, required, properties, additionalProperties: false, items, enum, description. list_decision_profiles and get_decision_profile return both, so an agent calling run_decision_profile can build the input without guessing.",
                example = "\"contextKind\": \"json\", \"inputSchema\": { \"type\": \"object\", \"required\": [\"body\", \"checks\"], \"properties\": { \"body\": { \"type\": \"string\", \"description\": \"Invoice text\" }, \"checks\": { \"type\": \"object\", \"required\": [\"totalMatches\"], \"properties\": { \"totalMatches\": { \"type\": [\"boolean\", \"null\"], \"description\": \"Line items add up to the subtotal (null = could not read)\" } } } } }",
                atRunTime = "Input without an explicit kind is read with the profile's contextKind; text that is a JSON object or array sent to a JSON profile is read as JSON. JSON input is compared with inputSchema. Problems come back in the result's inputWarnings (the judgement still runs), and the result's contextKind says how the input was read.",
                authoring = "Declare every input path that routes or escalation read (input conditions) in inputSchema; save_decision_profile warns about undeclared paths and about test cases whose input does not match the schema. Add descriptions so callers know what each field means."
            },
            agentContract = new
            {
                overview = "Routes can tell a calling agent what to do next. route.agentAction is proceed (continue the task), ask_human (pause and ask the user, showing routeLabel and routeDescription) or stop (do not continue). profile.onErrorAction is the action when the judgement itself fails (errorKind set); it defaults to stop (fail closed).",
                result = "run_decision_profile returns route, routeLabel, routeDescription, agentAction (absent when the route sets none), and for failures errorKind with agentAction = onErrorAction. Pipelines and test runs carry the same fields in each execution.",
                example = "{ \"id\": \"block\", \"label\": \"BLOCK\", \"color\": \"danger\", \"description\": \"Do not run; explain the risk to the user\", \"agentAction\": \"stop\", \"condition\": { ... } }",
                authoring = "For a profile meant for agents, set agentAction on every route (save_decision_profile warns when only some routes have it) and write routeDescription as the instruction the agent should follow or show. Typical mapping: danger -> stop, warn -> ask_human, success -> proceed."
            },
            memos = new
            {
                overview = "Optional free-text memos for people editing the files. They are display only: never sent to a decision model, never returned on results, and never change routing or runs.",
                profile = "question.note and route.note (shown on the Edit tab cards and as a pen mark on the flow diagram). Do not confuse route.note with route.description, which is returned to agents as routeDescription.",
                pipeline = "pipeline.stepNotes { input, preprocess, decision, post } for the fixed steps, branch.note on each conditional branch, and postAction.note on each post-process action (also inside nested postActions). The flow canvas shows them under the nodes.",
                authoring = "Keep memos short. Put rationale, owners, open questions or caveats there instead of in instructions, descriptions or templates. Omit the key when empty."
            },
            pipelineBranches = new
            {
                overview = "Optional pipeline.branches[] evaluates deterministic input conditions right after Step 2 (preprocess) without calling any AI model, routing each record to the first matching enabled branch. Each branch targets its own decision profileKey (with optional contextKind/contextTemplate override) OR omits/nulls profileKey to skip AI completely and run its postActions directly.",
                schema = new
                {
                    id = "Unique branch id (e.g. 'auto-skip', 'travel', 'default')",
                    label = "Display name shown on the flow and results",
                    color = "info | success | warn | danger | purple",
                    enabled = true,
                    note = "Optional display-only memo",
                    condition = "DecisionRouteCondition using only input paths (dot-path into record.fields, _source/_recordId/_index, or JSON contextText), operators eq/neq/contains/not_contains/gte/gt/lte/lt, nested all/any, or { isDefault: true }. Never reference AI questions.",
                    profileKey = "Target profile key for this branch, or null/empty to skip AI completely",
                    contextKind = "Optional 'text' | 'json' override for this branch",
                    contextTemplate = "Optional {{field}} template override for this branch",
                    postActions = "Post-actions scoped to records in this branch (for AI-skip branches, use trigger:'complete'). Top-level pipeline.postActions with trigger:'complete' still run across all non-error matched records (including AI-skip) after all branches finish."
                }
            },
            decisionEngines = new
            {
                overview = "profile.model selects the engine: ids starting with 'jev-' (jev-latest, jev-preview, jev-1.16.0, or any other published version such as jev-1.17.0) run on TypeSafe Jev; 'openai:<model>' (openai:gpt-6-luna) runs on the OpenAI Decisions API; 'foundry:<deployment>' runs on a Microsoft-Decision deployment in Microsoft Foundry; any other id runs on the GitHub Copilot decisions API; a blank model follows the user's Settings -> Decision engine (Copilot by default).",
                openAiFoundryNotes = "OpenAI and Microsoft Foundry use decision models only, never chat models. OpenAI calls POST /v1/decisions with gpt-6-luna (openai:gpt-6-luna-decisions is accepted as an alias). Microsoft Foundry calls a Microsoft-Decision deployment (Microsoft-Decision-1.1) at <resource>/providers/microsoft/v1/systemone; the model id is the deployment name. All questions go in one request and come back with calibrated probabilities. Choice questions need 2-255 options, score questions 2-10 levels. Keys: OPENAI_API_KEY (optional OPENAI_BASE_URL for compatible servers), AZURE_OPENAI_API_KEY and AZURE_OPENAI_ENDPOINT, or the values saved in Settings.",
                jevNotes = "Jev needs TYPESAFE_API_KEY (or a key saved in Settings). It answers in ~0.2 s at $0.042 per 1M input tokens. Its Japanese quality is below English, so verify with tests. Images are not supported by Decision Studio yet."
            },
            testSuiteSchema = new
            {
                profileId = "<profile.id>",
                cases = new[]
                {
                    new
                    {
                        id = "TC-01",
                        name = "Test case name",
                        contextKind = "text",
                        contextText = "Input text to evaluate",
                        expectedRoute = "<route.id>",
                        mockAnswers = "Optional. Omit to rely on the mock backend's keyword heuristics, or provide DecisionAnswerDto[] for deterministic tests.",
                        mockAnswersExample = new object[]
                        {
                            new { kind = "boolean", name = "<booleanQName>", probability = 0.9 },
                            new { kind = "choice", name = "<choiceQName>", value = "<option value>", confidence = 0.8 },
                            new { kind = "score", name = "<scoreQName>", level = "<level label>", score = 2.0 }
                        }
                    }
                }
            },
            pipelineSchema = new
            {
                overview = "Pipelines (.pipeline.json) separate data extraction/post-processing from decision logic (.decision.json). A single file can expand into N records via PowerShell/Python preprocessing or CSV/JSON expansion.",
                pipelinesDirectory = _pipelineStore.RootDirectory,
                schedule = "schedule: { enabled: boolean (while Decision Studio runs), intervalMinutes: integer 1–10080, mode: mock/live, allowAutoScripts: boolean (scripts only) }. In Schedule the user confirms Register task, Update task or Remove task for a saved local pipeline. Only directly registered tasks are managed. Proposals edit schedule, never Windows. XML and PowerShell are advanced alternatives. The standalone CLI pipeline-schedule --interval-minutes only prints a script. Alternatively download task XML in Schedule and import it into Windows Task Scheduler. Leave enabled false for Windows-only runs.",
                preprocessConventions = new
                {
                    variables = "$InputFolder, $InputFiles, $InputRecords (Python: InputFolder, InputFiles, InputRecords, assign output_records = [...])",
                    output = "Emit PSCustomObject / dict objects. Use {{fieldName}} placeholders in preprocess.contextTemplate so only minimal fields are sent to the AI.",
                    preprocessLlm = new
                    {
                        rule = "Optional Step 2 per-record LLM extraction (preprocess.llm): runs after input loading (and any preprocess script) and before contextTemplate, branches[], and Step 3 decision. No tools. Ideal for turning messy unstructured text (emails, memos, varied layouts) into structured JSON fields via outputSchema without brittle regexes.",
                        schema = "preprocess.llm { enabled: true, engine: 'claude'|'copilot', model?, effort?, prompt ({{field}} template), systemPrompt?, outputField?, outputSchema (JSON Schema object whose top-level properties become record fields), concurrency? (1..8, default 2), timeoutSec? (default 90), mockOutput?, note? }. In mock mode, mockOutput is rendered or placeholder JSON is generated from outputSchema.",
                        example = new
                        {
                            enabled = true,
                            engine = "claude",
                            model = "haiku",
                            prompt = "Extract structured fields from this inquiry:\n\n{{content}}",
                            outputSchema = new
                            {
                                type = "object",
                                required = new[] { "category", "urgency", "summary" },
                                additionalProperties = false,
                                properties = new
                                {
                                    category = new { type = "string", @enum = new[] { "billing", "bug", "security", "other" } },
                                    urgency = new { type = "string", @enum = new[] { "low", "medium", "high" } },
                                    summary = new { type = "string", description = "One-sentence summary" }
                                }
                            }
                        }
                    },
                    triageEnrichRedecide = new
                    {
                        pattern = "Instead of running heavy enrichment or an agent on every record up front, run a fast Step 3 decision on the raw input first. Clear pass/block cases finish immediately; only records hitting the uncertain/review route trigger a Step 4 agent post-action that investigates policies or reference docs in workDirectory and writes per-record findings to {{_resultsFile}}, followed by a sibling actionType 'profile' post-action on the same route (targeting a secondary profile to avoid cycle) that re-judges with those enriched fields.",
                        sample = "pipelines/Sample/ai/triage-agent-redecide-sample.pipeline.json"
                    },
                    postActions = "trigger: 'route' | 'complete', actionType: 'none' | 'profile' | 'script' | 'llm' | 'agent', executionMode: 'batch' | 'per-item'. Scripts default to requireConfirmation=true. Optional note is a memo shown on the canvas (see memos). Script records also carry _branch, _branchLabel, _profileKey and _skippedAi when pipeline.branches[] is used.",
                    aiPostActions = new
                    {
                        rule = "llm and agent steps write text or files; they never decide a route. To branch on what they wrote, chain a profile (actionType 'profile') whose contextTemplate reads the field. Mock mode never calls the engine: it uses mockOutput (a {{field}} template).",
                        engines = "engine: 'claude' (Claude Code CLI, claude -p --restricted) or 'copilot' (GitHub Copilot SDK). model is optional: Claude aliases haiku/sonnet/opus or a full id; empty for Copilot uses its default model.",
                        llm = "actionType 'llm' + llm { engine, model?, effort?, prompt, systemPrompt?, outputField?, outputSchema?, concurrency? (1..8, default 2), mockOutput? }. No tools. per-item: one call per record, prompt sees the record fields plus _route, _routeLabel, _primaryProbability, _answers and {{_json}} (whole record); the text is stored in record field outputField (default 'llmOutput'), so later post-actions, the results table and exports can use it. batch: one call with {{_records}} (JSON array) and {{_count}}; the text goes to the post-action result (outputText). timeoutSec applies per call.",
                        agent = "actionType 'agent' + agent { engine, model?, effort?, task, systemPrompt?, workDirectory, allowedTools[], maxTurns? (default 20), maxBudgetUsd? (Claude only), outputField? (default 'agentOutput'), outputSchema?, mockOutput? }. The agent's final reply is written to outputField on every matching record, so post-actions nested under the agent read it ({{agentOutput}}, $Record.agentOutput). Per-record results: the agent writes {{_resultsFile}} (a JSON array of objects with _recordId plus the fields to add); they are merged into the matching records. allowedTools: 'all' (or '*') = Read, Glob, Grep, Write, Edit inside the work folder. Always batch: the matching records are written to <workDirectory>/.decision-agent/<timestamp>-<id>/records.json and the task sees {{_recordsFile}} (relative to workDirectory), {{_runDir}}, {{_workDir}}, {{_count}}. A relative workDirectory is resolved against the folder that holds pipelines/. allowedTools use Claude Code style: Read, Glob, Grep, Write(out/**), Edit; Write(path) limits writes to that pattern. Only file tools are accepted (Bash, PowerShell, WebFetch, WebSearch, Task/sub-agents and MCP tools are always refused), one tool per array item (an item like 'Read,Grep' is refused); file access is confined to workDirectory (Copilot: view/glob/grep/create/edit/apply_patch, checked by a permission handler). requireConfirmation defaults to true (pending_approval until a person approves; schedule.allowAutoScripts does not cover agent steps, so scheduled runs leave them pending); set timeoutSec (for example 600). The result carries outputText (the agent's final summary), workDirectory (the run folder), costUsd (Claude) and logs (tool calls, denied tools).",
                        jsonOutput = "outputSchema (llm and agent): a JSON Schema object (type, required, properties, items, enum, additionalProperties: false). The engine must answer with matching JSON: Claude Code enforces it with --json-schema; Copilot is asked for it, the reply is checked and corrected once. Each top-level property of an object answer becomes a record field, so later post-actions, branch profiles (contextTemplate {{field}}) and exports use it directly; property names must not start with '_'. llm per-item with outputSchema writes only the properties unless outputField is also set (then the raw JSON goes there too). llm batch with outputSchema: outputText is the JSON, and an array under 'records' or 'results' with _recordId is merged per record. In mock mode an empty mockOutput produces placeholder JSON of the declared shape. Prefer outputSchema whenever a later step reads the answer.",
                        jsonExample = new { id = "risk-note", trigger = "route", routeId = "review", actionType = "llm", executionMode = "per-item", llm = new { engine = "claude", model = "haiku", prompt = "{{_json}}\n\nRate the risk and suggest one check.", outputSchema = new { type = "object", required = new[] { "riskScore", "check" }, additionalProperties = false, properties = new { riskScore = new { type = "integer", description = "0-10" }, check = new { type = "string" } } } } },
                        example = new object[]
                        {
                            new { id = "review-comment", trigger = "route", routeId = "review", actionType = "llm", executionMode = "per-item", timeoutSec = 90, llm = new { engine = "claude", model = "haiku", prompt = "判定: {{_routeLabel}}\n{{_json}}\n\n確認担当者向けのコメントを2文で書いてください。", outputField = "reviewComment", mockOutput = "[mock] {{name}} を確認してください" } },
                            new { id = "blocked-report", trigger = "route", routeId = "block", actionType = "agent", requireConfirmation = true, timeoutSec = 600, agent = new { engine = "claude", model = "sonnet", workDirectory = "samples/ai-steps/workspace", allowedTools = new[] { "Read", "Glob", "Write(out/**)" }, maxTurns = 20, task = "{{_recordsFile}} を読み、out/blocked-report.md にレポートを書いてください。" } }
                        }
                    },
                    libraries = "A script that needs a PowerShell module (ImportExcel for Import-Excel / Open-ExcelPackage) or a Python package (openpyxl, pandas) only runs where it is installed. check_script_dependencies reports what is missing; the GUI script editor shows a libraries bar with an Install button (Install-Module -Scope CurrentUser / python -m pip install). Excel COM needs Excel itself but no module.",
                    concurrency = $"Optional top-level integer: how many records the decision step (and chained profiles) judge at the same time. Omit for the default ({PipelineConcurrency.Default}); clamped to 1..{PipelineConcurrency.Max}. Raise it for large batches on fast decision models such as Jev; lower it when the decision API returns rateLimited errors. Records stay in input order in the saved run."
                },
                referencedProfileKeys = "list_decision_pipelines returns distinct saved profile references from the main decision or branches and nested profile post-actions. Unused in the sidebar means no saved pipeline references, regardless of CLI or MCP use.",
                samplePipeline = new
                {
                    id = "design-review",
                    name = "Design Spec Review",
                    profileKey = "engineering/pr-review/pr-risk-gate-ja",
                    concurrency = 8,
                    input = new { sourceType = "folder", folderPath = "C:\\Design", searchPattern = "*.xlsx", maxRecords = 500 },
                    preprocess = new
                    {
                        enabled = true,
                        engine = "powershell",
                        script = "Get-ChildItem $InputFolder -Filter *.xlsx | ForEach-Object { $f = $_; Import-Excel $f.FullName -WorksheetName '機能一覧' | ForEach-Object { [PSCustomObject]@{ source=$f.Name; id=$_.機能ID; name=$_.機能名; summary=$_.処理概要; error=$_.例外処理 } } }",
                        contextKind = "text",
                        contextTemplate = "機能名: {{name}}\n処理概要: {{summary}}\n例外処理: {{error}}"
                    },
                    postActions = new object[]
                    {
                        new { id = "act-1", trigger = "route", routeId = "review", actionType = "profile", targetProfileKey = "security/agent-safety-gate-ja" }
                    }
                },
                sampleBranchedPipeline = new
                {
                    id = "expense-triage-branched",
                    name = "Branched Triage (Mechanical + AI)",
                    profileKey = "",
                    concurrency = 4,
                    input = new { sourceType = "script" },
                    preprocess = new
                    {
                        enabled = true,
                        engine = "powershell",
                        script = "@([PSCustomObject]@{ source='R1'; ticketType='expense'; amount=1800; checks=@{ duplicateClaim=$false; missingFields=@() } })",
                        contextKind = "text",
                        contextTemplate = "[{{source}}] {{ticketType}} {{amount}}"
                    },
                    branches = new object[]
                    {
                        new
                        {
                            id = "mechanical-reject",
                            label = "Mechanical Reject (No AI)",
                            color = "danger",
                            enabled = true,
                            note = "Zero AI cost for obvious defects",
                            condition = new
                            {
                                any = new object[]
                                {
                                    new { input = "checks.duplicateClaim", @operator = "eq", stringValue = "true" },
                                    new { input = "checks.missingFields", @operator = "gte", value = 1 }
                                }
                            },
                            profileKey = (string?)null,
                            postActions = new object[]
                            {
                                new { id = "reject-list", trigger = "complete", actionType = "script", executionMode = "batch", requireConfirmation = true, scriptEngine = "powershell", script = "$Records | ForEach-Object { Write-Output \"[REJECT] $($_.source) ($($_._branchLabel))\" }" }
                            }
                        },
                        new
                        {
                            id = "expense-ai",
                            label = "Expense Check (AI)",
                            color = "warn",
                            enabled = true,
                            condition = new { input = "ticketType", @operator = "eq", stringValue = "expense" },
                            profileKey = "Sample/finance/expense-claim-check-ja",
                            contextKind = "json",
                            contextTemplate = "{{expensePayloadJson}}",
                            postActions = new object[]
                            {
                                new { id = "expense-hold", trigger = "route", routeId = "hold", actionType = "script", executionMode = "batch", requireConfirmation = true, scriptEngine = "powershell", script = "$Records | ForEach-Object { Write-Output \"[HOLD] $($_.source) -> $($_._routeLabel)\" }" }
                            }
                        },
                        new
                        {
                            id = "default-ai",
                            label = "Other (Default)",
                            color = "info",
                            enabled = true,
                            condition = new { isDefault = true },
                            profileKey = "Sample/customer-ops/inquiry-routing-ja",
                            postActions = Array.Empty<object>()
                        }
                    },
                    postActions = new object[]
                    {
                        new { id = "all-summary", trigger = "complete", actionType = "script", executionMode = "batch", requireConfirmation = true, scriptEngine = "powershell", script = "$Records | ForEach-Object { Write-Output \"$($_.source) | $($_._branchLabel) | skipped=$($_._skippedAi)\" }" }
                    }
                }
            },
            localFiles = new
            {
                summary = "In-app chat only: read_local_file reads text/CSV/JSON (decoded), xlsx (cell text) and folder listings; propose_file_edit proposes a file change that the user approves in a diff dialog before anything is written.",
                readable = "The folder that holds profiles (except .git, bin, obj, node_modules), chat attachments, and absolute paths the user wrote in the chat.",
                writable = "profiles/, pipelines/ and samples/ (relative paths start at the folder that holds profiles). Outside them only paths the user wrote in the chat, with an extra confirmation by the user.",
                modes = new[]
                {
                    "edits: [{ oldText, newText }] small replacements in an existing text file (each oldText unique)",
                    "content: the whole text of a new file or a full rewrite (existing encoding and line breaks are kept; new .ps1/.csv files get UTF-8 with BOM)",
                    "copyFrom: place an attachment or another readable file (xlsx, images, any binary) at path unchanged"
                },
                rules = new[]
                {
                    "Profiles, unit tests and pipelines (*.decision.json, *.tests.json, *.pipeline.json) are never edited as files: use propose_decision_profile / propose_decision_pipeline.",
                    "xlsx cannot be edited as text. Propose a CSV, or a pipeline post-action script that writes Excel.",
                    "Attachments are read-only; place them in the workspace with copyFrom (e.g. samples/<name> or profiles/<folder>/<name>).",
                    "Overwriting needs the user's approval of the diff; the write is refused if the file changed after the review."
                }
            },
            portableExport = new
            {
                summary = "A saved pipeline plus only the profiles it references can be exported as a self-contained folder (and zip) that another PC runs with run.cmd. The user exports from the GUI: Pipelines screen -> button 'Export portable version' (the pipeline must be saved). The in-app chat cannot write the bundle; it can only preview it with preview_pipeline_export. External MCP clients can also call export_pipeline_portable.",
                included = "The pipeline (.pipeline.json), the profiles it references (directly, via branches and chained profile post-actions), optionally their unit tests, the agent work folders it needs, optionally the input folder's files (includeSampleInput, off by default), run.cmd, README.txt, CLAUDE.md / AGENTS.md for the recipient, portable.json, and in the full version bin/ (Decision.Cli.exe + runtimes/).",
                excluded = "Settings (API keys), execution history, run results, chat logs, other pipelines and unrelated profiles.",
                fixFirst = "Read the warnings from preview_pipeline_export before exporting. Typical: absolute paths (C:\\..., \\\\server\\share) inside preprocess / post-action scripts or folders that will not exist on the recipient's PC: change them to relative paths (input/, output/) with propose_decision_pipeline. Also missing referenced profiles and agent work folders outside the data folder. Files next to the input folder that a script references by file name (e.g. a vendor master found via Split-Path -Parent $InputFolder) are bundled automatically at the bundle root, next to input/ (warning REFERENCED_FILES_INCLUDED); recipients should then put files into input/ rather than pass an external folder.",
                aiChoice = "The Claude / GitHub Copilot choice at run time applies only to llm / agent post-actions (engine in the pipeline is the default and can be overridden when running). Decisions (profiles) use their own engine: profiles that judge with GitHub Copilot need the recipient to be signed in to Copilot; Jev / OpenAI / Foundry profiles need their API keys on the recipient's PC.",
                approvals = "Script / llm / agent post-actions that require confirmation are listed in approvalActions and still need approval when run.",
                modes = "Full version (runtime bundled in bin/, about hundreds of MB) or definitions only (the recipient must provide Decision Studio's CLI). runtime.found=false means the full version cannot be exported on this machine."
            },
            templates = selectedTemplates
        };

        return BuildToolTextSuccess(id, JsonSerializer.Serialize(guide, JsonOptions), isError: false);
    }

    private static List<string> ValidateProfile(DecisionProfile profile, DecisionTestSuite suite)
    {
        var warnings = new List<string>();
        var qNames = new HashSet<string>(
            profile.Questions.Select(q => q.Name).Where(n => !string.IsNullOrWhiteSpace(n)),
            StringComparer.OrdinalIgnoreCase);

        if (profile.Questions.Count == 0)
        {
            warnings.Add("questions is empty. Define at least one question.");
        }

        if (!string.IsNullOrWhiteSpace(profile.PrimaryQuestion) && !qNames.Contains(profile.PrimaryQuestion))
        {
            warnings.Add($"primaryQuestion '{profile.PrimaryQuestion}' does not exist in questions.");
        }

        foreach (var q in profile.Questions)
        {
            var kind = (q.Kind ?? string.Empty).ToLowerInvariant();
            if (kind == "choice" && (q.Options is null || q.Options.Count < 2))
            {
                warnings.Add($"Choice question '{q.Name}' needs at least two options.");
            }
            if (kind == "score" && (q.Levels is null || q.Levels.Count < 2))
            {
                warnings.Add($"Score question '{q.Name}' needs at least two levels.");
            }
        }

        if (profile.Routes.Count == 0)
        {
            warnings.Add("routes is empty. Define at least one route.");
        }
        else
        {
            if (!profile.Routes[^1].Condition.IsDefault)
            {
                warnings.Add("Add a fallback route with isDefault=true at the end of routes.");
            }

            foreach (var r in profile.Routes)
            {
                if (r.Condition.IsDefault) continue;
                foreach (var name in r.Condition.ReferencedQuestions().Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!qNames.Contains(name))
                    {
                        warnings.Add($"Route '{r.Id}' references an undefined question '{name}'.");
                    }
                }
                if (!r.Condition.IsCompound && !r.Condition.IsLeaf)
                {
                    warnings.Add($"Route '{r.Id}' has no question, no input and no all/any group, so it never matches.");
                }
                ValidateConditionExtras($"Route '{r.Id}'", r.Condition, profile, warnings);
            }
        }

        if (profile.Escalation is { } esc)
        {
            if (!esc.Condition.IsCompound && !esc.Condition.IsLeaf)
            {
                warnings.Add("escalation.condition is empty, so escalation never happens.");
            }
            foreach (var name in esc.Condition.ReferencedQuestions().Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!qNames.Contains(name))
                {
                    warnings.Add($"escalation.condition references an undefined question '{name}'.");
                }
            }
            if (string.IsNullOrWhiteSpace(esc.Model) || string.Equals(esc.Model?.Trim(), profile.Model?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add("escalation.model is empty or equal to profile.model, so the second answer will be the same as the first.");
            }
            ValidateConditionExtras("escalation.condition", esc.Condition, profile, warnings);
        }

        ValidateInputSchema(profile, suite, warnings);
        ValidateAgentActions(profile, warnings);

        var routeIds = new HashSet<string>(profile.Routes.Select(r => r.Id), StringComparer.OrdinalIgnoreCase);
        foreach (var tc in suite.Cases)
        {
            if (!string.IsNullOrWhiteSpace(tc.ExpectedRoute) && !routeIds.Contains(tc.ExpectedRoute))
            {
                warnings.Add($"Test case '{tc.Id}' has expectedRoute '{tc.ExpectedRoute}', which does not exist in routes.");
            }
        }

        return warnings;
    }

    private static void ValidateAgentActions(DecisionProfile profile, List<string> warnings)
    {
        var allowed = string.Join(", ", AgentActions.All);
        foreach (var r in profile.Routes)
        {
            if (!AgentActions.IsKnownOrBlank(r.AgentAction))
            {
                warnings.Add($"Route '{r.Id}' has agentAction '{r.AgentAction}'. Use one of: {allowed}.");
            }
        }

        if (!AgentActions.IsKnownOrBlank(profile.OnErrorAction))
        {
            warnings.Add($"onErrorAction '{profile.OnErrorAction}' is not valid. Use one of: {allowed}.");
        }

        var withAction = profile.Routes.Count(r => !string.IsNullOrWhiteSpace(r.AgentAction));
        if (withAction > 0 && withAction < profile.Routes.Count)
        {
            var missing = string.Join(", ", profile.Routes.Where(r => string.IsNullOrWhiteSpace(r.AgentAction)).Select(r => r.Id));
            warnings.Add($"Some routes set agentAction but these do not: {missing}. Agents get no agentAction for them; set one on every route.");
        }
    }

    private static void ValidateInputSchema(DecisionProfile profile, DecisionTestSuite suite, List<string> warnings)
    {
        var isJson = string.Equals(profile.ContextKind, "json", StringComparison.OrdinalIgnoreCase);
        var inputPaths = profile.Routes.SelectMany(r => r.Condition.ReferencedInputs())
            .Concat(profile.Escalation?.Condition.ReferencedInputs() ?? [])
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (profile.InputSchema is not { } schema)
        {
            if (isJson && inputPaths.Count > 0)
            {
                warnings.Add("Routes read JSON input, but the profile has no inputSchema. Add one so agents and callers know which fields to send (e.g. " + string.Join(", ", inputPaths.Take(3)) + ").");
            }
            return;
        }

        if (!isJson)
        {
            warnings.Add($"inputSchema is set, but contextKind is '{profile.ContextKind}'. The schema is only checked for JSON input; set contextKind to json.");
        }

        warnings.AddRange(InputSchemaValidator.CheckSchemaShape(schema));

        foreach (var path in inputPaths)
        {
            if (!InputSchemaValidator.DeclaresPath(schema, path))
            {
                warnings.Add($"Routes read input '{path}', but inputSchema does not declare it.");
            }
        }

        foreach (var tc in suite.Cases)
        {
            var resolved = InputSchemaValidator.Resolve(profile, tc.ContextKind, tc.ContextText);
            foreach (var w in resolved.Warnings)
            {
                warnings.Add($"Test case '{tc.Id}': {w}");
            }
        }
    }

    private static void ValidateConditionExtras(string owner, DecisionRouteCondition condition, DecisionProfile profile, List<string> warnings, int depth = 0)
    {
        if (depth > 16) return;
        if (!AnswerMetrics.IsKnownField(condition.Field))
        {
            warnings.Add($"{owner} uses unknown field '{condition.Field}'. Use value, confidence, margin or tied.");
        }
        if (!string.IsNullOrWhiteSpace(condition.Input) && !string.Equals(profile.ContextKind, "json", StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add($"{owner} reads input '{condition.Input}', but contextKind is '{profile.ContextKind}'. Input conditions only match JSON input.");
        }
        if (!string.IsNullOrWhiteSpace(condition.Field) && condition.StringValue is not null)
        {
            warnings.Add($"{owner} sets both field and stringValue; field comparisons are numeric.");
        }
        foreach (var child in (condition.All ?? []).Concat(condition.Any ?? []))
        {
            ValidateConditionExtras(owner, child, profile, warnings, depth + 1);
        }
    }

    private static (DecisionProfile? Profile, DecisionTestSuite Suite, string? Error) ReadDraft(JsonObject args)
    {
        if (args["profile"] is not JsonObject profileNode)
        {
            return (null, new DecisionTestSuite(), "profile is required");
        }

        try
        {
            var profile = JsonSerializer.Deserialize<DecisionProfile>(profileNode.ToJsonString(), JsonOptions);
            if (profile is null)
            {
                return (null, new DecisionTestSuite(), "Invalid profile object");
            }

            var suite = args["testSuite"] is JsonObject suiteNode
                ? JsonSerializer.Deserialize<DecisionTestSuite>(suiteNode.ToJsonString(), JsonOptions) ?? new DecisionTestSuite()
                : new DecisionTestSuite();
            suite.ProfileId = profile.Id;
            return (profile, suite, null);
        }
        catch (JsonException ex)
        {
            return (null, new DecisionTestSuite(), ex.Message);
        }
    }

    private async Task<string> HandleTestDraftAsync(JsonNode? id, JsonObject args, CancellationToken cancellationToken)
    {
        var (profile, suite, error) = ReadDraft(args);
        if (profile is null)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error }), isError: true);
        }

        var key = args["profileKey"]?.GetValue<string>();
        var mode = args["mode"]?.GetValue<string>() ?? "mock";
        try
        {
            var result = await _executionService.RunTestSuiteForDraftAsync(
                string.IsNullOrWhiteSpace(key) ? profile.Id : key, profile, suite, mode, null, cancellationToken);
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { warnings = ValidateProfile(profile, suite), result }, JsonOptions), isError: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }), isError: true);
        }
    }

    // The proposal itself travels in the tool call arguments; the chat host reads it from the agent's event stream.
    // Here we only validate it and report the mock test result back to the model.
    private async Task<string> HandleProposeProfileAsync(JsonNode? id, JsonObject args, CancellationToken cancellationToken)
    {
        var (profile, suite, error) = ReadDraft(args);
        var key = args["profileKey"]?.GetValue<string>();
        if (profile is null || string.IsNullOrWhiteSpace(key))
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = error ?? "profileKey is required" }), isError: true);
        }

        var warnings = ValidateProfile(profile, suite);
        object? tests = null;
        if (suite.Cases.Count > 0)
        {
            try
            {
                var r = await _executionService.RunTestSuiteForDraftAsync(key, profile, suite, "mock", null, cancellationToken);
                tests = new { passed = r.Passed, warned = r.Warned, failed = r.Failed, errors = r.Errors, total = r.Cases.Count };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add("Mock tests could not run: " + ex.Message);
            }
        }

        return BuildToolTextSuccess(id, JsonSerializer.Serialize(new
        {
            proposed = true,
            profileKey = key,
            exists = _store.ResolveProfileKey(key) is not null,
            warnings,
            mockTests = tests,
            note = "Shown to the user as a proposal. Nothing is saved until the user applies and saves it in the GUI."
        }, JsonOptions), isError: false);
    }

    private string HandleProposePipeline(JsonNode? id, JsonObject args)
    {
        var key = (args["pipelineKey"] ?? args["id"])?.GetValue<string>()?.Trim().Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(key) || args["pipeline"] is not JsonObject node)
        {
            return BuildToolTextSuccess(id, "{\"error\":\"pipelineKey and pipeline are required\"}", isError: true);
        }

        try
        {
            var pipeline = JsonSerializer.Deserialize<PipelineDefinition>(node.ToJsonString(), JsonOptions);
            if (pipeline is null)
            {
                return BuildToolTextSuccess(id, "{\"error\":\"Invalid pipeline object\"}", isError: true);
            }

            if (string.IsNullOrWhiteSpace(pipeline.Id))
            {
                pipeline.Id = key.Split('/').Last();
            }

            var warnings = _pipelineService.ValidatePipeline(pipeline);
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new
            {
                proposed = true,
                pipelineKey = key,
                exists = _pipelineStore.GetPipeline(key) is not null,
                warnings,
                note = "Shown to the user as a proposal. Nothing is saved until the user applies and saves it in the Pipeline GUI."
            }, JsonOptions), isError: false);
        }
        catch (Exception ex)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }), isError: true);
        }
    }

    private string HandleProposeTryInput(JsonNode? id, JsonObject args)
    {
        var contextText = args["contextText"]?.GetValue<string>();
        if (contextText is null)
        {
            return BuildToolTextSuccess(id, "{\"error\":\"contextText is required\"}", isError: true);
        }

        var contextKind = (args["contextKind"]?.GetValue<string>() ?? "text").Trim().ToLowerInvariant();
        if (contextKind is not ("text" or "json"))
        {
            return BuildToolTextSuccess(id, "{\"error\":\"contextKind must be 'text' or 'json'\"}", isError: true);
        }

        var warnings = new List<string>();
        if (contextKind == "json")
        {
            try { JsonDocument.Parse(contextText); }
            catch (JsonException ex) { warnings.Add("contextText is not valid JSON: " + ex.Message); }
        }

        var profileKey = args["profileKey"]?.GetValue<string>()?.Trim().Replace('\\', '/').Trim('/');
        if (!string.IsNullOrWhiteSpace(profileKey) && _store.ResolveProfileKey(profileKey) is null)
        {
            warnings.Add($"Profile '{profileKey}' was not found on disk (may be an unsaved draft).");
        }

        return BuildToolTextSuccess(id, JsonSerializer.Serialize(new
        {
            proposed = true,
            profileKey,
            contextKind,
            length = contextText.Length,
            warnings,
            note = "Shown to the user as a proposal. Nothing is applied until the user clicks Apply in the GUI."
        }, JsonOptions), isError: false);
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
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(result, JsonOptions), isError: false);
        }
        catch (FileNotFoundException ex)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }), isError: true);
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
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = $"Decision profile not found: {profileId}" }), isError: true);
        }

        try
        {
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
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(result, JsonOptions), isError: false);
        }
        catch (Exception ex)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }), isError: true);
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

    private string HandleListPipelines(JsonNode? id)
    {
        var payload = _pipelineStore.ListAllPipelines().Select(d => new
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
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }), isError: true);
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
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }), isError: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }), isError: true);
        }
    }

    private string HandleGetPipeline(JsonNode? id, JsonObject args)
    {
        var key = (args["pipelineKey"] ?? args["id"])?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(key))
        {
            return BuildToolTextSuccess(id, "{\"error\":\"pipelineKey is required\"}", isError: true);
        }

        var doc = _pipelineStore.GetPipeline(key);
        if (doc is null)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = $"Pipeline not found: {key}" }), isError: true);
        }

        return BuildToolTextSuccess(id, JsonSerializer.Serialize(doc, JsonOptions), isError: false);
    }

    private string HandleSavePipeline(JsonNode? id, JsonObject args)
    {
        var key = (args["pipelineKey"] ?? args["id"])?.GetValue<string>();
        var node = args["pipeline"];
        if (string.IsNullOrWhiteSpace(key) || node is null)
        {
            return BuildToolTextSuccess(id, "{\"error\":\"pipelineKey and pipeline are required\"}", isError: true);
        }

        try
        {
            var pipeline = JsonSerializer.Deserialize<PipelineDefinition>(node.ToJsonString(), JsonOptions);
            if (pipeline is null)
            {
                return BuildToolTextSuccess(id, "{\"error\":\"Invalid pipeline object\"}", isError: true);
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
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }), isError: true);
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
            var result = await _pipelineService.ExecutePipelineAsync(
                new PipelineRunRequest
                {
                    PipelineKey = key,
                    DryRun = args["dryRun"]?.GetValue<bool>() ?? false,
                    Mode = args["mode"]?.GetValue<string>() ?? _defaultMode,
                    AutoRunPostActions = !(args["dryRun"]?.GetValue<bool>() ?? false),
                    AllowAutoScripts = args["allowScripts"]?.GetValue<bool>() ?? false
                },
                cancellationToken);

            var hasErr = !string.IsNullOrEmpty(result.ErrorMessage);
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(result, JsonOptions), isError: hasErr);
        }
        catch (Exception ex)
        {
            return BuildToolTextSuccess(id, JsonSerializer.Serialize(new { error = ex.Message }), isError: true);
        }
    }

    private string HandleListPipelineRuns(JsonNode? id, JsonObject args)
    {
        var key = args["pipelineKey"]?.GetValue<string>();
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
