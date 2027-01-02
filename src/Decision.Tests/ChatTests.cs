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
        var list = await SendAsync(host, Call("list_decision_pipelines", new { }));
        var listed = JsonDocument.Parse(list.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.Equal("memo/memo", Assert.Single(listed[0].GetProperty("referencedProfileKeys").EnumerateArray()).GetString());
        var draft = JsonSerializer.SerializeToNode(DraftProfile())!.AsObject();
        draft["questions"]![0]!["note"] = "memo for people";
        var propose = await SendAsync(host, Call("propose_decision_profile", new { profileKey = "risk/memo-draft", profile = draft, testSuite = DraftSuite(), summary = "memo" }));
        Assert.False(propose.GetProperty("result").GetProperty("isError").GetBoolean());
        var pipeRes = await SendAsync(host, Call("propose_decision_pipeline", new { pipelineKey = "ops/memo", pipeline, summary = "memo" }));
        Assert.False(pipeRes.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task ALabelAndATableOfAnswersAreProposed_AndAWrongTableWarns()
    {
        var host = CreateHost(chatMode: true);
        var profile = new DecisionProfile
        {
            Id = "check", Name = "Check", PrimaryQuestion = "q1",
            Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "q1", Label = "Errors", Instructions = "Is error handling written?" }],
            Routes = [new DecisionRouteDef { Id = "go", Label = "GO", Condition = new DecisionRouteCondition { IsDefault = true } }]
        };
        var res = await SendAsync(host, Call("propose_decision_profile", new { profileKey = "t/check", profile, testSuite = new { cases = Array.Empty<object>() }, summary = "s" }));
        Assert.False(res.GetProperty("result").GetProperty("isError").GetBoolean());
        new DecisionProfileStore(ProfilesDir).SaveProfile("t/check", profile);
        Assert.Equal("Errors", new DecisionProfileStore(ProfilesDir).GetProfile("t/check")!.Profile.Questions[0].Label);
        profile.Questions[0].Label = null;
        Assert.DoesNotContain("\"label\"", JsonSerializer.Serialize(profile.Questions));

        async Task<string> ProposeAsync(string table)
        {
            var pipeline = new PipelineDefinition { Id = "p", Name = "P", ProfileKey = "t/check", TableConfig = new PipelineTableConfig { AnswerTable = table } };
            var made = await SendAsync(host, Call("propose_decision_pipeline", new { pipelineKey = "t/p", pipeline, summary = "s" }));
            Assert.False(made.GetProperty("result").GetProperty("isError").GetBoolean());
            return made.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        }
        Assert.DoesNotContain("answerTable must be", await ProposeAsync("marks"));
        Assert.Contains("answerTable must be", await ProposeAsync("circles"));

        var guide = await SendAsync(host, Call("get_authoring_guide", new { section = "profile" }));
        Assert.Contains("column heading of the results", guide.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task ExplainedBy_RoundTrips_IsProposed_AndWarnsWhenItPointsNowhere()
    {
        static DecisionProfile Profile(string? explainedBy) => new()
        {
            Id = "concern", Name = "Concern", PrimaryQuestion = "hasConcern",
            Questions =
            [
                new DecisionQuestionDef { Kind = "boolean", Name = "hasConcern", Instructions = "Any concern?", ExplainedBy = explainedBy },
                new DecisionQuestionDef { Kind = "choice", Name = "concernType", Instructions = "Which?", Options = [new DecisionOptionDef { Value = "vague", Description = "The purpose is vague" }, new DecisionOptionDef { Value = "none", Description = "None" }] }
            ],
            Routes = [new DecisionRouteDef { Id = "go", Label = "GO", Condition = new DecisionRouteCondition { IsDefault = true } }]
        };
        var store = new DecisionProfileStore(ProfilesDir);
        store.SaveProfile("t/concern", Profile("concernType"));
        Assert.Equal("concernType", store.GetProfile("t/concern")!.Profile.Questions[0].ExplainedBy);
        Assert.DoesNotContain("explainedBy", JsonSerializer.Serialize(Profile(null)));

        var host = CreateHost(chatMode: true);
        async Task<string> ProposeAsync(string explainedBy)
        {
            var res = await SendAsync(host, Call("propose_decision_profile", new { profileKey = "t/new", profile = Profile(explainedBy), testSuite = new { cases = Array.Empty<object>() }, summary = "s" }));
            Assert.False(res.GetProperty("result").GetProperty("isError").GetBoolean());
            return res.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        }
        Assert.DoesNotContain("explainedBy", await ProposeAsync("concernType"));
        Assert.Contains("not a choice or score question", await ProposeAsync("missing"));
        Assert.Contains("not a choice or score question", await ProposeAsync("hasConcern"));

        var guide = await SendAsync(host, Call("get_authoring_guide", new { section = "profile" }));
        Assert.Contains("explainedBy", guide.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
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
            schedule = new { enabled = true, intervalMinutes = 37, mode = "live", allowAutoScripts = true }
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
    public async Task ProposeBranchedPipeline_ValidatesBranchesAndAiSkipWithoutWritingFiles()
    {
        var host = CreateHost(chatMode: true);
        var branchedPipeline = new
        {
            id = "expense-router",
            name = "Expense Router",
            profileKey = "",
            input = new { sourceType = "script" },
            preprocess = new { enabled = true, engine = "powershell", script = "@([PSCustomObject]@{ category = 'travel'; amount = 1000 })", contextKind = "text", contextTemplate = "" },
            branches = new object[]
            {
                new
                {
                    id = "auto-skip",
                    label = "Auto Skip",
                    color = "success",
                    enabled = true,
                    condition = new { input = "amount", @operator = "lt", value = 5000 },
                    profileKey = (string?)null,
                    postActions = new object[]
                    {
                        new { id = "skip-csv", trigger = "complete", actionType = "script", script = "Write-Output 'ok'" }
                    }
                },
                new
                {
                    id = "default-ai",
                    label = "Other",
                    color = "info",
                    enabled = true,
                    condition = new { isDefault = true },
                    profileKey = "risk/chat-draft",
                    postActions = Array.Empty<object>()
                }
            },
            postActions = Array.Empty<object>()
        };

        var res = await SendAsync(host, Call("propose_decision_pipeline", new { pipelineKey = "finance/expense-router", pipeline = branchedPipeline, summary = "add branched pipeline" }));
        Assert.False(res.GetProperty("result").GetProperty("isError").GetBoolean());
        var payload = JsonDocument.Parse(res.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.True(payload.GetProperty("proposed").GetBoolean());
        Assert.Equal("finance/expense-router", payload.GetProperty("pipelineKey").GetString());

        // Nothing is written to disk.
        var pipeDir = PipelineStore.DefaultDirectoryFor(ProfilesDir);
        Assert.False(File.Exists(Path.Combine(pipeDir, "finance", "expense-router.pipeline.json")));

        // BuildPrompt includes branch selection and unsaved branches draft in [Screen].
        var draftEl = JsonSerializer.SerializeToElement(branchedPipeline);
        var prompt = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "Add another branch",
            Editor = new ChatEditorContext
            {
                View = "pipeline",
                PipelineKey = "finance/expense-router",
                PipelineDirty = true,
                PipelineSelection = "branch:b0 (auto-skip)",
                Pipeline = draftEl
            }
        });
        Assert.Contains("branch:b0 (auto-skip)", prompt);
        Assert.Contains("auto-skip", prompt);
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
    public void Prompt_IdentifiesOpenNestedScriptAndUnsavedText()
    {
        const string path = "branches[0].postActions[0].postActions[0].script";
        var prompt = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "Explain this script",
            Editor = new ChatEditorContext
            {
                View = "pipeline", PipelineKey = "ops/p1", PipelineDirty = true,
                PipelineSelection = "editor: " + path,
                Pipeline = JsonDocument.Parse("""{"branches":[{"postActions":[{"postActions":[{"script":"draft-text"}]}]}]}""").RootElement
            }
        });
        Assert.Contains("Focused pipeline node: editor: " + path, prompt);
        Assert.Contains("draft-text", prompt);
    }

    [Fact]
    public void Prompt_IncludesPipelineDraftAndTryInput()
    {
        var pipeDraft = JsonDocument.Parse("""{"id":"p1","name":"My Pipe","schedule":{"intervalMinutes":37}}""").RootElement;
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
        Assert.Contains("intervalMinutes", pipePrompt);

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
    public async Task DirectChat_StreamsCheckedDraftsWithoutMcpAndIsolatesSessions()
    {
        Directory.CreateDirectory(ProfilesDir);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("ProfilesDir", ProfilesDir)
            .UseSetting("ChatDir", ChatDir)
            .UseSetting("Chat:EnableMock", "true"));
        using var client = factory.CreateClient();
        static string Block(string tool, object input) =>
            "\n```decision-proposal\n" + JsonSerializer.Serialize(new { tool, input }) + "\n```\n";
        var message = "Drafts" +
            Block("propose_decision_profile", new { profileKey = "demo/chat-draft", profile = DraftProfile(), testSuite = DraftSuite() }) +
            Block("propose_decision_pipeline", new { pipelineKey = "demo/flow", pipeline = new { id = "flow", profileKey = "demo/chat-draft" } }) +
            Block("propose_try_input", new { contextText = "hello" }) +
            Block("propose_file_edit", new { path = "samples/draft.txt", content = "sample", summary = "new" }) +
            Block("ask_user_choice", new { question = "Next?", options = new[] { new { label = "Go" } } });
        var events = await SendChatAsync(client, new
        {
            backend = "mock", direct = true, message,
            editor = new { view = "profile", selectedKey = "demo/chat-draft", profile = DraftProfile(), testSuite = DraftSuite() }
        });
        var chatId = events[0].GetProperty("chatId").GetString()!;
        var proposals = events.Where(x => x.GetProperty("type").GetString() == "proposal").ToList();
        Assert.Equal(new[] { "profile", "pipeline", "tryInput", "file", "question" }, proposals.Select(x => x.GetProperty("proposalKind").GetString()));
        Assert.DoesNotContain(events, x => x.GetProperty("type").GetString() == "text" && x.GetProperty("text").GetString()!.Contains("decision-proposal"));
        Assert.False(File.Exists(Path.Combine(_tempDirectory, "samples", "draft.txt")));
        Assert.False(Directory.Exists(Path.Combine(ProfilesDir, "demo")));
        var session = await client.GetFromJsonAsync<JsonElement>($"/api/chat/sessions/{chatId}");
        Assert.True(session.GetProperty("summary").GetProperty("direct").GetBoolean());
        Assert.Equal(5, session.GetProperty("entries").EnumerateArray().Count(x => x.GetProperty("kind").GetString() == "proposal"));
        var bad = await SendChatAsync(client, new
        {
            backend = "mock", direct = true, chatId,
            message = "Invalid" + Block("save_decision_profile", new { }) + Block("propose_try_input", new { contextKind = "bad", contextText = "x" })
                + "\n```decision-proposal\n{"
        });
        Assert.DoesNotContain(bad, x => x.GetProperty("type").GetString() == "proposal");
        Assert.Contains(bad, x => x.GetProperty("type").GetString() == "error");
        Assert.Equal(events[^1].GetProperty("sessionId").GetString(), bad[^1].GetProperty("sessionId").GetString());
        var switched = await SendChatAsync(client, new { backend = "mock", chatId, message = "hi" });
        Assert.NotEqual(events[^1].GetProperty("sessionId").GetString(), switched[^1].GetProperty("sessionId").GetString());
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
        Assert.Equal(60, pipeProp.GetProperty("pipeline").GetProperty("schedule").GetProperty("intervalMinutes").GetInt32());

        var tryEvents = await SendChatAsync(client, new { backend = "mock", message = "please propose-try", lang = "ja" });
        var tryProp = Assert.Single(tryEvents, e => e.GetProperty("type").GetString() == "proposal");
        Assert.Equal("tryInput", tryProp.GetProperty("proposalKind").GetString());
        Assert.Equal("text", tryProp.GetProperty("contextKind").GetString());
        Assert.Equal("サンプル入力テキスト", tryProp.GetProperty("contextText").GetString());

        var askEvents = await SendChatAsync(client, new { backend = "mock", message = "please ask-choice", lang = "ja" });
        var ask = Assert.Single(askEvents, e => e.GetProperty("type").GetString() == "proposal");
        Assert.Equal("question", ask.GetProperty("proposalKind").GetString());
        Assert.True(ask.GetProperty("question").GetProperty("options")[1].GetProperty("attach").GetBoolean());
        Assert.Equal("Mock source", ask.GetProperty("question").GetProperty("plan").GetProperty("source").GetString());

        // A reopened chat gets the question back.
        var chatId = askEvents.First(e => e.GetProperty("type").GetString() == "chat").GetProperty("chatId").GetString();
        var session = await client.GetFromJsonAsync<JsonElement>($"/api/chat/sessions/{chatId}");
        var logged = Assert.Single(session.GetProperty("entries").EnumerateArray(), e => e.GetProperty("kind").GetString() == "proposal");
        Assert.Equal("Mock question?", logged.GetProperty("question").GetProperty("question").GetString());
    }

    [Fact]
    public async Task AskUserChoice_ChecksTheQuestion_AndWritesNothing()
    {
        var host = CreateHost(chatMode: true);
        var ok = await ToolAsync(host, "ask_user_choice", new { question = "Where is the data?", options = new object[] { new { label = "A file", attach = true }, new { label = "Samples" } }, plan = new { name = "x" } });
        Assert.False(ok.IsError);
        Assert.Contains("wait for the user's answer", ok.Payload.GetProperty("note").GetString());

        Assert.True((await ToolAsync(host, "ask_user_choice", new { options = new[] { new { label = "A" } } })).IsError);
        Assert.True((await ToolAsync(host, "ask_user_choice", new { question = "Q", options = Array.Empty<object>() })).IsError);
        Assert.True((await ToolAsync(host, "ask_user_choice", new { question = "Q", options = new object[] { new { hint = "no label" } } })).IsError);
        Assert.True((await ToolAsync(host, "ask_user_choice", new { question = "Q", options = new object[] { "text" } })).IsError);
        Assert.False(Directory.Exists(ProfilesDir) && Directory.EnumerateFiles(ProfilesDir, "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task ProposeQuestions_ChecksThem_AndWritesNothing()
    {
        var host = CreateHost(chatMode: true);
        var ok = await ToolAsync(host, "propose_questions", new { summary = "s", questions = new object[] { new { name = "wantsToLeave", kind = "boolean", instructions = "Does the customer want to cancel?" } } });
        Assert.False(ok.IsError);
        Assert.Equal(1, ok.Payload.GetProperty("count").GetInt32());
        Assert.Equal(0, ok.Payload.GetProperty("warnings").GetArrayLength());
        var vague = await ToolAsync(host, "propose_questions", new { summary = "s", questions = new object[] { new { name = "terms", kind = "boolean", instructions = "Are the terms sufficient?" } } });
        Assert.False(vague.IsError);
        Assert.Contains("sufficient", vague.Payload.GetProperty("warnings")[0].GetString());
        Assert.True((await ToolAsync(host, "propose_questions", new { summary = "s", questions = Array.Empty<object>() })).IsError);
        Assert.True((await ToolAsync(host, "propose_questions", new { summary = "s", questions = new object[] { new { name = "a", kind = "choice", instructions = "Which?" } } })).IsError);
        Assert.True((await ToolAsync(host, "propose_questions", new { summary = "s", questions = "text" })).IsError);
        Assert.False(Directory.Exists(ProfilesDir) && Directory.EnumerateFiles(ProfilesDir, "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public void Home_IsDescribedToTheAi_InBothModes()
    {
        var prompt = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "check invoices",
            Editor = new ChatEditorContext { View = "home", HomeContext = "Saved in this conversation: profile finance/a" }
        });
        Assert.Contains("Active screen: home", prompt);
        Assert.Contains("Saved in this conversation: profile finance/a", prompt);
        Assert.DoesNotContain("No profile is selected", prompt);

        Assert.Contains("# Starting from a goal", ChatService.BuildSystemPrompt());
        Assert.Contains("これは何?", ChatService.BuildSystemPrompt());
    }

    [Fact]
    public async Task UseSide_IsDescribedToTheAi_AndInTheGuide()
    {
        var prompt = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "this one is wrong",
            Editor = new ChatEditorContext { View = "pipeline", PipelineKey = "finance/a", UseContext = "Opened result: invoice-7 became HOLD" }
        });
        Assert.Contains("The \"Use\" side of this pipeline is open", prompt);
        Assert.Contains("invoice-7 became HOLD", prompt);
        Assert.DoesNotContain("\"Use\" side of this pipeline", ChatService.BuildPrompt(new ChatSendRequest { Message = "hi", Editor = new ChatEditorContext { View = "pipeline" } }));

        var system = ChatService.BuildSystemPrompt();
        Assert.Contains("The Use side", system);
        Assert.Contains("drop files on the screen", system);
        Assert.Contains("Only the user can do that", system);
        Assert.Contains("recently used pipeline on Home", system);
        Assert.Contains("adds that record to the tests of the profile", system);
        Assert.DoesNotContain("invoice-7", system);

        var guide = await ToolAsync(CreateHost(chatMode: true), "get_authoring_guide", new { section = "pipeline" });
        var text = guide.Payload.ToString();
        Assert.Contains("useSide", text);
        Assert.Contains("pinnedColumns", text);
        Assert.Contains("answerTable", text);
        Assert.Contains("answerTable", system);
        Assert.Contains("input.newOnly", text);
        Assert.Contains("keyField", text);
        Assert.Contains("input.newOnly", system);
        Assert.Contains("input.splitLong", text);
        Assert.Contains("input.splitLong", system);
    }

    [Fact]
    public async Task NewOnly_IsAcceptedInAPipelineProposal()
    {
        var pipeline = new
        {
            id = "only-new", name = "Only new", profileKey = "risk/chat-draft",
            input = new { sourceType = "folder", folderPath = "inbox", newOnly = new { enabled = true, keyField = "ticket" } },
            preprocess = new { enabled = false }, postActions = Array.Empty<object>()
        };
        var res = await SendAsync(CreateHost(chatMode: true), Call("propose_decision_pipeline", new { pipelineKey = "ops/only-new", pipeline, summary = "only new" }));
        Assert.False(res.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    [Fact]
    public void CopilotDecisions_SendChoiceValuesTheApiAccepts_AndRestoreThem()
    {
        List<DecisionOptionDef> plain = [new() { Value = "urgent" }, new() { Value = "a_b-c.d/e:1" }];
        Assert.Same(plain, CopilotDecisionBackend.SendableOptions(plain));

        List<DecisionOptionDef> ja = [new() { Value = "急ぎ", Description = "今日中" }, new() { Value = "normal" }];
        var sent = CopilotDecisionBackend.SendableOptions(ja);
        Assert.Equal(["option-1", "option-2"], sent.Select(o => o.Value));
        Assert.Equal(["急ぎ: 今日中", "normal"], sent.Select(o => o.Description));

        var answer = CopilotDecisionBackend.RestoreChoiceValues(
            new DecisionAnswerDto { Kind = "choice", Name = "q", Value = "option-1", Probabilities = new() { ["option-1"] = 0.9, ["option-2"] = 0.1 } },
            [new DecisionQuestionDef { Kind = "choice", Name = "q", Options = ja }]);
        Assert.Equal("急ぎ", answer.Value);
        Assert.Equal(0.1, answer.Probabilities!["normal"]);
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
        var unsure = result.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "TC-02");
        Assert.True(unsure.GetProperty("escalated").GetBoolean());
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
    public async Task ProposePipeline_WithLlmAndAgentSteps_ValidatesWithoutWritingAndGuideDocumentsThem()
    {
        var host = CreateHost(chatMode: true);
        object Pipeline(string workDirectory) => new
        {
            id = "ai-steps",
            name = "AI steps",
            profileKey = "risk/chat-draft",
            input = new { sourceType = "folder", folderPath = "C:\\Temp", searchPattern = "*.txt" },
            preprocess = new { enabled = false, engine = "powershell", script = "", contextKind = "text", contextTemplate = "" },
            postActions = new object[]
            {
                new { id = "comment", trigger = "complete", actionType = "llm", executionMode = "per-item", llm = new { engine = "copilot", prompt = "{{_json}}", outputField = "aiComment" } },
                new { id = "report", trigger = "complete", actionType = "agent", requireConfirmation = true, timeoutSec = 600, agent = new { engine = "claude", task = "Read {{_recordsFile}}", workDirectory, allowedTools = new[] { "Read", "Write(out/**)" } } }
            }
        };

        var ok = await SendAsync(host, Call("propose_decision_pipeline", new { pipelineKey = "ops/ai-steps", pipeline = Pipeline("work"), summary = "ai steps" }));
        Assert.False(ok.GetProperty("result").GetProperty("isError").GetBoolean());
        var okText = ok.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.DoesNotContain("llm.prompt", okText);
        Assert.DoesNotContain("agent.workDirectory", okText);

        var bad = await SendAsync(host, Call("propose_decision_pipeline", new { pipelineKey = "ops/ai-steps", pipeline = Pipeline(""), summary = "ai steps" }));
        Assert.Contains("agent.workDirectory is empty", bad.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!);

        var pipeDir = PipelineStore.DefaultDirectoryFor(ProfilesDir);
        Assert.False(File.Exists(Path.Combine(pipeDir, "ops", "ai-steps.pipeline.json")));

        var guide = await SendAsync(host, Call("get_authoring_guide", new { }));
        var text = guide.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.Contains("aiPostActions", text);
        Assert.Contains("intervalMinutes", text);
        Assert.Contains("--interval-minutes", text);
        Assert.Contains("Update task", text);
        Assert.Contains("Remove task", text);
        Assert.Contains("allowedTools", text);
        Assert.Contains("outputSchema", text);
        Assert.Contains("_resultsFile", text);
        Assert.Contains("agentOutput", text);
        Assert.Contains("copilot", text);
    }

    [Fact]
    public async Task AuthoringGuide_DocumentsUncertaintyInputEscalationAndEngines()
    {
        var host = CreateHost(chatMode: true);
        var guide = await SendAsync(host, Call("get_authoring_guide", new { }));
        var text = guide.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;

        Assert.Contains("referencedProfileKeys", text);
        Assert.Contains("uncertainty", text);
        Assert.Contains("inputValue", text);
        Assert.Contains("deterministicFirst", text);
        Assert.Contains("escalation", text);
        Assert.Contains("mockEscalationAnswers", text);
        Assert.Contains("decisionEngines", text);
    }

    [Fact]
    public void Prompt_IncludesPipelineOriginAndSharedUsage()
    {
        var prompt = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "impact?",
            Editor = new ChatEditorContext { SelectedKey = "x", OriginPipelineKey = "a", ReferencingPipelines = ["a", "b"] }
        });
        Assert.Contains("Opened from pipeline: a", prompt);
        Assert.Contains("referencing this profile (2): [\"a\",\"b\"]", prompt);
        Assert.Contains("referencedProfileKeys", ChatService.BuildSystemPrompt());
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

    // ---------------------------------------------------------------- local files (read_local_file / propose_file_edit)

    private readonly string _outsideDirectory = Path.Combine(Path.GetTempPath(), "decision-chat-outside-" + Guid.NewGuid().ToString("N"));
    private string SamplesDir => Path.Combine(_tempDirectory, "samples");
    private string AttachDir => Path.Combine(ChatDir, "attachments");

    private McpServerHost CreateFileHost(string? attachmentsDir = null, params string[] allowed)
    {
        var store = new DecisionProfileStore(ProfilesDir);
        var backend = new MockDecisionBackend();
        return new McpServerHost(store, new DecisionExecutionService(store, backend, backend), defaultMode: "mock", chatMode: true,
            chatAttachmentsDir: attachmentsDir, chatAllowedPaths: allowed);
    }

    private static async Task<(bool IsError, JsonElement Payload)> ToolAsync(McpServerHost host, string name, object args)
    {
        var res = await SendAsync(host, Call(name, args));
        var result = res.GetProperty("result");
        return (result.GetProperty("isError").GetBoolean(), ToolPayload(res));
    }

    private static byte[] BuildXlsx() => SimpleXlsxExporter.ExportTable("Orders", ["id", "name"],
        new List<IReadOnlyList<object?>> { new object?[] { "A-1", "Widget" }, new object?[] { "A-2", "Gadget" } });

    private static Encoding ShiftJis()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(932);
    }

    [Fact]
    public async Task ToolList_FileToolsOnlyInChatMode()
    {
        var chat = await SendAsync(CreateHost(chatMode: true), new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        var chatNames = chat.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("read_local_file", chatNames);
        Assert.Contains("propose_file_edit", chatNames);

        var normal = await SendAsync(CreateHost(chatMode: false), new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        var normalNames = normal.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.DoesNotContain("read_local_file", normalNames);
        Assert.DoesNotContain("propose_file_edit", normalNames);
        Assert.Contains("read_local_file", ChatToolNames.AllowedChatTools);
        Assert.Contains("propose_file_edit", ChatToolNames.AllowedChatTools);
        Assert.Contains("propose_file_edit", ChatToolNames.ProposalTools);
    }

    [Fact]
    public async Task ReadLocalFile_ReadsTextCsvFolderAndXlsx_AndEnforcesScope()
    {
        Directory.CreateDirectory(SamplesDir);
        Directory.CreateDirectory(_outsideDirectory);
        File.WriteAllText(Path.Combine(SamplesDir, "utf8.csv"), "id,名前\n1,りんご\n", new UTF8Encoding(false));
        File.WriteAllBytes(Path.Combine(SamplesDir, "sjis.csv"), ShiftJis().GetBytes("id,名前\r\n1,みかん\r\n"));
        File.WriteAllBytes(Path.Combine(SamplesDir, "orders.xlsx"), BuildXlsx());
        var outsideFile = Path.Combine(_outsideDirectory, "secret.txt");
        File.WriteAllText(outsideFile, "outside-content");
        Directory.CreateDirectory(AttachDir);
        File.WriteAllText(Path.Combine(AttachDir, "att.txt"), "attached-content");

        var host = CreateFileHost(AttachDir);

        var utf8 = await ToolAsync(host, "read_local_file", new { path = "samples/utf8.csv" });
        Assert.False(utf8.IsError);
        Assert.Equal("text", utf8.Payload.GetProperty("kind").GetString());
        Assert.Equal("utf-8", utf8.Payload.GetProperty("encoding").GetString());
        Assert.Contains("りんご", utf8.Payload.GetProperty("text").GetString());

        var sjis = await ToolAsync(host, "read_local_file", new { path = Path.Combine(SamplesDir, "sjis.csv") });
        Assert.False(sjis.IsError);
        Assert.Equal("shift_jis", sjis.Payload.GetProperty("encoding").GetString());
        Assert.Equal("CRLF", sjis.Payload.GetProperty("newLine").GetString());
        Assert.Contains("みかん", sjis.Payload.GetProperty("text").GetString());

        var folder = await ToolAsync(host, "read_local_file", new { path = "samples" });
        Assert.False(folder.IsError);
        Assert.Equal("folder", folder.Payload.GetProperty("kind").GetString());
        var names = folder.Payload.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("name").GetString()).ToList();
        Assert.Contains("utf8.csv", names);
        Assert.Contains("orders.xlsx", names);

        var xlsx = await ToolAsync(host, "read_local_file", new { path = "samples/orders.xlsx" });
        Assert.False(xlsx.IsError);
        Assert.Equal("xlsx", xlsx.Payload.GetProperty("kind").GetString());
        var sheet = Assert.Single(xlsx.Payload.GetProperty("sheets").EnumerateArray());
        Assert.Equal("Orders", sheet.GetProperty("name").GetString());
        var sheetText = sheet.GetProperty("rows").GetRawText();
        Assert.Contains("Widget", sheetText);
        Assert.Contains("Gadget", sheetText);

        var att = await ToolAsync(host, "read_local_file", new { path = Path.Combine(AttachDir, "att.txt") });
        Assert.False(att.IsError);
        Assert.Contains("attached-content", att.Payload.GetProperty("text").GetString());

        var denied = await ToolAsync(host, "read_local_file", new { path = outsideFile });
        Assert.True(denied.IsError);
        Assert.DoesNotContain("outside-content", denied.Payload.GetRawText());

        var allowedHost = CreateFileHost(AttachDir, outsideFile);
        var allowed = await ToolAsync(allowedHost, "read_local_file", new { path = outsideFile });
        Assert.False(allowed.IsError);
        Assert.Contains("outside-content", allowed.Payload.GetProperty("text").GetString());

        var gitDir = Path.Combine(_tempDirectory, ".git");
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(Path.Combine(gitDir, "config"), "x");
        Assert.True((await ToolAsync(host, "read_local_file", new { path = Path.Combine(gitDir, "config") })).IsError);

        // Files under BaseDirectory outside WorkspaceRoots (settings, guard history) and symlinks must be denied via MCP too.
        File.WriteAllText(Path.Combine(_tempDirectory, "settings.json"), "{\"apiKey\":\"mcp-secret\"}");
        Directory.CreateDirectory(Path.Combine(_tempDirectory, "history", "guard"));
        File.WriteAllText(Path.Combine(_tempDirectory, "history", "guard", "log.jsonl"), "{\"cmd\":\"secret\"}");
        var settingsDenied = await ToolAsync(host, "read_local_file", new { path = "settings.json" });
        Assert.True(settingsDenied.IsError);
        Assert.DoesNotContain("mcp-secret", settingsDenied.Payload.GetRawText());
        var guardHistoryDenied = await ToolAsync(host, "read_local_file", new { path = "../history/guard/log.jsonl" });
        Assert.True(guardHistoryDenied.IsError);

        var symlinkInSamples = Path.Combine(SamplesDir, "escape-link.txt");
        try
        {
            File.CreateSymbolicLink(symlinkInSamples, outsideFile);
            var linkDenied = await ToolAsync(host, "read_local_file", new { path = "samples/escape-link.txt" });
            Assert.True(linkDenied.IsError);
            Assert.DoesNotContain("outside-content", linkDenied.Payload.GetRawText());
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
    }

    [Fact]
    public async Task ProposeFileEdit_ValidatesWithoutWritingToDisk()
    {
        Directory.CreateDirectory(SamplesDir);
        Directory.CreateDirectory(_outsideDirectory);
        Directory.CreateDirectory(AttachDir);
        File.WriteAllText(Path.Combine(SamplesDir, "edit.txt"), "alpha\nbeta\nbeta\n");
        File.WriteAllBytes(Path.Combine(AttachDir, "book.xlsx"), BuildXlsx());
        var outsideTarget = Path.Combine(_outsideDirectory, "out.csv");

        var host = CreateFileHost(AttachDir);

        var created = await ToolAsync(host, "propose_file_edit", new { path = "samples/x.csv", content = "a,b\n1,2\n", summary = "new csv" });
        Assert.False(created.IsError);
        Assert.True(created.Payload.GetProperty("proposed").GetBoolean());
        Assert.False(created.Payload.GetProperty("exists").GetBoolean());
        Assert.False(created.Payload.GetProperty("outsideWorkspace").GetBoolean());
        Assert.False(File.Exists(Path.Combine(SamplesDir, "x.csv")));

        var ok = await ToolAsync(host, "propose_file_edit", new { path = "samples/edit.txt", edits = new[] { new { oldText = "alpha", newText = "ALPHA" } }, summary = "edit" });
        Assert.False(ok.IsError);
        Assert.Equal("alpha\nbeta\nbeta\n", File.ReadAllText(Path.Combine(SamplesDir, "edit.txt")));

        var missing = await ToolAsync(host, "propose_file_edit", new { path = "samples/edit.txt", edits = new[] { new { oldText = "gamma", newText = "g" } }, summary = "edit" });
        Assert.True(missing.IsError);
        var twice = await ToolAsync(host, "propose_file_edit", new { path = "samples/edit.txt", edits = new[] { new { oldText = "beta", newText = "b" } }, summary = "edit" });
        Assert.True(twice.IsError);

        Assert.True((await ToolAsync(host, "propose_file_edit", new { path = "profiles/a/b.decision.json", content = "{}", summary = "s" })).IsError);
        Assert.True((await ToolAsync(host, "propose_file_edit", new { path = "pipelines/a/b.pipeline.json", content = "{}", summary = "s" })).IsError);
        Assert.True((await ToolAsync(host, "propose_file_edit", new { path = "samples/.git/hook.txt", content = "x", summary = "s" })).IsError);
        Assert.True((await ToolAsync(host, "propose_file_edit", new { path = outsideTarget, content = "x", summary = "s" })).IsError);
        Assert.True((await ToolAsync(host, "propose_file_edit", new { path = "samples/y.csv", content = "x" })).IsError); // no summary
        Assert.True((await ToolAsync(host, "propose_file_edit", new { path = "samples/y.csv", content = "x", copyFrom = "samples/edit.txt", summary = "s" })).IsError); // two modes

        var outsideAllowedHost = CreateFileHost(AttachDir, outsideTarget);
        var outside = await ToolAsync(outsideAllowedHost, "propose_file_edit", new { path = outsideTarget, content = "x", summary = "s" });
        Assert.False(outside.IsError);
        Assert.True(outside.Payload.GetProperty("outsideWorkspace").GetBoolean());
        Assert.False(File.Exists(outsideTarget));

        var copy = await ToolAsync(host, "propose_file_edit", new { path = "profiles/finance/a.xlsx", copyFrom = Path.Combine(AttachDir, "book.xlsx"), summary = "place" });
        Assert.False(copy.IsError);
        Assert.Equal("copy", copy.Payload.GetProperty("mode").GetString());
        Assert.True(copy.Payload.GetProperty("binary").GetBoolean());
        Assert.False(Directory.Exists(Path.Combine(ProfilesDir, "finance")));

        var intoAttachments = await ToolAsync(host, "propose_file_edit", new { path = Path.Combine(AttachDir, "new.txt"), content = "x", summary = "s" });
        Assert.True(intoAttachments.IsError);
        Assert.False(File.Exists(Path.Combine(AttachDir, "new.txt")));
    }

    [Fact]
    public void ChatFileService_Apply_GuardsOverwritesAndKeepsEncoding()
    {
        Directory.CreateDirectory(SamplesDir);
        Directory.CreateDirectory(_outsideDirectory);
        var service = new ChatFileService(ChatFileScope.Create(ProfilesDir, PipelineStore.DefaultDirectoryFor(ProfilesDir), AttachDir));

        // New file: expectedSha256 "" writes it.
        var created = service.Apply(new ChatFileEditRequest { Path = "samples/new.txt", Content = "hello\n", ExpectedSha256 = "" });
        Assert.True(created.Ok, created.Error);
        Assert.True(created.Created);
        Assert.Equal("hello\n", File.ReadAllText(Path.Combine(SamplesDir, "new.txt")));

        // Existing Shift_JIS + CRLF file.
        var target = Path.Combine(SamplesDir, "sjis.csv");
        var original = ShiftJis().GetBytes("名前,値\r\nあ,1\r\n");
        File.WriteAllBytes(target, original);
        var req = new ChatFileEditRequest { Path = "samples/sjis.csv", Content = "名前,値\nい,2\n" };

        var noSha = service.Apply(req);
        Assert.False(noSha.Ok);
        Assert.NotNull(noSha.Error);
        Assert.Equal(original, File.ReadAllBytes(target));

        req.ExpectedSha256 = "";
        var emptySha = service.Apply(req);
        Assert.False(emptySha.Ok);
        Assert.True(emptySha.Conflict);
        Assert.Equal(original, File.ReadAllBytes(target));

        req.ExpectedSha256 = ChatFileService.Sha256Hex([1, 2, 3]);
        var stale = service.Apply(req);
        Assert.False(stale.Ok);
        Assert.True(stale.Conflict);
        Assert.Equal(original, File.ReadAllBytes(target));

        req.ExpectedSha256 = ChatFileService.Sha256Hex(original);
        var good = service.Apply(req);
        Assert.True(good.Ok, good.Error);
        Assert.False(good.Created);
        Assert.Equal(ShiftJis().GetBytes("名前,値\r\nい,2\r\n"), File.ReadAllBytes(target));
        Assert.Empty(Directory.GetFiles(SamplesDir, "*.tmp"));

        // Outside the workspace: only for a path the user wrote, and only with confirmation.
        var outside = Path.Combine(_outsideDirectory, "o.txt");
        var withMention = new ChatFileService(ChatFileScope.Create(ProfilesDir, null, AttachDir, [outside]));
        var unconfirmed = withMention.Apply(new ChatFileEditRequest { Path = outside, Content = "x", ExpectedSha256 = "" });
        Assert.False(unconfirmed.Ok);
        Assert.False(File.Exists(outside));
        var confirmed = withMention.Apply(new ChatFileEditRequest { Path = outside, Content = "x", ExpectedSha256 = "", ConfirmOutside = true });
        Assert.True(confirmed.Ok, confirmed.Error);
        Assert.True(File.Exists(outside));

        var notMentioned = service.Apply(new ChatFileEditRequest { Path = Path.Combine(_outsideDirectory, "p.txt"), Content = "x", ExpectedSha256 = "", ConfirmOutside = true });
        Assert.False(notMentioned.Ok);
    }

    [Fact]
    public void ChatFileScope_ExtractPaths_HandlesQuotesJapaneseSuffixAndPlainText()
    {
        Directory.CreateDirectory(Path.Combine(_tempDirectory, "data"));
        var xlsx = Path.Combine(_tempDirectory, "data", "a.xlsx");
        File.WriteAllBytes(xlsx, BuildXlsx());

        var trimmed = ChatFileScope.ExtractPaths($"{xlsx}を読んで");
        Assert.Equal([xlsx], trimmed);

        var quoted = ChatFileScope.ExtractPaths("見て \"C:\\my data\\file name.csv\" お願い");
        Assert.Equal(["C:\\my data\\file name.csv"], quoted);

        var quotedPosix = ChatFileScope.ExtractPaths("見て \"/Users/me/my docs/a.csv\" お願い");
        Assert.Equal(["/Users/me/my docs/a.csv"], quotedPosix);

        var barePosix = ChatFileScope.ExtractPaths("/Users/me/a.xlsxを読んで");
        Assert.Equal(["/Users/me/a.xlsx"], barePosix);

        Assert.Empty(ChatFileScope.ExtractPaths("see https://example.com/a/b for details"));

        if (!OperatingSystem.IsWindows())
        {
            var mentioned = "/Users/me/my docs/a.csv";
            var scope = ChatFileScope.Create(ProfilesDir, null, AttachDir, [mentioned]);
            Assert.Contains(mentioned, scope.MentionedPaths);
            Assert.Null(scope.CheckRead(mentioned));
        }

        Assert.Empty(ChatFileScope.ExtractPaths("just a sentence about samples/x.csv and nothing absolute"));
        Assert.Empty(ChatFileScope.ExtractPaths(null));
        Assert.Empty(ChatFileScope.ExtractPaths("   "));
    }

    [Fact]
    public void BuildPrompt_AttachmentsBlock_AndSystemPromptMentionsFileTools()
    {
        var with = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "see file",
            Attachments = [new ChatAttachment { Name = "data.csv", Path = "C:\\chat\\attachments\\x\\data.csv", Size = 2048 }]
        });
        Assert.Contains("[Attachments]", with);
        Assert.Contains("data.csv", with);
        Assert.Contains("2 KB", with);
        Assert.Contains("C:\\chat\\attachments\\x\\data.csv", with);

        var without = ChatService.BuildPrompt(new ChatSendRequest { Message = "see file" });
        Assert.DoesNotContain("[Attachments]", without);

        var system = ChatService.BuildSystemPrompt();
        Assert.Contains("read_local_file", system);
        Assert.Contains("propose_file_edit", system);
    }

    private sealed class CapturingBackend(string? output = null, bool ok = true, string? followUp = null) : IChatAgentBackend
    {
        public ChatTurnRequest? Last { get; private set; }
        public string Id => "fake";
        public Task<ChatBackendStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatBackendStatus { Id = Id, Name = Id, Available = true });
        public Task<IReadOnlyList<ChatModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ChatModelInfo>>([]);
        public async IAsyncEnumerable<ChatEvent> RunTurnAsync(ChatTurnRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var reply = Last == null ? output : followUp;
            Last = request;
            await Task.Yield();
            foreach (var ch in reply ?? "") yield return ChatEvent.TextDelta(ch.ToString());
            yield return new ChatEvent { Type = "done", Ok = ok, SessionId = "captured", CostUsd = 0.01, DurationMs = 20 };
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectChat_SplitMarkerRequiresSuccessfulCompletion(bool ok)
    {
        var backend = new CapturingBackend("Review\r\n```decision-proposal\r\n" +
            """{"tool":"propose_try_input","input":{"contextText":"sample"}}""" + "\r\n```", ok);
        var profiles = new DecisionProfileStore(ProfilesDir);
        var mock = new MockDecisionBackend();
        var execution = new DecisionExecutionService(profiles, mock, mock);
        var pipelines = new PipelineStore(Path.Combine(_tempDirectory, "pipelines"));
        var authoring = new ChatAuthoring(profiles, execution, pipelines, new PipelineExecutionService(
            profiles, execution, pipelines, new PipelineRunStore(Path.Combine(_tempDirectory, "runs")), new ScriptExecutionService()));
        var service = new ChatService([backend], new ChatLogStore(ChatDir),
            () => throw new InvalidOperationException("MCP must not be resolved"), ChatDir, authoring);
        var request = new ChatSendRequest
        {
            Backend = backend.Id, Direct = true, Message = "Sample",
            Editor = new ChatEditorContext { View = "pipeline", PipelineKey = "existing",
                Pipeline = JsonSerializer.SerializeToElement(new { name = "active-snapshot" }) }
        };
        var events = new List<ChatEvent>();
        await foreach (var ev in service.SendAsync(request)) events.Add(ev);
        Assert.True(backend.Last!.Direct);
        Assert.Contains("active-snapshot", backend.Last.Prompt);
        Assert.Contains("pipelineSchema", backend.Last.SystemPrompt);
        Assert.Contains("# Starting from a goal", backend.Last.SystemPrompt);
        Assert.Contains("- ask_user_choice:", backend.Last.SystemPrompt);
        Assert.DoesNotContain("recommendedWorkflow", backend.Last.SystemPrompt);
        Assert.Equal("Review\r\n", string.Concat(events.Where(e => e.Type == "text").Select(e => e.Text)));
        Assert.Equal(ok ? 1 : 0, events.Count(e => e.Type == "proposal"));
        Assert.Equal(ok, events.Last().Ok);
    }

    [Theory]
    [InlineData("Checking.```decision-request\n{0}\n```", "Checking.", 1)] // right after a sentence (GitHub Copilot does this)
    [InlineData("Use `x` and ``y``.```decision-request\n{0}\n``````decision-request\n{0}\n```", "Use `x` and ``y``.", 1)] // repeated, fences touching
    [InlineData("A```decision-request\n{0}\n```\nB```decision-request\n{1}\n```", "AB", 2)]
    [InlineData("```json\n{0}\n```", "```json\n{0}\n```", 0)] // ordinary code stays text
    [InlineData("``````decision-request\n{0}\n```", "```", 1)]
    public async Task DirectChat_FindsBlocksThatDoNotStartALine(string template, string prose, int requests)
    {
        string Fill(string s) => s.Replace("{0}", """{"tool":"list_decision_profiles","input":{}}""").Replace("{1}", """{"tool":"list_decision_pipelines","input":{}}""");
        var profiles = new DecisionProfileStore(ProfilesDir);
        var mock = new MockDecisionBackend();
        var execution = new DecisionExecutionService(profiles, mock, mock);
        var pipelines = new PipelineStore(Path.Combine(_tempDirectory, "pipelines"));
        var authoring = new ChatAuthoring(profiles, execution, pipelines, new PipelineExecutionService(
            profiles, execution, pipelines, new PipelineRunStore(Path.Combine(_tempDirectory, "runs")), new ScriptExecutionService()));
        var backend = new CapturingBackend(Fill(template), followUp: requests > 0 ? "|done" : null);
        var service = new ChatService([backend], new ChatLogStore(ChatDir),
            () => throw new InvalidOperationException("No MCP"), ChatDir, authoring);
        var events = new List<ChatEvent>();
        await foreach (var ev in service.SendAsync(new ChatSendRequest { Backend = backend.Id, Direct = true, Message = "test" }))
            events.Add(ev);
        Assert.Equal(requests, events.Count(e => e.Type == "tool"));
        Assert.DoesNotContain(events, e => e.Type == "error" || e is { Type: "toolResult", Ok: false });
        Assert.Equal(Fill(prose) + (requests > 0 ? "|done" : ""), string.Concat(events.Where(e => e.Type == "text").Select(e => e.Text)));
    }

    [Fact]
    public async Task DirectChat_BrokenRequestJsonIsReturnedToTheModel()
    {
        var profiles = new DecisionProfileStore(ProfilesDir);
        var mock = new MockDecisionBackend();
        var execution = new DecisionExecutionService(profiles, mock, mock);
        var pipelines = new PipelineStore(Path.Combine(_tempDirectory, "pipelines"));
        var authoring = new ChatAuthoring(profiles, execution, pipelines, new PipelineExecutionService(
            profiles, execution, pipelines, new PipelineRunStore(Path.Combine(_tempDirectory, "runs")), new ScriptExecutionService()));
        var backend = new CapturingBackend("```decision-request\n{\"tool\":\"test_draft_profile\",}}\n```\n", followUp: "fixed");
        var service = new ChatService([backend], new ChatLogStore(ChatDir),
            () => throw new InvalidOperationException("No MCP"), ChatDir, authoring);
        var events = new List<ChatEvent>();
        await foreach (var ev in service.SendAsync(new ChatSendRequest { Backend = backend.Id, Direct = true, Message = "test" }))
            events.Add(ev);
        Assert.Contains("Invalid request JSON", backend.Last!.Prompt);
        Assert.DoesNotContain(events, e => e.Type == "error");
        Assert.True(events[^1].Ok);
    }

    [Theory]
    [InlineData("}", true)]
    [InlineData("}\n}", true)]
    [InlineData(",", false)]
    public async Task DirectChat_AcceptsSurplusClosingBraces(string tail, bool ok)
    {
        var backend = new CapturingBackend("~~~decision-proposal\n".Replace('~', '`') +
            """{"tool":"propose_try_input","input":{"summary":"s","contextText":"sample"}}""" + tail + "\n~~~".Replace('~', '`'));
        var service = new ChatService([backend], new ChatLogStore(ChatDir), () => throw new InvalidOperationException("No MCP"), ChatDir, NewAuthoring(out _));
        var events = await Collect(service, new ChatSendRequest { Backend = backend.Id, Direct = true, Message = "sample" });
        Assert.Equal(ok ? 1 : 0, events.Count(e => e.Type == "proposal" && e.ContextText == "sample"));
        Assert.Equal(ok ? 0 : 1, events.Count(e => e.Type == "error"));
    }

    [Theory]
    [InlineData(true)]  // one brace too many after the profile: testSuite lands next to input
    [InlineData(false)] // one too few: testSuite lands inside the profile
    public async Task DirectChat_KeepsTestsWhenTheProfileIsClosedAtTheWrongPlace(bool tooEarly)
    {
        var profile = JsonSerializer.Serialize(DraftProfile());
        var json = """{"tool":"propose_decision_profile","input":{"profileKey":"risk/chat-draft","summary":"s","profile":"""
            + (tooEarly ? profile + "}" : profile[..^1]) + ",\"testSuite\":" + JsonSerializer.Serialize(DraftSuite()) + (tooEarly ? "}}" : "}}}");
        var backend = new CapturingBackend("~~~decision-proposal\n".Replace('~', '`') + json + "\n~~~".Replace('~', '`'));
        var service = new ChatService([backend], new ChatLogStore(ChatDir), () => throw new InvalidOperationException("No MCP"), ChatDir, NewAuthoring(out _));
        var events = await Collect(service, new ChatSendRequest { Backend = backend.Id, Direct = true, Message = "new" });
        var card = Assert.Single(events, e => e.Type == "proposal");
        Assert.Equal(2, card.TestSuite!.Value.GetProperty("cases").GetArrayLength());
    }

    [Fact]
    public async Task DirectChat_ReadsAcrossScreensTestsAndProposesBothWithoutSaving()
    {
        var profiles = new DecisionProfileStore(ProfilesDir);
        var mock = new MockDecisionBackend();
        var execution = new DecisionExecutionService(profiles, mock, mock);
        var pipelines = new PipelineStore(Path.Combine(_tempDirectory, "pipelines"));
        var authoring = new ChatAuthoring(profiles, execution, pipelines, new PipelineExecutionService(
            profiles, execution, pipelines, new PipelineRunStore(Path.Combine(_tempDirectory, "runs")), new ScriptExecutionService()));
        var profile = JsonSerializer.SerializeToElement(DraftProfile()).Deserialize<DecisionProfile>()!;
        var suite = JsonSerializer.SerializeToElement(DraftSuite()).Deserialize<DecisionTestSuite>()!;
        profiles.SaveProfile("items/chat-draft", profile, suite);
        pipelines.SavePipeline("items/flow", new PipelineDefinition { Id = "flow", Name = "saved-flow", ProfileKey = "items/chat-draft" });
        Directory.CreateDirectory(Path.Combine(_tempDirectory, "samples"));
        File.WriteAllText(Path.Combine(_tempDirectory, "samples", "info.txt"), "sample-content");
        static string Block(string tool, object input) => "```decision-" + (tool.StartsWith("propose_") ? "proposal" : "request") +
            "\n" + JsonSerializer.Serialize(new { tool, input }) + "\n```\n";
        var key = new { profileKey = "items/chat-draft" };
        var requests = Block("get_decision_profile", key)
            + Block("get_decision_pipeline", new { pipelineKey = "items/flow" })
            + Block("read_local_file", new { path = "samples" })
            + Block("read_local_file", new { path = "samples/info.txt" })
            + Block("run_decision_tests", key)
            + Block("test_draft_profile", new { profile, testSuite = suite })
            + Block("run_decision_profile", new { key.profileKey, text = "example" })
            + Block("run_decision_tests", new { key.profileKey, mode = "live" });
        var proposals = Block("propose_decision_profile", new { profileKey = "new/chat-draft", profile, testSuite = suite })
            + Block("propose_decision_pipeline", new { pipelineKey = "new/batch", pipeline = new { id = "batch", profileKey = "new/chat-draft" } });
        var backend = new CapturingBackend(requests, followUp: proposals);
        var service = new ChatService([backend], new ChatLogStore(ChatDir),
            () => throw new InvalidOperationException("No MCP"), ChatDir, authoring);
        var request = new ChatSendRequest { Backend = backend.Id, Direct = true, Message = "Create both",
            Editor = new ChatEditorContext { View = "profile", PipelineKey = "items/flow", PipelineDirty = true,
                Pipeline = JsonSerializer.SerializeToElement(new { id = "flow", name = "edited-flow" }) } };
        Assert.Contains("edited-flow", ChatService.BuildPrompt(request));
        var events = new List<ChatEvent>();
        await foreach (var ev in service.SendAsync(request)) events.Add(ev);
        Assert.Equal("captured", backend.Last!.BackendSessionId);
        Assert.Contains("edited-flow", backend.Last.Prompt);
        Assert.DoesNotContain("saved-flow", backend.Last.Prompt);
        Assert.Contains("sample-content", backend.Last.Prompt);
        Assert.Contains("info.txt", backend.Last.Prompt);
        Assert.Contains("isRisky", backend.Last.Prompt);
        var results = events.Where(x => x.Type == "toolResult").ToList();
        Assert.Equal(10, results.Count);
        Assert.Single(results, x => x.Ok == false);
        Assert.Contains("opt-in", results[7].Text);
        Assert.Equal(2, JsonDocument.Parse(results[4].Text!).RootElement.GetProperty("result").GetProperty("passed").GetInt32());
        var cards = events.Where(x => x.Type == "proposal").ToList();
        Assert.Equal(2, cards.Count);
        Assert.Equal(cards[0].ProfileKey, cards[1].Pipeline!.Value.GetProperty("profileKey").GetString());
        Assert.Equal(0.02, events[^1].CostUsd);
        Assert.Equal(40, events[^1].DurationMs);
        Assert.False(Directory.Exists(Path.Combine(ProfilesDir, "new")));
        Assert.False(Directory.Exists(Path.Combine(pipelines.RootDirectory, "new")));
    }

    [Fact]
    public async Task ChatService_PassesAttachmentsDirAndMentionedPathsToMcpLaunch()
    {
        var backend = new CapturingBackend();
        var logs = new ChatLogStore(ChatDir);
        var service = new ChatService([backend], logs, () => new McpLaunchSpec("mcp", ["--chat"]), Path.Combine(ChatDir, "work"));
        var outsideFile = Path.Combine(_outsideDirectory, "data file.csv");

        await foreach (var _ in service.SendAsync(new ChatSendRequest { Backend = "fake", Message = $"読んで \"{outsideFile}\" お願いします" })) { }

        var args = backend.Last!.Mcp.Args.ToList();
        Assert.Equal("--chat", args[0]);
        var ai = args.IndexOf("--chat-attachments");
        Assert.True(ai >= 0);
        Assert.Equal(service.AttachmentsDirectory, args[ai + 1]);
        var li = args.IndexOf("--chat-allow");
        Assert.True(li >= 0);
        Assert.Equal(ChatFileScope.Normalize(outsideFile), args[li + 1]);

        // A turn without any absolute path adds no --chat-allow.
        await foreach (var _ in service.SendAsync(new ChatSendRequest { Backend = "fake", Message = "no paths here" })) { }
        Assert.DoesNotContain("--chat-allow", backend.Last!.Mcp.Args);
        Assert.Contains("--chat-attachments", backend.Last.Mcp.Args);
    }

    [Fact]
    public async Task FileEndpoints_UploadProposePreviewApplyFlow()
    {
        Directory.CreateDirectory(ProfilesDir);
        Directory.CreateDirectory(_outsideDirectory);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("ProfilesDir", ProfilesDir)
            .UseSetting("HistoryFile", Path.Combine(_tempDirectory, "history.jsonl"))
            .UseSetting("ChatDir", ChatDir)
            .UseSetting("Chat:EnableMock", "true"));
        using var client = factory.CreateClient();

        var csvBytes = new UTF8Encoding(false).GetBytes("id,名前\n1,りんご\n");
        using var plainContent = new StringContent("id,name\n", Encoding.UTF8, "text/plain");
        using var plainUpload = await client.PostAsync("/api/chat/attachments?name=plain.csv", plainContent);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, plainUpload.StatusCode);

        using var uploadContent = new ByteArrayContent(csvBytes);
        uploadContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        using var upload = await client.PostAsync("/api/chat/attachments?name=data.csv", uploadContent);
        upload.EnsureSuccessStatusCode();
        var att = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var attPath = att.GetProperty("path").GetString()!;
        Assert.Equal("data.csv", att.GetProperty("name").GetString());
        Assert.Equal(csvBytes.Length, att.GetProperty("size").GetInt64());
        Assert.True(ChatFileScope.IsUnder(Path.GetFullPath(attPath), Path.GetFullPath(AttachDir)));
        Assert.Equal(csvBytes, File.ReadAllBytes(attPath));

        using var noName = await client.PostAsync("/api/chat/attachments", new ByteArrayContent(csvBytes));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, noName.StatusCode);

        var events = await SendChatAsync(client, new
        {
            backend = "mock",
            message = "please propose-file",
            attachments = new[] { new { name = "data.csv", path = attPath, size = csvBytes.Length } }
        });
        var chatId = events[0].GetProperty("chatId").GetString()!;
        var proposal = Assert.Single(events, e => e.GetProperty("type").GetString() == "proposal");
        Assert.Equal("file", proposal.GetProperty("proposalKind").GetString());
        Assert.Equal("samples/chat-mock/data.csv", proposal.GetProperty("filePath").GetString());
        Assert.Equal(Path.GetFullPath(attPath), Path.GetFullPath(proposal.GetProperty("copyFrom").GetString()!), ignoreCase: true);

        var session = await client.GetFromJsonAsync<JsonElement>($"/api/chat/sessions/{chatId}");
        var userEntry = session.GetProperty("entries").EnumerateArray().First(e => e.GetProperty("kind").GetString() == "user");
        Assert.Equal("data.csv", userEntry.GetProperty("attachments")[0].GetProperty("name").GetString());
        var raw = await client.GetStringAsync($"/api/chat/sessions/{chatId}/log?raw=true");
        Assert.Contains("[Attachments]", raw);

        var written = Path.Combine(_tempDirectory, "samples", "chat-mock", "data.csv");
        Assert.False(File.Exists(written));

        using var previewRes = await client.PostAsJsonAsync("/api/chat/files/preview", new { chatId, path = "samples/chat-mock/data.csv", copyFrom = attPath });
        previewRes.EnsureSuccessStatusCode();
        var preview = await previewRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(preview.GetProperty("exists").GetBoolean());
        Assert.False(preview.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String);
        Assert.False(File.Exists(written));

        using var apply = await client.PostAsJsonAsync("/api/chat/files/apply", new { chatId, path = "samples/chat-mock/data.csv", copyFrom = attPath, expectedSha256 = "" });
        Assert.Equal(System.Net.HttpStatusCode.OK, apply.StatusCode);
        Assert.Equal(csvBytes, File.ReadAllBytes(written));
        Assert.Contains("\"kind\":\"fileWrite\"", await client.GetStringAsync($"/api/chat/sessions/{chatId}/log"));

        using var again = await client.PostAsJsonAsync("/api/chat/files/apply", new { chatId, path = "samples/chat-mock/data.csv", copyFrom = attPath, expectedSha256 = "" });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, again.StatusCode);

        var outsidePath = Path.Combine(_outsideDirectory, "evil.txt");
        using var outside = await client.PostAsJsonAsync("/api/chat/files/apply", new { path = outsidePath, content = "x", expectedSha256 = "", confirmOutside = true });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, outside.StatusCode);
        Assert.False(File.Exists(outsidePath));

        // A forged attachment path (outside the attachments folder) is dropped from the prompt and the log.
        var secret = Path.Combine(_outsideDirectory, "secret.txt");
        File.WriteAllText(secret, "secret");
        var forged = await SendChatAsync(client, new
        {
            backend = "mock",
            message = "hello",
            attachments = new[] { new { name = "secret.txt", path = secret, size = 6 } }
        });
        var forgedId = forged[0].GetProperty("chatId").GetString()!;
        var forgedSession = await client.GetFromJsonAsync<JsonElement>($"/api/chat/sessions/{forgedId}");
        var forgedUser = forgedSession.GetProperty("entries").EnumerateArray().First(e => e.GetProperty("kind").GetString() == "user");
        Assert.False(forgedUser.TryGetProperty("attachments", out _));
        var forgedRaw = await client.GetStringAsync($"/api/chat/sessions/{forgedId}/log?raw=true");
        Assert.DoesNotContain("[Attachments]", forgedRaw);
        Assert.DoesNotContain("secret.txt", forgedRaw);
    }

    [Fact]
    public async Task ToolsEndpoint_ReturnsAllowedChatToolsCatalog()
    {
        Directory.CreateDirectory(ProfilesDir);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("ProfilesDir", ProfilesDir)
            .UseSetting("HistoryFile", Path.Combine(_tempDirectory, "history.jsonl"))
            .UseSetting("ChatDir", ChatDir));
        using var client = factory.CreateClient();

        var tools = await client.GetFromJsonAsync<List<ChatToolDescriptor>>("/api/chat/tools");
        Assert.NotNull(tools);
        Assert.Equal(ChatToolNames.AllowedChatTools, tools!.Select(t => t.Name).ToArray());
        Assert.Equal(McpServerHost.ChatTools.ToHashSet(), tools.Select(t => t.Name).ToHashSet());
        Assert.All(tools, t =>
        {
            Assert.False(string.IsNullOrWhiteSpace(t.Category));
            Assert.Contains(t.Access, new[] { "read", "run", "propose" });
        });
        foreach (var proposalTool in ChatToolNames.ProposalTools)
        {
            var entry = Assert.Single(tools, t => t.Name == proposalTool);
            Assert.Equal("propose", entry.Access);
        }
    }

    [Fact]
    public async Task PreprocessLlmAndTriagePattern_SyncedInPromptGuideAndProposal()
    {
        var system = ChatService.BuildSystemPrompt();
        Assert.Contains("preprocess.llm", system);
        Assert.Contains("Triage -> Enrich -> Re-decide", system);

        var host = CreateHost(chatMode: true);
        var guide = await ToolAsync(host, "get_authoring_guide", new { });
        Assert.False(guide.IsError);
        var guideRaw = guide.Payload.GetRawText();
        Assert.Contains("preprocessLlm", guideRaw);
        Assert.Contains("triageEnrichRedecide", guideRaw);

        // Save a dummy target profile so propose_decision_pipeline validates cleanly.
        var profileStore = new DecisionProfileStore(ProfilesDir);
        profileStore.SaveProfile("test/gate", new DecisionProfile
        {
            Id = "gate",
            Name = "Gate",
            PrimaryQuestion = "q",
            Questions = [new DecisionQuestionDef { Kind = "boolean", Name = "q", Instructions = "ok?" }],
            Routes = [new DecisionRouteDef { Id = "ok", Label = "OK", Condition = new DecisionRouteCondition { IsDefault = true } }]
        });

        var proposal = await ToolAsync(host, "propose_decision_pipeline", new
        {
            pipelineKey = "test/extract-pipe",
            summary = "Add LLM extraction in Step 2",
            pipeline = new
            {
                id = "extract-pipe",
                name = "Extract Pipe",
                profileKey = "test/gate",
                input = new { sourceType = "files" },
                preprocess = new
                {
                    enabled = false,
                    contextKind = "text",
                    contextTemplate = "{{summary}}",
                    llm = new
                    {
                        enabled = true,
                        engine = "claude",
                        model = "haiku",
                        prompt = "Extract from {{content}}",
                        outputSchema = new
                        {
                            type = "object",
                            required = new[] { "summary" },
                            additionalProperties = false,
                            properties = new { summary = new { type = "string" } }
                        }
                    }
                }
            }
        });
        Assert.False(proposal.IsError);
        Assert.True(proposal.Payload.GetProperty("proposed").GetBoolean());
        Assert.Empty(proposal.Payload.GetProperty("warnings").EnumerateArray().ToList());
    }

    // ---------------------------------------------------------------- token savings (pipeline edits / unchanged snapshots / relaxed JSON)

    private ChatAuthoring NewAuthoring(out PipelineStore pipelines)
    {
        var profiles = new DecisionProfileStore(ProfilesDir);
        var mock = new MockDecisionBackend();
        var execution = new DecisionExecutionService(profiles, mock, mock);
        pipelines = new PipelineStore(Path.Combine(_tempDirectory, "pipelines"));
        return new ChatAuthoring(profiles, execution, pipelines, new PipelineExecutionService(
            profiles, execution, pipelines, new PipelineRunStore(Path.Combine(_tempDirectory, "runs")), new ScriptExecutionService()));
    }

    private static System.Text.Json.Nodes.JsonObject EditBase() => System.Text.Json.Nodes.JsonNode.Parse("""
        {"id":"flow","name":"点検","preprocess":{"enabled":true,"script":"$a = 1\r\n$out = 'C:\\temp'\r\nWrite-Output $a"},
         "branches":[{"id":"action","label":"要対応","postActions":[]},{"id":"ok","label":"問題なし"}],
         "postActions":[{"id":"export","script":"Export-Csv x.csv"},{"id":"toast","script":"notify"}]}
        """)!.AsObject();

    [Fact]
    public void PipelineEdits_AppliesTextValueAppendAndRemoveInOrder()
    {
        var edits = System.Text.Json.Nodes.JsonNode.Parse("""
            [
              {"path":"preprocess.script","oldText":"$out = 'C:\\temp'\nWrite-Output","newText":"$out = 'D:\\docs'\nWrite-Output"},
              {"path":"branches[id=action].label","value":"要対応 (至急)"},
              {"path":"branches[0].postActions[+]","value":{"id":"mail","script":"send"}},
              {"path":"postActions[id=toast]","remove":true},
              {"path":"stepNotes.post","value":"Excel に変更"},
              {"path":"Name","value":"VM 点検"}
            ]
            """)!.AsArray();
        var (result, error) = PipelineEdits.Apply(EditBase(), edits);
        Assert.Null(error);
        Assert.Equal("$a = 1\r\n$out = 'D:\\docs'\r\nWrite-Output $a", result!["preprocess"]!["script"]!.GetValue<string>());
        Assert.Equal("要対応 (至急)", result["branches"]![0]!["label"]!.GetValue<string>());
        Assert.Equal("mail", result["branches"]![0]!["postActions"]![0]!["id"]!.GetValue<string>());
        Assert.Single(result["postActions"]!.AsArray());
        Assert.Equal("Excel に変更", result["stepNotes"]!["post"]!.GetValue<string>());
        Assert.Equal("VM 点検", result["name"]!.GetValue<string>());
        Assert.False(result.ContainsKey("Name"));
    }

    [Theory]
    [InlineData("a\r\nb", "b", "# x\nb", "a\r\n# x\r\nb")]   // one line replaced by several
    [InlineData("a\nb", "b", "# x\r\nb", "a\n# x\nb")]
    [InlineData("a\r\nb", "a\r\nb", "a\nc", "a\r\nc")]
    [InlineData("a", "a", "a\nb", "a\nb")]                    // no line break to follow
    public void PipelineEdits_NewTextTakesTheLineBreaksOfTheField(string script, string oldText, string newText, string expected)
    {
        var edits = JsonSerializer.SerializeToNode(new[] { new { path = "script", oldText, newText } })!.AsArray();
        var (result, error) = PipelineEdits.Apply(new System.Text.Json.Nodes.JsonObject { ["script"] = script }, edits);
        Assert.Null(error);
        Assert.Equal(expected, result!["script"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("""[{"path":"preprocess.script","oldText":"missing","newText":"x"}]""", "not found")]
    [InlineData("""[{"path":"postActions[0].script","oldText":"x","newText":"y"},{"path":"preprocess.script","oldText":"$","newText":"%"}]""", "more than once")]
    [InlineData("""[{"path":"branches[id=nope].label","value":"x"}]""", "no item with id")]
    [InlineData("""[{"path":"branches[9]","remove":true}]""", "out of range")]
    [InlineData("""[{"path":"name","value":"x","remove":true}]""", "exactly one")]
    [InlineData("""[{"path":"branches[+].label","value":"x"}]""", "[+]")]
    [InlineData("""[{"path":"preprocess.enabled","oldText":"true","newText":"false"}]""", "not a string")]
    public void PipelineEdits_RejectsEditsThatDoNotApply(string edits, string expected)
    {
        var original = EditBase();
        var (result, error) = PipelineEdits.Apply(original, System.Text.Json.Nodes.JsonNode.Parse(edits)!.AsArray());
        Assert.Null(result);
        Assert.Contains(expected, error);
        Assert.Equal(EditBase().ToJsonString(), original.ToJsonString()); // the base is never modified
    }

    [Fact]
    public void BuildPrompt_KeepsJapaneseAndSkipsKnownSnapshots()
    {
        var request = new ChatSendRequest
        {
            Message = "hi", Direct = true,
            Editor = new ChatEditorContext { View = "pipeline", PipelineKey = "infra/vm",
                Pipeline = JsonSerializer.SerializeToElement(new { id = "vm", name = "Azure VM 点検", description = "要対応を振り分ける" }) }
        };
        var hashes = new List<string>();
        var first = ChatService.BuildPrompt(request, null, hashes);
        Assert.Contains("Azure VM 点検", first);
        Assert.DoesNotContain("\\u", first);
        Assert.Single(hashes);

        var again = ChatService.BuildPrompt(request, hashes, new List<string>());
        Assert.DoesNotContain("Azure VM 点検", again);
        Assert.Contains("Current pipeline (use as the edit base): (unchanged", again);

        request.Editor.Pipeline = JsonSerializer.SerializeToElement(new { id = "vm", name = "Azure VM 点検 v2" });
        Assert.Contains("Azure VM 点検 v2", ChatService.BuildPrompt(request, hashes, new List<string>()));
    }

    [Fact]
    public async Task DirectChat_ResendsOnlyChangedSnapshotsWithinOneSession()
    {
        var authoring = NewAuthoring(out _);
        var backend = new CapturingBackend("ok", followUp: "ok");
        var service = new ChatService([backend], new ChatLogStore(ChatDir), () => throw new InvalidOperationException("No MCP"), ChatDir, authoring);
        ChatSendRequest Request(string? chatId, string name) => new()
        {
            ChatId = chatId, Backend = backend.Id, Direct = true, Message = "hi",
            Editor = new ChatEditorContext { View = "pipeline", PipelineKey = "ops/flow", PipelineDirty = true,
                Pipeline = JsonSerializer.SerializeToElement(new { id = "flow", name }) }
        };
        async Task<List<ChatEvent>> Send(ChatSendRequest r)
        {
            var list = new List<ChatEvent>();
            await foreach (var ev in service.SendAsync(r)) list.Add(ev);
            return list;
        }

        var first = await Send(Request(null, "snapshot-one"));
        var chatId = first[0].ChatId;
        Assert.Contains("snapshot-one", backend.Last!.Prompt);
        await Send(Request(chatId, "snapshot-one"));
        Assert.DoesNotContain("snapshot-one", backend.Last!.Prompt);
        Assert.Contains("(unchanged", backend.Last.Prompt);
        await Send(Request(chatId, "snapshot-two"));
        Assert.Contains("snapshot-two", backend.Last!.Prompt);

        // A different backend session (here: switching off direct mode is refused without MCP, so use a new chat) sends everything again.
        await Send(Request(null, "snapshot-two"));
        Assert.Contains("snapshot-two", backend.Last!.Prompt);
    }

    [Fact]
    public async Task DirectChat_ExpandsPipelineEditsAgainstTheDraftAndRetriesFailedEdits()
    {
        var authoring = NewAuthoring(out var pipelines);
        pipelines.SavePipeline("ops/flow", new PipelineDefinition { Id = "flow", Name = "saved-name" });
        static string Proposal(object edits) => "Fixing it.\n```decision-proposal\n"
            + JsonSerializer.Serialize(new { tool = "propose_decision_pipeline", input = new { pipelineKey = "ops/flow", summary = "fix output", edits } })
            + "\n```\n";
        var bad = Proposal(new object[] { new { path = "preprocess.script", oldText = "C:\\nowhere", newText = "x" } });
        var good = Proposal(new object[]
        {
            new { path = "preprocess.script", oldText = "C:\\temp", newText = "D:\\docs" },
            new { path = "name", value = "edited-name" }
        });
        var backend = new CapturingBackend(bad, followUp: good);
        var service = new ChatService([backend], new ChatLogStore(ChatDir), () => throw new InvalidOperationException("No MCP"), ChatDir, authoring);
        var request = new ChatSendRequest
        {
            Backend = backend.Id, Direct = true, Message = "change the output folder",
            Editor = new ChatEditorContext { View = "pipeline", PipelineKey = "ops/flow", PipelineDirty = true,
                Pipeline = JsonSerializer.SerializeToElement(new { id = "flow", name = "draft-name", preprocess = new { enabled = true, engine = "powershell", script = "$out = 'C:\\temp'" } }) }
        };
        var events = new List<ChatEvent>();
        await foreach (var ev in service.SendAsync(request)) events.Add(ev);

        Assert.Contains("oldText was not found", backend.Last!.Prompt); // the failure went back to the model in the same turn
        var results = events.Where(e => e.Type == "toolResult").ToList();
        Assert.Equal(new bool?[] { false, true }, results.Select(r => r.Ok));
        var card = Assert.Single(events, e => e.Type == "proposal");
        Assert.Equal("ops/flow", card.PipelineKey);
        Assert.Equal("edited-name", card.Pipeline!.Value.GetProperty("name").GetString());
        Assert.Equal("$out = 'D:\\docs'", card.Pipeline.Value.GetProperty("preprocess").GetProperty("script").GetString());
        Assert.Equal("saved-name", pipelines.GetPipeline("ops/flow")!.Pipeline.Name); // nothing written
        Assert.Contains("edits", DirectChatSystemPrompt(authoring));
    }

    private static object ConflictingSuite() => new
    {
        profileId = "chat-draft",
        cases = new object[]
        {
            new { id = "TC-01", name = "risky", contextKind = "text", contextText = "削除します", expectedRoute = "stop",
                  mockAnswers = new object[] { new { kind = "boolean", name = "isRisky", probability = 0.9 } } },
            new { id = "TC-02", name = "wrong", contextKind = "text", contextText = "読むだけ", expectedRoute = "stop",
                  mockAnswers = new object[] { new { kind = "boolean", name = "isRisky", probability = 0.1 } } }
        }
    };

    /// <summary>Plays a fixed list of tool calls against a real chat-mode MCP host, launched with the arguments of the turn.</summary>
    private sealed class McpPlayingBackend(Func<McpLaunchSpec, McpServerHost> launch, params (string Tool, object Input)[] calls) : IChatAgentBackend
    {
        private McpServerHost? _host; // kept between turns, as GitHub Copilot keeps its MCP process
        public string Id => "fake-mcp";
        public Task<ChatBackendStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatBackendStatus { Id = Id, Name = Id, Available = true });
        public Task<IReadOnlyList<ChatModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ChatModelInfo>>([]);
        public async IAsyncEnumerable<ChatEvent> RunTurnAsync(ChatTurnRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _host ??= launch(request.Mcp);
            var n = 0;
            foreach (var (tool, input) in calls)
            {
                var id = "call-" + n++;
                yield return new ChatEvent { Type = "tool", ToolId = id, Tool = tool, Input = JsonSerializer.SerializeToElement(input) };
                var result = (await SendAsync(_host, Call(tool, input))).GetProperty("result");
                yield return new ChatEvent { Type = "toolResult", ToolId = id, Ok = !result.GetProperty("isError").GetBoolean(), Text = result.GetProperty("content")[0].GetProperty("text").GetString() };
            }
            yield return new ChatEvent { Type = "done", Ok = true, SessionId = "mcp-session" };
        }
    }

    private McpServerHost LaunchChatHost(McpLaunchSpec spec, PipelineStore pipelines)
    {
        var args = spec.Args.ToList();
        var store = new DecisionProfileStore(ProfilesDir);
        var mock = new MockDecisionBackend();
        return new McpServerHost(store, new DecisionExecutionService(store, mock, mock), "mock", pipelines, chatMode: true,
            chatDraftPath: args[args.IndexOf("--chat-draft") + 1]);
    }

    private static async Task<List<ChatEvent>> Collect(ChatService service, ChatSendRequest request)
    {
        var list = new List<ChatEvent>();
        await foreach (var ev in service.SendAsync(request)) list.Add(ev);
        return list;
    }

    [Fact]
    public async Task McpChat_EditsApplyToUnsavedDraftsAndCardsCarryWholeDefinitions()
    {
        var authoring = NewAuthoring(out var pipelines);
        pipelines.SavePipeline("ops/flow", new PipelineDefinition { Id = "flow", Name = "saved-name" });
        var saved = JsonSerializer.SerializeToElement(DraftProfile()).Deserialize<DecisionProfile>()!;
        saved.Name = "saved-profile";
        new DecisionProfileStore(ProfilesDir).SaveProfile("risk/chat-draft", saved, null);
        var backend = new McpPlayingBackend(spec => LaunchChatHost(spec, pipelines),
            ("get_decision_pipeline", new { pipelineKey = "ops/flow" }),
            ("propose_decision_pipeline", new { pipelineKey = "ops/flow", summary = "s", edits = new object[] { new { path = "preprocess.script", oldText = @"C:\temp", newText = @"D:\docs" } } }),
            ("propose_decision_profile", new { profileKey = "risk/chat-draft", summary = "s", edits = new object[]
            {
                new { path = "profile.questions[name=isRisky].instructions", value = "危険ですか?" },
                new { path = "testSuite.cases[id=TC-02]", remove = true }
            } }),
            ("propose_decision_profile", new { profileKey = "risk/chat-draft", summary = "s", edits = new object[] { new { path = "profile.routes[id=nope].label", value = "x" } } }));
        var service = new ChatService([backend], new ChatLogStore(ChatDir), () => new McpLaunchSpec("mcp", ["--chat"]), Path.Combine(ChatDir, "work"), authoring);
        ChatSendRequest Request(string? chatId, string name) => new()
        {
            ChatId = chatId, Backend = backend.Id, Message = "edit both",
            Editor = new ChatEditorContext
            {
                View = "pipeline", PipelineKey = "ops/flow", PipelineDirty = true,
                Pipeline = JsonSerializer.SerializeToElement(new { id = "flow", name, preprocess = new { enabled = true, engine = "powershell", script = @"$out = 'C:\temp'" } }),
                SelectedKey = "risk/chat-draft", Dirty = true,
                Profile = JsonSerializer.SerializeToElement(DraftProfile()), TestSuite = JsonSerializer.SerializeToElement(DraftSuite())
            }
        };

        var events = await Collect(service, Request(null, "draft-one"));
        var results = events.Where(e => e.Type == "toolResult").ToList();
        Assert.Contains("draft-one", results[0].Text); // the unsaved draft, not the saved file
        Assert.Equal(new bool?[] { true, true, true, false }, results.Select(r => r.Ok));
        Assert.Contains("no item with id 'nope'", results[3].Text);
        var cards = events.Where(e => e.Type == "proposal").ToList();
        Assert.Equal(2, cards.Count);
        Assert.Equal("draft-one", cards[0].Pipeline!.Value.GetProperty("name").GetString());
        Assert.Equal(@"$out = 'D:\docs'", cards[0].Pipeline!.Value.GetProperty("preprocess").GetProperty("script").GetString());
        Assert.Equal("Chat draft", cards[1].Profile!.Value.GetProperty("name").GetString());
        Assert.Equal("危険ですか?", cards[1].Profile!.Value.GetProperty("questions")[0].GetProperty("instructions").GetString());
        Assert.Single(cards[1].TestSuite!.Value.GetProperty("cases").EnumerateArray());
        Assert.Empty(Directory.GetFiles(Path.Combine(ChatDir, "work", "drafts"))); // removed after the turn

        // The same MCP process serves the next turn and must see the new draft.
        var next = await Collect(service, Request(events[0].ChatId, "draft-two"));
        Assert.Equal("draft-two", next.First(e => e.Type == "proposal").Pipeline!.Value.GetProperty("name").GetString());
        Assert.Contains("draft-two", next.First(e => e.Type == "toolResult").Text);
        Assert.Equal("saved-name", pipelines.GetPipeline("ops/flow")!.Pipeline.Name);
    }

    [Fact]
    public async Task McpChat_ProposesTheTestedDraftWithoutSendingItAgain()
    {
        var authoring = NewAuthoring(out var pipelines);
        var backend = new McpPlayingBackend(spec => LaunchChatHost(spec, pipelines),
            ("propose_decision_profile", new { profileKey = "risk/chat-draft", summary = "s", fromTestedDraft = true }),
            ("test_draft_profile", new { profileKey = "risk/chat-draft", profile = DraftProfile(), testSuite = ConflictingSuite() }),
            ("test_draft_profile", new { profileKey = "risk/chat-draft", fromTestedDraft = true, edits = new object[] { new { path = "testSuite.cases[id=TC-02].expectedRoute", value = "go" } } }),
            ("propose_decision_profile", new { profileKey = "risk/chat-draft", summary = "s", fromTestedDraft = true }));
        var service = new ChatService([backend], new ChatLogStore(ChatDir), () => new McpLaunchSpec("mcp", ["--chat"]), Path.Combine(ChatDir, "work"), authoring);
        string? chatId = null;
        for (var turn = 0; turn < 2; turn++)
        {
            var events = await Collect(service, new ChatSendRequest { ChatId = chatId, Backend = backend.Id, Message = "new profile" });
            chatId = events[0].ChatId;
            var results = events.Where(e => e.Type == "toolResult").ToList();
            // The first call fails in the second turn too: tested drafts do not outlive their turn.
            Assert.Equal(new bool?[] { false, true, true, true }, results.Select(r => r.Ok));
            var failing = JsonDocument.Parse(results[1].Text!).RootElement.GetProperty("result");
            Assert.Equal(1, failing.GetProperty("failed").GetInt32());
            Assert.False(failing.GetProperty("cases")[0].TryGetProperty("answers", out _)); // passed: one short line
            Assert.True(failing.GetProperty("cases")[1].TryGetProperty("answers", out _));
            Assert.Equal(2, JsonDocument.Parse(results[2].Text!).RootElement.GetProperty("result").GetProperty("passed").GetInt32());
            var card = Assert.Single(events, e => e.Type == "proposal");
            Assert.Equal("Chat draft", card.Profile!.Value.GetProperty("name").GetString());
            Assert.Equal("go", card.TestSuite!.Value.GetProperty("cases")[1].GetProperty("expectedRoute").GetString());
        }
    }

    [Fact]
    public async Task DirectChat_ProfileEditsTestedDraftAndCatalogKeepPromptsSmall()
    {
        var authoring = NewAuthoring(out _);
        var profile = JsonSerializer.SerializeToElement(DraftProfile()).Deserialize<DecisionProfile>()!;
        profile.Name = "点検 'A'";
        new DecisionProfileStore(ProfilesDir).SaveProfile("risk/chat-draft", profile, JsonSerializer.SerializeToElement(DraftSuite()).Deserialize<DecisionTestSuite>());
        static string Block(string kind, string tool, object input) => $"~~~decision-{kind}\n".Replace('~', '`') + JsonSerializer.Serialize(new { tool, input }) + "\n~~~\n".Replace('~', '`');
        var ask = Block("request", "get_decision_profile", new { profileKey = "risk/chat-draft" })
            + Block("request", "test_draft_profile", new { profileKey = "risk/chat-draft", edits = new object[] { new { path = "profile.threshold", value = 0.8 } } });
        var propose = Block("proposal", "propose_decision_profile", new { profileKey = "risk/chat-draft", summary = "s", fromTestedDraft = true });
        var backend = new CapturingBackend(ask, followUp: propose);
        var service = new ChatService([backend], new ChatLogStore(ChatDir), () => throw new InvalidOperationException("No MCP"), ChatDir, authoring);
        var events = await Collect(service, new ChatSendRequest { Backend = backend.Id, Direct = true, Message = "raise it" });

        // Results are embedded as JSON: readable Japanese and no second round of escaping.
        Assert.Contains("""
            "name":"点検 'A'"
            """, backend.Last!.Prompt);
        Assert.DoesNotContain('\\', backend.Last.Prompt);
        var card = Assert.Single(events, e => e.Type == "proposal");
        Assert.Equal(0.8, card.Profile!.Value.GetProperty("threshold").GetDouble());
        Assert.Equal(2, card.TestSuite!.Value.GetProperty("cases").GetArrayLength());

        // The saved keys go out once per session while they stay the same.
        await Collect(service, new ChatSendRequest { ChatId = events[0].ChatId, Backend = backend.Id, Direct = true, Message = "thanks" });
        Assert.Contains("[Saved keys] (unchanged", new ChatLogStore(ChatDir).ReadText(events[0].ChatId!, raw: true));

        var system = DirectChatSystemPrompt(authoring);
        Assert.DoesNotContain(@"\u" + "0022", system); // the schema reference is full of quoted JSON examples
        Assert.Contains("fromTestedDraft", system);
    }

    [Fact]
    public async Task ChatTools_ReturnShortReadableResultsAndGuideSections()
    {
        var profile = JsonSerializer.SerializeToElement(DraftProfile()).Deserialize<DecisionProfile>()!;
        profile.Name = "点検";
        new DecisionProfileStore(ProfilesDir).SaveProfile("risk/chat-draft", profile, JsonSerializer.SerializeToElement(DraftSuite()).Deserialize<DecisionTestSuite>());
        async Task<string> Text(bool chat, string tool, object input) =>
            (await SendAsync(CreateHost(chat), Call(tool, input))).GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;

        Assert.Contains("点検", await Text(true, "get_decision_profile", new { profileId = "risk/chat-draft" }));
        Assert.DoesNotContain("questions", await Text(true, "list_decision_profiles", new { }));
        Assert.DoesNotContain("answers", await Text(true, "run_decision_tests", new { profileId = "risk/chat-draft" }));
        // External MCP clients get the short list too, and the full one on request.
        Assert.DoesNotContain("questions", await Text(false, "list_decision_profiles", new { }));
        Assert.Contains("questions", await Text(false, "list_decision_profiles", new { detail = "full" }));
        Assert.Contains("answers", await Text(false, "run_decision_tests", new { profileId = "risk/chat-draft" }));

        var all = await Text(true, "get_authoring_guide", new { });
        var forProfile = await Text(true, "get_authoring_guide", new { section = "profile" });
        var forPipeline = await Text(true, "get_authoring_guide", new { section = "pipeline" });
        Assert.Contains("chatEdits", all);
        Assert.Contains("testSuiteSchema", forProfile);
        Assert.DoesNotContain("\"pipelineSchema\"", forProfile);
        Assert.Contains("preprocessConventions", forPipeline);
        Assert.Contains("routeConditions", forPipeline);
        Assert.DoesNotContain("testSuiteSchema", forPipeline);
    }

    [Fact]
    public async Task McpChat_FixingAProposalKeepsItsFirstChanges()
    {
        var authoring = NewAuthoring(out var pipelines);
        new DecisionProfileStore(ProfilesDir).SaveProfile("risk/chat-draft", JsonSerializer.SerializeToElement(DraftProfile()).Deserialize<DecisionProfile>()!,
            JsonSerializer.SerializeToElement(DraftSuite()).Deserialize<DecisionTestSuite>());
        var backend = new McpPlayingBackend(spec => LaunchChatHost(spec, pipelines),
            ("propose_decision_profile", new { profileKey = "risk/chat-draft", summary = "s", edits = new object[] { new { path = "profile.threshold", value = 0.95 } } }),
            ("propose_decision_profile", new { profileKey = "risk/chat-draft", summary = "s", fromTestedDraft = true, edits = new object[] { new { path = "testSuite.cases[id=TC-01].expectedRoute", value = "go" } } }));
        var service = new ChatService([backend], new ChatLogStore(ChatDir), () => new McpLaunchSpec("mcp", ["--chat"]), Path.Combine(ChatDir, "work"), authoring);
        var events = await Collect(service, new ChatSendRequest { Backend = backend.Id, Message = "raise" });
        var first = events.First(e => e.Type == "toolResult").Text!;
        Assert.Contains("notPassed", first);
        Assert.Contains("fromTestedDraft", first);
        var last = events.Last(e => e.Type == "proposal");
        Assert.Equal(0.95, last.Profile!.Value.GetProperty("threshold").GetDouble());
        Assert.Equal("go", last.TestSuite!.Value.GetProperty("cases")[0].GetProperty("expectedRoute").GetString());
        var second = events.Last(e => e.Type == "toolResult").Text!;
        Assert.Contains("\"failed\":0", second);
        Assert.DoesNotContain("nextStep", second); // only near the threshold (WARN): nothing to fix
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Edits_WithABareIdUseTheOpenDraft(bool direct)
    {
        var authoring = NewAuthoring(out var pipelines);
        pipelines.SavePipeline("ops/flow", new PipelineDefinition { Id = "flow", Name = "saved-name" });
        pipelines.SavePipeline("aaa/flow", new PipelineDefinition { Id = "flow", Name = "same-id" });
        var saved = JsonSerializer.SerializeToElement(DraftProfile()).Deserialize<DecisionProfile>()!;
        saved.Name = "saved-profile";
        new DecisionProfileStore(ProfilesDir).SaveProfile("risk/chat-draft", saved, null);
        object profileInput = new { profileKey = "chat-draft", summary = "s", edits = new object[] { new { path = "profile.description", value = "x" } } };
        object pipelineInput = new { pipelineKey = "flow", summary = "s", edits = new object[] { new { path = "description", value = "x" } } };
        static string Block(string tool, object input) => "~~~decision-proposal\n".Replace('~', '`') + JsonSerializer.Serialize(new { tool, input }) + "\n~~~\n".Replace('~', '`');
        IChatAgentBackend backend = direct
            ? new CapturingBackend(Block("propose_decision_profile", profileInput) + Block("propose_decision_pipeline", pipelineInput))
            : new McpPlayingBackend(spec => LaunchChatHost(spec, pipelines), ("propose_decision_profile", profileInput), ("propose_decision_pipeline", pipelineInput),
                ("get_decision_profile", new { profileId = "chat-draft" }), ("get_decision_pipeline", new { pipelineKey = "flow" }));
        var service = new ChatService([backend], new ChatLogStore(ChatDir), () => new McpLaunchSpec("mcp", ["--chat"]), Path.Combine(ChatDir, "work"), authoring);
        var events = await Collect(service, new ChatSendRequest
        {
            Backend = backend.Id, Direct = direct, Message = "describe",
            Editor = new ChatEditorContext
            {
                View = "pipeline", PipelineKey = "ops/flow", PipelineDirty = true, Pipeline = JsonSerializer.SerializeToElement(new { id = "flow", name = "draft-name" }),
                SelectedKey = "risk/chat-draft", Dirty = true, Profile = JsonSerializer.SerializeToElement(DraftProfile()), TestSuite = JsonSerializer.SerializeToElement(DraftSuite())
            }
        });
        var cards = events.Where(e => e.Type == "proposal").ToList();
        Assert.Equal("risk/chat-draft", cards[0].ProfileKey);
        Assert.Equal("Chat draft", cards[0].Profile!.Value.GetProperty("name").GetString());
        Assert.Equal("ops/flow", cards[1].PipelineKey);
        Assert.Equal("draft-name", cards[1].Pipeline!.Value.GetProperty("name").GetString());
        if (direct) return;
        var reads = events.Where(e => e.Type == "toolResult").Skip(2).Select(e => e.Text!).ToList();
        Assert.Contains("Chat draft", reads[0]);
        Assert.Contains("draft-name", reads[1]);
    }

    private static string DirectChatSystemPrompt(ChatAuthoring authoring)
    {
        var type = typeof(ChatAuthoring).Assembly.GetType("Decision.Core.Chat.DirectChat")!;
        return (string)type.GetMethod("SystemPrompt")!.Invoke(null, [authoring])!;
    }

    [Fact]
    public void ChatLogStore_List_SkipsFilesWithInvalidChatIds()
    {
        Directory.CreateDirectory(ChatDir);
        var logs = new ChatLogStore(ChatDir);
        const string validId = "chat-20261229-120000-abcd1234";
        logs.Append(validId, new { kind = "meta", title = "Valid chat", backend = "mock" });
        File.WriteAllText(Path.Combine(ChatDir, "backup_1.jsonl"), "{\"kind\":\"meta\",\"title\":\"Ignore me\"}\n");
        File.WriteAllText(Path.Combine(ChatDir, "bad id!.jsonl"), "{\"kind\":\"meta\",\"title\":\"Ignore me too\"}\n");

        var list = logs.List();
        var only = Assert.Single(list);
        Assert.Equal(validId, only.ChatId);
        Assert.Equal("Valid chat", only.Title);
    }

    [Fact]
    public async Task ChatFilesPreview_LockedOrUnreadableFile_ReturnsErrorInsteadOf500()
    {
        Directory.CreateDirectory(ProfilesDir);
        Directory.CreateDirectory(_tempDirectory);
        var lockedPath = Path.Combine(_tempDirectory, "locked.txt");
        File.WriteAllText(lockedPath, "hello");

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("ProfilesDir", ProfilesDir)
            .UseSetting("HistoryFile", Path.Combine(_tempDirectory, "history.jsonl"))
            .UseSetting("ChatDir", ChatDir)
            .UseSetting("Chat:EnableMock", "true"));
        using var client = factory.CreateClient();

        var logs = new ChatLogStore(ChatDir);
        const string chatId = "chat-20261229-120100-abcd1234";
        logs.Append(chatId, new { kind = "user", text = lockedPath });

        // On Linux, FileShare.None doesn't always block reads across FileStreams in the same process; verify non-500 path
        // for directory-as-file IOException (opening a directory path or locked handle) and clean JSON error body.
        using var locked = File.Open(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var res = await client.PostAsJsonAsync("/api/chat/files/preview", new { chatId, path = lockedPath, content = "updated" });
        Assert.Equal(System.Net.HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        // On Windows (or when IOException occurs), error is returned cleanly with HTTP 200 rather than HTTP 500.
        if (!OperatingSystem.IsLinux())
        {
            Assert.True(body.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String);
        }
    }

    [Fact]
    public void ChatDraftFile_WriteIsAtomicAndReadHandlesCorruptionOrIoError()
    {
        var path = Path.Combine(_tempDirectory, "drafts", "chat-1.json");
        ChatDraftFile.Write(path, new ChatEditorContext { View = "home" });
        var loaded = ChatDraftFile.Read(path);
        Assert.NotNull(loaded);
        Assert.Equal("home", loaded!.Editor?.View);
        Assert.DoesNotContain(Directory.GetFiles(Path.GetDirectoryName(path)!), f => f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));

        File.WriteAllText(path, "{not valid json");
        Assert.Null(ChatDraftFile.Read(path));

        var dirPath = Path.Combine(_tempDirectory, "draft-dir");
        Directory.CreateDirectory(dirPath);
        Assert.Null(ChatDraftFile.Read(dirPath));
    }

    [Fact]
    public void CopilotChatBackend_LiveSessionTracksMcpArgs()
    {
        var liveSessionType = typeof(CopilotChatBackend).GetNestedType("LiveSession", System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(liveSessionType);
        Assert.NotNull(liveSessionType!.GetProperty("McpKey"));
    }

    [Fact]
    public void McpLaunchProblem_UsesOsExecutableNameAndLocalizes()
    {
        var expectedExe = OperatingSystem.IsWindows() ? "Decision.Mcp.exe" : "Decision.Mcp";
        var original = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
            var enMsg = ChatService.McpLaunchProblem(new McpLaunchSpec("dotnet", ["run"]));
            Assert.NotNull(enMsg);
            Assert.Contains(expectedExe, enMsg);
            if (!OperatingSystem.IsWindows()) Assert.DoesNotContain("Decision.Mcp.exe", enMsg);

            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("ja-JP");
            var jaMsg = ChatService.McpLaunchProblem(new McpLaunchSpec("dotnet", ["run"]));
            Assert.NotNull(jaMsg);
            Assert.Contains(expectedExe, jaMsg);
            Assert.Contains("利用できません", jaMsg);
            if (!OperatingSystem.IsWindows()) Assert.DoesNotContain("Decision.Mcp.exe", jaMsg);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = original;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory)) Directory.Delete(_tempDirectory, recursive: true);
        if (Directory.Exists(_outsideDirectory)) Directory.Delete(_outsideDirectory, recursive: true);
    }
}
