# Decision Studio — AI 協働プロファイル作成ガイド

このディレクトリには Decision Studio の業務判定プロファイル (`profiles/**/*.decision.json`) と単体テスト (`*.tests.json`) が格納されています。
Claude Code や GitHub Copilot からユーザーと対話しながらプロファイルを新規作成・改善・検証する際は、このガイドに従ってください。

## 協働ワークフロー (推奨)

1. 既存構成の確認: MCP ツール `list_decision_profiles` / `get_decision_profile` または `profiles/` 配下のファイルを読む
2. 業務要件の整理: ユーザーと「判定対象 (入力)」「設問 (boolean / choice / score)」「分岐ルート (優先順)」「Gate しきい値」を決める
3. 保存: MCP ツール `save_decision_profile` (または `profiles/<folder>/<id>.decision.json` と `.tests.json` の直接保存)
4. 単体テスト検証: MCP ツール `run_decision_tests` (または `dotnet run --project src/Decision.Cli -- test <profileKey> --mode mock`) で PASS を確認
5. 実データ検証: 必要に応じて MCP ツール `run_decision_folder` (`dryRun: true` で対象確認 → `dryRun: false` で一括判定)
6. GUI 確認: ユーザーは Web GUI (`http://localhost:5000`) のツリー更新 (`↻`) でフロー図と結果を即確認できる

## 利用可能な MCP ツール (`decision-studio`)

- `get_authoring_guide`: プロファイル・パイプライン JSON のスキーマ・規約・テンプレート取得
- `list_decision_profiles`: フォルダ・プロファイル一覧取得
- `get_decision_profile`: 指定プロファイルの設定 JSON と単体テスト取得
- `save_decision_profile`: プロファイル & 単体テストの作成・更新
- `run_decision_profile`: 単発テキスト / JSON の判定実行
- `run_decision_tests`: 単体テストスイートの実行 (PASS / WARN / FAIL)
- `run_decision_folder`: ローカルフォルダ配下のファイルを条件フィルタ付きで一括ループ判定 (`dryRun` 対応)
- `ask_decision_adhoc`: 未登録の臨時設問を直接実行

## プロファイル JSON スキーマ (`*.decision.json`)

```json
{
  "id": "invoice-risk-check",
  "name": "請求書リスクチェック",
  "description": "請求書テキストから支払保留・要確認・自動承認を判定する",
  "model": null,
  "timeoutMs": 5000,
  "purpose": "decision-studio.invoice-risk-check",
  "contextKind": "text",
  "primaryQuestion": "hasRisk",
  "threshold": 0.75,
  "warnBand": 0.15,
  "questions": [
    {
      "kind": "boolean",
      "name": "hasRisk",
      "instructions": "不正・重複・記載不備のリスクがありますか？",
      "whenTrue": "金額不整合、未登録口座、重複請求、必須項目欠落のいずれかがある",
      "whenFalse": "記載が整合しており通常の支払処理に進めてよい"
    },
    {
      "kind": "choice",
      "name": "category",
      "instructions": "請求内容の区分を選んでください。",
      "options": [
        { "value": "urgent", "description": "至急確認が必要" },
        { "value": "standard", "description": "通常請求" }
      ]
    },
    {
      "kind": "score",
      "name": "severity",
      "instructions": "確認優先度を3段階で評価してください。",
      "levels": [
        { "label": "Low", "description": "低" },
        { "label": "Medium", "description": "中" },
        { "label": "High", "description": "高" }
      ]
    }
  ],
  "routes": [
    {
      "id": "hold",
      "label": "HOLD (支払保留)",
      "color": "danger",
      "description": "しきい値超過: 経理責任者へエスカレーション",
      "condition": { "question": "hasRisk", "operator": "gte", "useProfileThreshold": true }
    },
    {
      "id": "review",
      "label": "REVIEW (要確認)",
      "color": "warn",
      "description": "境界付近: 担当者による目視確認",
      "condition": { "question": "hasRisk", "operator": "gte", "useProfileWarnThreshold": true }
    },
    {
      "id": "approve",
      "label": "APPROVE (自動承認)",
      "color": "success",
      "description": "低リスク: 自動承認フローへ進行",
      "condition": { "isDefault": true }
    }
  ]
}
```

### ルート条件 (`condition`) の書き方

ルートは上から優先評価され、最初に一致したものが採用されます。末尾には `{ "isDefault": true }` を置いてください。

- 主要しきい値以上: `{ "question": "hasRisk", "operator": "gte", "useProfileThreshold": true }`
- 境界注意しきい値以上 (`threshold - warnBand`): `{ "question": "hasRisk", "operator": "gte", "useProfileWarnThreshold": true }`
- 数値比較 (`boolean` 確率 / `score` 数値): `{ "question": "severity", "operator": "gte", "value": 2.5 }` (`operator`: `gte`, `gt`, `lte`, `lt`, `eq`, `neq`)
- 文字列一致 (`choice` 値 / `score` レベル名): `{ "question": "category", "operator": "eq", "stringValue": "urgent" }` (`operator`: `eq`, `neq`)
- デフォルト: `{ "isDefault": true }`
- AND (すべて満たす): `{ "all": [ <条件>, <条件>, ... ] }`
- OR (いずれかを満たす): `{ "any": [ <条件>, <条件>, ... ] }`
- モデルの迷い具合で分岐: 単一条件に `"field"` を付ける。`confidence` (最有力の答えの確率。boolean は max(p, 1-p))、`margin` (上位 2 候補の確率差。boolean は |2p-1|)、`tied` (同点なら 1)。例 `{ "question": "category", "field": "margin", "operator": "lt", "value": 0.2 }`。`field` と `stringValue` は併用しない
- 入力 JSON の値で分岐 (AI を使わない): `{ "input": "checks.totalMatches", "operator": "eq", "stringValue": "false" }`、`{ "input": "checks.missingFields", "operator": "gte", "value": 1 }`。パスはドット区切り、配列は件数で比較、`null` や欠落は不一致。`contextKind: "json"` のときだけ効く

`all` / `any` の中には上の単一条件をそのまま書けるほか、`all` / `any` を入れ子にもできます。1つの条件に `all` と `any` を両方書いた場合は、両方を満たしたときだけ一致します。回答が拒否 (refused) された設問や存在しない設問を参照する条件は、不一致として扱います。

```json
{
  "id": "escalate",
  "label": "担当者に即時通知",
  "color": "danger",
  "condition": {
    "all": [
      { "question": "needsEscalation", "operator": "gte", "useProfileThreshold": true },
      { "any": [
        { "question": "urgency", "operator": "eq", "stringValue": "High" },
        { "question": "category", "operator": "eq", "stringValue": "billing" }
      ] }
    ]
  }
}
```

GUI のルート編集では、分岐条件の種類で「複合条件 (AND / OR)」を選ぶと1階層の AND / OR を編集できます。入れ子のグループは JSON タブで編集してください。

### 入力の形を宣言する (`contextKind` / `inputSchema`)

`contextKind: "json"` のプロファイルには、受け取る JSON の形を `inputSchema` (JSON Schema のサブセット: `type`, `required`, `properties`, `additionalProperties: false`, `items`, `enum`, `description`) で書きます (GUI では編集画面の STEP 5)。`list_decision_profiles` と `get_decision_profile` が返すので、MCP 経由で呼ぶ AI エージェントは推測せずに入力を組み立てられます。

```json
"contextKind": "json",
"inputSchema": {
  "type": "object",
  "required": ["checks", "body"],
  "properties": {
    "body": { "type": "string", "description": "請求書の本文" },
    "checks": {
      "type": "object",
      "required": ["totalMatches"],
      "properties": {
        "totalMatches": { "type": ["boolean", "null"], "description": "小計 + 税額が請求金額と一致する (null は判定不能)" }
      }
    }
  }
}
```

- 入力条件 (`input`) が参照するパスはすべて `inputSchema` で宣言し、`description` を書く。`save_decision_profile` は未宣言のパスや、スキーマに合わないテストケース入力を警告する
- 判定時、種類の指定がない入力はプロファイルの `contextKind` で読む。JSON プロファイルに text として JSON オブジェクトや配列が来たときは JSON として読む
- スキーマと合わない入力は判定を止めず、結果の `inputWarnings` に返す。結果の `contextKind` は実際の読み方。エージェントは `inputWarnings` があれば入力を直して再実行してから、ルートに従って動く

### エージェントの次の動作を決める (`agentAction` / `onErrorAction`)

AI エージェントから呼ぶプロファイルでは、各ルートに `agentAction` (`proceed` / `ask_human` / `stop`) を書きます (GUI では STEP 3 のルートカード)。判定結果の `agentAction` にそのまま返り、エージェントはこれで次の動作を決めます。判定そのものに失敗したとき (`errorKind` あり) は、プロファイルの `onErrorAction` (未設定なら `stop`) が `agentAction` に入ります (GUI では STEP 5)。

```json
"onErrorAction": "stop",
"routes": [
  { "id": "block", "color": "danger", "agentAction": "stop", "description": "実行せず、より安全な代替案を求める", "condition": { ... } },
  { "id": "review", "color": "warn", "agentAction": "ask_human", "description": "実行前に利用者の承認を求める", "condition": { ... } },
  { "id": "allow", "color": "success", "agentAction": "proceed", "description": "自動実行を許可する", "condition": { "isDefault": true } }
]
```

- `proceed` はそのまま続行、`ask_human` は止めて `routeLabel` と `routeDescription` を示しユーザーに確認、`stop` は実行しない
- 一部のルートにだけ書くと、残りのルートでエージェントに何も返らないため `save_decision_profile` が警告する。書くならすべてのルートに書く
- ルートの `description` は結果の `routeDescription` に返り、エージェントがユーザーに見せる指示になる
- 結果を受け取ったエージェントは、`inputWarnings` があれば入力を直して呼び直し、なければ `agentAction` に従う

### 編集者向けのメモ (`note` / `stepNotes`)

設問・ルート・パイプラインの各ステップと後続処理には、編集する人向けのメモを書けます。メモは判定モデルに渡らず、判定結果にも返らず、ルートや実行に影響しません。

- プロファイル: `questions[].note` と `routes[].note` (GUI では編集画面の設問カード・ルートカード。フロー図には ✎ が付く)
- パイプライン: `stepNotes` (`input` / `preprocess` / `decision` / `post`) と、`postActions[].note` (入れ子の `postActions` も同じ)。フロー図ではノードの下に表示される
- `routes[].description` はエージェントに `routeDescription` として返る指示文なので、背景や判断理由、担当者、未決事項はメモに書き分ける
- 空のときはキーごと省略する

### 迷った回答を上位モデルに回す (`escalation`)

プロファイルに `escalation` を書くと、1 回目の回答が `condition` を満たしたときだけ `model` で同じ設問を判定し直し、その回答でルートを決めます (GUI では編集画面の STEP 4)。

```json
"escalation": {
  "model": "jev-latest",
  "description": "迷ったときだけ判定特化モデルで再判定",
  "condition": { "question": "category", "field": "confidence", "operator": "lt", "value": 0.8 }
}
```

- `model` は空にせず、プロファイルの `model` と違うモデルを指定する (同じだと 2 回目も同じ回答になる)
- 回送先の呼び出しに失敗したときは 1 回目の回答で判定し、結果にエラーを残す
- 単体テストでは `mockEscalationAnswers` で 2 回目の回答を書ける。書かないケースは `mockAnswers` をそのまま使う
- しきい値は `run_decision_tests` の結果の `calibration` (自動化率と正答率、目標正答率ごとの推奨しきい値) を Live で測って決める

### 判定エンジン

`model` が `jev-` で始まるプロファイルは TypeSafe Jev、`openai:<モデル>` (`openai:gpt-6-luna`) は OpenAI、`foundry:<デプロイ名>` は Microsoft Foundry、それ以外のモデル ID は GitHub Copilot で判定します。`model` が空のときは、アプリの設定「判定エンジン」で選んだ側を使います。Jev のバージョンは一覧にないもの (例 `jev-1.17.0`) も書けます。

OpenAI と Foundry は判定特化モデルだけを使い、チャットモデルは使いません。OpenAI は Decisions API (`POST /v1/decisions`) で `gpt-6-luna` を呼びます (`openai:gpt-6-luna-decisions` も同じモデルとして扱います)。Foundry は Microsoft-Decision のデプロイ (Microsoft-Decision-1.1) を `<リソース>/providers/microsoft/v1/systemone` で呼び、`foundry:` の後ろにはデプロイ名を書きます。どちらもすべての設問を 1 回で判定し、較正済みの確率を返します。choice の選択肢は 2〜255 個、score の段階は 2〜10 個です。キーは環境変数 `OPENAI_API_KEY` (互換サーバーは `OPENAI_BASE_URL`)、`AZURE_OPENAI_API_KEY` と `AZURE_OPENAI_ENDPOINT`、またはアプリの設定に保存した値を使います。

Jev は日本語の品質が英語より低いため、テストで確かめてから使ってください。画像入力は Copilot では扱えず、現時点では未対応です。

### 色 (`color`)

`danger` / `warn` / `success` / `info` / `purple` のいずれかを指定してください。

## 決定的に判定できるものは前処理で計算する

個数の計数・正確な数値計算・日付比較・重複検出のように、手順で正解が決まるものは AI に判定させません。パイプラインの前処理スクリプトで計算し、結果を入力 JSON の項目 (例: `checks`) として判定に渡してください。AI には意味の判断 (不審な文言、相場外の内容、計算結果の解釈) だけを任せます。

- 前処理で計算する: 明細合計と小計の一致、税額の検算、日付の前後比較、必須項目の欠落、重複の検出、マスタとの照合
- 抽出できなかった値は `null`、そのチェックも `null` (不明) にし、「不一致」と区別する
- プロファイルは `contextKind: "json"` とし、設問の instructions に「`checks` の値をそのまま信頼し、再計算しない」と明記する
- ルート条件は設問の回答しか参照できないため、前処理の結果で確実に分岐させたいときは「`checks.xxx` が false なら true」と読み取りだけを求める boolean 設問を置き、ルートで参照する
- 例: `pipelines/Sample/invoice-risk-batch.pipeline.json` (前処理で金額検算・日付比較・重複検出・取引先マスタ照合を行い、`profiles/Sample/finance/invoice-risk-check-ja.decision.json` が `checks` と本文を読んで判定する)

## パイプライン定義 (`pipelines/**/*.pipeline.json`)

判定ロジック (`.decision.json`) と前後処理 (`.pipeline.json`) は分離して管理します。パイプラインも多階層フォルダで整理できます。

- `list_decision_pipelines`: 保存済みパイプライン一覧を取得
- `get_decision_pipeline`: パイプライン定義 JSON を取得
- `save_decision_pipeline`: 前処理スクリプト・テンプレート・対象プロファイル・後続処理を保存
- `run_decision_pipeline`: パイプラインを実行 (`dryRun: true` で前処理プレビューのみ)
- `list_pipeline_runs`: 保存されたパイプライン実行履歴を取得

パイプライン定義の最上位に `"concurrency": 8` のように書くと、判定ステップと連鎖プロファイルで同時に判定する件数を指定できます (省略時 4、1〜64)。Jev のような速い判定モデルで大量のレコードを回すときは上げ、判定 API が `rateLimited` を返すときは下げてください。保存される結果は、終わった順ではなく入力順に並びます。

STEP 2 (前処理) 直後に AI を使わず機械的に複数の STEP 3 (判定プロファイル) または AI スキップ (直接後続処理) へ振り分けたいときは、パイプライン最上位に `"branches": [ ... ]` を指定します。各ブランチは `condition` (`input` パス・数値/文字列比較・`contains`/`not_contains`・`all`/`any`・`isDefault`)、`profileKey` (空または `null` で AI スキップ)、任意の `contextKind`/`contextTemplate` 上書き、`note`、配下の `postActions` を持ちます。全体共通の `trigger: "complete"` アクションはトップレベル `postActions` に置きます (例: `pipelines/Sample/multi-branch-triage-sample.pipeline.json`)。

### 後続処理で LLM やエージェントを使う (`actionType: "llm"` / `"agent"`)

後続処理には、スクリプトとプロファイル連携のほかに、Claude Code または GitHub Copilot を使う 2 種類があります。どちらも文章やファイルを作るだけで、ルートは決めません。LLM の出力で分岐させたいときは、その項目を読むプロファイルを連携 (`actionType: "profile"`) で挟んでください。

- エンジンは `engine` に `"claude"` (Claude Code CLI) か `"copilot"` (GitHub Copilot SDK) を書く。`model` は任意 (Claude は `haiku` / `sonnet` / `opus` などの別名も可、Copilot は空なら既定のモデル)
- Mock モードではエンジンを呼ばず、`mockOutput` (`{{項目名}}` テンプレート) を結果にする。単体テストやサンプルの確認は Mock で行う
- `llm`: ツールなしの単発生成。`executionMode: "per-item"` はレコードごとに呼び、結果をレコードの項目 `llm.outputField` (既定 `llmOutput`) に書く。後続のスクリプト、結果テーブル、出力ファイルからそのまま使える。`"batch"` は対象レコード全体で 1 回呼び、`{{_records}}` (JSON 配列) と `{{_count}}` を使える。結果は後続処理の結果 (`outputText`) に入る
- `agent`: 対象レコード全体に対して 1 回動かす。レコードは `<workDirectory>/.decision-agent/<日時>-<id>/records.json` に置かれ、タスクから `{{_recordsFile}}` (作業フォルダからの相対パス)・`{{_runDir}}`・`{{_workDir}}`・`{{_count}}` で参照する。相対パスの `workDirectory` は `pipelines/` を置いたフォルダ基準
- `agent.allowedTools` は Claude Code の書き方 (`Read`, `Glob`, `Grep`, `Write(out/**)`, `Edit`) で書く。`Write(パス)` で書き込み先を絞れる。Bash・PowerShell・WebFetch・MCP ツールは常に拒否し、ファイル操作は作業フォルダ内に限る (Copilot では `view` / `glob` / `grep` / `create` / `edit` / `apply_patch` に読み替え、権限ハンドラで同じ範囲を確認する)
- `agent` は `requireConfirmation: true` を既定とし、承認されるまで `pending_approval` で止まる。定期実行の `allowAutoScripts` はスクリプトだけが対象で、エージェントは定期実行でも承認待ちになる。`timeoutSec` は長め (例 600) にし、`maxTurns` (既定 20) で回数を抑える
- `agent.allowedTools` に `"all"` (または `"*"`) と書くと、作業フォルダ内のファイル操作 (Read, Glob, Grep, Write, Edit) をまとめて許可する。シェル・Web・MCP は `all` でも拒否する
- 後続処理で答えをデータとして使うときは `outputSchema` (JSON Schema) を書く。Claude Code は `--json-schema` で強制し、Copilot は回答を検証して 1 回だけ再依頼する。オブジェクトの各プロパティがレコードの項目になり、後続のスクリプトや `{{項目}}`、結果テーブル、出力ファイルからそのまま使える。プロパティ名は `_` で始めない
- `llm` の per-item で `outputSchema` を書いたときは、`outputField` を書かなければプロパティだけを項目に入れる (書けば JSON そのものも入る)。Mock モードで `mockOutput` が空なら、宣言した形の仮の JSON を返す
- `agent` の最終回答は対象レコード全件の `agent.outputField` (既定 `agentOutput`) に入り、エージェントの下につなげた後続処理から `{{agentOutput}}` / `$Record.agentOutput` で読める。`outputSchema` を書けば最終回答の各プロパティも全件に入る
- レコードごとに違う結果を返させるときは、タスクで `{{_resultsFile}}` に `_recordId` 付きの JSON 配列を書かせる。実行後に該当レコードの項目へ取り込む (このファイルだけは許可ツールに関係なく書き込める)
- 例: `pipelines/Sample/ai/llm-review-comment-sample.pipeline.json` (LLM コメント)、`pipelines/Sample/ai/agent-blocked-report-sample.pipeline.json` (エージェント)

```json
{
  "id": "review-comment",
  "trigger": "route",
  "routeId": "review",
  "actionType": "llm",
  "executionMode": "per-item",
  "timeoutSec": 90,
  "llm": {
    "engine": "claude",
    "model": "haiku",
    "prompt": "判定: {{_routeLabel}}\n{{_json}}\n\n確認担当者向けのコメントを2文で書いてください。",
    "outputField": "reviewComment",
    "mockOutput": "[mock] {{name}} の安全対策を確認してください"
  }
}
```

## アプリ改修時の必須ルール (AI チャット編集対応の担保)

Decision Studio の GUI 画面・タブ・編集可能項目・データモデルを追加・変更するときは、必ず同じ変更の中でアプリ内 AI チャットからもその画面や項目を読み取り・編集提案できるように同期してください。アプリ本体の改修にチャット側が追いつかない状態を残してはいけません。

利用者は画面を直接触るより、サイドの AI チャットに頼んでプロファイルやパイプラインを作ることが多いです。新しい機能や設定項目は、AI チャットから作れて初めて使える機能になります。次の 3 点を、機能追加と同じ変更 (同じコミット) で必ず済ませてください。後回しにしたり、別の作業に分けたりしないでください。

- AI チャットとの同期: 下のチェックリストを上から確認し、新しい項目を AI が読めて、提案でき、検証できるようにする。項目を足しただけで終わらせない
- AI チャットでの作成確認: 実際にサイドチャット (Claude Code と GitHub Copilot の両方が望ましい) に「サンプルと同じようなものを作って」と頼み、提案された JSON に新しい項目が正しく入るかを確かめる。入らない、または誤るときは `BuildSystemPrompt` と `get_authoring_guide` を直して再確認する
- マニュアルとガイドの更新: `docs/manual/index.html` (日本語) と `docs/manual/index.en.html` (英語) に、新しい項目の意味と使い方を書き足す。このファイル (AGENTS.md) のスキーマ説明と、画面のヒント文 (`i18n.js`) も合わせて更新する

### 改修チェックリスト

新しい画面・タブ・設定項目・スキーマを追加または変更したら、以下を必ず確認・更新すること:

1. 画面コンテキスト送信 (`src/Decision.Web/wwwroot/chat.js` の `editorContext()` / `renderChatContext()`, `src/Decision.Core/Chat/ChatService.cs` の `ChatEditorContext` / `BuildPrompt`)
   - 現在開いている画面・タブ・選択中アイテム・未保存ドラフトが `[Screen]` ブロックとして AI に渡ること
   - 画面やタブを切り替えたときにチャット下部のコンテキスト表示 (`renderChatContext`) が追従すること
2. チャット用 MCP ツールと許可リスト (`src/Decision.Core/Chat/ChatModels.cs` の `ChatToolNames.AllowedChatTools`, `src/Decision.Mcp/McpServerHost.cs`)
   - 読み取り・検証ツールと、ディスクへ直接書き込まない提案ツール (`propose_*`) を用意し、`AllowedChatTools` に登録すること (Claude Code / GitHub Copilot / MCP サーバーはすべてこの定数を参照する)
   - `get_authoring_guide` のスキーマ説明も最新モデルに合わせて更新すること
3. 提案イベント配信・ログ保存・システムプロンプト (`src/Decision.Core/Chat/ChatModels.cs`, `src/Decision.Core/Chat/ChatService.cs`)
   - `SendAsync` と `PendingProposal` で新しい提案ツールを `proposal` イベントとして処理・ログ保存すること
   - `BuildSystemPrompt` にその画面の編集手順とツール名を明記すること
4. GUI への差分確認と反映 (`src/Decision.Web/wwwroot/chat.js`, `chat-i18n.js`, 各画面の JS)
   - チャットカード (`renderProposalCard`)、差分確認モーダル (`reviewChatProposal`)、未保存状態でのエディタ反映 (`apply*Proposal`)、および過去チャット復元 (`openChatSession`) が新しい提案種別に対応すること
   - 新しい画面ヘッダーにも AI チャット開閉ボタン (`data-chat-toggle`) を配置すること
5. 自動テスト (`src/Decision.Tests/ChatTests.cs`)
   - 提案ツールのバリデーションとディスク非書き込み、`BuildPrompt` のコンテキスト出力、SSE ストリーム配信のテストを追加し、`dotnet test` が全件 PASS することを確認すること
   - 新しい項目を含む `propose_*` の提案がバリデーションを通ること、`get_authoring_guide` にその項目の説明があることもテストすること
6. 実機確認とマニュアル
   - サイドチャットで新しい項目を使ったものを作らせ、提案の差分を確認してエディタに反映し、保存と実行まで通ることを確かめること
   - `docs/manual/index.html` と `docs/manual/index.en.html` に説明を追加すること (画面の名前・項目名・使い方・注意点)


