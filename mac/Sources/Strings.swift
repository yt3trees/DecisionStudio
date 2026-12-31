import Foundation

/// UI strings: Japanese when that is the preferred language, English otherwise. Same wording as Decision.Desktop/Strings.cs.
enum Strings {
    /// Overridden by the web UI language selection so menus and dialogs match the page.
    static var languageOverride: String?

    static var isJapanese: Bool {
        if let override = languageOverride?.lowercased() {
            if override.hasPrefix("ja") { return true }
            if override.hasPrefix("en") { return false }
        }
        return Locale.preferredLanguages.first?.hasPrefix("ja") ?? false
    }

    static func l(_ en: String, _ ja: String) -> String { isJapanese ? ja : en }

    static var unsavedTitle: String { l("You have unsaved changes.", "保存していない変更があります。") }
    static var unsavedOnClose: String { l("Quit without saving them?", "保存せずに終了しますか?") }
    static var unsavedOnReload: String { l("Reload without saving them?", "保存せずに再読み込みしますか?") }
    static var quitAnyway: String { l("Quit Without Saving", "保存せずに終了") }
    static var reloadAnyway: String { l("Reload Without Saving", "保存せずに再読み込み") }
    static var cancel: String { l("Cancel", "キャンセル") }
    static let ok = "OK"
    static var starting: String { l("Starting Decision Studio…", "Decision Studio を起動しています…") }
    static var serverFailed: String { l("The internal server could not start.", "内部サーバーを起動できませんでした。") }
    static var serverStopped: String { l("The internal server stopped unexpectedly.", "内部サーバーが予期せず停止しました。") }
    static func seeLog(_ path: String) -> String { l("Details: \(path)", "詳細: \(path)") }
    static var retry: String { l("Retry", "再試行") }
    static var openLog: String { l("Open Log", "ログを開く") }
    static var quit: String { l("Quit", "終了") }
    static var reload: String { l("Reload", "再読み込み") }
    static var loadFailedTitle: String { l("Could not load Decision Studio.", "Decision Studio を読み込めませんでした。") }
    static var loadFailedBody: String { l(
        "The internal page failed to load. Try reloading or open the log file for details.",
        "内部ページの読み込みに失敗しました。再読み込みするか、ログファイルを開いて詳細を確認してください。") }
    static var selectFiles: String { l("Select Files to Evaluate", "判定するファイルを選択") }
    static var selectFile: String { l("Open Input File", "入力ファイルを開く") }
    static var selectWorkbook: String { l("Select an Excel Workbook", "Excel ブックを選択") }
    static var selectFolder: String { l("Select a Folder Containing Files to Evaluate", "判定するファイルがあるフォルダを選択") }
    static var selectProfilesFolder: String { l("Select Profiles Storage Folder", "プロファイルの保存先フォルダを選択") }
    static var downloadFailed: String { l("The file could not be saved.", "ファイルを保存できませんでした。") }
    static var alreadyRunningTitle: String { l("Decision Studio is already running.", "Decision Studio はすでに起動しています。") }
    static var alreadyRunningBody: String { l(
        "Switch to the open Decision Studio window instead of launching a second copy.",
        "2 つ目を起動せず、すでに開いている Decision Studio のウィンドウに切り替えてください。") }
    static var notificationPermissionTitle: String { l(
        "Allow Decision Studio notifications?",
        "Decision Studio の通知を許可しますか?") }
    static var notificationPermissionBody: String { l(
        "Decision Studio uses notifications to let you know when background or scheduled runs finish or need your approval.",
        "バックグラウンド実行や定期実行が完了したとき、または承認待ちになったときに通知でお知らせします。") }
    static var allowNotifications: String { l("Allow", "許可する") }
    static var notNow: String { l("Not Now", "今はしない") }
}
