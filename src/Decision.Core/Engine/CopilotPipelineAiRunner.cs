using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Decision.Core.Engine;

/// <summary>
/// GitHub Copilot SDK for the llm and agent post-actions. Each request is a fresh session in Empty mode
/// (no config discovery, no custom instructions, no MCP servers). Tool rules are written in Claude Code style
/// ("Read", "Read(public/**)", "Write(out/**)") and mapped to Copilot's built-in tools; every read or write permission
/// is checked against the work directory (rejecting symlinks/junctions) and the corresponding read/write patterns, and
/// anything else (shell, URLs, MCP) is rejected.
/// </summary>
public sealed class CopilotPipelineAiRunner : IAsyncDisposable
{
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private CopilotClient? _client;

    /// <summary>Claude Code tool name → Copilot built-in tools.</summary>
    private static readonly Dictionary<string, string[]> ToolMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Read"] = ["view"],
        ["Glob"] = ["glob"],
        ["Grep"] = ["grep"],
        // Which write tools a model gets depends on the model (GPT models use apply_patch), so allow all of them.
        ["Write"] = ["create", "edit", "apply_patch", "str_replace_editor"],
        ["Edit"] = ["edit", "apply_patch", "str_replace_editor"],
        ["view"] = ["view"],
        ["glob"] = ["glob"],
        ["grep"] = ["grep"],
        ["create"] = ["create"],
        ["edit"] = ["edit"],
        ["apply_patch"] = ["apply_patch"]
    };

    private static readonly HashSet<string> ReadRules = new(StringComparer.OrdinalIgnoreCase) { "Read", "Glob", "Grep", "view", "glob", "grep" };
    private static readonly HashSet<string> WriteRules = new(StringComparer.OrdinalIgnoreCase) { "Write", "Edit", "create", "edit", "apply_patch" };

    private async Task<CopilotClient> EnsureClientAsync(CancellationToken cancellationToken)
    {
        if (_client is not null) return _client;
        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_client is not null) return _client;
            var baseDir = Environment.GetEnvironmentVariable("COPILOT_HOME")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot");
            var client = new CopilotClient(new CopilotClientOptions
            {
                Mode = CopilotClientMode.Empty,
                Runtime = RuntimeConnection.ForDefault(baseDir, null)
            });
            await client.StartAsync(cancellationToken);
            _client = client;
            return client;
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>The Copilot tools to enable and the read/write patterns (relative to the work directory) for the given rules.</summary>
    public static (List<string> Tools, List<string> ReadPatterns, List<string> WritePatterns, List<string> Ignored) MapRules(IEnumerable<string> rules)
    {
        var tools = new List<string>();
        var reads = new List<string>();
        var writes = new List<string>();
        var ignored = new List<string>();
        foreach (var raw in rules)
        {
            var rule = raw.Trim();
            if (rule.Length == 0) continue;
            var paren = rule.IndexOf('(');
            var name = (paren > 0 ? rule[..paren] : rule).Trim();
            var pattern = paren > 0 && rule.EndsWith(')') ? rule[(paren + 1)..^1].Trim() : null;
            if (!ToolMap.TryGetValue(name, out var mapped))
            {
                ignored.Add(rule);
                continue;
            }
            foreach (var t in mapped)
            {
                if (!tools.Contains(t)) tools.Add(t);
            }
            var effectivePattern = string.IsNullOrEmpty(pattern) ? "**" : pattern;
            if (ReadRules.Contains(name) && !reads.Contains(effectivePattern)) reads.Add(effectivePattern);
            if (WriteRules.Contains(name) && !writes.Contains(effectivePattern)) writes.Add(effectivePattern);
        }
        return (tools, reads, writes, ignored);
    }

    /// <summary>True when read access is permitted by at least one configured read pattern without escaping via links.</summary>
    public static bool IsReadAllowed(string root, string? path, IReadOnlyList<string> readPatterns)
        => readPatterns.Count > 0 && IsAllowedPath(root, path, readPatterns);

    /// <summary>True when write access is permitted by at least one configured write pattern without escaping via links.</summary>
    public static bool IsWriteAllowed(string root, string? path, IReadOnlyList<string> writePatterns)
        => writePatterns.Count > 0 && IsAllowedPath(root, path, writePatterns);

    /// <summary>True when <paramref name="path"/> is inside <paramref name="root"/> (without traversing symlinks/junctions) and, if patterns are given, matches one of them.</summary>
    public static bool IsAllowedPath(string root, string? path, IReadOnlyList<string>? patterns)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path)) return false;
        string rootDir;
        string full;
        try
        {
            rootDir = NormalizeDir(Path.GetFullPath(root));
            full = NormalizeDir(Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(rootDir, path)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        var effectiveRoot = rootDir;
        var effectiveFull = full;
        if (!IsUnderRoot(effectiveRoot, effectiveFull))
        {
            // On macOS, system prefixes such as /var -> /private/var and /tmp -> /private/tmp mean
            // Path.GetTempPath() and the Copilot runtime may disagree on the prefix above rootDir.
            // Resolve symlinks only up to rootDir itself so symlinks inside rootDir remain rejected.
            var canonicalRoot = ResolveRootAncestors(rootDir);
            var canonicalFull = ResolveMatchingPrefix(full, rootDir, canonicalRoot);
            if (!IsUnderRoot(canonicalRoot, canonicalFull)) return false;
            effectiveRoot = canonicalRoot;
            effectiveFull = canonicalFull;
        }
        if (ContainsLinkInTraversal(effectiveRoot, path) || ContainsLinkUnderRoot(effectiveRoot, effectiveFull)) return false;
        if (patterns is null) return true;
        var fullRoot = effectiveRoot.EndsWith(Path.DirectorySeparatorChar) ? effectiveRoot : effectiveRoot + Path.DirectorySeparatorChar;
        var rel = Path.GetRelativePath(fullRoot, effectiveFull).Replace('\\', '/');
        return patterns.Any(p => GlobToRegex(p).IsMatch(rel));
    }

    private static string ResolveRootAncestors(string rootDir)
    {
        if (OperatingSystem.IsWindows()) return rootDir;
        try
        {
            var root = Path.GetPathRoot(rootDir) ?? Path.DirectorySeparatorChar.ToString();
            var rest = rootDir[root.Length..];
            var current = root;
            foreach (var seg in rest.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, seg);
                var info = new DirectoryInfo(current);
                if (info.Exists && info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } resolved)
                {
                    current = NormalizeDir(Path.GetFullPath(resolved.FullName));
                }
            }
            return NormalizeDir(current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return rootDir;
        }
    }

    private static string ResolveMatchingPrefix(string candidateFull, string originalRoot, string canonicalRoot)
    {
        if (OperatingSystem.IsWindows() || string.Equals(originalRoot, canonicalRoot, StringComparison.Ordinal))
        {
            return candidateFull;
        }
        if (IsUnderRoot(canonicalRoot, candidateFull)) return candidateFull;
        try
        {
            var root = Path.GetPathRoot(candidateFull) ?? Path.DirectorySeparatorChar.ToString();
            var segments = candidateFull[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            var current = root;
            for (var i = 0; i < segments.Length; i++)
            {
                current = Path.Combine(current, segments[i]);
                var info = new DirectoryInfo(current);
                if (info.Exists && info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } resolved)
                {
                    var expanded = NormalizeDir(Path.GetFullPath(resolved.FullName));
                    var remaining = segments[(i + 1)..];
                    var rebuilt = remaining.Length == 0 ? expanded : NormalizeDir(Path.Combine([expanded, .. remaining]));
                    if (IsUnderRoot(canonicalRoot, rebuilt)) return rebuilt;
                    current = expanded;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Fall through to original candidate.
        }
        return candidateFull;
    }

    private static string NormalizeDir(string fullPath)
    {
        var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 0) return Path.DirectorySeparatorChar.ToString();
        if (OperatingSystem.IsWindows() && trimmed.Length == 2 && trimmed[1] == ':')
        {
            return trimmed + Path.DirectorySeparatorChar;
        }
        return trimmed;
    }

    private static bool IsUnderRoot(string rootDir, string candidateFull)
    {
        var fullRoot = rootDir.EndsWith(Path.DirectorySeparatorChar) ? rootDir : rootDir + Path.DirectorySeparatorChar;
        var candidate = candidateFull.EndsWith(Path.DirectorySeparatorChar) ? candidateFull : candidateFull + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return candidate.StartsWith(fullRoot, comparison);
    }

    private static bool ContainsLinkUnderRoot(string rootDir, string full)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(rootDir, full, comparison)) return false;
        var rel = Path.GetRelativePath(rootDir, full);
        if (rel == ".") return false;
        var segments = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = rootDir;
        foreach (var seg in segments)
        {
            current = Path.Combine(current, seg);
            if (IsSymlinkOrJunction(current)) return true;
        }
        return false;
    }

    private static bool ContainsLinkInTraversal(string rootDir, string rawPath)
    {
        var parts = rawPath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (!parts.Any(p => p == "..")) return false;
        var current = Path.IsPathRooted(rawPath) ? (Path.GetPathRoot(rawPath) ?? Path.DirectorySeparatorChar.ToString()) : rootDir;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var part in parts)
        {
            if (part == ".") continue;
            if (part == "..")
            {
                var checkDir = NormalizeDir(current);
                if (IsUnderRoot(rootDir, checkDir) && !string.Equals(checkDir, rootDir, comparison)
                    && IsSymlinkOrJunction(checkDir))
                {
                    return true;
                }
                current = Path.GetFullPath(Path.Combine(current, ".."));
                continue;
            }
            current = Path.Combine(current, part);
            var normalized = NormalizeDir(current);
            if (IsUnderRoot(rootDir, normalized) && !string.Equals(normalized, rootDir, comparison)
                && IsSymlinkOrJunction(normalized))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsSymlinkOrJunction(string path)
    {
        try
        {
            var fileInfo = new FileInfo(path);
            if (fileInfo.LinkTarget is not null) return true;
            var dirInfo = new DirectoryInfo(path);
            if (dirInfo.LinkTarget is not null) return true;
            if (fileInfo.Exists || dirInfo.Exists)
            {
                var attrs = File.GetAttributes(path);
                if (attrs.HasFlag(FileAttributes.ReparsePoint))
                {
                    if (!OperatingSystem.IsWindows()) return true;
                    if (attrs.HasFlag(FileAttributes.Directory)) return true;
                    if (fileInfo.ResolveLinkTarget(returnFinalTarget: true) is not null) return true;
                }
            }
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    internal static PermissionDecision? EvaluatePermission(
        PermissionRequest permission,
        string workDirectory,
        IReadOnlyList<string> readPatterns,
        IReadOnlyList<string> writePatterns) => permission switch
    {
        PermissionRequestRead read when IsReadAllowed(workDirectory, read.Path, readPatterns) => PermissionDecision.ApproveOnce(),
        PermissionRequestWrite write when IsWriteAllowed(workDirectory, write.FileName, writePatterns) => PermissionDecision.ApproveOnce(),
        _ => null
    };

    private static Regex GlobToRegex(string pattern)
    {
        // Drop a leading "./" or "/" only: ".decision-agent/..." keeps its dot.
        var p = pattern.Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];
        p = p.TrimStart('/');
        if (p.Length == 0 || p == "**") return new Regex("^.*$");
        var rx = "^" + Regex.Escape(p).Replace(@"\*\*/", "(.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]") + "$";
        return new Regex(rx, OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None);
    }

    public sealed class TurnCoordinator
    {
        private readonly object _gate = new();
        private TaskCompletionSource<(bool Aborted, string? Error)> _done = NewDone();

        private static TaskCompletionSource<(bool Aborted, string? Error)> NewDone() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete(bool aborted, string? error)
        {
            TaskCompletionSource<(bool Aborted, string? Error)> target;
            lock (_gate) target = _done;
            target.TrySetResult((aborted, error));
        }

        public async Task<(bool Aborted, string? Error)> SendAndWaitAsync(
            Func<CancellationToken, Task> send,
            bool reset,
            CancellationToken timeoutToken,
            CancellationToken callerToken)
        {
            Task<(bool Aborted, string? Error)> waitTask;
            lock (_gate)
            {
                if (reset) _done = NewDone();
                if (timeoutToken.IsCancellationRequested && !callerToken.IsCancellationRequested)
                {
                    _done.TrySetResult((true, null));
                    return (true, null);
                }
                waitTask = _done.Task;
            }

            try
            {
                await send(timeoutToken);
            }
            catch (OperationCanceledException) when (timeoutToken.IsCancellationRequested && !callerToken.IsCancellationRequested)
            {
                return (true, null);
            }

            return await waitTask;
        }
    }

    public async Task<PipelineAiResult> RunAsync(PipelineAiRequest request, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        Directory.CreateDirectory(request.WorkDirectory);
        var (tools, readPatterns, writePatterns, ignored) = MapRules(request.AllowedTools);
        var denials = new List<string>();
        var toolCalls = new List<string>();
        var toolNames = new Dictionary<string, string>();
        var gate = new object();

        CopilotClient client;
        try
        {
            client = await EnsureClientAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PipelineAiResult { Success = false, Error = "Copilot could not start: " + ex.Message, DurationMs = sw.ElapsedMilliseconds };
        }

        var create = new CreateSessionOptions
        {
            ClientName = "decision-studio",
            Model = string.IsNullOrWhiteSpace(request.Model) || request.Model == "auto" ? null : request.Model.Trim(),
            WorkingDirectory = request.WorkDirectory,
            EnableConfigDiscovery = false,
            Instructions = new CreateSessionInstructionOptions { SkipCustomInstructions = true },
            Tools = new SessionToolOptions { AvailableTools = tools.Count > 0 ? new ToolSet().AddBuiltIn(tools) : [] },
            Permissions = new SessionPermissionOptions
            {
                OnRequest = (permission, _) =>
                {
                    var decision = EvaluatePermission(permission, request.WorkDirectory, readPatterns, writePatterns);
                    if (decision is not null) return Task.FromResult(decision);
                    var kind = permission.GetType().Name.Replace("PermissionRequest", string.Empty);
                    var target = permission switch
                    {
                        PermissionRequestRead r => r.Path,
                        PermissionRequestWrite w => w.FileName,
                        PermissionRequestShell s => s.FullCommandText,
                        _ => null
                    };
                    lock (gate) denials.Add(string.IsNullOrEmpty(target) ? kind : $"{kind}({target})");
                    return Task.FromResult(PermissionDecision.Reject("Not allowed in this Decision Studio pipeline step."));
                }
            },
            Events = new SessionEventOptions { Streaming = false }
        };
        // Empty mode sends no environment context, and the tools resolve relative paths against the session's own
        // state folder. Name the work folder and ask for absolute paths so file tools land where the permission check expects.
        var workDirFull = Path.GetFullPath(request.WorkDirectory);
        var system = tools.Count > 0
            ? $"The working directory is {workDirFull}. Always pass absolute paths inside it to file tools; a relative path such as \"out/report.md\" means {Path.Combine(workDirFull, "out", "report.md")}."
              + (string.IsNullOrWhiteSpace(request.SystemPrompt) ? string.Empty : "\n\n" + request.SystemPrompt)
            : request.SystemPrompt;
        if (!string.IsNullOrWhiteSpace(request.OutputSchema))
        {
            // Copilot has no structured-output switch: ask for the shape, then extract and check the JSON below.
            system = (string.IsNullOrWhiteSpace(system) ? string.Empty : system + "\n\n") + JsonAnswerInstruction(request.OutputSchema);
        }
        if (!string.IsNullOrWhiteSpace(system))
        {
            create.SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Append, Content = system };
        }
        if (tools.Count > 0)
        {
            create.Filesystem = new CreateSessionFilesystemOptions { AdditionalDirectories = [workDirFull] };
        }
        if (!string.IsNullOrWhiteSpace(request.Effort))
        {
            create.Inference = new SessionInferenceOptions { ReasoningEffort = request.Effort };
        }

        CopilotSession session;
        try
        {
            session = await client.CreateSessionAsync(create, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PipelineAiResult { Success = false, Error = "Copilot session could not start: " + ex.Message, DurationMs = sw.ElapsedMilliseconds };
        }

        await using (session)
        {
            var turnCoordinator = new TurnCoordinator();
            string lastText = string.Empty;
            string? lastError = null;
            var turns = 0;
            var maxTurns = request.MaxTurns is > 0 ? request.MaxTurns.Value : int.MaxValue;
            var overTurns = false;

            using var subscription = session.On<SessionEvent>(evt =>
            {
                switch (evt)
                {
                    case AssistantMessageEvent m:
                        lock (gate)
                        {
                            turns++;
                            if (!string.IsNullOrWhiteSpace(m.Data?.Content)) lastText = m.Data!.Content;
                            if (turns > maxTurns && !overTurns)
                            {
                                overTurns = true;
                                _ = session.AbortAsync(CancellationToken.None);
                            }
                        }
                        break;
                    case ToolExecutionStartEvent ts when ts.Data is not null:
                        lock (gate) toolNames[ts.Data.ToolCallId] = ts.Data.ToolName;
                        break;
                    case ToolExecutionCompleteEvent tc when tc.Data is not null:
                        lock (gate)
                        {
                            var name = toolNames.GetValueOrDefault(tc.Data.ToolCallId, "tool");
                            toolCalls.Add(tc.Data.Success ? $"{name} ok" : $"{name} failed: {tc.Data.Error?.Message ?? tc.Data.Result?.Content}");
                        }
                        break;
                    case SessionErrorEvent e:
                        lock (gate) lastError = e.Data?.Message ?? "Copilot reported an error.";
                        break;
                    case SessionIdleEvent idle:
                        string? err;
                        lock (gate) err = lastError;
                        turnCoordinator.Complete(idle.Data?.Aborted == true, err);
                        break;
                }
            });

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSec <= 0 ? 120 : request.TimeoutSec, 5, 3600)));
            using var abort = timeout.Token.Register(() =>
            {
                _ = session.AbortAsync(CancellationToken.None);
                turnCoordinator.Complete(true, null);
            });

            bool aborted;
            string? error;
            try
            {
                (aborted, error) = await turnCoordinator.SendAndWaitAsync(
                    ct => session.SendAsync(new MessageOptions { Prompt = request.Prompt }, ct),
                    reset: false,
                    timeout.Token,
                    cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new PipelineAiResult { Success = false, Error = "Copilot could not send the prompt: " + ex.Message, DurationMs = sw.ElapsedMilliseconds };
            }

            // With an output schema, one correction round when the reply holds no JSON that matches it.
            string? structured = null;
            if (!string.IsNullOrWhiteSpace(request.OutputSchema) && !aborted && error is null && !overTurns && !timeout.IsCancellationRequested)
            {
                string snapshot;
                lock (gate) snapshot = lastText;
                var problem = CheckJsonAnswer(snapshot, request.OutputSchema, out structured);
                if (problem is not null)
                {
                    try
                    {
                        (aborted, error) = await turnCoordinator.SendAndWaitAsync(
                            ct => session.SendAsync(new MessageOptions
                            {
                                Prompt = $"Your last reply cannot be used: {problem}. Reply again with only the JSON value that matches the schema, no other text."
                            }, ct),
                            reset: true,
                            timeout.Token,
                            cancellationToken);
                        lock (gate) snapshot = lastText;
                        problem = aborted || error is not null ? problem : CheckJsonAnswer(snapshot, request.OutputSchema, out structured);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        problem = ex.Message;
                    }

                    if (problem is not null && error is null && !aborted) error = "The reply did not match the output schema: " + problem;
                }
            }
            sw.Stop();
            cancellationToken.ThrowIfCancellationRequested();

            string? failure = null;
            if (overTurns) failure = $"Copilot stopped after {maxTurns} turn(s) (maxTurns).";
            else if (timeout.IsCancellationRequested) failure = $"Copilot timed out after {request.TimeoutSec} s.";
            else if (aborted) failure = "Copilot stopped.";
            else if (error is not null) failure = error;

            var notes = ignored.Count > 0 ? new[] { "ignored tool rules: " + string.Join(", ", ignored) } : [];
            return new PipelineAiResult
            {
                Success = failure is null,
                Text = lastText.Trim(),
                Error = failure,
                Turns = turns,
                SessionId = session.SessionId,
                DurationMs = sw.ElapsedMilliseconds,
                PermissionDenials = denials.Concat(notes).ToList(),
                ToolCalls = toolCalls.ToList(),
                StructuredJson = failure is null ? structured : null,
                Command = $"copilot session (tools: {(tools.Count > 0 ? string.Join(", ", tools) : "none")})"
            };
        }
    }

    public static string JsonAnswerInstruction(string schema) =>
        "Your final reply must be only one JSON value that matches this JSON Schema, with no explanation and no code fence:\n" + schema;

    /// <summary>Finds the JSON value in a reply (bare, or inside a ```json fence) and checks it against the schema. Null when it fits.</summary>
    public static string? CheckJsonAnswer(string reply, string schema, out string? json)
    {
        json = null;
        var node = PipelineJsonOutput.Extract(reply);
        if (node is null) return "no JSON value was found";
        var problems = PipelineJsonOutput.Validate(schema, node);
        if (problems.Count > 0) return string.Join("; ", problems.Take(5));
        json = node.ToJsonString();
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
            _client = null;
        }
        _initLock.Dispose();
    }
}
