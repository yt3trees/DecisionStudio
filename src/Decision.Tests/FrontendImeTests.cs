using System.Text.RegularExpressions;
using Xunit;

namespace Decision.Tests;

public sealed class FrontendImeTests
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
    public void InstallTemplateAssist_IgnoresImeCompositionKeydown()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "pipeline.js"));
        var match = Regex.Match(js, @"function installTemplateAssist\(\)\s*\{[\s\S]*?document\.addEventListener\('keydown',\s*ev\s*=>\s*\{([^\n]*\n){1,5}");
        Assert.True(match.Success, "installTemplateAssist keydown listener not found in pipeline.js");

        var listenerStart = match.Value;
        var guardIdx = listenerStart.IndexOf("ev.isComposing || ev.keyCode === 229", StringComparison.Ordinal);
        Assert.True(guardIdx > 0, "IME composition guard (ev.isComposing || ev.keyCode === 229) must appear before suggest/find handlers.");
    }

    [Fact]
    public void PostActionRouteIdInput_SkipsRerenderOnInputToPreserveImeAndFocus()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "pipeline.js"));

        // The free-text routeId input shown when no routes exist must defer DOM rebuild until change.
        Assert.Contains(
            "data-act-field=\"routeId\" value=\"${esc(act.routeId || '')}\" placeholder=\"routeId\" oninput=\"updatePostActionField('${jsAttr(safePath)}', 'routeId', this.value, false)\" onchange=\"updatePostActionField('${jsAttr(safePath)}', 'routeId', this.value)\"",
            js);

        var fnMatch = Regex.Match(js, @"function updatePostActionField\(path,\s*field,\s*val,\s*rerender\s*=\s*true\)\s*\{[\s\S]*?\n  \}");
        Assert.True(fnMatch.Success, "updatePostActionField must accept rerender = true");
        Assert.Contains("if (rerender && (field === 'trigger' || field === 'routeId'", fnMatch.Value);
    }

    [Fact]
    public void OtherScreens_GuardImeCompositionInInteractiveHandlers()
    {
        var i18nJs = File.ReadAllText(Path.Combine(WwwRoot(), "i18n.js"));
        Assert.Contains("function isImeComposing(ev)", i18nJs);
        Assert.Contains("ev.isComposing || ev.keyCode === 229", i18nJs);
        Assert.Contains("compositionend", i18nJs);

        Assert.Contains("if (isImeComposing(e)) return;", File.ReadAllText(Path.Combine(WwwRoot(), "ask.js")));
        Assert.Contains("!isImeComposing(e)", File.ReadAllText(Path.Combine(WwwRoot(), "chat.js")));
        Assert.Contains("!isImeComposing(e)", File.ReadAllText(Path.Combine(WwwRoot(), "home.js")));
        Assert.Contains("e.target.id === 'useSearch' && !e.isComposing", File.ReadAllText(Path.Combine(WwwRoot(), "use.js")));
        Assert.Contains("isImeComposing(e)", File.ReadAllText(Path.Combine(WwwRoot(), "use.js")));
        Assert.Contains("isImeComposing(e)", File.ReadAllText(Path.Combine(WwwRoot(), "guard.js")));
        Assert.Contains("isImeComposing(e)", File.ReadAllText(Path.Combine(WwwRoot(), "item-table.js")));
        Assert.Contains("isImeComposing(e)", File.ReadAllText(Path.Combine(WwwRoot(), "pick-list.js")));
        Assert.Contains("isImeComposing(e)", File.ReadAllText(Path.Combine(WwwRoot(), "schema-table.js")));
        Assert.Contains("e.isComposing", File.ReadAllText(Path.Combine(WwwRoot(), "tour.js")));
    }
}
