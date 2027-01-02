using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Decision.Core.Engine;
using Decision.Core.Guard;
using Decision.Core.Storage;

namespace Decision.Web;

/// <summary>The "AI watch" screen and the address the guard hook asks.</summary>
internal static class GuardEndpoints
{
    private sealed record RegisterRequest(string? Scope, string? Folder, bool Remove = false, string? Token = null, string? Language = null);

    private sealed record SettingsRequest(string? ProfileKey, bool? SkipConfirm, string? WhenClosed, string? Language,
        Dictionary<string, GuardRuleSetting>? Rules, List<GuardCustomRule>? Custom);

    private sealed record TryRequest(string? Tool, string? Command, string? Folder, string? Mode);

    public static void AddServices(IServiceCollection services)
    {
        services.AddSingleton<GuardHost>();
        // Writes the endpoint file when the server is up and removes it when it stops.
        services.AddHostedService(sp => sp.GetRequiredService<GuardHost>());
    }

    public static void Map(RouteGroupBuilder api)
    {
        var guard = api.MapGroup("/guard");

        // Only the hook may call this: it knows the password the app wrote to the endpoint file.
        guard.MapPost("/check", async (HttpContext http, GuardHost host, CancellationToken ct) =>
        {
            if (!host.Accepts(http.Request.Headers[GuardEndpoint.TokenHeader].ToString()))
            {
                return Results.Json(new { error = "Only the guard hook may call this." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var call = await http.Request.ReadFromJsonAsync<GuardCall>(ct);
            return call is null ? Results.BadRequest(new { error = "No call." }) : Results.Ok(await host.CheckAsync(call, ct));
        });

        guard.MapGet("/status", (GuardHost host) => Results.Ok(host.Status()));

        guard.MapPut("/settings", (SettingsRequest req, GuardHost host) =>
        {
            if (req.WhenClosed is not (null or GuardSettings.WhenClosedLeave or GuardSettings.WhenClosedJudge))
            {
                return Results.BadRequest(new { error = $"Unknown whenClosed: {req.WhenClosed}" });
            }

            if (req.Custom is { } custom && (custom.Count > 100 || custom.Any(c => c is null || string.IsNullOrWhiteSpace(c.Pattern) || c.Pattern.Length > 200)))
            {
                return Results.BadRequest(new { error = "A rule of your own needs 1 to 200 characters, and there can be 100 at most." });
            }

            host.Change(s =>
            {
                if (req.ProfileKey is not null) s.ProfileKey = req.ProfileKey.Length == 0 ? null : req.ProfileKey;
                if (req.SkipConfirm is { } skip) s.SkipConfirm = skip;
                if (req.WhenClosed is not null) s.WhenClosed = req.WhenClosed;
                if (req.Language is "ja" or "en") s.Language = req.Language;
                if (req.Rules is not null)
                {
                    s.Rules = req.Rules.Where(r => r.Value is not null && GuardRules.All.Any(i => i.Id == r.Key)).ToDictionary(r => r.Key, r => r.Value);
                }

                if (req.Custom is not null) s.Custom = req.Custom;
            });
            return Results.Ok(host.Status());
        });

        // Preview shows the change to Claude Code's settings file; the other one writes exactly that change.
        guard.MapPost("/register/preview", (RegisterRequest req, GuardHost host) =>
            Results.Ok(host.Registration.Preview(Scope(req.Scope), req.Folder, req.Remove)));

        guard.MapPost("/register", (RegisterRequest req, GuardHost host) =>
            Results.Ok(host.Register(Scope(req.Scope), req.Folder, req.Token, req.Remove, req.Language)));

        // What would happen to a command. Nothing is run and nothing is logged.
        guard.MapPost("/try", async (TryRequest req, GuardHost host, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Command)) return Results.BadRequest(new { error = "Write a command first." });
            var defaultFolder = OperatingSystem.IsWindows() ? @"C:\work\project" : "/Users/you/work/project";
            var folder = string.IsNullOrWhiteSpace(req.Folder) ? defaultFolder : req.Folder.Trim().Trim('"');
            var tool = req.Tool == "PowerShell" ? "PowerShell" : "Bash";
            var call = new GuardCall { ToolName = tool, ToolInput = new JsonObject { ["command"] = req.Command }, Cwd = folder, ProjectDir = folder };
            var verdict = await host.Service.CheckAsync(call, host.Settings(), req.Mode == "mock" ? "mock" : "live", ct);
            return Results.Ok(verdict);
        }).TracksActivity(ActivityKind.PostAction);

        guard.MapGet("/log", (string? date, GuardHost host) =>
        {
            var day = DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : DateOnly.FromDateTime(DateTime.Now);
            var entries = host.Log.Read(day);
            return Results.Ok(new
            {
                date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                days = host.Log.Days().Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                counts = GuardHost.Counts(entries),
                entries = entries.Take(500)
            });
        });
    }

    private static string Scope(string? scope) => scope == GuardRegistration.ScopeAll ? GuardRegistration.ScopeAll : GuardRegistration.ScopeProject;
}

/// <summary>What the screen and the hook share while the app runs.</summary>
internal sealed class GuardHost(
    UserSettingsStore settingsStore,
    DecisionProfileStore profiles,
    DecisionExecutionService judge,
    ExecutionHistoryStore history,
    IConfiguration configuration,
    IHostApplicationLifetime lifetime,
    Microsoft.AspNetCore.Hosting.Server.IServer server) : IHostedService
{
    private readonly string _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private GuardEndpoint? _endpoint;

    // Both can be set, so tests never touch the real ~/.claude.
    private string Home => configuration["GuardHome"] is { Length: > 0 } home ? home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private string? CliExe => configuration["GuardCli"] is { Length: > 0 } cli ? cli : DecisionWebApp.FindCli().Exe;

    public GuardRegistration Registration => new(Home, CliExe, settingsStore.FilePath);

    public GuardService Service => new(profiles, judge, Home);

    private string LogDir => Path.Combine(Path.GetDirectoryName(history.FilePath)!, "guard");

    public GuardLog Log => new(() => LogDir);

    public GuardSettings Settings() => settingsStore.Load().Guard ?? new GuardSettings();

    public void Change(Action<GuardSettings> change) => settingsStore.Update(s =>
    {
        s.Guard ??= new GuardSettings();
        change(s.Guard);
        Folders(s.Guard);
    });

    private void Folders(GuardSettings s)
    {
        s.ProfilesDir = profiles.RootDirectory;
        s.LogDir = LogDir;
    }

    public bool Accepts(string token) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(_token));

    public async Task<GuardVerdict> CheckAsync(GuardCall call, CancellationToken ct)
    {
        var verdict = await Service.CheckAsync(call, Settings(), "live", ct);
        Log.Add(GuardService.Entry(call, verdict));
        return verdict;
    }

    public GuardRegistrationResult Register(string scope, string? folder, string? token, bool remove, string? language)
    {
        var result = Registration.Apply(scope, folder, token, remove);
        if (result.Problem is not null) return result;
        var target = new GuardTarget(scope, scope == GuardRegistration.ScopeAll ? null : Path.GetDirectoryName(Path.GetDirectoryName(result.File)));
        Change(s =>
        {
            s.Targets.RemoveAll(t => Same(t, target));
            if (!remove) s.Targets.Add(target);
            if (language is "ja" or "en") s.Language = language;
        });
        if (!remove) Announce();
        return result;
    }

    private static bool Same(GuardTarget a, GuardTarget b) =>
        a.Scope == b.Scope && string.Equals(a.Folder, b.Folder, StringComparison.OrdinalIgnoreCase);

    public static object Counts(List<GuardLogEntry> entries) => new
    {
        pass = entries.Count(e => e.Decision is GuardDecision.Pass or GuardDecision.Allow),
        ask = entries.Count(e => e.Decision == GuardDecision.Ask),
        deny = entries.Count(e => e.Decision == GuardDecision.Deny)
    };

    public object Status()
    {
        var saved = settingsStore.Load().Guard;
        var s = saved ?? new GuardSettings();
        // The profiles folder can be moved in Settings; the hook must follow.
        if (saved is { Targets.Count: > 0 } && (saved.ProfilesDir != profiles.RootDirectory || saved.LogDir != LogDir)) Change(_ => { });

        var registration = Registration;
        var candidates = s.Targets.ToList();
        var all = new GuardTarget(GuardRegistration.ScopeAll, null);
        if (!candidates.Any(t => Same(t, all)) && registration.Inspect(all.Scope, null).State != "off") candidates.Add(all);
        var targets = candidates.Select(t =>
        {
            var (state, disabled) = registration.Inspect(t.Scope, t.Folder);
            return new { scope = t.Scope, folder = t.Folder, file = registration.FileFor(t.Scope, t.Folder), state, hooksDisabled = disabled };
        }).ToList();

        var (key, profile) = Service.ResolveProfile(s);
        return new
        {
            targets,
            watching = targets.Count(t => t.state == "on" && !t.hooksDisabled),
            cliReady = CliExe is { } exe && File.Exists(exe),
            settings = new { profileKey = s.ProfileKey ?? "", skipConfirm = s.SkipConfirm, whenClosed = s.WhenClosed, language = s.Language, custom = s.Custom },
            effective = new { key, name = profile?.Name, missing = profile is null, builtIn = key == GuardDefaultProfile.Key },
            profiles = profiles.ListAllProfiles()
                .Where(p => p.Profile.Routes.Any(r => r.AgentAction is not null))
                .Select(p => new { key = p.ProfileKey, name = p.Profile.Name }),
            rules = GuardRules.All.Select(r =>
            {
                var own = s.Rules.GetValueOrDefault(r.Id);
                return new { id = r.Id, enabled = own?.Enabled ?? true, action = own?.Action ?? r.DefaultAction, defaultAction = r.DefaultAction };
            }),
            today = Counts(Log.Read(DateOnly.FromDateTime(DateTime.Now)))
        };
    }

    /// <summary>Tells the hook where this app listens. Only for people who use the guard.</summary>
    private void Announce()
    {
        var address = server.Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()?.Addresses.FirstOrDefault();
        if (address is null) return;
        // "Listen on everything" is reached from this PC by the loopback address.
        var url = System.Text.RegularExpressions.Regex.Replace(address, @"//(0\.0\.0\.0|\[::\]|\+|\*)(?=[:/]|$)", "//127.0.0.1");
        try
        {
            _endpoint = new GuardEndpoint(url, _token, Environment.ProcessId);
            _endpoint.Write(settingsStore.FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The hook then works as it does while the app is closed.
            Console.Error.WriteLine($"guard endpoint: {ex.Message}");
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lifetime.ApplicationStarted.Register(() =>
        {
            if (settingsStore.Load().Guard is not { Targets.Count: > 0 }) return;
            Change(_ => { });
            Announce();
        });
        lifetime.ApplicationStopping.Register(() => _endpoint?.Delete(settingsStore.FilePath));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
