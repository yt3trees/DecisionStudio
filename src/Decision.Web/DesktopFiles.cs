using System.Globalization;
using Decision.Core.Work;

namespace Decision.Web;

/// <summary>Reads the files picked in a native dialog into the shape the page expects. Shared by the Windows and Mac shells.</summary>
public static class DesktopFiles
{
    public const int MaxFiles = 500;
    public const long MaxFileBytes = 5 * 1024 * 1024;
    public const long MaxTotalBytes = 50L * 1024 * 1024;

    public static List<object> Read(IReadOnlyList<string> paths) =>
        ReadAsync(paths).GetAwaiter().GetResult();

    public static async Task<List<object>> ReadAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        if (paths.Count > MaxFiles)
        {
            throw new InvalidOperationException(ShellText.L(
                $"You can select up to {MaxFiles} files at a time.", $"一度に選べるのは {MaxFiles} ファイルまでです。"));
        }

        // Validate counts and sizes before reading any file contents into memory.
        var entries = new List<(FileInfo Info, bool IsImage, bool IsDocument)>(paths.Count);
        long totalBytes = 0;
        const long maxFileMb = MaxFileBytes / (1024 * 1024);
        const long maxTotalMb = MaxTotalBytes / (1024 * 1024);
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            var isImage = DocumentText.IsImage(info.Extension);
            // Word, PDF, Excel and images do not survive as plain UTF-8 text, so their bytes go along as base64.
            var isDocument = !isImage && (DocumentText.CanRead(info.Extension) || DocumentText.IsWorkbook(info.Extension));
            if ((isImage || isDocument) && info.Length > MaxFileBytes)
            {
                throw new InvalidOperationException(ShellText.L(
                    $"'{info.Name}' is larger than {maxFileMb} MB and cannot be opened here.",
                    $"「{info.Name}」は {maxFileMb} MB を超えているため、ここからは開けません。"));
            }

            if (totalBytes > MaxTotalBytes - info.Length)
            {
                throw new InvalidOperationException(ShellText.L(
                    $"Selected files exceed the {maxTotalMb} MB total limit.",
                    $"選択したファイルの合計サイズが {maxTotalMb} MB を超えています。"));
            }

            totalBytes += info.Length;
            entries.Add((info, isImage, isDocument));
        }

        var results = new List<object>(entries.Count);
        foreach (var (info, isImage, isDocument) in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string text;
            string? data;
            if (isImage)
            {
                var bytes = await File.ReadAllBytesAsync(info.FullName, cancellationToken).ConfigureAwait(false);
                text = string.Empty;
                data = Convert.ToBase64String(bytes);
            }
            else if (isDocument)
            {
                var docTask = Task.Run(() => DocumentText.Read(info.FullName, cancellationToken), cancellationToken);
                var bytesTask = File.ReadAllBytesAsync(info.FullName, cancellationToken);
                var doc = await docTask.ConfigureAwait(false);
                var bytes = await bytesTask.ConfigureAwait(false);
                text = doc.Text;
                data = Convert.ToBase64String(bytes);
            }
            else
            {
                text = info.Length > MaxFileBytes
                    ? await ReadPrefixAsync(info.FullName, MaxFileBytes, cancellationToken).ConfigureAwait(false)
                    : await File.ReadAllTextAsync(info.FullName, cancellationToken).ConfigureAwait(false);
                data = null;
            }

            results.Add(new
            {
                name = info.Name,
                text,
                data,
                size = info.Length,
                lastModified = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds()
            });
        }

        return results;
    }

    private static async Task<string> ReadPrefixAsync(string path, long maxBytes, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(path);
        var buffer = new char[maxBytes];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }

        return new string(buffer, 0, total);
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
