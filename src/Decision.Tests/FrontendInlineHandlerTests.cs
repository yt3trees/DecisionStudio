using System.Text.RegularExpressions;
using Xunit;

namespace Decision.Tests;

public sealed class FrontendInlineHandlerTests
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

    private static IEnumerable<(string File, int Line, string Text)> AllJsLines()
    {
        foreach (var path in Directory.GetFiles(WwwRoot(), "*.js", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
        {
            var name = Path.GetRelativePath(WwwRoot(), path);
            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                yield return (name, i + 1, lines[i]);
            }
        }
    }

    [Fact]
    public void InlineHandlers_NeverUseBrokenEscThenSingleQuoteReplace()
    {
        // esc() encodes ' as &#39;, so esc(x).replace(/'/g, "\\'") is a no-op and allows JS string breakout
        // after HTML attribute decoding (e.g. a column named "a');alert(1);//").
        var bad = AllJsLines()
            .Where(l => Regex.IsMatch(l.Text, @"esc\([^)]*\)\.replace\(\s*/'/", RegexOptions.None))
            .Select(l => $"{l.File}:{l.Line}: {l.Text.Trim()}")
            .ToList();

        Assert.Empty(bad);
    }

    [Fact]
    public void JsAttr_OnlyReceivesHtmlEscapedInput()
    {
        // jsAttr() expects text that has already passed through esc() (or a local safe* variable holding esc(...)).
        var violations = new List<string>();
        foreach (var (file, line, text) in AllJsLines())
        {
            foreach (Match m in Regex.Matches(text, @"\bjsAttr\(([^)]+)\)"))
            {
                var arg = m.Groups[1].Value.Trim();
                if (arg == "escaped") continue; // function jsAttr(escaped) declaration
                if (arg.StartsWith("esc(", StringComparison.Ordinal) || arg.StartsWith("safe", StringComparison.Ordinal))
                {
                    continue;
                }
                violations.Add($"{file}:{line}: jsAttr({arg})");
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void InlineHandlers_NeverInterpolateRawEscInsideSingleQuotedJsString()
    {
        // Inside on*="... '${esc(x)}' ...", HTML decoding turns &#39; back into ', escaping the JS string literal.
        var handlerRx = new Regex(@"\bon[a-z]+\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase);
        var singleQuotedEscRx = new Regex(@"'[^']*\$\{\s*esc\([^}]*\}[^']*'");
        var violations = new List<string>();

        foreach (var (file, line, text) in AllJsLines())
        {
            foreach (Match hm in handlerRx.Matches(text))
            {
                var attrVal = hm.Groups[1].Value;
                if (singleQuotedEscRx.IsMatch(attrVal))
                {
                    violations.Add($"{file}:{line}: {hm.Value}");
                }
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void JsAttr_EscapesBackslashSingleQuoteEntityAndLineBreaks()
    {
        var appJs = File.ReadAllText(Path.Combine(WwwRoot(), "app.js"));
        var match = Regex.Match(appJs, @"function jsAttr\(escaped\)\s*\{[\s\S]*?\n\}");
        Assert.True(match.Success, "jsAttr definition not found in app.js");
        var body = match.Value;
        Assert.Contains(@"replace(/\\/g, '\\\\')", body);
        Assert.Contains(@"replace(/&#39;/g, '\\&#39;')", body);
        Assert.Contains(@"replace(/\r/g, '\\r')", body);
        Assert.Contains(@"replace(/\n/g, '\\n')", body);
    }
}
