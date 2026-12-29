using System.Text.RegularExpressions;
using Xunit;

namespace Decision.Tests;

public sealed class FrontendMediumFixesTests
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
    public void KitGatePreview_SendsInputValues()
    {
        var kitJs = File.ReadAllText(Path.Combine(WwwRoot(), "kit.js"));
        var fn = Regex.Match(kitJs, @"async function previewGate\(items, profile, focusWhich\)\s*\{[\s\S]*?\n  \}");
        Assert.True(fn.Success, "previewGate not found in kit.js");
        Assert.Contains("inputValues: x.rec.execution.inputValues || null", fn.Value);
    }

    [Fact]
    public void HomeSaveProposals_ChecksServerExistenceForNewKeys()
    {
        var homeJs = File.ReadAllText(Path.Combine(WwwRoot(), "home.js"));
        var fn = Regex.Match(homeJs, @"async function assertUntouched\(kind, key, url, pick\)\s*\{[\s\S]*?\n  \}");
        Assert.True(fn.Success, "assertUntouched not found in home.js");
        Assert.Contains("e.status === 404", fn.Value);
        Assert.Contains("existing = await api(url)", fn.Value);
        Assert.Contains("home.changed", fn.Value);
    }
}
