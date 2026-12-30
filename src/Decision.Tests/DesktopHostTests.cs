using System.Diagnostics;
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

    public void Dispose() => Directory.Delete(_root, recursive: true);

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
            using var http = new HttpClient { BaseAddress = new Uri(listening.GetProperty("url").GetString()!) };
            Assert.Contains("<html", await http.GetStringAsync("/", timeout.Token));
            var meta = JsonDocument.Parse(await http.GetStringAsync("/api/meta", timeout.Token)).RootElement;
            Assert.EndsWith(Path.Combine("work", "profiles"), meta.GetProperty("profilesDir").GetString());

            await process.StandardInput.WriteLineAsync("not json");
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(
                new { id = 7, type = "readFiles", paths = new[] { Path.Combine(Work, "note.txt") } }));
            await process.StandardInput.WriteLineAsync("""{"id":8,"type":"nope"}""");
            await process.StandardInput.FlushAsync(timeout.Token);
            var files = await Next();
            Assert.Equal(7, files.GetProperty("id").GetInt32());
            Assert.Equal("メモ", files.GetProperty("result")[0].GetProperty("text").GetString());
            var error = await Next();
            Assert.Equal(8, error.GetProperty("id").GetInt32());
            Assert.Equal("Unknown request: nope", error.GetProperty("error").GetString());

            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            if (OperatingSystem.IsWindows()) Assert.Equal(0, process.ExitCode); // Elsewhere it ends its whole process group.
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
