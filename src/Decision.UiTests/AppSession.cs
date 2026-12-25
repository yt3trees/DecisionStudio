using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Decision.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Playwright;
using Xunit;

namespace Decision.UiTests;

/// <summary>
/// A Decision Studio server on a free port with its own copy of the sample data, and a fresh browser page on it.
/// Every page error, console error and failed request is collected so a test can assert that none happened.
/// </summary>
public sealed class AppSession : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly IBrowserContext _context;
    private readonly ConcurrentQueue<string> _problems = new();
    private readonly List<Regex> _allowedProblems = [];

    private AppSession(WebApplication app, IBrowserContext context, IPage page, string root, string baseUrl)
    {
        _app = app;
        _context = context;
        Page = page;
        Root = root;
        BaseUrl = baseUrl;
    }

    public IPage Page { get; }

    /// <summary>Temporary data root: profiles/, pipelines/, history/ and settings.json live here.</summary>
    public string Root { get; }

    public string ProfilesDir => Path.Combine(Root, "profiles");

    public string PipelinesDir => Path.Combine(Root, "pipelines");

    public string BaseUrl { get; }

    public IReadOnlyCollection<string> Problems => _problems.ToArray();

    public static async Task<AppSession> StartAsync(
        BrowserFixture fixture,
        string locale = "ja-JP",
        bool withSamples = true,
        int viewportWidth = 1440,
        int viewportHeight = 900,
        bool showTour = false,
        bool openOnUseSide = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "decision-ui-tests", Guid.NewGuid().ToString("N"));
        var profilesDir = Path.Combine(root, "profiles");
        var pipelinesDir = Path.Combine(root, "pipelines");
        Directory.CreateDirectory(profilesDir);
        Directory.CreateDirectory(pipelinesDir);
        if (withSamples)
        {
            CopyDirectory(Path.Combine(UiTestEnvironment.RepoRoot, "profiles", "Sample"), Path.Combine(profilesDir, "Sample"));
            CopyDirectory(Path.Combine(UiTestEnvironment.RepoRoot, "pipelines", "Sample"), Path.Combine(pipelinesDir, "Sample"));
            CopySamplesAndRepointPipelines(root, pipelinesDir);
        }

        var app = DecisionWebApp.Create(
            [
                "--HistoryFile=" + Path.Combine(root, "history", "history.jsonl"),
                "--ChatDir=" + Path.Combine(root, "history", "chat"),
                "--Logging:LogLevel:Default=Warning",
                "--Logging:LogLevel:Microsoft.Hosting.Lifetime=Warning"
            ],
            new DecisionWebAppOptions
            {
                ContentRootPath = Path.Combine(UiTestEnvironment.RepoRoot, "src", "Decision.Web"),
                WebRootPath = UiTestEnvironment.WebRoot,
                ProfilesDir = profilesDir,
                PipelinesDir = pipelinesDir,
                PipelineRunsDir = Path.Combine(root, "history", "pipeline-runs"),
                SettingsFilePath = Path.Combine(root, "settings.json"),
                Urls = ["http://127.0.0.1:0"]
            });
        await app.StartAsync();
        var baseUrl = DecisionWebApp.GetListeningAddress(app)
            ?? throw new InvalidOperationException("The test server has no listening address.");

        var context = await fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            Locale = locale,
            ViewportSize = new ViewportSize { Width = viewportWidth, Height = viewportHeight },
            AcceptDownloads = true
        });
        context.SetDefaultTimeout(10_000);
        if (!showTour)
        {
            await context.AddInitScriptAsync("try { localStorage.setItem('decision.tourSeen', 'done'); } catch {}");
        }

        if (!openOnUseSide)
        {
            // A saved pipeline opens on its Use side; most scenarios are about the editor.
            await context.AddInitScriptAsync("try { localStorage.getItem('ds.pipeFace') ?? localStorage.setItem('ds.pipeFace', '{\"*\":\"edit\"}'); } catch {}");
        }

        var page = await context.NewPageAsync();
        var session = new AppSession(app, context, page, root, baseUrl);
        await session.GuardAsync();
        session.Watch(page);
        return session;
    }

    /// <summary>
    /// Opens the app and waits until it has loaded the tree and a profile (or found none). Lands on the profile screen;
    /// pass "#/home" for the screen a user sees first.
    /// </summary>
    public async Task OpenAsync(string query = "")
    {
        var response = await Page.GotoAsync(BaseUrl + "/" + (query.Contains('#') ? query : query + "#/profile"));
        // Only the part after # changed: the browser stays on the loaded page, but callers expect a fresh one.
        if (response is null) await Page.ReloadAsync();
        await WaitForAppReadyAsync();
    }

    public async Task WaitForAppReadyAsync()
    {
        await Page.WaitForFunctionAsync(
            "() => typeof state !== 'undefined' && (state.doc || state.profileEmpty) && !document.querySelector('.loading-overlay:not(.hidden)')");
    }

    /// <summary>Lets a test accept a problem it provokes on purpose (matched against the recorded message).</summary>
    public void AllowProblem(string pattern) => _allowedProblems.Add(new Regex(pattern, RegexOptions.IgnoreCase));

    public async Task AssertNoProblemsAsync()
    {
        try
        {
            await Page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions { Timeout = 5_000 });
        }
        catch (TimeoutException)
        {
            // Long-lived requests (SSE) keep the network busy; check what was collected so far.
        }

        AssertNoProblems();
    }

    public void AssertNoProblems()
    {
        var unexpected = _problems.Where(p => !_allowedProblems.Any(r => r.IsMatch(p))).ToArray();
        Assert.True(unexpected.Length == 0, "Unexpected browser problems:\n" + string.Join("\n", unexpected));
    }

    /// <summary>Evaluates a JS expression in the page.</summary>
    public Task<T> EvalAsync<T>(string expression) => Page.EvaluateAsync<T>(expression);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _context.CloseAsync();
        }
        catch
        {
            // The browser may already be gone.
        }

        await _app.StopAsync();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch
        {
            // Files still locked by a script are left to the OS temp cleanup.
        }
    }

    /// <summary>
    /// Blocks anything that would leave the test sandbox: Live model calls, provider checks, AI chat,
    /// and requests that name a path in the real repository. A blocked request is recorded as a problem.
    /// </summary>
    private async Task GuardAsync()
    {
        var repoRootJson = JsonSerializer.Serialize(UiTestEnvironment.RepoRoot).Trim('"');
        await _context.RouteAsync("**/api/**", async route =>
        {
            var request = route.Request;
            var url = request.Url;
            var body = request.PostData ?? "";
            string? reason = null;
            if (Regex.IsMatch(url, "/api/providers/[^/]+/check")) reason = "provider check";
            else if (url.Contains("/api/chat/send", StringComparison.Ordinal)) reason = "AI chat send";
            else if (Regex.IsMatch(url, "/api/models\\?.*\\bmode=live", RegexOptions.IgnoreCase)) reason = "live model list";
            else if (Regex.IsMatch(body, "\"mode\"\\s*:\\s*\"live\"", RegexOptions.IgnoreCase)) reason = "live mode run";
            else if (body.Contains(repoRootJson, StringComparison.OrdinalIgnoreCase)
                     || body.Contains(UiTestEnvironment.RepoRoot, StringComparison.OrdinalIgnoreCase)) reason = "request names a path in the real repository";

            // The chat backend list probes local CLIs (claude, copilot); answer it here so tests do not depend on them.
            if (Regex.IsMatch(url, "/api/chat/(backends|models)(\\?|$)"))
            {
                await route.FulfillAsync(new() { Status = 200, ContentType = "application/json", Body = "[]" });
                return;
            }

            if (reason is null)
            {
                await route.ContinueAsync();
                return;
            }

            _problems.Enqueue($"blocked ({reason}): {request.Method} {url}");
            await route.AbortAsync();
        });
    }

    /// <summary>
    /// Sample pipelines point at absolute folders in the repository (samples/*/inbox). Copy those folders into
    /// the sandbox and point the copied pipelines there, so running them never writes into the repository.
    /// The stored paths name the main checkout, so match on the samples folder: tests also run in a worktree.
    /// </summary>
    private static void CopySamplesAndRepointPipelines(string root, string pipelinesDir)
    {
        var repoSamples = Path.Combine(UiTestEnvironment.RepoRoot, "samples");
        var sandboxSamples = Path.Combine(root, "samples");
        if (Directory.Exists(repoSamples))
        {
            foreach (var sample in Directory.EnumerateDirectories(repoSamples))
            {
                CopyDirectory(sample, Path.Combine(sandboxSamples, Path.GetFileName(sample)), skipDirectoryName: "output");
            }
        }

        foreach (var file in Directory.EnumerateFiles(pipelinesDir, "*.pipeline.json", SearchOption.AllDirectories))
        {
            var node = JsonNode.Parse(File.ReadAllText(file))!;
            if (node["input"]?["folderPath"]?.GetValue<string>() is { Length: > 0 } folder
                && Regex.Match(folder, @"[\\/]samples(?=[\\/])", RegexOptions.IgnoreCase | RegexOptions.RightToLeft) is { Success: true } samples)
            {
                node["input"]!["folderPath"] = sandboxSamples + folder[(samples.Index + samples.Length)..];
                File.WriteAllText(file, node.ToJsonString(new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }));
            }
        }
    }

    private void Watch(IPage page)
    {
        page.PageError += (_, error) => _problems.Enqueue("pageerror: " + error);
        page.Console += (_, message) =>
        {
            if (message.Type == "error")
            {
                _problems.Enqueue("console.error: " + message.Text);
            }
            else if (message.Text.StartsWith("[i18n]", StringComparison.Ordinal))
            {
                _problems.Enqueue("i18n: " + message.Text);
            }
        };
        page.Response += (_, response) =>
        {
            if (response.Status >= 400)
            {
                _problems.Enqueue($"http {response.Status}: {response.Request.Method} {response.Url}");
            }
        };
        page.RequestFailed += (_, request) =>
        {
            // Aborted requests are normal when the app cancels a superseded fetch.
            if (request.Failure is { } failure && !failure.Contains("ERR_ABORTED", StringComparison.Ordinal))
            {
                _problems.Enqueue($"requestfailed: {request.Method} {request.Url} ({failure})");
            }
        };
        page.Dialog += async (_, dialog) =>
        {
            _problems.Enqueue($"native dialog ({dialog.Type}): {dialog.Message}");
            await dialog.DismissAsync();
        };
    }

    private static void CopyDirectory(string source, string destination, string? skipDirectoryName = null)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            if (string.Equals(Path.GetFileName(dir), skipDirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)), skipDirectoryName);
        }
    }
}
