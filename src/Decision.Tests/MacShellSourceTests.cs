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
        var appJs = Read("src", "Decision.Web", "wwwroot", "app.js");
        var bodyMatch = Regex.Match(appJs, @"function handleCommand\(cmd\)\s*\{.*?\n\}", RegexOptions.Singleline);
        Assert.True(bodyMatch.Success, "function handleCommand(cmd) was not found in app.js");
        var known = Matches(bodyMatch.Value, @"case '([a-z-]+)':");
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
        var swift = Read("mac", "Sources", "HostProcess.swift")
            + Read("mac", "Sources", "AppDelegate.swift")
            + Read("mac", "Sources", "PageController.swift");
        var server = Read("src", "Decision.Web", "DesktopHost.cs")
            + Read("src", "Decision.Web", "DesktopFiles.cs");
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

        foreach (var property in new[] { "url", "token", "count", "title", "body", "scheduled", "running", "state", "paths", "result", "error", "id" })
        {
            Assert.Contains($"\"{property}\"", swift);
            Assert.Matches($@"(?<!\w)(""{Regex.Escape(property)}""|{Regex.Escape(property)}\s*(?:=|,|\}}))", server);
        }
    }

    private static Dictionary<string, XElement> ParsePlistDict(XElement dict)
    {
        var map = new Dictionary<string, XElement>(StringComparer.Ordinal);
        var children = dict.Elements().ToList();
        for (var i = 0; i + 1 < children.Count; i++)
        {
            if (children[i].Name == "key")
            {
                map[children[i].Value] = children[i + 1];
                i++;
            }
        }

        return map;
    }

    [Fact]
    public void BundleMetadataAllowsWhatTheAppNeeds()
    {
        var plistDoc = XDocument.Parse(Regex.Replace(Read("mac", "Info.plist"), "<!DOCTYPE[^>]*>", ""));
        var plistDict = ParsePlistDict(plistDoc.Root!.Element("dict")!);
        // Without local networking the page on 127.0.0.1 may be refused; the others are asked when a pipeline opens those folders.
        var ats = ParsePlistDict(plistDict["NSAppTransportSecurity"]);
        Assert.Equal("true", ats["NSAllowsLocalNetworking"].Name.LocalName);
        foreach (var key in new[]
        {
            "NSDocumentsFolderUsageDescription",
            "NSDesktopFolderUsageDescription",
            "NSDownloadsFolderUsageDescription",
            "NSLocalNetworkUsageDescription",
            "NSHumanReadableCopyright"
        })
        {
            Assert.Equal("string", plistDict[key].Name.LocalName);
            Assert.False(string.IsNullOrWhiteSpace(plistDict[key].Value), $"{key} must not be empty.");
        }

        // The Swift shell must not carry .NET JIT, library-validation bypass, or Apple Events entitlements.
        Assert.False(plistDict.ContainsKey("NSAppleEventsUsageDescription"));
        var shellEntitlementsDoc = XDocument.Parse(Regex.Replace(Read("mac", "DecisionStudio.entitlements"), "<!DOCTYPE[^>]*>", ""));
        var shellEntitlements = ParsePlistDict(shellEntitlementsDoc.Root!.Element("dict")!);
        foreach (var forbidden in new[]
        {
            "com.apple.security.cs.allow-jit",
            "com.apple.security.cs.allow-unsigned-executable-memory",
            "com.apple.security.cs.disable-library-validation",
            "com.apple.security.automation.apple-events"
        })
        {
            Assert.False(shellEntitlements.ContainsKey(forbidden), $"Swift shell entitlements must not contain {forbidden}.");
        }

        // The .NET executables carry their own separated entitlements (still without Apple Events).
        var dotnetEntitlementsDoc = XDocument.Parse(Regex.Replace(Read("mac", "DecisionStudio.dotnet.entitlements"), "<!DOCTYPE[^>]*>", ""));
        var dotnetEntitlements = ParsePlistDict(dotnetEntitlementsDoc.Root!.Element("dict")!);
        Assert.Equal("true", dotnetEntitlements["com.apple.security.cs.allow-jit"].Name.LocalName);
        Assert.Equal("true", dotnetEntitlements["com.apple.security.cs.allow-unsigned-executable-memory"].Name.LocalName);
        Assert.Equal("true", dotnetEntitlements["com.apple.security.cs.disable-library-validation"].Name.LocalName);
        Assert.False(dotnetEntitlements.ContainsKey("com.apple.security.automation.apple-events"));

        foreach (var lang in new[] { "en.lproj", "ja.lproj" })
        {
            var strings = Read("mac", "Resources", lang, "InfoPlist.strings");
            Assert.DoesNotContain("NSAppleEventsUsageDescription", strings);
            Assert.Contains("\"NSLocalNetworkUsageDescription\"", strings);
            Assert.Contains("\"NSHumanReadableCopyright\"", strings);
        }

        var scriptBytes = File.ReadAllBytes(Path.Combine(Root, "scripts", "publish-mac.sh"));
        Assert.DoesNotContain((byte)'\r', scriptBytes); // bash on the Mac stops at a CR.
        var scriptText = System.Text.Encoding.UTF8.GetString(scriptBytes);
        Assert.Contains("DecisionStudio.dotnet.entitlements", scriptText);
        Assert.Contains("DecisionStudio.entitlements", scriptText);
        Assert.Contains("sign \"$app\" \"$root/mac/DecisionStudio.entitlements\"", scriptText);
        Assert.DoesNotContain("--entitlements \"$root/mac/DecisionStudio.entitlements\" --sign", scriptText);
    }

    [Fact]
    public void PageController_HidesGlobalReceiveCallback_AndGuardsOrigins()
    {
        var swift = Read("mac", "Sources", "PageController.swift");
        Assert.DoesNotContain("__decisionDesktopReceive", swift);
        Assert.Contains("receiveEventName", swift);
        Assert.Contains("private func isMainAppFrame(_ frame: WKFrameInfo) -> Bool", swift);
        Assert.Contains("private func isAppOrigin(_ url: URL) -> Bool", swift);
        Assert.Equal(3, Regex.Matches(swift, @"guard isMainAppFrame\(frame\) else").Count);
        Assert.Contains("guard isMainAppFrame(message.frameInfo)", swift);
        Assert.Contains("guard let currentURL = webView.url, isAppOrigin(currentURL) else", swift);
    }

    [Fact]
    public void MacShell_ExcludesTransientFilesAndCachesFromTimeMachine()
    {
        var hostSwift = Read("mac", "Sources", "HostProcess.swift");
        var appSwift = Read("mac", "Sources", "AppDelegate.swift");
        Assert.Contains("static func excludeFromBackup(_ url: URL)", hostSwift);
        Assert.Contains("values.isExcludedFromBackup = true", hostSwift);
        Assert.Contains("Self.excludeFromBackup(logDir)", hostSwift);
        Assert.Contains("Self.excludeFromBackup(logURL)", hostSwift);
        Assert.Contains("\"ocr-cache\"", hostSwift);
        Assert.Contains("\"quick-input\"", hostSwift);
        Assert.Contains("\"guard-endpoint.json\"", hostSwift);
        Assert.Contains("HostProcess.excludeFromBackup(lockURL)", appSwift);
    }

    [Fact]
    public void MacShell_HandlesWebViewLoadFailuresAndStartupRetry()
    {
        var pageSwift = Read("mac", "Sources", "PageController.swift");
        var appSwift = Read("mac", "Sources", "AppDelegate.swift");
        var stringsSwift = Read("mac", "Sources", "Strings.swift");

        Assert.Contains("didFailProvisionalNavigation", pageSwift);
        Assert.Contains("didFail navigation:", pageSwift);
        Assert.Contains("NSURLErrorCancelled", pageSwift);
        Assert.Contains("showLoadError", pageSwift);
        Assert.Contains("hideLoadError", pageSwift);
        Assert.Contains("Strings.reload", pageSwift);
        Assert.Contains("Strings.openLog", pageSwift);
        Assert.Contains("if webView.url == nil, let baseURL", pageSwift);
        Assert.Contains("onLoadFailed", pageSwift);

        Assert.Contains("Strings.retry", appSwift);
        Assert.Contains("Strings.openLog", appSwift);
        Assert.Contains("Strings.quit", appSwift);
        Assert.Contains("revealLog()", appSwift);
        Assert.Contains("activateFileViewerSelecting", appSwift);
        Assert.Contains("retryHost()", appSwift);
        Assert.Contains("let fresh = HostProcess()", appSwift);
        Assert.Contains("self.page.setHost(fresh)", appSwift);
        Assert.Contains("ensureWebViewAttached()", appSwift);

        Assert.Contains("static var retry", stringsSwift);
        Assert.Contains("static var openLog", stringsSwift);
        Assert.Contains("static var quit", stringsSwift);
        Assert.Contains("static var reload", stringsSwift);
        Assert.Contains("static var loadFailedTitle", stringsSwift);
        Assert.Contains("static var loadFailedBody", stringsSwift);
    }

    [Fact]
    public void MacShell_PolishesFirstRunSplashAndNotificationPermission()
    {
        var appSwift = Read("mac", "Sources", "AppDelegate.swift");
        var stringsSwift = Read("mac", "Sources", "Strings.swift");

        Assert.Contains("NSProgressIndicator()", appSwift);
        Assert.Contains("spinner.startAnimation(nil)", appSwift);
        Assert.Contains("spinner.stopAnimation(nil)", appSwift);
        Assert.Contains("splash.removeFromSuperview()", appSwift);
        Assert.Contains("removeSplash()", appSwift);

        Assert.Contains("getNotificationSettings", appSwift);
        Assert.Contains("Strings.notificationPermissionTitle", appSwift);
        Assert.Contains("Strings.notificationPermissionBody", appSwift);
        Assert.Contains("Strings.allowNotifications", appSwift);
        Assert.Contains("Strings.notNow", appSwift);
        Assert.Contains("notificationsPermissionChoice", appSwift);
        Assert.Contains("case .notDetermined:", appSwift);

        Assert.Contains("static var notificationPermissionTitle", stringsSwift);
        Assert.Contains("static var notificationPermissionBody", stringsSwift);
        Assert.Contains("static var allowNotifications", stringsSwift);
        Assert.Contains("static var notNow", stringsSwift);
    }

    [Fact]
    public void MacShell_SupportsSplitViewWindowStateSyncMenusAndValidation()
    {
        var appSwift = Read("mac", "Sources", "AppDelegate.swift");
        var pageSwift = Read("mac", "Sources", "PageController.swift");
        var menuSwift = Read("mac", "Sources", "MainMenu.swift");

        Assert.Contains("NSSize(width: 680, height: 540)", appSwift);
        Assert.Contains("NSMenuItemValidation", appSwift);
        Assert.Contains("func validateMenuItem(_ menuItem: NSMenuItem) -> Bool", appSwift);
        Assert.Contains("self.window.isDocumentEdited = state.dirty", appSwift);
        Assert.Contains("self.window.title =", appSwift);
        Assert.Contains("@objc func openSettings(_ sender: Any?)", appSwift);
        Assert.Contains("@objc func newItem(_ sender: Any?)", appSwift);
        Assert.Contains("@objc func printPage(_ sender: Any?)", appSwift);
        Assert.Contains("page.webView.pageZoom < 2.0", appSwift);
        Assert.Contains("page.webView.pageZoom > 0.5", appSwift);

        Assert.Contains("struct WindowState", pageSwift);
        Assert.Contains("onWindowState", pageSwift);
        Assert.Contains("request[\"type\"] as? String == \"windowState\"", pageSwift);

        Assert.Contains("AppDelegate.openSettings", menuSwift);
        Assert.Contains("AppDelegate.newItem", menuSwift);
        Assert.Contains("AppDelegate.printPage", menuSwift);
        Assert.Contains("\",\"", menuSwift);
        Assert.Contains("\"n\"", menuSwift);
        Assert.Contains("\"p\"", menuSwift);
    }

    [Fact]
    public void MacShell_BridgesNativePrinting_AndGuardsSheetModals()
    {
        var pageSwift = Read("mac", "Sources", "PageController.swift");
        var appSwift = Read("mac", "Sources", "AppDelegate.swift");

        Assert.Contains("func printPage()", pageSwift);
        Assert.Contains("webView.printOperation(with: NSPrintInfo.shared)", pageSwift);
        Assert.Contains("operation.runModal(for: window,", pageSwift);
        Assert.Contains("window.print = () => window.webkit.messageHandlers.", pageSwift);
        Assert.Contains("request[\"type\"] as? String == \"print\"", pageSwift);
        Assert.Contains("@objc func printPage(_ sender: Any?) { page.printPage() }", appSwift);

        var editHistory = Regex.Match(pageSwift, @"func performEditHistory\(redo: Bool\)\s*\{[\s\S]*?\n    \}");
        Assert.True(editHistory.Success, "performEditHistory not found in PageController.swift");
        Assert.Contains("window.attachedSheet == nil", editHistory.Value);
        Assert.Contains("NSApp.keyWindow === window", editHistory.Value);

        var validateMenu = Regex.Match(appSwift, @"func validateMenuItem\(_ menuItem: NSMenuItem\) -> Bool\s*\{[\s\S]*?\n    \}");
        Assert.True(validateMenu.Success, "validateMenuItem not found in AppDelegate.swift");
        Assert.Contains("let hasSheet = window?.attachedSheet != nil", validateMenu.Value);
        Assert.Contains("guard loaded, !hasSheet,", validateMenu.Value);
        Assert.Contains("return loaded && !hasSheet && windowState.canNew", validateMenu.Value);
        Assert.Contains("return loaded && !hasSheet", validateMenu.Value);
    }

    [Fact]
    public void HostProcess_FailsPendingReplies_AndHandlesEmptyShellAndTcshFallback()
    {
        var swift = Read("mac", "Sources", "HostProcess.swift");

        var failFn = Regex.Match(swift, @"private func failPendingReplies\(_ message: String\)\s*\{[\s\S]*?\n    \}");
        Assert.True(failFn.Success, "failPendingReplies not found in HostProcess.swift");
        Assert.Contains("replies.removeAll()", failFn.Value);
        Assert.Contains("callback([\"type\": \"reply\", \"id\": id, \"error\": message])", failFn.Value);
        Assert.Contains("self.failPendingReplies(", swift);
        Assert.Contains("self?.replies.removeValue(forKey: id)?([\"type\": \"reply\", \"id\": id, \"error\": error.localizedDescription])", swift);

        var stopFn = Regex.Match(swift, @"func stop\(_ completion: @escaping \(\) -> Void\)\s*\{[\s\S]*?\n    \}");
        Assert.True(stopFn.Success, "stop not found in HostProcess.swift");
        Assert.Contains("failPendingReplies(", stopFn.Value);

        Assert.Contains("rawShell.isEmpty ? \"/bin/zsh\" : rawShell", swift);
        Assert.Contains("flag: \"-c\"", swift);
    }

    [Fact]
    public void MacShell_SyncsNativeMenuAndStringsLanguageFromWebUi()
    {
        var stringsSwift = Read("mac", "Sources", "Strings.swift");
        var pageSwift = Read("mac", "Sources", "PageController.swift");
        var appSwift = Read("mac", "Sources", "AppDelegate.swift");

        Assert.Contains("static var languageOverride: String?", stringsSwift);
        Assert.Contains("static var isJapanese: Bool", stringsSwift);
        Assert.DoesNotContain("static let isJapanese", stringsSwift);
        Assert.DoesNotContain("static let unsavedTitle", stringsSwift);

        Assert.Contains("var lang: String = \"\"", pageSwift);
        Assert.Contains("request[\"lang\"] as? String", pageSwift);

        Assert.Contains("Strings.languageOverride = state.lang", appSwift);
        Assert.Contains("NSApp.mainMenu = MainMenu.build(target: self)", appSwift);
    }

    [Fact]
    public void PublishMacScript_EnablesSingleFileCompression()
    {
        var scriptText = Read("scripts", "publish-mac.sh");
        Assert.Contains("-p:PublishSingleFile=true", scriptText);
        Assert.Contains("-p:EnableCompressionInSingleFile=true", scriptText);
    }

    [Fact]
    public void PublishMacScript_NotarizesAndStaplesAppBeforeDmg_AndDmgAfter()
    {
        var scriptText = Read("scripts", "publish-mac.sh");
        var appNotarizeIdx = scriptText.IndexOf("==> notarize app", StringComparison.Ordinal);
        var dmgIdx = scriptText.IndexOf("==> dmg", StringComparison.Ordinal);
        var dmgNotarizeIdx = scriptText.IndexOf("==> notarize dmg", StringComparison.Ordinal);

        Assert.True(appNotarizeIdx > 0 && dmgIdx > appNotarizeIdx && dmgNotarizeIdx > dmgIdx,
            "Expected app notarization before DMG creation and DMG notarization after.");
        Assert.Contains("xcrun notarytool submit \"$app_zip\"", scriptText.Substring(appNotarizeIdx, dmgIdx - appNotarizeIdx));
        Assert.Contains("xcrun stapler staple \"$app\"", scriptText.Substring(appNotarizeIdx, dmgIdx - appNotarizeIdx));
        Assert.Contains("xcrun notarytool submit \"$dmg\"", scriptText.Substring(dmgNotarizeIdx));
        Assert.Contains("xcrun stapler staple \"$dmg\"", scriptText.Substring(dmgNotarizeIdx));
    }

    [Fact]
    public void PublishMacScript_ExcludesDevSampleGenerators_AndSamplesAreOsNeutral()
    {
        var scriptText = Read("scripts", "publish-mac.sh");
        Assert.Contains("find \"$res/seed/samples\" -type f", scriptText);
        Assert.Contains("New-*.ps1", scriptText);
        Assert.Contains("New-*.py", scriptText);
        Assert.Contains("-delete", scriptText);

        var localJsonRun = Read("samples", "connectors", "local-json", "run.ps1");
        Assert.DoesNotContain(@"..\..", localJsonRun);
        Assert.Contains("Join-Path (Join-Path $env:CONNECTOR_DIR '..') '..'", localJsonRun);

        var invoiceBatch = Read("pipelines", "Sample", "invoice-risk-batch.pipeline.json");
        Assert.DoesNotContain(@"output\\", invoiceBatch);
        Assert.Contains("Join-Path (Join-Path $root 'output') 'hold'", invoiceBatch);

        var expenseBatch = Read("pipelines", "Sample", "expense-claim-batch.pipeline.json");
        Assert.DoesNotContain(@"output\\", expenseBatch);

        var receiptCheck = Read("pipelines", "Sample", "scanned-receipt-check.pipeline.json");
        using (var doc = System.Text.Json.JsonDocument.Parse(receiptCheck))
        {
            var desc = doc.RootElement.GetProperty("description").GetString() ?? "";
            Assert.Contains("Windows", desc);
            Assert.Contains("Mac", desc);
        }
    }

    [Fact]
    public void HostEnvironment_ImportsAllowlistedProxyCaAndProviderVars_WithoutDangerousVars()
    {
        var swift = Read("mac", "Sources", "HostProcess.swift");
        var listMatch = Regex.Match(swift, @"static let allowedEnvKeys:\s*\[String\]\s*=\s*\[(.*?)\]", RegexOptions.Singleline);
        Assert.True(listMatch.Success, "allowedEnvKeys array was not found in HostProcess.swift");
        var allowlist = Matches(listMatch.Groups[1].Value, @"""([A-Za-z0-9_]+)""");

        foreach (var expected in new[]
        {
            "PATH",
            "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
            "http_proxy", "https_proxy", "all_proxy", "no_proxy",
            "SSL_CERT_FILE", "SSL_CERT_DIR", "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE",
            "NODE_EXTRA_CA_CERTS", "PIP_CERT",
            "OPENAI_API_KEY", "OPENAI_BASE_URL", "OPENAI_MODEL",
            "AZURE_OPENAI_API_KEY", "AZURE_OPENAI_ENDPOINT",
            "TYPESAFE_API_KEY", "TYPESAFE_BASE_URL",
            "ANTHROPIC_API_KEY", "ANTHROPIC_BASE_URL", "ANTHROPIC_AUTH_TOKEN",
            "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY",
            "DECISION_CLAUDE_PATH",
            "GH_TOKEN", "GITHUB_TOKEN", "COPILOT_GITHUB_TOKEN", "COPILOT_HOME"
        })
        {
            Assert.Contains(expected, allowlist);
        }

        foreach (var dangerous in new[]
        {
            "DYLD_INSERT_LIBRARIES", "DYLD_LIBRARY_PATH", "LD_PRELOAD", "LD_LIBRARY_PATH",
            "BASH_ENV", "ENV", "ZDOTDIR", "SHELLOPTS", "NODE_OPTIONS",
            "PYTHONPATH", "PYTHONSTARTUP", "PSModulePath", "DOTNET_STARTUP_HOOKS"
        })
        {
            Assert.DoesNotContain(dangerous, allowlist);
        }

        Assert.DoesNotContain(allowlist, k => k.StartsWith("DYLD_", StringComparison.Ordinal) || k.StartsWith("LD_", StringComparison.Ordinal));

        // Explicit process environment wins, bounded-timeout interactive login shell (-ilc) with -lc fallback, NUL-delimited parsing.
        Assert.Contains("if (existing ?? \"\").isEmpty, let value = shellEnv[key], !value.isEmpty", swift);
        Assert.Contains("done.wait(timeout: .now() + timeoutSeconds)", swift);
        Assert.Contains("flag: \"-ilc\"", swift);
        Assert.Contains("flag: \"-lc\"", swift);
        Assert.Contains("process.arguments = [flag, command]", swift);
        Assert.Contains("payload.split(separator: 0x00)", swift);
        Assert.Contains("entry.firstIndex(of: 0x3D)", swift);
        Assert.Contains("allowedEnvKeySet.contains(key)", swift);
        Assert.DoesNotContain("print(env", swift);
        Assert.DoesNotContain("appendLog", swift.Substring(swift.IndexOf("enum HostEnvironment", StringComparison.Ordinal)));
    }
}
