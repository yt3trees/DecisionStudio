[README](../README.ja.md) · [起動と設定](setup.ja.md) · [画面操作](workflows.ja.md) · [外部連携](automation.ja.md) · [English](setup.md)

# 起動と AI の設定

## Windows 版を起動する

[Releases](https://github.com/yt3trees/DecisionStudio/releases) の Windows x64 用 ZIP を展開し、`DecisionStudio.exe` を起動します。別の場所に移すときは、実行ファイルと一緒にフォルダごと移してください。

## Mac 版を起動する

macOS 14 以降で動きます。[Releases](https://github.com/yt3trees/DecisionStudio/releases) から、Apple シリコンの Mac は `DecisionStudio-osx-arm64.dmg`、Intel の Mac は `DecisionStudio-osx-x64.dmg` をダウンロードします。開いたら、Decision Studio をアプリケーションフォルダに入れてください。

Apple の公証を受けていない版は、初回に警告が出て開けません。警告を閉じてから、システム設定 → プライバシーとセキュリティ の「このまま開く」を押してください。

- プロファイル、パイプライン、見本、履歴は `~/Library/Application Support/DecisionStudio/workspace` に保存します。メニューの ファイル → データのフォルダを開く で開けます。アプリを入れ替えても残ります。
- PowerShell のスクリプトを使うには `brew install powershell` で PowerShell 7 を入れます。
- 組み込みの SQL Server・Outlook コネクタ、Excel や Outlook の COM を使うスクリプト、Windows OCR、Windows タスクへの定期実行の登録、ポータブル版の書き出しは Windows でだけ使えます。
- 自動更新はありません。メニューの Decision Studio → 最新版を入手 から新しい DMG をダウンロードして入れ替えます。
- 起動に失敗したときの記録は `~/Library/Logs/DecisionStudio/server.log` にあります。

### Mac からのアンインストール

Decision Studio を終了し、完全に削除する場合は以下の場所を削除します。

- `/Applications/Decision Studio.app`
- `~/Library/Application Support/DecisionStudio/`（ワークスペース、`settings.json`、`pipeline-secrets.json`、`guard-endpoint.json`）
- `~/.local/share/DecisionStudio/`（旧ビルドの設定・秘密値が残っている場合）
- `~/Library/Logs/DecisionStudio/`
- `~/Library/Preferences/io.github.yt3trees.decisionstudio.plist`

## 判定に使う AI を選ぶ

**設定 → 判定エンジン** で接続先を選び、接続を確認します。プロファイルでモデルを指定している場合は、その指定が優先されます。

| 接続先 | 用意するもの |
|---|---|
| GitHub Copilot | Copilot を使えるアカウントでサインイン |
| Jev | API キー（`TYPESAFE_API_KEY`） |
| OpenAI | API キー（`OPENAI_API_KEY`）。接続先を変える場合は `OPENAI_BASE_URL` |
| Microsoft Foundry | エンドポイント（`AZURE_OPENAI_ENDPOINT`）、API キー（`AZURE_OPENAI_API_KEY`）、デプロイ名 |

アプリに保存した API キーやパイプラインの秘密値は、Windows では Windows DPAPI でユーザーごとに暗号化されます（`%LOCALAPPDATA%\DecisionStudio\`）。macOS（`~/Library/Application Support/DecisionStudio/`）と Linux（`~/.local/share/DecisionStudio/`）では平文・所有者のみ読み書き可能（`0600`）な権限で保存されます。API キーをファイルに残したくない場合は、キーの入力欄を空にして、起動前に環境変数を設定してください。

「まとめて質問」とパイプラインの「使う」画面では、判定に Live を使います。接続前にルールだけを確かめるには、プロファイルのテストで Mock を選びます。

## ソースから起動する

.NET 10 SDK を用意し、リポジトリのルートで実行します。

```sh
dotnet run --project src/Decision.Web
```

[localhost:5000](http://localhost:5000) を開きます。Web 画面と API に認証はありません。手元の PC で利用してください。Windows のデスクトップ版は `dotnet run --project src/Decision.Desktop` で起動できます。

保存先は **設定 → 保存先フォルダ** で変更できます。複数の指定がある場合は `--profiles`、`DECISION_PROFILES_DIR`、画面の設定、`profiles/` の順に優先します。

## 更新と開発

署名付きの Windows 版では **ヘルプ → 更新** で安定版、main の最新版、手動確認を選べます。更新前に編集内容を保存し、実行中のパイプライン、CLI、MCP を終了してください。署名なしの旧版からは、初回のみ署名付き ZIP を手動で導入します。

- テストは `dotnet test DecisionStudio.slnx` で実行します。画面テストは既定で Microsoft Edge を使います。省略する場合は `DECISION_SKIP_UI_TESTS=1` を設定します。
- Windows 用 ZIP は `.\publish.cmd -Zip` で `dist/` に作成します。[配布版の署名と更新](updates.md)も参照してください。
- Mac 用 DMG は、Mac で `scripts/publish-mac.sh` を実行して `dist/` に作成します。.NET 10 SDK と Xcode のコマンドラインツールが必要です。
