using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Decision.Tests;

/// <summary>
/// The API runs scripts on this PC, so only the PC itself may call it. A web page that re-points its own domain at
/// 127.0.0.1 (DNS rebinding) reaches the server with a foreign Host header; such requests must be refused.
/// </summary>
public sealed class LocalOnlyHostTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "decision-host-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;

    public LocalOnlyHostTests()
    {
        var profiles = Path.Combine(_root, "profiles");
        Directory.CreateDirectory(profiles);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("ProfilesDir", profiles)
                .UseSetting("HistoryFile", Path.Combine(_root, "history.jsonl"))
                .UseSetting("SettingsFile", Path.Combine(_root, "settings.json")));
    }

    public void Dispose()
    {
        _factory.Dispose();
        try { Directory.Delete(_root, true); } catch { }
    }

    private async Task<HttpStatusCode> GetMetaAs(string host)
    {
        using var client = _factory.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/meta");
        req.Headers.Host = host;
        using var res = await client.SendAsync(req);
        return res.StatusCode;
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("localhost:5000")]
    [InlineData("LOCALHOST:5000")]
    [InlineData("127.0.0.1:49152")]
    [InlineData("[::1]:5000")]
    [InlineData("app.localhost:5000")]
    public async Task LocalHostNamesAreServed(string host)
    {
        Assert.Equal(HttpStatusCode.OK, await GetMetaAs(host));
    }

    [Theory]
    [InlineData("evil.example")]
    [InlineData("evil.example:5000")]
    [InlineData("localhost.evil.example")]
    [InlineData("192.168.1.10:5000")]
    public async Task ForeignHostNamesAreRefused(string host)
    {
        Assert.Equal(HttpStatusCode.BadRequest, await GetMetaAs(host));
    }

    private static string Body(string marker) => System.Text.Json.JsonSerializer.Serialize(new
    {
        kind = "post",
        engine = "powershell",
        executionMode = "batch",
        script = "Set-Content -Path '" + marker.Replace("'", "''") + "' -Value x"
    });

    private static HttpRequestMessage ScriptTest(string marker, string host) => new(HttpMethod.Post, "/api/pipelines/script-test")
    {
        Content = new StringContent(Body(marker), Encoding.UTF8, "application/json"),
        Headers = { Host = host }
    };

    [Fact]
    public async Task ScriptTestCannotBeTriggeredThroughAForeignHost()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var client = _factory.CreateClient();

        // Control: the very same request from this PC runs the script.
        var local = Path.Combine(_root, "local.txt");
        using (var ok = await client.SendAsync(ScriptTest(local, "localhost:5000")))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
        Assert.True(File.Exists(local), "control request did not run the script");

        var marker = Path.Combine(_root, "pwned.txt");
        using var res = await client.SendAsync(ScriptTest(marker, "evil.example:5000"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task SimpleCrossSitePostsWithoutJsonContentTypeAreNotBound()
    {
        // A cross-site <form> or fetch(no-cors) can only send text/plain or form bodies without a CORS preflight.
        var marker = Path.Combine(_root, "csrf.txt");
        using var client = _factory.CreateClient();
        using var res = await client.PostAsync("/api/pipelines/script-test", new StringContent(Body(marker), Encoding.UTF8, "text/plain"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, res.StatusCode);
        Assert.False(File.Exists(marker));
    }
}
