# Decision Studio

[English](README.md) | 日本語

AI の「判断」を、プロンプトではなくテストできる設定ファイルとして扱うためのローカルツールです。

**パイプライン**で、データを読み込んでから結果を書き出すまでの手順を組み立てます。その中で使う設問や判定ルールをまとめたものが**プロファイル**です。同じプロファイルを複数のパイプラインで使えます。

![経費精算のパイプライン。CSV を読み込み、金額の照合結果と AI の回答をプロファイルのルールに照らして、差し戻し・要確認・承認に振り分け、結果を書き出します。](docs/images/overview-ja.svg)

プロファイルは JSON で保存します。GUI でフローを見ながら調整し、単体テストで挙動を確かめてから、Claude Code / GitHub Copilot (MCP)・CLI・PowerShell から直接呼び出せます。

## なぜ作ったか

エージェントに「危険なら止めて」と自由文で頼むと、判断の基準も出力の形式も毎回ぶれます。

AI は入力に対する複数の設問に並行して答えます。Decision Studio はその回答をルールと上から順に照らし合わせ、最初に条件を満たしたルートを選びます。

- 設問は `boolean` (Yes/No の確率)、`choice` (カテゴリ分類)、`score` (段階評価) の 3 種類
- ルートは `block` / `review` / `allow` のような分岐先。しきい値と、その直下の「要確認ゾーン」(`warnBand`) で決まる
- 判定には GitHub Copilot SDK の `decisions.ask` を使い、確率つきの構造化された回答を受け取る

境界ぎりぎりで通ったテストケースは `WARN` になるので、「今はたまたま通っているだけ」の判断にも気づけます。

![Decision Studio の問い合わせ振り分け画面](docs/images/screenshot-ja.png)

## 特徴

- 使うと編集: 保存済みのパイプラインは、実行して結果と理由を見るだけの「使う」画面で開きます。「違う」を押すと AI が直し方を提案し、フローや設定は「編集」で変えられます
- 1 つのプロファイルを全部で使い回す: GUI・MCP・CLI・単体テストが同じ `*.decision.json` を読みます。Git で差分レビューもできます
- Mock / Live の 2 モード: Mock はオフライン・無料・数ミリ秒で動くので、設問やルートの設計とテストに使えます。Live で実モデルの精度を確かめます
- フローが見える: 入力から設問・ゲート・ルートまでを図で表示します。しきい値をスライダーで動かすと、どのルートに切り替わるかをその場で試せます。テスト結果では合格率スコアカード・混同行列・保存済み vs 編集中の比較も確認できます
- 迷ったときの扱いを決められる: モデルの確信度・上位 2 候補の確率差・同点でルートを分けたり、迷った回答だけ上位モデルに回したり (STEP 4) できます。テストタブの「自動化率と正答率」で、確信度がいくつ以上なら自動処理してよいかを確かめられます
- 決定的なチェックは AI に任せない: JSON 入力の項目 (前処理で計算した検算結果など) をルート条件で直接比べられるので、計算で決まることは確実に分岐できます
- アプリ内 AI チャット & MCP 連携: GUI 右上の AI ボタン (Ctrl+J) から Claude Code CLI / GitHub Copilot SDK と対話しながら、差分プレビュー付きでプロファイル・パイプライン・試す入力を編集できます。外部エージェントから MCP 経由で作成・保存・テスト実行もできます
- ノードキャンバス・パイプライン: フォルダ・複数ファイル・PowerShell / Python 前処理・前回結果からレコードを生成してストリーミング一括判定します。前処理直後の機械的条件分岐 (AI を使わずに複数プロファイルまたは AI スキップ直接処理へ振り分け)、ルート別レーンやネスト連鎖、変数チップ・`/` 補完・拡大モーダル付きスクリプトエディタ、テーブル / ボード切替、しきい値ヒストグラム、CSV / Excel (`.xlsx`) / JSON 出力に対応します
- 判定の前後で LLM・エージェントを使える: 前処理で非構造化テキストから軽量 LLM で JSON 項目を抜き出し (`preprocess.llm`)、判定後は Claude Code / GitHub Copilot でコメント・報告書・ファイルを作れます (`actionType: "llm"` / `"agent"`)。エージェントは承認後にだけ動き、許可するのは作業フォルダ内のファイル操作だけです
- コネクタ: Excel・SQL Server・GitHub・Jira・Outlook の読み書きと Teams / Slack への通知をスクリプトなしで追加できます。`connectors/` に自作コネクタも置けます ([サンプル](samples/connectors/README.md))
- エージェントから呼びやすい: ルートごとに `agentAction` (`proceed` / `ask_human` / `stop`) を返せます。JSON 入力のプロファイルは `inputSchema` で入力の形を宣言できるので、MCP 経由で呼ぶエージェントは入力を推測せずに組み立て、次の動作も判断できます
- 定期実行とポータブル版: アプリ起動中に指定間隔でパイプラインを実行するほか、パイプライン画面から Windows タスクを確認付きで登録・更新・解除できます。1 つのパイプラインを必要なものだけ書き出せば、アプリのない人も `run.cmd` で実行できます
- デスクトップ版 & 柔軟な保存先: Windows では WebView2 のウィンドウアプリ (自己完結型発行対応) として、macOS / Linux では `./dotnet-run.sh` で Web GUI を動かせます。保存先フォルダは GUI の設定画面からも変更・永続化できます

## クイックスタート

Windows (win-x64) 向けのビルド済み zip は GitHub Releases にあります。`Latest Build` は `main` への push ごとに更新され、`v*` タグには個別のリリースが作られます。展開して `DecisionStudio.exe` を起動してください。

署名付きの配布版では **ヘルプ → 更新** から Stable（安定版）、Latest（main の最新版）、無効（手動確認のみ）を選べます。初回はダウンロードした版と同じチャンネルを使い、起動時と 6 時間ごとに更新を確認して自動ダウンロードします。メニュー右端の「更新の準備完了」から再起動してください。旧版や署名なしの版からは、初回のみ署名付き ZIP を手動で導入してください。

「再起動して更新」では新版の画面が起動できなければ旧ファイルに戻します。「終了時に適用する」は既定でオフです。オンにすると通常終了時にも反映しますが、次回起動の確認は行いません。更新前に編集を保存し、実行中のパイプライン、CLI、MCP を終了してください。利用者が作った定義、編集した見本、`history` は変わりません。同梱の見本は、更新後の最初の起動で、新しいものを追加し、編集していないものだけを新しくします。消した見本は戻しません。[配布者向け署名設定](docs/updates.md)

ソースから動かすには .NET 10 SDK が必要です。Live モードを使う場合は GitHub Copilot のアカウント (または後述の Jev / OpenAI / Foundry のキー) も必要です。

```powershell
git clone <this-repo>
cd DecisionStudio
dotnet run --project src/Decision.Web     # http://localhost:5000 (Windows: .\dotnet-run.cmd / macOS・Linux: ./dotnet-run.sh)
```

Web GUI と API は、この PC から localhost・127.0.0.1 で開いたときだけ応答します (ほかのホスト名で届いたリクエストは 400)。別のホスト名で使うときは `--AllowedHosts "localhost;<ホスト名>"` を付けて起動してください。認証はないので、信頼できるネットワークに限ってください。

Windows ならウィンドウアプリとしても起動できます。

```powershell
dotnet run --project src/Decision.Desktop # または .\desktop-run.cmd
```

`profiles/Sample/` には日本語サンプルとそれぞれの単体テストがあり、ID が `-ja` で終わるプロファイルは同じフォルダに英語版もあります。また `pipelines/Sample/` には多段判定・請求書/経費チェック・機械的条件分岐＆AI スキップ (`Sample/multi-branch-triage-sample`)、LLM / エージェントの後続処理 (`Sample/ai/`)、Excel を使う ERP 設計レビュー (`Sample/erp/`) などのサンプルパイプラインがあります。

| サンプル | 日本語版のプロファイルキー |
|---|---|
| コマンド安全ゲート | `Sample/security/agent-safety-gate-ja` |
| PR リスク判定 | `Sample/engineering/pr-review/pr-risk-gate-ja` |
| 障害トリアージ | `Sample/engineering/bug-triage-ja` |
| 問い合わせ振り分け | `Sample/customer-ops/inquiry-routing-ja` |
| 問い合わせ振り分け (AND/OR 複合条件) | `Sample/customer-ops/inquiry-routing-andor-ja` |
| 問い合わせ振り分け (確信度で分岐) | `Sample/customer-ops/inquiry-triage-confidence-ja` |
| 請求書リスクチェック | `Sample/finance/invoice-risk-check-ja` |
| 経費申請チェック | `Sample/finance/expense-claim-check-ja` |
| ERP 設計レビュー (Fit&Gap・項目マッピング・外部 IF・バッチ) | `Sample/erp/*-ja` |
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

エージェントから呼ぶプロファイルには、次の項目も書けます。

- 各ルートの `agentAction` (`proceed` / `ask_human` / `stop`) と、判定失敗時の `onErrorAction`。判定結果にそのまま返り、エージェントは次の動作をこれで決めます
- `contextKind: "json"` と `inputSchema` (JSON Schema のサブセット)。スキーマに合わない入力も判定は止めず、`inputWarnings` で知らせます
- 設問・ルートの `note`。編集する人向けのメモで、判定モデルにも結果にも渡りません

単体テストは隣の `*.tests.json` に「入力」と「期待するルート」を並べるだけです。

## パイプライン (前処理・機械分岐・AI 判定・後続処理)

判定ルール (`profiles/**/*.decision.json`) と、データの取り込み・前処理・後続処理 (`pipelines/**/*.pipeline.json`) を分離して管理する仕組みです。「1 ファイル = 1 判定」に限らず、フォルダ配下のファイル・CSV や Excel の各行・ログの塊・前回実行結果から複数レコードを生成し、一括判定から結果別のアクションまでをノードキャンバス上で組み立てられます。

```text
STEP 1 入力 (フォルダ / ファイル / スクリプト / 前回結果)
  │
  ▼
STEP 2 前処理・AI 入力 (PowerShell / Python で検算・抽出、任意で LLM 構造化抽出 + テンプレート整形)
  │
  ├── 単一プロファイル ─────────────────────────────────────────┐
  │                                                            ▼
  └── STEP 2.5 条件で分岐 (AI 呼び出し 0 回)               STEP 3 判定 (AI)
        ├── 機械確定 (重複・欠落・少額規定など) ──> AI スキップ (コスト 0) ──┐
        └── 種別ごとに振り分け ──> 専用 AI プロファイル A / B / ...         │
                                    │                                    │
                                    ▼                                    ▼
                              STEP 4 後続処理 (ルート別スクリプト / LLM / エージェント / 別プロファイル連鎖 / 全件完了集計)
```

- STEP 1 入力: 「フォルダ」「ファイル」「スクリプト」「前回結果」から対象を読み込みます。CSV 行・JSON 配列の自動展開や、除外パターン・本文キーワード・更新日時・最大件数の絞り込みに対応します
- STEP 2 前処理・AI 入力: 明細検算・日付比較・重複検出・マスタ照合など手順で正解が決まるチェックは PowerShell / Python スクリプトで計算し、JSON (`checks` など) として AI に渡します。AI には意味の判断だけを任せます。メール本文のような書式の決まっていないテキストは、「LLM 構造化抽出」(`preprocess.llm` と `outputSchema`) で判定前に項目を抜き出せます
- STEP 3 判定 (単一 / 条件で分岐): 1 つのプロファイルで全件を判定するほか、「条件で分岐 (複数)」に切り替えると前処理の結果で AI を使わず複数プロファイルへ振り分けられます。機械的に確定したレコードは「AI なし (直接後続処理へ)」に流すことで API コスト 0 のまま後続処理へ進めます
- STEP 4 後続処理 & 連鎖判定: ルートごと、または全件完了時に PowerShell / Python スクリプト (まとめて `$Records` / 1 件ずつ `$Record`) や別プロファイルへの連鎖判定を繋げられます。スクリプトは既定で実行前承認 (`pending_approval`) が入り安全に運用できます。`llm` はレコードごと、または対象全体で 1 回文章を作り、`agent` は Claude Code / GitHub Copilot が作業フォルダのファイルを読み書きします (承認が必要)。`outputSchema` を書けば回答がレコードの項目になり、後続処理から読めます。Mock モードではエンジンを呼びません
- 定期実行: 「Decision Studio 起動中に定期実行する」(`schedule.enabled`) を保存すると `intervalMinutes` ごとに実行します。パイプライン画面から Windows タスクを確認付きで登録・更新・解除したり、登録用 PowerShell のコピーやタスク XML の保存もできます。両方を有効にすると二重に実行されるので注意してください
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
| `Sample/ai/llm-preprocess-extract-sample` | 書式がバラバラな問い合わせメールから STEP 2 の LLM 構造化抽出で項目を抜き出し、振り分けプロファイルへ渡す |
| `Sample/ai/llm-review-comment-sample` | 要確認には担当者向けコメント、ブロックには安全な代替手順を LLM で書き、最後に全体を要約 |
| `Sample/ai/agent-blocked-report-sample` | ブロックした操作について、エージェントが作業フォルダの運用ポリシーを読んで報告書 (Markdown) を書く |
| `Sample/ai/triage-agent-redecide-sample` | Triage -> Enrich -> Re-decide。要確認の件だけエージェントが調査して根拠を追記し、2 次判定する |
| `Sample/erp/erp-*` | ERP の要件定義・基本設計・詳細設計 Excel (Fit&Gap、項目マッピング、外部 IF・バッチ一覧) をレビューし、元ブックのコピーに判定列と色を書き戻す |

### ポータブル版として配布する

アプリをインストールしたくない人には、1 つのパイプラインと必要なプロファイルだけを書き出して渡せます。受け取った人は zip を展開し、`input/` にファイルを置いて `run.cmd` を実行するだけです (結果は `output/` に `.xlsx` / `.json`)。受け取る人は Claude Code または GitHub Copilot を使える前提です。

```powershell
Decision.Cli.exe export-pipeline Sample/invoice-risk-batch [--out <dir>] [--definitions-only] [--no-tests] [--include-input-samples] [--no-zip]
```

GUI ではパイプライン画面の「ポータブル版を書き出す」から、エージェントからは MCP ツール `preview_pipeline_export` (同梱物と直すべき警告を読み取り専用で確認) と `export_pipeline_portable` から、同じ書き出しができます。「実行ファイルも同梱」(約 430 MB、何もインストール不要) と「定義だけ」(数 KB) を選べます。LLM / エージェントの後続処理があるパイプラインは、実行時に Claude Code か GitHub Copilot を選べます。詳細はマニュアルの「パイプラインをポータブル版で配布する」を参照してください。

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

パイプライン関連のその他のオプションとコマンドです。

- `pipeline-run`: `--input <dir>` で別フォルダを読む、`--ai-engine claude|copilot` で LLM / エージェントの後続処理をすべて片方のエンジンで動かす、`--approve <id,...>` / `--approve-all` で承認が必要なステップを承認する、`--allow-scripts` でスクリプトを無人実行する
- `pipeline-schedule <key> [--interval-minutes 1..10080]`: 繰り返し実行する Windows タスクの登録用 PowerShell を表示する (間隔を省略すると毎日 9 時)
- `export-pipeline` / `portable-run`: ポータブル版の書き出しと実行 (`portable-run` はバンドルの `run.cmd` が内部で呼ぶ)

### MCP (Claude Code / GitHub Copilot)

サイドバーの「MCP / CLI 連携」でプロジェクトのフォルダを選ぶと、変更内容を確認してから `.mcp.json` に登録できます。ほかのサーバーの設定は残ります。手で書く場合は次のとおりです。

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
| `run_decision_folder` | フォルダ配下を一括判定する (`dryRun` 対応。`detail: "full"` で全詳細) |
| `get_authoring_guide` / `get_decision_profile` / `save_decision_profile` | プロファイルを読み書きする。`view: "contract"` で呼び出しに必要な分だけ読み、`edits` で変更箇所だけ保存できる |
| `list_decision_profiles` / `ask_decision_adhoc` | 一覧取得、未登録の設問を直接実行 |
| `list_decision_pipelines` / `get_decision_pipeline` / `save_decision_pipeline` / `run_decision_pipeline` / `list_pipeline_runs` | パイプライン定義の読み書き・実行・履歴参照。`inputFiles` / `inputText` で今回だけのファイルや文章を渡せる。`trial` は最大 3 件の試行 |
| `list_pending_reviews` / `list_definition_versions` / `get_definition_version` | 確認待ちと、定義の過去の版の読み取り (読み取り専用) |
| `check_script_dependencies` | パイプラインのスクリプトが使う PowerShell モジュール / Python パッケージと、インストール済みかを確認する (インストールはしない) |
| `preview_pipeline_export` / `export_pipeline_portable` | ポータブル版の事前確認と書き出し |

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
  Decision.Cli/       list / models / run / test / pipelines / pipeline-preprocess / pipeline-run / pipeline-schedule / export-pipeline / portable-run
  Decision.Tests/     xUnit テスト
  Decision.UiTests/   ブラウザ UI テスト (Playwright)
profiles/Sample/      サンプルプロファイルとテスト
pipelines/Sample/     サンプルパイプライン (*.pipeline.json)
docs/manual/          使い方マニュアル (GUI の F1 からも開けます)
scripts/              Invoke-Decision.ps1、Publish-Desktop.ps1、日次ワークフローのサンプル
.github/workflows/    publish.yml (テスト実行と win-x64 zip の GitHub Releases への発行)
dotnet-run.cmd / .sh  Web GUI 起動スクリプト (Windows / macOS・Linux)
publish.cmd           自己完結型 (.exe) ビルド用コマンド
```

## 開発

```powershell
dotnet test DecisionStudio.slnx
.\publish.cmd -Zip                   # 自己完結型 .exe 一式を dist/ に発行 (publish.cmd 単体でフォルダ出力)
.\scripts\Publish-Desktop.ps1 -Zip   # PowerShell から直接発行する場合
```

`Decision.UiTests` は既定でインストール済みの Microsoft Edge を操作して GUI をテストします (`DECISION_UI_CHANNEL` で別のブラウザ、`DECISION_UI_HEADED=1` で画面表示)。スキップするときは `DECISION_SKIP_UI_TESTS=1` を設定してください。

発行先には単一ファイルの実行ファイルが 3 つ (`DecisionStudio.exe`、`Decision.Mcp.exe`、`Decision.Cli.exe`) 並び、それぞれが .NET ランタイムとネイティブ DLL を内包します。GitHub Copilot のランタイム (`runtimes\<rid>\native`)、`wwwroot`、`docs`、`profiles`、`pipelines` はフォルダのまま隣に置きます。Copilot SDK はディスク上の `copilot.exe` を起動し、Web 画面のファイルやプロファイルは編集できるファイルとして扱うためです。コピーするときはフォルダごと移してください。

プロファイルの置き場所はサイドバー下部の「設定」→「保存先フォルダ」から変更・永続化できるほか、`DECISION_PROFILES_DIR` 環境変数や `--profiles` 引数でも指定できます (優先順位: `--profiles` > `DECISION_PROFILES_DIR` > GUI 設定 > 既定の `profiles/`)。画面の詳しい使い方は [マニュアル](docs/manual/index.html) を参照してください。

## ライセンス

[MIT License](LICENSE)

同梱しているライブラリのライセンスは [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) にあります。配布する zip にも入っています。
