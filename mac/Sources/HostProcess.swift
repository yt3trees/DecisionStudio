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

    func start(executable: URL, workspace: URL, seed: URL, port: Int, environment: [String: String]) throws {
        let files = FileManager.default
        try files.createDirectory(at: workspace, withIntermediateDirectories: true)
        try files.createDirectory(at: logURL.deletingLastPathComponent(), withIntermediateDirectories: true)
        files.createFile(atPath: logURL.path, contents: nil)
        log = try FileHandle(forWritingTo: logURL)

        process.executableURL = executable
        process.arguments = ["--desktop-host", "--port", String(port), "--seed", seed.path]
        process.currentDirectoryURL = workspace
        process.environment = environment
        process.standardInput = input
        process.standardOutput = output
        process.standardError = errorOutput
        process.terminationHandler = { [weak self] _ in
            DispatchQueue.main.async { self?.onExit?() }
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
        replies[id] = reply
        guard var line = try? JSONSerialization.data(withJSONObject: ["id": id, "type": "readFiles", "paths": paths]) else { return }
        line.append(0x0A)
        writeQueue.async { [input] in try? input.fileHandleForWriting.write(contentsOf: line) }
    }

    /// Asks the server to stop and calls back once it is gone; after 8 seconds it is killed.
    func stop(_ completion: @escaping () -> Void) {
        onExit = nil
        guard process.isRunning else { return completion() }
        writeQueue.async { [input] in try? input.fileHandleForWriting.close() }
        DispatchQueue.global().async { [process] in
            let deadline = Date().addingTimeInterval(8)
            while process.isRunning && Date() < deadline { usleep(50_000) }
            if process.isRunning {
                let pid = process.processIdentifier
                if pid > 0 {
                    if kill(-pid, SIGKILL) != 0 {
                        kill(pid, SIGKILL)
                    }
                }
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
    /// Apps started from Finder get a bare PATH, which misses Homebrew (pwsh, python3) and the claude CLI.
    static func make() -> [String: String] {
        var env = ProcessInfo.processInfo.environment
        let home = NSHomeDirectory()
        var paths = (loginShellPath(env["SHELL"] ?? "/bin/zsh") ?? env["PATH"] ?? "").split(separator: ":").map(String.init)
        for extra in ["/opt/homebrew/bin", "/usr/local/bin", "\(home)/.local/bin", "/usr/bin", "/bin", "/usr/sbin", "/sbin"]
        where !paths.contains(extra) {
            paths.append(extra)
        }
        env["PATH"] = paths.joined(separator: ":")
        // Decides the language of the server's messages, and makes scripts print UTF-8.
        env["LANG"] = Strings.isJapanese ? "ja_JP.UTF-8" : "en_US.UTF-8"
        return env
    }

    private static func loginShellPath(_ shell: String) -> String? {
        let mark = "__DECISION_PATH__"
        let process = Process()
        let output = Pipe()
        process.executableURL = URL(fileURLWithPath: shell)
        process.arguments = ["-lc", "echo; echo \(mark); /usr/bin/printenv PATH; echo \(mark)"]
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        guard (try? process.run()) != nil else { return nil }

        // A profile that waits for something must not keep the app from starting.
        var data = Data()
        let done = DispatchSemaphore(value: 0)
        DispatchQueue.global().async {
            data = output.fileHandleForReading.readDataToEndOfFile()
            done.signal()
        }
        guard done.wait(timeout: .now() + 4) == .success else {
            process.terminate()
            let deadline = Date().addingTimeInterval(0.2)
            while process.isRunning && Date() < deadline { usleep(20_000) }
            if process.isRunning {
                let pid = process.processIdentifier
                if pid > 0 { kill(pid, SIGKILL) }
            }
            return nil
        }
        let parts = String(decoding: data, as: UTF8.self).components(separatedBy: mark)
        guard parts.count >= 3 else { return nil }
        let path = parts[1].trimmingCharacters(in: .whitespacesAndNewlines)
        return path.isEmpty ? nil : path
    }
}
