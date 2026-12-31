using System.Globalization;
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
        services.AddSingleton<ChatAuthoring>();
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
            var chatLogs = sp.GetRequiredService<ChatLogStore>();
            return new ChatService(backends, chatLogs, () => ResolveMcpLaunch(store.RootDirectory), () => Path.Combine(chatLogs.Directory, "work"), sp.GetRequiredService<ChatAuthoring>());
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

        // Some company PCs block running unknown .exe files but allow `dotnet <dll>`, so prefer the dll when dotnet is installed.
        var siblingDll = Path.Combine(AppContext.BaseDirectory, "Decision.Mcp.dll");
        if (File.Exists(siblingDll) && FindOnPath(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet") is { } dotnetHost)
            return new McpLaunchSpec(dotnetHost, [siblingDll, .. tail]);

        var builtDll = FindBuiltMcpDll(profilesDir);
        if (builtDll is not null && FindOnPath(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet") is not null)
            return new McpLaunchSpec("dotnet", [builtDll, .. tail]);

        // Published desktop app: run the app's own exe as the MCP server (DecisionStudio.exe --mcp-stdio), so no second exe has to be allowed.
        var self = Environment.ProcessPath;
        if (self is not null && File.Exists(self)
            && string.Equals(Path.GetFileNameWithoutExtension(self), "DecisionStudio", StringComparison.OrdinalIgnoreCase))
            return new McpLaunchSpec(self, ["--mcp-stdio", .. tail]);

        if (File.Exists(sibling)) return new McpLaunchSpec(sibling, tail);
        if (builtDll is not null) return new McpLaunchSpec("dotnet", [builtDll, .. tail]);
        return new McpLaunchSpec("dotnet", ["run", "--project", RepoMcpDirectory(profilesDir), "--", .. tail]);
    }

    private static string? FindOnPath(string fileName) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => { try { return Path.Combine(d.Trim('"'), fileName); } catch (ArgumentException) { return null; } })
            .FirstOrDefault(p => p is not null && File.Exists(p));

    private static string RepoMcpDirectory(string profilesDir)
    {
        var candidates = new[]
        {
            Path.GetFullPath(Path.Combine(profilesDir, "..", "src", "Decision.Mcp")),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "src", "Decision.Mcp")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Decision.Mcp"))
        };
        return candidates.FirstOrDefault(Directory.Exists) ?? candidates[0];
    }

    private static string? FindBuiltMcpDll(string profilesDir)
    {
        var repoMcp = RepoMcpDirectory(profilesDir);
        return new[] { "Debug", "Release" }
            .Select(cfg => new FileInfo(Path.Combine(repoMcp, "bin", cfg, "net10.0", "Decision.Mcp.dll")))
            .Where(f => f.Exists)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault()?.FullName;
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
            var proposals = 0;
            var failed = false;
            try
            {
                await foreach (var ev in service.SendAsync(req, ct))
                {
                    if (ev.Type == "proposal") proposals++;
                    if (ev.Type == "done") failed = ev.Ok == false;
                    await WriteEventAsync(http, ev);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The browser stopped reading; the backend was cancelled through the same token.
            }
            catch (Exception ex)
            {
                failed = true;
                if (!ct.IsCancellationRequested) await WriteEventAsync(http, new ChatEvent { Type = "done", Ok = false, Text = ex.Message });
            }

            http.ReportActivity(new ActivityReport(ActivityKind.Chat, Failed: failed, Proposals: proposals));
        }).TracksActivity(ActivityKind.Chat);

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

        chat.MapDelete("/sessions/{chatId}", (string chatId, ChatLogStore logs, ChatService service) =>
        {
            if (!ChatLogStore.IsValidChatId(chatId)) return Results.BadRequest(new { error = "Invalid chat id." });
            var ownedAttachmentDirs = FindExclusiveAttachmentFolders(chatId, logs, service.AttachmentsDirectory);
            var deleted = logs.Delete(chatId);
            if (!deleted) return Results.NotFound(new { error = "Chat not found." });
            foreach (var dir in ownedAttachmentDirs)
            {
                try
                {
                    if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort cleanup of exclusively owned attachments.
                }
            }
            return Results.Ok(new { deleted = true, attachmentsDeleted = ownedAttachmentDirs.Count });
        });

        chat.MapGet("/log-folder", (ChatLogStore logs) => Results.Ok(new { path = logs.Directory }));

        chat.MapGet("/tools", () => Results.Ok(ChatToolNames.Catalog.Select(tool => new
        {
            name = tool.Name, category = tool.Category, access = tool.Access,
            direct = ChatAuthoring.DirectRequests.Contains(tool.Name) || ChatToolNames.ProposalTools.Contains(tool.Name)
        })));

        // ---- Local files: attachments, diff preview, approved writes ----
        chat.MapPost("/attachments", async (HttpContext http, string? name, ChatService service) =>
        {
            const long maxBytes = 20L * 1024 * 1024;
            // A non-simple content type makes browsers send a CORS preflight, so other web pages cannot drop files here.
            if (!string.Equals(http.Request.ContentType?.Split(';')[0].Trim(), "application/octet-stream", StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "Send the file as application/octet-stream." });
            if (http.Request.ContentLength is > maxBytes) return Results.BadRequest(new { error = "The file is larger than 20 MB." });
            var fileName = SafeFileName(name);
            if (fileName is null) return Results.BadRequest(new { error = "A file name is required." });
            var folder = Path.Combine(service.AttachmentsDirectory, $"{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..6]}");
            Decision.Core.Storage.OwnerOnlyStorage.EnsurePrivateDirectory(service.AttachmentsDirectory);
            Decision.Core.Storage.OwnerOnlyStorage.EnsurePrivateDirectory(folder);
            var path = Path.Combine(folder, fileName);
            long size = 0;
            try
            {
                await using var fs = Decision.Core.Storage.OwnerOnlyStorage.CreatePrivateFile(path);
                var buffer = new byte[81920];
                int read;
                while ((read = await http.Request.Body.ReadAsync(buffer, http.RequestAborted)) > 0)
                {
                    size += read;
                    if (size > maxBytes) break;
                    await fs.WriteAsync(buffer.AsMemory(0, read), http.RequestAborted);
                }
            }
            catch
            {
                try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); } catch { }
                throw;
            }
            if (size > maxBytes)
            {
                try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); } catch (IOException) { }
                return Results.BadRequest(new { error = "The file is larger than 20 MB." });
            }
            return Results.Ok(new ChatAttachment { Name = fileName, Path = path, Size = size });
        });

        chat.MapPost("/files/preview", (ChatFileEditRequest req, ChatService service, DecisionProfileStore store, PipelineStore pipelines) =>
        {
            ChatFilePlan plan;
            try
            {
                plan = FilesFor(req, service, store, pipelines).Plan(req);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Results.Ok(new ChatFilePlan { Error = ex.Message });
            }
            return Results.Ok(plan);
        });

        chat.MapPost("/files/apply", (ChatFileEditRequest req, ChatService service, DecisionProfileStore store, PipelineStore pipelines) =>
        {
            ChatFileApplyResult result;
            try
            {
                result = FilesFor(req, service, store, pipelines).Apply(req);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Results.Json(new ChatFileApplyResult { Error = ex.Message }, statusCode: 500);
            }
            if (result.Ok && ChatLogStore.IsValidChatId(req.ChatId) && service.Logs.GetSummary(req.ChatId!) is not null)
            {
                service.Logs.Append(req.ChatId!, new { kind = "fileWrite", path = result.Path, created = result.Created, bytes = result.Bytes });
            }
            return result.Ok ? Results.Ok(result) : Results.Json(result, statusCode: result.Conflict ? 409 : 400);
        });
    }

    private static List<string> FindExclusiveAttachmentFolders(string chatId, ChatLogStore logs, string attachmentsDir)
    {
        var result = new List<string>();
        if (!Directory.Exists(attachmentsDir)) return result;
        var root = Path.GetFullPath(attachmentsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var targetFolders = CollectAttachmentFolders(chatId, logs, root, comparison);
        if (targetFolders.Count == 0) return result;

        var otherFolders = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var summary in logs.List(limit: int.MaxValue))
        {
            if (string.Equals(summary.ChatId, chatId, StringComparison.Ordinal)) continue;
            otherFolders.UnionWith(CollectAttachmentFolders(summary.ChatId, logs, root, comparison));
        }

        foreach (var folder in targetFolders)
        {
            if (otherFolders.Contains(folder)) continue;
            try
            {
                var info = new DirectoryInfo(folder);
                if (info.Exists && info.LinkTarget is null) result.Add(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return result;
    }

    private static HashSet<string> CollectAttachmentFolders(string chatId, ChatLogStore logs, string attachmentsRoot, StringComparison comparison)
    {
        var folders = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var prefix = attachmentsRoot + Path.DirectorySeparatorChar;
        foreach (var entry in logs.Read(chatId))
        {
            if (entry["attachments"] is not System.Text.Json.Nodes.JsonArray arr) continue;
            foreach (var item in arr)
            {
                var rawPath = item?["path"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(rawPath)) continue;
                try
                {
                    var full = Path.GetFullPath(rawPath);
                    if (!full.StartsWith(prefix, comparison)) continue;
                    var parent = Path.GetDirectoryName(full);
                    if (parent is not null && string.Equals(Path.GetDirectoryName(parent), attachmentsRoot, comparison))
                    {
                        folders.Add(parent);
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
            }
        }
        return folders;
    }

    private static ChatFileService FilesFor(ChatFileEditRequest req, ChatService service, DecisionProfileStore store, PipelineStore pipelines) =>
        new(ChatFileScope.Create(store.RootDirectory, pipelines.RootDirectory, service.AttachmentsDirectory, service.MentionedPaths(req.ChatId)));

    private static string? SafeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var file = Path.GetFileName(name.Replace('\\', '/').Split('/').Last()).Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) file = file.Replace(c, '_');
        file = file.Trim('.', ' ');
        if (file.Length == 0) return null;
        return file.Length > 120 ? file[^120..] : file;
    }

    private static async Task WriteEventAsync(HttpContext http, ChatEvent ev)
    {
        await http.Response.WriteAsync("data: " + JsonSerializer.Serialize(ev, SseJson) + "\n\n", http.RequestAborted);
        await http.Response.Body.FlushAsync(http.RequestAborted);
    }
}
