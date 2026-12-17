using System.Text.Json;
using System.Text.Json.Serialization;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Decision.Web
{
    public sealed class DecisionWebAppOptions
    {
        public string? ContentRootPath { get; init; }
        public string? WebRootPath { get; init; }
        public string? ProfilesDir { get; init; }
        public IReadOnlyList<string>? Urls { get; init; }
    }

    public static class DecisionWebApp
    {
        public static WebApplication Create(string[] args, DecisionWebAppOptions? options = null)
        {
            var builder = WebApplication.CreateBuilder(BuildWebOptions(args, options));
            if (options?.Urls is { Count: > 0 } urls)
            {
                builder.WebHost.UseUrls(urls.ToArray());
            }

            var profilesDir = ProfilesPathResolver.Resolve(options?.ProfilesDir ?? builder.Configuration["ProfilesDir"]);
            builder.Services.AddSingleton(_ => new DecisionProfileStore(profilesDir));
            builder.Services.AddSingleton<IDecisionBackend, CopilotDecisionBackend>();
            // Both constructor arguments implement IDecisionBackend. Resolve only the Live one.
            builder.Services.AddSingleton(sp => new DecisionExecutionService(
                sp.GetRequiredService<DecisionProfileStore>(), sp.GetRequiredService<IDecisionBackend>()));
            var historyFile = builder.Configuration["HistoryFile"];
            builder.Services.AddSingleton(_ => new ExecutionHistoryStore(
                string.IsNullOrWhiteSpace(historyFile) ? ExecutionHistoryStore.DefaultPathFor(profilesDir) : historyFile));

            builder.Services.ConfigureHttpJsonOptions(json =>
            {
                json.SerializerOptions.PropertyNameCaseInsensitive = true;
                json.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            });

            var app = builder.Build();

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

        private static string? FindSiblingExecutable(string name)
        {
            var path = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? name + ".exe" : name);
            return File.Exists(path) ? path : null;
        }

        private static void MapEndpoints(WebApplication app)
        {
            app.UseDefaultFiles();
            app.UseStaticFiles();
            app.MapGet("/favicon.ico", () => Results.Redirect("/favicon.svg", permanent: true));

            var api = app.MapGroup("/api");

            api.MapGet("/meta", (DecisionProfileStore store) =>
            {
                var mcpExe = FindSiblingExecutable("Decision.Mcp");
                var cliExe = FindSiblingExecutable("Decision.Cli");
                var mcpProject = Path.GetFullPath(Path.Combine(store.RootDirectory, "..", "src", "Decision.Mcp"));
                object mcpServer = mcpExe is not null
                    ? new { command = mcpExe, args = new[] { "--profiles", store.RootDirectory } }
                    : new { command = "dotnet", args = new[] { "run", "--project", mcpProject, "--", "--profiles", store.RootDirectory } };
                var mcpSnippet = JsonSerializer.Serialize(new
                {
                    mcpServers = new Dictionary<string, object> { ["decision-studio"] = mcpServer }
                }, new JsonSerializerOptions { WriteIndented = true });

                return Results.Ok(new
                {
                    profilesDir = store.RootDirectory,
                    defaultMode = Environment.GetEnvironmentVariable("DECISION_MODE") ?? "mock",
                    mcpSnippet,
                    cliCommand = cliExe is not null ? $"& \"{cliExe}\"" : @"dotnet run --project src\Decision.Cli --"
                });
            });

            api.MapGet("/tree", (DecisionProfileStore store) => Results.Ok(store.GetTree()));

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
            });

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
            });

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
            });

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
                        var before = RouteEvaluator.Evaluate(baseline, row.Answers);
                        var after = RouteEvaluator.Evaluate(req.Profile, row.Answers);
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
            });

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
            });

            api.MapPost("/test-run-all", async (TestRunRequest? req, DecisionExecutionService service, CancellationToken ct) =>
            {
                var results = await service.RunAllTestSuitesAsync(req?.Mode ?? "mock", ct);
                return Results.Ok(results);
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

            app.MapFallbackToFile("index.html");
        }
    }
}

public sealed record FolderPathRequest(string Path);
public sealed record FolderRenameRequest(string SourcePath, string TargetPath);
public sealed record ProfileTransferRequest(string SourceKey, string TargetKey);
public sealed record SaveProfileRequest(DecisionProfile Profile, DecisionTestSuite? TestSuite);
public sealed record TestRunRequest(string? Mode, double? ThresholdOverride);
public sealed record GatePreviewRequest(DecisionProfile Profile, double SavedThreshold, double SavedWarnBand, List<GatePreviewRow> Rows);
public sealed record GatePreviewRow(List<DecisionAnswerDto> Answers, DecisionTestCase? Test);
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

