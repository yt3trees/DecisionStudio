[README](../README.ja.md) · [起動と設定](setup.ja.md) · [画面操作](workflows.ja.md) · [外部連携](automation.ja.md) · [English](automation.md)

# CLI・PowerShell・MCP 連携

## CLI で判定をテストする

Windows の配布版は展開先で `.\Decision.Cli.exe` を使います。ソースから実行するときは、リポジトリのルートで `.\Decision.Cli.exe` を `dotnet run --project src/Decision.Cli --` に置き換えてください。

```powershell
.\Decision.Cli.exe list
.\Decision.Cli.exe test --mode mock
```

macOS や Linux では、アプリ内の同梱バイナリ（macOS の場合: `/Applications/Decision Studio.app/Contents/Resources/app/Decision.Cli`）またはソースから実行します。

```sh
CLI="/Applications/Decision Studio.app/Contents/Resources/app/Decision.Cli"
"$CLI" list
"$CLI" test --mode mock
```

`list` でプロファイルのキーを確認できます。`test` はキーを省略すると全プロファイルをテストします。失敗時は終了コードが 0 以外になるため、CI でも使えます。

## 自分のデータで実行する

次のコマンドは Live でデータを送ります。`run` は 1 件の判定、`pipeline-run` は一括処理です。後者は実行前に入力先、スクリプト、後続処理を確認してください。

```powershell
$profileKey = Read-Host "Profile key"
.\Decision.Cli.exe run $profileKey --text (Read-Host "Text") --mode live

.\Decision.Cli.exe pipelines
$pipelineKey = Read-Host "Pipeline key"
.\Decision.Cli.exe pipeline-run $pipelineKey --mode live --output .\results.xlsx
```

macOS や Linux では次のように実行します。

```sh
CLI="/Applications/Decision Studio.app/Contents/Resources/app/Decision.Cli"
printf "Profile key: "; read -r profile_key
printf "Text: "; read -r text
"$CLI" run "$profile_key" --text "$text" --mode live

"$CLI" pipelines
printf "Pipeline key: "; read -r pipeline_key
"$CLI" pipeline-run "$pipeline_key" --mode live --output ./results.xlsx
```

リポジトリの [PowerShell スクリプト](../scripts/Invoke-Decision.ps1) を使うと、判定結果を変数に受け取れます。

```powershell
$result = .\scripts\Invoke-Decision.ps1 -Profile $profileKey -Text (Read-Host "Text") -Mode live
$result.route
```

## macOS / Linux で定期実行する

画面の定期実行機能は Windows タスクスケジューラ専用です。macOS では `launchd`、Linux（または macOS）では `cron` を使います。`--profiles` / `--pipelines` でパスを明示し、API キーは環境変数で渡してください。

### macOS (`launchd`)

`~/Library/LaunchAgents/io.github.yt3trees.decisionstudio.daily.plist` などの plist を作成します。

```xml
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>io.github.yt3trees.decisionstudio.daily</string>
  <key>ProgramArguments</key>
  <array>
    <string>/Applications/Decision Studio.app/Contents/Resources/app/Decision.Cli</string>
    <string>pipeline-run</string>
    <string>Sample/my-pipeline</string>
    <string>--profiles</string><string>/Users/you/Library/Application Support/DecisionStudio/workspace/profiles</string>
    <string>--pipelines</string><string>/Users/you/Library/Application Support/DecisionStudio/workspace/pipelines</string>
    <string>--mode</string><string>live</string>
  </array>
  <key>StartCalendarInterval</key>
  <dict><key>Hour</key><integer>9</integer><key>Minute</key><integer>0</integer></dict>
  <key>StandardOutPath</key><string>/Users/you/Library/Logs/DecisionStudio/daily.log</string>
  <key>StandardErrorPath</key><string>/Users/you/Library/Logs/DecisionStudio/daily.err.log</string>
</dict>
</plist>
```

`launchctl load ~/Library/LaunchAgents/io.github.yt3trees.decisionstudio.daily.plist`（または `launchctl bootstrap gui/$(id -u) <plist>`）で登録します。

### Linux / macOS (`cron`)

```cron
0 9 * * * /path/to/Decision.Cli pipeline-run Sample/my-pipeline --profiles /path/to/profiles --pipelines /path/to/pipelines --mode live >> /tmp/decision-daily.log 2>&1
```

## MCP で接続する

1. サイドバーで **MCP / CLI 連携** を開き、対象のプロジェクトフォルダを指定します。
2. 変更内容を確認して `.mcp.json` に登録します。
3. 接続先のエージェントから `list_decision_profiles` を呼び、対象のキーが見えることを確認します。

1 件の判定は `run_decision_profile`、テストは `run_decision_tests` を使います。フォルダ全体を処理する場合は `run_decision_folder` に `dryRun: true` を指定して対象を確認し、実行時に `false` に変えます。

パイプラインは `list_decision_pipelines` で探し、`run_decision_pipeline` で実行します。`trial: true` を指定すると最大 3 件を試し、後続処理を省きます。

### 最小権限の MCP 運用

外部 MCP モード（`Decision.Mcp`）では、既定でファイル・フォルダ操作がワークスペース（`profiles` / `pipelines` およびその親ワークスペース）内に制限され、`allowScripts: true` によるスクリプト自動実行も無効です。

- 追加のフォルダを許可する必要がある場合のみ、`--allowed-root <path>` または `DECISION_MCP_ALLOWED_PATHS`（macOS/Linux は `:`、Windows は `;` 区切り）を指定してください。
- 信頼できるパイプラインでのみ、`--allow-scripts` または `DECISION_MCP_ALLOW_SCRIPTS=1` で `allowScripts: true` を有効化してください。
- 危険な OS / ランタイム環境変数（`DYLD_*`、`LD_*`、`PYTHON*`、`PATH`、`BASH_ENV`、`NODE_OPTIONS`、`*_PROXY` 等）はパイプライン定義およびシークレット更新時に常に拒否されます。
