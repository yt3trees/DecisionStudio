using Decision.Desktop;
using Xunit;

namespace Decision.Tests;

public sealed class DesktopExternalUriTests
{
    [Theory]
    [InlineData("http://127.0.0.1:5000/")]
    [InlineData("https://example.com")]
    [InlineData("https://github.com/yt3trees/DecisionStudio/releases?tag=latest#notes")]
    [InlineData("HTTPS://EXAMPLE.ORG/path")]
    [InlineData("  https://example.com/trimmed  ")]
    public void TryParseAllowed_AcceptsHttpAndHttps(string uri)
    {
        Assert.True(ExternalUri.TryParseAllowed(uri, out var allowed));
        Assert.NotNull(allowed);
        Assert.True(allowed.Scheme is "http" or "https");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("file://attacker/share/payload.exe")]
    [InlineData(@"\\attacker\share\payload.exe")]
    [InlineData(@"C:\Windows\System32\calc.exe")]
    [InlineData("ms-msdt:/id PCWDiagnostic /skip force")]
    [InlineData("ms-excel:ofe|u|https://evil.example/book.xlsx")]
    [InlineData("search-ms:query=secret")]
    [InlineData("javascript:alert(1)")]
    [InlineData("mailto:user@example.com")]
    [InlineData("ftp://example.com/file.zip")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("blob:https://example.com/1234")]
    [InlineData("about:blank")]
    [InlineData("http:///no-host")]
    [InlineData("https://")]
    [InlineData("/relative/path")]
    [InlineData("notepad.exe")]
    [InlineData("https://example.com/line1\r\nline2")]
    public void TryParseAllowed_RejectsNonHttpAndDangerousUris(string? uri)
    {
        Assert.False(ExternalUri.TryParseAllowed(uri, out var allowed));
        Assert.Null(allowed);
    }

    [Fact]
    public void MainForm_OpenExternal_ValidatesUriWithExternalUri()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? mainFormPath = null;
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "src", "Decision.Desktop", "MainForm.cs");
                if (File.Exists(candidate))
                {
                    mainFormPath = candidate;
                    break;
                }
                dir = dir.Parent;
            }
            if (mainFormPath is not null) break;
        }
        Assert.NotNull(mainFormPath);
        var src = File.ReadAllText(mainFormPath!);
        Assert.Contains("ExternalUri.TryParseAllowed(uri, out var allowed)", src);
        Assert.Contains("new ProcessStartInfo(allowed.AbsoluteUri) { UseShellExecute = true }", src);
    }
}
