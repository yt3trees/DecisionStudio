using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Decision.Tests;

/// <summary>
/// The Mac shell (mac/) is Swift, so nothing on Windows compiles it. These catch the page or the server moving on without it;
/// the build-macos job in publish.yml starts the real app.
/// </summary>
public sealed class MacShellSourceTests
{
    private static readonly string Root = FindRoot();

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DecisionStudio.slnx"))) dir = dir.Parent;
        dir ??= new DirectoryInfo(Directory.GetCurrentDirectory());
        while (!File.Exists(Path.Combine(dir.FullName, "DecisionStudio.slnx"))) dir = dir.Parent!;
        return dir.FullName;
    }

    private static string Read(params string[] path) => File.ReadAllText(Path.Combine([Root, .. path]));

    private static string[] Matches(string text, string pattern) =>
        [.. Regex.Matches(text, pattern).Select(m => m.Groups[1].Value).Distinct()];

    [Fact]
    public void EveryMenuCommandIsKnownToThePage()
    {
        var commands = Matches(Read("mac", "Sources", "MainMenu.swift"), @"command\((?:l\([^\n]*?\)|""[^""]*""), ""([a-z0-9-]+)""");
        var known = Matches(Read("src", "Decision.Web", "wwwroot", "app.js"), @"case '([a-z-]+)':");
        Assert.Contains("save", commands);
        Assert.Contains("tab-5", commands);
        Assert.All(commands.Where(c => !Regex.IsMatch(c, "^tab-[1-5]$")), c => Assert.Contains(c, known));
    }

    [Fact]
    public void MacAndWindowsMenusOfferTheSameCommands()
    {
        var mac = Matches(Read("mac", "Sources", "MainMenu.swift"), @"command\((?:l\([^\n]*?\)|""[^""]*""), ""([a-z0-9-]+)""");
        var windows = Matches(Read("src", "Decision.Desktop", "MainForm.cs"), @"Cmd\([^\n]*, ""([a-z0-9-]+)""\)");
        // The Mac shell reloads the page itself.
        Assert.Equal(windows.Where(c => c != "reload").Order(), mac.Order());
    }

    [Fact]
    public void EveryNativeDialogThePageAsksForIsAnswered()
    {
        var asked = Directory.GetFiles(Path.Combine(Root, "src", "Decision.Web", "wwwroot"), "*.js")
            .SelectMany(f => Matches(File.ReadAllText(f), @"desktopRequest\('(\w+)'")).Distinct().ToArray();
        var answered = Matches(Read("mac", "Sources", "PageController.swift"), @"case ""(\w+)"":");
        Assert.NotEmpty(asked);
        Assert.All(asked, type => Assert.Contains(type, answered));
    }

    [Fact]
    public void ShellAndServerSpeakTheSameProtocol()
    {
        var swift = Read("mac", "Sources", "HostProcess.swift") + Read("mac", "Sources", "AppDelegate.swift");
        var server = Read("src", "Decision.Web", "DesktopHost.cs");
        Assert.Contains($"Data(\"{Decision.Web.DesktopHost.Prefix}\".utf8)", swift);
        Assert.Contains($"\"{Decision.Web.DesktopHost.Flag}\"", swift);
        foreach (var type in new[] { "listening", "running", "completed", "readFiles", "reply" })
        {
            Assert.Contains($"\"{type}\"", swift);
            Assert.Contains($"\"{type}\"", server);
        }

        foreach (var argument in new[] { "--port", "--seed" })
        {
            Assert.Contains($"\"{argument}\"", swift);
            Assert.Contains($"\"{argument}\"", server);
        }
    }

    [Fact]
    public void BundleMetadataAllowsWhatTheAppNeeds()
    {
        var plist = XDocument.Parse(Regex.Replace(Read("mac", "Info.plist"), "<!DOCTYPE[^>]*>", "")).Descendants("key").Select(k => k.Value).ToArray();
        // Without the first the page on 127.0.0.1 may be refused; the others are asked when a pipeline opens those folders.
        foreach (var key in new[] { "NSAllowsLocalNetworking", "NSDocumentsFolderUsageDescription", "NSDesktopFolderUsageDescription", "NSDownloadsFolderUsageDescription" })
            Assert.Contains(key, plist);
        // The .NET runtime cannot start under the hardened runtime without these.
        Assert.Contains("com.apple.security.cs.allow-jit", Read("mac", "DecisionStudio.entitlements"));
        Assert.Contains("com.apple.security.cs.disable-library-validation", Read("mac", "DecisionStudio.entitlements"));

        var script = File.ReadAllBytes(Path.Combine(Root, "scripts", "publish-mac.sh"));
        Assert.DoesNotContain((byte)'\r', script); // bash on the Mac stops at a CR.
    }
}
