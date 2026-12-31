import Foundation

/// UI strings: Japanese when that is the preferred language, English otherwise. Same wording as Decision.Desktop/Strings.cs.
enum Strings {
    static let isJapanese = Locale.preferredLanguages.first?.hasPrefix("ja") ?? false

    static func l(_ en: String, _ ja: String) -> String { isJapanese ? ja : en }

    static let unsavedTitle = l("You have unsaved changes.", "保存していない変更があります。")
    static let unsavedOnClose = l("Quit without saving them?", "保存せずに終了しますか?")
    static let unsavedOnReload = l("Reload without saving them?", "保存せずに再読み込みしますか?")
    static let quitAnyway = l("Quit Without Saving", "保存せずに終了")
    static let reloadAnyway = l("Reload Without Saving", "保存せずに再読み込み")
    static let cancel = l("Cancel", "キャンセル")
    static let ok = "OK"
    static let starting = l("Starting Decision Studio…", "Decision Studio を起動しています…")
    static let serverFailed = l("The internal server could not start.", "内部サーバーを起動できませんでした。")
    static let serverStopped = l("The internal server stopped unexpectedly.", "内部サーバーが予期せず停止しました。")
    static func seeLog(_ path: String) -> String { l("Details: \(path)", "詳細: \(path)") }
    static let selectFiles = l("Select Files to Evaluate", "判定するファイルを選択")
    static let selectFile = l("Open Input File", "入力ファイルを開く")
    static let selectWorkbook = l("Select an Excel Workbook", "Excel ブックを選択")
    static let selectFolder = l("Select a Folder Containing Files to Evaluate", "判定するファイルがあるフォルダを選択")
    static let selectProfilesFolder = l("Select Profiles Storage Folder", "プロファイルの保存先フォルダを選択")
    static let downloadFailed = l("The file could not be saved.", "ファイルを保存できませんでした。")
    static let alreadyRunningTitle = l("Decision Studio is already running.", "Decision Studio はすでに起動しています。")
    static let alreadyRunningBody = l(
        "Switch to the open Decision Studio window instead of launching a second copy.",
        "2 つ目を起動せず、すでに開いている Decision Studio のウィンドウに切り替えてください。")
}
