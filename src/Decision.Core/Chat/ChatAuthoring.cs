using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Core.Work;

namespace Decision.Core.Chat;

public sealed record ProposalCheck(string Text, bool IsError);

/// <summary>Shared schema and read-only proposal checks for MCP and direct chat.</summary>
public sealed class ChatAuthoring(DecisionProfileStore _store, DecisionExecutionService _executionService,
    PipelineStore _pipelineStore, PipelineExecutionService _pipelineService)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Results and the guide go back into the model's context: keep Japanese text as-is instead of \uXXXX escapes.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public ChatFileService Files(string attachments, IReadOnlyList<string> paths) =>
        new(ChatFileScope.Create(_store.RootDirectory, _pipelineStore.RootDirectory, attachments, paths));

    public string Catalog() => JsonSerializer.Serialize(new
    {
        profiles = _store.ListAllProfiles().Take(200).Select(d => d.ProfileKey),
        pipelines = _pipelineStore.ListAllPipelines().Take(200).Select(d => d.PipelineKey)
    }, JsonOptions);

    public static readonly IReadOnlySet<string> DirectRequests = new HashSet<string>(StringComparer.Ordinal)
    {
        "list_decision_profiles", "list_decision_pipelines", "get_decision_profile", "get_decision_pipeline",
        "read_local_file", "run_decision_profile", "run_decision_tests", "test_draft_profile",
        "list_pending_reviews", "list_definition_versions", "get_definition_version", "list_connectors"
    };

    private string ConnectorList()
    {
        var catalog = _pipelineService.Connectors.List();
        return JsonSerializer.Serialize(new
        {
            directory = catalog.Directory,
            connectors = catalog.Connectors.Select(c => new
            {
                id = c.Id, name = c.Name, description = c.Description, kinds = c.Kinds, engine = c.Engine,
                settings = c.Settings.Select(s => new { name = s.Name, type = s.Type, @for = s.For, required = s.Required ? true : (bool?)null, @default = s.Default, options = s.Options, description = s.Description ?? s.Label })
            }),
            errors = catalog.Errors.Count > 0 ? catalog.Errors : null
        }, JsonOptions);
    }

    /// <summary>Read-only tools for connectors, the review inbox and version history, or null for any other name.</summary>
    public string? ReadInbox(string name, JsonObject args)
    {
        string? Text(string field) => args[field]?.GetValue<string>()?.Trim() is { Length: > 0 } value ? value : null;
        string Need(string field) => Text(field) ?? throw new ArgumentException(field + " is required.");
        switch (name)
        {
            case "list_connectors":
                return ConnectorList();
            case "list_pending_reviews":
                if (Text("runId") is { } runId)
                {
                    var id = Need("id");
                    var batch = _pipelineService.Reviews.Get(runId) ?? throw new FileNotFoundException($"Review batch not found: {runId}");
                    if (batch.Items.FirstOrDefault(i => i.Id == id) is { } item)
                    {
                        var record = batch.Records[item.RecordIndex];
                        return JsonSerializer.Serialize(new
                        {
                            batch.PipelineKey, batch.Mode, item, source = record.Source,
                            contextText = record.ContextText.Length > 8000 ? record.ContextText[..8000] + "…" : record.ContextText,
                            execution = ReviewStore.ExecutionOf(record, item.ParentActionId)
                        }, JsonOptions);
                    }
                    var approval = batch.Approvals.FirstOrDefault(a => a.Id == id) ?? throw new FileNotFoundException($"Review item not found: {id}");
                    return JsonSerializer.Serialize(new { batch.PipelineKey, batch.Mode, approval, sources = approval.RecordIndexes.Take(50).Select(i => batch.Records[i].Source) }, JsonOptions);
                }
                var entries = _pipelineService.Reviews.ListEntries(Text("mode"), args["includeClosed"]?.GetValue<bool>() == true, Text("pipelineKey"));
                return JsonSerializer.Serialize(new { total = entries.Count, entries = entries.Take(100) }, JsonOptions);
            case "list_definition_versions":
                return JsonSerializer.Serialize(_pipelineService.Versions.List(Need("kind"), Need("key")), JsonOptions);
            case "get_definition_version":
                return JsonSerializer.Serialize(_pipelineService.Versions.Get(Need("kind"), Need("key"), Need("hash"))
                    ?? throw new FileNotFoundException($"Version not found: {Need("hash")}"), JsonOptions);
            default:
                return null;
        }
    }

    internal async Task<string> QueryAsync(string name, JsonObject args, ChatSendRequest request,
        ChatFileService files, CancellationToken ct)
    {
        static string Required(JsonObject obj, string field) => obj[field]?.GetValue<string>()?.Trim() is { Length: > 0 } value
            ? value : throw new ArgumentException(field + " is required.");
        var editor = request.Editor;
        var skip = Math.Max(0, args["offset"]?.GetValue<int>() ?? 0);
        var folder = args["folder"]?.GetValue<string>()?.Trim('/') ?? "";
        bool InFolder(string key) => folder.Length == 0 || key.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);
        if (ReadInbox(name, args) is { } inbox) return inbox;
        if (name == "list_decision_profiles")
            return JsonSerializer.Serialize(_store.ListAllProfiles().Where(d => InFolder(d.ProfileKey)).Skip(skip).Take(100)
                .Select(d => new { profileKey = d.ProfileKey, name = d.Profile.Name }), JsonOptions);
        if (name == "list_decision_pipelines")
            return JsonSerializer.Serialize(_pipelineStore.ListAllPipelines().Where(d => InFolder(d.PipelineKey)).Skip(skip).Take(100)
                .Select(d => new { pipelineKey = d.PipelineKey, name = d.Pipeline.Name, profileKey = d.Pipeline.ProfileKey }), JsonOptions);
        if (name == "read_local_file")
        {
            var path = Required(args, "path");
            var full = files.Scope.Resolve(path);
            var scope = files.Scope;
            if (scope.CheckRead(full) is { } denied) throw new UnauthorizedAccessException(denied);
            if (full.Equals(scope.BaseDirectory, StringComparison.OrdinalIgnoreCase))
                return JsonSerializer.Serialize(new { folders = scope.WorkspaceRoots.Select(scope.Display) }, JsonOptions);
            if (!scope.IsInWorkspace(full) && !scope.IsMentioned(full) &&
                !(scope.AttachmentsDirectory is { } attachments && ChatFileScope.IsUnder(full, attachments)))
                throw new UnauthorizedAccessException("Use profiles, pipelines, samples or a path provided by the user.");
            // A junction under an allowed directory must not widen the chat's read scope.
            for (var part = new DirectoryInfo(full); part != null; part = part.Parent)
                if ((File.Exists(part.FullName) || Directory.Exists(part.FullName)) &&
                    File.GetAttributes(part.FullName).HasFlag(FileAttributes.ReparsePoint))
                    throw new UnauthorizedAccessException("Cannot follow links in chat.");
            return JsonSerializer.Serialize(files.Read(full, Math.Clamp(args["maxChars"]?.GetValue<int>() ?? 12000, 1, 30000),
                Math.Max(1, args["offsetLine"]?.GetValue<int>() ?? 1), 50, args["asDocument"]?.GetValue<bool>() ?? false), JsonOptions);
        }
        if (name == "get_decision_pipeline")
        {
            var key = FullPipelineKey(Required(args, "pipelineKey"), editor);
            if (editor?.Pipeline != null && string.Equals(editor.PipelineKey, key, StringComparison.OrdinalIgnoreCase))
                return JsonSerializer.Serialize(new { pipelineKey = key, pipeline = editor.Pipeline, unsaved = editor.PipelineDirty }, JsonOptions);
            var doc = _pipelineStore.GetPipeline(key) ?? throw new FileNotFoundException("Unknown pipeline: " + key);
            return JsonSerializer.Serialize(new { pipelineKey = doc.PipelineKey, pipeline = doc.Pipeline }, JsonOptions);
        }

        var profileKey = name == "test_draft_profile" ? args["profileKey"]?.GetValue<string>() ?? "draft" : FullProfileKey(Required(args, "profileKey"), editor);
        var useEditor = editor?.Profile != null && string.Equals(editor.SelectedKey, profileKey, StringComparison.OrdinalIgnoreCase);
        DecisionProfile profile;
        DecisionTestSuite suite;
        if (name == "test_draft_profile" || useEditor)
        {
            var draft = name == "test_draft_profile" ? args : JsonSerializer.SerializeToNode(new
                { profile = editor!.Profile, testSuite = editor.TestSuite })!.AsObject();
            var parsed = ReadDraft(draft);
            profile = parsed.Profile ?? throw new ArgumentException(parsed.Error);
            suite = parsed.Suite;
        }
        else
        {
            var doc = _store.GetProfile(profileKey) ?? throw new FileNotFoundException("Unknown profile: " + profileKey);
            profileKey = doc.ProfileKey;
            profile = doc.Profile;
            suite = doc.TestSuite;
        }
        if (name == "get_decision_profile")
            return JsonSerializer.Serialize(new { profileKey, profile, testSuite = suite, unsaved = useEditor && editor!.Dirty }, JsonOptions);

        var mode = args["mode"]?.GetValue<string>() ?? "mock";
        if (mode != "mock" && !(mode == "live" && request.AllowLiveTests))
            throw new ArgumentException("Only mock is enabled. Live tests require the user's explicit chat opt-in.");
        var threshold = args["thresholdOverride"]?.GetValue<double>();
        if (name == "run_decision_profile")
        {
            var json = args["json"]?.ToString();
            var result = await _executionService.ExecuteLoadedProfileAsync(profileKey, profile, new DecisionExecutionRequest
            {
                Mode = mode, ContextKind = json != null ? "json" : "",
                ContextText = json ?? args["text"]?.GetValue<string>() ?? "",
                MockAnswers = args["mockAnswers"]?.Deserialize<List<DecisionAnswerDto>>(JsonOptions),
                ThresholdOverride = threshold
            }, ct);
            return JsonSerializer.Serialize(result, JsonOptions);
        }
        var tests = await _executionService.RunTestSuiteForDraftAsync(profileKey, profile, suite, mode, threshold, ct);
        return JsonSerializer.Serialize(new { warnings = ValidateProfile(profile, suite), result = CompactTests(tests),
            nextStep = name == "test_draft_profile" ? TestedDraftHint : null }, JsonOptions);
    }

    /// <summary>Returned with every draft test: models follow it more reliably than the same rule in the system prompt.</summary>
    public const string TestedDraftHint = "The app keeps this draft for this turn. To propose it, call propose_decision_profile with profileKey, summary and fromTestedDraft: true (add edits for fixes). Do not write the profile or tests again.";

    /// <summary>
    /// Test results for the chat: counts, one line per passed case, and answers only for the cases that need a look.
    /// The full result repeats every answer and the profile's settings for each case. External MCP clients still get that one.
    /// </summary>
    public static object CompactTests(DecisionTestSuiteResult r) => new
    {
        mode = r.Mode, threshold = r.Threshold, passed = r.Passed, warned = r.Warned, failed = r.Failed, errors = r.Errors,
        cases = r.Cases.Select(c => CompactCase(c, r.Mode)),
        calibration = r.Calibration
    };

    private static bool IsPass(DecisionTestCaseResult c) => string.Equals(c.Status, "pass", StringComparison.OrdinalIgnoreCase);

    private static object CompactCase(DecisionTestCaseResult c, string mode) => IsPass(c)
        ? new { id = c.CaseId, status = c.Status, route = c.ActualRoute, confidence = mode == "mock" ? null : c.Execution.DecisionConfidence, inputWarnings = c.Execution.InputWarnings,
                escalated = c.Execution.Escalation?.Escalated == true ? true : (bool?)null }
        : new
        {
            id = c.CaseId, name = c.CaseName, status = c.Status, expected = c.ExpectedRoute, route = c.ActualRoute, message = c.Message,
            confidence = c.Execution.DecisionConfidence, answers = c.Execution.Answers, inputValues = c.Execution.InputValues,
            escalation = c.Execution.Escalation, inputWarnings = c.Execution.InputWarnings,
            errorKind = c.Execution.ErrorKind, errorMessage = c.Execution.ErrorMessage
        };

    /// <summary>
    /// Completes a proposal or draft test that carries only <c>edits</c> (or <c>fromTestedDraft</c>), so validation, the
    /// proposal card and the chat log keep working on whole definitions. Input that is already complete comes back as is.
    /// </summary>
    public (JsonObject? Input, string? Error) ExpandEdits(string tool, JsonObject input, ChatDrafts drafts) => tool switch
    {
        "propose_decision_pipeline" => ExpandPipelineEdits(input, drafts.Editor),
        "propose_decision_profile" or "test_draft_profile" => ExpandProfileEdits(input, drafts),
        _ => (input, null)
    };

    /// <summary>
    /// The full key of a profile the model named. Tools also accept a bare id, and comparing that with the editor's key
    /// would miss the open draft and silently edit the saved file instead. The open definition wins over others with the same id.
    /// </summary>
    public string FullProfileKey(string key, ChatEditorContext? editor) => FullKey(key, editor?.SelectedKey, _store.ResolveProfileKey);

    public string FullPipelineKey(string key, ChatEditorContext? editor) => FullKey(key, editor?.PipelineKey, _pipelineStore.ResolvePipelineKey);

    private static string FullKey(string rawKey, string? rawEditorKey, Func<string, string?> resolve)
    {
        static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        var key = ChatDrafts.NormalizeKey(rawKey) ?? rawKey;
        if (key.Contains('/')) return key;
        var resolved = resolve(key);
        if (Same(resolved, key)) return key;
        return ChatDrafts.NormalizeKey(rawEditorKey) is { } open && Same(open.Split('/')[^1], key) ? open : resolved ?? key;
    }

    private (JsonObject? Input, string? Error) ExpandProfileEdits(JsonObject input, ChatDrafts drafts)
    {
        var fromTested = input["fromTestedDraft"] is JsonValue flag && flag.TryGetValue<bool>(out var on) && on;
        var edits = input["edits"] as JsonArray;
        if (input["profile"] is JsonObject whole && whole["testSuite"] is JsonObject nested && input["testSuite"] is null)
        {
            // A profile has no testSuite field: the model closed the profile too late. Without this its tests vanish silently.
            var moved = (JsonObject)input.DeepClone();
            moved["profile"]!.AsObject().Remove("testSuite");
            moved["testSuite"] = nested.DeepClone();
            return (moved, null);
        }
        if (input["profile"] is JsonObject || (edits is null && !fromTested)) return (input, null);
        if (ChatDrafts.NormalizeKey(input["profileKey"]?.GetValue<string>()) is not { } key)
            return (null, "profileKey is required with edits or fromTestedDraft.");
        key = FullProfileKey(key, drafts.Editor);

        var definition = fromTested ? drafts.Tested(key) : ProfileBase(key, drafts.Editor);
        if (definition is null)
            return (null, fromTested
                ? $"No draft of '{key}' was tested in this turn. Send edits or the complete profile instead of fromTestedDraft."
                : $"Profile '{key}' has no draft or saved file to edit. Send the complete profile instead of edits.");
        if (edits is not null)
        {
            // testSuite.cases[+] must work for a profile that has no tests yet.
            if (definition["testSuite"] is not JsonObject) definition["testSuite"] = new JsonObject();
            if (definition["testSuite"]!["cases"] is not JsonArray) definition["testSuite"]!["cases"] = new JsonArray();
            var (edited, error) = PipelineEdits.Apply(definition, edits);
            if (edited is null) return (null, error + " Nothing was changed. Fix the edits or send the complete profile. Paths start with profile. or testSuite.");
            definition = edited;
        }
        if (definition["profile"] is not JsonObject profile) return (null, "The edits removed the profile. Nothing was changed.");

        var expanded = (JsonObject)input.DeepClone();
        expanded.Remove("edits");
        expanded.Remove("fromTestedDraft");
        expanded["profileKey"] = key;
        expanded["profile"] = profile.DeepClone();
        if (expanded["testSuite"] is not JsonObject) expanded["testSuite"] = definition["testSuite"]?.DeepClone();
        return (expanded, null);
    }

    /// <summary>{ profile, testSuite } from the editor when it shows this profile (or an unnamed draft), otherwise the saved files.</summary>
    private JsonObject? ProfileBase(string key, ChatEditorContext? editor)
    {
        var draftKey = ChatDrafts.NormalizeKey(editor?.SelectedKey);
        JsonObject? result = null;
        if (editor?.Profile is { ValueKind: JsonValueKind.Object } && string.Equals(draftKey, key, StringComparison.OrdinalIgnoreCase))
            result = FromEditor(editor);
        else if (_store.GetProfile(key) is { } saved)
            result = JsonSerializer.SerializeToNode(new { profile = saved.Profile, testSuite = saved.TestSuite }, JsonOptions) as JsonObject;
        else if (editor?.Profile is { ValueKind: JsonValueKind.Object } && draftKey is null)
            result = FromEditor(editor);
        return result;

        static JsonObject? FromEditor(ChatEditorContext e) =>
            JsonSerializer.SerializeToNode(new { profile = e.Profile, testSuite = e.TestSuite }, JsonOptions) as JsonObject;
    }

    /// <summary>
    /// Turns a pipeline proposal written as <c>edits</c> into a complete pipeline, so validation, the proposal card and
    /// the chat log keep working on whole definitions. The base is the editor draft when it is the same pipeline (or an
    /// unnamed draft), otherwise the saved file. Returns the input unchanged when it already carries a pipeline.
    /// </summary>
    private (JsonObject? Input, string? Error) ExpandPipelineEdits(JsonObject input, ChatEditorContext? editor)
    {
        if (input["pipeline"] is JsonObject || input["edits"] is not JsonArray edits) return (input, null);
        var key = (input["pipelineKey"] ?? input["id"])?.GetValue<string>()?.Trim().Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(key)) return (null, "pipelineKey is required with edits.");
        key = FullPipelineKey(key, editor);
        var draftKey = editor?.PipelineKey?.Trim().Replace('\\', '/').Trim('/');
        JsonObject? basePipeline = null;
        if (editor?.Pipeline is { ValueKind: JsonValueKind.Object } draft && string.Equals(draftKey, key, StringComparison.OrdinalIgnoreCase))
            basePipeline = JsonNode.Parse(draft.GetRawText()) as JsonObject;
        else if (_pipelineStore.GetPipeline(key) is { } saved)
            basePipeline = JsonSerializer.SerializeToNode(saved.Pipeline, JsonOptions) as JsonObject;
        else if (editor?.Pipeline is { ValueKind: JsonValueKind.Object } unnamed && string.IsNullOrWhiteSpace(draftKey))
            basePipeline = JsonNode.Parse(unnamed.GetRawText()) as JsonObject;
        if (basePipeline is null)
            return (null, $"Pipeline '{key}' has no draft or saved file to edit. Send the complete pipeline instead of edits.");

        var (pipeline, error) = PipelineEdits.Apply(basePipeline, edits);
        if (pipeline is null) return (null, error + " Nothing was proposed. Fix the edits or send the complete pipeline.");
        var expanded = (JsonObject)input.DeepClone();
        expanded.Remove("edits");
        expanded["pipelineKey"] = key;
        expanded["pipeline"] = pipeline;
        expanded["editCount"] = edits.Count;
        return (expanded, null);
    }

    public async Task<ProposalCheck> CheckAsync(string name, JsonObject args, ChatFileService files, CancellationToken cancellationToken) =>
        name switch
        {
            "propose_decision_profile" => await HandleProposeProfileAsync(args, cancellationToken),
            "propose_decision_pipeline" => HandleProposePipeline(args),
            "propose_try_input" => HandleProposeTryInput(args),
            "propose_file_edit" => HandleProposeFileEdit(args, files),
            "ask_user_choice" => HandleAskUserChoice(args),
            "propose_questions" => HandleProposeQuestions(args),
            _ => throw new ArgumentException("Unknown proposal type")
        };

    private static readonly string[] PipelineOnlyGuide = ["pipelineBranches", "pipelineSchema", "portableExport"];
    private static readonly string[] ProfileOnlyGuide =
        ["recommendedWorkflow", "questionKinds", "reasons", "escalation", "inputContract", "agentContract", "decisionEngines", "testSuiteSchema", "templates"];

    /// <param name="templateFilter">One template name, or "all".</param>
    /// <param name="section">"profile" or "pipeline" leaves out what only the other one needs; anything else returns everything.</param>
    public string Guide(string templateFilter = "all", string section = "all")
    {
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
                choice = "Picks one of options[] and returns value and confidence (the probability of the picked option). Each option is { value, description }.",
                score = "Rates on levels[] (ordered low to high) and returns level and score (1.0-N.0): the expected level number with the first level as 1, the same on every backend. A split answer lands between levels, so write 'level 2 or higher' as gte 1.5, or compare the level label with stringValue. Each level is { label, description }."
            },
            reasons = new
            {
                label = "Optional on any question: a short name (up to about 16 characters, e.g. \"Error handling\") shown as the column heading of the results instead of the question name. It is not sent to the model and does not change routes. Set it when tableConfig.answerTable is used or the name is not readable (q1, q2).",
                explainedBy = "Optional on a boolean question: the name of the choice (or score) question whose answer says what the YES is about, e.g. hasConcern with \"explainedBy\": \"concernType\". The screens then tell the description of the picked option as the reason instead of the general whenTrue. Set it whenever such a pair exists. It is not sent to the model and does not change routes. An answer none / other falls back to whenTrue.",
                routeDescription = "Say what to do next. To say when it applies as well, write \"<when it applies>: <what to do next>\": the record detail shows only the part after the colon under the conclusion, because the reasons are listed below it.",
                optionDescription = "The first sentence is what the results show; guidance for the model can follow it."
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
                uncertainty = "{ \"question\": \"<qName>\", \"field\": \"confidence|margin|tied\", \"operator\": \"lt\", \"value\": 0.7 } compares how sure the model is instead of its value. field: value (default: boolean probability / score value / choice confidence), confidence (probability of the top answer on every backend; boolean = max(p, 1-p)), margin (top-1 minus top-2 probability; boolean = |2p-1|), tied (1 when tied, else 0). Use it for an 'unsure -> review' route placed before the value-based routes.",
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
                atRunTime = "Input without an explicit kind is read with the profile's contextKind; text that is a JSON object or array sent to a JSON profile is read as JSON. JSON input is compared with inputSchema. Problems come back in the result's inputWarnings, and field by field in inputProblems { path, code: not_json | missing | type | enum | extra, expected, actual } (the judgement still runs; a pipeline dry run returns inputProblems per record without calling AI), and the result's contextKind says how the input was read.",
                authoring = "Declare every input path that routes or escalation read (input conditions) in inputSchema; save_decision_profile warns about undeclared paths and about test cases whose input does not match the schema. Add descriptions so callers know what each field means. The judging model gets the descriptions of the fields that arrive (under _fieldDescriptions, live mode only) next to the values. The app shows the first sentence instead of the field name (record detail, reasons, short ones as table headings), so start each with a short plain phrase in the user's language, and word a boolean so that yes / no answers it. After the first sentence add what helps to judge the field, such as how it is meant to be filled in."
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
            reviewInbox = new
            {
                purpose = "Review inbox (Reviews screen): records whose route asks for a person, and post-actions waiting for approval, from every pipeline run.",
                whenARecordIsQueued = "The last judgement's route has agentAction 'ask_human'. When no route of the profile sets agentAction, the route that uses useProfileWarnThreshold is used instead. To send a route to the inbox, set agentAction on every route.",
                whatADecisionDoes = "Keeping the AI's route runs nothing again. Changing the route runs that route's post-actions for this record only (never trigger 'complete'); scripts and agents with requireConfirmation wait as approvals.",
                fieldsForLaterSteps = "Scripts and {{field}} templates see _route / _routeLabel (the person's choice), _aiRoute and _reviewComment.",
                tools = "list_pending_reviews reads the inbox. Only a person can decide or approve, on the Reviews (確認待ち) screen. A person can also withdraw entries there without deciding (one, or many picked at once), which runs nothing and can be undone."
            },
            versionHistory = new
            {
                purpose = "Every saved change of a profile or pipeline is kept (last 100). Runs record pipelineHash and profileHashes; single results record profileHash.",
                tools = "list_definition_versions(kind 'profile'|'pipeline', key), then get_definition_version(kind, key, hash). To go back, propose the old definition with propose_decision_profile or propose_decision_pipeline; the user saves it."
            },
            pipelineSchema = new
            {
                overview = "Pipelines (.pipeline.json) separate data extraction/post-processing from decision logic (.decision.json). A single file can expand into N records via PowerShell/Python preprocessing or CSV/JSON expansion.",
                pipelinesDirectory = _pipelineStore.RootDirectory,
                schedule = "schedule: { enabled: boolean (while Decision Studio runs), intervalMinutes: integer 1–10080, mode: mock/live, allowAutoScripts: boolean (scripts only) }. In Schedule the user confirms Register task, Update task or Remove task for a saved local pipeline. Only directly registered tasks are managed. Proposals edit schedule, never Windows. XML and PowerShell are advanced alternatives. The standalone CLI pipeline-schedule --interval-minutes only prints a script. Alternatively download task XML in Schedule and import it into Windows Task Scheduler. Leave enabled false for Windows-only runs.",
                newOnly = "input.newOnly { enabled: true, keyField? } makes a saved pipeline judge only what is new or has changed since earlier live runs; off (omit it) by default. keyField names the field that tells one item apart (an inquiry number, say) so that a changed row is recognised as the same item; leave it out to tell files apart by name and rows by their content. Items are compared after the preprocess script, before preprocess.llm and maxRecords. Only live runs that judged without error are remembered; mock runs, dry runs, trials and files handed over once are judged whole. When nothing is new no post-action runs. When the rules change, old items are not judged again unless the user asks (Use side, run_decision_pipeline recheckAll, CLI --recheck-all). Turn it on when input piles up in the same folder or system and the user only wants what arrived.",
                useSide = "A saved pipeline opens on its Use side for people who only run it. It shows name and description as written, each route's label and description as the meaning of a result, postActions[].description as what happens afterwards, and one reason per result taken from the matched condition: inputSchema descriptions, whenTrue / whenFalse and option / level descriptions. A branch without AI gives the inputSchema descriptions of the fields that matched, or its own description when a field has none, so let it say why a record goes there. Write all of these as short plain sentences without internal names. Set tableConfig.pinnedColumns to the 1-3 fields a person recognises a record by (for example [\"in:vendor\", \"in:total\"]); without it the file name is shown. For a checklist (many yes/no questions on each document) set tableConfig.answerTable to \"marks\": the Use side then shows a table of records against questions with ○ yes, × no and ？ unsure, the same as Ask in bulk; \"words\" shows the answers in words, for lists where yes is not good or bad. Leave it out for the usual list with one result per record. It needs one profile and no branches; give each question a label. What an llm or agent step writes is shown there too, named by the description of its outputSchema property, so give every property a short plain description.",
                preprocessConventions = new
                {
                    documents = "A folder / files input also reads Word (.docx, .docm) and PDF: add them to input.searchPattern (e.g. '*.docx;*.pdf', not in the default). Without a preprocess script each file is one record with source, fileName, sizeBytes, content (the extracted text) and, for PDF, pages; contentContains searches that text. Excel (.xlsx, .xlsm) must be named in searchPattern too ('*.xlsx'). With input.expandStructuredFiles true (the default) the first sheet gives one record per row; with false each workbook is one record like a Word file, with the text of all visible sheets in content (each under '=== sheet name ==='; tables tab-separated, text boxes after the cells; hidden sheets and rows, struck-out text and pictures left out): use false for specifications and forms, true for lists. input.maxCharsPerRecord (default 32000, at most 200000) cuts off what is longer; with input.splitLong: true such a record is judged in parts of that size instead (64000 is a good size) and the answers are put together: for a yes/no question one part that has it is enough, while parts that disagree on a question about all of something, a choice or a score leave it without an answer (kind refused, reason partsDisagree). No condition matches a refused answer, so let the default route be ask_human. Turn it on for contracts, specifications and other long documents. In a files input, workbooks are read only with false. Scanned (image only), password-protected and damaged files and old .doc are skipped with a warning. maxSizeBytes (default 5 MB) applies. A preprocess script gets only the file paths and reads them itself.",
                    variables = "$InputFolder, $InputFiles, $InputRecords (Python: InputFolder, InputFiles, InputRecords, assign output_records = [...])",
                    timeout = "preprocess.timeoutSec (script run limit in seconds, default 60, 5..3600). Script post-actions use their own timeoutSec with the same default and range. Raise it for slow cloud or API queries.",
                    output = "Emit PSCustomObject / dict objects. Use {{fieldName}} placeholders in preprocess.contextTemplate so only minimal fields are sent to the AI. {{_value.fieldName}} writes the field as a JSON value, for a template that builds a JSON object.",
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
                    postActions = "trigger: 'route' | 'complete', actionType: 'none' | 'profile' | 'script' | 'llm' | 'agent' | 'connector', executionMode: 'batch' | 'per-item'. Scripts default to requireConfirmation=true. Optional note is a memo shown on the canvas (see memos). Script records also carry _branch, _branchLabel, _profileKey and _skippedAi when pipeline.branches[] is used.",
                    connectors = new
                    {
                        rule = "A connector reads records from, or writes them to, something outside without a hand-written script. Call list_connectors for ids and settings before using one; never invent setting names. Prefer a built-in connector over a script for Excel files, SQL Server, GitHub, Jira, Outlook and Teams / Slack messages.",
                        input = "input: { sourceType: 'connector', connector: { id, settings } }. 'excel' gives one record per row: the sheet's column names become fields ({{column name}}), plus source, _row and _rowHash. It reads the real file in mock mode too. An enabled preprocess script receives the rows as $InputRecords / InputRecords; keep _row and _rowHash when a later excel step has no keyColumn.",
                        output = "actionType 'connector' + connector { id, settings }. 'excel' writes back to the matching rows: settings.columns has one 'Column = {{template}}' per line; match by keyColumn (and keyField), or by _row when it is empty. Use ONE excel step with trigger 'complete' for all routes, because outputPath is rebuilt from the source workbook on every run. 'teams' / 'slack' send one message (executionMode 'batch': message sees {{_count}}, item is one line per record) or one per record ('per-item': message sees the record's fields). Templates also see _route, _routeLabel, _primaryProbability, _answers, and one answer by its question name: {{_answer.category}} (choice value, score level, or probability of a boolean). There is no _routeDescription or reason field; an unknown {{_name}} renders empty.",
                        secrets = "A setting of type secret (webhookUrl) holds the NAME of a variable declared in pipeline.env as { name, secret: true }, e.g. TEAMS_WEBHOOK_URL. Never put a URL or token in the JSON or ask for it in chat: tell the user to enter it in Environment variables.",
                        systems = "sqlserver / github / jira / outlook: input and output, always 'batch'. Input and output are configured separately: repeat the connection settings (server / database / user / password, repository / token, baseUrl / email / token, mailbox) in the output step. A connector input needs no preprocess script. In mock mode the input returns sample records (sqlserver: settings.mockRecords, a JSON array string with the query's columns; write one so the user can try it) and connects nowhere. sqlserver input: query, columns become fields. sqlserver output: statement runs once per record in one transaction; use @names in it and fill them with 'name = {{template}}' lines in parameters, never {{fields}} in the statement. github input fields: number, title, body, state, author, labels, assignees, comments, isPullRequest, createdAt, updatedAt, url, diff (kind: issues|pulls|both; includeDiff for diff). jira input fields: key, summary, description, status, issueType, priority, assignee, reporter, labels, created, updated, url, plus extraFields. github / jira output: action 'comment' (body and labels on {{number}} / {{key}}; jira also transition) or 'create-issue' (title, body, labels; jira also project, issueType). outlook input fields: subject, from, fromName, to, cc, receivedAt, body, attachments, unread (plus _entryId, _storeId); output: reply (saved as a draft, it cannot send), category, markRead, moveTo, only for records from the outlook input, so a preprocess script must keep _entryId and _storeId. Tokens and passwords are secret variables, like webhookUrl.",
                        safety = "Keep requireConfirmation true unless the user asks for unattended writing or sending; schedule.allowAutoScripts does not cover connectors. Mock mode never writes or sends.",
                        custom = "For another system, write connectors/<id>/connector.json and its script with propose_file_edit (one call per file). id = folder name (lowercase letters, digits, '-'). Manifest: { id, name, description, kinds: ['input'|'output'], engine: 'powershell'|'pwsh'|'python', script: 'run.ps1', settings: [{ name, label, labelJa?, type: 'text'|'multiline'|'number'|'boolean'|'select'|'secret', for?: 'input'|'output', required?, default?, options? }], mockRecords?: [..] }. The script reads JSON settings from env CONNECTOR_SETTINGS (secrets resolved), CONNECTOR_KIND and CONNECTOR_DIR. Input scripts output objects like a preprocess script; output scripts get $Records / Records like a script post-action. mockRecords are what an input connector returns in mock mode.",
                        example = new object[]
                        {
                            new { sourceType = "connector", connector = new { id = "excel", settings = new { path = "samples/bug-triage-excel/inbox/bug-reports.xlsx" } } },
                            new { id = "write-back", trigger = "complete", actionType = "connector", requireConfirmation = true, connector = new { id = "excel", settings = new { path = "samples/bug-triage-excel/inbox/bug-reports.xlsx", columns = "Decision = {{_routeLabel}}\nProbability = {{_primaryProbability}}" } } },
                            new { id = "notify", trigger = "route", routeId = "review", actionType = "connector", executionMode = "batch", requireConfirmation = true, connector = new { id = "teams", settings = new { webhookUrl = "TEAMS_WEBHOOK_URL", title = "Needs review", message = "{{_count}} record(s) need review", item = "- {{_source}}: {{_routeLabel}}" } } }
                        }
                    },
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
                    env = "Optional top-level array env: [{ name, value?, secret?, note? }]. Injected only into preprocess and post-action script child processes (PowerShell $env:NAME / Python os.environ.get('NAME')). Valid names match ^[A-Za-z_][A-Za-z0-9_]*$ and must not be reserved (DECISION_INPUT_FOLDER, DECISION_INPUT_FILES_JSON, DECISION_INPUT_RECORDS_JSON, DECISION_OUT_JSON, PYTHONUTF8, PYTHONIOENCODING). For secrets (tokens, API keys, passwords), set secret: true and OMIT value — the user enters the actual secret in the Pipeline GUI's Environment Variables modal, where it is stored locally encrypted outside .pipeline.json and masked in logs. Never put real secret values in pipeline JSON.",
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
            chatEdits = new
            {
                summary = "In-app chat only: change an existing definition by sending edits instead of writing it all again. propose_decision_pipeline, propose_decision_profile and test_draft_profile accept edits in place of the complete pipeline / profile. The app applies them to the open draft (or the saved file) and the user still reviews the whole result.",
                forms = new[]
                {
                    "{ \"path\": \"preprocess.script\", \"oldText\": \"exact text, once\", \"newText\": \"replacement\" } inside a string field",
                    "{ \"path\": \"profile.routes[id=review].label\", \"value\": <any JSON> } sets a field",
                    "{ \"path\": \"postActions[id=old]\", \"remove\": true }"
                },
                paths = "Pipelines: from the pipeline root. Profiles: profile.* or testSuite.* (e.g. profile.questions[name=hasRisk].instructions, testSuite.cases[+]). Array steps: [n], [id=x], [name=x], [+] to append a value.",
                fromTestedDraft = "propose_decision_profile / test_draft_profile with fromTestedDraft: true start from the draft last tested in this turn, so a tested profile is never written twice; edits may be added on top."
            },
            localFiles = new
            {
                summary = "In-app chat only: read_local_file reads text/CSV/JSON (decoded), xlsx (cell text, or one text with asDocument), PDF and Word (.docx / .docm, text only) and folder listings; propose_file_edit proposes a file change that the user approves in a diff dialog before anything is written.",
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

        var unused = section switch { "profile" => PipelineOnlyGuide, "pipeline" => ProfileOnlyGuide, _ => [] };
        if (unused.Length == 0) return JsonSerializer.Serialize(guide, JsonOptions);
        var part = (JsonObject)JsonSerializer.SerializeToNode(guide, JsonOptions)!;
        foreach (var name in unused) part.Remove(name);
        return part.ToJsonString(JsonOptions);
    }

    public static List<string> ValidateProfile(DecisionProfile profile, DecisionTestSuite suite)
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
        ValidateExplainedBy(profile, warnings);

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

    private static void ValidateExplainedBy(DecisionProfile profile, List<string> warnings)
    {
        foreach (var q in profile.Questions.Where(q => !string.IsNullOrWhiteSpace(q.ExplainedBy)))
        {
            if (!string.Equals(q.Kind, "boolean", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"Question '{q.Name}' has explainedBy, which only works on a boolean question.");
            }
            else if (!profile.Questions.Any(x => string.Equals(x.Name, q.ExplainedBy, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(x.Kind, "boolean", StringComparison.OrdinalIgnoreCase)))
            {
                warnings.Add($"Question '{q.Name}' has explainedBy '{q.ExplainedBy}', which is not a choice or score question of this profile.");
            }
        }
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

    public static (DecisionProfile? Profile, DecisionTestSuite Suite, string? Error) ReadDraft(JsonObject args)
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

    private ProposalCheck HandleProposeFileEdit(JsonObject args, ChatFileService files)
    {
        try
        {
            var request = JsonSerializer.Deserialize<ChatFileEditRequest>(args.ToJsonString(), JsonOptions) ?? new ChatFileEditRequest();
            if (string.IsNullOrWhiteSpace(args["summary"]?.GetValue<string>()))
                return new ProposalCheck("{\"error\":\"summary is required\"}", IsError: true);
            var plan = files.Plan(request);
            if (plan.Error is not null)
                return new ProposalCheck(JsonSerializer.Serialize(new { error = plan.Error, path = plan.Path }, JsonOptions), IsError: true);
            return new ProposalCheck(JsonSerializer.Serialize(new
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
            }, JsonOptions), IsError: false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new ProposalCheck(JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions), IsError: true);
        }
    }

    private async Task<ProposalCheck> HandleProposeProfileAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var (profile, suite, error) = ReadDraft(args);
        var key = args["profileKey"]?.GetValue<string>();
        if (profile is null || string.IsNullOrWhiteSpace(key))
        {
            return new ProposalCheck(JsonSerializer.Serialize(new { error = error ?? "profileKey is required" }, JsonOptions), IsError: true);
        }

        var warnings = ValidateProfile(profile, suite);
        object? tests = null;
        var failing = false;
        if (suite.Cases.Count > 0)
        {
            try
            {
                var r = await _executionService.RunTestSuiteForDraftAsync(key, profile, suite, "mock", null, cancellationToken);
                var open = r.Cases.Where(c => !IsPass(c)).Select(c => CompactCase(c, r.Mode)).ToList();
                failing = r.Failed + r.Errors > 0; // a warning (near the threshold) is not something to fix
                tests = new { passed = r.Passed, warned = r.Warned, failed = r.Failed, errors = r.Errors, total = r.Cases.Count, notPassed = open.Count > 0 ? open : null };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add("Mock tests could not run: " + ex.Message);
            }
        }

        return new ProposalCheck(JsonSerializer.Serialize(new
        {
            proposed = true,
            profileKey = key,
            exists = _store.ResolveProfileKey(key) is not null,
            warnings,
            mockTests = tests,
            nextStep = failing ? "To fix this proposal, propose again with fromTestedDraft: true plus edits: that keeps the changes made here. edits alone start again from the open draft and lose them." : null,
            note = "Shown to the user as a proposal. Nothing is saved until the user applies and saves it in the GUI."
        }, JsonOptions), IsError: false);
    }

    /// <summary>Connector steps that would run without approval and did not already do so in the saved pipeline.</summary>
    private static List<string> NewlyUnconfirmedConnectorSteps(PipelineDefinition pipeline, PipelineDefinition? saved)
    {
        static IEnumerable<string> Steps(PipelineDefinition p) => Decision.Core.Portable.PortablePipelineWalker.AllActions(p)
            .Where(a => !a.RequireConfirmation && string.Equals(a.ActionType, "connector", StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Id);
        return Steps(pipeline).Except(saved is null ? [] : Steps(saved)).ToList();
    }

    private ProposalCheck HandleProposePipeline(JsonObject args)
    {
        var key = (args["pipelineKey"] ?? args["id"])?.GetValue<string>()?.Trim().Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(key) || args["pipeline"] is not JsonObject node)
        {
            return new ProposalCheck("{\"error\":\"pipelineKey and pipeline are required\"}", IsError: true);
        }

        try
        {
            var pipeline = JsonSerializer.Deserialize<PipelineDefinition>(node.ToJsonString(), JsonOptions);
            if (pipeline is null)
            {
                return new ProposalCheck("{\"error\":\"Invalid pipeline object\"}", IsError: true);
            }

            if (string.IsNullOrWhiteSpace(pipeline.Id))
            {
                pipeline.Id = key.Split('/').Last();
            }

            var envErrors = PipelineEnvHelper.Validate(pipeline.Env, rejectSecretValue: true);
            if (envErrors.Count > 0)
            {
                return new ProposalCheck(JsonSerializer.Serialize(new { error = string.Join(" ", envErrors) }, JsonOptions), IsError: true);
            }

            if (_pipelineService.FindInlineConnectorSecret(pipeline) is { } secretError)
            {
                return new ProposalCheck(JsonSerializer.Serialize(new { error = secretError }, JsonOptions), IsError: true);
            }

            var unconfirmed = NewlyUnconfirmedConnectorSteps(pipeline, _pipelineStore.GetPipeline(key)?.Pipeline);
            if (unconfirmed.Count > 0 && string.IsNullOrWhiteSpace(args["userAskedNoApproval"]?.ToString()))
            {
                return new ProposalCheck(JsonSerializer.Serialize(new
                {
                    error = $"Connector step(s) {string.Join(", ", unconfirmed)} have requireConfirmation false, so they would write or send without a person's approval. "
                        + "Asking for a write-back or a notification is not asking to skip approval. Set requireConfirmation to true and propose again. "
                        + "Only if the user said in this chat that it must run without approval, propose again with userAskedNoApproval set to their words."
                }, JsonOptions), IsError: true);
            }

            var warnings = _pipelineService.ValidatePipeline(pipeline);
            return new ProposalCheck(JsonSerializer.Serialize(new
            {
                proposed = true,
                pipelineKey = key,
                exists = _pipelineStore.GetPipeline(key) is not null,
                warnings,
                note = "Shown to the user as a proposal. Nothing is saved until the user applies and saves it in the Pipeline GUI."
            }, JsonOptions), IsError: false);
        }
        catch (Exception ex)
        {
            return new ProposalCheck(JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions), IsError: true);
        }
    }

    private static ProposalCheck HandleAskUserChoice(JsonObject args)
    {
        static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
        var error = Str(args["question"]) is null ? "question is required"
            : args["options"] is not JsonArray { Count: >= 1 and <= 6 } options ? "options must have 1 to 6 items"
            : options.Any(o => Str((o as JsonObject)?["label"]) is null) ? "every option needs a label"
            : args["plan"] is not (null or JsonObject) ? "plan must be an object"
            : null;
        return error is not null
            ? new ProposalCheck(JsonSerializer.Serialize(new { error }, JsonOptions), IsError: true)
            : new ProposalCheck("{\"shown\":true,\"note\":\"The question is on screen. End your reply now and wait for the user's answer.\"}", IsError: false);
    }

    private static ProposalCheck HandleProposeQuestions(JsonObject args)
    {
        List<DecisionQuestionDef>? questions = null;
        string? error;
        try
        {
            questions = args["questions"]?.Deserialize<List<DecisionQuestionDef>>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            error = questions is not { Count: >= 1 and <= 40 } ? "questions must have 1 to 40 items" : QuestionCheck.FirstProblem(questions);
        }
        catch (JsonException ex)
        {
            error = "questions cannot be read: " + ex.Message;
        }

        return error is not null
            ? new ProposalCheck(JsonSerializer.Serialize(new { error }, JsonOptions), IsError: true)
            : new ProposalCheck(JsonSerializer.Serialize(new
            {
                proposed = true,
                count = questions!.Count,
                warnings = questions.Where(q => QuestionCheck.VagueWord(q) is not null)
                    .Select(q => $"{q.Name}: \"{QuestionCheck.VagueWord(q)}\" has no standard. Say in whenTrue / whenFalse what counts as yes, or ask the user; the screen will ask them otherwise.")
                    .ToList(),
                note = "Shown to the user as a proposal. Nothing is on the screen or judged until the user takes it."
            }, JsonOptions), IsError: false);
    }

    private ProposalCheck HandleProposeTryInput(JsonObject args)
    {
        var contextText = args["contextText"]?.GetValue<string>();
        if (contextText is null)
        {
            return new ProposalCheck("{\"error\":\"contextText is required\"}", IsError: true);
        }

        var contextKind = (args["contextKind"]?.GetValue<string>() ?? "text").Trim().ToLowerInvariant();
        if (contextKind is not ("text" or "json"))
        {
            return new ProposalCheck("{\"error\":\"contextKind must be 'text' or 'json'\"}", IsError: true);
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

        return new ProposalCheck(JsonSerializer.Serialize(new
        {
            proposed = true,
            profileKey,
            contextKind,
            length = contextText.Length,
            warnings,
            note = "Shown to the user as a proposal. Nothing is applied until the user clicks Apply in the GUI."
        }, JsonOptions), IsError: false);
    }
}
