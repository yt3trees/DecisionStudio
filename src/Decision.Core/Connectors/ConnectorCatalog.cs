using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Decision.Core.Connectors;

/// <summary>The built-in connectors plus the custom ones in connectors/&lt;id&gt;/connector.json.</summary>
public sealed partial class ConnectorCatalog(Func<string> _directory)
{
    public const string FolderName = "connectors";
    public const string ManifestName = "connector.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly string[] SettingTypes = ["text", "multiline", "number", "boolean", "select", "secret"];

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex IdRegex();

    public string Directory => _directory();

    public ConnectorCatalogResult List()
    {
        var result = new ConnectorCatalogResult { Directory = Directory, Connectors = BuiltIns() };
        if (!System.IO.Directory.Exists(Directory)) return result;
        foreach (var folder in System.IO.Directory.EnumerateDirectories(Directory).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(Path.Combine(folder, ManifestName))) continue;
            try
            {
                result.Connectors.Add(Load(folder));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                result.Errors.Add($"{Path.GetFileName(folder)}: {ex.Message}");
            }
        }
        return result;
    }

    public ConnectorManifest? Find(string? id)
    {
        var key = (id ?? string.Empty).Trim();
        if (BuiltIns().FirstOrDefault(c => string.Equals(c.Id, key, StringComparison.OrdinalIgnoreCase)) is { } builtIn) return builtIn;
        if (!IdRegex().IsMatch(key)) return null;
        var folder = Path.Combine(Directory, key);
        if (!File.Exists(Path.Combine(folder, ManifestName))) return null;
        try
        {
            return Load(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return null;
        }
    }

    public static string ReadScript(ConnectorManifest manifest) =>
        File.ReadAllText(Path.Combine(manifest.Directory!, manifest.Script!), Encoding.UTF8);

    private static ConnectorManifest Load(string folder)
    {
        var id = Path.GetFileName(folder);
        var m = JsonSerializer.Deserialize<ConnectorManifest>(File.ReadAllText(Path.Combine(folder, ManifestName), Encoding.UTF8), JsonOptions)
            ?? throw new InvalidDataException("connector.json is empty.");
        if (!IdRegex().IsMatch(id)) throw new InvalidDataException("The folder name must use lowercase letters, digits and '-'.");
        if (!string.Equals(m.Id, id, StringComparison.Ordinal)) throw new InvalidDataException($"id '{m.Id}' must equal the folder name '{id}'.");
        if (BuiltIns().Any(b => b.Id == id)) throw new InvalidDataException($"'{id}' is a built-in connector.");
        if (m.Engine is not ("powershell" or "pwsh" or "python")) throw new InvalidDataException("engine must be powershell, pwsh or python.");
        if (m.Kinds.Count == 0 || m.Kinds.Any(k => k is not (ConnectorKinds.Input or ConnectorKinds.Output)))
            throw new InvalidDataException("kinds must contain \"input\" and/or \"output\".");
        if (string.IsNullOrWhiteSpace(m.Script) || Path.GetFileName(m.Script) != m.Script)
            throw new InvalidDataException("script must be a file name in the connector's own folder.");
        if (!File.Exists(Path.Combine(folder, m.Script))) throw new InvalidDataException($"{m.Script} was not found.");
        foreach (var s in m.Settings)
        {
            if (string.IsNullOrWhiteSpace(s.Name)) throw new InvalidDataException("A setting has no name.");
            if (!SettingTypes.Contains(s.Type)) throw new InvalidDataException($"Setting '{s.Name}' has an unknown type '{s.Type}'.");
        }
        if (m.Settings.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } dup)
            throw new InvalidDataException($"Setting '{dup.Key}' is defined twice.");
        if (string.IsNullOrWhiteSpace(m.Name)) m.Name = id;
        m.Directory = folder;
        return m;
    }

    private static List<ConnectorManifest> BuiltIns() => [Excel(), Chat("teams"), Chat("slack")];

    private static ConnectorManifest Excel() => new()
    {
        Id = "excel",
        Name = "Excel",
        NameJa = "Excel",
        Engine = ConnectorManifest.BuiltIn,
        Kinds = [ConnectorKinds.Input, ConnectorKinds.Output],
        Description = "Reads one record per row, and writes results back to the matching rows. Excel does not need to be installed.",
        DescriptionJa = "1 行を 1 レコードとして読み、判定結果を元の行に書き戻します。Excel のインストールは不要です。",
        Settings =
        [
            new() { Name = "path", Label = "Workbook (.xlsx / .xlsm)", LabelJa = "ブック (.xlsx / .xlsm)", Required = true, Placeholder = "samples/bug-triage-excel/inbox/bug-reports.xlsx",
                Description = "A relative path starts at the folder that holds pipelines.", DescriptionJa = "相対パスは pipelines を置いたフォルダが基準です。" },
            new() { Name = "sheet", Label = "Sheet", LabelJa = "シート名", Description = "Empty: the first sheet.", DescriptionJa = "空なら先頭のシート。" },
            new() { Name = "headerRow", Label = "Header row", LabelJa = "見出しの行番号", Type = "number", Default = "1" },
            new() { Name = "keyColumn", Label = "Key column in the sheet", LabelJa = "照合する列 (シート側)", For = ConnectorKinds.Output,
                Description = "Empty: match by the row the Excel input read (_row).", DescriptionJa = "空なら Excel 入力で読んだ行番号 (_row) で照合します。" },
            new() { Name = "keyField", Label = "Record field to match", LabelJa = "照合するレコード項目", For = ConnectorKinds.Output,
                Description = "Empty: same name as the key column.", DescriptionJa = "空なら照合する列と同じ名前の項目。" },
            new() { Name = "columns", Label = "Columns to write", LabelJa = "書き込む列", Type = "multiline", Required = true, For = ConnectorKinds.Output,
                Default = "Decision = {{_routeLabel}}", Placeholder = "Decision = {{_routeLabel}}",
                Description = "One \"column = template\" per line. A missing column is added on the right.", DescriptionJa = "1 行に 1 つ「列名 = テンプレート」。ない列は右端に追加します。" },
            new() { Name = "outputPath", Label = "Output workbook", LabelJa = "出力先ブック", For = ConnectorKinds.Output,
                Description = "Rebuilt from the source workbook on every run. Empty: a new <name>-result-<date>.xlsx next to it.", DescriptionJa = "実行のたびに元のブックから作り直します。空なら元の隣に <名前>-result-<日時>.xlsx を作ります。" },
            new() { Name = "overwriteSource", Label = "Write into the source workbook (a backup is kept)", LabelJa = "元のブックに直接書き込む (バックアップを残す)", Type = "boolean", Default = "false", For = ConnectorKinds.Output }
        ]
    };

    private static ConnectorManifest Chat(string id) => new()
    {
        Id = id,
        Name = id == "teams" ? "Microsoft Teams" : "Slack",
        Engine = ConnectorManifest.BuiltIn,
        Kinds = [ConnectorKinds.Output],
        Description = id == "teams"
            ? "Posts to a Teams channel or chat through a Workflows webhook."
            : "Posts to a Slack channel through an incoming webhook.",
        DescriptionJa = id == "teams"
            ? "Teams の Workflows で作った Webhook に投稿します。"
            : "Slack の Incoming Webhook に投稿します。",
        Settings =
        [
            new() { Name = "webhookUrl", Label = "Webhook URL (secret variable)", LabelJa = "Webhook URL (シークレットの変数名)", Type = "secret", Required = true,
                Description = "Name of the secret environment variable that holds the URL.", DescriptionJa = "URL を保存したシークレット環境変数の名前。" },
            new() { Name = "title", Label = "Title", LabelJa = "タイトル", Default = "Decision Studio" },
            new() { Name = "message", Label = "Message", LabelJa = "本文", Type = "multiline", Default = "{{_count}} record(s)",
                Description = "Batch: {{_count}} is available. Per item: the record's fields.", DescriptionJa = "まとめて 1 通なら {{_count}}、1 件ずつならレコードの項目を使えます。" },
            new() { Name = "item", Label = "Line per record (batch only)", LabelJa = "レコードごとの行 (まとめて送るとき)", Default = "- {{_source}}: {{_routeLabel}}" },
            new() { Name = "maxItems", Label = "Maximum records", LabelJa = "最大件数", Type = "number", Default = "20",
                Description = "Batch: lines listed. Per item: messages sent. The rest is reported as a count.", DescriptionJa = "まとめて送るときは載せる行数、1 件ずつなら送る通数。残りは件数だけ示します。" }
        ]
    };
}
