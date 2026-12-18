using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Decision.Core.Chat;
using Decision.Core.Storage;

namespace Decision.Web;

/// <summary>In-app AI chat (Claude Code CLI / GitHub Copilot SDK) that drafts decision profiles for the user to review.</summary>
public static class ChatEndpoints
{
    private static readonly JsonSerializerOptions SseJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static void AddChat(IServiceCollection services, IConfiguration configuration, string profilesDir)
    {
        var chatDir = configuration["ChatDir"] ?? ChatLogStore.DefaultDirectoryFor(profilesDir);
        services.AddSingleton(_ => new ChatLogStore(chatDir));
        services.AddSingleton(_ => new ClaudeCliChatBackend(configuration["ClaudePath"]));
        services.AddSingleton<CopilotChatBackend>();
        services.AddSingleton(sp =>
        {
            var backends = new List<IChatAgentBackend>
            {
                sp.GetRequiredService<ClaudeCliChatBackend>(),
                sp.GetRequiredService<CopilotChatBackend>()
            };
            if (string.Equals(configuration["Chat:EnableMock"], "true", StringComparison.OrdinalIgnoreCase)
                || Environment.GetEnvironmentVariable("DECISION_CHAT_MOCK") == "1")
            {
                backends.Add(new MockChatBackend());
            }

            var store = sp.GetRequiredService<DecisionProfileStore>();
            return new ChatService(backends, sp.GetRequiredService<ChatLogStore>(), () => ResolveMcpLaunch(store.RootDirectory), Path.Combine(chatDir, "work"));
        });
    }

    /// <summary>
    /// Finds Decision.Mcp: next to this app when published, otherwise the build output in the repository,
    /// otherwise `dotnet run` (slow: it builds on every turn).
    /// </summary>
    public static McpLaunchSpec ResolveMcpLaunch(string profilesDir)
    {
        string[] tail = ["--profiles", profilesDir, "--mode", "mock", "--chat"];
        var sibling = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Decision.Mcp.exe" : "Decision.Mcp");
        if (File.Exists(sibling)) return new McpLaunchSpec(sibling, tail);

        var repoMcpCandidates = new[]
        {
            Path.GetFullPath(Path.Combine(profilesDir, "..", "src", "Decision.Mcp")),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "src", "Decision.Mcp")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Decision.Mcp"))
        };
        var repoMcp = repoMcpCandidates.FirstOrDefault(Directory.Exists) ?? repoMcpCandidates[0];
        var dll = new[] { "Debug", "Release" }
            .Select(cfg => new FileInfo(Path.Combine(repoMcp, "bin", cfg, "net10.0", "Decision.Mcp.dll")))
            .Where(f => f.Exists)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault();
        if (dll is not null) return new McpLaunchSpec("dotnet", [dll.FullName, .. tail]);

        return new McpLaunchSpec("dotnet", ["run", "--project", repoMcp, "--", .. tail]);
    }

    public static void MapChatEndpoints(RouteGroupBuilder api)
    {
        var chat = api.MapGroup("/chat");

        chat.MapGet("/backends", async (ChatService service, CancellationToken ct) =>
        {
            var statuses = await Task.WhenAll(service.Backends.Select(async b =>
            {
                try
                {
                    return await b.GetStatusAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return new ChatBackendStatus { Id = b.Id, Name = b.Id, Available = false, Detail = ex.Message };
                }
            }));
            return Results.Ok(statuses);
        });

        chat.MapGet("/models", async (string backend, ChatService service, CancellationToken ct) =>
        {
            var b = service.GetBackend(backend);
            if (b is null) return Results.NotFound(new { error = $"Unknown chat backend: {backend}" });
            try
            {
                return Results.Ok(await b.ListModelsAsync(ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 502);
            }
        });

        chat.MapPost("/send", async (HttpContext http, ChatSendRequest req, ChatService service) =>
        {
            http.Response.ContentType = "text/event-stream; charset=utf-8";
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            var ct = http.RequestAborted;
            try
            {
                await foreach (var ev in service.SendAsync(req, ct))
                {
                    await WriteEventAsync(http, ev);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The browser stopped reading; the backend was cancelled through the same token.
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested) await WriteEventAsync(http, new ChatEvent { Type = "done", Ok = false, Text = ex.Message });
            }
        });

        chat.MapGet("/sessions", (ChatLogStore logs) => Results.Ok(logs.List()));

        chat.MapGet("/sessions/{chatId}", (string chatId, ChatLogStore logs) =>
        {
            if (!ChatLogStore.IsValidChatId(chatId)) return Results.BadRequest(new { error = "Invalid chat id." });
            var summary = logs.GetSummary(chatId);
            return summary is null ? Results.NotFound(new { error = "Chat not found." }) : Results.Ok(new { summary, entries = logs.Read(chatId) });
        });

        chat.MapGet("/sessions/{chatId}/log", (string chatId, bool? raw, ChatLogStore logs) =>
        {
            if (!ChatLogStore.IsValidChatId(chatId)) return Results.BadRequest(new { error = "Invalid chat id." });
            var text = logs.ReadText(chatId, raw == true);
            return text is null ? Results.NotFound(new { error = "Log not found." }) : Results.Text(text, "text/plain; charset=utf-8");
        });

        chat.MapDelete("/sessions/{chatId}", (string chatId, ChatLogStore logs) =>
        {
            if (!ChatLogStore.IsValidChatId(chatId)) return Results.BadRequest(new { error = "Invalid chat id." });
            return logs.Delete(chatId) ? Results.Ok(new { deleted = true }) : Results.NotFound(new { error = "Chat not found." });
        });

        chat.MapGet("/log-folder", (ChatLogStore logs) => Results.Ok(new { path = logs.Directory }));
    }

    private static async Task WriteEventAsync(HttpContext http, ChatEvent ev)
    {
        await http.Response.WriteAsync("data: " + JsonSerializer.Serialize(ev, SseJson) + "\n\n", http.RequestAborted);
        await http.Response.Body.FlushAsync(http.RequestAborted);
    }
}
