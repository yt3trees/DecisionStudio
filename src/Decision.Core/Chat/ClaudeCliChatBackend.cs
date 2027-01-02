using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Decision.Core.Storage;

namespace Decision.Core.Chat;

/// <summary>
/// Runs Claude Code headless (claude -p) once per turn and continues the conversation with --resume.
/// Built-in tools are off (--tools ""), user/project settings and other MCP servers are ignored
/// (--restricted, --strict-mcp-config), and only the decision-studio chat tools are allowed.
/// </summary>
public sealed class ClaudeCliChatBackend : IChatAgentBackend
{
    public const string BackendId = "claude";
    public static readonly string[] Efforts = ["low", "medium", "high", "xhigh", "max"];

    private static readonly string[] AllowedTools = ChatToolNames.AllowedChatTools;

    private readonly string? _configuredPath;

    public ClaudeCliChatBackend(string? configuredPath = null)
    {
        _configuredPath = configuredPath;
    }

    public string Id => BackendId;

    public string? ResolveExecutable()
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(_configuredPath)) candidates.Add(_configuredPath);
        var env = Environment.GetEnvironmentVariable("DECISION_CLAUDE_PATH");
        if (!string.IsNullOrWhiteSpace(env)) candidates.Add(env);
        var names = OperatingSystem.IsWindows() ? new[] { "claude.exe", "claude.cmd" } : new[] { "claude" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names) candidates.Add(Path.Combine(dir.Trim('"'), name));
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        candidates.Add(Path.Combine(home, ".local", "bin", OperatingSystem.IsWindows() ? "claude.exe" : "claude"));
        if (!OperatingSystem.IsWindows())
        {
            candidates.Add("/opt/homebrew/bin/claude");
            candidates.Add("/usr/local/bin/claude");
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    public async Task<ChatBackendStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var exe = ResolveExecutable();
        if (exe is null)
        {
            return new ChatBackendStatus
            {
                Id = Id, Name = "Claude Code", Available = false, AllowCustomModel = true,
                Detail = ChatText.L(
                    "claude CLI not found. Install Claude Code or set DECISION_CLAUDE_PATH.",
                    "claude CLI が見つかりません。Claude Code をインストールするか、DECISION_CLAUDE_PATH を設定してください。")
            };
        }

        var (code, output) = await RunQuickAsync(exe, ["auth", "status"], cancellationToken);
        bool? loggedIn = null;
        try { loggedIn = JsonNode.Parse(output)?["loggedIn"]?.GetValue<bool>(); } catch (JsonException) { }
        var available = code == 0 && loggedIn != false;
        return new ChatBackendStatus
        {
            Id = Id, Name = "Claude Code", Available = available, AllowCustomModel = true,
            Detail = available
                ? exe
                : loggedIn == false
                    ? ChatText.L(
                        "Not logged in. Run `claude auth login` in a terminal.",
                        "ログインしていません。ターミナルで `claude auth login` を実行してください。")
                    : output.Trim()
        };
    }

    public Task<IReadOnlyList<ChatModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        // Aliases always map to the latest model of each family; the UI also accepts a full model name.
        IReadOnlyList<ChatModelInfo> models =
        [
            new() { Id = "fable", Name = "Fable", Efforts = Efforts },
            new() { Id = "opus", Name = "Opus", Efforts = Efforts },
            new() { Id = "sonnet", Name = "Sonnet", Efforts = Efforts },
            new() { Id = "haiku", Name = "Haiku", Efforts = Efforts }
        ];
        return Task.FromResult(models);
    }

    public async IAsyncEnumerable<ChatEvent> RunTurnAsync(ChatTurnRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var exe = ResolveExecutable();
        if (exe is null)
        {
            yield return ChatEvent.Error(ChatText.L(
                "claude CLI not found. Install Claude Code or set DECISION_CLAUDE_PATH.",
                "claude CLI が見つかりません。Claude Code をインストールするか、DECISION_CLAUDE_PATH を設定してください。"));
            yield break;
        }

        Directory.CreateDirectory(request.WorkDirectory);
        var stamp = Guid.NewGuid().ToString("N");
        var mcpFile = Path.Combine(request.WorkDirectory, $"turn-{stamp}.mcp.json");
        var promptFile = Path.Combine(request.WorkDirectory, $"turn-{stamp}.system.md");
        if (!request.Direct)
        {
            var mcpConfig = new JsonObject
            {
                ["mcpServers"] = new JsonObject
                {
                    [ChatToolNames.ServerKey] = new JsonObject
                    {
                        ["type"] = "stdio",
                        ["command"] = request.Mcp.Command,
                        ["args"] = new JsonArray(request.Mcp.Args.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray())
                    }
                }
            };
            await File.WriteAllTextAsync(mcpFile, mcpConfig.ToJsonString(), new UTF8Encoding(false), cancellationToken);
            OwnerOnlyStorage.SetPrivateFile(mcpFile);
            LogRaw(request.Raw, "diag", $"mcp: {request.Mcp.Command} {string.Join(" ", request.Mcp.Args)} (commandExists={(Path.IsPathRooted(request.Mcp.Command) ? File.Exists(request.Mcp.Command).ToString() : "n/a")}); resume={(string.IsNullOrWhiteSpace(request.BackendSessionId) ? "no" : request.BackendSessionId)}; mcpConfig={mcpConfig.ToJsonString()}; allowedTools={string.Join(",", AllowedTools)}");
        }
        else LogRaw(request.Raw, "diag", $"direct: MCP disabled; resume={request.BackendSessionId ?? "no"}");
        await File.WriteAllTextAsync(promptFile, request.SystemPrompt, new UTF8Encoding(false), cancellationToken);
        OwnerOnlyStorage.SetPrivateFile(promptFile);

        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = request.WorkDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in new[]
                 {
                     "-p", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
                     "--restricted", "--tools", "", "--strict-mcp-config",
                     "--permission-mode", "dontAsk",
                     // Replaces Claude Code's own prompt: its coding instructions do not apply here, and its environment
                     // section (date, folder) would change the cached prefix.
                     "--system-prompt-file", promptFile
                 })
        {
            psi.ArgumentList.Add(a);
        }
        if (!request.Direct)
        {
            psi.ArgumentList.Add("--mcp-config");
            psi.ArgumentList.Add(mcpFile);
            psi.ArgumentList.Add("--allowedTools");
            psi.ArgumentList.Add(string.Join(",", AllowedTools.Select(t => $"mcp__{ChatToolNames.ServerKey}__{t}")));
        }
        if (!string.IsNullOrWhiteSpace(request.Model)) { psi.ArgumentList.Add("--model"); psi.ArgumentList.Add(request.Model.Trim()); }
        if (!string.IsNullOrWhiteSpace(request.Effort) && Efforts.Contains(request.Effort)) { psi.ArgumentList.Add("--effort"); psi.ArgumentList.Add(request.Effort); }
        if (!string.IsNullOrWhiteSpace(request.BackendSessionId)) { psi.ArgumentList.Add("--resume"); psi.ArgumentList.Add(request.BackendSessionId); }
        // A nested run inside another Claude Code session must not inherit that session's markers.
        psi.Environment.Remove("CLAUDECODE");
        psi.Environment.Remove("CLAUDE_CODE_ENTRYPOINT");
        psi.Environment["CLAUDE_AGENT_SDK_CLIENT_APP"] = "decision-studio";

        LogRaw(request.Raw, "command", exe + " " + string.Join(" ", psi.ArgumentList.Select(a => a.Contains(' ') || a.Length == 0 ? $"\"{a}\"" : a)));

        var channel = Channel.CreateUnbounded<ChatEvent>();
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stderr = new StringBuilder();
        string? startError = null;
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            startError = ex.Message;
        }

        if (startError is not null)
        {
            TryDelete(mcpFile, promptFile);
            yield return new ChatEvent
            {
                Type = "done",
                Ok = false,
                Text = ChatText.L($"Failed to start claude: {startError}", $"claude を起動できませんでした: {startError}")
            };
            yield break;
        }

        using var killOnCancel = cancellationToken.Register(() => { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { } });

        var errTask = Task.Run(async () =>
        {
            string? line;
            while ((line = await process.StandardError.ReadLineAsync()) is not null)
            {
                lock (stderr) stderr.AppendLine(line);
                LogRaw(request.Raw, "stderr", line);
            }
        });

        var readTask = Task.Run(async () =>
        {
            var parser = new ClaudeStreamParser();
            try
            {
                string? line;
                while ((line = await process.StandardOutput.ReadLineAsync()) is not null)
                {
                    if (line.Length == 0) continue;
                    LogRaw(request.Raw, "stdout", line);
                    if (!request.Direct && line.Contains("\"subtype\":\"init\"")) LogRaw(request.Raw, "diag", SummarizeInit(line));
                    foreach (var ev in parser.Parse(line)) await channel.Writer.WriteAsync(ev);
                }
                await process.WaitForExitAsync();
                await errTask;
                if (!parser.Finished)
                {
                    string tail;
                    lock (stderr) tail = stderr.ToString().Trim();
                    var message = cancellationToken.IsCancellationRequested
                        ? ChatText.L("Stopped.", "停止しました。")
                        : ChatText.L(
                            $"claude exited with code {process.ExitCode} before finishing.",
                            $"claude が完了前に終了しました (終了コード {process.ExitCode})。")
                          + (tail.Length > 0 ? "\n" + Tail(tail, 1200) : string.Empty);
                    await channel.Writer.WriteAsync(new ChatEvent { Type = "done", Ok = false, Text = message });
                }
            }
            catch (Exception ex)
            {
                await channel.Writer.WriteAsync(new ChatEvent { Type = "done", Ok = false, Text = ex.Message });
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        });

        try
        {
            // Drain stdout/stderr concurrently with large editor snapshots on stdin.
            try { await process.StandardInput.WriteAsync(request.Prompt); }
            catch (IOException) { /* readTask reports early exit and stderr */ }
            finally { process.StandardInput.Close(); }
            await foreach (var ev in channel.Reader.ReadAllAsync(CancellationToken.None))
            {
                yield return ev;
            }
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            await Task.WhenAny(readTask, Task.Delay(3000));
            TryDelete(mcpFile, promptFile);
        }
    }

    /// <summary>One readable line from the stream-json init event: MCP server status and which chat tools were actually loaded.</summary>
    private static void LogRaw(Action<string, string>? raw, string channel, string text) =>
        raw?.Invoke(channel, Decision.Core.Guard.SecretRedactor.Redact(text));

    private static string SummarizeInit(string line)
    {
        try
        {
            var node = JsonNode.Parse(line);
            var servers = (node?["mcp_servers"] as JsonArray)?.Select(x => $"{x?["name"]}={x?["status"]}") ?? [];
            var tools = (node?["tools"] as JsonArray)?.Select(x => x?.ToString() ?? "").ToList() ?? [];
            var prefix = $"mcp__{ChatToolNames.ServerKey}__";
            var loaded = tools.Where(t => t.StartsWith(prefix, StringComparison.Ordinal)).Select(t => t[prefix.Length..]).ToList();
            var missing = AllowedTools.Where(t => !loaded.Contains(t)).ToList();
            return $"init: mcp_servers=[{string.Join(", ", servers)}]; loadedChatTools={loaded.Count}/{AllowedTools.Length}; missing=[{string.Join(", ", missing)}]; allTools=[{string.Join(", ", tools)}]";
        }
        catch (Exception ex)
        {
            return "init: could not parse (" + ex.Message + ")";
        }
    }

    private static string Tail(string s, int max) => s.Length <= max ? s : "…" + s[^max..];

    private static void TryDelete(params string[] files)
    {
        foreach (var f in files)
        {
            try { File.Delete(f); } catch { }
        }
    }

    private static async Task<(int Code, string Output)> RunQuickAsync(string exe, string[] args, CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment.Remove("CLAUDECODE");
            using var p = Process.Start(psi)!;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            var outTask = p.StandardOutput.ReadToEndAsync(cts.Token);
            var errTask = p.StandardError.ReadToEndAsync(cts.Token);
            await p.WaitForExitAsync(cts.Token);
            return (p.ExitCode, (await outTask) + (await errTask));
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}

/// <summary>Turns claude stream-json lines into chat events. Public for tests.</summary>
public sealed class ClaudeStreamParser
{
    public bool Finished { get; private set; }

    public IEnumerable<ChatEvent> Parse(string line)
    {
        JsonElement root;
        try
        {
            root = JsonDocument.Parse(line).RootElement;
        }
        catch (JsonException)
        {
            yield break;
        }

        var type = Str(root, "type");
        var nested = root.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind == JsonValueKind.String;
        switch (type)
        {
            case "system" when Str(root, "subtype") == "init":
                yield return new ChatEvent { Type = "session", SessionId = Str(root, "session_id"), Model = Str(root, "model") };
                break;
            case "stream_event" when !nested:
                if (root.TryGetProperty("event", out var ev) && Str(ev, "type") == "content_block_delta"
                    && ev.TryGetProperty("delta", out var delta) && Str(delta, "type") == "text_delta")
                {
                    yield return ChatEvent.TextDelta(Str(delta, "text") ?? string.Empty);
                }
                break;
            case "assistant" when !nested:
                foreach (var block in Blocks(root))
                {
                    if (Str(block, "type") == "tool_use")
                    {
                        yield return new ChatEvent
                        {
                            Type = "tool",
                            ToolId = Str(block, "id"),
                            Tool = ChatToolNames.Normalize(Str(block, "name")),
                            Input = block.TryGetProperty("input", out var input) ? input.Clone() : null
                        };
                    }
                }
                break;
            case "user" when !nested:
                foreach (var block in Blocks(root))
                {
                    if (Str(block, "type") != "tool_result") continue;
                    var isError = block.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
                    yield return new ChatEvent { Type = "toolResult", ToolId = Str(block, "tool_use_id"), Ok = !isError, Text = ContentText(block) };
                }
                break;
            case "result":
                Finished = true;
                var ok = Str(root, "subtype") == "success" && !(root.TryGetProperty("is_error", out var ie) && ie.ValueKind == JsonValueKind.True);
                string? error = null;
                if (!ok)
                {
                    error = Str(root, "result");
                    if (string.IsNullOrEmpty(error) && root.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array)
                    {
                        error = string.Join("\n", errs.EnumerateArray().Select(x => x.ToString()));
                    }
                    error ??= Str(root, "subtype");
                }
                yield return new ChatEvent
                {
                    Type = "done",
                    Ok = ok,
                    Text = error,
                    SessionId = Str(root, "session_id"),
                    CostUsd = root.TryGetProperty("total_cost_usd", out var cost) && cost.ValueKind == JsonValueKind.Number ? cost.GetDouble() : null,
                    DurationMs = root.TryGetProperty("duration_ms", out var dur) && dur.ValueKind == JsonValueKind.Number ? dur.GetInt64() : null
                };
                break;
        }
    }

    private static IEnumerable<JsonElement> Blocks(JsonElement root)
    {
        if (root.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in content.EnumerateArray()) yield return b;
        }
    }

    private static string ContentText(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var c)) return string.Empty;
        if (c.ValueKind == JsonValueKind.String) return c.GetString() ?? string.Empty;
        if (c.ValueKind != JsonValueKind.Array) return c.ToString();
        return string.Join("\n", c.EnumerateArray().Where(x => Str(x, "type") == "text").Select(x => Str(x, "text")));
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
