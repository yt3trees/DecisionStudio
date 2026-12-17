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

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory)) Directory.Delete(_tempDirectory, recursive: true);
    }
}
