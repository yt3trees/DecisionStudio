import AppKit

/// The same commands as the Windows menu, arranged the Mac way. The page sees the keys first and handles them itself;
/// the menu acts when the page does not have the focus.
enum MainMenu {
    private static func l(_ en: String, _ ja: String) -> String { Strings.l(en, ja) }

    static func build(target: AppDelegate) -> NSMenu {
        let main = NSMenu()

        func menu(_ title: String, _ items: [NSMenuItem]) -> NSMenu {
            let menu = NSMenu(title: title)
            items.forEach(menu.addItem)
            let root = NSMenuItem(title: title, action: nil, keyEquivalent: "")
            root.submenu = menu
            main.addItem(root)
            return menu
        }
        func command(_ title: String, _ name: String, _ key: String = "", _ modifiers: NSEvent.ModifierFlags = .command) -> NSMenuItem {
            let item = NSMenuItem(title: title, action: #selector(AppDelegate.sendCommand(_:)), keyEquivalent: key)
            item.keyEquivalentModifierMask = modifiers
            item.representedObject = name
            item.target = target
            return item
        }
        func own(_ title: String, _ action: Selector, _ key: String = "", _ modifiers: NSEvent.ModifierFlags = .command) -> NSMenuItem {
            let item = NSMenuItem(title: title, action: action, keyEquivalent: key)
            item.keyEquivalentModifierMask = modifiers
            item.target = target
            return item
        }
        // No target: goes to whatever has the focus.
        func system(_ title: String, _ action: Selector, _ key: String = "", _ modifiers: NSEvent.ModifierFlags = .command) -> NSMenuItem {
            let item = NSMenuItem(title: title, action: action, keyEquivalent: key)
            item.keyEquivalentModifierMask = modifiers
            return item
        }

        let services = NSMenuItem(title: l("Services", "サービス"), action: nil, keyEquivalent: "")
        services.submenu = NSMenu()
        NSApp.servicesMenu = services.submenu

        _ = menu("Decision Studio", [
            system(l("About Decision Studio", "Decision Studio について"), #selector(NSApplication.orderFrontStandardAboutPanel(_:))),
            own(l("Get the Latest Version…", "最新版を入手…"), #selector(AppDelegate.openReleases(_:))),
            .separator(),
            own(l("Settings…", "設定…"), #selector(AppDelegate.openSettings(_:)), ","),
            .separator(),
            services,
            .separator(),
            system(l("Hide Decision Studio", "Decision Studio を隠す"), #selector(NSApplication.hide(_:)), "h"),
            system(l("Hide Others", "ほかを隠す"), #selector(NSApplication.hideOtherApplications(_:)), "h", [.command, .option]),
            system(l("Show All", "すべてを表示"), #selector(NSApplication.unhideAllApplications(_:))),
            .separator(),
            system(l("Quit Decision Studio", "Decision Studio を終了"), #selector(NSApplication.terminate(_:)), "q")
        ])
        _ = menu(l("File", "ファイル"), [
            own(l("New", "新規作成"), #selector(AppDelegate.newItem(_:)), "n"),
            command(l("New Pipeline", "新しいパイプライン"), "new-pipeline"),
            command(l("New Profile", "新しいプロファイル"), "new-profile"),
            command(l("New Folder", "新しいフォルダ"), "new-folder"),
            command(l("Open Input File…", "入力ファイルを開く…"), "open-file", "o"),
            .separator(),
            command(l("Save", "保存"), "save", "s"),
            .separator(),
            own(l("Print…", "プリント…"), #selector(AppDelegate.printPage(_:)), "p"),
            .separator(),
            own(l("Open Data Folder", "データのフォルダを開く"), #selector(AppDelegate.openWorkspace(_:))),
            .separator(),
            system(l("Close Window", "ウインドウを閉じる"), #selector(NSWindow.performClose(_:)), "w")
        ])
        _ = menu(l("Edit", "編集"), [
            own(l("Undo", "取り消す"), #selector(AppDelegate.performUndo(_:)), "z"),
            own(l("Redo", "やり直す"), #selector(AppDelegate.performRedo(_:)), "z", [.command, .shift]),
            .separator(),
            system(l("Cut", "カット"), #selector(NSText.cut(_:)), "x"),
            system(l("Copy", "コピー"), #selector(NSText.copy(_:)), "c"),
            system(l("Paste", "ペースト"), #selector(NSText.paste(_:)), "v"),
            system(l("Select All", "すべてを選択"), #selector(NSText.selectAll(_:)), "a")
        ])
        _ = menu(l("Run", "実行"), [
            command(l("Run Decision", "判定を実行"), "run", "\r"),
            command(l("Run Tests", "テストを実行"), "run-tests", "\r", [.command, .shift]),
            command(l("Test All Profiles", "全プロファイルをテスト"), "run-all"),
            .separator(),
            command(l("Mock Mode", "Mock モード"), "mode-mock"),
            command(l("Live Mode (Copilot SDK)", "Live モード (Copilot SDK)"), "mode-live")
        ])
        // "+" needs Shift on many keyboards, so the unshifted key works too.
        let zoomInAlternate = own(l("Zoom In", "拡大"), #selector(AppDelegate.zoomIn(_:)), "=")
        zoomInAlternate.isHidden = true
        zoomInAlternate.allowsKeyEquivalentWhenHidden = true
        _ = menu(l("View", "表示"), [
            command(l("Sidebar", "サイドバー"), "toggle-sidebar", "b"),
            command(l("Search the List", "一覧を検索"), "search", "k"),
            command(l("Run History (This Profile)", "実行履歴 (このプロファイル)"), "history"),
            command(l("Run History (All Profiles)", "実行履歴 (全体)"), "history-all", "h", [.command, .shift]),
            .separator(),
            command(l("Pipelines", "パイプライン"), "view-pipeline"),
            command(l("Profiles", "プロファイル"), "view-profile"),
            .separator(),
            command(l("Try", "試す"), "tab-1", "1"),
            command(l("Edit", "編集"), "tab-2", "2"),
            command(l("Tests", "テスト"), "tab-3", "3"),
            command(l("History", "履歴"), "tab-4", "4"),
            command("JSON", "tab-5", "5"),
            .separator(),
            own(l("Zoom In", "拡大"), #selector(AppDelegate.zoomIn(_:)), "+"),
            zoomInAlternate,
            own(l("Zoom Out", "縮小"), #selector(AppDelegate.zoomOut(_:)), "-"),
            own(l("Actual Size", "100% に戻す"), #selector(AppDelegate.zoomReset(_:)), "0"),
            .separator(),
            own(l("Reload", "再読み込み"), #selector(AppDelegate.reloadPage(_:)), "r"),
            system(l("Enter Full Screen", "フルスクリーンにする"), #selector(NSWindow.toggleFullScreen(_:)), "f", [.command, .control])
        ])
        NSApp.windowsMenu = menu(l("Window", "ウインドウ"), [
            system(l("Minimize", "しまう"), #selector(NSWindow.performMiniaturize(_:)), "m"),
            system(l("Zoom", "拡大／縮小"), #selector(NSWindow.performZoom(_:)))
        ])
        NSApp.helpMenu = menu(l("Help", "ヘルプ"), [
            command(l("Manual", "マニュアル"), "manual"),
            command(l("MCP / CLI Integration", "MCP / CLI 連携"), "mcp")
        ])
        return main
    }
}
