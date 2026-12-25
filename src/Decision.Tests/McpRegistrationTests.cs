using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Decision.Core.Chat;
using Decision.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Decision.Tests;

/// <summary>Registering this app in a project's .mcp.json must never lose what the user has there.</summary>
public sealed class McpRegistrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "decision-mcp-reg-" + Guid.NewGuid().ToString("N"));
    private string McpFile => Path.Combine(_root, ".mcp.json");
    private static JsonObject Entry() => McpRegistration.ServerEntry(@"C:\アプリ\Decision.Mcp.exe", ["--profiles", @"C:\p"]);

    public McpRegistrationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Preview_WritesNothing_AndApplyWritesExactlyThat()
    {
        var plan = McpRegistration.Preview(_root, Entry());
        Assert.Equal("new", plan.Status);
        Assert.False(File.Exists(McpFile));

        var done = McpRegistration.Apply(_root, Entry(), plan.Token);
        Assert.True(done.Written);
        Assert.Equal(plan.After, File.ReadAllText(McpFile));
        Assert.Contains("アプリ", plan.After);
        Assert.Equal("same", McpRegistration.Preview(_root, Entry()).Status);
        Assert.Single(Directory.GetFiles(_root));
    }

    [Fact]
    public void ExistingFile_KeepsOtherServersOwnSettingsAndLineEndings()
    {
        File.WriteAllText(McpFile, """
            { "x": 1, "mcpServers": { "other": { "command": "npx" }, "decision-studio": { "command": "old", "env": { "DECISION_MODE": "live" } } } }
            """.Replace("\r\n", "\n") + "\r\n", new UTF8Encoding(true));
        var plan = McpRegistration.Preview(_root, Entry());
        Assert.Equal(("update", 1), (plan.Status, plan.OtherServers));
        Assert.True(McpRegistration.Apply(_root, Entry(), plan.Token).Written);

        var text = File.ReadAllText(McpFile);
        var json = JsonNode.Parse(text)!;
        Assert.Equal(1, (int)json["x"]!);
        Assert.Equal("npx", (string?)json["mcpServers"]!["other"]!["command"]);
        Assert.Equal("live", (string?)json["mcpServers"]!["decision-studio"]!["env"]!["DECISION_MODE"]);
        Assert.EndsWith("Decision.Mcp.exe", (string?)json["mcpServers"]!["decision-studio"]!["command"]);
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));

        var removal = McpRegistration.Preview(_root, Entry(), remove: true);
        Assert.Equal("remove", removal.Status);
        Assert.True(McpRegistration.Apply(_root, Entry(), removal.Token, remove: true).Written);
        json = JsonNode.Parse(File.ReadAllText(McpFile))!;
        Assert.Null(json["mcpServers"]!["decision-studio"]);
        Assert.NotNull(json["mcpServers"]!["other"]);
        Assert.Equal("absent", McpRegistration.Preview(_root, Entry(), remove: true).Status);
    }

    [Theory]
    [InlineData("{ // comment\n \"mcpServers\": {} }", "invalidJson")]
    [InlineData("{ \"mcpServers\": ", "invalidJson")]
    [InlineData("{ \"mcpServers\": { \"a\": {}, \"a\": {} } }", "invalidJson")]
    [InlineData("[]", "notObject")]
    [InlineData("{ \"servers\": {} }", "noServersKey")]
    [InlineData("{ \"mcpServers\": null }", "noServersKey")]
    public void FileThatCannotBeEditedSafely_IsLeftAlone(string content, string problem)
    {
        File.WriteAllText(McpFile, content);
        var plan = McpRegistration.Preview(_root, Entry());
        Assert.Equal(problem, plan.Problem);
        Assert.Equal(problem, McpRegistration.Apply(_root, Entry(), plan.Token).Problem);
        Assert.Equal(content, File.ReadAllText(McpFile));
    }

    [Fact]
    public void FileChangedAfterTheReview_IsNotOverwritten()
    {
        var plan = McpRegistration.Preview(_root, Entry());
        File.WriteAllText(McpFile, """{ "mcpServers": { "mine": {} } }""");
        Assert.Equal("changed", McpRegistration.Apply(_root, Entry(), plan.Token).Problem);
        Assert.Contains("mine", File.ReadAllText(McpFile));
        Assert.Equal("changed", McpRegistration.Apply(_root, Entry(), token: null).Problem);
    }

    [Fact]
    public void FolderMustBeAnExistingFullPath()
    {
        Assert.Equal("notAbsolute", McpRegistration.Preview(null, Entry()).Problem);
        Assert.Equal("notAbsolute", McpRegistration.Preview("work", Entry()).Problem);
        Assert.Equal("folderNotFound", McpRegistration.Preview(Path.Combine(_root, "none"), Entry()).Problem);
    }

    [Fact]
    public async Task Api_RegistersTheServerTheScreenShows()
    {
        var profiles = Path.Combine(_root, "app", "profiles");
        Directory.CreateDirectory(profiles);
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("ProfilesDir", profiles)
                .UseSetting("HistoryFile", Path.Combine(_root, "app", "history.jsonl"))
                .UseSetting("SettingsFile", Path.Combine(_root, "app", "settings.json")));
        using var client = factory.CreateClient();
        async Task<JsonElement> Post(string url, object body)
        {
            var response = await client.PostAsJsonAsync(url, body);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        var plan = await Post("/api/mcp/register/preview", new { folder = _root });
        Assert.False(File.Exists(McpFile));
        var done = await Post("/api/mcp/register", new { folder = _root, token = plan.GetProperty("token").GetString() });
        Assert.True(done.GetProperty("written").GetBoolean());
        var meta = await client.GetFromJsonAsync<JsonElement>("/api/meta");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(meta.GetProperty("mcpSnippet").GetString()!), JsonNode.Parse(File.ReadAllText(McpFile))));
    }

    [Fact]
    public void Chat_SeesTheDialog_AndLeavesWritingToTheUser()
    {
        var prompt = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "?",
            Editor = new ChatEditorContext { View = "profile", McpContext = @"project folder=C:\w; problem=invalidJson" }
        });
        Assert.Contains("problem=invalidJson", prompt);
        Assert.Contains("Only the user registers", prompt);
        Assert.Contains("MCP / CLI integration", ChatService.BuildSystemPrompt());
        Assert.DoesNotContain(ChatToolNames.AllowedChatTools, name => name.Contains("register"));
    }
}
