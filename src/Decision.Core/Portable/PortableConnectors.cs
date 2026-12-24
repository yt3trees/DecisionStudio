using Decision.Core.Connectors;
using Decision.Core.Models;

namespace Decision.Core.Portable;

/// <summary>ポータブル版と CLI で共通の、コネクタ定義の扱い。</summary>
public static class PortableConnectors
{
    public const string ActionType = "connector";
    public const string ExcelId = "excel";

    public static bool IsConnectorInput(PipelineInputConfig? input)
        => string.Equals(input?.SourceType?.Trim(), ActionType, StringComparison.OrdinalIgnoreCase);

    public static bool IsConnectorAction(PipelinePostActionDef action)
        => string.Equals(action.ActionType?.Trim(), ActionType, StringComparison.OrdinalIgnoreCase);

    public static bool IsExcel(PipelineConnectorConfig? config)
        => string.Equals(config?.Id?.Trim(), ExcelId, StringComparison.OrdinalIgnoreCase);

    public static bool IsWorkbook(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".xlsx" or ".xlsm";

    /// <summary>コネクタ設定のパスを完全パスにする。相対パスは pipelines/ を置いたフォルダ (dataRoot) 基準。空なら空。</summary>
    public static string ResolvePath(string path, string dataRoot)
    {
        var trimmed = path.Trim().Trim('"');
        if (trimmed.Length == 0) return string.Empty;
        return Path.GetFullPath(Path.IsPathRooted(trimmed) ? trimmed : Path.Combine(dataRoot, trimmed));
    }

    /// <summary>Excel 入力のブックを差し替える。同じブックを指していた Excel 出力も一緒に差し替える。</summary>
    public static void RedirectWorkbook(PipelineDefinition pipeline, string dataRoot, string workbook)
    {
        var input = pipeline.Input?.Connector;
        if (input is null || !IsExcel(input)) return;

        var previous = ResolvePath(input.Text("path"), dataRoot);
        input.Settings["path"] = workbook;
        if (previous.Length == 0) return;

        foreach (var action in PortablePipelineWalker.AllActions(pipeline).Where(IsConnectorAction))
        {
            if (action.Connector is { } c && IsExcel(c)
                && string.Equals(ResolvePath(c.Text("path"), dataRoot), previous, StringComparison.OrdinalIgnoreCase))
            {
                c.Settings["path"] = workbook;
            }
        }
    }
}
