using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Storage;
using Decision.Core.Work;

namespace Decision.Core.Guard;

public sealed class GuardHookOptions
{
    public required string SettingsPath { get; init; }
    /// <summary>CLAUDE_PROJECT_DIR: the folder Claude Code was opened in. The working folder may have moved since.</summary>
    public string? ProjectDir { get; init; }
    public string Home { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>The model used while the app is closed. Tests put a fake here.</summary>
    public Func<UserSettingsStore, IDecisionBackend>? Backend { get; init; }
}

/// <summary>
/// The PreToolUse hook. Claude Code lets the call through when a hook fails or is too slow,
/// so every path ends in an answer in time, and what goes wrong becomes "ask".
/// </summary>
public static class GuardHook
{
    private const int MaxInputBytes = 4 * 1024 * 1024;

    private sealed class State
    {
        public GuardSettings Settings = new();
        public GuardCall? Call;
        public GuardLog? Log;
    }

    /// <summary>The JSON for standard output, or null to leave Claude Code to its usual way.</summary>
    public static async Task<string?> RunAsync(Stream input, GuardHookOptions options)
    {
        var state = new State();
        try
        {
            return await Task.Run(() => CheckAsync(input, options, state)).WaitAsync(options.Timeout);
        }
        catch (Exception ex)
        {
            // Everything, on purpose: an unhandled error would let the call through.
            Console.Error.WriteLine($"guard-hook: {ex.GetType().Name}: {SecretRedactor.Redact(ex.Message)}");
            var verdict = GuardService.Failed(state.Settings.Language, ex is TimeoutException
                ? GuardTexts.Pick(state.Settings.Language, "時間内に終わりませんでした", "It took too long") : null);
            Record(state, verdict);
            return Output(verdict);
        }
    }

    public static string? Output(GuardVerdict verdict) => verdict.Decision == GuardDecision.Pass ? null : new JsonObject
    {
        ["hookSpecificOutput"] = new JsonObject
        {
            ["hookEventName"] = "PreToolUse",
            ["permissionDecision"] = verdict.Decision,
            ["permissionDecisionReason"] = verdict.Reason
        }
    }.ToJsonString(WorkFolder.Json);

    private static async Task<string?> CheckAsync(Stream input, GuardHookOptions options, State state)
    {
        var store = new UserSettingsStore(options.SettingsPath);
        var saved = store.Load();
        var settings = state.Settings = saved.Guard ?? new GuardSettings();
        var log = state.Log = new GuardLog(() => settings.LogDir
            ?? Path.Combine(Path.GetDirectoryName(store.FilePath)!, "history", "guard"));

        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await input.ReadAsync(chunk)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxInputBytes) return Output(GuardService.Failed(settings.Language));
        }

        var bytes = buffer.ToArray().AsSpan();
        if (bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
        var root = JsonNode.Parse(bytes) as JsonObject;
        var call = new GuardCall
        {
            ToolName = Text(root?["tool_name"]) ?? string.Empty,
            ToolInput = root?["tool_input"] as JsonObject,
            Cwd = Text(root?["cwd"]),
            ProjectDir = string.IsNullOrWhiteSpace(options.ProjectDir) ? null : options.ProjectDir
        };
        if (call.ToolName.Length == 0 || call.ToolInput is null) return Output(GuardService.Failed(settings.Language));
        state.Call = call;

        var local = new GuardService(null, null, options.Home);
        var verdict = local.CheckWithoutModel(call, settings);
        if (verdict is null)
        {
            if (await AskAppAsync(call, settings, options) is { } fromApp)
            {
                // The app writes the log itself; a failure on the way there is written here.
                if (fromApp.Basis == GuardBasis.Error && fromApp.Ms < 0) log.Add(GuardService.Entry(call, fromApp));
                return Output(fromApp);
            }

            verdict = await WithoutAppAsync(call, store, saved, settings, options);
        }

        log.Add(GuardService.Entry(call, verdict));
        return Output(verdict);
    }

    // Nothing may be thrown after the answer is known.
    private static void Record(State state, GuardVerdict verdict)
    {
        try
        {
            if (state.Call is not null) state.Log?.Add(GuardService.Entry(state.Call, verdict));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"guard log: {ex.GetType().Name}");
        }
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Null when the app is not running. A negative Ms marks an answer the app never gave.</summary>
    private static async Task<GuardVerdict?> AskAppAsync(GuardCall call, GuardSettings settings, GuardHookOptions options)
    {
        var endpoint = GuardEndpoint.Read(options.SettingsPath);
        if (endpoint is null || !endpoint.IsAlive()) return null;

        GuardVerdict Broken()
        {
            var failed = GuardService.Failed(settings.Language, GuardTexts.Pick(settings.Language, "アプリが応答しません", "The app did not answer"));
            failed.Ms = -1;
            return failed;
        }

        try
        {
            // The command is only ever sent to this PC.
            if (!Uri.TryCreate(endpoint.Url.TrimEnd('/') + "/api/guard/check", UriKind.Absolute, out var url) || !url.IsLoopback) return Broken();
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = options.Timeout };
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(call, options: WorkFolder.Json) };
            request.Headers.Add(GuardEndpoint.TokenHeader, endpoint.Token);
            using var response = await client.SendAsync(request);
            if (!response.IsSuccessStatusCode) return Broken();
            var verdict = await response.Content.ReadFromJsonAsync<GuardVerdict>(WorkFolder.Json);
            return verdict?.Decision is GuardDecision.Pass or GuardDecision.Allow or GuardDecision.Ask or GuardDecision.Deny ? verdict : Broken();
        }
        catch (HttpRequestException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or FormatException)
        {
            return Broken();
        }
    }

    private static async Task<GuardVerdict> WithoutAppAsync(GuardCall call, UserSettingsStore store, UserSettings saved, GuardSettings settings, GuardHookOptions options)
    {
        if (settings.WhenClosed != GuardSettings.WhenClosedJudge)
        {
            return new GuardVerdict
            {
                Decision = GuardDecision.Pass,
                Basis = GuardBasis.Fixed,
                Reason = GuardTexts.Pick(settings.Language, "アプリを閉じているため、いつもの確認に任せました", "The app is closed, so this was left to the usual confirmation")
            };
        }

        // Never from the working folder: see GuardSettings.ProfilesDir.
        var profilesDir = settings.ProfilesDir ?? saved.ProfilesDir;
        var profiles = new DecisionProfileStore(profilesDir ?? Path.Combine(Path.GetDirectoryName(store.FilePath)!, "profiles"));
        var backend = options.Backend?.Invoke(store) ?? RoutingDecisionBackend.CreateDefault(store);
        var service = new GuardService(profiles, new DecisionExecutionService(profiles, backend), options.Home)
        {
            JudgeTimeout = options.Timeout * 0.85
        };
        // The backend is not disposed: stopping its runtime can take longer than the hook has, and the process ends now.
        return await service.CheckAsync(call, settings);
    }
}
