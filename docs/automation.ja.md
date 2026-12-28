[README](../README.ja.md) · [起動と設定](setup.ja.md) · [画面操作](workflows.ja.md) · [外部連携](automation.ja.md) · [English](automation.md)

# CLI・PowerShell・MCP 連携

## CLI で判定をテストする

配布版は展開先で `.\Decision.Cli.exe` を使います。ソースから実行するときは、リポジトリのルートで `.\Decision.Cli.exe` を `dotnet run --project src/Decision.Cli --` に置き換えてください。

```powershell
.\Decision.Cli.exe list
.\Decision.Cli.exe test --mode mock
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

リポジトリの [PowerShell スクリプト](../scripts/Invoke-Decision.ps1) を使うと、判定結果を変数に受け取れます。

```powershell
$result = .\scripts\Invoke-Decision.ps1 -Profile $profileKey -Text (Read-Host "Text") -Mode live
$result.route
```

## MCP で接続する

1. サイドバーで **MCP / CLI 連携** を開き、対象のプロジェクトフォルダを指定します。
2. 変更内容を確認して `.mcp.json` に登録します。
3. 接続先のエージェントから `list_decision_profiles` を呼び、対象のキーが見えることを確認します。

1 件の判定は `run_decision_profile`、テストは `run_decision_tests` を使います。フォルダ全体を処理する場合は `run_decision_folder` に `dryRun: true` を指定して対象を確認し、実行時に `false` に変えます。

パイプラインは `list_decision_pipelines` で探し、`run_decision_pipeline` で実行します。`trial: true` を指定すると最大 3 件を試し、後続処理を省きます。
