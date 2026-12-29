using System.Text.RegularExpressions;
using Xunit;

namespace Decision.Tests;

public sealed class FrontendVersionHistoryTests
{
    private static string WwwRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "src", "Decision.Web", "wwwroot");
                if (Directory.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    [Fact]
    public void PickVersion_NeverMutatesVerDefBeforeStaleRequestGuard()
    {
        var reviewsJs = File.ReadAllText(Path.Combine(WwwRoot(), "reviews.js"));
        var match = Regex.Match(reviewsJs, @"async function pickVersion\(hash\)\s*\{[\s\S]*?\n  \}");
        Assert.True(match.Success, "pickVersion definition not found in reviews.js");
        var body = match.Value;

        // Must capture sequence tokens before awaiting the network call.
        Assert.Contains("pickSeq = ++ver.pickSeq", body);
        Assert.Contains("seq = ver.seq", body);

        // Must NOT assign ver.def directly inside try/catch before checking staleness.
        var awaitIdx = body.IndexOf("await api(", StringComparison.Ordinal);
        var guardIdx = body.IndexOf("if (ver.seq !== seq || ver.pickSeq !== pickSeq || ver.hash !== hash) return;", StringComparison.Ordinal);
        var assignIdx = body.IndexOf("ver.def = def;", StringComparison.Ordinal);
        Assert.True(awaitIdx > 0, "await api() call expected in pickVersion");
        Assert.True(guardIdx > awaitIdx, "stale-request guard must run after await api()");
        Assert.True(assignIdx > guardIdx, "ver.def must only be updated after passing the stale-request guard");

        // Between await and guard, ver.def must not be mutated at all.
        var between = body[awaitIdx..guardIdx];
        Assert.DoesNotContain("ver.def", between);
    }

    [Fact]
    public void RestoreVersion_SnapshotsHashBeforeAwait()
    {
        var reviewsJs = File.ReadAllText(Path.Combine(WwwRoot(), "reviews.js"));
        var match = Regex.Match(reviewsJs, @"async function restoreVersion\(\)\s*\{[\s\S]*?\n  \}");
        Assert.True(match.Success, "restoreVersion definition not found in reviews.js");
        var body = match.Value;

        Assert.Contains("const { kind, key, hash, def, current } = ver;", body);
        Assert.Contains("const toolId = 'version:' + hash;", body);
        Assert.DoesNotContain("ver.hash", body);
    }
}
