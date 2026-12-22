using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Decision.Desktop;

internal sealed record UpdateBuild(string Version, string Channel, string Commit, long BuildNumber, string PublicKey);

internal sealed record UpdateManifest(string Version, string Channel, string Commit, long BuildNumber, string File, string Sha256)
{
    internal const string Releases = "https://github.com/yt3trees/DecisionStudio/releases";
    public string ReleaseNotesUrl => Channel == "stable" ? $"{Releases}/latest" : $"{Releases}/tag/latest";
}

internal sealed class UpdateClient
{
    internal const string Package = "DecisionStudio-win-x64.zip";
    private static readonly HttpClient Shared = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _http;
    private readonly UpdateBuild? _build;
    private readonly string _cache;

    public UpdateClient() : this(Shared, ReadBuild(), Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DecisionStudio", "Updates")) { }

    internal UpdateClient(HttpClient http, UpdateBuild? build, string cache)
    {
        _http = http;
        _build = build;
        _cache = cache;
    }

    public bool Enabled => _build is not null;
    public string CurrentVersion => _build?.Version ?? "dev";
    public string CurrentChannel => _build?.Channel ?? "stable";

    private static UpdateBuild? ReadBuild()
    {
        using var stream = typeof(UpdateClient).Assembly.GetManifestResourceStream("Decision.Desktop.UpdateBuild.json");
        return stream is null ? null : JsonSerializer.Deserialize<UpdateBuild>(stream, JsonSerializerOptions.Web);
    }

    // GitHub's "latest release" redirects to the stable release. The literal tag "latest" is a prerelease.
    private static string Assets(string channel) => channel switch
    {
        "stable" => UpdateManifest.Releases + "/latest/download/",
        "latest" => UpdateManifest.Releases + "/download/latest/",
        _ => throw new ArgumentOutOfRangeException(nameof(channel))
    };

    public async Task<UpdateManifest?> CheckAsync(string channel, CancellationToken ct)
    {
        if (_build is null) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var url = Assets(channel);
        using var response = await _http.GetAsync(url + "update.json", HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        var bytes = await ReadSmallAsync(response, timeout.Token).ConfigureAwait(false);
        using var sig = await _http.GetAsync(url + "update.json.sig", HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        var signature = await ReadSmallAsync(sig, timeout.Token).ConfigureAwait(false);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(_build.PublicKey);
        if (!rsa.VerifyData(bytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new InvalidDataException("Invalid update signature.");
        var manifest = JsonSerializer.Deserialize<UpdateManifest>(bytes, JsonSerializerOptions.Web);
        if (manifest is null || manifest.Channel != channel || manifest.File != Package ||
            string.IsNullOrWhiteSpace(manifest.Version) || manifest.BuildNumber <= 0 ||
            manifest.Commit is not { Length: 40 } || !manifest.Commit.All(Uri.IsHexDigit) ||
            manifest.Sha256 is not { Length: 64 } || !manifest.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid update manifest.");

        // Both channels share the workflow run number. Switching never silently installs an older build.
        return manifest.BuildNumber > _build.BuildNumber ? manifest : null;
    }

    private static async Task<byte[]> ReadSmallAsync(HttpResponseMessage response, CancellationToken ct)
    {
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(64 * 1024, ct).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task<string> DownloadAsync(UpdateManifest manifest, CancellationToken ct,
        IProgress<(long Received, long? Total)>? progress = null)
    {
        if (_build is null) throw new InvalidOperationException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        var token = timeout.Token;
        Directory.CreateDirectory(_cache);
        var target = Path.Combine(_cache, manifest.Sha256 + ".zip");
        if (File.Exists(target) && await MatchesAsync(target, manifest.Sha256, token).ConfigureAwait(false))
            return target;

        var temp = Path.Combine(_cache, Path.GetRandomFileName());
        try
        {
            using var response = await _http.GetAsync(Assets(manifest.Channel) + Package,
                HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var buffer = new byte[81920];
                var total = response.Content.Headers.ContentLength;
                long reported = 0;
                int read;
                progress?.Report((0, total));
                while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    if (output.Position + read > 2L * 1024 * 1024 * 1024)
                        throw new InvalidDataException("Update package exceeds 2 GiB.");
                    await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    // Report once per MiB (and at the end) so the UI thread is not flooded.
                    if (output.Position - reported >= 1024 * 1024 || output.Position == total)
                        progress?.Report((reported = output.Position, total));
                }
            }
            if (!await MatchesAsync(temp, manifest.Sha256, token).ConfigureAwait(false))
                throw new InvalidDataException("Update package SHA-256 mismatch.");
            File.Move(temp, target, overwrite: true);
            foreach (var old in Directory.EnumerateFiles(_cache, "*.zip"))
            {
                var stem = Path.GetFileNameWithoutExtension(old);
                if (stem.Length == 64 && stem.All(Uri.IsHexDigit) && !stem.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                    TryDelete(old);
            }
            return target;
        }
        finally { TryDelete(temp); }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<bool> MatchesAsync(string path, string expected, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(file, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }
}
