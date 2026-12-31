import AppKit
import WebKit

/// `DecisionStudio --smoke-test shot.png`: opens the real app, checks the page and both bridges, saves a picture and quits.
/// CI runs it on every build, because nothing else exercises the Mac shell.
final class SmokeTest {
    private let output: URL
    private let page: PageController
    private let host: HostProcess
    private let workspace: URL
    private var started = false

    init(output: URL, page: PageController, host: HostProcess, workspace: URL) {
        self.output = output
        self.page = page
        self.host = host
        self.workspace = workspace
        DispatchQueue.main.asyncAfter(deadline: .now() + 90) { self.fail("timed out") }
    }

    func pageLoaded() {
        if started { return }
        started = true
        let script = """
        for (let i = 0; i < 200 && !(typeof state === 'object' && state.meta && window.decisionPipelineUpdateState); i++)
          await new Promise(r => setTimeout(r, 100));
        const bridge = await desktopRequest('smoke').then(() => 'no error', e => e.message);
        return { ready: !!state.meta, desktop: isDesktop, bridge, profiles: state.meta?.profilesDir ?? '', shortcut: t('sidebar.closeTitle') };
        """
        page.webView.callAsyncJavaScript(script, arguments: [:], in: nil, in: .page) { result in
            guard case .success(let value) = result, let info = value as? [String: Any] else { return self.fail("page: \(result)") }
            print("SMOKE page: \(info)")
            guard info["ready"] as? Bool == true, info["desktop"] as? Bool == true, info["bridge"] as? String == "Unknown request: smoke",
                  (info["profiles"] as? String)?.hasPrefix(self.workspace.path) == true,
                  (info["shortcut"] as? String)?.contains("Cmd+B") == true else { return self.fail("unexpected page state") }
            self.checkFiles()
        }
    }

    private func checkFiles() {
        let file = workspace.appendingPathComponent("history/mac-samples.json")
        host.readFiles([file.path]) { answer in
            guard let item = (answer["result"] as? [[String: Any]])?.first,
                  item["name"] as? String == "mac-samples.json",
                  let text = item["text"] as? String,
                  let data = text.data(using: .utf8),
                  let samples = (try? JSONSerialization.jsonObject(with: data)) as? [String: String],
                  !samples.isEmpty else { return self.fail("readFiles: \(answer)") }
            print("SMOKE files: ok (\(samples.count) sample entries)")
            // Give the first screen a moment to finish its animations.
            DispatchQueue.main.asyncAfter(deadline: .now() + 2) { self.snapshot() }
        }
    }

    private func snapshot() {
        page.webView.takeSnapshot(with: nil) { image, error in
            guard let tiff = image?.tiffRepresentation,
                  let png = NSBitmapImageRep(data: tiff)?.representation(using: .png, properties: [:]),
                  png.count > 1000,
                  (try? png.write(to: self.output)) != nil else { return self.fail("snapshot: \(String(describing: error))") }
            print("SMOKE OK")
            // Quitting the normal way also checks that the server stops; a hang ends in the timeout above.
            NSApp.terminate(nil)
        }
    }

    private func fail(_ message: String) {
        print("SMOKE FAIL: \(message)")
        exit(1)
    }
}
