using System.Globalization;
using Decision.Core.Work;

namespace Decision.Web;

/// <summary>Reads the files picked in a native dialog into the shape the page expects. Shared by the Windows and Mac shells.</summary>
public static class DesktopFiles
{
    private const int MaxFiles = 500;
    private const long MaxFileBytes = 5 * 1024 * 1024;

    public static List<object> Read(IReadOnlyList<string> paths)
    {
        if (paths.Count > MaxFiles)
        {
            throw new InvalidOperationException(ShellText.L(
                $"You can select up to {MaxFiles} files at a time.", $"一度に選べるのは {MaxFiles} ファイルまでです。"));
        }

        var results = new List<object>();
        foreach (var path in paths)
        {
            var info = new FileInfo(path);
            // Word, PDF and Excel do not survive as text, so their bytes go along for the pipeline to read.
            var isDocument = DocumentText.CanRead(info.Extension) || DocumentText.IsWorkbook(info.Extension);
            if (isDocument && info.Length > MaxFileBytes)
            {
                const long maxMb = MaxFileBytes / (1024 * 1024);
                throw new InvalidOperationException(ShellText.L(
                    $"'{info.Name}' is larger than {maxMb} MB and cannot be opened here.",
                    $"「{info.Name}」は {maxMb} MB を超えているため、ここからは開けません。"));
            }

            var text = isDocument ? DocumentText.Read(path).Text
                : info.Length > MaxFileBytes ? ReadPrefix(path, MaxFileBytes)
                : File.ReadAllText(path);
            results.Add(new
            {
                name = info.Name,
                text,
                data = isDocument ? Convert.ToBase64String(File.ReadAllBytes(path)) : null,
                size = info.Length,
                lastModified = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds()
            });
        }

        return results;
    }

    private static string ReadPrefix(string path, long maxBytes)
    {
        using var reader = new StreamReader(path);
        var buffer = new char[maxBytes];
        var read = reader.ReadBlock(buffer, 0, buffer.Length);
        return new string(buffer, 0, read);
    }
}

/// <summary>Texts the native shells show: Japanese when the UI culture is Japanese, English otherwise.</summary>
public static class ShellText
{
    internal static string L(string en, string ja) =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ja", StringComparison.OrdinalIgnoreCase) ? ja : en;

    public static (string Title, string Body) Notification(ActivityReport report)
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

    private static string Activity(ActivityKind kind) => kind switch
    {
        ActivityKind.Decision => L("Decision", "判定"),
        ActivityKind.Batch => L("Folder batch", "フォルダ一括判定"),
        ActivityKind.Test => L("Tests", "テスト"),
        ActivityKind.Preprocess => L("Preprocess", "前処理"),
        ActivityKind.PostAction => L("Post-action", "後続処理"),
        ActivityKind.Chat => L("AI chat", "AI チャット"),
        _ => L("Pipeline", "パイプライン")
    };
}
