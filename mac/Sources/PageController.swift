import AppKit
import UniformTypeIdentifiers
import WebKit

/// The web view and everything the page asks of the Mac: native dialogs, downloads, links and reload checks.
final class PageController: NSObject, WKNavigationDelegate, WKUIDelegate, WKScriptMessageHandler, WKDownloadDelegate {
    private static let handlerName = "decisionDesktop"

    let webView: WKWebView
    var onLoaded: (() -> Void)?
    private weak var window: NSWindow?
    private let host: HostProcess
    private var baseURL: URL?
    private var reloadConfirmed = false

    init(window: NSWindow, host: HostProcess, devTools: Bool) {
        self.window = window
        self.host = host
        webView = WKWebView(frame: .zero, configuration: WKWebViewConfiguration())
        super.init()
        webView.navigationDelegate = self
        webView.uiDelegate = self
        webView.allowsMagnification = false
        if #available(macOS 13.3, *) { webView.isInspectable = devTools }
        webView.configuration.userContentController.add(self, name: Self.handlerName)
    }

    func load(_ url: URL) {
        baseURL = url
        // The page talks to the Windows shell through window.chrome.webview; this gives it the same interface here.
        let bridge = """
        (() => {
          if (location.hostname !== '\(url.host ?? "")' || location.port !== '\(url.port ?? 0)') return;
          const target = new EventTarget();
          window.__decisionDesktopReceive = data => { target.dispatchEvent(new MessageEvent('message', { data })); };
          window.chrome = { ...window.chrome, webview: {
            postMessage: m => window.webkit.messageHandlers.\(Self.handlerName).postMessage(JSON.parse(JSON.stringify(m))),
            addEventListener: (type, fn) => target.addEventListener(type, fn),
            removeEventListener: (type, fn) => target.removeEventListener(type, fn)
          } };
        })();
        """
        webView.configuration.userContentController.addUserScript(
            WKUserScript(source: bridge, injectionTime: .atDocumentStart, forMainFrameOnly: true))
        // A cached page from an earlier version must not hide an update.
        WKWebsiteDataStore.default().removeData(
            ofTypes: [WKWebsiteDataTypeDiskCache, WKWebsiteDataTypeMemoryCache], modifiedSince: .distantPast
        ) { [webView] in
            webView.load(URLRequest(url: url))
        }
    }

    func send(_ message: [String: Any]) {
        webView.callAsyncJavaScript(
            "window.__decisionDesktopReceive?.(message)", arguments: ["message": message], in: nil, in: .page, completionHandler: nil)
    }

    func reload() { webView.reload() }

    /// A page that does not answer within 3 seconds counts as having nothing to save.
    func checkUnsaved(_ completion: @escaping (Bool) -> Void) {
        var answered = false
        let answer: (Bool) -> Void = { dirty in
            if answered { return }
            answered = true
            completion(dirty)
        }
        webView.evaluateJavaScript("!!(state.dirty || window.decisionPipelineUpdateState().dirty)") { value, _ in
            answer(value as? Bool ?? false)
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 3) { answer(false) }
    }

    static func confirm(_ title: String, _ text: String, action: String) -> Bool {
        let alert = NSAlert()
        alert.alertStyle = .warning
        alert.messageText = title
        alert.informativeText = text
        // The first button is the default one, so Return keeps the edits.
        alert.addButton(withTitle: Strings.cancel)
        alert.addButton(withTitle: action).hasDestructiveAction = true
        return alert.runModal() == .alertSecondButtonReturn
    }

    static func openExternal(_ url: URL?) {
        guard let url, let scheme = url.scheme?.lowercased(), scheme == "http" || scheme == "https", url.host?.isEmpty == false else { return }
        NSWorkspace.shared.open(url)
    }

    private func isAppURL(_ url: URL) -> Bool {
        if ["about", "blob", "data"].contains(url.scheme?.lowercased() ?? "") { return true }
        return url.scheme == baseURL?.scheme && url.host == baseURL?.host && url.port == baseURL?.port
    }

    // MARK: Requests from the page

    func userContentController(_ controller: WKUserContentController, didReceive message: WKScriptMessage) {
        let origin = message.frameInfo.securityOrigin
        guard message.frameInfo.isMainFrame, origin.host == baseURL?.host, origin.port == baseURL?.port,
              let request = message.body as? [String: Any], let id = request["id"] as? Int else { return }
        let initial = request["initial"] as? String

        switch request["type"] as? String {
        case "openFiles":
            let multiple = request["multiple"] as? Bool ?? false
            let panel = NSOpenPanel()
            panel.message = multiple ? Strings.selectFiles : Strings.selectFile
            panel.allowsMultipleSelection = multiple
            show(panel) { urls in
                guard let urls else { return self.reply(id, result: NSNull()) }
                self.host.readFiles(urls.map(\.path)) { answer in
                    if let error = answer["error"] as? String {
                        self.send(["id": id, "error": error])
                    } else {
                        self.reply(id, result: answer["result"] ?? NSNull())
                    }
                }
            }
        case "pickFolder":
            let allowNew = request["allowNewFolder"] as? Bool ?? false
            let title = request["title"] as? String ?? ""
            let panel = NSOpenPanel()
            panel.canChooseFiles = false
            panel.canChooseDirectories = true
            panel.canCreateDirectories = allowNew
            panel.message = !title.isEmpty ? title : allowNew ? Strings.selectProfilesFolder : Strings.selectFolder
            show(panel, initial: initial) { self.reply(id, result: $0?.first?.path ?? NSNull()) }
        case "pickWorkbook":
            let panel = NSOpenPanel()
            panel.message = Strings.selectWorkbook
            panel.allowedContentTypes = ["xlsx", "xlsm"].compactMap { UTType(filenameExtension: $0) }
            show(panel, initial: initial) { self.reply(id, result: $0?.first?.path ?? NSNull()) }
        default:
            send(["id": id, "error": "Unknown request: \(request["type"] ?? "")"])
        }
    }

    private func reply(_ id: Int, result: Any) { send(["id": id, "result": result]) }

    private func show(_ panel: NSOpenPanel, initial: String? = nil, then: @escaping ([URL]?) -> Void) {
        if let initial, !initial.isEmpty {
            var isDirectory: ObjCBool = false
            if FileManager.default.fileExists(atPath: initial, isDirectory: &isDirectory), isDirectory.boolValue {
                panel.directoryURL = URL(fileURLWithPath: initial, isDirectory: true)
            }
        }
        guard let window else { return then(nil) }
        panel.beginSheetModal(for: window) { then($0 == .OK ? panel.urls : nil) }
    }

    // MARK: Navigation

    func webView(_ webView: WKWebView, decidePolicyFor action: WKNavigationAction,
                 decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        guard let url = action.request.url else { return decisionHandler(.cancel) }
        // A nil target is a new window; createWebViewWith below sends it to the browser.
        guard action.targetFrame?.isMainFrame != false else { return decisionHandler(.allow) }
        if action.shouldPerformDownload { return decisionHandler(isAppURL(url) ? .download : .cancel) }
        if action.targetFrame == nil { return decisionHandler(.allow) }
        guard isAppURL(url) else {
            decisionHandler(.cancel)
            return Self.openExternal(url)
        }
        guard action.navigationType == .reload, !reloadConfirmed else {
            reloadConfirmed = false
            return decisionHandler(.allow)
        }
        // WebKit does not show the page's own "unsaved changes" question.
        checkUnsaved { dirty in
            let go = !dirty || Self.confirm(Strings.unsavedTitle, Strings.unsavedOnReload, action: Strings.reloadAnyway)
            decisionHandler(go ? .allow : .cancel)
        }
    }

    func webView(_ webView: WKWebView, decidePolicyFor response: WKNavigationResponse,
                 decisionHandler: @escaping (WKNavigationResponsePolicy) -> Void) {
        let disposition = (response.response as? HTTPURLResponse)?.value(forHTTPHeaderField: "Content-Disposition") ?? ""
        let download = !response.canShowMIMEType || disposition.lowercased().hasPrefix("attachment")
        decisionHandler(download ? .download : .allow)
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) { onLoaded?() }

    // The page process can be ended by the system under memory pressure; without this the window stays blank.
    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) {
        reloadConfirmed = true
        webView.reload()
    }

    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration,
                 for action: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? {
        Self.openExternal(action.request.url)
        return nil
    }

    // MARK: Downloads

    func webView(_ webView: WKWebView, navigationAction: WKNavigationAction, didBecome download: WKDownload) { download.delegate = self }
    func webView(_ webView: WKWebView, navigationResponse: WKNavigationResponse, didBecome download: WKDownload) { download.delegate = self }

    func download(_ download: WKDownload, decideDestinationUsing response: URLResponse, suggestedFilename: String,
                  completionHandler: @escaping (URL?) -> Void) {
        guard let window else { return completionHandler(nil) }
        let panel = NSSavePanel()
        panel.nameFieldStringValue = suggestedFilename
        panel.directoryURL = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first
        panel.beginSheetModal(for: window) { response in
            guard response == .OK, let url = panel.url else { return completionHandler(nil) }
            // The panel has already asked about replacing; WebKit refuses to write over an existing file.
            try? FileManager.default.removeItem(at: url)
            completionHandler(url)
        }
    }

    func download(_ download: WKDownload, didFailWithError error: Error, resumeData: Data?) {
        if (error as NSError).code == NSURLErrorCancelled { return }
        let alert = NSAlert()
        alert.messageText = Strings.downloadFailed
        alert.informativeText = error.localizedDescription
        alert.runModal()
    }

    // MARK: Dialogs the page opens

    func webView(_ webView: WKWebView, runJavaScriptAlertPanelWithMessage message: String, initiatedByFrame frame: WKFrameInfo,
                 completionHandler: @escaping () -> Void) {
        let alert = NSAlert()
        alert.messageText = message
        alert.runModal()
        completionHandler()
    }

    func webView(_ webView: WKWebView, runJavaScriptConfirmPanelWithMessage message: String, initiatedByFrame frame: WKFrameInfo,
                 completionHandler: @escaping (Bool) -> Void) {
        let alert = NSAlert()
        alert.messageText = message
        alert.addButton(withTitle: Strings.ok)
        alert.addButton(withTitle: Strings.cancel)
        completionHandler(alert.runModal() == .alertFirstButtonReturn)
    }

    func webView(_ webView: WKWebView, runOpenPanelWith parameters: WKOpenPanelParameters, initiatedByFrame frame: WKFrameInfo,
                 completionHandler: @escaping ([URL]?) -> Void) {
        let panel = NSOpenPanel()
        panel.allowsMultipleSelection = parameters.allowsMultipleSelection
        panel.canChooseDirectories = parameters.allowsDirectories
        panel.canChooseFiles = !parameters.allowsDirectories
        show(panel, then: completionHandler)
    }
}
