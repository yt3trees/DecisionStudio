using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Decision.Core.Chat;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Core.Work;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;

namespace Decision.Web
{
    public sealed class DecisionWebAppOptions
    {
        public string? ContentRootPath { get; init; }
        public string? WebRootPath { get; init; }
        public string? ProfilesDir { get; init; }
        public string? PipelinesDir { get; init; }
        public string? PipelineRunsDir { get; init; }
        public string? SettingsFilePath { get; init; }
        public string? PipelineSecretsFilePath { get; init; }
        public IReadOnlyList<string>? Urls { get; init; }
        /// <summary>When set (desktop native shells), requires this token in X-Decision-Token for /api/* requests.</summary>
        public string? DesktopAuthToken { get; init; }
        /// <summary>Non-fatal warning message captured when seeding bundled samples fails on startup.</summary>
        public string? SeedWarning { get; init; }
        /// <summary>Tests only: judges Live runs instead of the real engines.</summary>
        public IDecisionBackend? LiveBackend { get; init; }
    }

    internal sealed class StorageLocationCoordinator
    {
        public UserSettingsStore SettingsStore { get; }
        public string DefaultProfilesDir { get; }
        public bool FollowPipelines { get; }
        public bool FollowPipelineRuns { get; }
        public bool FollowHistory { get; }
        public bool FollowChat { get; }
        public string? SeedWarning { get; }

        public StorageLocationCoordinator(
            UserSettingsStore settingsStore,
            string defaultProfilesDir,
            bool followPipelines,
            bool followPipelineRuns,
            bool followHistory,
            bool followChat,
            string? seedWarning = null)
        {
            SettingsStore = settingsStore;
            DefaultProfilesDir = Path.GetFullPath(defaultProfilesDir);
            FollowPipelines = followPipelines;
            FollowPipelineRuns = followPipelineRuns;
            FollowHistory = followHistory;
            FollowChat = followChat;
            SeedWarning = seedWarning;
        }
    }

    public static class DecisionWebApp
    {
        public const string DesktopAuthTokenHeader = "X-Decision-Token";

        public static WebApplication Create(string[] args, DecisionWebAppOptions? options = null)
        {
            var builder = WebApplication.CreateBuilder(BuildWebOptions(args, options));
            // The API reads and writes local files and runs scripts, so by default only this PC may call it. A web page
            // that re-points its own domain at 127.0.0.1 (DNS rebinding) arrives with its own Host header and gets 400.
            // To serve other hosts on purpose, set AllowedHosts (e.g. --AllowedHosts "localhost;myhost").
            if (string.IsNullOrWhiteSpace(builder.Configuration["AllowedHosts"]))
            {
                builder.Configuration["AllowedHosts"] = "localhost;*.localhost;127.0.0.1;[::1]";
            }
            if (options?.Urls is { Count: > 0 } urls)
            {
                builder.WebHost.UseUrls(urls.ToArray());
            }

            var settingsStore = new UserSettingsStore(options?.SettingsFilePath ?? builder.Configuration["SettingsFile"]);
            var pipelineSecretStore = new PipelineSecretStore(options?.PipelineSecretsFilePath ?? builder.Configuration["PipelineSecretsFile"]);
            var explicitProfilesDir = options?.ProfilesDir ?? builder.Configuration["ProfilesDir"];
            var profilesDir = ProfilesPathResolver.Resolve(explicitProfilesDir, settingsStore);
            var defaultProfilesDir = ProfilesPathResolver.ResolveDefault(explicitProfilesDir);

            var explicitPipelinesDir = options?.PipelinesDir ?? builder.Configuration["PipelinesDir"];
            var explicitPipelineRunsDir = options?.PipelineRunsDir ?? builder.Configuration["PipelineRunsDir"];
            var explicitHistoryFile = builder.Configuration["HistoryFile"];

            var pipelinesDir = string.IsNullOrWhiteSpace(explicitPipelinesDir)
                ? PipelineStore.DefaultDirectoryFor(profilesDir)
                : explicitPipelinesDir;
            var pipelineRunsDir = string.IsNullOrWhiteSpace(explicitPipelineRunsDir)
                ? PipelineRunStore.DefaultDirectoryFor(profilesDir)
                : explicitPipelineRunsDir;

            var coordinator = new StorageLocationCoordinator(
                settingsStore,
                defaultProfilesDir,
                followPipelines: string.IsNullOrWhiteSpace(explicitPipelinesDir),
                followPipelineRuns: string.IsNullOrWhiteSpace(explicitPipelineRunsDir),
                followHistory: string.IsNullOrWhiteSpace(explicitHistoryFile),
                followChat: string.IsNullOrWhiteSpace(builder.Configuration["ChatDir"]),
                seedWarning: options?.SeedWarning);

            builder.Services.AddSingleton(settingsStore);
            builder.Services.AddSingleton(pipelineSecretStore);
            builder.Services.AddSingleton(coordinator);
            builder.Services.AddSingleton(_ => new DecisionProfileStore(profilesDir));
            builder.Services.AddSingleton(_ => new PipelineStore(pipelinesDir));
            builder.Services.AddSingleton(_ => new PipelineRunStore(pipelineRunsDir));
            builder.Services.AddSingleton<ScriptExecutionService>();
            builder.Services.AddSingleton<ScriptDependencyService>();
            builder.Services.AddSingleton(_ => RoutingDecisionBackend.CreateDefault(settingsStore));
            builder.Services.AddSingleton<IDecisionBackend>(sp => options?.LiveBackend ?? sp.GetRequiredService<RoutingDecisionBackend>());
            // Both constructor arguments implement IDecisionBackend. Resolve only the Live one.
            builder.Services.AddSingleton(sp => new DecisionExecutionService(
                sp.GetRequiredService<DecisionProfileStore>(), sp.GetRequiredService<IDecisionBackend>()));
            builder.Services.AddSingleton(_ => new ExecutionHistoryStore(
                string.IsNullOrWhiteSpace(explicitHistoryFile) ? ExecutionHistoryStore.DefaultPathFor(profilesDir) : explicitHistoryFile));
            builder.Services.AddSingleton<IPipelineAiRunner>(_ => new PipelineAiRunner(builder.Configuration["ClaudePath"]));
            builder.Services.AddSingleton(sp => new PipelineExecutionService(
                sp.GetRequiredService<DecisionProfileStore>(),
                sp.GetRequiredService<DecisionExecutionService>(),
                sp.GetRequiredService<PipelineStore>(),
                sp.GetRequiredService<PipelineRunStore>(),
                sp.GetRequiredService<ScriptExecutionService>(),
                sp.GetRequiredService<ExecutionHistoryStore>(),
                sp.GetRequiredService<IPipelineAiRunner>(),
                sp.GetRequiredService<PipelineSecretStore>()));
            AskEndpoints.AddServices(builder.Services);
            LearnEndpoints.AddServices(builder.Services);
            GuardEndpoints.AddServices(builder.Services);
            builder.Services.AddSingleton<AppActivity>();
            builder.Services.AddHostedService<PipelineSchedulerService>();
            builder.Services.AddSingleton<WindowsPipelineTasks>();
            builder.Services.AddSingleton<IPipelineTaskCleaner>(sp => sp.GetRequiredService<WindowsPipelineTasks>());
            PortableExportEndpoints.AddServices(builder.Services);
            ChatEndpoints.AddChat(builder.Services, builder.Configuration, profilesDir);

            builder.Services.ConfigureHttpJsonOptions(json =>
            {
                json.SerializerOptions.PropertyNameCaseInsensitive = true;
                json.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            });

            var app = builder.Build();
            if (!string.IsNullOrEmpty(options?.DesktopAuthToken))
            {
                var expectedTokenBytes = Encoding.UTF8.GetBytes(options.DesktopAuthToken);
                app.Use(async (context, next) =>
                {
                    var path = context.Request.Path;
                    // Guard hook requests come from an external process and enforce their own X-Guard-Token.
                    if (!path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
                        || path.StartsWithSegments("/api/guard/check", StringComparison.OrdinalIgnoreCase))
                    {
                        await next();
                        return;
                    }

                    if (context.Request.Headers.TryGetValue("Origin", out var originValues))
                    {
                        var originRaw = originValues.ToString();
                        var expectedOrigin = $"{context.Request.Scheme}://{context.Request.Host}";
                        if (string.IsNullOrWhiteSpace(originRaw)
                            || !Uri.TryCreate(originRaw, UriKind.Absolute, out var originUri)
                            || !originUri.IsLoopback
                            || !string.Equals(originUri.GetLeftPart(UriPartial.Authority), expectedOrigin, StringComparison.OrdinalIgnoreCase))
                        {
                            context.Response.StatusCode = StatusCodes.Status403Forbidden;
                            await context.Response.WriteAsJsonAsync(new { error = "Forbidden origin." });
                            return;
                        }
                    }

                    var providedToken = context.Request.Headers[DesktopAuthTokenHeader].ToString();
                    var providedBytes = Encoding.UTF8.GetBytes(providedToken);
                    if (providedBytes.Length == 0 || !CryptographicOperations.FixedTimeEquals(providedBytes, expectedTokenBytes))
                    {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        await context.Response.WriteAsJsonAsync(new { error = "Missing or invalid desktop session token." });
                        return;
                    }

                    await next();
                });
            }

            // Attached here, not only by the pipeline service: a save may come before the first run.
            DefinitionVersionStore.Attach(
                app.Services.GetRequiredService<DecisionProfileStore>(),
                app.Services.GetRequiredService<PipelineStore>(),
                app.Services.GetRequiredService<PipelineRunStore>());

            MapEndpoints(app);
            return app;
        }

        public static string? GetListeningAddress(WebApplication app)
        {
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
            return addresses?.FirstOrDefault() ?? app.Urls.FirstOrDefault();
        }

        private static WebApplicationOptions BuildWebOptions(string[] args, DecisionWebAppOptions? options)
        {
            if (!string.IsNullOrWhiteSpace(options?.ContentRootPath) || !string.IsNullOrWhiteSpace(options?.WebRootPath))
            {
                return new WebApplicationOptions
                {
                    Args = args,
                    ContentRootPath = options?.ContentRootPath ?? AppContext.BaseDirectory,
                    WebRootPath = options?.WebRootPath ?? Path.Combine(AppContext.BaseDirectory, "wwwroot")
                };
            }

            var webRootCandidate = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
            var baseWebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            var useBaseWebRoot = !Directory.Exists(webRootCandidate) && Directory.Exists(baseWebRoot);
            return useBaseWebRoot
                ? new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory, WebRootPath = baseWebRoot }
                : new WebApplicationOptions { Args = args };

        }

        /// <summary>Keys of the saved pipelines at or below a pipelines folder (captured before the folder is deleted or renamed).</summary>
        private static List<string> PipelineKeysUnderFolder(PipelineStore store, string folderPath)
        {
            var folder = PipelineStore.ValidateAndNormalizeKey(folderPath);
            return store.ListAllPipelines()
                .Select(p => p.PipelineKey)
                .Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        private static long SafeDirSize(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return 0;
            long total = 0;
            try
            {
                foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    try { total += file.Length; } catch { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return total;
        }

        private static void TryRecord(
            ExecutionHistoryStore history,
            DecisionExecutionResult result,
            string contextKind,
            string contextText,
            string source,
            string? sourceName = null,
            string? profileName = null)
        {
            try
            {
                history.Record(result, contextKind, contextText, source, sourceName, profileName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // History is best-effort; never fail the decision because the log could not be written.
            }
        }

        private static byte[] BuildRunCsvBytes(PipelineRunResult run)
        {
            static string CsvEsc(object? v) => CsvCell.Escape(v);
            var cols = run.Columns.Where(c => !string.Equals(c, "content", StringComparison.OrdinalIgnoreCase) || run.Columns.Count == 1).ToList();
            var headers = new List<string> { "index", "source" };
            headers.AddRange(cols);
            headers.AddRange(run.QuestionColumns.Select(q => q.Name));
            headers.AddRange(["route", "routeLabel", "primaryProbability", "status", "latencyMs", "note"]);

            var sb = new System.Text.StringBuilder();
            sb.AppendLine(string.Join(",", headers.Select(CsvEsc)));
            foreach (var r in run.Records)
            {
                var vals = new List<string> { r.Index.ToString(System.Globalization.CultureInfo.InvariantCulture), CsvEsc(r.Source) };
                foreach (var c in cols)
                {
                    var pRec = new PipelineRecord { Fields = r.Fields, Source = r.Source, Index = r.Index, RecordId = r.RecordId };
                    vals.Add(CsvEsc(RecordTemplateRenderer.TryResolveValue(pRec, c, out var v) ? RecordTemplateRenderer.FormatValue(v) : string.Empty));
                }

                foreach (var q in run.QuestionColumns)
                {
                    var ans = r.Execution?.Answers.FirstOrDefault(a => string.Equals(a.Name, q.Name, StringComparison.OrdinalIgnoreCase));
                    var cell = ans?.Kind?.ToLowerInvariant() switch
                    {
                        "boolean" => ans.Probability.HasValue ? FormattableString.Invariant($"{Math.Round(ans.Probability.Value * 100, 1)}%") : string.Empty,
                        "choice" => ans.Value ?? string.Empty,
                        "score" => ans.Score.HasValue ? FormattableString.Invariant($"{ans.Level} ({ans.Score.Value:0.00})") : ans.Level ?? string.Empty,
                        _ => string.Empty
                    };
                    vals.Add(CsvEsc(cell));
                }

                vals.Add(CsvEsc(r.Execution?.Route));
                vals.Add(CsvEsc(r.Execution?.RouteLabel));
                vals.Add(r.Execution?.PrimaryProbability?.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
                vals.Add(CsvEsc(r.Status));
                vals.Add(r.Execution?.LatencyMs.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
                vals.Add(CsvEsc(r.Note ?? string.Empty));
                sb.AppendLine(string.Join(",", vals));
            }

            return new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetBytes(sb.ToString());
        }

        private static string? FindSiblingExecutable(string name)
        {
            var path = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? name + ".exe" : name);
            return File.Exists(path) ? path : null;
        }

        private static string FindMcpProjectDirectory(string profilesDir)
        {
            var candidates = new[]
            {
                Path.GetFullPath(Path.Combine(profilesDir, "..", "src", "Decision.Mcp")),
                Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "src", "Decision.Mcp")),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Decision.Mcp"))
            };
            return candidates.FirstOrDefault(Directory.Exists) ?? candidates[0];
        }

        internal static (string? Exe, string? Project) FindCli()
        {
            var project = new[]
            {
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Decision.Cli")),
                Path.GetFullPath(Path.Combine("src", "Decision.Cli"))
            }.FirstOrDefault(path => File.Exists(Path.Combine(path, "Decision.Cli.csproj")));
            return (FindSiblingExecutable("Decision.Cli"), project);
        }

        /// <summary>The MCP server entry that starts this installation with its current profiles folder.</summary>
        private static JsonObject BuildMcpServerEntry(DecisionProfileStore store) =>
            FindSiblingExecutable("Decision.Mcp") is { } exe
                ? McpRegistration.ServerEntry(exe, ["--profiles", store.RootDirectory])
                : McpRegistration.ServerEntry("dotnet", ["run", "--project", FindMcpProjectDirectory(store.RootDirectory), "--", "--profiles", store.RootDirectory]);

        private static object BuildMetaPayload(
            DecisionProfileStore store,
            PipelineStore pipelineStore,
            StorageLocationCoordinator coordinator)
        {
            var (cliExe, cliProject) = FindCli();
            var mcpSnippet = JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object> { [McpRegistration.ServerName] = BuildMcpServerEntry(store) }
            }, new JsonSerializerOptions { WriteIndented = true });

            var savedProfilesDir = coordinator.SettingsStore.GetProfilesDir();
            var isCustom = !string.IsNullOrWhiteSpace(savedProfilesDir)
                && !string.Equals(
                    store.RootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    coordinator.DefaultProfilesDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase);

            return new
            {
                platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
                profilesDir = store.RootDirectory,
                defaultProfilesDir = coordinator.DefaultProfilesDir,
                isCustomProfilesDir = isCustom,
                pipelinesDir = pipelineStore.RootDirectory,
                defaultMode = Environment.GetEnvironmentVariable("DECISION_MODE") ?? "mock",
                seedWarning = coordinator.SeedWarning,
                mcpSnippet,
                cliExe,
                cliProject,
                cliWorkingDirectory = Directory.GetCurrentDirectory(),
                cliCommand = cliExe is not null
                    ? (OperatingSystem.IsWindows() ? $"& {ScheduleTemplateBuilder.PsLiteral(cliExe)}" : ScheduleTemplateBuilder.ShLiteral(cliExe))
                    : (OperatingSystem.IsWindows()
                        ? $"dotnet run --project {ScheduleTemplateBuilder.PsLiteral(cliProject ?? @"src\Decision.Cli")} --"
                        : $"dotnet run --project {ScheduleTemplateBuilder.ShLiteral(cliProject ?? "src/Decision.Cli")} --")
            };
        }

        private static object BuildProviderSettingsPayload(UserSettingsStore settings)
        {
            static string? Source(string? saved, string envVar, bool needsReentry) =>
                !string.IsNullOrWhiteSpace(saved) ? "settings"
                : !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(envVar)) ? "env"
                : needsReentry ? "needs_reentry"
                : null;

            var s = settings.Load();
            var unreadable = settings.GetKeysNeedingReentry();
            var jevReentry = unreadable.Contains(UserSettingsStore.ProviderJev);
            var openAiReentry = unreadable.Contains(UserSettingsStore.ProviderOpenAi);
            var foundryReentry = unreadable.Contains(UserSettingsStore.ProviderFoundry);
            var foundryEnvEndpoint = Environment.GetEnvironmentVariable(OpenAiDecisionBackend.FoundryEndpointEnvVar);
            return new
            {
                provider = settings.GetDecisionProvider(),
                jevDefaultModel = settings.GetJevDefaultModel(),
                jevKeySource = Source(s.JevApiKey, JevDecisionBackend.ApiKeyEnvVar, jevReentry),
                jevKeyNeedsReentry = jevReentry,
                openAiDefaultModel = OpenAiDecisionBackend.NormalizeOpenAiModel(s.OpenAiDefaultModel),
                openAiBaseUrl = string.IsNullOrWhiteSpace(s.OpenAiBaseUrl) ? null : s.OpenAiBaseUrl.Trim(),
                openAiKeySource = Source(s.OpenAiApiKey, OpenAiDecisionBackend.OpenAiKeyEnvVar, openAiReentry),
                openAiKeyNeedsReentry = openAiReentry,
                foundryEndpoint = string.IsNullOrWhiteSpace(s.FoundryEndpoint) ? null : s.FoundryEndpoint.Trim(),
                foundryEndpointFromEnv = string.IsNullOrWhiteSpace(s.FoundryEndpoint) && !string.IsNullOrWhiteSpace(foundryEnvEndpoint) ? foundryEnvEndpoint.Trim() : null,
                foundryDefaultDeployment = string.IsNullOrWhiteSpace(s.FoundryDefaultDeployment) ? null : s.FoundryDefaultDeployment.Trim(),
                foundryKeySource = Source(s.FoundryApiKey, OpenAiDecisionBackend.FoundryKeyEnvVar, foundryReentry),
                foundryKeyNeedsReentry = foundryReentry,
                settingsFile = settings.FilePath
            };
        }

        /// <summary>Validates and applies a decision engine settings change. Returns an error message, or null on success.</summary>
        private static string? ApplyProviderSettings(DecisionProviderSettingsRequest req, UserSettingsStore store)
        {
            if (req.Provider is not null && !UserSettingsStore.IsKnownProvider(req.Provider))
            {
                return $"Unknown provider: {req.Provider}";
            }

            var jevModel = req.JevDefaultModel?.Trim();
            if (!string.IsNullOrEmpty(jevModel))
            {
                if (!JevDecisionBackend.IsJevModel(jevModel))
                {
                    return $"Jev model ids start with 'jev-': {jevModel}";
                }

                if (jevModel.Length > 64 || jevModel.Any(char.IsWhiteSpace))
                {
                    return $"Invalid Jev model id: {jevModel}";
                }
            }

            var openAiBaseUrl = req.OpenAiBaseUrl?.Trim();
            if (!string.IsNullOrEmpty(openAiBaseUrl))
            {
                if (!Uri.TryCreate(openAiBaseUrl, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http") || string.IsNullOrEmpty(u.Host))
                {
                    return $"OpenAI base URL must be an http(s) URL: {openAiBaseUrl}";
                }
                if (!OpenAiDecisionBackend.IsAllowedEndpointUri(u))
                {
                    return $"OpenAI base URL must use https:// for non-loopback hosts (set {OpenAiDecisionBackend.AllowInsecureHttpEnvVar}=1 to allow plaintext http://): {openAiBaseUrl}";
                }
            }

            var foundryEndpoint = req.FoundryEndpoint?.Trim();
            if (!string.IsNullOrEmpty(foundryEndpoint) && OpenAiDecisionBackend.NormalizeFoundryEndpoint(foundryEndpoint) is null)
            {
                var withScheme = foundryEndpoint.Contains("://", StringComparison.Ordinal) ? foundryEndpoint : "https://" + foundryEndpoint;
                if (Uri.TryCreate(withScheme, UriKind.Absolute, out var fu)
                    && string.Equals(fu.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(fu.Host)
                    && !fu.IsLoopback
                    && !OpenAiDecisionBackend.IsInsecureHttpAllowed())
                {
                    return $"Microsoft Foundry endpoint must use https:// for non-loopback hosts (set {OpenAiDecisionBackend.AllowInsecureHttpEnvVar}=1 to allow plaintext http://): {foundryEndpoint}";
                }
                return $"Invalid Microsoft Foundry endpoint: {foundryEndpoint}";
            }

            static string? Clean(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
            store.Update(s =>
            {
                if (req.Provider is not null) s.DecisionProvider = UserSettingsStore.NormalizeProvider(req.Provider);
                if (req.JevDefaultModel is not null) s.JevDefaultModel = Clean(jevModel);
                if (req.ClearJevApiKey == true) s.JevApiKey = null;
                else if (!string.IsNullOrWhiteSpace(req.JevApiKey)) s.JevApiKey = req.JevApiKey.Trim();

                if (req.OpenAiDefaultModel is not null) s.OpenAiDefaultModel = Clean(req.OpenAiDefaultModel) is { } om ? OpenAiDecisionBackend.NormalizeOpenAiModel(om) : null;
                if (req.OpenAiBaseUrl is not null) s.OpenAiBaseUrl = Clean(openAiBaseUrl);
                if (req.ClearOpenAiApiKey == true) s.OpenAiApiKey = null;
                else if (!string.IsNullOrWhiteSpace(req.OpenAiApiKey)) s.OpenAiApiKey = req.OpenAiApiKey.Trim();

                if (req.FoundryEndpoint is not null) s.FoundryEndpoint = Clean(foundryEndpoint);
                if (req.FoundryDefaultDeployment is not null) s.FoundryDefaultDeployment = Clean(req.FoundryDefaultDeployment) is { } fd ? OpenAiDecisionBackend.StripPrefix(fd) : null;
                if (req.ClearFoundryApiKey == true) s.FoundryApiKey = null;
                else if (!string.IsNullOrWhiteSpace(req.FoundryApiKey)) s.FoundryApiKey = req.FoundryApiKey.Trim();
            }, clearJev: req.ClearJevApiKey == true, clearOpenAi: req.ClearOpenAiApiKey == true, clearFoundry: req.ClearFoundryApiKey == true);
            return null;
        }

        // 50 MB of files as base64, plus the JSON around them.
        private const long DocumentsMaxBody = 72L * 1024 * 1024;

        private static async Task<IResult> ExtractDocumentAsync(HttpContext http, PipelineRunStore runs, IPipelineAiRunner ai, CancellationToken ct)
        {
            DocumentExtractRequest? request;
            try
            {
                request = await http.Request.ReadFromJsonAsync<DocumentExtractRequest>(ct);
            }
            catch (BadHttpRequestException bad)
            {
                return Results.Json(new { error = bad.Message, code = bad.StatusCode == 413 ? "tooLarge" : null }, statusCode: bad.StatusCode);
            }
            catch (JsonException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            if (request?.Data is null) return Results.BadRequest(new { error = "data is required." });
            var rawExt = Path.GetExtension(request.Name ?? string.Empty).ToLowerInvariant();
            var ext = rawExt.Length is > 1 and <= 10 && rawExt.Skip(1).All(char.IsAsciiLetterOrDigit) ? rawExt : ".bin";
            var temp = Path.Combine(Path.GetTempPath(), "decision-extract-" + Guid.NewGuid().ToString("N") + ext);
            try
            {
                await File.WriteAllBytesAsync(temp, request.Data, ct);
                var options = new DocumentReadOptions
                {
                    ImageMode = ImageReadModes.Parse(request.ImageReadMode),
                    AiEngine = request.ImageAiEngine,
                    AiModel = request.ImageAiModel,
                    MaxImagePages = request.MaxImagePages is > 0 ? Math.Clamp(request.MaxImagePages.Value, 1, 500) : 50,
                    CacheDirectory = DefinitionVersionStore.SiblingOfRuns(runs.RootDirectory, "ocr-cache"),
                    AiRunner = ai
                };
                var read = await DocumentText.ReadAsync(temp, options, ct);
                return Results.Ok(new DocumentExtractResponse
                {
                    Text = read.Text,
                    Pages = read.Pages,
                    OcrPages = read.OcrPages,
                    Truncated = read.Truncated,
                    FromCache = read.FromCache,
                    WarningCode = read.WarningCode,
                    Problem = read.Problem
                });
            }
            catch (BadHttpRequestException bad)
            {
                return Results.Json(new { error = bad.Message, code = bad.StatusCode == 413 ? "tooLarge" : null }, statusCode: bad.StatusCode);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
            }
        }

        internal static IResult PreviewFile(string path, int pageNumber, HttpContext http)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (AskEndpoints.ImageContentType(ext) is { } imageType)
            {
                return Results.File(File.ReadAllBytes(path), imageType);
            }

            if (ext is ".tif" or ".tiff")
            {
                using var bitmap = SkiaSharp.SKBitmap.Decode(File.ReadAllBytes(path));
                if (bitmap is null) return Results.NotFound(new { error = "Could not decode image." });
                using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 95);
                return data is null ? Results.NotFound(new { error = "Could not encode preview." }) : Results.File(data.ToArray(), "image/png");
            }

            if (ext == ".pdf")
            {
                var (png, total) = DocumentText.RenderPdfPagePreview(File.ReadAllBytes(path), pageNumber - 1);
                if (png is null) return Results.NotFound(new { error = "Page not found." });
                http.Response.Headers["X-Total-Pages"] = total.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.File(png, "image/png");
            }

            return Results.NotFound(new { error = "No preview for this file type." });
        }

        private static string? ResolveInside(string root, string relative)
        {
            var trimmed = relative.Trim();
            if (Path.IsPathRooted(trimmed)) return null;
            var normalized = trimmed.Replace('\\', '/');
            var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts.Any(p => p == "..")) return null;
            var full = Path.GetFullPath(Path.Combine(root, Path.Combine(parts.Where(p => p != ".").ToArray())));
            if (!IsStrictlyInside(root, full)) return null;
            if (ContainsLinkStrictlyInside(root, full)) return null;
            return full;
        }

        private static string? ResolvePipelineFile(PipelineInputConfig input, PipelineStore store, string source)
        {
            var normalized = source.Trim().Replace('\\', '/');
            foreach (var raw in input.FilePaths ?? [])
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var resolved = Path.GetFullPath(store.ResolveInputPath(raw));
                var resolvedNormalized = resolved.Replace('\\', '/');
                if (string.Equals(Path.GetFileName(resolved), normalized, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(raw.Replace('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(resolvedNormalized, normalized, StringComparison.OrdinalIgnoreCase)
                    || resolvedNormalized.EndsWith("/" + normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return resolved;
                }
            }

            return null;
        }

        private static readonly HashSet<string> BlockedOpenFileExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            // Windows executables, installers, scripts, and shortcuts
            ".exe", ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".ps1xml",
            ".vbs", ".vbe", ".vb", ".vba", ".js", ".jse", ".wsf", ".wsh", ".ws", ".sct",
            ".msi", ".msp", ".msu", ".com", ".scr", ".hta", ".pif", ".reg",
            ".lnk", ".url", ".jar", ".msc", ".cpl", ".scf", ".inf",
            ".application", ".appref-ms", ".gadget", ".chm",
            // Cross-platform scripts
            ".py", ".pyw", ".pyz", ".pyzw",
            // macOS scripts / installers / link files / configuration profiles
            ".command", ".tool", ".pkg", ".mpkg", ".scpt",
            ".webloc", ".inetloc", ".dmg", ".mobileconfig", ".jxa", ".osa",
            // Linux launchers, scripts, and executables
            ".desktop", ".sh", ".bash", ".zsh", ".fish", ".appimage", ".run", ".bin", ".deb", ".rpm"
        };

        private static readonly HashSet<string> BlockedOpenBundleExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".app", ".pkg", ".mpkg", ".action", ".workflow", ".scptd"
        };

        private static StringComparison PathComparison =>
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private static bool IsStrictlyInside(string root, string fullPath)
        {
            var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var target = Path.GetFullPath(fullPath);
            return target.Length > rootFull.Length
                && target.StartsWith(rootFull, PathComparison)
                && target[rootFull.Length] == Path.DirectorySeparatorChar;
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

        /// <summary>
        /// Checks every path segment strictly below <paramref name="root"/> up to and including <paramref name="fullPath"/>.
        /// Ancestors of <paramref name="root"/> (such as macOS /var -> /private/var) are intentionally not rejected.
        /// </summary>
        private static bool ContainsLinkStrictlyInside(string root, string fullPath)
        {
            var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var current = Path.GetFullPath(fullPath);
            while (current.Length > rootFull.Length
                && current.StartsWith(rootFull, PathComparison)
                && current[rootFull.Length] == Path.DirectorySeparatorChar)
            {
                if (IsSymlinkOrJunction(current)) return true;
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || parent.Equals(current, PathComparison)) break;
                current = parent;
            }
            return false;
        }

        private static void MapEndpoints(WebApplication app)
        {
            var staticFileOptions = new StaticFileOptions
            {
                OnPrepareResponse = ctx =>
                {
                    ctx.Context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
                    ctx.Context.Response.Headers.Pragma = "no-cache";
                }
            };
            app.UseDefaultFiles();
            // index.html and its scripts must always match after an update, so disable caching on both static files and fallback.
            app.UseStaticFiles(staticFileOptions);
            app.MapGet("/favicon.ico", () => Results.Redirect("/favicon.svg", permanent: true));

            var api = app.MapGroup("/api");
            api.MapPost("/windows-task", WindowsPipelineTasks.Handle);

            // Whether the Windows OCR engine can run here, and which languages it has.
            api.MapGet("/ocr/status", async (CancellationToken ct) =>
            {
                var status = await CompositeImageTextReader.Shared.GetStatusAsync(ct);
                return Results.Ok(new OcrStatusResponse
                {
                    Available = status.Available,
                    Languages = status.Languages,
                    HasJapanese = status.HasJapanese,
                    HasEnglish = status.HasEnglish,
                    Reason = status.Reason
                });
            });

            // Reads a file handed over as base64 (Word, PDF, Excel, image) with the same pipeline reading core.
            api.MapPost("/documents/extract", (HttpContext http, PipelineRunStore runs, IPipelineAiRunner ai, CancellationToken ct) =>
            {
                if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = DocumentsMaxBody;
                return ExtractDocumentAsync(http, runs, ai, ct);
            });

            api.MapGet("/meta", (DecisionProfileStore store, PipelineStore pipelineStore, StorageLocationCoordinator coordinator) =>
                Results.Ok(BuildMetaPayload(store, pipelineStore, coordinator)));

            // Preview shows the change to the project's .mcp.json; the other one writes exactly that change.
            api.MapPost("/mcp/register/preview", (McpRegisterRequest req, DecisionProfileStore store) =>
                Results.Ok(McpRegistration.Preview(req.Folder, BuildMcpServerEntry(store), req.Remove)));
            api.MapPost("/mcp/register", (McpRegisterRequest req, DecisionProfileStore store) =>
                Results.Ok(McpRegistration.Apply(req.Folder, BuildMcpServerEntry(store), req.Token, req.Remove)));

            api.MapPut("/settings/profiles-dir", (
                ProfilesDirUpdateRequest req,
                DecisionProfileStore store,
                PipelineStore pipelineStore,
                PipelineRunStore pipelineRunStore,
                ExecutionHistoryStore historyStore,
                ChatLogStore chatLogStore,
                StorageLocationCoordinator coordinator) =>
            {
                var prevProfilesDir = store.RootDirectory;
                var prevPipelinesDir = pipelineStore.RootDirectory;
                var prevPipelineRunsDir = pipelineRunStore.RootDirectory;
                var prevHistoryFile = historyStore.FilePath;
                var prevChatDir = chatLogStore.Directory;
                var switchedProfiles = false;
                var switchedPipelines = false;
                var switchedRuns = false;
                var switchedHistory = false;
                var switchedChat = false;

                try
                {
                    var resetToDefault = string.IsNullOrWhiteSpace(req.Path);
                    var targetDir = resetToDefault ? coordinator.DefaultProfilesDir : req.Path!.Trim();
                    var fullTarget = Path.GetFullPath(targetDir);

                    if (File.Exists(fullTarget))
                    {
                        return Results.BadRequest(new { error = $"Path points to an existing file: {fullTarget}" });
                    }

                    var targetPipelinesDir = coordinator.FollowPipelines ? PipelineStore.DefaultDirectoryFor(fullTarget) : null;
                    var targetRunsDir = coordinator.FollowPipelineRuns ? PipelineRunStore.DefaultDirectoryFor(fullTarget) : null;
                    var targetHistoryFile = coordinator.FollowHistory ? ExecutionHistoryStore.DefaultPathFor(fullTarget) : null;
                    var targetChatDir = coordinator.FollowChat ? ChatLogStore.DefaultDirectoryFor(fullTarget) : null;

                    if (targetPipelinesDir is not null && File.Exists(targetPipelinesDir))
                        return Results.BadRequest(new { error = $"Target pipelines path is an existing file: {targetPipelinesDir}" });
                    if (targetRunsDir is not null && File.Exists(targetRunsDir))
                        return Results.BadRequest(new { error = $"Target pipeline runs path is an existing file: {targetRunsDir}" });
                    if (targetHistoryFile is not null && Directory.Exists(targetHistoryFile))
                        return Results.BadRequest(new { error = $"Target history path is an existing directory: {targetHistoryFile}" });
                    if (targetChatDir is not null && File.Exists(targetChatDir))
                        return Results.BadRequest(new { error = $"Target chat directory is an existing file: {targetChatDir}" });

                    store.SetRootDirectory(fullTarget);
                    switchedProfiles = true;

                    if (targetPipelinesDir is not null)
                    {
                        pipelineStore.SetRootDirectory(targetPipelinesDir);
                        switchedPipelines = true;
                    }

                    if (targetRunsDir is not null)
                    {
                        pipelineRunStore.SetRootDirectory(targetRunsDir);
                        switchedRuns = true;
                    }

                    if (targetHistoryFile is not null)
                    {
                        historyStore.SetFilePath(targetHistoryFile);
                        switchedHistory = true;
                    }

                    if (targetChatDir is not null)
                    {
                        chatLogStore.SetDirectory(targetChatDir);
                        switchedChat = true;
                    }

                    var isSameAsDefault = string.Equals(
                        store.RootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        coordinator.DefaultProfilesDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase);
                    coordinator.SettingsStore.SetProfilesDir(resetToDefault || isSameAsDefault ? null : store.RootDirectory);

                    return Results.Ok(new
                    {
                        meta = BuildMetaPayload(store, pipelineStore, coordinator),
                        tree = store.GetTree()
                    });
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or JsonException or InvalidDataException)
                {
                    if (switchedChat) { try { chatLogStore.SetDirectory(prevChatDir); } catch { } }
                    if (switchedHistory) { try { historyStore.SetFilePath(prevHistoryFile); } catch { } }
                    if (switchedRuns) { try { pipelineRunStore.SetRootDirectory(prevPipelineRunsDir); } catch { } }
                    if (switchedPipelines) { try { pipelineStore.SetRootDirectory(prevPipelinesDir); } catch { } }
                    if (switchedProfiles) { try { store.SetRootDirectory(prevProfilesDir); } catch { } }
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            api.MapGet("/tree", (DecisionProfileStore store) => Results.Ok(store.GetTree()));

            ChatEndpoints.MapChatEndpoints(api);

            api.MapGet("/history", (string? profile, string? mode, string? source, string? q, int? limit, ExecutionHistoryStore history) =>
            {
                var entries = history.Query(new ExecutionHistoryQuery
                {
                    ProfileKey = profile,
                    Mode = mode,
                    Source = source,
                    Keyword = q,
                    Limit = limit ?? 500
                });
                return Results.Ok(new { total = history.Count(), filePath = history.FilePath, entries });
            });

            api.MapDelete("/history", (ExecutionHistoryStore history) =>
            {
                history.Clear();
                return Results.Ok(new { cleared = true });
            });

            api.MapGet("/storage/usage", (PipelineRunStore runStore, PipelineExecutionService pipelineService, ChatLogStore chatLogs, ChatService chatService) =>
            {
                var ocrDir = DefinitionVersionStore.SiblingOfRuns(runStore.RootDirectory, "ocr-cache");
                var ocr = new Decision.Core.Work.OcrCacheStore(ocrDir).GetUsage();
                var quick = pipelineService.GetQuickInputUsage();
                var chatBytes = SafeDirSize(chatLogs.Directory);
                var attachmentsBytes = SafeDirSize(chatService.AttachmentsDirectory);
                var askDir = DefinitionVersionStore.SiblingOfRuns(runStore.RootDirectory, "ask");
                var versionsDir = DefinitionVersionStore.SiblingOfRuns(runStore.RootDirectory, "versions");
                return Results.Ok(new
                {
                    ocrCache = new { entries = ocr.Entries, bytes = ocr.TotalBytes },
                    quickInput = new { folders = quick.Folders, protectedFolders = quick.ProtectedFolders, bytes = quick.TotalBytes },
                    chat = new { bytes = chatBytes, attachmentsBytes },
                    ask = new { bytes = SafeDirSize(askDir) },
                    versions = new { bytes = SafeDirSize(versionsDir) }
                });
            });

            api.MapPost("/storage/cleanup", (StorageCleanupRequest? req, PipelineRunStore runStore, PipelineExecutionService pipelineService) =>
            {
                var ocrDir = DefinitionVersionStore.SiblingOfRuns(runStore.RootDirectory, "ocr-cache");
                var ocrStore = new Decision.Core.Work.OcrCacheStore(ocrDir);
                var ocrMaxAge = req?.ClearOcrCache == true
                    ? TimeSpan.Zero
                    : req?.OcrMaxAgeDays is > 0 ? TimeSpan.FromDays(req.OcrMaxAgeDays.Value) : (TimeSpan?)null;
                var ocrResult = req?.ClearOcrCache == true
                    ? ocrStore.Prune(maxAge: TimeSpan.Zero, maxEntries: 0, maxTotalBytes: 0)
                    : ocrStore.Prune(maxAge: ocrMaxAge);

                var quickMaxAge = req?.QuickInputMaxAgeDays is > 0 ? TimeSpan.FromDays(req.QuickInputMaxAgeDays.Value) : (TimeSpan?)null;
                var quickResult = pipelineService.PruneQuickInput(maxAge: quickMaxAge);

                return Results.Ok(new
                {
                    ocrCache = new { removed = ocrResult.Removed, bytesFreed = ocrResult.BytesFreed },
                    quickInput = new { removed = quickResult.Removed, bytesFreed = quickResult.BytesFreed }
                });
            });

            // Decision engine: GitHub Copilot (default), TypeSafe Jev, OpenAI or Microsoft Foundry. API keys are never sent back.
            api.MapGet("/settings/decision-provider", (UserSettingsStore settings) =>
                Results.Ok(BuildProviderSettingsPayload(settings)));

            api.MapPut("/settings/decision-provider", (DecisionProviderSettingsRequest req, UserSettingsStore settings) =>
            {
                try
                {
                    var error = ApplyProviderSettings(req, settings);
                    return error is null
                        ? Results.Ok(BuildProviderSettingsPayload(settings))
                        : Results.BadRequest(new { error });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                {
                    return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
                }
            });

            api.MapPost("/providers/{provider}/check", async (string provider, RoutingDecisionBackend routing, CancellationToken ct) =>
            {
                if (!UserSettingsStore.IsKnownProvider(provider))
                {
                    return Results.BadRequest(new { error = $"Unknown provider: {provider}" });
                }
                return Results.Ok(await routing.CheckProviderAsync(provider.Trim().ToLowerInvariant(), ct));
            });

            api.MapGet("/models", async (string? mode, DecisionExecutionService service, CancellationToken ct) =>
            {
                try
                {
                    var models = await service.ListModelsAsync(mode ?? "live", ct);
                    return Results.Ok(models);
                }
                catch (DecisionBackendException ex)
                {
                    return Results.Json(new { errorKind = ex.ErrorKind, message = ex.Message, retryAfterMs = ex.RetryAfterMs }, statusCode: 502);
                }
            });

            api.MapPost("/folders", (FolderPathRequest req, DecisionProfileStore store) =>
            {
                try
                {
                    var created = store.CreateFolder(req.Path);
                    return Results.Ok(new { path = created, tree = store.GetTree() });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            api.MapPost("/folders/rename", (FolderRenameRequest req, DecisionProfileStore store) =>
            {
                try
                {
                    var target = store.RenameFolder(req.SourcePath, req.TargetPath);
                    return Results.Ok(new { path = target, tree = store.GetTree() });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            api.MapDelete("/folders", (string path, bool? recursive, DecisionProfileStore store) =>
            {
                try
                {
                    var deleted = store.DeleteFolder(path, recursive ?? false);
                    return deleted ? Results.Ok(new { deleted = true, tree = store.GetTree() }) : Results.NotFound(new { error = "Folder not found." });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            api.MapGet("/profiles/{*key}", (string key, DecisionProfileStore store) =>
            {
                var doc = store.GetProfile(Uri.UnescapeDataString(key));
                return doc is null ? Results.NotFound(new { error = $"Profile not found: {key}" }) : Results.Ok(doc);
            });

            api.MapPut("/profiles/{*key}", (string key, SaveProfileRequest req, DecisionProfileStore store) =>
            {
                try
                {
                    var saved = store.SaveProfile(Uri.UnescapeDataString(key), req.Profile, req.TestSuite);
                    return Results.Ok(new { document = saved, tree = store.GetTree() });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            api.MapPost("/profiles/duplicate", (ProfileTransferRequest req, DecisionProfileStore store) =>
            {
                try
                {
                    var duplicated = store.DuplicateProfile(req.SourceKey, req.TargetKey);
                    return Results.Ok(new { document = duplicated, tree = store.GetTree() });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            api.MapPost("/profiles/move", (ProfileTransferRequest req, DecisionProfileStore store) =>
            {
                try
                {
                    var moved = store.MoveProfile(req.SourceKey, req.TargetKey);
                    return Results.Ok(new { document = moved, tree = store.GetTree() });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            api.MapDelete("/profiles/{*key}", (string key, DecisionProfileStore store) =>
            {
                var deleted = store.DeleteProfile(Uri.UnescapeDataString(key));
                return deleted ? Results.Ok(new { deleted = true, tree = store.GetTree() }) : Results.NotFound(new { error = "Profile not found." });
            });

            api.MapPut("/tests/{*key}", (string key, DecisionTestSuite suite, DecisionProfileStore store) =>
            {
                try
                {
                    var saved = store.SaveTestSuite(Uri.UnescapeDataString(key), suite);
                    return Results.Ok(new { testSuite = saved, tree = store.GetTree() });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            api.MapPost("/execute/{*key}", async (string key, DecisionExecutionRequest req, DecisionExecutionService service, ExecutionHistoryStore history, CancellationToken ct) =>
            {
                try
                {
                    var result = await service.ExecuteProfileAsync(Uri.UnescapeDataString(key), req, ct);
                    TryRecord(history, result, req.ContextKind, req.ContextText, "api");
                    return Results.Ok(result);
                }
                catch (FileNotFoundException ex)
                {
                    return Results.NotFound(new { error = ex.Message });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            }).TracksActivity(ActivityKind.Decision);

            api.MapPost("/test-run/{*key}", async (string key, TestRunRequest? req, DecisionExecutionService service, CancellationToken ct) =>
            {
                try
                {
                    var result = await service.RunTestSuiteAsync(
                        Uri.UnescapeDataString(key),
                        req?.Mode ?? "mock",
                        req?.ThresholdOverride,
                        ct);
                    return Results.Ok(result);
                }
                catch (FileNotFoundException ex)
                {
                    return Results.NotFound(new { error = ex.Message });
                }
            }).TracksActivity(ActivityKind.Test);

            api.MapPost("/execute-draft", async (DraftExecuteRequest req, DecisionExecutionService service, ExecutionHistoryStore history, CancellationToken ct) =>
            {
                try
                {
                    if (req.Profile is null)
                    {
                        return Results.BadRequest(new { error = "Profile is required." });
                    }

                    var result = await service.ExecuteLoadedProfileAsync(
                        string.IsNullOrWhiteSpace(req.ProfileKey) ? req.Profile.Id : req.ProfileKey,
                        req.Profile,
                        new DecisionExecutionRequest
                        {
                            ContextKind = req.ContextKind ?? "text",
                            ContextText = req.ContextText ?? string.Empty,
                            Mode = req.Mode ?? "mock",
                            ThresholdOverride = req.ThresholdOverride,
                            MockAnswers = req.MockAnswers
                        },
                        ct);
                    TryRecord(history, result, req.ContextKind ?? "text", req.ContextText ?? string.Empty,
                        req.Source ?? "playground", req.SourceName, req.Profile.Name);
                    return Results.Ok(result);
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            }).TracksActivity(ActivityKind.Decision);

            // Compare gates on the same answers. This endpoint never asks a backend or writes history.
            api.MapPost("/gate-preview", (GatePreviewRequest req) =>
            {
                var baseline = new DecisionProfile
                {
                    Routes = req.Profile.Routes,
                    PrimaryQuestion = req.Profile.PrimaryQuestion,
                    Questions = req.Profile.Questions,
                    Threshold = req.SavedThreshold,
                    WarnBand = req.SavedWarnBand
                };
                try
                {
                    var rows = req.Rows.Select(row =>
                    {
                        var before = RouteEvaluator.Evaluate(baseline, row.Answers, null, row.InputValues);
                        var after = RouteEvaluator.Evaluate(req.Profile, row.Answers, null, row.InputValues);
                        var test = row.Test is null ? null : DecisionExecutionService.EvaluateTestCase(row.Test,
                            new DecisionExecutionResult
                            {
                                Route = after.RouteId,
                                PrimaryProbability = after.PrimaryProbability,
                                Threshold = after.Threshold,
                                WarnThreshold = after.WarnThreshold
                            });
                        return new { savedRoute = before.RouteId, outcome = after, test?.Status, test?.Message };
                    }).ToArray();
                    return Results.Ok(rows);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            api.MapPost("/test-run-draft", async (DraftTestRunRequest req, DecisionExecutionService service, CancellationToken ct) =>
            {
                try
                {
                    if (req.Profile is null)
                    {
                        return Results.BadRequest(new { error = "Profile is required." });
                    }

                    var result = await service.RunTestSuiteForDraftAsync(
                        string.IsNullOrWhiteSpace(req.ProfileKey) ? req.Profile.Id : req.ProfileKey,
                        req.Profile,
                        req.TestSuite ?? new DecisionTestSuite { ProfileId = req.Profile.Id },
                        req.Mode ?? "mock",
                        req.ThresholdOverride,
                        ct);
                    return Results.Ok(result);
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            }).TracksActivity(ActivityKind.Test);

            api.MapPost("/execute-folder-draft", async (DraftFolderExecuteRequest req, DecisionExecutionService service, ExecutionHistoryStore history, CancellationToken ct) =>
            {
                try
                {
                    if (req.Profile is null)
                    {
                        return Results.BadRequest(new { error = "Profile is required." });
                    }

                    var result = await service.ExecuteFolderForDraftAsync(
                        string.IsNullOrWhiteSpace(req.ProfileKey) ? req.Profile.Id : req.ProfileKey,
                        req.Profile,
                        new FolderBatchRequest
                        {
                            FolderPath = req.FolderPath ?? string.Empty,
                            SearchPattern = string.IsNullOrWhiteSpace(req.SearchPattern) ? "*.txt;*.md;*.json;*.log;*.csv" : req.SearchPattern,
                            ExcludePattern = req.ExcludePattern,
                            IncludeSubdirectories = req.IncludeSubdirectories,
                            MinSizeBytes = req.MinSizeBytes,
                            MaxSizeBytes = req.MaxSizeBytes,
                            ModifiedWithinHours = req.ModifiedWithinHours,
                            ContentContains = req.ContentContains,
                            DryRun = req.DryRun,
                            MaxFiles = req.MaxFiles ?? 50,
                            MaxCharsPerFile = req.MaxCharsPerFile ?? 32000,
                            Mode = req.Mode ?? "mock",
                            ThresholdOverride = req.ThresholdOverride
                        },
                        ct);
                    foreach (var item in result.Items.Where(i => i.Execution is not null))
                    {
                        TryRecord(history, item.Execution!, item.ContextKind, item.ContextPreview, "folder-batch", item.RelativePath, req.Profile.Name);
                    }

                    return Results.Ok(result);
                }
                catch (DirectoryNotFoundException ex)
                {
                    return Results.NotFound(new { error = ex.Message });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            }).TracksActivity(ActivityKind.Batch);

            api.MapPost("/test-run-all", async (TestRunRequest? req, DecisionExecutionService service, CancellationToken ct) =>
            {
                var results = await service.RunAllTestSuitesAsync(req?.Mode ?? "mock", ct);
                return Results.Ok(results);
            }).TracksActivity(ActivityKind.Test);

            // Pipelines & Pipeline Runs
            PortableExportEndpoints.Map(api);

            api.MapGet("/pipelines", (PipelineStore store) => Results.Ok(store.ListAllPipelines()));

            api.MapPost("/pipelines/duplicate", (PipelineTransferRequest req, PipelineStore store) =>
            {
                try
                {
                    var duplicated = store.DuplicatePipeline(req.SourceKey, req.TargetKey);
                    return Results.Ok(new { document = duplicated, pipelines = store.ListAllPipelines() });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            api.MapPost("/pipelines/move", (PipelineTransferRequest req, PipelineStore store, PipelineSecretStore secretStore, IPipelineTaskCleaner cleaner, PipelineExecutionService pipelineService) =>
            {
                try
                {
                    var sourceKey = store.ResolvePipelineKey(req.SourceKey);
                    var moved = store.MovePipeline(req.SourceKey, req.TargetKey);
                    if (sourceKey is not null)
                    {
                        secretStore.MovePipeline(sourceKey, moved.PipelineKey);
                        pipelineService.NewOnly.Move(sourceKey, moved.PipelineKey);
                    }
                    // The old key's Windows task would otherwise keep running (and later hit a new pipeline saved at that key).
                    var cleanup = sourceKey is not null && !string.Equals(sourceKey, moved.PipelineKey, StringComparison.OrdinalIgnoreCase)
                        ? cleaner.RemoveForKeys([sourceKey])
                        : PipelineTaskCleanup.None;
                    return Results.Ok(new
                    {
                        document = moved, pipelines = store.ListAllPipelines(), folders = store.ListFolders(),
                        windowsTaskRemoved = cleanup.Removed > 0,
                        windowsTaskWarning = cleanup.Warnings.Count > 0 ? string.Join("; ", cleanup.Warnings) : null
                    });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            api.MapGet("/pipeline-folders", (PipelineStore store) => Results.Ok(store.ListFolders()));

            api.MapPost("/pipeline-folders", (FolderPathRequest req, PipelineStore store) =>
            {
                try
                {
                    var created = store.CreateFolder(req.Path);
                    return Results.Ok(new { path = created, folders = store.ListFolders() });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            api.MapPost("/pipeline-folders/rename", (FolderRenameRequest req, PipelineStore store, PipelineSecretStore secretStore, IPipelineTaskCleaner cleaner, PipelineExecutionService pipelineService) =>
            {
                try
                {
                    var oldFolder = PipelineStore.ValidateAndNormalizeKey(req.SourcePath);
                    var affected = PipelineKeysUnderFolder(store, req.SourcePath);
                    var target = store.RenameFolder(req.SourcePath, req.TargetPath);
                    secretStore.MoveFolder(oldFolder, target);
                    foreach (var key in affected) pipelineService.NewOnly.Move(key, target + key[oldFolder.Length..]);
                    var cleanup = cleaner.RemoveForKeys(affected);
                    return Results.Ok(new
                    {
                        path = target, folders = store.ListFolders(), pipelines = store.ListAllPipelines(),
                        windowsTaskRemoved = cleanup.Removed > 0,
                        windowsTaskWarning = cleanup.Warnings.Count > 0 ? string.Join("; ", cleanup.Warnings) : null
                    });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            api.MapDelete("/pipeline-folders", (string path, bool? recursive, PipelineStore store, PipelineSecretStore secretStore, IPipelineTaskCleaner cleaner, PipelineExecutionService pipelineService) =>
            {
                try
                {
                    var folder = PipelineStore.ValidateAndNormalizeKey(path);
                    var affected = PipelineKeysUnderFolder(store, path);
                    var deleted = store.DeleteFolder(path, recursive ?? false);
                    if (deleted) secretStore.DeleteFolder(folder);
                    if (deleted) foreach (var key in affected) pipelineService.NewOnly.Delete(key);
                    var cleanup = deleted ? cleaner.RemoveForKeys(affected) : PipelineTaskCleanup.None;
                    return deleted
                        ? Results.Ok(new
                        {
                            deleted = true, folders = store.ListFolders(), pipelines = store.ListAllPipelines(),
                            windowsTaskRemoved = cleanup.Removed > 0,
                            windowsTaskWarning = cleanup.Warnings.Count > 0 ? string.Join("; ", cleanup.Warnings) : null
                        })
                        : Results.NotFound(new { error = "Folder not found." });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            // The Use side shows how much a check would read before anything runs.
            api.MapPost("/pipelines/count-input", (PipelineInputConfig input, PipelineStore store, CancellationToken ct) =>
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(input.FolderPath)) input.FolderPath = store.ResolveInputPath(input.FolderPath);
                    var (exists, count) = PipelineExecutionService.CountInputFiles(input, ct);
                    return Results.Ok(new { exists, count, folder = input.FolderPath });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return Results.Ok(new { exists = false, count = 0 });
                }
            });

            // Preview of an image or a PDF page in a pipeline's input folder or a staged quick-input folder.
            api.MapGet("/pipelines/preview", (string? pipelineKey, string? source, string? quickFolder, int? page,
                PipelineStore store, PipelineRunStore runs, HttpContext http) =>
            {
                if (string.IsNullOrWhiteSpace(source)) return Results.BadRequest(new { error = "source is required." });
                var pageNumber = page ?? 1;
                if (pageNumber < 1) return Results.BadRequest(new { error = "page must be 1 or more." });
                var trimmedSource = source.Trim();
                if (Path.IsPathRooted(trimmedSource)
                    || trimmedSource.Replace('\\', '/').Split('/').Any(part => part == ".."))
                {
                    return Results.BadRequest(new { error = "source must be a relative path inside the input folder." });
                }
                try
                {
                    string allowedRoot;
                    if (!string.IsNullOrWhiteSpace(quickFolder))
                    {
                        var quickRoot = DefinitionVersionStore.SiblingOfRuns(runs.RootDirectory, "quick-input");
                        var fullQuick = Path.GetFullPath(quickFolder.Trim().Trim('"'));
                        if (!IsStrictlyInside(quickRoot, fullQuick) || ContainsLinkStrictlyInside(quickRoot, fullQuick))
                        {
                            return Results.BadRequest(new { error = "quickFolder is outside the staged quick-input folder." });
                        }

                        allowedRoot = fullQuick;
                    }
                    else if (!string.IsNullOrWhiteSpace(pipelineKey))
                    {
                        var doc = store.GetPipeline(pipelineKey);
                        if (doc is null) return Results.NotFound(new { error = $"Pipeline not found: {pipelineKey}" });
                        var input = doc.Pipeline.Input ?? new PipelineInputConfig();
                        var sourceType = (input.SourceType ?? "folder").Trim().ToLowerInvariant();
                        if (sourceType == "files")
                        {
                            var match = ResolvePipelineFile(input, store, source);
                            if (match is null) return Results.NotFound(new { error = "File not found in the pipeline input." });
                            var directory = Path.GetDirectoryName(Path.GetFullPath(match));
                            if (string.IsNullOrEmpty(directory)) return Results.BadRequest(new { error = "File has no folder." });
                            var matchedFull = Path.GetFullPath(match);
                            if (!IsStrictlyInside(directory, matchedFull))
                            {
                                return Results.BadRequest(new { error = "source escapes the input folder." });
                            }
                            if (IsSymlinkOrJunction(matchedFull))
                            {
                                return Results.BadRequest(new { error = "Cannot follow symbolic links in preview." });
                            }

                            return PreviewFile(matchedFull, pageNumber, http);
                        }

                        if (string.IsNullOrWhiteSpace(input.FolderPath))
                        {
                            return Results.BadRequest(new { error = "The pipeline has no input folder." });
                        }

                        allowedRoot = store.ResolveInputPath(input.FolderPath);
                    }
                    else
                    {
                        return Results.BadRequest(new { error = "pipelineKey or quickFolder is required." });
                    }

                    if (!Directory.Exists(allowedRoot)) return Results.NotFound(new { error = "Input folder not found." });
                    var target = ResolveInside(allowedRoot, source);
                    if (target is null) return Results.BadRequest(new { error = "source escapes the input folder." });
                    if (!File.Exists(target)) return Results.NotFound(new { error = "File not found." });
                    return PreviewFile(target, pageNumber, http);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            // Files dropped or text pasted on the Use side: read once, without touching the saved input.
            api.MapPost("/pipelines/quick-input", async (QuickInputRequest req, PipelineExecutionService pipelineService, CancellationToken ct) =>
            {
                try
                {
                    return Results.Ok(new { folderPath = await pipelineService.StageQuickInputAsync(req.Pipeline, req.Files, ct) });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            api.MapPost("/pipelines/preprocess",async (PipelinePreprocessRequest req, PipelineExecutionService pipelineService, CancellationToken ct) =>
            {
                try
                {
                    var result = req.NewOnly && !string.IsNullOrWhiteSpace(req.PipelineKey)
                        ? await pipelineService.PreviewNewOnlyAsync(req.Pipeline, req.PipelineKey, ct)
                        : await pipelineService.PreprocessAsync(req.Pipeline, req.InlineFiles, ct, req.Mode ?? "mock", req.PipelineKey, req.ProfileKey, req.Profile);
                    return Results.Ok(result);
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            }).TracksActivity(ActivityKind.Preprocess);

            api.MapPost("/pipelines/run", async (PipelineRunRequest req, PipelineExecutionService pipelineService, CancellationToken ct) =>
            {
                try
                {
                    var result = await pipelineService.ExecutePipelineAsync(req, ct);
                    return Results.Ok(result);
                }
                catch (FileNotFoundException ex)
                {
                    return Results.NotFound(new { error = ex.Message });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            }).TracksActivity(ActivityKind.Pipeline);

            // Same run as /pipelines/run, streamed as NDJSON: start, working, record (one per input), then done or error.
            api.MapPost("/pipelines/run-stream", async (PipelineRunRequest req, PipelineExecutionService pipelineService, HttpContext http, CancellationToken ct) =>
            {
                var jsonOptions = http.RequestServices
                    .GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
                    .Value.SerializerOptions;
                http.Response.ContentType = "application/x-ndjson; charset=utf-8";
                http.Response.Headers.CacheControl = "no-cache";
                using var writeGate = new SemaphoreSlim(1, 1);

                async Task Write(string type, object? data)
                {
                    var line = System.Text.Json.JsonSerializer.Serialize(new { type, data }, jsonOptions);
                    await writeGate.WaitAsync(ct);
                    try
                    {
                        await http.Response.WriteAsync(line + "\n", ct);
                        await http.Response.Body.FlushAsync(ct);
                    }
                    finally
                    {
                        writeGate.Release();
                    }
                }

                try
                {
                    var result = await pipelineService.ExecutePipelineAsync(req, ct, (type, data) => Write(type, data));
                    http.ReportActivity(AppActivity.ForPipeline(result));
                    await Write("done", result);
                }
                catch (OperationCanceledException)
                {
                    // The client stopped reading; nothing more to send.
                }
                catch (Exception ex)
                {
                    http.ReportActivity(new ActivityReport(ActivityKind.Pipeline, Failed: true));
                    await Write("error", new { error = ex.Message });
                }

                return Results.Empty;
            }).TracksActivity(ActivityKind.Pipeline);

            api.MapPost("/pipelines/rerun-records", async (PipelineRecordRerunRequest req, PipelineExecutionService pipelineService, CancellationToken ct) =>
            {
                try
                {
                    var records = await pipelineService.RerunRecordsAsync(req, ct);
                    return Results.Ok(new { records });
                }
                catch (FileNotFoundException ex)
                {
                    return Results.NotFound(new { error = ex.Message });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            }).TracksActivity(ActivityKind.Pipeline);

            // Agent work folder: where a (relative) path points, and existing folders to pick from.
            api.MapGet("/connectors", (PipelineExecutionService pipelineService) => Results.Ok(pipelineService.Connectors.List()));

            // The Excel settings form: workbooks to pick from, and what is inside the chosen one.
            api.MapGet("/connectors/excel/files", (PipelineExecutionService pipelineService) => Results.Ok(new { files = pipelineService.FindWorkbooks() }));
            api.MapGet("/connectors/excel/inspect", (string path, string? sheet, int? headerRow, PipelineExecutionService pipelineService) =>
            {
                try
                {
                    var (value, overview) = pipelineService.DescribeWorkbook(path, sheet, headerRow ?? 0);
                    return Results.Ok(new { value, overview.Sheets, overview.Sheet, overview.HeaderRow, overview.SuggestedHeaderRow, overview.Columns, overview.Rows });
                }
                catch (FileNotFoundException)
                {
                    return Results.Ok(new { missing = true });
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Xml.XmlException)
                {
                    return Results.Ok(new { error = ex.Message });
                }
            });

            api.MapGet("/pipelines/agent-work-folder", (string? path, string? picked, PipelineExecutionService pipelineService) =>
            {
                var value = string.IsNullOrWhiteSpace(picked) ? path : pipelineService.ToAgentWorkFolderValue(picked);
                var info = pipelineService.DescribeAgentWorkFolder(value);
                return Results.Ok(new { value, info.Root, info.Resolved, info.Exists, info.Folders });
            });

            api.MapPost("/pipelines/post-action", async (PipelinePostActionExecuteRequest req, PipelineExecutionService pipelineService, HttpContext http, CancellationToken ct) =>
            {
                try
                {
                    var (actionResult, updatedRecords, childActionResults) = await pipelineService.ExecutePostActionAsync(req, ct);
                    http.ReportActivity(new ActivityReport(
                        ActivityKind.PostAction,
                        actionResult.ActionId,
                        Failed: actionResult.Status == "error",
                        PendingApprovals: (childActionResults ?? []).Append(actionResult).Count(r => r.Status == "pending_approval")));
                    return Results.Ok(new { actionResult, records = updatedRecords, childActionResults });
                }
                catch (ReviewConflictException ex)
                {
                    return Results.Conflict(new { error = ex.Message });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            }).TracksActivity(ActivityKind.PostAction);

            api.MapPost("/pipelines/script-check", async (ScriptCheckRequest req, ScriptExecutionService scriptService, CancellationToken ct) =>
            {
                var res = await scriptService.CheckSyntaxAsync(req.Engine ?? "powershell", req.Script ?? string.Empty, 15, ct);
                return Results.Ok(res);
            });

            // Modules / packages a script uses: is each installed for its engine? (PowerShell module or Python package)
            api.MapPost("/pipelines/script-dependencies", async (ScriptDependencyCheckRequest req, ScriptDependencyService deps, CancellationToken ct) =>
                Results.Ok(await deps.CheckAsync(req.Engine, req.Script, req.Refresh ?? false, ct)));

            // Installs one missing module / package for the current user (Install-Module -Scope CurrentUser / pip install).
            api.MapPost("/pipelines/script-dependencies/install", async (ScriptDependencyInstallRequest req, ScriptDependencyService deps, CancellationToken ct) =>
                Results.Ok(await deps.InstallAsync(req.Engine, req.Name, 300, ct)));

            api.MapPost("/pipelines/script-test", async (ScriptTestRequest req, ScriptExecutionService scriptService, PipelineExecutionService pipelineService, PipelineStore pipelineStore, CancellationToken ct) =>
            {
                var engine = string.IsNullOrWhiteSpace(req.Engine) ? "powershell" : req.Engine;
                var script = req.Script ?? string.Empty;
                var syntax = await scriptService.CheckSyntaxAsync(engine, script, 15, ct);
                if (!syntax.Valid)
                {
                    return Results.Ok(new
                    {
                        success = false,
                        exitCode = -1,
                        durationMs = syntax.DurationMs,
                        syntaxErrors = syntax.Errors,
                        errorMessage = syntax.ErrorMessage ?? (syntax.Errors.Count > 0 ? $"Line {syntax.Errors[0].Line}: {syntax.Errors[0].Message}" : "Syntax error."),
                        logs = Array.Empty<string>(),
                        stdout = string.Empty,
                        recordsCount = 0,
                        sampleRecords = Array.Empty<object>()
                    });
                }

                var isPre = string.Equals(req.Kind, "preprocess", StringComparison.OrdinalIgnoreCase);
                var timeout = Math.Clamp(req.TimeoutSec ?? 30, 5, 120);
                var records = req.Records ?? [];
                var storedPipeline = !string.IsNullOrWhiteSpace(req.PipelineKey)
                    ? pipelineStore.GetPipeline(req.PipelineKey)
                    : null;
                var envDefs = req.Env ?? storedPipeline?.Pipeline.Env;
                var resolvedPipelineKey = storedPipeline?.PipelineKey ?? req.PipelineKey;
                var (envMap, secretValues) = pipelineService.ResolveScriptEnvironmentForTest(envDefs, resolvedPipelineKey);
                ScriptRunOutput runOut;
                if (isPre)
                {
                    runOut = await scriptService.RunPreprocessAsync(
                        engine,
                        script,
                        inputFolder: string.IsNullOrWhiteSpace(req.InputFolder) ? req.InputFolder : pipelineStore.ResolveInputPath(req.InputFolder),
                        inputFiles: req.InputFiles,
                        inputRecords: records,
                        timeoutSec: timeout,
                        cancellationToken: ct,
                        environmentVariables: envMap,
                        secretValues: secretValues);
                }
                else
                {
                    var payload = string.Equals(req.ExecutionMode, "per-item", StringComparison.OrdinalIgnoreCase)
                        ? records.Take(1).ToList()
                        : records;
                    runOut = await scriptService.RunPostActionAsync(
                        engine,
                        script,
                        payload,
                        timeoutSec: timeout,
                        cancellationToken: ct,
                        environmentVariables: envMap,
                        secretValues: secretValues);
                }

                return Results.Ok(new
                {
                    success = runOut.Success,
                    exitCode = runOut.ExitCode,
                    durationMs = runOut.DurationMs,
                    syntaxErrors = Array.Empty<ScriptSyntaxError>(),
                    errorMessage = runOut.ErrorMessage,
                    logs = runOut.Logs,
                    stdout = runOut.Stdout ?? string.Empty,
                    recordsCount = runOut.Records.Count,
                    sampleRecords = runOut.Records.Take(3).ToList()
                });
            });

            api.MapPost("/pipelines/export-xlsx", (PipelineXlsxExportRequest req) =>
            {
                var bytes = SimpleXlsxExporter.ExportPipelineRun(req.Run, req.VisibleColumns, req.Screen);
                var safeId = string.IsNullOrWhiteSpace(req.Run.PipelineKey) ? "pipeline-results" : req.Run.PipelineKey.Replace('/', '-');
                return Results.File(
                    bytes,
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    $"{safeId}.xlsx");
            });

            // Secret env var status / updates per pipeline. Secret values are NEVER returned by GET.
            api.MapGet("/pipelines/secrets/{*key}", (string key, PipelineSecretStore secretStore) =>
            {
                var normalized = PipelineSecretStore.NormalizePipelineKey(Uri.UnescapeDataString(key));
                var (usable, needsReentry) = secretStore.GetSecretStatus(normalized);
                var names = usable.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
                var unreadableNames = needsReentry.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
                return Results.Ok(new { pipelineKey = normalized, secretNames = names, unreadableSecretNames = unreadableNames });
            });

            api.MapPut("/pipelines/secrets/{*key}", (string key, PipelineSecretsUpdateRequest req, PipelineSecretStore secretStore) =>
            {
                try
                {
                    var normalized = PipelineSecretStore.NormalizePipelineKey(Uri.UnescapeDataString(key));
                    if (string.IsNullOrEmpty(normalized))
                    {
                        return Results.BadRequest(new { error = "Pipeline key is required." });
                    }
                    if (req.Updates is not null)
                    {
                        foreach (var varName in req.Updates.Keys)
                        {
                            if (!PipelineEnvHelper.IsValidName(varName) || PipelineEnvHelper.IsReservedName(varName))
                            {
                                return Results.BadRequest(new { error = $"Invalid or reserved environment variable name: {varName}" });
                            }
                        }
                    }
                    secretStore.ApplyUpdates(normalized, req.Updates, req.KeepSecretNames);
                    var (usable, needsReentry) = secretStore.GetSecretStatus(normalized);
                    var names = usable.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
                    var unreadableNames = needsReentry.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
                    return Results.Ok(new { pipelineKey = normalized, secretNames = names, unreadableSecretNames = unreadableNames });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            // What a pipeline with input.newOnly remembers. GET reads it, DELETE forgets it, POST accepts a changed way of judging.
            static IResult NewOnlyCall(Func<object> call)
            {
                try { return Results.Ok(call()); }
                catch (FileNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return Results.BadRequest(new { error = ex.Message }); }
            }
            api.MapGet("/pipelines/new-only/{*key}", (string key, PipelineExecutionService pipelineService) =>
                NewOnlyCall(() => pipelineService.NewOnlyStatus(Uri.UnescapeDataString(key))));
            api.MapDelete("/pipelines/new-only/{*key}", (string key, PipelineStore store, PipelineExecutionService pipelineService) => NewOnlyCall(() =>
            {
                var resolved = store.ResolvePipelineKey(Uri.UnescapeDataString(key)) ?? throw new FileNotFoundException($"Pipeline not found: {key}");
                pipelineService.NewOnly.Delete(resolved);
                return pipelineService.NewOnlyStatus(resolved);
            }));
            api.MapPost("/pipelines/new-only/{*key}", (string key, PipelineExecutionService pipelineService) => NewOnlyCall(() =>
            {
                pipelineService.AcceptNewOnlyRules(Uri.UnescapeDataString(key));
                return pipelineService.NewOnlyStatus(Uri.UnescapeDataString(key));
            }));

            // Generates a macOS launchd LaunchAgent plist (+ optional JSON bundle with launchctl/cron/POSIX commands).
            api.MapGet("/pipelines/schedule/launchd-plist/{*key}", (
                string key,
                int? intervalMinutes,
                string? mode,
                bool? allowAutoScripts,
                string? format,
                HttpContext http,
                PipelineStore store,
                DecisionProfileStore profileStore) =>
            {
                string normalizedKey;
                try
                {
                    normalizedKey = PipelineStore.ValidateAndNormalizeKey(Uri.UnescapeDataString(key));
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }

                var doc = store.GetPipeline(normalizedKey);
                if (doc is null || !string.Equals(doc.PipelineKey, normalizedKey, StringComparison.OrdinalIgnoreCase))
                {
                    return Results.NotFound(new { error = $"Pipeline not found: {normalizedKey}" });
                }

                var saved = doc.Pipeline.Schedule ?? new PipelineScheduleConfig();
                var interval = intervalMinutes ?? saved.IntervalMinutes;
                if (interval is < 1 or > 10080)
                {
                    return Results.BadRequest(new { error = "intervalMinutes must be an integer from 1 to 10080." });
                }

                var normMode = (mode ?? saved.Mode ?? "mock").Trim().ToLowerInvariant();
                if (normMode is not ("mock" or "live"))
                {
                    return Results.BadRequest(new { error = "mode must be mock or live." });
                }

                var scripts = allowAutoScripts ?? saved.AllowAutoScripts;
                var (cliExe, cliProject) = FindCli();
                if (cliExe is null && cliProject is null)
                {
                    return Results.BadRequest(new { error = "Decision.Cli is unavailable." });
                }

                var sched = new PipelineScheduleConfig
                {
                    Enabled = saved.Enabled,
                    IntervalMinutes = interval,
                    Mode = normMode,
                    AllowAutoScripts = scripts
                };
                var label = ScheduleTemplateBuilder.LaunchdLabel(normalizedKey);
                var fileName = ScheduleTemplateBuilder.LaunchdPlistFileName(normalizedKey);
                var plistPath = ScheduleTemplateBuilder.LaunchdPlistPath(normalizedKey);
                var workingDir = Directory.GetCurrentDirectory();
                var plist = ScheduleTemplateBuilder.BuildLaunchdPlist(
                    normalizedKey,
                    sched,
                    profileStore.RootDirectory,
                    store.RootDirectory,
                    workingDir,
                    cliExe,
                    cliProject);
                var launchctl = ScheduleTemplateBuilder.BuildLaunchctlInstructions(label, plistPath);
                var posixCommand = ScheduleTemplateBuilder.BuildPosixRunCommand(
                    normalizedKey,
                    normMode,
                    scripts,
                    exactKey: true,
                    profileStore.RootDirectory,
                    store.RootDirectory,
                    cliExe,
                    cliProject,
                    outputPath: ScheduleTemplateBuilder.BuildPosixDefaultOutputPath(normalizedKey));
                var posixScheduleCommand = ScheduleTemplateBuilder.BuildPosixRunCommand(
                    normalizedKey,
                    normMode,
                    scripts,
                    exactKey: true,
                    profileStore.RootDirectory,
                    store.RootDirectory,
                    cliExe,
                    cliProject);
                var cronLine = ScheduleTemplateBuilder.BuildCronLine(posixScheduleCommand, interval);

                if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
                {
                    return Results.Ok(new
                    {
                        pipelineKey = normalizedKey,
                        label,
                        fileName,
                        plistPath,
                        plist,
                        launchctl,
                        posixCommand,
                        cronLine
                    });
                }

                http.Response.Headers["X-Launchd-Label"] = label;
                return Results.File(new UTF8Encoding(false).GetBytes(plist), "application/xml; charset=utf-8", fileName);
            });

            api.MapGet("/pipelines/{*key}", (string key, PipelineStore store) =>
            {
                var doc = store.GetPipeline(Uri.UnescapeDataString(key));
                return doc is null ? Results.NotFound(new { error = $"Pipeline not found: {key}" }) : Results.Ok(doc);
            });

            api.MapPut("/pipelines/{*key}", (string key, PipelineDefinition pipeline, PipelineStore store, PipelineExecutionService pipelineService) =>
            {
                try
                {
                    var envErrors = PipelineEnvHelper.Validate(pipeline.Env);
                    if (envErrors.Count > 0)
                    {
                        return Results.BadRequest(new { error = string.Join(" ", envErrors) });
                    }
                    var saved = store.SavePipeline(Uri.UnescapeDataString(key), pipeline);
                    var warnings = pipelineService.ValidatePipeline(saved.Pipeline);
                    return Results.Ok(new { document = saved, warnings, pipelines = store.ListAllPipelines() });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            api.MapDelete("/pipelines/{*key}", (string key, PipelineStore store, PipelineSecretStore secretStore, IPipelineTaskCleaner cleaner, PipelineExecutionService pipelineService) =>
            {
                var idOrKey = Uri.UnescapeDataString(key);
                var resolved = store.ResolvePipelineKey(idOrKey);
                var deleted = store.DeletePipeline(idOrKey);
                if (!deleted) return Results.NotFound(new { error = "Pipeline not found." });
                if (resolved is not null) secretStore.DeletePipeline(resolved);
                if (resolved is not null) pipelineService.NewOnly.Delete(resolved);
                var cleanup = resolved is null ? PipelineTaskCleanup.None : cleaner.RemoveForKeys([resolved]);
                return Results.Ok(new
                {
                    deleted = true, pipelines = store.ListAllPipelines(),
                    windowsTaskRemoved = cleanup.Removed > 0,
                    windowsTaskWarning = cleanup.Warnings.Count > 0 ? string.Join("; ", cleanup.Warnings) : null
                });
            });

            api.MapGet("/pipeline-runs", (string? pipeline, int? limit, PipelineRunStore runStore) =>
                Results.Ok(runStore.ListSummaries(pipeline, limit ?? 50)));

            api.MapGet("/pipeline-runs/{runId}", (string runId, PipelineRunStore runStore) =>
            {
                var run = runStore.GetRun(runId);
                return run is null ? Results.NotFound(new { error = $"Pipeline run not found: {runId}" }) : Results.Ok(run);
            });

            api.MapGet("/pipeline-runs/{runId}/export", (string runId, string? format, PipelineRunStore runStore) =>
            {
                var run = runStore.GetRun(runId);
                if (run is null)
                {
                    return Results.NotFound(new { error = $"Pipeline run not found: {runId}" });
                }

                var fmt = (format ?? "xlsx").Trim().ToLowerInvariant();
                if (fmt == "json")
                {
                    var json = JsonSerializer.Serialize(run, new JsonSerializerOptions { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
                    return Results.File(System.Text.Encoding.UTF8.GetBytes(json), "application/json; charset=utf-8", $"{run.RunId}.json");
                }

                if (fmt == "csv")
                {
                    var csvBytes = BuildRunCsvBytes(run);
                    return Results.File(csvBytes, "text/csv; charset=utf-8", $"{run.RunId}.csv");
                }

                var xlsxBytes = SimpleXlsxExporter.ExportPipelineRun(run);
                return Results.File(xlsxBytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"{run.RunId}.xlsx");
            });

            api.MapDelete("/pipeline-runs/{runId}", (string runId, PipelineRunStore runStore) =>
            {
                var deleted = runStore.DeleteRun(runId);
                return deleted ? Results.Ok(new { deleted = true }) : Results.NotFound(new { error = "Pipeline run not found." });
            });

            ReviewEndpoints.Map(api);
            HomeEndpoints.Map(api);
            AskEndpoints.Map(api);
            LearnEndpoints.Map(api);
            GuardEndpoints.Map(api);

            api.MapPost("/local/open-path", (HttpContext http, OpenLocalPathRequest req, PipelineStore pipelineStore) =>
            {
                var remoteIp = http.Connection.RemoteIpAddress;
                if (remoteIp is not null && !System.Net.IPAddress.IsLoopback(remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp))
                {
                    return Results.Json(new { error = "Opening local paths is only allowed from localhost." }, statusCode: StatusCodes.Status403Forbidden);
                }

                var raw = req.Path?.Trim();
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return Results.BadRequest(new { error = "A path is required." });
                }

                string fullPath;
                try
                {
                    fullPath = pipelineStore.ResolveInputPath(raw);
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }

                var isFile = File.Exists(fullPath);
                var isDir = !isFile && Directory.Exists(fullPath);
                if (!isFile && !isDir)
                {
                    return Results.NotFound(new { error = $"Path not found: {fullPath}" });
                }

                var reveal = req.Reveal == true;
                var targetPath = fullPath;
                var targetIsFile = isFile;
                var targetIsDir = isDir;
                if (!reveal)
                {
                    if (IsSymlinkOrJunction(fullPath))
                    {
                        try
                        {
                            FileSystemInfo info = isFile ? new FileInfo(fullPath) : new DirectoryInfo(fullPath);
                            var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
                            if (resolved is null)
                            {
                                return Results.BadRequest(new { error = "Opening unresolved symbolic links is not allowed. Use folder reveal instead." });
                            }
                            targetPath = Path.GetFullPath(resolved.FullName);
                            targetIsFile = File.Exists(targetPath);
                            targetIsDir = !targetIsFile && Directory.Exists(targetPath);
                            if (!targetIsFile && !targetIsDir)
                            {
                                return Results.NotFound(new { error = $"Path not found: {fullPath}" });
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                        {
                            return Results.BadRequest(new { error = "Opening this symbolic link is not allowed. Use folder reveal instead." });
                        }
                    }

                    // Validate both the requested path and the resolved symlink target.
                    var candidates = string.Equals(targetPath, fullPath, PathComparison)
                        ? new[] { (Path: fullPath, IsFile: isFile, IsDir: isDir) }
                        : new[] { (Path: fullPath, IsFile: isFile, IsDir: isDir), (Path: targetPath, IsFile: targetIsFile, IsDir: targetIsDir) };

                    foreach (var candidate in candidates)
                    {
                        if (candidate.IsFile)
                        {
                            var ext = Path.GetExtension(candidate.Path.TrimEnd('.', ' ')).ToLowerInvariant();
                            if (BlockedOpenFileExtensions.Contains(ext))
                            {
                                return Results.BadRequest(new { error = $"Opening executable file type ({ext}) is not allowed. Use folder reveal instead." });
                            }
                            if (!OperatingSystem.IsWindows())
                            {
                                try
                                {
                                    var mode = File.GetUnixFileMode(candidate.Path);
                                    const UnixFileMode execBits = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
                                    if ((mode & execBits) != 0)
                                    {
                                        return Results.BadRequest(new { error = "Opening executable files is not allowed. Use folder reveal instead." });
                                    }
                                }
                                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                                {
                                    return Results.BadRequest(new { error = "Cannot verify file permissions. Use folder reveal instead." });
                                }
                            }
                        }
                        else if (candidate.IsDir)
                        {
                            var ext = Path.GetExtension(Path.TrimEndingDirectorySeparator(candidate.Path).TrimEnd('.', ' ')).ToLowerInvariant();
                            if (BlockedOpenBundleExtensions.Contains(ext))
                            {
                                return Results.BadRequest(new { error = $"Opening executable bundle type ({ext}) is not allowed. Use folder reveal instead." });
                            }
                        }
                    }
                }

                var openPath = reveal ? fullPath : targetPath;
                var openIsFile = reveal ? isFile : targetIsFile;
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        if (reveal)
                        {
                            var args = openIsFile ? $"/select,\"{openPath}\"" : $"\"{openPath}\"";
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", args)
                            {
                                UseShellExecute = true
                            });
                        }
                        else
                        {
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(openPath)
                            {
                                UseShellExecute = true
                            });
                        }
                    }
                    else if (OperatingSystem.IsMacOS())
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo("open") { UseShellExecute = false };
                        if (reveal && openIsFile) psi.ArgumentList.Add("-R");
                        psi.ArgumentList.Add(openPath);
                        System.Diagnostics.Process.Start(psi);
                    }
                    else
                    {
                        var target = reveal && openIsFile ? (Path.GetDirectoryName(openPath) ?? openPath) : openPath;
                        var psi = new System.Diagnostics.ProcessStartInfo("xdg-open") { UseShellExecute = false };
                        psi.ArgumentList.Add(target);
                        System.Diagnostics.Process.Start(psi);
                    }

                    return Results.Ok(new { opened = true, path = fullPath, reveal });
                }
                catch (Exception ex)
                {
                    return Results.Problem(title: "Failed to open path", detail: ex.Message, statusCode: 500);
                }
            });

            app.MapGet("/manual", (HttpContext http, DecisionProfileStore store, string? lang) =>
            {
                var useJapanese = string.IsNullOrWhiteSpace(lang)
                    ? http.Request.Headers.AcceptLanguage.ToString().TrimStart().StartsWith("ja", StringComparison.OrdinalIgnoreCase)
                    : lang.Trim().StartsWith("ja", StringComparison.OrdinalIgnoreCase);
                var fileNames = useJapanese
                    ? new[] { "index.html", "index.en.html" }
                    : new[] { "index.en.html", "index.html" };
                var directories = new[]
                {
                Path.GetFullPath(Path.Combine(store.RootDirectory, "..", "docs", "manual")),
                Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "docs", "manual")),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "docs", "manual")),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "manual"))
                };

                var path = fileNames
                    .SelectMany(file => directories.Select(dir => Path.Combine(dir, file)))
                    .FirstOrDefault(File.Exists);
                return path is not null
                    ? Results.File(path, "text/html; charset=utf-8")
                    : Results.NotFound(new { error = "Manual file (docs/manual/index.html or index.en.html) not found." });
            });

            app.MapGet("/images/{fileName}", (string fileName, DecisionProfileStore store) =>
            {
                if (string.IsNullOrWhiteSpace(fileName)
                    || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal)
                    || fileName.Contains("..", StringComparison.Ordinal))
                {
                    return Results.BadRequest(new { error = "Invalid image file name." });
                }

                var ext = Path.GetExtension(fileName).ToLowerInvariant();
                var contentType = ext switch
                {
                    ".png" => "image/png",
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".webp" => "image/webp",
                    ".gif" => "image/gif",
                    ".svg" => "image/svg+xml",
                    _ => null
                };
                if (contentType is null)
                {
                    return Results.NotFound();
                }

                var directories = new[]
                {
                    Path.GetFullPath(Path.Combine(store.RootDirectory, "..", "docs", "images")),
                    Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "docs", "images")),
                    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "docs", "images")),
                    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "images"))
                };
                var path = directories
                    .Select(dir => Path.Combine(dir, fileName))
                    .FirstOrDefault(File.Exists);
                return path is not null
                    ? Results.File(path, contentType)
                    : Results.NotFound();
            });

            app.MapFallbackToFile("index.html", staticFileOptions);
        }
    }
}

public sealed record QuickInputRequest(PipelineDefinition Pipeline, List<QuickInputFile> Files);
public sealed class OcrStatusResponse
{
    [JsonPropertyName("available")] public bool Available { get; init; }
    [JsonPropertyName("languages")] public IReadOnlyList<string> Languages { get; init; } = [];
    [JsonPropertyName("hasJapanese")] public bool HasJapanese { get; init; }
    [JsonPropertyName("hasEnglish")] public bool HasEnglish { get; init; }
    [JsonPropertyName("reason")][JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Reason { get; init; }
}

public sealed class DocumentExtractResponse
{
    [JsonPropertyName("text")] public string Text { get; init; } = string.Empty;
    [JsonPropertyName("pages")][JsonIgnore(Condition = JsonIgnoreCondition.Never)] public int? Pages { get; init; }
    [JsonPropertyName("ocrPages")] public int OcrPages { get; init; }
    [JsonPropertyName("truncated")] public bool Truncated { get; init; }
    [JsonPropertyName("fromCache")] public bool FromCache { get; init; }
    [JsonPropertyName("warningCode")][JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? WarningCode { get; init; }
    [JsonPropertyName("problem")][JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? Problem { get; init; }
}

public sealed record DocumentExtractRequest(
    string? Name,
    byte[]? Data,
    string? ImageReadMode = null,
    string? ImageAiEngine = null,
    string? ImageAiModel = null,
    int? MaxImagePages = null);
public sealed record McpRegisterRequest(string? Folder, string? Token = null, bool Remove = false);
public sealed record ScriptCheckRequest(string? Engine, string? Script);
public sealed record ScriptDependencyCheckRequest(string? Engine, string? Script, bool? Refresh);
public sealed record ScriptDependencyInstallRequest(string? Engine, string? Name);
public sealed record ScriptTestRequest(
    string? Kind,
    string? Engine,
    string? ExecutionMode,
    string? Script,
    List<Dictionary<string, object?>>? Records = null,
    string? InputFolder = null,
    List<string>? InputFiles = null,
    int? TimeoutSec = null,
    string? PipelineKey = null,
    List<PipelineEnvVarDef>? Env = null);
public sealed record PipelineSecretsUpdateRequest(
    Dictionary<string, string?>? Updates = null,
    List<string>? KeepSecretNames = null);
public sealed record ProfilesDirUpdateRequest(string? Path);
public sealed record OpenLocalPathRequest(string? Path, bool? Reveal = false);
public sealed record DecisionProviderSettingsRequest(
    string? Provider,
    string? JevDefaultModel = null,
    string? JevApiKey = null,
    bool? ClearJevApiKey = null,
    string? OpenAiDefaultModel = null,
    string? OpenAiBaseUrl = null,
    string? OpenAiApiKey = null,
    bool? ClearOpenAiApiKey = null,
    string? FoundryEndpoint = null,
    string? FoundryDefaultDeployment = null,
    string? FoundryApiKey = null,
    bool? ClearFoundryApiKey = null);
public sealed record FolderPathRequest(string Path);
public sealed record FolderRenameRequest(string SourcePath, string TargetPath);
public sealed record ProfileTransferRequest(string SourceKey, string TargetKey);
public sealed record PipelineTransferRequest(string SourceKey, string TargetKey);
public sealed record SaveProfileRequest(DecisionProfile Profile, DecisionTestSuite? TestSuite);
public sealed record TestRunRequest(string? Mode, double? ThresholdOverride);
public sealed record GatePreviewRequest(DecisionProfile Profile, double SavedThreshold, double SavedWarnBand, List<GatePreviewRow> Rows);
public sealed record GatePreviewRow(List<DecisionAnswerDto> Answers, DecisionTestCase? Test, Dictionary<string, System.Text.Json.JsonElement>? InputValues = null);
public sealed record DraftExecuteRequest(
    string? ProfileKey,
    DecisionProfile? Profile,
    string? ContextKind,
    string? ContextText,
    string? Mode,
    double? ThresholdOverride,
    List<DecisionAnswerDto>? MockAnswers,
    string? Source = null,
    string? SourceName = null);
public sealed record DraftTestRunRequest(
    string? ProfileKey,
    DecisionProfile? Profile,
    DecisionTestSuite? TestSuite,
    string? Mode,
    double? ThresholdOverride);
public sealed record DraftFolderExecuteRequest(
    string? ProfileKey,
    DecisionProfile? Profile,
    string? FolderPath,
    string? SearchPattern,
    string? ExcludePattern,
    bool IncludeSubdirectories,
    long? MinSizeBytes,
    long? MaxSizeBytes,
    double? ModifiedWithinHours,
    string? ContentContains,
    bool DryRun,
    int? MaxFiles,
    int? MaxCharsPerFile,
    string? Mode,
    double? ThresholdOverride);
public sealed record StorageCleanupRequest(
    bool? ClearOcrCache = null,
    int? OcrMaxAgeDays = null,
    int? QuickInputMaxAgeDays = null);

