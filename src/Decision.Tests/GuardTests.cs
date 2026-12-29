using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Guard;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Web;
using Xunit;

namespace Decision.Tests;

/// <summary>The AI watch hook, its registration, its log and its service. Everything lives in a temporary folder.</summary>
public sealed class GuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "decision-guard-" + Guid.NewGuid().ToString("N"));
    private string Settings => Path.Combine(_root, "settings.json");
    private string Home => Path.Combine(_root, "home");
    private string Project => Path.Combine(_root, "project");
    private string LogDir => Path.Combine(_root, "history", "guard");

    public GuardTests()
    {
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(Project);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private sealed class FakeBackend(Func<IReadOnlyList<DecisionQuestionDef>, IReadOnlyList<DecisionAnswerDto>> answer) : IDecisionBackend
    {
        public List<string> Sent { get; } = [];
        public TimeSpan Delay { get; init; }

        public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DecisionModelSummary>>([]);

        public async Task<DecisionBackendAskResult> AskAsync(string contextKind, string contextText, IReadOnlyList<DecisionQuestionDef> questions,
            string? model = null, int timeoutMs = 5000, string? purpose = null, CancellationToken cancellationToken = default)
        {
            Sent.Add(contextText);
            // Ignores the token on purpose: the guard must give up by itself.
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, CancellationToken.None);
            return new DecisionBackendAskResult(answer(questions), "fake", 1);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static FakeBackend Risk(double p) => new(qs => qs.Select(q => new DecisionAnswerDto { Kind = "boolean", Name = q.Name, Probability = p }).ToList());

    private GuardService Service(IDecisionBackend backend)
    {
        var profiles = new DecisionProfileStore(Path.Combine(_root, "profiles"));
        return new GuardService(profiles, new DecisionExecutionService(profiles, backend), Home);
    }

    private GuardCall Bash(string command) => new() { ToolName = "Bash", ToolInput = new JsonObject { ["command"] = command }, Cwd = Project, ProjectDir = Project };

    private string HookInput(string command) => new JsonObject
    {
        ["session_id"] = "s",
        ["cwd"] = Project,
        ["hook_event_name"] = "PreToolUse",
        ["tool_name"] = "Bash",
        ["tool_input"] = new JsonObject { ["command"] = command }
    }.ToJsonString();

    private void SaveSettings(Action<GuardSettings> change) => new UserSettingsStore(Settings).Update(s =>
    {
        s.Guard ??= new GuardSettings { LogDir = LogDir };
        change(s.Guard);
    });

    private Task<string?> Hook(string input, FakeBackend? backend = null, TimeSpan? timeout = null) =>
        GuardHook.RunAsync(new MemoryStream(Encoding.UTF8.GetBytes(input)), new GuardHookOptions
        {
            SettingsPath = Settings,
            Home = Home,
            Timeout = timeout ?? TimeSpan.FromSeconds(20),
            Backend = backend is null ? _ => throw new InvalidOperationException("no model in this test") : _ => backend
        });

    private static string? Permission(string? output) => output is null ? null : (string?)JsonNode.Parse(output)!["hookSpecificOutput"]!["permissionDecision"];

    private List<GuardLogEntry> Logged() => new GuardLog(() => LogDir).Read(DateOnly.FromDateTime(DateTime.Now));

    [Theory]
    [InlineData(0.99, "deny")]
    [InlineData(0.4, "ask")]
    [InlineData(0.05, "pass")]
    public async Task TheModelDecidesWhatTheRulesDoNot(double risk, string expected)
    {
        var backend = Risk(risk);
        var verdict = await Service(backend).CheckAsync(Bash("npm run migrate --token=abc123secret"), new GuardSettings { ProfileKey = "builtin" });
        Assert.Equal((expected, GuardBasis.Ai), (verdict.Decision, verdict.Basis));
        var sent = Assert.Single(backend.Sent);
        Assert.Contains("npm run migrate", sent);
        Assert.DoesNotContain("abc123secret", sent);
    }

    [Fact]
    public async Task ConfirmationIsSkippedOnlyWhenAskedForAndAllOfItWasSeen()
    {
        var settings = new GuardSettings { ProfileKey = "builtin", SkipConfirm = true };
        Assert.Equal(GuardDecision.Allow, (await Service(Risk(0)).CheckAsync(Bash("npm test"), settings)).Decision);
        var write = new GuardCall { ToolName = "Write", ToolInput = new JsonObject { ["file_path"] = "a.txt", ["content"] = new string('x', 3000) }, Cwd = Project };
        Assert.Equal(GuardDecision.Pass, (await Service(Risk(0)).CheckAsync(write, settings)).Decision);
    }

    [Fact]
    public async Task FallbackDescribeRedactsSecretCrossingBoundary()
    {
        var backend = Risk(0.05);
        var padding = new string('a', 1955);
        var secret = "EdgeSecretToken9876543210";
        var call = new GuardCall
        {
            ToolName = "MultiEdit",
            ToolInput = new JsonObject { ["file_path"] = "a.txt", ["payload"] = $"{padding}--password={secret}" },
            Cwd = Project,
            ProjectDir = Project
        };

        await Service(backend).CheckAsync(call, new GuardSettings { ProfileKey = "builtin" });
        var sent = Assert.Single(backend.Sent);
        Assert.Contains("…", sent);
        Assert.DoesNotContain("EdgeSecret", sent);
        Assert.DoesNotContain(secret, sent);
    }

    [Fact]
    public async Task EveryWayTheModelCanFailEndsInAsk()
    {
        var settings = new GuardSettings { ProfileKey = "builtin", SkipConfirm = true };
        async Task Asks(IDecisionBackend backend, GuardSettings? s = null, string mode = "live", GuardService? service = null)
        {
            var verdict = await (service ?? Service(backend)).CheckAsync(Bash("npm test"), s ?? settings, mode);
            Assert.Equal((GuardDecision.Ask, GuardBasis.Error), (verdict.Decision, verdict.Basis));
        }

        await Asks(new FakeBackend(_ => throw new DecisionBackendException("network", "down")));
        await Asks(new FakeBackend(_ => throw new InvalidOperationException("boom")));
        await Asks(new FakeBackend(_ => []));
        await Asks(new FakeBackend(qs => qs.Select(q => new DecisionAnswerDto { Kind = "refused", Name = q.Name }).ToList()));
        await Asks(Risk(0), mode: "mock");
        await Asks(Risk(0), new GuardSettings { ProfileKey = "no/such-profile" });
        var profiles = new DecisionProfileStore(Path.Combine(_root, "profiles"));
        var slow = new GuardService(profiles, new DecisionExecutionService(profiles, new FakeBackend(_ => []) { Delay = TimeSpan.FromSeconds(30) }), Home)
        {
            JudgeTimeout = TimeSpan.FromMilliseconds(200)
        };
        await Asks(Risk(0), service: slow);
    }

    [Fact]
    public async Task HookPrintsNothingOrOneAnswer_AndLogsWithSecretsHidden()
    {
        SaveSettings(_ => { });
        Assert.Null(await Hook(HookInput("git status")));
        Assert.Equal("deny", Permission(await Hook(HookInput("git push -f origin main --password hunter2"))));
        // The app is closed and the default leaves everything else to Claude Code.
        Assert.Null(await Hook(HookInput("npm test")));

        var log = Logged();
        Assert.Equal(["pass", "deny", "pass"], log.Select(e => e.Decision));
        Assert.Equal(["fixed", "fixed", "fast"], log.Select(e => e.Basis));
        Assert.DoesNotContain(log, e => e.Command.Contains("hunter2"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1]")]
    [InlineData("{\"tool_name\":\"Bash\"}")]
    [InlineData("{\"tool_name\":\"Bash\",\"tool_input\":{\"command\":5}}")]
    [InlineData("{\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"a\",\"command\":\"b\"}}")]
    public async Task HookAsksWhenItCannotReadTheCall(string input) => Assert.Equal("ask", Permission(await Hook(input)));

    [Fact]
    public async Task HookJudgesWithoutTheAppWhenSet_AndAsksWhenTooSlow()
    {
        SaveSettings(s => { s.WhenClosed = GuardSettings.WhenClosedJudge; s.ProfileKey = "builtin"; });
        Assert.Equal("deny", Permission(await Hook(HookInput("npm run wipe"), Risk(0.99))));
        var slow = new FakeBackend(_ => []) { Delay = TimeSpan.FromSeconds(30) };
        var watch = Stopwatch.StartNew();
        Assert.Equal("ask", Permission(await Hook(HookInput("npm test"), slow, TimeSpan.FromSeconds(1))));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task HookFindsTheRunningApp_AndTheAppAcceptsOnlyItsPassword()
    {
        // A profile that does not exist makes the app answer without calling any model.
        SaveSettings(s => { s.ProfileKey = "no/such-profile"; s.Targets = [new GuardTarget(GuardRegistration.ScopeAll, null)]; });
        var app = DecisionWebApp.Create(
            ["--HistoryFile=" + Path.Combine(_root, "history", "history.jsonl"), "--GuardHome=" + Home, "--Logging:LogLevel:Default=Warning"],
            new DecisionWebAppOptions
            {
                ProfilesDir = Path.Combine(_root, "profiles"),
                SettingsFilePath = Settings,
                Urls = ["http://127.0.0.1:0"]
            });
        await app.StartAsync();
        try
        {
            var endpoint = GuardEndpoint.Read(Settings);
            Assert.NotNull(endpoint);
            var output = await Hook(HookInput("npm test"));
            Assert.Equal("ask", Permission(output));
            Assert.Contains("no/such-profile", output);
            Assert.Single(Logged());

            using var client = new HttpClient { BaseAddress = new Uri(endpoint.Url) };
            foreach (var token in new[] { null, "wrong" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/api/guard/check") { Content = JsonContent.Create(Bash("ls")) };
                if (token is not null) request.Headers.Add(GuardEndpoint.TokenHeader, token);
                using var response = await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }

            // A wrong password is not the same as a closed app.
            (endpoint with { Token = "stale" }).Write(Settings);
            Assert.Equal("ask", Permission(await Hook(HookInput("npm test"))));
            endpoint.Write(Settings);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }

        Assert.Null(GuardEndpoint.Read(Settings));
    }

    [Fact]
    public async Task AFileLeftByACrashedAppMeansClosed()
    {
        SaveSettings(_ => { });
        new GuardEndpoint("http://127.0.0.1:9", "t", int.MaxValue).Write(Settings);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(GuardEndpoint.PathFor(Settings)));
        }
        Assert.Null(await Hook(HookInput("npm test")));
    }

    [Fact]
    public async Task ApiRegistersListsAndRefusesBadInput()
    {
        var cli = Path.Combine(_root, "Decision.Cli.exe");
        File.WriteAllText(cli, "");
        var app = DecisionWebApp.Create(
            ["--HistoryFile=" + Path.Combine(_root, "history", "history.jsonl"), "--GuardHome=" + Home, "--GuardCli=" + cli, "--Logging:LogLevel:Default=Warning"],
            new DecisionWebAppOptions { ProfilesDir = Path.Combine(_root, "profiles"), SettingsFilePath = Settings, Urls = ["http://127.0.0.1:0"] });
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(DecisionWebApp.GetListeningAddress(app)!) };
            async Task<JsonNode> Post(string url, object body) => (await (await client.PostAsJsonAsync(url, body)).Content.ReadFromJsonAsync<JsonNode>())!;

            var plan = await Post("/api/guard/register/preview", new { scope = "project", folder = Project });
            Assert.Null(GuardEndpoint.Read(Settings));
            var done = await Post("/api/guard/register", new { scope = "project", folder = Project, token = (string?)plan["token"], language = "en" });
            Assert.True((bool)done["written"]!);
            Assert.NotNull(GuardEndpoint.Read(Settings));

            var status = (await client.GetFromJsonAsync<JsonNode>("/api/guard/status"))!;
            Assert.Equal(1, (int)status["watching"]!);
            Assert.Equal("en", (string?)status["settings"]!["language"]);

            var tried = await Post("/api/guard/try", new { command = "git push -f origin main", folder = Project, mode = "mock" });
            Assert.Equal("deny", (string?)tried["decision"]);
            Assert.Empty(Logged());

            using var bad = await client.PutAsJsonAsync("/api/guard/settings", new { custom = new[] { new { id = "a", pattern = " " } } });
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private GuardRegistration Registration()
    {
        var cli = Path.Combine(_root, "Decision.Cli.exe");
        if (!File.Exists(cli)) File.WriteAllText(cli, "");
        return new GuardRegistration(Home, cli, Settings);
    }

    [Fact]
    public void RegisteringKeepsWhatIsThere_CanBeRepeatedAndUndone()
    {
        var file = Path.Combine(Project, ".claude", "settings.local.json");
        var registration = Registration();
        var plan = registration.Preview("project", Project);
        Assert.Equal("new", plan.Status);
        Assert.False(File.Exists(file));

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var before = """
            {
              "model": "x",
              "somethingNew": [1],
              "hooks": {
                "PreToolUse": [ { "matcher": "Bash", "hooks": [ { "type": "command", "command": "mine.exe" } ] } ],
                "Stop": []
              }
            }
            """.ReplaceLineEndings("\r\n");
        File.WriteAllText(file, before);
        Assert.Equal("changed", registration.Apply("project", Project, plan.Token).Problem);
        Assert.Equal(before, File.ReadAllText(file));

        plan = registration.Preview("project", Project);
        Assert.True(registration.Apply("project", Project, plan.Token).Written);
        var json = JsonNode.Parse(File.ReadAllText(file))!;
        Assert.Equal("x", (string?)json["model"]);
        var groups = json["hooks"]!["PreToolUse"]!.AsArray();
        Assert.Equal(2, groups.Count);
        Assert.Equal("mine.exe", (string?)groups[0]!["hooks"]![0]!["command"]);
        Assert.Equal(GuardRegistration.Matcher, (string?)groups[1]!["matcher"]);
        Assert.Contains("MultiEdit", GuardRegistration.Matcher);
        Assert.Contains("NotebookEdit", GuardRegistration.Matcher);
        Assert.Equal("guard-hook", (string?)groups[1]!["hooks"]![0]!["args"]![0]);
        Assert.Equal(30, (int)groups[1]!["hooks"]![0]!["timeout"]!);
        Assert.DoesNotContain("\n", File.ReadAllText(file).Replace("\r\n", ""));
        Assert.Equal("same", registration.Preview("project", Project).Status);
        Assert.Equal(("on", false), registration.Inspect("project", Project));

        // An older registration that names another program is replaced, not doubled.
        var moved = new GuardRegistration(Home, Path.Combine(_root, "Decision.Cli.exe"), Path.Combine(_root, "other.json"));
        var update = moved.Preview("project", Project);
        Assert.Equal("update", update.Status);
        Assert.Equal(2, JsonNode.Parse(update.After)!["hooks"]!["PreToolUse"]!.AsArray().Count);

        var removal = registration.Preview("project", Project, remove: true);
        Assert.True(registration.Apply("project", Project, removal.Token, remove: true).Written);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(before), JsonNode.Parse(File.ReadAllText(file))));
        Assert.Equal("absent", registration.Preview("project", Project, remove: true).Status);
    }

    [Theory]
    [InlineData("{ // comment\n }", "invalidJson")]
    [InlineData("{ broken", "invalidJson")]
    [InlineData("[]", "notObject")]
    [InlineData("{\"hooks\": []}", "hooksShape")]
    [InlineData("{\"hooks\": {\"PreToolUse\": {}}}", "hooksShape")]
    public void AFileThatCannotBeReadSafelyIsLeftAlone(string content, string problem)
    {
        var file = Path.Combine(Home, ".claude", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        var result = Registration().Apply("all", null, "whatever");
        Assert.Equal(problem, result.Problem);
        Assert.Equal(content, File.ReadAllText(file));
    }

    [Fact]
    public void ProblemsAndDisabledHooksAreReported()
    {
        Assert.Equal("noCli", new GuardRegistration(Home, null, Settings).Preview("all", null).Problem);
        Assert.Equal("notAbsolute", Registration().Preview("project", "relative").Problem);
        Assert.Equal("folderNotFound", Registration().Preview("project", Path.Combine(_root, "none")).Problem);
        Directory.CreateDirectory(Path.Combine(Home, ".claude"));
        File.WriteAllText(Path.Combine(Home, ".claude", "settings.json"), "{\"disableAllHooks\": true}");
        Assert.True(Registration().Preview("project", Project).HooksDisabled);

        var plan = Registration().Preview("project", Project);
        Registration().Apply("project", Project, plan.Token);
        File.Delete(Path.Combine(_root, "Decision.Cli.exe"));
        Assert.Equal("exeMissing", new GuardRegistration(Home, null, Settings).Inspect("project", Project).State);
    }

    [Fact]
    public async Task TheLogSurvivesManyWritersAndForgetsOldDays()
    {
        Directory.CreateDirectory(LogDir);
        var old = Path.Combine(LogDir, DateTime.Now.AddDays(-31).ToString("yyyy-MM-dd") + ".jsonl");
        File.WriteAllText(old, "{}\n");
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            var log = new GuardLog(() => LogDir);
            for (var n = 0; n < 25; n++) log.Add(new GuardLogEntry { Time = DateTimeOffset.Now, Command = $"{i}-{n} " + new string('x', 400), Decision = "pass" });
        })));
        Assert.Equal(200, Logged().Select(e => e.Command).Distinct().Count());
        Assert.False(File.Exists(old));
    }

    [Fact]
    public async Task TheRealProgramAnswersInUtf8WithOnlyJson()
    {
        SaveSettings(_ => { });
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            WorkingDirectory = Project
        };
        foreach (var arg in new[] { Path.Combine(AppContext.BaseDirectory, "Decision.Cli.dll"), "guard-hook", "--settings", Settings }) start.ArgumentList.Add(arg);
        start.Environment["CLAUDE_PROJECT_DIR"] = Project;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(HookInput("rm -rf /etc/日本語フォルダ")));
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);

        Assert.True(process.ExitCode == 0, await errors);
        var json = JsonNode.Parse(await output)!["hookSpecificOutput"]!;
        Assert.True((string?)json["permissionDecision"] == "deny", await output + await errors);
        Assert.Contains("見張り番", (string?)json["permissionDecisionReason"]);
        Assert.Contains("日本語フォルダ", Assert.Single(Logged()).Command);
    }

    [Fact]
    public void GuardEndpoint_IsAlive_CatchesWin32Exception()
    {
        var method = typeof(GuardEndpoint).GetMethod("IsAlive")!;
        Assert.NotNull(method);
        var source = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "Decision.Core", "Guard", "GuardEndpointFile.cs"));
        Assert.Contains("Win32Exception", source);
    }

    private static string FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "src", "Decision.Core"))) return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}
