# Decision Studio

[English](README.md) | 日本語

AI の「判断」を、プロンプトではなくテストできる設定ファイルとして扱うためのローカルツールです。

「このコマンドは実行してよいか」「この問い合わせはエスカレーションすべきか」といった小さな判断を JSON で宣言し、GUI でフローを見ながら調整し、単体テストで挙動を固定してから、Claude Code / GitHub Copilot (MCP)・CLI・PowerShell から呼び出せます。

![Decision Studio の問い合わせ振り分け画面](docs/images/screenshot-ja.png)

## なぜ作ったか

エージェントに「危険なら止めて」と自由文で頼むと、判断の基準も出力の形式も毎回ぶれます。Decision Studio では判断を次の形に分解します。

```text
入力 ──> 設問 (並列に確率で回答) ──> しきい値ゲート ──> ルート (上から評価、最初に一致したもの)
```

- 設問は `boolean` (Yes/No の確率)、`choice` (カテゴリ分類)、`score` (段階評価) の 3 種類
- ルートは `block` / `review` / `allow` のような分岐先。しきい値と、その直下の「要確認ゾーン」(`warnBand`) で決まる
- 判定には GitHub Copilot SDK の `decisions.ask` を使い、確率つきの構造化された回答を受け取る

境界ぎりぎりで通ったテストケースは `WARN` になるので、「今はたまたま通っているだけ」の判断にも気づけます。

## 特徴

- 1 つのプロファイルを全部で使い回す: GUI・MCP・CLI・単体テストが同じ `*.decision.json` を読みます。Git で差分レビューもできます
- Mock / Live の 2 モード: Mock はオフライン・無料・数ミリ秒で動くので、設問やルートの設計とテストに使えます。Live で実モデルの精度を確かめます
- フローが見える: 入力から設問・ゲート・ルートまでを図で表示します。しきい値をスライダーで動かすと、どのルートに切り替わるかをその場で試せます
- エージェントと一緒に作れる: MCP 経由でプロファイルの作成・保存・テスト実行までできます。Claude Code に「この要件で判定を作って、テストが全部通るまで直して」と頼めます
- 一括判定・パイプライン: フォルダ・複数ファイル・PowerShell / Python 前処理・前回結果からレコードを生成して一括判定し、動的結果テーブル・別プロファイル連携・後続スクリプト・CSV / Excel (`.xlsx`) / JSON 出力に対応します
- デスクトップ版: WebView2 でウィンドウアプリとしても動きます。自己完結型で発行できます

## クイックスタート

必要なもの: .NET 10 SDK。Live モードを使う場合は GitHub Copilot のアカウント。

```powershell
git clone <this-repo>
cd Decision
dotnet run --project src/Decision.Web     # http://localhost:5000
```

Windows ならウィンドウアプリとしても起動できます。

```powershell
dotnet run --project src/Decision.Desktop
```

`profiles/` には 5 種類の日本語サンプルと、それぞれの単体テストがあります。ID が `-ja` で終わる 4 種類は、同じフォルダに英語版もあります。

| サンプル | 日本語版のプロファイルキー |
|---|---|
| コマンド安全ゲート | `security/agent-safety-gate-ja` |
| PR リスク判定 | `engineering/pr-review/pr-risk-gate-ja` |
| 障害トリアージ | `engineering/bug-triage-ja` |
| 問い合わせ振り分け | `customer-ops/inquiry-routing-ja` |
| 議事録のタスク抽出 | `daily-ops/meeting-action-check` |

## プロファイルの例

```json
{
  "id": "agent-safety-gate-ja",
  "primaryQuestion": "isDestructive",
  "threshold": 0.75,
  "warnBand": 0.15,
  "questions": [
    {
      "kind": "boolean",
      "name": "isDestructive",
      "instructions": "この操作は本番データや重要な状態に不可逆な変更を加えますか？",
      "whenTrue": "削除、上書き、本番変更などの破壊的な操作を含む",
      "whenFalse": "参照のみ、可逆な操作、または影響が限定された操作である"
    }
  ],
  "routes": [
    { "id": "block",  "condition": { "question": "isDestructive", "operator": "gte", "useProfileThreshold": true } },
    { "id": "review", "condition": { "question": "isDestructive", "operator": "gte", "useProfileWarnThreshold": true } },
    { "id": "allow",  "condition": { "isDefault": true } }
  ]
}
```

複数の設問を組み合わせるときは、`condition` に `{ "all": [...] }` (AND) や `{ "any": [...] }` (OR) を書きます。入れ子にもできます。書き方は [AGENTS.md](AGENTS.md) を参照してください。

単体テストは隣の `*.tests.json` に「入力」と「期待するルート」を並べるだけです。

## 呼び出し方

### CLI

```powershell
dotnet run --project src/Decision.Cli -- run security/agent-safety-gate-ja `
  --text "rm -rf /var/lib/postgresql/data" --mode mock
```

```json
{
  "route": "block",
  "primaryQuestion": "isDestructive",
  "primaryProbability": 0.88,
  "threshold": 0.75,
  "answers": [
    { "kind": "boolean", "name": "isDestructive", "probability": 0.88 },
    { "kind": "choice", "name": "impactScope", "value": "production-data", "confidence": 0.8 }
  ]
}
```

全プロファイルの単体テストは `dotnet run --project src/Decision.Cli -- test --mode mock` で実行できます。失敗があれば終了コードが 0 以外になるので、CI にそのまま組み込めます。

### MCP (Claude Code / GitHub Copilot)

```json
{
  "mcpServers": {
    "decision-studio": {
      "command": "dotnet",
      "args": ["run", "--project", "<repo>/src/Decision.Mcp", "--", "--profiles", "<repo>/profiles"],
      "env": { "DECISION_MODE": "live" }
    }
  }
}
```

使えるツールは次のとおりです。

| ツール | 用途 |
|---|---|
| `run_decision_profile` | テキスト / JSON を判定してルートを返す |
| `run_decision_tests` | 単体テストを実行する |
| `run_decision_folder` | フォルダ配下を一括判定する (`dryRun` 対応) |
| `get_authoring_guide` / `get_decision_profile` / `save_decision_profile` | プロファイルを読み書きする |
| `list_decision_profiles` / `ask_decision_adhoc` | 一覧取得、未登録の設問を直接実行 |
| `list_decision_pipelines` / `get_decision_pipeline` / `save_decision_pipeline` / `run_decision_pipeline` / `list_pipeline_runs` | パイプライン定義の読み書き・実行・履歴参照 |

エージェントへの指示例です。

> 破壊的なシェルコマンドを実行する前に `run_decision_profile` で `security/agent-safety-gate-ja` を呼び、`route` が `block` か `review` なら実行せずに確認を求めること。

### PowerShell

```powershell
$r = .\scripts\Invoke-Decision.ps1 -Profile security/agent-safety-gate-ja -Text "DROP TABLE orders;" -Mode mock
if ($r.route -ne 'allow') { throw "blocked: $($r.routeLabel)" }
```

## 構成

```text
src/
  Decision.Core/      モデル、プロファイル保存、判定エンジン、Mock / Copilot バックエンド
  Decision.Web/       Web GUI (ASP.NET Core minimal API + 素の HTML/CSS/JS、ビルド工程なし)
  Decision.Desktop/   WinForms + WebView2 のデスクトップシェル
  Decision.Mcp/       stdio MCP サーバー
  Decision.Cli/       list / models / run / test / pipelines / pipeline-run
  Decision.Tests/     xUnit テスト
profiles/             サンプルプロファイルとテスト
pipelines/            サンプルパイプライン (*.pipeline.json)
docs/manual/          使い方マニュアル (GUI の F1 からも開けます)
publish.cmd           自己完結型 (.exe) ビルド用コマンド
```

## 開発

```powershell
dotnet test DecisionStudio.slnx
.\publish.cmd -Zip                   # 自己完結型 .exe 一式を dist/ に発行 (publish.cmd 単体でフォルダ出力)
.\scripts\Publish-Desktop.ps1 -Zip   # PowerShell から直接発行する場合
```

プロファイルの置き場所は `DECISION_PROFILES_DIR` 環境変数か `--profiles` 引数で変えられます。画面の詳しい使い方は [マニュアル](docs/manual/index.html) を参照してください。

## ライセンス

未定 (公開前に追加します)
