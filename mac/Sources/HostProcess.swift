import Darwin
import Foundation

/// The bundled web server (Decision.Web --desktop-host). It exits by itself when its stdin closes, so it never outlives the app.
final class HostProcess {
    private static let prefix = Data("@decision ".utf8)

    /// Both are called on the main queue.
    var onEvent: (([String: Any]) -> Void)?
    var onExit: (() -> Void)?

    let logURL = FileManager.default.urls(for: .libraryDirectory, in: .userDomainMask)[0]
        .appendingPathComponent("Logs/DecisionStudio/server.log")

    private let process = Process()
    private let input = Pipe()
    private let output = Pipe()
    private let errorOutput = Pipe()
    private let writeQueue = DispatchQueue(label: "decision.host.write")
    private let logQueue = DispatchQueue(label: "decision.host.log")
    private var buffer = Data()
    private var searched = 0
    private var log: FileHandle?
    private var nextId = 0
    private var replies: [Int: ([String: Any]) -> Void] = [:]

    var isRunning: Bool { process.isRunning }

    func appendLog(_ text: String) {
        appendLogData(Data((text.hasSuffix("\n") ? text : text + "\n").utf8))
    }

    func appendLogData(_ data: Data) {
        guard !data.isEmpty else { return }
        logQueue.async { [weak self] in
            try? self?.log?.write(contentsOf: data)
        }
    }

    static func excludeFromBackup(_ url: URL) {
        var target = url
        var values = URLResourceValues()
        values.isExcludedFromBackup = true
        try? target.setResourceValues(values)
    }

    func start(executable: URL, workspace: URL, seed: URL, port: Int, environment: [String: String]) throws {
        let files = FileManager.default
        let dirAttrs: [FileAttributeKey: Any] = [.posixPermissions: 0o700]
        let fileAttrs: [FileAttributeKey: Any] = [.posixPermissions: 0o600]
        try files.createDirectory(at: workspace, withIntermediateDirectories: true, attributes: dirAttrs)
        try? files.setAttributes(dirAttrs, ofItemAtPath: workspace.path)
        let logDir = logURL.deletingLastPathComponent()
        try files.createDirectory(at: logDir, withIntermediateDirectories: true, attributes: dirAttrs)
        try? files.setAttributes(dirAttrs, ofItemAtPath: logDir.path)
        files.createFile(atPath: logURL.path, contents: nil, attributes: fileAttrs)
        try? files.setAttributes(fileAttrs, ofItemAtPath: logURL.path)
        Self.excludeFromBackup(logDir)
        Self.excludeFromBackup(logURL)
        let historyDir = workspace.appendingPathComponent("history", isDirectory: true)
        for cacheName in ["ocr-cache", "quick-input"] {
            let cacheURL = historyDir.appendingPathComponent(cacheName, isDirectory: true)
            try? files.createDirectory(at: cacheURL, withIntermediateDirectories: true, attributes: dirAttrs)
            Self.excludeFromBackup(cacheURL)
        }
        for guardEndpoint in [
            workspace.appendingPathComponent("guard-endpoint.json"),
            workspace.deletingLastPathComponent().appendingPathComponent("guard-endpoint.json")
        ] where files.fileExists(atPath: guardEndpoint.path) {
            Self.excludeFromBackup(guardEndpoint)
        }
        log = try FileHandle(forWritingTo: logURL)

        process.executableURL = executable
        process.arguments = ["--desktop-host", "--port", String(port), "--seed", seed.path]
        process.currentDirectoryURL = workspace
        process.environment = environment
        process.standardInput = input
        process.standardOutput = output
        process.standardError = errorOutput
        process.terminationHandler = { [weak self] _ in
            DispatchQueue.main.async {
                guard let self else { return }
                self.failPendingReplies("The internal server stopped.")
                self.onExit?()
            }
        }
        errorOutput.fileHandleForReading.readabilityHandler = { [weak self] handle in
            let data = handle.availableData
            if data.isEmpty {
                handle.readabilityHandler = nil
            } else {
                self?.appendLogData(data)
            }
        }
        output.fileHandleForReading.readabilityHandler = { [weak self] handle in
            let data = handle.availableData
            if data.isEmpty {
                self?.flushBuffer()
                handle.readabilityHandler = nil
            } else {
                self?.consume(data)
            }
        }
        try process.run()
    }

    /// Reads files through the server, which knows Word, PDF and Excel. The reply has `result` or `error`.
    func readFiles(_ paths: [String], reply: @escaping ([String: Any]) -> Void) {
        nextId += 1
        let id = nextId
        guard process.isRunning else {
            reply(["type": "reply", "id": id, "error": "The internal server is not running."])
            return
        }
        guard var line = try? JSONSerialization.data(withJSONObject: ["id": id, "type": "readFiles", "paths": paths]) else {
            reply(["type": "reply", "id": id, "error": "Could not encode file request."])
            return
        }
        replies[id] = reply
        line.append(0x0A)
        writeQueue.async { [weak self, input] in
            do {
                try input.fileHandleForWriting.write(contentsOf: line)
            } catch {
                DispatchQueue.main.async {
                    self?.replies.removeValue(forKey: id)?(["type": "reply", "id": id, "error": error.localizedDescription])
                }
            }
        }
    }

    private func failPendingReplies(_ message: String) {
        guard !replies.isEmpty else { return }
        let pending = replies
        replies.removeAll()
        for (id, callback) in pending {
            callback(["type": "reply", "id": id, "error": message])
        }
    }

    /// Asks the server to stop and calls back once it is gone; after 8 seconds it is killed.
    func stop(_ completion: @escaping () -> Void) {
        onExit = nil
        failPendingReplies("The internal server stopped.")
        guard process.isRunning else { return completion() }
        writeQueue.async { [input] in try? input.fileHandleForWriting.close() }
        DispatchQueue.global().async { [process] in
            let pid = process.processIdentifier
            let deadline = Date().addingTimeInterval(8)
            while process.isRunning && Date() < deadline { usleep(50_000) }
            if process.isRunning {
                if pid > 0 {
                    if kill(-pid, SIGKILL) != 0 {
                        kill(pid, SIGKILL)
                    }
                }
            } else if pid > 0 {
                // Reap any lingering descendant processes in the host's process group after clean exit.
                _ = kill(-pid, SIGKILL)
            }
            DispatchQueue.main.async(execute: completion)
        }
    }

    // Runs on the pipe's own serial queue.
    private func consume(_ data: Data) {
        buffer.append(data)
        while let end = buffer[(buffer.startIndex + searched)...].firstIndex(of: 0x0A) {
            let line = Data(buffer[buffer.startIndex..<end])
            buffer = Data(buffer[(end + 1)...])
            searched = 0
            handle(line)
        }
        searched = buffer.count
    }

    // Runs on the stdout pipe's own serial queue when EOF arrives.
    private func flushBuffer() {
        guard !buffer.isEmpty else { return }
        let line = buffer
        buffer = Data()
        searched = 0
        handle(line)
    }

    private func handle(_ line: Data) {
        guard line.starts(with: Self.prefix),
              let message = (try? JSONSerialization.jsonObject(with: line.dropFirst(Self.prefix.count))) as? [String: Any]
        else {
            appendLogData(line + Data([0x0A]))
            return
        }
        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            if message["type"] as? String == "reply", let id = message["id"] as? Int {
                self.replies.removeValue(forKey: id)?(message)
            } else {
                self.onEvent?(message)
            }
        }
    }
}

enum HostEnvironment {
    /// Variables imported from the user's login shell when launched from Finder/Dock.
    /// Strict allowlist: never import loader/interpreter injection vars (DYLD_*, LD_*, NODE_OPTIONS, BASH_ENV, etc.).
    static let allowedEnvKeys: [String] = [
        "PATH",
        // Proxy
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY", "FTP_PROXY",
        "http_proxy", "https_proxy", "all_proxy", "no_proxy", "ftp_proxy",
        // Custom root CA bundles
        "SSL_CERT_FILE", "SSL_CERT_DIR", "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE",
        "NODE_EXTRA_CA_CERTS", "PIP_CERT",
        // AI / Decision Studio provider keys and endpoints
        "OPENAI_API_KEY", "OPENAI_BASE_URL", "OPENAI_MODEL",
        "AZURE_OPENAI_API_KEY", "AZURE_OPENAI_ENDPOINT",
        "TYPESAFE_API_KEY", "TYPESAFE_BASE_URL",
        "ANTHROPIC_API_KEY", "ANTHROPIC_BASE_URL", "ANTHROPIC_AUTH_TOKEN",
        "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY",
        "DECISION_CLAUDE_PATH",
        "GH_TOKEN", "GITHUB_TOKEN", "COPILOT_GITHUB_TOKEN", "COPILOT_HOME"
    ]

    private static let allowedEnvKeySet = Set(allowedEnvKeys)
    private static let startMarker = "__DECISION_ENV_START__"
    private static let endMarker = "__DECISION_ENV_END__"

    /// Apps started from Finder get a bare environment, missing Homebrew/CLI PATH, corporate proxies, custom CAs, and API keys.
    static func make() -> [String: String] {
        var env = ProcessInfo.processInfo.environment
        let rawShell = (env["SHELL"] ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        let shellEnv = loginShellEnvironment(rawShell.isEmpty ? "/bin/zsh" : rawShell)
        let home = NSHomeDirectory()
        var paths = (shellEnv["PATH"] ?? env["PATH"] ?? "").split(separator: ":").map(String.init)
        for extra in ["/opt/homebrew/bin", "/usr/local/bin", "\(home)/.local/bin", "/usr/bin", "/bin", "/usr/sbin", "/sbin"]
        where !paths.contains(extra) {
            paths.append(extra)
        }
        env["PATH"] = paths.joined(separator: ":")
        for key in allowedEnvKeys where key != "PATH" {
            let existing = env[key]
            if (existing ?? "").isEmpty, let value = shellEnv[key], !value.isEmpty {
                env[key] = value
            }
        }
        // Decides the language of the server's messages, and makes scripts print UTF-8.
        env["LANG"] = Strings.isJapanese ? "ja_JP.UTF-8" : "en_US.UTF-8"
        return env
    }

    static func parseShellEnvironment(_ data: Data) -> [String: String] {
        let startBytes = Data("\0\(startMarker)\0".utf8)
        let endBytes = Data("\(endMarker)\0".utf8)
        guard let startRange = data.range(of: startBytes, options: .backwards),
              let endRange = data.range(of: endBytes, in: startRange.upperBound..<data.endIndex)
        else { return [:] }

        let payload = data[startRange.upperBound..<endRange.lowerBound]
        var result: [String: String] = [:]
        for entry in payload.split(separator: 0x00) {
            guard let eq = entry.firstIndex(of: 0x3D) else { continue }
            let key = String(decoding: entry[entry.startIndex..<eq], as: UTF8.self)
            let value = String(decoding: entry[entry.index(after: eq)...], as: UTF8.self)
            if allowedEnvKeySet.contains(key), !value.isEmpty {
                result[key] = value
            }
        }
        return result
    }

    private static func loginShellEnvironment(_ shell: String) -> [String: String] {
        let keyList = allowedEnvKeys.joined(separator: " ")
        // Run via /bin/sh -c so the extraction loop works even when the user's login shell is fish or tcsh.
        let inner = "/usr/bin/printf \"\\0\(startMarker)\\0\"; " +
            "for __ds_k in \(keyList); do " +
            "__ds_v=$(/usr/bin/printenv \"$__ds_k\" 2>/dev/null) " +
            "&& /usr/bin/printf \"%s=%s\\0\" \"$__ds_k\" \"$__ds_v\"; " +
            "done; " +
            "/usr/bin/printf \"\(endMarker)\\0\""
        let command = "/bin/sh -c '\(inner)'"

        // Try interactive login shell first so exports in ~/.zshrc (not only ~/.zprofile) are inherited;
        // fall back to non-interactive login shell, then plain -c (required by tcsh/csh which reject -ilc/-lc).
        let interactive = runLoginShell(shell, flag: "-ilc", command: command, timeoutSeconds: 3)
        if !interactive.isEmpty {
            return interactive
        }
        let nonInteractive = runLoginShell(shell, flag: "-lc", command: command, timeoutSeconds: 2)
        if !nonInteractive.isEmpty {
            return nonInteractive
        }
        return runLoginShell(shell, flag: "-c", command: command, timeoutSeconds: 2)
    }

    private static func runLoginShell(_ shell: String, flag: String, command: String, timeoutSeconds: Double) -> [String: String] {
        let process = Process()
        let output = Pipe()
        process.executableURL = URL(fileURLWithPath: shell)
        process.arguments = [flag, command]
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        guard (try? process.run()) != nil else { return [:] }

        // A profile that waits for something must not keep the app from starting.
        var data = Data()
        let done = DispatchSemaphore(value: 0)
        DispatchQueue.global().async {
            data = output.fileHandleForReading.readDataToEndOfFile()
            done.signal()
        }
        guard done.wait(timeout: .now() + timeoutSeconds) == .success else {
            process.terminate()
            let deadline = Date().addingTimeInterval(0.2)
            while process.isRunning && Date() < deadline { usleep(20_000) }
            if process.isRunning {
                let pid = process.processIdentifier
                if pid > 0 { kill(pid, SIGKILL) }
            }
            return [:]
        }
        return parseShellEnvironment(data)
    }
}
