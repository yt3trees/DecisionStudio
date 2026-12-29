[README](../README.ja.md) · [起動と設定](setup.ja.md) · [画面操作](workflows.ja.md) · [外部連携](automation.ja.md) · [English](setup.md)

# 起動と AI の設定

## Windows 版を起動する

[Releases](https://github.com/yt3trees/DecisionStudio/releases) の Windows x64 用 ZIP を展開し、`DecisionStudio.exe` を起動します。別の場所に移すときは、実行ファイルと一緒にフォルダごと移してください。

## 判定に使う AI を選ぶ

**設定 → 判定エンジン** で接続先を選び、接続を確認します。プロファイルでモデルを指定している場合は、その指定が優先されます。

| 接続先 | 用意するもの |
|---|---|
| GitHub Copilot | Copilot を使えるアカウントでサインイン |
| Jev | API キー（`TYPESAFE_API_KEY`） |
| OpenAI | API キー（`OPENAI_API_KEY`）。接続先を変える場合は `OPENAI_BASE_URL` |
| Microsoft Foundry | エンドポイント（`AZURE_OPENAI_ENDPOINT`）、API キー（`AZURE_OPENAI_API_KEY`）、デプロイ名 |

アプリに保存した API キーは Windows では DPAPI で暗号化され、Linux/macOS では所有者のみ読み書き可能（`0600`）な権限で設定ファイルに保存されます。ファイルに残したくない場合は、キーの入力欄を空にして、起動前に環境変数を設定してください。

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
