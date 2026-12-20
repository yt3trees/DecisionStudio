using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Decision.Core.Chat;

namespace Decision.Core.Engine;

/// <summary>One prompt to an AI engine, run to completion without a person in the loop.</summary>
public sealed class PipelineAiRequest
{
    public required string Prompt { get; init; }
    public string? SystemPrompt { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public required string WorkDirectory { get; init; }

    /// <summary>Built-in tools made available. Empty: none (a plain LLM call).</summary>
    public IReadOnlyList<string> Tools { get; init; } = [];

    /// <summary>Tool rules approved without asking, e.g. "Write(out/**)". Anything else is refused.</summary>
    public IReadOnlyList<string> AllowedTools { get; init; } = [];

    public int? MaxTurns { get; init; }
    public double? MaxBudgetUsd { get; init; }
    public int TimeoutSec { get; init; } = 120;

    /// <summary>JSON Schema (as JSON text) the final answer must match. Null: free text.</summary>
    public string? OutputSchema { get; init; }
}

public sealed class PipelineAiResult
{
    public bool Success { get; init; }
    public string Text { get; init; } = string.Empty;
    public string? Error { get; init; }
    public double? CostUsd { get; init; }
    public int? Turns { get; init; }
    public string? SessionId { get; init; }
    public long DurationMs { get; init; }
    public IReadOnlyList<string> PermissionDenials { get; init; } = [];
    /// <summary>Tool calls the engine made, for the run log ("view ok", "create failed: ...").</summary>
    public IReadOnlyList<string> ToolCalls { get; init; } = [];
    public string? Command { get; init; }

    /// <summary>The final answer as JSON text when OutputSchema was given (Claude: structured_output; Copilot: the JSON found in the reply).</summary>
    public string? StructuredJson { get; init; }
}

/// <summary>Runs the llm and agent post-actions. Tests replace it with a fake.</summary>
public interface IPipelineAiRunner
{
    Task<PipelineAiResult> RunAsync(string engine, PipelineAiRequest request, CancellationToken cancellationToken = default);
}

public static class PipelineAiEngines
{
    public const string Claude = "claude";
    public const string Copilot = "copilot";
    public static readonly string[] All = [Claude, Copilot];

    public static bool IsKnown(string? engine) => All.Contains((engine ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase);
}

/// <summary>Sends each request to Claude Code ("claude") or GitHub Copilot ("copilot").</summary>
public sealed class PipelineAiRunner : IPipelineAiRunner
{
    private readonly ClaudeCliPipelineAiRunner _claude;
    private readonly Lazy<CopilotPipelineAiRunner> _copilot;

    public PipelineAiRunner(string? claudePath = null)
    {
        _claude = new ClaudeCliPipelineAiRunner(claudePath);
        _copilot = new Lazy<CopilotPipelineAiRunner>(() => new CopilotPipelineAiRunner());
    }

    public Task<PipelineAiResult> RunAsync(string engine, PipelineAiRequest request, CancellationToken cancellationToken = default)
    {
        var e = string.IsNullOrWhiteSpace(engine) ? PipelineAiEngines.Claude : engine.Trim();
        if (string.Equals(e, PipelineAiEngines.Claude, StringComparison.OrdinalIgnoreCase)) return _claude.RunAsync(request, cancellationToken);
        if (string.Equals(e, PipelineAiEngines.Copilot, StringComparison.OrdinalIgnoreCase)) return _copilot.Value.RunAsync(request, cancellationToken);
        return Task.FromResult(new PipelineAiResult { Success = false, Error = $"Unknown engine '{engine}'. Use \"claude\" or \"copilot\"." });
    }
}

/// <summary>
/// Claude Code headless (claude -p --output-format json). Always --restricted (no command-running tools,
/// file tools confined to the working directory, user/project settings ignored) and --strict-mcp-config
/// (no MCP servers), with --permission-mode dontAsk so any tool outside the allow list is refused.
/// </summary>
public sealed class ClaudeCliPipelineAiRunner
{
    private readonly ClaudeCliChatBackend _locator;

    public ClaudeCliPipelineAiRunner(string? configuredPath = null)
    {
        _locator = new ClaudeCliChatBackend(configuredPath);
    }

    public static IReadOnlyList<string> BuildArguments(PipelineAiRequest request)
    {
        var args = new List<string>
        {
            "-p", "--output-format", "json", "--restricted", "--strict-mcp-config",
            "--permission-mode", "dontAsk",
            "--tools", string.Join(",", request.Tools)
        };
        if (request.AllowedTools.Count > 0)
        {
            args.Add("--allowedTools");
            args.Add(string.Join(",", request.AllowedTools.Select(ToClaudeRule).Distinct()));
        }
        if (request.MaxTurns is > 0) { args.Add("--max-turns"); args.Add(request.MaxTurns.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        if (request.MaxBudgetUsd is > 0) { args.Add("--max-budget-usd"); args.Add(request.MaxBudgetUsd.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        if (!string.IsNullOrWhiteSpace(request.Model)) { args.Add("--model"); args.Add(request.Model.Trim()); }
        if (!string.IsNullOrWhiteSpace(request.Effort) && ClaudeCliChatBackend.Efforts.Contains(request.Effort)) { args.Add("--effort"); args.Add(request.Effort); }
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt)) { args.Add("--append-system-prompt"); args.Add(request.SystemPrompt); }
        if (!string.IsNullOrWhiteSpace(request.OutputSchema)) { args.Add("--json-schema"); args.Add(request.OutputSchema); }
        return args;
    }

    /// <summary>
    /// Claude Code checks file paths with Read(...) and Edit(...) rules; Edit(...) covers every tool that writes files.
    /// So "Write(out/**)" becomes "Edit(out/**)". A rule without a path is passed as is.
    /// </summary>
    public static string ToClaudeRule(string rule)
    {
        var r = rule.Trim();
        return r.StartsWith("Write(", StringComparison.OrdinalIgnoreCase) ? "Edit(" + r[6..] : r;
    }

    public async Task<PipelineAiResult> RunAsync(PipelineAiRequest request, CancellationToken cancellationToken = default)
    {
        var exe = _locator.ResolveExecutable();
        if (exe is null)
        {
            return new PipelineAiResult { Success = false, Error = "claude CLI not found. Install Claude Code or set DECISION_CLAUDE_PATH." };
        }

        Directory.CreateDirectory(request.WorkDirectory);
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
        foreach (var a in BuildArguments(request)) psi.ArgumentList.Add(a);
        // A nested run inside another Claude Code session must not inherit that session's markers.
        psi.Environment.Remove("CLAUDECODE");
        psi.Environment.Remove("CLAUDE_CODE_ENTRYPOINT");
        psi.Environment["CLAUDE_AGENT_SDK_CLIENT_APP"] = "decision-studio";
        var command = exe + " " + string.Join(" ", psi.ArgumentList.Select(a => a.Contains(' ') || a.Length == 0 ? $"\"{a}\"" : a));

        var sw = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return new PipelineAiResult { Success = false, Error = "Failed to start claude: " + ex.Message, Command = command };
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSec <= 0 ? 120 : request.TimeoutSec, 5, 3600)));
        using var kill = timeout.Token.Register(() => { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { } });

        var outTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.StandardInput.WriteAsync(request.Prompt);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The process ended before reading the prompt; its stderr says why.
        }

        await process.WaitForExitAsync(CancellationToken.None);
        var stdout = await outTask;
        var stderr = await errTask;
        sw.Stop();

        if (timeout.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new PipelineAiResult { Success = false, Error = $"claude timed out after {request.TimeoutSec} s.", DurationMs = sw.ElapsedMilliseconds, Command = command };
        }

        return Parse(stdout, stderr, process.ExitCode, sw.ElapsedMilliseconds, command);
    }

    /// <summary>Reads the single JSON result object that claude -p --output-format json prints.</summary>
    public static PipelineAiResult Parse(string stdout, string stderr, int exitCode, long durationMs, string? command = null)
    {
        var line = stdout.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{'));
        if (line is null)
        {
            var detail = (stderr + "\n" + stdout).Trim();
            return new PipelineAiResult
            {
                Success = false,
                Error = $"claude exited with code {exitCode} without a result." + (detail.Length > 0 ? "\n" + Tail(detail, 1200) : string.Empty),
                DurationMs = durationMs,
                Command = command
            };
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var text = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? string.Empty : string.Empty;
            var isError = root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
            var subtype = root.TryGetProperty("subtype", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
            double? cost = root.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDouble() : null;
            int? turns = root.TryGetProperty("num_turns", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetDouble(out var nd) && nd >= 0 && nd <= int.MaxValue ? (int)nd : null;
            var session = root.TryGetProperty("session_id", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            var denials = new List<string>();
            if (root.TryGetProperty("permission_denials", out var d) && d.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in d.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("tool_name", out var tn) && tn.ValueKind == JsonValueKind.String)
                    {
                        denials.Add(tn.GetString()!);
                    }
                }
            }

            string? structured = root.TryGetProperty("structured_output", out var so) && so.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                ? so.GetRawText()
                : null;
            var ok = !isError && exitCode == 0 && (subtype is null || subtype == "success");
            return new PipelineAiResult
            {
                Success = ok,
                Text = text.Trim(),
                Error = ok ? null : (subtype is not null && subtype != "success" ? $"claude stopped: {subtype}." : null) ?? (text.Length > 0 ? text : $"claude exited with code {exitCode}."),
                CostUsd = cost,
                Turns = turns,
                SessionId = session,
                DurationMs = durationMs,
                PermissionDenials = denials,
                Command = command,
                StructuredJson = structured
            };
        }
        catch (JsonException ex)
        {
            return new PipelineAiResult { Success = false, Error = "claude printed output that is not JSON: " + ex.Message, DurationMs = durationMs, Command = command };
        }
    }

    private static string Tail(string s, int max) => s.Length <= max ? s : "…" + s[^max..];
}
