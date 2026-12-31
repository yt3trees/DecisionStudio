import AppKit
import Darwin
import UserNotifications
import WebKit

final class AppDelegate: NSObject, NSApplicationDelegate, NSWindowDelegate, UNUserNotificationCenterDelegate {
    private static let releases = URL(string: "https://github.com/yt3trees/DecisionStudio/releases")!
    private let host = HostProcess()
    private let status = NSTextField(labelWithString: Strings.starting)
    private var window: NSWindow!
    private var page: PageController!
    private var quitting = false
    private var smokeTest: SmokeTest?
    private var instanceLockFD: Int32 = -1

    private let workspace = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        .appendingPathComponent("DecisionStudio/workspace", isDirectory: true)

    /// `UNUserNotificationCenter.current()` throws an Objective-C exception when run outside a `.app` bundle.
    private var notificationCenter: UNUserNotificationCenter? {
        guard Bundle.main.bundleIdentifier != nil, Bundle.main.bundleURL.pathExtension == "app" else { return nil }
        return UNUserNotificationCenter.current()
    }

    deinit {
        releaseInstanceLock()
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        guard acquireInstanceLock() else {
            handleAlreadyRunning()
            return
        }
        NSApp.mainMenu = MainMenu.build(target: self)
        notificationCenter?.delegate = self

        let args = CommandLine.arguments
        window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 1440, height: 900),
                          styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
        window.title = "Decision Studio"
        window.minSize = NSSize(width: 960, height: 600)
        window.isReleasedWhenClosed = false
        window.delegate = self
        window.tabbingMode = .disallowed
        window.center()
        window.setFrameAutosaveName("Main")

        page = PageController(window: window, host: host, devTools: args.contains("--devtools"))
        page.webView.pageZoom = savedZoom
        let content = NSView()
        window.contentView = content
        status.textColor = .secondaryLabelColor
        status.translatesAutoresizingMaskIntoConstraints = false
        content.addSubview(status)
        NSLayoutConstraint.activate([
            status.centerXAnchor.constraint(equalTo: content.centerXAnchor),
            status.centerYAnchor.constraint(equalTo: content.centerYAnchor)
        ])
        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)

        if let i = args.firstIndex(of: "--smoke-test"), i + 1 < args.count {
            smokeTest = SmokeTest(output: URL(fileURLWithPath: args[i + 1]), page: page, host: host, workspace: workspace)
        }
        startHost()
    }

    private func startHost() {
        host.onEvent = { [weak self] in self?.handle($0) }
        host.onExit = { [weak self] in self?.fail(self?.page.webView.superview == nil ? Strings.serverFailed : Strings.serverStopped) }
        let resources = Bundle.main.resourceURL!
        DispatchQueue.global(qos: .userInitiated).async { [self] in
            let environment = HostEnvironment.make()
            DispatchQueue.main.async {
                if self.quitting { return }
                do {
                    try self.host.start(
                        executable: resources.appendingPathComponent("app/Decision.Web"), workspace: self.workspace,
                        seed: resources.appendingPathComponent("seed"), port: UserDefaults.standard.integer(forKey: "port"),
                        environment: environment)
                } catch {
                    self.fail("\(Strings.serverFailed)\n\n\(error.localizedDescription)")
                }
            }
        }
    }

    private func handle(_ event: [String: Any]) {
        switch event["type"] as? String {
        case "listening":
            guard let text = event["url"] as? String, let url = URL(string: text) else { return }
            // The same port next time keeps the page's localStorage.
            UserDefaults.standard.set(url.port ?? 0, forKey: "port")
            let content = window.contentView!
            page.webView.frame = content.bounds
            page.webView.autoresizingMask = [.width, .height]
            content.addSubview(page.webView)
            window.makeFirstResponder(page.webView)
            page.onLoaded = { [weak self] in self?.smokeTest?.pageLoaded() }
            let token = event["token"] as? String
            page.load(url, token: token)
        case "running":
            let running = event["count"] as? Int ?? 0
            NSApp.dockTile.badgeLabel = running > 0 ? "…" : nil
        case "completed":
            notify(event)
        default:
            break
        }
    }

    private func fail(_ message: String) {
        if quitting { return }
        quitting = true
        if smokeTest != nil {
            print("SMOKE FAIL: \(message)")
            exit(1)
        }
        let alert = NSAlert()
        alert.alertStyle = .critical
        alert.messageText = message
        alert.informativeText = Strings.seeLog(host.logURL.path)
        alert.runModal()
        NSApp.terminate(nil)
    }

    // MARK: Single instance

    /// Acquires an exclusive non-blocking lock on `<workspace>/.instance.lock`.
    /// Returns false only when another instance already holds the lock.
    private func acquireInstanceLock() -> Bool {
        do {
            try FileManager.default.createDirectory(at: workspace, withIntermediateDirectories: true)
        } catch {
            return true
        }
        let lockURL = workspace.appendingPathComponent(".instance.lock")
        let fd = open(lockURL.path, O_CREAT | O_RDWR | O_CLOEXEC, mode_t(0o600))
        guard fd >= 0 else { return true }
        if flock(fd, LOCK_EX | LOCK_NB) != 0 {
            let err = errno
            close(fd)
            return err != EWOULDBLOCK && err != EAGAIN
        }
        instanceLockFD = fd
        return true
    }

    private func releaseInstanceLock() {
        guard instanceLockFD >= 0 else { return }
        _ = flock(instanceLockFD, LOCK_UN)
        close(instanceLockFD)
        instanceLockFD = -1
    }

    private func handleAlreadyRunning() {
        let selfPID = ProcessInfo.processInfo.processIdentifier
        if let bundleID = Bundle.main.bundleIdentifier,
           let existing = NSRunningApplication.runningApplications(withBundleIdentifier: bundleID)
               .first(where: { $0.processIdentifier != selfPID }),
           existing.activate() {
            exit(0)
        }
        let alert = NSAlert()
        alert.alertStyle = .informational
        alert.messageText = Strings.alreadyRunningTitle
        alert.informativeText = Strings.alreadyRunningBody
        alert.addButton(withTitle: Strings.ok)
        alert.runModal()
        exit(0)
    }

    // MARK: Notifications

    private func notify(_ event: [String: Any]) {
        // A scheduled run has no progress on screen, so report it even while the window is in front.
        let scheduled = event["scheduled"] as? Bool ?? false
        if NSApp.isActive && !scheduled { return }
        if !NSApp.isActive, event["running"] as? Int == 0, let state = event["state"] as? String, state != "done" {
            NSApp.dockTile.badgeLabel = "!"
            if state == "waiting" { NSApp.requestUserAttention(.informationalRequest) }
        }
        guard let center = notificationCenter else { return }
        let content = UNMutableNotificationContent()
        content.title = event["title"] as? String ?? ""
        content.body = event["body"] as? String ?? ""
        content.sound = .default
        center.requestAuthorization(options: [.alert, .sound]) { [weak self] granted, error in
            if let error {
                self?.host.appendLog("Notification authorization failed: \(error.localizedDescription)")
            }
            guard granted else { return }
            center.add(UNNotificationRequest(identifier: UUID().uuidString, content: content, trigger: nil)) { error in
                if let error {
                    self?.host.appendLog("Notification delivery failed: \(error.localizedDescription)")
                }
            }
        }
    }

    func userNotificationCenter(_ center: UNUserNotificationCenter, willPresent notification: UNNotification,
                                withCompletionHandler completionHandler: @escaping (UNNotificationPresentationOptions) -> Void) {
        completionHandler([.banner, .list, .sound])
    }

    func userNotificationCenter(_ center: UNUserNotificationCenter, didReceive response: UNNotificationResponse,
                                withCompletionHandler completionHandler: @escaping () -> Void) {
        DispatchQueue.main.async {
            self.showWindow()
            completionHandler()
        }
    }

    func applicationDidBecomeActive(_ notification: Notification) {
        if NSApp.dockTile.badgeLabel == "!" { NSApp.dockTile.badgeLabel = nil }
    }

    private func showWindow() {
        if window.isMiniaturized { window.deminiaturize(nil) }
        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    // MARK: Closing

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        showWindow()
        return false
    }

    // The window is the app: closing it quits, after the same check.
    func windowShouldClose(_ sender: NSWindow) -> Bool {
        NSApp.terminate(nil)
        return false
    }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        if quitting || page.webView.superview == nil {
            stopHost()
            return .terminateLater
        }
        page.checkUnsaved { dirty in
            if dirty && !PageController.confirm(Strings.unsavedTitle, Strings.unsavedOnClose, action: Strings.quitAnyway) {
                NSApp.reply(toApplicationShouldTerminate: false)
            } else {
                self.stopHost()
            }
        }
        return .terminateLater
    }

    private func stopHost() {
        quitting = true
        window.orderOut(nil)
        host.stop { [weak self] in
            self?.releaseInstanceLock()
            // Never answer before applicationShouldTerminate has returned.
            DispatchQueue.main.async { NSApp.reply(toApplicationShouldTerminate: true) }
        }
    }

    // MARK: Menu actions

    @objc func sendCommand(_ sender: NSMenuItem) {
        guard let command = sender.representedObject as? String else { return }
        page.send(["command": command])
    }

    @objc func performUndo(_ sender: Any?) { page.performEditHistory(redo: false) }
    @objc func performRedo(_ sender: Any?) { page.performEditHistory(redo: true) }
    @objc func openReleases(_ sender: Any?) { PageController.openExternal(Self.releases) }
    @objc func openWorkspace(_ sender: Any?) { NSWorkspace.shared.open(workspace) }
    @objc func reloadPage(_ sender: Any?) { page.reload() }
    @objc func zoomIn(_ sender: Any?) { setZoom(page.webView.pageZoom + 0.1) }
    @objc func zoomOut(_ sender: Any?) { setZoom(page.webView.pageZoom - 0.1) }
    @objc func zoomReset(_ sender: Any?) { setZoom(1) }

    private var savedZoom: CGFloat {
        let zoom = UserDefaults.standard.double(forKey: "zoom")
        return zoom >= 0.5 && zoom <= 2 ? zoom : 1
    }

    private func setZoom(_ zoom: CGFloat) {
        let value = min(2, max(0.5, (zoom * 100).rounded() / 100))
        page.webView.pageZoom = value
        UserDefaults.standard.set(Double(value), forKey: "zoom")
    }
}
