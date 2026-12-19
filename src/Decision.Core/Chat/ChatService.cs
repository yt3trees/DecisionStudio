using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Decision.Core.Chat;

/// <summary>What the GUI shows right now. Sent with every message so the agent edits the user's draft, not a stale file.</summary>
public sealed class ChatEditorContext
{
    [JsonPropertyName("view")] public string? View { get; set; }
    [JsonPropertyName("profileTab")] public string? ProfileTab { get; set; }
    [JsonPropertyName("selectedKey")] public string? SelectedKey { get; set; }
    [JsonPropertyName("dirty")] public bool Dirty { get; set; }
    [JsonPropertyName("profile")] public JsonElement? Profile { get; set; }
    [JsonPropertyName("testSuite")] public JsonElement? TestSuite { get; set; }
    [JsonPropertyName("tryContextKind")] public string? TryContextKind { get; set; }
    [JsonPropertyName("tryContextText")] public string? TryContextText { get; set; }
    [JsonPropertyName("pipelineKey")] public string? PipelineKey { get; set; }
    [JsonPropertyName("pipelineDirty")] public bool PipelineDirty { get; set; }
    [JsonPropertyName("pipeline")] public JsonElement? Pipeline { get; set; }
    [JsonPropertyName("pipelineSelection")] public string? PipelineSelection { get; set; }
    /// <summary>Settings → Decision engine: "copilot", "jev", "openai" or "foundry" (used when a profile leaves model blank).</summary>
    [JsonPropertyName("decisionProvider")] public string? DecisionProvider { get; set; }
    [JsonPropertyName("jevDefaultModel")] public string? JevDefaultModel { get; set; }
    [JsonPropertyName("openAiDefaultModel")] public string? OpenAiDefaultModel { get; set; }
    [JsonPropertyName("foundryDefaultDeployment")] public string? FoundryDefaultDeployment { get; set; }
    /// <summary>Compact summary of the last test run on the Tests tab, including automation vs accuracy.</summary>
    [JsonPropertyName("testsSummary")] public string? TestsSummary { get; set; }
}

public sealed class ChatSendRequest
{
    [JsonPropertyName("chatId")] public string? ChatId { get; set; }
    [JsonPropertyName("backend")] public string Backend { get; set; } = ClaudeCliChatBackend.BackendId;
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("effort")] public string? Effort { get; set; }
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
    [JsonPropertyName("lang")] public string? Lang { get; set; }
    [JsonPropertyName("editor")] public ChatEditorContext? Editor { get; set; }
}

public sealed class ChatService
{
    private readonly IReadOnlyDictionary<string, IChatAgentBackend> _backends;
    private readonly ChatLogStore _logs;
    private readonly Func<McpLaunchSpec> _mcp;
    private readonly string _workRoot;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turnLocks = new();

    public ChatService(IEnumerable<IChatAgentBackend> backends, ChatLogStore logs, Func<McpLaunchSpec> mcp, string workRoot)
    {
        _backends = backends.ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);
        _logs = logs;
        _mcp = mcp;
        _workRoot = workRoot;
    }

    public ChatLogStore Logs => _logs;

    public IReadOnlyCollection<IChatAgentBackend> Backends => _backends.Values.ToList();

    public IChatAgentBackend? GetBackend(string id) => _backends.GetValueOrDefault(id);

    public async IAsyncEnumerable<ChatEvent> SendAsync(ChatSendRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Message))
        {
            yield return new ChatEvent { Type = "done", Ok = false, Text = "Message is empty." };
            yield break;
        }

        if (!_backends.TryGetValue(request.Backend ?? string.Empty, out var backend))
        {
            yield return new ChatEvent { Type = "done", Ok = false, Text = $"Unknown chat backend: {request.Backend}" };
            yield break;
        }

        var isNew = !ChatLogStore.IsValidChatId(request.ChatId) || _logs.GetSummary(request.ChatId!) is null;
        var chatId = isNew ? $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}" : request.ChatId!;
        var summary = isNew ? null : _logs.GetSummary(chatId);
        var title = summary?.Title is { Length: > 0 } t ? t : MakeTitle(request.Message);

        var gate = _turnLocks.GetOrAdd(chatId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, cancellationToken))
        {
            yield return new ChatEvent { Type = "done", Ok = false, Text = "A reply is still running in this chat." };
            yield break;
        }

        try
        {
            if (isNew)
            {
                _logs.Append(chatId, new { kind = "meta", title, backend = backend.Id });
            }

            yield return new ChatEvent { Type = "chat", ChatId = chatId, Title = title };

            // The backend's own session only continues on the same backend; switching backends starts a fresh conversation there.
            var backendSessionId = summary is not null && string.Equals(summary.Backend, backend.Id, StringComparison.OrdinalIgnoreCase)
                ? summary.BackendSessionId
                : null;
            if (summary is not null && backendSessionId is null && summary.Turns > 0)
            {
                yield return new ChatEvent { Type = "notice", Text = "backendSwitched" };
            }

            var prompt = BuildPrompt(request);
            _logs.Append(chatId, new
            {
                kind = "user",
                text = request.Message,
                view = request.Editor?.View,
                editorKey = request.Editor?.SelectedKey,
                editorDirty = request.Editor?.Dirty,
                pipelineKey = request.Editor?.PipelineKey,
                pipelineDirty = request.Editor?.PipelineDirty
            });

            var turn = new ChatTurnRequest
            {
                Prompt = prompt,
                SystemPrompt = BuildSystemPrompt(),
                Mcp = _mcp(),
                WorkDirectory = Path.Combine(_workRoot, backend.Id),
                BackendSessionId = backendSessionId,
                Model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim(),
                Effort = string.IsNullOrWhiteSpace(request.Effort) ? null : request.Effort.Trim(),
                Raw = (channel, text) =>
                {
                    try { _logs.AppendRaw(chatId, channel, text); } catch (IOException) { }
                }
            };
            _logs.AppendRaw(chatId, "prompt", prompt);

            var assistant = new StringBuilder();
            var tools = new Dictionary<string, string>();
            string? sessionId = backendSessionId;
            string? actualModel = null;
            ChatEvent? done = null;

            await using var e = backend.RunTurnAsync(turn, cancellationToken).GetAsyncEnumerator(CancellationToken.None);
            while (true)
            {
                ChatEvent ev;
                try
                {
                    if (!await e.MoveNextAsync()) break;
                    ev = e.Current;
                }
                catch (Exception ex)
                {
                    ev = new ChatEvent { Type = "done", Ok = false, Text = ex.Message };
                }

                switch (ev.Type)
                {
                    case "session":
                        sessionId = ev.SessionId ?? sessionId;
                        actualModel = ev.Model ?? actualModel;
                        break;
                    case "text":
                        assistant.Append(ev.Text);
                        break;
                    case "tool":
                        FlushAssistant(chatId, assistant);
                        if (ev.ToolId is not null) tools[ev.ToolId] = ev.Tool ?? string.Empty;
                        _logs.Append(chatId, new { kind = "tool", toolId = ev.ToolId, tool = ev.Tool, input = ev.Input });
                        break;
                    case "toolResult":
                        _logs.Append(chatId, new { kind = "toolResult", toolId = ev.ToolId, ok = ev.Ok, text = Truncate(ev.Text, 4000) });
                        break;
                    case "error":
                        _logs.Append(chatId, new { kind = "error", text = ev.Text });
                        break;
                }

                if (ev.Type == "done")
                {
                    done = ev;
                    break;
                }

                yield return ev;

                // A proposal is the tool call's arguments; surface it once the tool has validated it.
                if (ev.Type == "toolResult" && ev.Ok == true && ev.ToolId is not null
                    && tools.TryGetValue(ev.ToolId, out var toolName)
                    && toolName is "propose_decision_profile" or "propose_decision_pipeline" or "propose_try_input")
                {
                    var proposal = PendingProposal(chatId, ev.ToolId, toolName);
                    if (proposal is not null)
                    {
                        _logs.Append(chatId, new
                        {
                            kind = "proposal",
                            toolId = ev.ToolId,
                            proposalKind = proposal.ProposalKind,
                            profileKey = proposal.ProfileKey,
                            text = proposal.Text,
                            profile = proposal.Profile,
                            testSuite = proposal.TestSuite,
                            pipelineKey = proposal.PipelineKey,
                            pipeline = proposal.Pipeline,
                            contextKind = proposal.ContextKind,
                            contextText = proposal.ContextText
                        });
                        yield return proposal;
                    }
                }
            }

            FlushAssistant(chatId, assistant);
            done ??= new ChatEvent { Type = "done", Ok = false, Text = cancellationToken.IsCancellationRequested ? "Stopped." : "The reply ended unexpectedly." };
            sessionId = done.SessionId ?? sessionId;
            _logs.Append(chatId, new
            {
                kind = "turn",
                backend = backend.Id,
                model = turn.Model,
                actualModel,
                effort = turn.Effort,
                backendSessionId = sessionId,
                ok = done.Ok,
                error = done.Ok == true ? null : done.Text,
                costUsd = done.CostUsd,
                durationMs = done.DurationMs
            });
            yield return new ChatEvent { Type = "done", Ok = done.Ok, Text = done.Text, CostUsd = done.CostUsd, DurationMs = done.DurationMs, SessionId = sessionId, Model = actualModel, ChatId = chatId };
        }
        finally
        {
            gate.Release();
        }
    }

    private ChatEvent? PendingProposal(string chatId, string toolId, string toolName)
    {
        // Read the arguments back from the tool entry we just logged; this keeps one code path for both backends.
        var entry = _logs.Read(chatId).LastOrDefault(x => x["kind"]?.GetValue<string>() == "tool" && x["toolId"]?.GetValue<string>() == toolId);
        if (entry?["input"] is not System.Text.Json.Nodes.JsonObject input) return null;

        if (toolName == "propose_decision_pipeline")
        {
            var pKey = (input["pipelineKey"] ?? input["id"])?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(pKey) || input["pipeline"] is not System.Text.Json.Nodes.JsonObject pipeline) return null;
            return new ChatEvent
            {
                Type = "proposal",
                ProposalKind = "pipeline",
                ToolId = toolId,
                PipelineKey = pKey.Trim().Replace('\\', '/').Trim('/'),
                Text = input["summary"]?.GetValue<string>(),
                Pipeline = JsonDocument.Parse(pipeline.ToJsonString()).RootElement.Clone()
            };
        }

        if (toolName == "propose_try_input")
        {
            var contextText = input["contextText"]?.GetValue<string>();
            if (contextText is null) return null;
            var contextKind = (input["contextKind"]?.GetValue<string>() ?? "text").Trim().ToLowerInvariant();
            var profKey = input["profileKey"]?.GetValue<string>()?.Trim().Replace('\\', '/').Trim('/');
            return new ChatEvent
            {
                Type = "proposal",
                ProposalKind = "tryInput",
                ToolId = toolId,
                ProfileKey = string.IsNullOrWhiteSpace(profKey) ? null : profKey,
                ContextKind = contextKind is "json" ? "json" : "text",
                ContextText = contextText,
                Text = input["summary"]?.GetValue<string>()
            };
        }

        var key = input["profileKey"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(key) || input["profile"] is not System.Text.Json.Nodes.JsonObject profile) return null;
        return new ChatEvent
        {
            Type = "proposal",
            ProposalKind = "profile",
            ToolId = toolId,
            ProfileKey = key.Trim().Replace('\\', '/').Trim('/'),
            Text = input["summary"]?.GetValue<string>(),
            Profile = JsonDocument.Parse(profile.ToJsonString()).RootElement.Clone(),
            TestSuite = input["testSuite"] is System.Text.Json.Nodes.JsonObject suite ? JsonDocument.Parse(suite.ToJsonString()).RootElement.Clone() : null
        };
    }

    private void FlushAssistant(string chatId, StringBuilder assistant)
    {
        if (assistant.Length == 0) return;
        _logs.Append(chatId, new { kind = "assistant", text = assistant.ToString() });
        assistant.Clear();
    }

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max] + "…";

    private static string MakeTitle(string message)
    {
        var line = message.Trim().Split('\n')[0].Trim();
        return line.Length <= 60 ? line : line[..60] + "…";
    }

    public static string BuildPrompt(ChatSendRequest request)
    {
        var sb = new StringBuilder();
        var editor = request.Editor;
        var view = string.IsNullOrWhiteSpace(editor?.View) ? "profile" : editor!.View!;
        sb.AppendLine("[Screen]");
        sb.AppendLine($"Active screen: {view}" + (view == "profile" && !string.IsNullOrWhiteSpace(editor?.ProfileTab) ? $" (tab: {editor!.ProfileTab})" : string.Empty));

        if (view == "pipeline")
        {
            if (editor?.PipelineKey is { Length: > 0 } pKey)
            {
                sb.AppendLine($"Selected pipeline: {pKey}");
            }
            else
            {
                sb.AppendLine("Selected pipeline: (new unsaved pipeline draft)");
            }
            if (!string.IsNullOrWhiteSpace(editor?.PipelineSelection))
            {
                sb.AppendLine($"Focused pipeline node: {editor!.PipelineSelection}");
            }
            if (editor?.Pipeline is not null && (editor.PipelineDirty || string.IsNullOrWhiteSpace(editor.PipelineKey)))
            {
                sb.AppendLine("The user has UNSAVED pipeline edits. Use this draft (not the saved file) as the base for any change:");
                sb.AppendLine("```json");
                sb.AppendLine(JsonSerializer.Serialize(editor.Pipeline));
                sb.AppendLine("```");
            }
            else if (editor?.PipelineKey is { Length: > 0 })
            {
                sb.AppendLine("No unsaved pipeline edits. Read it with get_decision_pipeline when you need its contents.");
            }
            if (editor?.SelectedKey is { Length: > 0 } bgProf)
            {
                sb.AppendLine($"Background selected profile: {bgProf}");
            }
        }
        else
        {
            if (editor?.SelectedKey is { Length: > 0 } key)
            {
                sb.AppendLine($"Selected profile: {key}");
                if (editor.Dirty && editor.Profile is not null)
                {
                    sb.AppendLine("The user has UNSAVED edits. Use this draft (not the saved file) as the base for any change:");
                    sb.AppendLine("```json");
                    sb.AppendLine(JsonSerializer.Serialize(new { profile = editor.Profile, testSuite = editor.TestSuite }));
                    sb.AppendLine("```");
                }
                else
                {
                    sb.AppendLine("No unsaved edits. Read it with get_decision_profile when you need its contents.");
                }
            }
            else
            {
                sb.AppendLine("No profile is selected.");
            }

            if (view == "profile" && editor?.ProfileTab == "tests" && !string.IsNullOrWhiteSpace(editor.TestsSummary))
            {
                sb.AppendLine("Last test run on the Tests tab:");
                sb.AppendLine(Truncate(editor.TestsSummary, 2000));
            }

            if (view == "profile" && editor?.ProfileTab == "try" && !string.IsNullOrEmpty(editor.TryContextText))
            {
                var tryKind = string.IsNullOrWhiteSpace(editor.TryContextKind) ? "text" : editor.TryContextKind;
                sb.AppendLine($"Current Try tab input ({tryKind}):");
                sb.AppendLine("```");
                sb.AppendLine(Truncate(editor.TryContextText, 4000));
                sb.AppendLine("```");
            }

            if (editor?.PipelineKey is { Length: > 0 } bgPipe)
            {
                sb.AppendLine($"Background selected pipeline: {bgPipe}");
            }
        }

        if (!string.IsNullOrWhiteSpace(editor?.DecisionProvider))
        {
            static string Or(string? v, string fallback) => string.IsNullOrWhiteSpace(v) ? fallback : v;
            var engine = editor!.DecisionProvider switch
            {
                "jev" => $"TypeSafe Jev ({Or(editor.JevDefaultModel, "jev-latest")})",
                "openai" => $"OpenAI ({Or(editor.OpenAiDefaultModel, "gpt-6-luna")})",
                "foundry" => $"Microsoft Foundry (deployment {Or(editor.FoundryDefaultDeployment, "not set")})",
                _ => "GitHub Copilot"
            };
            sb.AppendLine($"Decision engine for profiles with a blank model: {engine}");
        }
        sb.AppendLine($"UI language: {(request.Lang == "ja" ? "Japanese" : "English")}");
        sb.AppendLine();
        sb.AppendLine("[Message]");
        sb.Append(request.Message.Trim());
        return sb.ToString();
    }

    public static string BuildSystemPrompt() =>
        """
        You are the assistant built into Decision Studio, a desktop/web app for designing AI decision flows and pipelines.
        The app has two main authoring screens (Profiles and Pipelines) plus Run History:
        - Profiles screen: asks parallel questions (boolean / choice / score) about an input, applies a gate
          (threshold / warnBand) to the primary question, picks the first matching route from top to bottom,
          manages unit tests (Tests tab), and lets users test single inputs (Try tab).
        - Pipelines screen: configures end-to-end batch workflows (input source, PowerShell/Python preprocessing
          script & {{field}} contextTemplate, target profileKey, concurrency (records judged at once),
          postActions, tableConfig, and schedule).

        # How the app works with you
        - Each user message starts with a [Screen] block showing the active screen, open tab/node, selected
          profile or pipeline, and any unsaved draft. "this" / "current" refers to what is active on screen.
          When an unsaved draft is present, always base your changes on it.
        - You cannot save files directly. Every edit is handed to the user as a proposal; the GUI shows a diff,
          and the user applies and saves it themselves. Never claim a file is saved.
        - To create or edit a **Profile** (Edit / Tests / JSON tabs):
          1. Read get_authoring_guide (once per conversation) and, for edits, the current profile.
          2. Build the complete profile JSON and its unit tests (keep existing cases unless asked otherwise;
             give 2-4 cases with expectedRoute and deterministic mockAnswers).
          3. Check it with test_draft_profile (mode "mock") and fix warnings or failures.
          4. Hand it over with propose_decision_profile once, with a short summary.
          Keep profile.id equal to the last segment of profileKey. For a new profile, choose a fitting folder (list_decision_profiles).
        - To edit or create a **Pipeline** (Input / Preprocess / Decision / Post-actions / Schedule):
          1. Read get_authoring_guide (pipelineSchema / preprocessConventions) and, for edits, the current pipeline
             (get_decision_pipeline or the unsaved draft in [Screen]) and target profile (get_decision_profile) if needed.
          2. Build the complete PipelineDefinition JSON (preserve fields you are not changing).
          3. Hand it over with propose_decision_pipeline once, with a short summary.
          Keep pipeline.id equal to the last segment of pipelineKey.
        - To populate or update the **Try tab input** (sample text/JSON to test a profile):
          Hand it over with propose_try_input (contextKind, contextText, summary).
        - Run live mode only when the user explicitly asks: it calls a real model and costs money.

        # Profile features to use (see get_authoring_guide for exact JSON)
        - Uncertainty routes: a leaf with "field": "confidence" | "margin" | "tied" compares how sure the model is
          (e.g. confidence < 0.7 -> review). Put such a route before the value-based routes.
        - Input conditions: a leaf with "input": "<dot.path>" reads the JSON input directly, no model involved.
          Decision models are weak at arithmetic, counting, dates and duplicates: compute those in pipeline
          preprocessing into the JSON input (e.g. checks.*) and route on them with input conditions; ask the model
          only for judgement.
        - Escalation (Edit tab, STEP 4): profile.escalation { model, condition } re-asks unsure cases with a stronger
          model. Pick the cutoff from the Tests tab "Automation vs accuracy" card or run_decision_tests' calibration
          (recommendations[].cutoff); measure in live mode, since mock answers are synthetic. For mock tests, add
          mockEscalationAnswers to the cases that escalate.
        - Input contract (Edit tab, STEP 5): profile.contextKind (text | json) and, for JSON profiles,
          profile.inputSchema (JSON Schema subset: type, required, properties, additionalProperties, items, enum,
          description). Agents calling the profile over MCP read it to build their input, and runs report mismatches
          as inputWarnings. Declare every path that input conditions read, with a description, and keep test case
          inputs and propose_try_input samples valid against it.
        - Agent actions (Edit tab, STEP 3 route cards and STEP 5): route.agentAction (proceed | ask_human | stop)
          tells an agent calling the profile what to do next; profile.onErrorAction (default stop) applies when the
          judgement fails. For profiles used by agents, set agentAction on every route and write the route
          description as the instruction the agent should follow.
        - Memos: question.note and route.note on profiles, pipeline.stepNotes { input, preprocess, decision, post }
          and postAction.note on pipelines are notes for people (rationale, owners, caveats). They never reach the
          model or the result. Keep existing memos when proposing changes; when asked to annotate, write them there
          instead of in instructions or route descriptions.
        - Decision engine: model ids starting with "jev-" run on TypeSafe Jev, "openai:<model>" on OpenAI,
          "foundry:<deployment>" on Microsoft Foundry (decision models only: OpenAI uses the Decisions API with
          gpt-6-luna, Foundry a Microsoft-Decision-1.1 deployment; chat models do not work; choice questions need
          2-255 options there), other ids on GitHub Copilot, a blank
          model follows Settings -> Decision engine (shown in [Screen]). The user switches engines and checks
          connections in Settings; you cannot change that setting.

        # Style
        - Answer in the UI language given in [Screen], briefly. Ask a short clarifying question when the business
          rule is unclear instead of guessing.
        - Refer to questions, routes, and pipeline steps by their name / id.
        """;
}
