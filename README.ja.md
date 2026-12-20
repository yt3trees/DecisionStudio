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
- フローが見える: 入力から設問・ゲート・ルートまでを図で表示します。しきい値をスライダーで動かすと、どのルートに切り替わるかをその場で試せます。テスト結果では合格率スコアカード・混同行列・保存済み vs 編集中の比較も確認できます
- 迷ったときの扱いを決められる: モデルの確信度・上位 2 候補の確率差・同点でルートを分けたり、迷った回答だけ上位モデルに回したり (STEP 4) できます。テストタブの「自動化率と正答率」で、確信度がいくつ以上なら自動処理してよいかを確かめられます
- 決定的なチェックは AI に任せない: JSON 入力の項目 (前処理で計算した検算結果など) をルート条件で直接比べられるので、計算で決まることは確実に分岐できます
- アプリ内 AI チャット & MCP 連携: GUI 右上の AI ボタン (Ctrl+J) から Claude Code CLI / GitHub Copilot SDK と対話しながら、差分プレビュー付きでプロファイル・パイプライン・試す入力を編集できます。外部エージェントから MCP 経由で作成・保存・テスト実行もできます
- ノードキャンバス・パイプライン: フォルダ・複数ファイル・PowerShell / Python 前処理・前回結果からレコードを生成してストリーミング一括判定します。前処理直後の機械的条件分岐 (AI を使わずに複数プロファイルまたは AI スキップ直接処理へ振り分け)、ルート別レーンやネスト連鎖、変数チップ・`/` 補完・拡大モーダル付きスクリプトエディタ、テーブル / ボード切替、しきい値ヒストグラム、CSV / Excel (`.xlsx`) / JSON 出力に対応します
- デスクトップ版 & 柔軟な保存先: Windows では WebView2 のウィンドウアプリ (自己完結型発行対応) として、macOS / Linux では `./dotnet-run.sh` で Web GUI を動かせます。保存先フォルダは GUI の設定画面からも変更・永続化できます

## クイックスタート

必要なもの: .NET 10 SDK。Live モードを使う場合は GitHub Copilot のアカウント。

```powershell
git clone <this-repo>
cd DecisionStudio
dotnet run --project src/Decision.Web     # http://localhost:5000 (Windows: .\dotnet-run.cmd / macOS・Linux: ./dotnet-run.sh)
```

Windows ならウィンドウアプリとしても起動できます。

```powershell
dotnet run --project src/Decision.Desktop # または .\desktop-run.cmd
```

`profiles/Sample/` には日本語サンプルとそれぞれの単体テストがあり、ID が `-ja` で終わるプロファイルは同じフォルダに英語版もあります。また `pipelines/Sample/` には多段判定・請求書/経費チェック・機械的条件分岐＆AI スキップ (`Sample/multi-branch-triage-sample`) などのサンプルパイプラインがあります。

| サンプル | 日本語版のプロファイルキー |
|---|---|
| コマンド安全ゲート | `Sample/security/agent-safety-gate-ja` |
| PR リスク判定 | `Sample/engineering/pr-review/pr-risk-gate-ja` |
| 障害トリアージ | `Sample/engineering/bug-triage-ja` |
| 問い合わせ振り分け | `Sample/customer-ops/inquiry-routing-ja` |
| 問い合わせ振り分け (AND/OR 複合条件) | `Sample/customer-ops/inquiry-routing-andor-ja` |
| 議事録のタスク抽出 | `Sample/daily-ops/meeting-action-check` |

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

複数の設問を組み合わせるときは、`condition` に `{ "all": [...] }` (AND) や `{ "any": [...] }` (OR) を書きます。入れ子にもできます。モデルの迷い具合で分けるときは `"field": "confidence"` (または `margin` / `tied`)、JSON 入力の値で分けるときは `{ "input": "checks.totalMatches", ... }` を書きます。迷った回答を上位モデルに回すときはプロファイルに `escalation` を書きます。書き方は [AGENTS.md](AGENTS.md) を参照してください。

単体テストは隣の `*.tests.json` に「入力」と「期待するルート」を並べるだけです。

## パイプライン (前処理・機械分岐・AI 判定・後続処理)

判定ルール (`profiles/**/*.decision.json`) と、データの取り込み・前処理・後続処理 (`pipelines/**/*.pipeline.json`) を分離して管理する仕組みです。「1 ファイル = 1 判定」に限らず、フォルダ配下のファイル・CSV や Excel の各行・ログの塊・前回実行結果から複数レコードを生成し、一括判定から結果別のアクションまでをノードキャンバス上で組み立てられます。

```text
STEP 1 入力 (フォルダ / ファイル / スクリプト / 前回結果)
  │
  ▼
STEP 2 前処理・AI 入力 (PowerShell / Python で検算・抽出 + テンプレート整形)
  │
  ├── 単一プロファイル ─────────────────────────────────────────┐
  │                                                            ▼
  └── STEP 2.5 条件で分岐 (AI 呼び出し 0 回)               STEP 3 判定 (AI)
        ├── 機械確定 (重複・欠落・少額規定など) ──> AI スキップ (コスト 0) ──┐
        └── 種別ごとに振り分け ──> 専用 AI プロファイル A / B / ...         │
                                    │                                    │
                                    ▼                                    ▼
                              STEP 4 後続処理 (ルート別スクリプト / 別プロファイル連鎖 / 全件完了集計)
```

- STEP 1 入力: 「フォルダ」「ファイル」「スクリプト」「前回結果」から対象を読み込みます。CSV 行・JSON 配列の自動展開や、除外パターン・本文キーワード・更新日時・最大件数の絞り込みに対応します
- STEP 2 前処理・AI 入力: 明細検算・日付比較・重複検出・マスタ照合など手順で正解が決まるチェックは PowerShell / Python スクリプトで計算し、JSON (`checks` など) として AI に渡します。AI には意味の判断だけを任せます
- STEP 3 判定 (単一 / 条件で分岐): 1 つのプロファイルで全件を判定するほか、「条件で分岐 (複数)」に切り替えると前処理の結果で AI を使わず複数プロファイルへ振り分けられます。機械的に確定したレコードは「AI なし (直接後続処理へ)」に流すことで API コスト 0 のまま後続処理へ進めます
- STEP 4 後続処理 & 連鎖判定: ルートごと、または全件完了時に PowerShell / Python スクリプト (まとめて `$Records` / 1 件ずつ `$Record`) や別プロファイルへの連鎖判定を繋げられます。スクリプトは既定で実行前承認 (`pending_approval`) が入り安全に運用できます
- 実行結果と分析: 実行中はストリーミングで結果が積み上がり、表 / ボード切替・分岐チップでの絞り込み・しきい値ヒストグラム・1 件ごとの足あと (レコードトレイル)・CSV / Excel (`.xlsx`) / JSON 出力に対応します

![基本の 4 ステップパイプライン (請求書リスク一括チェック)](docs/images/pipeline-basic-ja.png)

前処理直後の機械的条件分岐と AI スキップを使った例 (`Sample/multi-branch-triage-sample`) です。キャンバス上では AI 判定ノードが紫 (`✦ 3 · 判定`)、AI スキップが破線 (`3 · AI なし`) で区別されます。

![機械的条件分岐と AI スキップのフロー画面](docs/images/pipeline-branches-ja.png)

実行結果ドロワーでは、ルート別のボード表示・分岐チップでの絞り込み・選択レコードの足あと (どの分岐と後続処理を通ったか) を 1 画面で確認できます。

![パイプライン実行結果のボード表示とレコードトレイル](docs/images/pipeline-branches-results-ja.png)

### サンプルパイプライン (`pipelines/Sample/`)

| パイプラインキー | 概要 |
|---|---|
| `Sample/multi-branch-triage-sample` | 前処理で重複・欠落・少額規定を機械計算し、AI スキップ (2 分岐) と専用 AI プロファイル (3 分岐) へ振り分ける総合サンプル (外部ファイル不要で即実行可) |
| `Sample/invoice-risk-batch` | 請求書の検算・重複・取引先マスタ照合を前処理で行い、`checks` + 本文で一括判定 |
| `Sample/expense-claim-batch` | 経費申請 CSV (`claims.csv`) の各行を前処理チェックして一括判定・正解表と突き合わせ |
| `Sample/pr-to-security-chain-sample` | ルート別レーンから別プロファイルへ連鎖判定し、さらにネストした後続スクリプトを実行 |
| `Sample/log-triage-sample` | 前処理スクリプトでサンプルログをレコード化して一括トリアージ |
| `Sample/design-review-sample` | 設計書・変更概要の一括レビュー判定 |
| `Sample/excel/excel-to-excel-*` | Excel 入出力テンプレート 3 種 (`ImportExcel` / Excel COM / Python) |

### ポータブル版として配布する

アプリをインストールしたくない人には、1 つのパイプラインと必要なプロファイルだけを書き出して渡せます。受け取った人は zip を展開し、`input/` にファイルを置いて `run.cmd` を実行するだけです (結果は `output/` に `.xlsx` / `.json`)。受け取る人は Claude Code または GitHub Copilot を使える前提です。

```powershell
Decision.Cli.exe export-pipeline Sample/invoice-risk-batch [--out <dir>] [--definitions-only] [--no-tests] [--include-input-samples] [--no-zip]
```

GUI ではパイプライン画面の「ポータブル版を書き出す」から、同じ書き出しができます。「実行ファイルも同梱」(約 430 MB、何もインストール不要) と「定義だけ」(数 KB) を選べます。LLM / エージェントの後続処理があるパイプラインは、実行時に Claude Code か GitHub Copilot を選べます。詳細はマニュアルの「パイプラインをポータブル版で配布する」を参照してください。

## 呼び出し方

### CLI

```powershell
dotnet run --project src/Decision.Cli -- run Sample/security/agent-safety-gate-ja `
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

パイプラインも CLI から前処理プレビューや一括実行・Excel 出力ができます。

```powershell
dotnet run --project src/Decision.Cli -- pipelines
dotnet run --project src/Decision.Cli -- pipeline-preprocess Sample/multi-branch-triage-sample
dotnet run --project src/Decision.Cli -- pipeline-run Sample/multi-branch-triage-sample --mode mock --output .\out\result.xlsx
```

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

> 破壊的なシェルコマンドを実行する前に `run_decision_profile` で `Sample/security/agent-safety-gate-ja` を呼び、`route` が `block` か `review` なら実行せずに確認を求めること。

### PowerShell

```powershell
$r = .\scripts\Invoke-Decision.ps1 -Profile Sample/security/agent-safety-gate-ja -Text "DROP TABLE orders;" -Mode mock
if ($r.route -ne 'allow') { throw "blocked: $($r.routeLabel)" }
```

## Jev バックエンド (任意)

GitHub Copilot のほかに、TypeSafe AI の判断モデル Jev でも判定できます。GUI の「設定」→「判定エンジン」で、model 未指定のプロファイルをどちらで判定するかを切り替え、各エンジンの「接続チェック」で今使えるかを確かめられます (Copilot はサインインとモデル一覧、Jev はキーとモデル一覧を確認し、課金される判定は実行しません)。環境変数 `TYPESAFE_API_KEY` を設定する (またはアプリの設定にキーを保存する。設定ファイルには平文で保存されます) と、モデル選択に `jev-*` が表示されます。プロファイルの `model` に `jev-latest` (`jev-preview`、`jev-1.14.0` なども可) を書くと Jev で判定されます。それ以外のモデルは従来どおり Copilot を使い、model 未指定のプロファイルは設定で選んだプロバイダーに従います。

Jev は日本語が英語ほどの品質ではないため、自分のテストで確かめてから使ってください。「既定の Jev モデル」は一覧から選ぶほか、`jev-1.17.0` のようにバージョンを直接入力できます。

## OpenAI / Microsoft Foundry バックエンド (任意)

「設定」→「判定エンジン」で OpenAI と Microsoft Foundry の判定特化モデルも選べます。チャットモデルは使いません。プロファイルの `model` に `openai:gpt-6-luna` や `foundry:<デプロイ名>` を書くと、そのプロファイルだけ切り替えられます。

- OpenAI: Decisions API (`POST /v1/decisions`) で判定モデル `gpt-6-luna` を呼びます。API キー (または環境変数 `OPENAI_API_KEY`) を設定します。OpenAI 互換サーバーを使うときはベース URL (`OPENAI_BASE_URL`) も指定します。
- Microsoft Foundry: Microsoft-Decision-1.1 をデプロイし、リソースのエンドポイント (`https://<resource>.services.ai.azure.com/`。ポータルの URL をそのまま貼り付けても、ホスト部分だけを使います)、API キー、デプロイ名を設定します。環境変数 `AZURE_OPENAI_ENDPOINT` と `AZURE_OPENAI_API_KEY` も使えます。`/providers/microsoft/v1/systemone` を呼び出します。

どちらもすべての設問を 1 回の呼び出しで判定し、設問ごとの確率を返します。choice の選択肢は 2〜255 個、score の段階は 2〜10 個です。以前の版で保存した `gpt-4.1-mini` などのチャットモデル設定は、`gpt-6-luna` として扱います。

画像の判定について: Copilot の判定 API が受け付けるのは text と JSON だけで、画像は扱えません。Jev の API は画像と画像内の位置 (Box) を返す設問を実験的に提供していますが、Decision Studio はまだ対応していません。

## 構成

```text
src/
  Decision.Core/      モデル、プロファイル保存、判定エンジン、Mock / Copilot バックエンド、AI チャット
  Decision.Web/       Web GUI (ASP.NET Core minimal API + 素の HTML/CSS/JS、ビルド工程なし)
  Decision.Desktop/   WinForms + WebView2 のデスクトップシェル
  Decision.Mcp/       stdio MCP サーバー
  Decision.Cli/       list / models / run / test / pipelines / pipeline-preprocess / pipeline-run / pipeline-schedule
  Decision.Tests/     xUnit テスト
profiles/Sample/      サンプルプロファイルとテスト
pipelines/Sample/     サンプルパイプライン (*.pipeline.json)
docs/manual/          使い方マニュアル (GUI の F1 からも開けます)
dotnet-run.cmd / .sh  Web GUI 起動スクリプト (Windows / macOS・Linux)
publish.cmd           自己完結型 (.exe) ビルド用コマンド
```

## 開発

```powershell
dotnet test DecisionStudio.slnx
.\publish.cmd -Zip                   # 自己完結型 .exe 一式を dist/ に発行 (publish.cmd 単体でフォルダ出力)
.\scripts\Publish-Desktop.ps1 -Zip   # PowerShell から直接発行する場合
```

発行先には単一ファイルの実行ファイルが 3 つ (`DecisionStudio.exe`、`Decision.Mcp.exe`、`Decision.Cli.exe`) 並び、それぞれが .NET ランタイムとネイティブ DLL を内包します。GitHub Copilot のランタイム (`runtimes\<rid>\native`)、`wwwroot`、`docs`、`profiles`、`pipelines` はフォルダのまま隣に置きます。Copilot SDK はディスク上の `copilot.exe` を起動し、Web 画面のファイルやプロファイルは編集できるファイルとして扱うためです。コピーするときはフォルダごと移してください。

プロファイルの置き場所はサイドバー下部の「設定」→「保存先フォルダ」から変更・永続化できるほか、`DECISION_PROFILES_DIR` 環境変数や `--profiles` 引数でも指定できます (優先順位: `--profiles` > `DECISION_PROFILES_DIR` > GUI 設定 > 既定の `profiles/`)。画面の詳しい使い方は [マニュアル](docs/manual/index.html) を参照してください。

## ライセンス

未定 (公開前に追加します)
