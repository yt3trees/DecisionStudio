using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Decision.Core.Chat;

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
        TextFileCodec.Decode(File.ReadAllBytes(Path.Combine(manifest.Directory!, manifest.Script!))).Text;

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

    /// <summary>The script of a built-in connector that runs as one (sqlserver, outlook), else null.</summary>
    public static string? BuiltInScript(ConnectorManifest manifest)
    {
        if (!manifest.IsBuiltIn) return null;
        using var stream = typeof(ConnectorCatalog).Assembly.GetManifestResourceStream($"connectors/{manifest.Id}.ps1");
        if (stream is null) return null;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static List<ConnectorManifest> BuiltIns() => [Excel(), SqlServer(), GitHub(), Jira(), Outlook(), Chat("teams"), Chat("slack")];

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

    private static ConnectorManifest SqlServer() => new()
    {
        Id = "sqlserver",
        Name = "SQL Server",
        Engine = ConnectorManifest.BuiltIn,
        Kinds = [ConnectorKinds.Input, ConnectorKinds.Output],
        Description = "Reads one record per row of a query, and writes results back with an SQL statement. Works with Windows sign-in or an SQL login. Windows only.",
        DescriptionJa = "クエリの 1 行を 1 レコードとして読み、SQL 文で結果を書き戻します。Windows 認証と SQL Server 認証に対応します。Windows 専用です。",
        Settings =
        [
            new() { Name = "server", Label = "Server", LabelJa = "サーバー", Required = true, Placeholder = "dbserver\\instance",
                Description = "Name, name\\instance or name,port.", DescriptionJa = "サーバー名、サーバー名\\インスタンス名、またはサーバー名,ポート。" },
            new() { Name = "database", Label = "Database", LabelJa = "データベース", Required = true },
            new() { Name = "user", Label = "SQL login", LabelJa = "SQL Server 認証のユーザー名", Description = "Empty: Windows sign-in.", DescriptionJa = "空なら Windows 認証。" },
            new() { Name = "password", Label = "Password (secret variable)", LabelJa = "パスワード (シークレットの変数名)", Type = "secret",
                Description = "Only with an SQL login.", DescriptionJa = "SQL Server 認証のときだけ。" },
            new() { Name = "trustServerCertificate", Label = "Trust the server certificate without checking it", LabelJa = "サーバー証明書を検証せずに信頼する", Type = "boolean", Default = "false",
                Description = "For an internal server with its own certificate.", DescriptionJa = "社内サーバーなどで自己署名証明書を使っている場合。" },
            new() { Name = "query", Label = "Query", LabelJa = "クエリ", Type = "multiline", Required = true, For = ConnectorKinds.Input, Placeholder = "SELECT Id, Title, Body FROM dbo.Requests WHERE Result IS NULL",
                Description = "Column names become fields. The query is always rolled back, so it cannot change data.", DescriptionJa = "列名がそのまま項目名になります。最後に必ずロールバックするため、データは変更されません。" },
            new() { Name = "mockRecords", Label = "Records for Mock mode (JSON array)", LabelJa = "Mock 用のレコード (JSON 配列)", Type = "multiline", For = ConnectorKinds.Input, Placeholder = "[{ \"Id\": 1, \"Title\": \"...\" }]",
                Description = "Mock mode does not connect to the server.", DescriptionJa = "Mock ではサーバーに接続しません。" },
            new() { Name = "statement", Label = "SQL statement", LabelJa = "SQL 文", Type = "multiline", Required = true, For = ConnectorKinds.Output, Placeholder = "UPDATE dbo.Requests SET Result = @result WHERE Id = @id",
                Description = "Runs once per record. Use @names, not {{fields}}. All records are written in one transaction: if one fails, nothing is written.", DescriptionJa = "レコードごとに 1 回実行します。{{項目}} ではなく @名前 を使います。全レコードを 1 つのトランザクションで書き込み、1 件でも失敗すればすべて取り消します。" },
            new() { Name = "parameters", Label = "Parameters", LabelJa = "パラメーター", Type = "multiline", Required = true, For = ConnectorKinds.Output, Placeholder = "id = {{Id}}\nresult = {{_routeLabel}}",
                Description = "One \"name = template\" per line, for each @name.", DescriptionJa = "@名前 ごとに、1 行に 1 つ「名前 = テンプレート」。" }
        ]
    };

    private static ConnectorManifest GitHub() => new()
    {
        Id = "github",
        Name = "GitHub",
        Engine = ConnectorManifest.BuiltIn,
        Kinds = [ConnectorKinds.Input, ConnectorKinds.Output],
        Description = "Reads issues and pull requests of a repository, and adds comments and labels or creates issues.",
        DescriptionJa = "リポジトリの Issue とプルリクエストを読み、コメントやラベルの追加、Issue の作成をします。",
        Settings =
        [
            new() { Name = "repository", Label = "Repository", LabelJa = "リポジトリ", Required = true, Placeholder = "owner/name" },
            new() { Name = "token", Label = "Access token (secret variable)", LabelJa = "アクセストークン (シークレットの変数名)", Type = "secret",
                Description = "Can be empty only for reading a public repository.", DescriptionJa = "空にできるのは、公開リポジトリを読むときだけです。" },
            new() { Name = "baseUrl", Label = "API address", LabelJa = "API のアドレス", Default = "https://api.github.com",
                Description = "GitHub Enterprise Server: https://<host>/api/v3", DescriptionJa = "GitHub Enterprise Server では https://<ホスト>/api/v3" },
            new() { Name = "kind", Label = "What to read", LabelJa = "読み込む対象", Type = "select", Options = ["issues", "pulls", "both"], Default = "issues", For = ConnectorKinds.Input },
            new() { Name = "state", Label = "State", LabelJa = "状態", Type = "select", Options = ["open", "closed", "all"], Default = "open", For = ConnectorKinds.Input },
            new() { Name = "labels", Label = "Labels", LabelJa = "ラベル", Placeholder = "bug, needs-triage",
                Description = "Input: only items with all of these. Output: labels to add ({{field}} can be used). Separate with commas.", DescriptionJa = "入力: すべて付いているものだけ。出力: 付けるラベル ({{項目}} も可)。カンマ区切り。" },
            new() { Name = "includeDiff", Label = "Read the diff of pull requests (field: diff)", LabelJa = "プルリクエストの差分も読む (項目名 diff)", Type = "boolean", Default = "false", For = ConnectorKinds.Input },
            Action("create-issue", "Issue を作る"),
            new() { Name = "number", Label = "Issue or pull request number", LabelJa = "Issue・プルリクエストの番号", Default = "{{number}}", For = ConnectorKinds.Output,
                Description = "Used by comment.", DescriptionJa = "comment のときに使います。" },
            Title(), Body(), MaxItems()
        ],
        MockRecords =
        [
            Sample("""{ "source": "#12 The export button does nothing", "number": 12, "title": "The export button does nothing", "body": "Clicking Export shows no file and no message.", "state": "open", "author": "octocat", "labels": "bug", "assignees": "", "comments": 1, "isPullRequest": false, "createdAt": "2026-01-10T09:00:00Z", "updatedAt": "2026-01-11T09:00:00Z", "url": "https://github.com/example/repo/issues/12", "diff": "" }"""),
            Sample("""{ "source": "#13 Add a dark theme", "number": 13, "title": "Add a dark theme", "body": "Please add a dark theme.", "state": "open", "author": "hubot", "labels": "", "assignees": "", "comments": 0, "isPullRequest": false, "createdAt": "2026-01-12T09:00:00Z", "updatedAt": "2026-01-12T09:00:00Z", "url": "https://github.com/example/repo/issues/13", "diff": "" }""")
        ]
    };

    private static ConnectorManifest Jira() => new()
    {
        Id = "jira",
        Name = "Jira",
        Engine = ConnectorManifest.BuiltIn,
        Kinds = [ConnectorKinds.Input, ConnectorKinds.Output],
        Description = "Reads issues with JQL, and adds comments and labels, moves the status or creates issues. For Jira Cloud and Data Center.",
        DescriptionJa = "JQL で課題を読み、コメントやラベルの追加、ステータスの変更、課題の作成をします。Jira Cloud と Data Center に対応します。",
        Settings =
        [
            new() { Name = "baseUrl", Label = "Site address", LabelJa = "サイトのアドレス", Required = true, Placeholder = "https://example.atlassian.net" },
            new() { Name = "email", Label = "Email of the token's owner (Cloud)", LabelJa = "トークンの持ち主のメールアドレス (Cloud)",
                Description = "Empty for Data Center with a personal access token.", DescriptionJa = "Data Center の個人用アクセストークンなら空にします。" },
            new() { Name = "token", Label = "API token (secret variable)", LabelJa = "API トークン (シークレットの変数名)", Type = "secret", Required = true },
            new() { Name = "jql", Label = "JQL", Type = "multiline", Required = true, For = ConnectorKinds.Input, Placeholder = "project = SUP AND statusCategory != Done ORDER BY created DESC" },
            new() { Name = "extraFields", Label = "More fields to read", LabelJa = "追加で読む項目", For = ConnectorKinds.Input, Placeholder = "customfield_10010, components",
                Description = "Field ids, separated with commas.", DescriptionJa = "フィールド ID をカンマ区切りで。" },
            Action("create-issue", "課題を作る"),
            new() { Name = "issueKey", Label = "Issue key", LabelJa = "課題キー", Default = "{{key}}", For = ConnectorKinds.Output, Description = "Used by comment.", DescriptionJa = "comment のときに使います。" },
            new() { Name = "transition", Label = "Move to status", LabelJa = "変更後のステータス", For = ConnectorKinds.Output, Placeholder = "In Progress",
                Description = "Name of the transition or the status. {{field}} can be used.", DescriptionJa = "トランジション名かステータス名。{{項目}} も使えます。" },
            new() { Name = "project", Label = "Project key", LabelJa = "プロジェクトキー", For = ConnectorKinds.Output, Placeholder = "SUP", Description = "Used by create-issue.", DescriptionJa = "create-issue のときに使います。" },
            new() { Name = "issueType", Label = "Issue type", LabelJa = "課題タイプ", Default = "Task", For = ConnectorKinds.Output, Description = "Used by create-issue.", DescriptionJa = "create-issue のときに使います。" },
            Title(), Body(),
            new() { Name = "labels", Label = "Labels to add", LabelJa = "付けるラベル", For = ConnectorKinds.Output, Description = "Separate with commas. {{field}} can be used.", DescriptionJa = "カンマ区切り。{{項目}} も使えます。" },
            MaxItems()
        ],
        MockRecords =
        [
            Sample("""{ "source": "SUP-1 Cannot sign in", "key": "SUP-1", "summary": "Cannot sign in", "description": "The sign-in page shows an error since this morning.", "status": "To Do", "issueType": "Bug", "priority": "High", "assignee": null, "reporter": "Sample User", "labels": "", "created": "2026-01-10T09:00:00.000+0900", "updated": "2026-01-10T09:00:00.000+0900", "url": "https://example.atlassian.net/browse/SUP-1" }"""),
            Sample("""{ "source": "SUP-2 Question about invoices", "key": "SUP-2", "summary": "Question about invoices", "description": "Where can I download last month's invoice?", "status": "To Do", "issueType": "Task", "priority": "Medium", "assignee": null, "reporter": "Sample User", "labels": "", "created": "2026-01-11T09:00:00.000+0900", "updated": "2026-01-11T09:00:00.000+0900", "url": "https://example.atlassian.net/browse/SUP-2" }""")
        ]
    };

    private static ConnectorManifest Outlook() => new()
    {
        Id = "outlook",
        Name = "Outlook",
        Engine = ConnectorManifest.BuiltIn,
        Kinds = [ConnectorKinds.Input, ConnectorKinds.Output],
        Description = "Reads mails, and saves reply drafts, sets categories or moves mails. It never sends. Needs classic Outlook for Windows on this PC.",
        DescriptionJa = "メールを読み、返信の下書き保存、分類項目の設定、フォルダの移動をします。送信はしません。この PC に従来の Outlook (classic) が必要です。",
        Settings =
        [
            new() { Name = "mailbox", Label = "Mailbox", LabelJa = "メールボックス", Placeholder = "support@example.com", Description = "Empty: your default mailbox. Or the name or address of a shared one.", DescriptionJa = "空なら既定のメールボックス。共有メールボックスは名前かアドレスを指定します。" },
            new() { Name = "folder", Label = "Folder", LabelJa = "フォルダ", For = ConnectorKinds.Input, Placeholder = "Inbox/Requests", Description = "Empty: the inbox. Separate levels with /.", DescriptionJa = "空なら受信トレイ。階層は / で区切ります。" },
            new() { Name = "unreadOnly", Label = "Unread mails only", LabelJa = "未読のメールだけ", Type = "boolean", Default = "true", For = ConnectorKinds.Input },
            new() { Name = "days", Label = "Received in the last days", LabelJa = "直近の日数", Type = "number", Default = "7", For = ConnectorKinds.Input, Description = "0: no limit.", DescriptionJa = "0 なら制限なし。" },
            new() { Name = "subjectContains", Label = "Subject contains", LabelJa = "件名に含む文字", For = ConnectorKinds.Input },
            new() { Name = "maxItems", Label = "Maximum mails", LabelJa = "最大件数", Type = "number", Default = "50", For = ConnectorKinds.Input },
            new() { Name = "reply", Label = "Reply draft", LabelJa = "返信の下書き", Type = "multiline", For = ConnectorKinds.Output, Placeholder = "{{replyText}}", Description = "Saved in Drafts, never sent. Empty: no draft.", DescriptionJa = "下書きフォルダに保存するだけで、送信はしません。空なら作りません。" },
            new() { Name = "category", Label = "Category to add", LabelJa = "付ける分類項目", For = ConnectorKinds.Output, Placeholder = "{{_routeLabel}}" },
            new() { Name = "markRead", Label = "Mark as read", LabelJa = "既読にする", Type = "boolean", Default = "false", For = ConnectorKinds.Output },
            new() { Name = "moveTo", Label = "Move to folder", LabelJa = "移動先のフォルダ", For = ConnectorKinds.Output, Placeholder = "Inbox/Done", Description = "Same form as Folder. It must exist.", DescriptionJa = "書き方はフォルダと同じ。先に作っておいてください。" }
        ],
        MockRecords =
        [
            Sample("""{ "source": "Quote request", "subject": "Quote request", "from": "customer@example.com", "fromName": "Sample Customer", "to": "support@example.com", "cc": "", "receivedAt": "2026-01-10 09:00:00", "body": "Could you send us a quote for 20 licenses by Friday?", "attachments": "", "unread": true, "_entryId": "MOCK-1", "_storeId": "MOCK" }"""),
            Sample("""{ "source": "Cannot log in", "subject": "Cannot log in", "from": "user@example.com", "fromName": "Sample User", "to": "support@example.com", "cc": "", "receivedAt": "2026-01-10 10:30:00", "body": "I get an error when I log in. This is urgent.", "attachments": "error.png", "unread": true, "_entryId": "MOCK-2", "_storeId": "MOCK" }""")
        ]
    };

    private static System.Text.Json.Nodes.JsonObject Sample(string json) => System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();

    private static ConnectorSetting Action(string create, string createJa) => new()
    {
        Name = "action", Label = "What to do", LabelJa = "実行する内容", Type = "select", Options = ["comment", create], Default = "comment", For = ConnectorKinds.Output,
        Description = $"comment: add a comment and labels to an existing item. {create}: create a new one per record.",
        DescriptionJa = $"comment: 既存のものにコメントやラベルを付ける。{create}: レコードごとに新しい{createJa}。"
    };

    private static ConnectorSetting Title() => new()
    {
        Name = "title", Label = "Title of a new issue", LabelJa = "新しく作るときのタイトル", Placeholder = "{{_source}}", For = ConnectorKinds.Output,
        Description = "Used by create-issue.", DescriptionJa = "create-issue のときに使います。"
    };

    private static ConnectorSetting Body() => new()
    {
        Name = "body", Label = "Comment or description", LabelJa = "コメント・本文", Type = "multiline", Placeholder = "{{_routeLabel}}", For = ConnectorKinds.Output,
        Description = "Empty with comment: no comment, only the other changes.", DescriptionJa = "comment で空なら、コメントせずほかの変更だけをします。"
    };

    private static ConnectorSetting MaxItems() => new()
    {
        Name = "maxItems", Label = "Maximum items", LabelJa = "最大件数", Type = "number", Default = "50",
        Description = "Records over this are not read or not written.", DescriptionJa = "これを超えた分は、読み込みも書き込みもしません。"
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
