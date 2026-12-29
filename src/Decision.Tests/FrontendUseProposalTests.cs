using System.Text.RegularExpressions;
using Xunit;

namespace Decision.Tests;

public sealed class FrontendUseProposalTests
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
    public void UseSideProposalRouting_DefersDirtyPipelineToNormalDiffReview()
    {
        var useJs = File.ReadAllText(Path.Combine(WwwRoot(), "use.js"));
        var isMineMatch = Regex.Match(useJs, @"function isMine\(p\)\s*\{[\s\S]*?\n  \}");
        Assert.True(isMineMatch.Success, "isMine(p) not found in use.js");
        var isMineBody = isMineMatch.Value;

        // Both pipeline and profile proposals must defer to the normal editor diff review when dirty.
        Assert.Contains("p.pipelineKey === ps().currentKey && !K().isDirty()", isMineBody);
        Assert.Contains("!(state.dirty && state.selectedKey === p.profileKey)", isMineBody);

        // Defense-in-depth inside reviewHere's confirmation callback as well.
        var reviewHereMatch = Regex.Match(useJs, @"async function reviewHere\(p, kind\)\s*\{[\s\S]*?\n  \}");
        Assert.True(reviewHereMatch.Success, "reviewHere(p, kind) not found in use.js");
        Assert.Contains("(pipeline && K().isDirty())", reviewHereMatch.Value);
    }
}
