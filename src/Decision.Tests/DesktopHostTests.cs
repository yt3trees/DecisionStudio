using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Decision.Web;
using Xunit;

namespace Decision.Tests;

/// <summary>The child process mode the Mac app is built on.</summary>
public sealed class DesktopHostTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("desktop-host-").FullName;
    private string Source => Path.Combine(_root, "seed");
    private string Work => Path.Combine(_root, "work");

    public void Dispose()
    {
        // On Windows a just-killed child can still hold its working directory briefly.
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void Put(string root, string name, string text)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string Text(string name) => File.ReadAllText(Path.Combine(Work, name));

    [Fact]
    public void SeederRefreshesUntouchedSamplesAndRespectsTheUsersFiles()
    {
        const string same = "profiles/Sample/same.json", edited = "profiles/Sample/edited.json",
            deleted = "samples/deleted.txt", mine = "pipelines/mine.json", late = "samples/late.txt";
        foreach (var name in new[] { same, edited, deleted }) Put(Source, name, "v1");
        Put(Source, mine, "sample");
        Put(Work, mine, "my own");

        Assert.Equal(3, SampleSeeder.Seed(Source, Work));
        Assert.Equal("my own", Text(mine));
        Assert.Equal(0, SampleSeeder.Seed(Source, Work));

        Put(Work, edited, "v1 changed");
        File.Delete(Path.Combine(Work, deleted));
        foreach (var name in new[] { same, edited, deleted, mine, late }) Put(Source, name, "v2");
        for (var i = 0; i < 2; i++) SampleSeeder.Seed(Source, Work);

        Assert.Equal("v2", Text(same));
        Assert.Equal("v2", Text(late));
        Assert.Equal("v1 changed", Text(edited));
        Assert.Equal("my own", Text(mine));
        Assert.False(File.Exists(Path.Combine(Work, deleted)));
    }

    [Fact]
    public void SeederExcludesWindowsOnlyComSampleWhenRequested()
    {
        const string winCom = "pipelines/Sample/excel/excel-to-excel-com.pipeline.json";
        const string regular = "pipelines/Sample/regular.pipeline.json";
        Put(Source, winCom, "{}");
        Put(Source, regular, "{}");

        Assert.Equal(1, SampleSeeder.Seed(Source, Work, excludeWindowsOnlySamples: true));
        Assert.True(File.Exists(Path.Combine(Work, regular)));
        Assert.False(File.Exists(Path.Combine(Work, winCom)));

        Assert.Equal(1, SampleSeeder.Seed(Source, Work, excludeWindowsOnlySamples: false));
        Assert.True(File.Exists(Path.Combine(Work, winCom)));
    }

    [Fact]
    public void SeederSkipsMacMetadataFiles()
    {
        const string dsStore = "samples/.DS_Store";
        const string appleDouble = "profiles/Sample/._sample.json";
        const string iCloud = "pipelines/Sample/foo.icloud";
        const string regular = "samples/regular.txt";
        foreach (var name in new[] { dsStore, appleDouble, iCloud, regular }) Put(Source, name, "x");

        Assert.Equal(1, SampleSeeder.Seed(Source, Work));
        Assert.True(File.Exists(Path.Combine(Work, regular)));
        Assert.False(File.Exists(Path.Combine(Work, dsStore)));
        Assert.False(File.Exists(Path.Combine(Work, appleDouble)));
        Assert.False(File.Exists(Path.Combine(Work, iCloud)));
    }

    [Theory]
    [InlineData("--port 51234 --seed s --x 1", 51234, "s", "--x 1")]
    [InlineData("--port 0", 0, null, "")]
    [InlineData("--port 80", 0, null, "")]
    [InlineData("--port abc", 0, null, "")]
    public void ParsesItsOwnArguments(string line, int port, string? seed, string others)
    {
        var parsed = DesktopHost.ParseArgs(line.Split(' '));
        Assert.Equal(port, parsed.Port);
        Assert.Equal(seed, parsed.Seed);
        Assert.Equal(others, string.Join(' ', parsed.AppArgs));
    }

    [Fact]
    public async Task ServesThePageAnswersRequestsAndStopsWhenStdinCloses()
    {
        Put(Source, "profiles/Sample/a.json", "{}");
        Put(Work, "note.txt", "メモ");
        var start = new ProcessStartInfo("dotnet",
            [typeof(DecisionWebApp).Assembly.Location, DesktopHost.Flag, "--port", "0", "--seed", Source])
        {
            WorkingDirectory = Work,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            UseShellExecute = false
        };
        start.Environment["DECISION_SETTINGS_FILE"] = Path.Combine(_root, "settings.json");
        start.Environment.Remove("DECISION_PROFILES_DIR");
        using var process = Process.Start(start)!;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            async Task<JsonElement> Next()
            {
                while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                {
                    if (line.StartsWith(DesktopHost.Prefix, StringComparison.Ordinal))
                    {
                        return JsonDocument.Parse(line[DesktopHost.Prefix.Length..]).RootElement;
                    }
                }

                throw new InvalidOperationException("The host ended early.");
            }

            var listening = await Next();
            Assert.Equal("listening", listening.GetProperty("type").GetString());
            var token = listening.GetProperty("token").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));
            using var http = new HttpClient { BaseAddress = new Uri(listening.GetProperty("url").GetString()!) };
            Assert.Contains("<html", await http.GetStringAsync("/", timeout.Token));

            using var unauth = await http.GetAsync("/api/meta", timeout.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

            using var authReq = new HttpRequestMessage(HttpMethod.Get, "/api/meta");
            authReq.Headers.Add(DecisionWebApp.DesktopAuthTokenHeader, token);
            using var authRes = await http.SendAsync(authReq, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, authRes.StatusCode);
            var meta = JsonDocument.Parse(await authRes.Content.ReadAsStringAsync(timeout.Token)).RootElement;
            Assert.EndsWith(Path.Combine("work", "profiles"), meta.GetProperty("profilesDir").GetString());

            await process.StandardInput.WriteLineAsync("not json");
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(
                new { id = 7, type = "readFiles", paths = new[] { Path.Combine(Work, "note.txt") } }));
            await process.StandardInput.WriteLineAsync("""{"id":8,"type":"nope"}""");
            await process.StandardInput.FlushAsync(timeout.Token);

            // Requests are dispatched concurrently, so match replies by id rather than arrival order.
            var replies = new Dictionary<int, JsonElement>();
            for (var i = 0; i < 2; i++)
            {
                var reply = await Next();
                replies[reply.GetProperty("id").GetInt32()] = reply;
            }

            Assert.Equal("メモ", replies[7].GetProperty("result")[0].GetProperty("text").GetString());
            Assert.Equal("Unknown request: nope", replies[8].GetProperty("error").GetString());

            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task DesktopAuthTokenProtectsApiExceptGuardCheckAndChecksOrigin()
    {
        const string token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var profiles = Directory.CreateDirectory(Path.Combine(_root, "auth-profiles")).FullName;
        var app = DecisionWebApp.Create([], new DecisionWebAppOptions
        {
            ProfilesDir = profiles,
            SettingsFilePath = Path.Combine(_root, "auth-settings.json"),
            PipelineSecretsFilePath = Path.Combine(_root, "auth-secrets.json"),
            Urls = ["http://127.0.0.1:0"],
            DesktopAuthToken = token
        });
        await app.StartAsync();
        try
        {
            var baseUrl = DecisionWebApp.GetListeningAddress(app)!.TrimEnd('/');
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

            // Missing or wrong token on GET /api/meta -> 401
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/meta")).StatusCode);
            using (var wrong = new HttpRequestMessage(HttpMethod.Get, "/api/meta"))
            {
                wrong.Headers.Add(DecisionWebApp.DesktopAuthTokenHeader, "wrong-token");
                Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(wrong)).StatusCode);
            }

            // Missing or wrong token on state-changing endpoint -> 401
            using (var noTok = new HttpRequestMessage(HttpMethod.Post, "/api/local/open-path")
            {
                Content = JsonContent.Create(new { path = profiles })
            })
            {
                Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(noTok)).StatusCode);
            }

            // Wrong Origin -> 403 even with valid token
            using (var badOrigin = new HttpRequestMessage(HttpMethod.Get, "/api/meta"))
            {
                badOrigin.Headers.Add(DecisionWebApp.DesktopAuthTokenHeader, token);
                badOrigin.Headers.Add("Origin", "https://evil.example");
                Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(badOrigin)).StatusCode);
            }

            // Valid token + matching loopback Origin -> 200
            using (var ok = new HttpRequestMessage(HttpMethod.Get, "/api/meta"))
            {
                ok.Headers.Add(DecisionWebApp.DesktopAuthTokenHeader, token);
                ok.Headers.Add("Origin", baseUrl);
                Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(ok)).StatusCode);
            }

            // Valid token + matching loopback Origin + X-Decision-Studio header on /api/windows-task works
            using (var taskReq = new HttpRequestMessage(HttpMethod.Post, "/api/windows-task")
            {
                Content = JsonContent.Create(new { key = "sample", operation = "status" })
            })
            {
                taskReq.Headers.Add(DecisionWebApp.DesktopAuthTokenHeader, token);
                taskReq.Headers.Add("Origin", baseUrl);
                taskReq.Headers.Add("X-Decision-Studio", "schedule");
                var taskRes = await http.SendAsync(taskReq);
                Assert.Equal(HttpStatusCode.OK, taskRes.StatusCode);
            }

            // Valid token reaches /api/local/open-path validation (400 on empty path, not 401/403)
            using (var openReq = new HttpRequestMessage(HttpMethod.Post, "/api/local/open-path")
            {
                Content = JsonContent.Create(new { path = "" })
            })
            {
                openReq.Headers.Add(DecisionWebApp.DesktopAuthTokenHeader, token);
                Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(openReq)).StatusCode);
            }

            // /api/guard/check bypasses DesktopAuthToken and reaches its own X-Guard-Token check
            using (var guardRes = await http.PostAsJsonAsync("/api/guard/check", new { tool_name = "Bash", tool_input = new { command = "ls" } }))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, guardRes.StatusCode);
                var body = await guardRes.Content.ReadAsStringAsync();
                Assert.Contains("guard hook", body, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task WithoutDesktopAuthTokenApiDoesNotRequireHeader()
    {
        var profiles = Directory.CreateDirectory(Path.Combine(_root, "noauth-profiles")).FullName;
        var app = DecisionWebApp.Create([], new DecisionWebAppOptions
        {
            ProfilesDir = profiles,
            SettingsFilePath = Path.Combine(_root, "noauth-settings.json"),
            PipelineSecretsFilePath = Path.Combine(_root, "noauth-secrets.json"),
            Urls = ["http://127.0.0.1:0"]
        });
        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(DecisionWebApp.GetListeningAddress(app)!) };
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/meta")).StatusCode);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConsoleAndStderrNoiseDoNotCorruptProtocolLinesOnStdout()
    {
        Directory.CreateDirectory(Work);
        Directory.CreateDirectory(Source);
        // Making "history" a regular file causes SampleSeeder.Seed to hit IOException and log to Console.Error.
        File.WriteAllText(Path.Combine(Work, "history"), "not a directory");
        var start = new ProcessStartInfo("dotnet",
            [typeof(DecisionWebApp).Assembly.Location, DesktopHost.Flag, "--port", "0", "--seed", Source])
        {
            WorkingDirectory = Work,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            UseShellExecute = false
        };
        start.Environment["DECISION_SETTINGS_FILE"] = Path.Combine(_root, "noise-settings.json");
        start.Environment.Remove("DECISION_PROFILES_DIR");
        using var process = Process.Start(start)!;
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var sawListening = false;
            var stdoutLines = new List<string>();
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line.Length == 0) continue;
                stdoutLines.Add(line);
                Assert.StartsWith(DesktopHost.Prefix, line, StringComparison.Ordinal);
                using var doc = JsonDocument.Parse(line[DesktopHost.Prefix.Length..]);
                if (doc.RootElement.GetProperty("type").GetString() == "listening")
                {
                    sawListening = true;
                    break;
                }
            }

            Assert.True(sawListening, "Expected listening protocol event on stdout.");
            Assert.NotEmpty(stdoutLines);

            await process.StandardInput.WriteLineAsync("""{"id":1,"type":"nope"}""");
            await process.StandardInput.FlushAsync(timeout.Token);
            var replyLine = await process.StandardOutput.ReadLineAsync(timeout.Token);
            Assert.NotNull(replyLine);
            Assert.StartsWith(DesktopHost.Prefix, replyLine!, StringComparison.Ordinal);
            using (var replyDoc = JsonDocument.Parse(replyLine![DesktopHost.Prefix.Length..]))
            {
                Assert.Equal("reply", replyDoc.RootElement.GetProperty("type").GetString());
                Assert.Equal(1, replyDoc.RootElement.GetProperty("id").GetInt32());
                Assert.Equal("Unknown request: nope", replyDoc.RootElement.GetProperty("error").GetString());
            }

            process.StandardInput.Close();
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } trailing)
            {
                if (trailing.Length == 0) continue;
                Assert.StartsWith(DesktopHost.Prefix, trailing, StringComparison.Ordinal);
                using var _ = JsonDocument.Parse(trailing[DesktopHost.Prefix.Length..]);
            }

            await process.WaitForExitAsync(timeout.Token);
            var stderr = await stderrTask;
            Assert.Contains("Samples not copied:", stderr, StringComparison.Ordinal);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task FallsBackToAnotherFreePortWhenRequestedPortIsOccupied()
    {
        Directory.CreateDirectory(Work);
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var occupiedPort = ((IPEndPoint)blocker.LocalEndpoint).Port;

        var start = new ProcessStartInfo("dotnet",
            [typeof(DecisionWebApp).Assembly.Location, DesktopHost.Flag, "--port", occupiedPort.ToString()])
        {
            WorkingDirectory = Work,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            UseShellExecute = false
        };
        start.Environment["DECISION_SETTINGS_FILE"] = Path.Combine(_root, "port-settings.json");
        start.Environment.Remove("DECISION_PROFILES_DIR");
        using var process = Process.Start(start)!;
        // The bind failure logs a stack trace to stderr; an undrained pipe (4 KB on Windows) blocks the child.
        _ = process.StandardError.ReadToEndAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            JsonElement? listening = null;
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line.StartsWith(DesktopHost.Prefix, StringComparison.Ordinal))
                {
                    var msg = JsonDocument.Parse(line[DesktopHost.Prefix.Length..]).RootElement.Clone();
                    if (msg.GetProperty("type").GetString() == "listening")
                    {
                        listening = msg;
                        break;
                    }
                }
            }

            Assert.NotNull(listening);
            var urlText = listening!.Value.GetProperty("url").GetString();
            var token = listening.Value.GetProperty("token").GetString();
            Assert.False(string.IsNullOrWhiteSpace(urlText));
            Assert.False(string.IsNullOrWhiteSpace(token));
            var uri = new Uri(urlText!);
            Assert.True(uri.Port > 0 && uri.Port != occupiedPort, $"Expected fallback port different from {occupiedPort}, got {uri.Port}.");

            using var http = new HttpClient { BaseAddress = uri };
            Assert.Contains("<html", await http.GetStringAsync("/", timeout.Token));

            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task MetaEndpointExposesSeedWarningOnlyWhenPresent()
    {
        var profiles = Directory.CreateDirectory(Path.Combine(_root, "seedwarn-profiles")).FullName;
        var app = DecisionWebApp.Create([], new DecisionWebAppOptions
        {
            ProfilesDir = profiles,
            SettingsFilePath = Path.Combine(_root, "seedwarn-settings.json"),
            PipelineSecretsFilePath = Path.Combine(_root, "seedwarn-secrets.json"),
            Urls = ["http://127.0.0.1:0"],
            SeedWarning = "disk full"
        });
        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(DecisionWebApp.GetListeningAddress(app)!) };
            var meta = JsonDocument.Parse(await http.GetStringAsync("/api/meta")).RootElement;
            Assert.Equal("disk full", meta.GetProperty("seedWarning").GetString());
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
