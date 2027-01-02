using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Decision.Web;

/// <summary>
/// Runs the web app as the child process of a native shell (the Mac app). Events go to stdout as lines that start with
/// <see cref="Prefix"/>; requests come in on stdin, one JSON object per line. When stdin closes, the shell is gone and so are we.
/// </summary>
internal static partial class DesktopHost
{
    public const string Flag = "--desktop-host";
    internal const string Prefix = "@decision ";
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(3);
    private static readonly Lock SendLock = new();
    private static StreamWriter? _protocolOut;

    public static async Task<int> RunAsync(string[] args)
    {
        // Keep stdout reserved for @decision protocol messages; send console logs elsewhere to stderr.
        _protocolOut = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        Console.SetOut(Console.Error);

        // Scripts started by a run share this group, so none of them outlives the app.
        var ownGroup = !OperatingSystem.IsWindows() && SetProcessGroup(0, 0) == 0;
        var (port, seed, rest) = ParseArgs(args);
        string? seedWarning = null;
        if (seed is not null)
        {
            try
            {
                SampleSeeder.Seed(seed, Directory.GetCurrentDirectory(), excludeWindowsOnlySamples: OperatingSystem.IsMacOS());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                seedWarning = ex.Message;
                Console.Error.WriteLine($"Samples not copied: {ex.Message}");
            }
        }

        var authToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var app = await StartAsync(rest, port, authToken, seedWarning);
        var activity = app.Services.GetRequiredService<AppActivity>();
        activity.RunningChanged += _ => Send(new { type = "running", count = activity.Running });
        activity.Completed += report =>
        {
            var (title, body) = ShellText.Notification(report);
            Send(new
            {
                type = "completed", title, body, scheduled = report.Scheduled, running = activity.Running,
                state = report.PendingApprovals > 0 ? "waiting" : report.Failed ? "error" : "done"
            });
        };
        Send(new
        {
            type = "listening",
            url = DecisionWebApp.GetListeningAddress(app)!.TrimEnd('/') + "/",
            token = authToken
        });

        // Reading a console pipe blocks, so it gets its own thread; stdin EOF cancels in-flight file reads.
        using var requestCts = new CancellationTokenSource();
        var stdin = Task.Factory.StartNew(() => ReadRequests(requestCts), TaskCreationOptions.LongRunning);
        await Task.WhenAny(stdin, app.WaitForShutdownAsync());
        requestCts.Cancel();

        try
        {
            using var timeout = new CancellationTokenSource(StopTimeout);
            await app.StopAsync(timeout.Token);
            await Task.WhenAny(app.DisposeAsync().AsTask(), Task.Delay(StopTimeout));
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or AggregateException)
        {
            // Shutting down; nothing more to do.
        }

        if (ownGroup)
        {
            // Ignore SIGTERM in this host so signalling the process group cleans up child scripts
            // without killing Decision.Web itself; let the host return exit code 0 cleanly.
            _ = Signal(SigTerm, SigIgn);
            _ = KillProcess(0, SigTerm);
        }
        try { _protocolOut?.Flush(); } catch { }
        try { Console.Error.Flush(); } catch { }
        return 0;
    }

    internal static (int Port, string? Seed, string[] AppArgs) ParseArgs(string[] args)
    {
        var port = 0;
        string? seed = null;
        var rest = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--port" && i + 1 < args.Length) _ = int.TryParse(args[++i], out port);
            else if (args[i] == "--seed" && i + 1 < args.Length) seed = args[++i];
            else rest.Add(args[i]);
        }

        return (port is > 1024 and < 65536 ? port : 0, seed, [.. rest]);
    }

    /// <summary>The last port keeps the page origin, and so its localStorage. Any free port will do when it is taken.</summary>
    private static async Task<WebApplication> StartAsync(string[] args, int port, string authToken, string? seedWarning)
    {
        var baseDir = AppContext.BaseDirectory;
        while (true)
        {
            var app = DecisionWebApp.Create(args, new DecisionWebAppOptions
            {
                ContentRootPath = baseDir,
                WebRootPath = Path.Combine(baseDir, "wwwroot"),
                Urls = [$"http://127.0.0.1:{port}"],
                DesktopAuthToken = authToken,
                SeedWarning = seedWarning
            });
            try
            {
                await app.StartAsync();
                return app;
            }
            catch (Exception ex) when (port != 0 && ex is IOException or SocketException)
            {
                await app.DisposeAsync();
                port = 0;
            }
        }
    }

    private static void ReadRequests(CancellationTokenSource requestCts)
    {
        var token = requestCts.Token;
        try
        {
            using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            while (reader.ReadLine() is { } line)
            {
                var lineCopy = line;
                _ = Task.Run(async () =>
                {
                    if (await HandleAsync(lineCopy, token).ConfigureAwait(false) is { } reply)
                    {
                        Send(reply);
                    }
                });
            }
        }
        finally
        {
            requestCts.Cancel();
        }
    }

    internal static object? Handle(string line) =>
        HandleAsync(line, CancellationToken.None).GetAwaiter().GetResult();

    internal static async Task<object?> HandleAsync(string line, CancellationToken cancellationToken)
    {
        JsonNode? request;
        try
        {
            request = JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }

        var id = (int?)request?["id"] ?? 0;
        try
        {
            return (string?)request?["type"] switch
            {
                "readFiles" => new
                {
                    type = "reply",
                    id,
                    result = await DesktopFiles.ReadAsync([.. request["paths"]!.AsArray().Select(p => (string)p!)], cancellationToken).ConfigureAwait(false)
                },
                var type => throw new InvalidOperationException($"Unknown request: {type}")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            return new { type = "reply", id, error = ex.Message };
        }
    }

    // Serialized with \u escapes, so the line is plain ASCII whatever the console encoding is.
    private static void Send(object message)
    {
        var line = Prefix + JsonSerializer.Serialize(message);
        lock (SendLock)
        {
            (_protocolOut ?? Console.Out).WriteLine(line);
        }
    }

    private const int SigTerm = 15;
    private static readonly nint SigIgn = 1;

    [LibraryImport("libc", EntryPoint = "setpgid")]
    private static partial int SetProcessGroup(int pid, int group);

    [LibraryImport("libc", EntryPoint = "kill")]
    private static partial int KillProcess(int pid, int signal);

    [LibraryImport("libc", EntryPoint = "signal")]
    private static partial nint Signal(int sig, nint handler);
}

/// <summary>
/// Copies the samples out of the read-only app bundle into the user's folder. A later version refreshes the ones the user
/// has not edited; deleted ones stay deleted.
/// </summary>
internal static class SampleSeeder
{
    private static readonly string[] Folders = ["profiles", "pipelines", "samples"];

    /// <summary>
    /// Bundled sample definitions that rely on Windows-only technologies (such as Excel COM automation)
    /// and are skipped when seeding non-Windows workspaces.
    /// </summary>
    internal static readonly HashSet<string> WindowsOnlySamples = new(StringComparer.OrdinalIgnoreCase)
    {
        "pipelines/Sample/excel/excel-to-excel-com.pipeline.json"
    };

    internal static string StatePath(string root) => Path.Combine(root, "history", "mac-samples.json");

    public static int Seed(string source, string root, bool excludeWindowsOnlySamples = false)
    {
        var state = StatePath(root);
        // Relative path -> hash of the content we wrote.
        var given = File.Exists(state)
            ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(state)) ?? []
            : [];
        var changed = 0;
        foreach (var file in Folders.Select(f => Path.Combine(source, f)).Where(Directory.Exists)
                     .SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
                     .Where(f => !Decision.Core.Engine.MacMetadataFiles.IsMacMetadataFile(Path.GetFileName(f))))
        {
            var name = Path.GetRelativePath(source, file).Replace('\\', '/');
            if (excludeWindowsOnlySamples && WindowsOnlySamples.Contains(name))
            {
                continue;
            }
            var target = Path.Combine(root, name);
            var content = File.ReadAllBytes(file);
            var hash = Hash(content);
            given.TryGetValue(name, out var before);
            var write = File.Exists(target)
                ? before is not null && before != hash && Hash(File.ReadAllBytes(target)) == before
                : before is null;
            if (write)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, content);
                changed++;
            }

            // An edited file keeps the old hash, so it is never taken for an untouched one.
            if (write || before is null) given[name] = hash;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        File.WriteAllText(state, JsonSerializer.Serialize(given));
        return changed;
    }

    private static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));
}
