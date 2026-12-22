using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Decision.Desktop;
using Xunit;

namespace Decision.Tests;

public sealed class UpdateClientTests : IDisposable
{
    private readonly RSA _key = RSA.Create(2048);
    private readonly string _cache = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private readonly byte[] _zip = [1, 2, 3];
    private readonly HttpClient _http;
    private readonly UpdateClient _client;
    private readonly Dictionary<string, byte[]> _assets = [];
    private readonly List<string> _requests = [];

    public UpdateClientTests()
    {
        _http = new HttpClient(new MockGitHub(_assets, _requests));
        _client = new UpdateClient(_http, new UpdateBuild("1.0.0", "stable", new string('a', 40), 10,
            _key.ExportSubjectPublicKeyInfoPem()), _cache);
    }

    private void Publish(string channel = "stable", long number = 11, string file = UpdateClient.Package)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = "1.1.0", channel, commit = new string('b', 40), buildNumber = number,
            sha256 = Convert.ToHexStringLower(SHA256.HashData(_zip)), file
        });
        _assets["update.json"] = json;
        _assets["update.json.sig"] = _key.SignData(json, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        _assets[UpdateClient.Package] = _zip;
    }

    [Theory]
    [InlineData("stable", "latest/download")]
    [InlineData("latest", "download/latest")]
    public async Task VerifiesAndReusesOnlyMatchingZip(string channel, string route)
    {
        Publish(channel);
        var manifest = Assert.IsType<UpdateManifest>(await _client.CheckAsync(channel, default));
        var file = await _client.DownloadAsync(manifest, default);
        Assert.Equal(_zip, File.ReadAllBytes(file));
        Assert.Equal(file, await _client.DownloadAsync(manifest, default));
        Assert.Equal(3, _requests.Count);
        Assert.All(_requests, url => Assert.StartsWith($"{UpdateManifest.Releases}/{route}/", url));
        File.WriteAllText(file, "bad cache");
        await _client.DownloadAsync(manifest, default);
        Assert.Equal(4, _requests.Count);
        Assert.Equal(_zip, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task ReportsDownloadProgress()
    {
        Publish();
        var manifest = Assert.IsType<UpdateManifest>(await _client.CheckAsync("stable", default));
        var reports = new List<(long, long?)>();
        await _client.DownloadAsync(manifest, default, new ListProgress(reports));
        Assert.Equal([(0L, 3L), (3L, 3L)], reports);
    }

    private sealed class ListProgress(List<(long, long?)> reports) : IProgress<(long Received, long? Total)>
    {
        public void Report((long Received, long? Total) value) => reports.Add(value);
    }

    [Fact]
    public async Task RejectsTamperingAndWrongChannelOrFile()
    {
        Publish();
        _assets["update.json"][0] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(() => _client.CheckAsync("stable", default));
        Publish("latest");
        await Assert.ThrowsAsync<InvalidDataException>(() => _client.CheckAsync("stable", default));
        Publish(file: "../alternate.zip");
        await Assert.ThrowsAsync<InvalidDataException>(() => _client.CheckAsync("stable", default));
        Publish();
        _assets[UpdateClient.Package] = [4];
        var manifest = Assert.IsType<UpdateManifest>(await _client.CheckAsync("stable", default));
        await Assert.ThrowsAsync<InvalidDataException>(() => _client.DownloadAsync(manifest, default));
        Assert.Empty(Directory.GetFiles(_cache));
    }

    [Fact]
    public async Task SkipsUnsignedBuildMissingReleaseAndNonNewerBuilds()
    {
        var dev = new UpdateClient(_http, null, _cache);
        Assert.False(dev.Enabled);
        Assert.Null(await dev.CheckAsync("stable", default));
        Assert.Empty(_requests);
        Assert.Null(await _client.CheckAsync("stable", default));
        Publish(number: 10);
        Assert.Null(await _client.CheckAsync("stable", default));
        Publish("latest", 9);
        Assert.Null(await _client.CheckAsync("latest", default));
    }

    public void Dispose()
    {
        _http.Dispose();
        _key.Dispose();
        if (Directory.Exists(_cache)) Directory.Delete(_cache, true);
    }

    private sealed class MockGitHub(Dictionary<string, byte[]> assets, List<string> requests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            requests.Add(uri.AbsoluteUri);
            return Task.FromResult(assets.TryGetValue(uri.Segments[^1], out var data)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
