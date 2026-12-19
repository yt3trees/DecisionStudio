using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Decision.Core.Chat;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Mcp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Decision.Tests;

public sealed class ChatTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(Path.GetTempPath(), "decision-chat-tests-" + Guid.NewGuid().ToString("N"));
    private string ProfilesDir => Path.Combine(_tempDirectory, "profiles");
    private string ChatDir => Path.Combine(_tempDirectory, "chat");

    private McpServerHost CreateHost(bool chatMode)
    {
        var store = new DecisionProfileStore(ProfilesDir);
        var backend = new MockDecisionBackend();
        return new McpServerHost(store, new DecisionExecutionService(store, backend, backend), defaultMode: "mock", chatMode: chatMode);
    }

    private static async Task<JsonElement> SendAsync(McpServerHost host, object request)
    {
        var raw = await host.HandleMessageAsync(JsonSerializer.Serialize(request));
        Assert.NotNull(raw);
        return JsonDocument.Parse(raw).RootElement.Clone();
    }

    private static object Call(string name, object arguments) =>
        new { jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name, arguments } };

    private static object DraftProfile() => new
    {
        id = "chat-draft",
        name = "Chat draft",
        primaryQuestion = "isRisky",
        threshold = 0.7,
        warnBand = 0.1,
        questions = new object[] { new { kind = "boolean", name = "isRisky", instructions = "Is it risky?" } },
        routes = new object[]
        {
            new { id = "stop", label = "STOP", color = "danger", condition = new { question = "isRisky", @operator = "gte", useProfileThreshold = true } },
            new { id = "go", label = "GO", color = "success", condition = new { isDefault = true } }
        }
    };

    private static object DraftSuite() => new
    {
        profileId = "chat-draft",
        cases = new object[]
        {
            new { id = "TC-01", name = "risky", contextKind = "text", contextText = "削除します", expectedRoute = "stop",
                  mockAnswers = new object[] { new { kind = "boolean", name = "isRisky", probability = 0.9 } } },
            new { id = "TC-02", name = "safe", contextKind = "text", contextText = "読むだけ", expectedRoute = "go",
                  mockAnswers = new object[] { new { kind = "boolean", name = "isRisky", probability = 0.1 } } }
        }
    };

    [Fact]
    public async Task ChatMode_ListsOnlyChatToolsAndRejectsOthers()
    {
        var host = CreateHost(chatMode: true);
        var list = await SendAsync(host, new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        var names = list.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToHashSet();
        Assert.Equal(McpServerHost.ChatTools.ToHashSet(), names!);

        var save = await SendAsync(host, Call("save_decision_profile", new { profileKey = "x/y", profile = DraftProfile() }));
        Assert.True(save.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.False(File.Exists(Path.Combine(ProfilesDir, "x", "y.decision.json")));
    }

    [Fact]
    public async Task NormalMode_DoesNotExposeChatOnlyTools()
    {
        var host = CreateHost(chatMode: false);
        var list = await SendAsync(host, new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        var names = list.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("save_decision_profile", names);
        Assert.DoesNotContain("propose_decision_profile", names);
        var propose = await SendAsync(host, Call("propose_decision_profile", new { profileKey = "a/b", profile = DraftProfile() }));
        Assert.True(propose.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task ProposeAndTestDraft_ValidateWithoutWritingFiles()
    {
        var host = CreateHost(chatMode: true);
        var test = await SendAsync(host, Call("test_draft_profile", new { profileKey = "risk/chat-draft", profile = DraftProfile(), testSuite = DraftSuite() }));
        var testPayload = JsonDocument.Parse(test.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.Equal(2, testPayload.GetProperty("result").GetProperty("passed").GetInt32());

        var propose = await SendAsync(host, Call("propose_decision_profile", new { profileKey = "risk/chat-draft", profile = DraftProfile(), testSuite = DraftSuite(), summary = "new" }));
        var payload = JsonDocument.Parse(propose.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.True(payload.GetProperty("proposed").GetBoolean());
        Assert.False(payload.GetProperty("exists").GetBoolean());
        Assert.Equal(2, payload.GetProperty("mockTests").GetProperty("passed").GetInt32());
        Assert.False(Directory.Exists(Path.Combine(ProfilesDir, "risk")));
    }

    [Fact]
    public async Task Memos_RoundTripThroughStoresAndProposals_AndStayOutWhenEmpty()
    {
        // Profile: question.note and route.note survive save / load; an empty memo is not written.
        var profileStore = new DecisionProfileStore(ProfilesDir);
        var profile = new DecisionProfile
        {
            Id = "memo",
            Name = "Memo",
            PrimaryQuestion = "isRisky",
            Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "isRisky", Instructions = "Is it risky?", Note = "Owner: QA team" }],
            Routes =
            [
                new DecisionRouteDef { Id = "stop", Label = "STOP", Note = "Agreed in the 12/1 review", Condition = new DecisionRouteCondition { Question = "isRisky", Operator = "gte", UseProfileThreshold = true } },
                new DecisionRouteDef { Id = "go", Label = "GO", Condition = new DecisionRouteCondition { IsDefault = true } }
            ]
        };
        profileStore.SaveProfile("memo/memo", profile);
        var loaded = profileStore.GetProfile("memo/memo")!.Profile;
        Assert.Equal("Owner: QA team", loaded.Questions[0].Note);
        Assert.Equal("Agreed in the 12/1 review", loaded.Routes[0].Note);
        Assert.Null(loaded.Routes[1].Note);
        var profileJson = File.ReadAllText(Directory.GetFiles(ProfilesDir, "*.decision.json", SearchOption.AllDirectories).Single());
        Assert.Equal(2, CountOccurrences(profileJson, "\"note\""));

        // Pipeline: stepNotes and postAction.note (nested too) survive save / load.
        var pipelineStore = new PipelineStore(Path.Combine(_tempDirectory, "pipelines"));
        var pipeline = new PipelineDefinition
        {
            Id = "memo-pipe",
            Name = "Memo pipe",
            ProfileKey = "memo/memo",
            StepNotes = new PipelineStepNotes { Input = "Shared folder of the design team", Decision = "Threshold tuned on 50 samples" },
            PostActions =
            [
                new PipelinePostActionDef
                {
                    Id = "chain", ActionType = "profile", TargetProfileKey = "memo/memo", Note = "Second opinion",
                    PostActions = [new PipelinePostActionDef { Id = "csv", ActionType = "script", Note = "Writes to C:\\temp" }]
                }
            ]
        };
        pipelineStore.SavePipeline("ops/memo-pipe", pipeline);
        var loadedPipe = pipelineStore.GetPipeline("ops/memo-pipe")!.Pipeline;
        Assert.Equal("Shared folder of the design team", loadedPipe.StepNotes!.Input);
        Assert.Null(loadedPipe.StepNotes.Preprocess);
        Assert.Equal("Threshold tuned on 50 samples", loadedPipe.StepNotes.Decision);
        Assert.Equal("Second opinion", loadedPipe.PostActions[0].Note);
        Assert.Equal("Writes to C:\\temp", loadedPipe.PostActions[0].PostActions[0].Note);

        var bare = JsonSerializer.Serialize(new PipelineDefinition { Id = "bare", PostActions = [new PipelinePostActionDef { Id = "a" }] });
        Assert.DoesNotContain("stepNotes", bare);
        Assert.DoesNotContain("\"note\"", bare);

        // Chat proposals accept drafts with memos (the GUI applies the draft as sent).
        var host = CreateHost(chatMode: true);
        var draft = JsonSerializer.SerializeToNode(DraftProfile())!.AsObject();
        draft["questions"]![0]!["note"] = "memo for people";
        var propose = await SendAsync(host, Call("propose_decision_profile", new { profileKey = "risk/memo-draft", profile = draft, testSuite = DraftSuite(), summary = "memo" }));
        Assert.False(propose.GetProperty("result").GetProperty("isError").GetBoolean());
        var pipeRes = await SendAsync(host, Call("propose_decision_pipeline", new { pipelineKey = "ops/memo", pipeline, summary = "memo" }));
        Assert.False(pipeRes.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    [Fact]
    public async Task ProposePipelineAndTryInput_ValidateWithoutWritingFiles()
    {
        var host = CreateHost(chatMode: true);
        var pipeline = new
        {
            id = "daily-check",
            name = "Daily check",
            profileKey = "risk/chat-draft",
            input = new { sourceType = "folder", folderPath = "C:\\Temp", searchPattern = "*.txt" },
            preprocess = new { enabled = false, engine = "powershell", script = "", contextKind = "text", contextTemplate = "" },
            postActions = Array.Empty<object>(),
            schedule = new { enabled = false, intervalMinutes = 60, mode = "mock", allowAutoScripts = false }
        };

        var pipeRes = await SendAsync(host, Call("propose_decision_pipeline", new { pipelineKey = "ops/daily-check", pipeline, summary = "add pipeline" }));
        Assert.False(pipeRes.GetProperty("result").GetProperty("isError").GetBoolean());
        var pipePayload = JsonDocument.Parse(pipeRes.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.True(pipePayload.GetProperty("proposed").GetBoolean());
        Assert.Equal("ops/daily-check", pipePayload.GetProperty("pipelineKey").GetString());
        Assert.False(pipePayload.GetProperty("exists").GetBoolean());

        var tryRes = await SendAsync(host, Call("propose_try_input", new { profileKey = "risk/chat-draft", contextKind = "json", contextText = "{\"a\":1}", summary = "sample json" }));
        Assert.False(tryRes.GetProperty("result").GetProperty("isError").GetBoolean());
        var tryPayload = JsonDocument.Parse(tryRes.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.True(tryPayload.GetProperty("proposed").GetBoolean());
        Assert.Equal("json", tryPayload.GetProperty("contextKind").GetString());
        Assert.Equal(7, tryPayload.GetProperty("length").GetInt32());

        var badJson = await SendAsync(host, Call("propose_try_input", new { contextKind = "json", contextText = "{broken", summary = "bad json" }));
        var badPayload = JsonDocument.Parse(badJson.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.Contains(badPayload.GetProperty("warnings").EnumerateArray(), w => w.GetString()!.Contains("not valid JSON"));

        // Neither proposal writes files to disk.
        var pipeDir = PipelineStore.DefaultDirectoryFor(ProfilesDir);
        Assert.False(File.Exists(Path.Combine(pipeDir, "ops", "daily-check.pipeline.json")));
        Assert.Empty(Directory.Exists(pipeDir) ? Directory.GetFiles(pipeDir, "*.pipeline.json", SearchOption.AllDirectories) : []);
    }

    [Fact]
    public void ClaudeStreamParser_MapsTextToolsAndResult()
    {
        var parser = new ClaudeStreamParser();
        var lines = new[]
        {
            """{"type":"system","subtype":"init","session_id":"s-1","model":"claude-sonnet-5-5"}""",
            """{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"こんにちは"}},"parent_tool_use_id":null}""",
            """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"mcp__decision-studio__propose_decision_profile","input":{"profileKey":"a/b"}}]},"parent_tool_use_id":null}""",
            """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t1","content":[{"type":"text","text":"ok"}]}]},"parent_tool_use_id":null}""",
            """{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"nested"}},"parent_tool_use_id":"t9"}""",
            """{"type":"result","subtype":"success","is_error":false,"session_id":"s-1","total_cost_usd":0.01,"duration_ms":1200}"""
        };
        var events = lines.SelectMany(parser.Parse).ToList();
        Assert.Equal(["session", "text", "tool", "toolResult", "done"], events.Select(e => e.Type));
        Assert.Equal("propose_decision_profile", events[2].Tool);
        Assert.Equal("ok", events[3].Text);
        Assert.True(events[4].Ok);
        Assert.Equal(0.01, events[4].CostUsd);
        Assert.True(parser.Finished);
    }

    [Theory]
    [InlineData("mcp__decision-studio__get_decision_profile", "get_decision_profile")]
    [InlineData("decision-studio-get_decision_profile", "get_decision_profile")]
    [InlineData("mcp:decision-studio-get_decision_profile", "get_decision_profile")]
    [InlineData("view", "view")]
    public void ToolNames_AreNormalizedAcrossBackends(string raw, string expected) =>
        Assert.Equal(expected, ChatToolNames.Normalize(raw));

    [Fact]
    public void Prompt_IncludesUnsavedDraftOnlyWhenDirty()
    {
        var draft = JsonDocument.Parse("""{"id":"x","threshold":0.42}""").RootElement;
        var dirty = ChatService.BuildPrompt(new ChatSendRequest { Message = "hi", Editor = new ChatEditorContext { SelectedKey = "a/x", Dirty = true, Profile = draft } });
        Assert.Contains("UNSAVED", dirty);
        Assert.Contains("0.42", dirty);
        var clean = ChatService.BuildPrompt(new ChatSendRequest { Message = "hi", Editor = new ChatEditorContext { SelectedKey = "a/x", Dirty = false, Profile = draft } });
        Assert.DoesNotContain("0.42", clean);
    }

    [Fact]
    public void Prompt_IncludesPipelineDraftAndTryInput()
    {
        var pipeDraft = JsonDocument.Parse("""{"id":"p1","name":"My Pipe"}""").RootElement;
        var pipePrompt = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "update script",
            Editor = new ChatEditorContext
            {
                View = "pipeline",
                PipelineKey = "ops/p1",
                PipelineDirty = true,
                Pipeline = pipeDraft,
                PipelineSelection = "step:input"
            }
        });
        Assert.Contains("Active screen: pipeline", pipePrompt);
        Assert.Contains("Selected pipeline: ops/p1", pipePrompt);
        Assert.Contains("Focused pipeline node: step:input", pipePrompt);
        Assert.Contains("UNSAVED pipeline edits", pipePrompt);
        Assert.Contains("My Pipe", pipePrompt);

        var tryPrompt = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "check input",
            Editor = new ChatEditorContext
            {
                View = "profile",
                ProfileTab = "try",
                SelectedKey = "a/x",
                TryContextKind = "json",
                TryContextText = "{\"amount\":50000}"
            }
        });
        Assert.Contains("Active screen: profile (tab: try)", tryPrompt);
        Assert.Contains("Current Try tab input (json):", tryPrompt);
        Assert.Contains("50000", tryPrompt);
    }

    [Fact]
    public async Task SendEndpoint_StreamsProposalAndKeepsLogs()
    {
        Directory.CreateDirectory(ProfilesDir);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("ProfilesDir", ProfilesDir)
            .UseSetting("HistoryFile", Path.Combine(_tempDirectory, "history.jsonl"))
            .UseSetting("ChatDir", ChatDir)
            .UseSetting("Chat:EnableMock", "true"));
        using var client = factory.CreateClient();

        var backends = await client.GetFromJsonAsync<JsonElement>("/api/chat/backends");
        Assert.Contains(backends.EnumerateArray(), b => b.GetProperty("id").GetString() == "mock");

        var events = await SendChatAsync(client, new { backend = "mock", model = "mock-chat", message = "please propose", lang = "ja" });
        Assert.Equal("chat", events[0].GetProperty("type").GetString());
        var chatId = events[0].GetProperty("chatId").GetString()!;
        var proposal = Assert.Single(events, e => e.GetProperty("type").GetString() == "proposal");
        Assert.Equal("mock/mock-proposal", proposal.GetProperty("profileKey").GetString());
        Assert.Equal("isRisky", proposal.GetProperty("profile").GetProperty("primaryQuestion").GetString());
        var done = events[^1];
        Assert.Equal("done", done.GetProperty("type").GetString());
        Assert.True(done.GetProperty("ok").GetBoolean());

        // Second turn continues the same backend session.
        var second = await SendChatAsync(client, new { chatId, backend = "mock", message = "again" });
        Assert.Equal(chatId, second[0].GetProperty("chatId").GetString());

        var sessions = await client.GetFromJsonAsync<JsonElement>("/api/chat/sessions");
        var summary = Assert.Single(sessions.EnumerateArray());
        Assert.Equal(2, summary.GetProperty("turns").GetInt32());
        Assert.Equal("mock-chat", summary.GetProperty("model").GetString());
        Assert.StartsWith("mock-", summary.GetProperty("backendSessionId").GetString());

        var log = await client.GetStringAsync($"/api/chat/sessions/{chatId}/log");
        Assert.Contains("\"kind\":\"proposal\"", log);
        var raw = await client.GetStringAsync($"/api/chat/sessions/{chatId}/log?raw=true");
        Assert.Contains("[Message]", raw);

        // The AI never writes profiles.
        Assert.False(Directory.Exists(Path.Combine(ProfilesDir, "mock")));

        using var deleted = await client.DeleteAsync($"/api/chat/sessions/{chatId}");
        Assert.True(deleted.IsSuccessStatusCode);
        using var badId = await client.GetAsync("/api/chat/sessions/..%2Fsecret/log");
        Assert.False(badId.IsSuccessStatusCode);
    }

    [Fact]
    public async Task SendEndpoint_StreamsPipelineAndTryProposals()
    {
        Directory.CreateDirectory(ProfilesDir);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("ProfilesDir", ProfilesDir)
            .UseSetting("HistoryFile", Path.Combine(_tempDirectory, "history.jsonl"))
            .UseSetting("ChatDir", ChatDir)
            .UseSetting("Chat:EnableMock", "true"));
        using var client = factory.CreateClient();

        var pipeEvents = await SendChatAsync(client, new { backend = "mock", message = "please propose-pipeline", lang = "ja" });
        var pipeProp = Assert.Single(pipeEvents, e => e.GetProperty("type").GetString() == "proposal");
        Assert.Equal("pipeline", pipeProp.GetProperty("proposalKind").GetString());
        Assert.Equal("mock-pipe", pipeProp.GetProperty("pipelineKey").GetString());
        Assert.Equal("Mock pipeline", pipeProp.GetProperty("pipeline").GetProperty("name").GetString());

        var tryEvents = await SendChatAsync(client, new { backend = "mock", message = "please propose-try", lang = "ja" });
        var tryProp = Assert.Single(tryEvents, e => e.GetProperty("type").GetString() == "proposal");
        Assert.Equal("tryInput", tryProp.GetProperty("proposalKind").GetString());
        Assert.Equal("text", tryProp.GetProperty("contextKind").GetString());
        Assert.Equal("サンプル入力テキスト", tryProp.GetProperty("contextText").GetString());
    }

    [Fact]
    public async Task SavingAnAppliedProposal_CreatesTheNewProfile()
    {
        // The GUI applies a proposal for a new key in memory, then the normal Save sends this PUT.
        Directory.CreateDirectory(ProfilesDir);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("ProfilesDir", ProfilesDir)
            .UseSetting("HistoryFile", Path.Combine(_tempDirectory, "history.jsonl"))
            .UseSetting("ChatDir", ChatDir));
        using var client = factory.CreateClient();

        using var response = await client.PutAsJsonAsync("/api/profiles/risk/chat-draft", new { profile = DraftProfile(), testSuite = DraftSuite() });
        response.EnsureSuccessStatusCode();
        Assert.True(File.Exists(Path.Combine(ProfilesDir, "risk", "chat-draft.decision.json")));
        Assert.True(File.Exists(Path.Combine(ProfilesDir, "risk", "chat-draft.tests.json")));
    }

    private static async Task<List<JsonElement>> SendChatAsync(HttpClient client, object body)
    {
        using var response = await client.PostAsJsonAsync("/api/chat/send", body);
        response.EnsureSuccessStatusCode();
        Assert.StartsWith("text/event-stream", response.Content.Headers.ContentType?.ToString());
        var text = await response.Content.ReadAsStringAsync();
        return text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Where(c => c.StartsWith("data: ", StringComparison.Ordinal))
            .Select(c => JsonDocument.Parse(c[6..]).RootElement.Clone())
            .ToList();
    }

    private static object JsonDraftProfile(object? escalation = null, string contextKind = "json", string? field = "confidence") => new
    {
        id = "invoice-draft",
        name = "Invoice draft",
        contextKind,
        inputSchema = contextKind == "json"
            ? (object)new { type = "object", properties = new { checks = new { type = "object", properties = new { totalMatches = new { type = new[] { "boolean", "null" } } } } } }
            : null,
        primaryQuestion = "hasRisk",
        threshold = 0.75,
        warnBand = 0.15,
        questions = new object[] { new { kind = "boolean", name = "hasRisk", instructions = "Risky?" } },
        routes = new object[]
        {
            new { id = "hold", label = "HOLD", color = "danger", condition = new { input = "checks.totalMatches", @operator = "eq", stringValue = "false" } },
            new { id = "review", label = "REVIEW", color = "warn", condition = new { question = "hasRisk", field, @operator = "lt", value = 0.7 } },
            new { id = "approve", label = "OK", color = "success", condition = new { isDefault = true } }
        },
        escalation
    };

    private static object JsonDraftSuite() => new
    {
        profileId = "invoice-draft",
        cases = new object[]
        {
            new { id = "TC-01", name = "mismatch", contextKind = "json", contextText = "{\"checks\":{\"totalMatches\":false}}", expectedRoute = "hold",
                  mockAnswers = new object[] { new { kind = "boolean", name = "hasRisk", probability = 0.05 } } },
            new { id = "TC-02", name = "unsure", contextKind = "json", contextText = "{\"checks\":{\"totalMatches\":true}}", expectedRoute = "approve",
                  mockAnswers = new object[] { new { kind = "boolean", name = "hasRisk", probability = 0.5 } },
                  mockEscalationAnswers = new object[] { new { kind = "boolean", name = "hasRisk", probability = 0.02 } } },
            new { id = "TC-03", name = "clean", contextKind = "json", contextText = "{\"checks\":{\"totalMatches\":true}}", expectedRoute = "approve",
                  mockAnswers = new object[] { new { kind = "boolean", name = "hasRisk", probability = 0.03 } } }
        }
    };

    private static object Escalation(string? model = "jev-latest") => new
    {
        model,
        condition = new { question = "hasRisk", field = "confidence", @operator = "lt", value = 0.8 }
    };

    private static JsonElement ToolPayload(JsonElement response) =>
        JsonDocument.Parse(response.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement.Clone();

    [Fact]
    public async Task ProposeDraft_AcceptsInputConfidenceAndEscalationWithoutWarnings()
    {
        var host = CreateHost(chatMode: true);

        var test = ToolPayload(await SendAsync(host, Call("test_draft_profile", new { profileKey = "finance/invoice-draft", profile = JsonDraftProfile(Escalation()), testSuite = JsonDraftSuite() })));
        var result = test.GetProperty("result");
        Assert.Equal(0, result.GetProperty("failed").GetInt32());
        var unsure = result.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("caseId").GetString() == "TC-02");
        Assert.True(unsure.GetProperty("execution").GetProperty("escalation").GetProperty("escalated").GetBoolean());
        Assert.Equal(3, result.GetProperty("calibration").GetProperty("sampleSize").GetInt32());

        var propose = ToolPayload(await SendAsync(host, Call("propose_decision_profile", new { profileKey = "finance/invoice-draft", profile = JsonDraftProfile(Escalation()), testSuite = JsonDraftSuite(), summary = "cascade" })));
        Assert.True(propose.GetProperty("proposed").GetBoolean());
        Assert.Empty(propose.GetProperty("warnings").EnumerateArray());
        Assert.False(Directory.Exists(Path.Combine(ProfilesDir, "finance")));
    }

    [Fact]
    public async Task ProposeDraft_WarnsAboutMisusedNewFields()
    {
        var host = CreateHost(chatMode: true);

        var propose = ToolPayload(await SendAsync(host, Call("propose_decision_profile", new
        {
            profileKey = "finance/invoice-draft",
            profile = JsonDraftProfile(Escalation(model: null), contextKind: "text", field: "certainty"),
            testSuite = JsonDraftSuite()
        })));
        var warnings = string.Join("\n", propose.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));

        Assert.Contains("Input conditions only match JSON input", warnings);
        Assert.Contains("unknown field 'certainty'", warnings);
        Assert.Contains("escalation.model is empty", warnings);
        Assert.DoesNotContain("never matches", warnings);
    }

    [Fact]
    public async Task AuthoringGuide_DocumentsUncertaintyInputEscalationAndEngines()
    {
        var host = CreateHost(chatMode: true);
        var guide = await SendAsync(host, Call("get_authoring_guide", new { }));
        var text = guide.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;

        Assert.Contains("uncertainty", text);
        Assert.Contains("inputValue", text);
        Assert.Contains("deterministicFirst", text);
        Assert.Contains("escalation", text);
        Assert.Contains("mockEscalationAnswers", text);
        Assert.Contains("decisionEngines", text);
    }

    [Fact]
    public void Prompt_IncludesDecisionEngineAndTestsSummaryOnTestsTab()
    {
        var onTests = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "どのしきい値で回送すべき?",
            Editor = new ChatEditorContext
            {
                SelectedKey = "finance/invoice-draft", ProfileTab = "tests", DecisionProvider = "jev", JevDefaultModel = "jev-1.14.0",
                TestsSummary = "mode=live, cases=12\nrecommended escalation cutoffs: target 100% -> confidence >= 0.82 automates 70%"
            }
        });
        Assert.Contains("Decision engine for profiles with a blank model: TypeSafe Jev (jev-1.14.0)", onTests);
        Assert.Contains("Last test run on the Tests tab:", onTests);
        Assert.Contains("confidence >= 0.82", onTests);

        var onTry = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "hi",
            Editor = new ChatEditorContext { SelectedKey = "a/x", ProfileTab = "try", DecisionProvider = "copilot", TestsSummary = "mode=mock" }
        });
        Assert.Contains("GitHub Copilot", onTry);
        Assert.DoesNotContain("Last test run", onTry);

        var onOpenAi = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "hi",
            Editor = new ChatEditorContext { SelectedKey = "a/x", ProfileTab = "try", DecisionProvider = "foundry", FoundryDefaultDeployment = "dep-mini" }
        });
        Assert.Contains("Decision engine for profiles with a blank model: Microsoft Foundry (deployment dep-mini)", onOpenAi);
    }

    [Fact]
    public void SystemPrompt_ExplainsNewProfileFeatures()
    {
        var prompt = ChatService.BuildSystemPrompt();
        Assert.Contains("\"field\": \"confidence\"", prompt);
        Assert.Contains("\"input\"", prompt);
        Assert.Contains("profile.escalation", prompt);
        Assert.Contains("Settings -> Decision engine", prompt);
        Assert.Contains("\"openai:<model>\"", prompt);
        Assert.Contains("\"foundry:<deployment>\"", prompt);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory)) Directory.Delete(_tempDirectory, recursive: true);
    }
}
