using System.Globalization;

namespace Decision.Desktop;

// UI strings for the desktop shell: Japanese when the UI culture is Japanese, English otherwise.
internal static class Strings
{
    private static readonly bool IsJapanese =
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ja", StringComparison.OrdinalIgnoreCase);

    private static string L(string en, string ja) => IsJapanese ? ja : en;

    public static string Starting => L("Starting Decision Studio…", "Decision Studio を起動しています…");
    public static string ServerStartFailed => L("Failed to start the internal server.", "内部サーバーの起動に失敗しました。");
    public static string WebViewMissing => L(
        "Microsoft Edge WebView2 Runtime was not found.\n\nOpen Decision Studio in your default browser instead?\n(Closing this window also stops the server.)",
        "Microsoft Edge WebView2 Runtime が見つかりません。\n\n既定のブラウザーで Decision Studio を開きますか?\n(このウィンドウを閉じるとサーバーも停止します)");
    public static string ShowingInBrowser(string url) => L(
        $"Showing in your browser: {url}\nClosing this window exits the app.",
        $"ブラウザーで表示中: {url}\nこのウィンドウを閉じるとアプリが終了します。");
    public static string WebViewInitFailed => L("Failed to initialize WebView2.", "WebView2 の初期化に失敗しました。");
    public static string UnsavedOnClose => L(
        "You have unsaved changes.\n\nClose without saving them?",
        "保存していない変更があります。\n\n保存せずに終了しますか?");
    public static string AboutVersion(string version) => L($"Version {version}", $"バージョン {version}");

    public static string MenuFile => L("&File", "ファイル(&F)");
    public static string NewPipeline => L("New Pipeline", "新しいパイプライン");
    public static string NewProfile => L("New Profile", "新しいプロファイル");
    public static string NewFolder => L("New Folder", "新しいフォルダ");
    public static string OpenInputFile => L("Open Input File…", "入力ファイルを開く…");
    public static string Save => L("Save", "保存");
    public static string OpenProfilesFolder => L("Open Profiles Folder", "プロファイルのフォルダを開く");
    public static string Exit => L("Exit", "終了");

    public static string MenuRun => L("&Run", "実行(&R)");
    public static string RunDecision => L("Run Decision", "判定を実行");
    public static string RunTests => L("Run Tests", "テストを実行");
    public static string RunAllSuites => L("Test All Profiles", "全プロファイルをテスト");
    public static string MockMode => L("Mock Mode", "Mock モード");
    public static string LiveMode => L("Live Mode (Copilot SDK)", "Live モード (Copilot SDK)");

    public static string MenuView => L("&View", "表示(&V)");
    public static string Sidebar => L("Sidebar", "サイドバー");
    public static string SearchList => L("Search the List", "一覧を検索");
    public static string History => L("Run History (This Profile)", "実行履歴 (このプロファイル)");
    public static string HistoryAll => L("Run History (All Profiles)", "実行履歴 (全体)");
    public static string ProfilesView => L("Profiles", "プロファイル");
    public static string PipelinesView => L("Pipelines", "パイプライン");
    public static string TryMode => L("Try", "試す");
    public static string EditMode => L("Edit", "編集");
    public static string TestsMode => L("Tests", "テスト");
    public static string HistoryMode => L("History", "履歴");
    public static string ZoomIn => L("Zoom In", "拡大");
    public static string ZoomInShortcut => L("Ctrl+Plus", "Ctrl+プラス");
    public static string ZoomReset(int percent) => L($"Reset to 100% (now {percent}%)", $"100% に戻す (現在 {percent}%)");
    public static string ZoomOut => L("Zoom Out", "縮小");
    public static string ZoomOutShortcut => L("Ctrl+Minus", "Ctrl+マイナス");
    public static string Reload => L("Reload", "再読み込み");

    public static string MenuHelp => L("&Help", "ヘルプ(&H)");
    public static string Manual => L("Manual", "マニュアル");
    public static string McpCli => L("MCP / CLI Integration", "MCP / CLI 連携");
    public static string About => L("About", "バージョン情報");

    public static string SelectFilesToEvaluate => L("Select Files to Evaluate", "判定するファイルを選択");
    public static string SelectWorkbook => L("Select an Excel Workbook", "Excel ブックを選択");
    public static string FileFilter => L(
        "Text / JSON (*.txt;*.md;*.json;*.log;*.csv)|*.txt;*.md;*.json;*.log;*.csv|All files (*.*)|*.*",
        "テキスト / JSON (*.txt;*.md;*.json;*.log;*.csv)|*.txt;*.md;*.json;*.log;*.csv|すべてのファイル (*.*)|*.*");
    public static string TooManyFiles(int max) => L($"You can select up to {max} files at a time.", $"一度に選べるのは {max} ファイルまでです。");
    public static string FileTooLarge(string name, long maxMb) => L(
        $"'{name}' is larger than {maxMb} MB and cannot be opened here.",
        $"「{name}」は {maxMb} MB を超えているため、ここからは開けません。");
    public static string SelectFolderToEvaluate => L("Select a Folder Containing Files to Evaluate", "判定するファイルがあるフォルダを選択");
    public static string SelectProfilesFolder => L("Select Profiles Storage Folder", "プロファイルの保存先フォルダを選択");

    public static (string Title, string Body) Notification(Decision.Web.ActivityReport report)
    {
        var name = string.IsNullOrWhiteSpace(report.Name) ? Activity(report.Kind) : report.Name;
        if (report.PendingApprovals > 0)
        {
            return (L("Approval needed before running", "実行前の確認が必要です"),
                L($"{name}: {report.PendingApprovals} step(s) waiting for approval.", $"{name}: {report.PendingApprovals} 件の処理が承認待ちです。"));
        }

        if (report.Failed) return (L("Run failed", "実行に失敗しました"), name);

        if (report.Proposals > 0)
        {
            return (L("Review the AI proposal", "AI の提案を確認してください"),
                L($"{report.Proposals} proposal(s) waiting for review.", $"{report.Proposals} 件の提案が確認待ちです。"));
        }

        var body = report.Processed is { } count
            ? L($"{name}: {count} processed, {report.Errors} error(s).", $"{name}: {count} 件を処理しました (エラー {report.Errors} 件)。")
            : name;
        return (L("Run completed", "実行が完了しました"), body);
    }

    private static string Activity(Decision.Web.ActivityKind kind) => kind switch
    {
        Decision.Web.ActivityKind.Decision => L("Decision", "判定"),
        Decision.Web.ActivityKind.Batch => L("Folder batch", "フォルダ一括判定"),
        Decision.Web.ActivityKind.Test => L("Tests", "テスト"),
        Decision.Web.ActivityKind.Preprocess => L("Preprocess", "前処理"),
        Decision.Web.ActivityKind.PostAction => L("Post-action", "後続処理"),
        Decision.Web.ActivityKind.Chat => L("AI chat", "AI チャット"),
        _ => L("Pipeline", "パイプライン")
    };
}
