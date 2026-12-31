# Decision Studio — AI 協働プロファイル作成ガイド

このディレクトリには Decision Studio の業務判定プロファイル (`profiles/**/*.decision.json`) と単体テスト (`*.tests.json`) が格納されています。
Claude Code や GitHub Copilot からユーザーと対話しながらプロファイルを新規作成・改善・検証する際は、このガイドに従ってください。

プロファイルの判定結果とパイプラインの編集欄は、フローとの境界をドラッグして幅を変更し、ダブルクリックで標準幅に戻せます。幅は画面ごとにブラウザーに保存され、定義 JSON には含めません。

## 協働ワークフロー (推奨)

1. 既存構成の確認: MCP ツール `list_decision_profiles` / `get_decision_profile` または `profiles/` 配下のファイルを読む
2. 業務要件の整理: ユーザーと「判定対象 (入力)」「設問 (boolean / choice / score)」「分岐ルート (優先順)」「Gate しきい値」を決める
3. 保存: MCP ツール `save_decision_profile` (または `profiles/<folder>/<id>.decision.json` と `.tests.json` の直接保存)
4. 単体テスト検証: MCP ツール `run_decision_tests` (または `dotnet run --project src/Decision.Cli -- test <profileKey> --mode mock`) で PASS を確認
5. 実データ検証: 必要に応じて MCP ツール `run_decision_folder` (`dryRun: true` で対象確認 → `dryRun: false` で一括判定)
6. GUI 確認: ユーザーは Web GUI (`http://localhost:5000`) のツリー更新 (`↻`) でフロー図と結果を即確認できる

## ホーム画面 (置いて聞く / AI と作る)

アドレスを指定せずに開くと「ホーム」 (`#/home`、`home.js` / `home.css` / `home-i18n.js`) が出ます。上から、ドロップ欄、最近使ったもの、見本のデータ、「じっくり作る」、「どんな仕事に向いている?」の順です。

- ドロップ欄 (`#homeDrop`) は、ファイル (複数、合計 50 MB まで) か貼り付けた文章と、知りたいこと (1 行 1 つ) を受け取り、「質問する」で `handOver.open('ask', { files | text, questions })` に渡す。「「はい」「いいえ」の条件も書く」 (`#homeItemsBtn`) を押すか、見出しや条件の付いた一覧を貼り付けると、「まとめて質問」と同じ入力の表 (`#homeItems`) に切り替わり、`questions` の代わりに `items` を渡す (AI に下書きさせず、書いた文のまま「はい / いいえ」の列になる)。置いただけでは画面を移らず、ホームは何も判定しない。質問が空でも進める。ファイルと文章は一緒に渡せない。フォルダは受け付けない。ファイルが 2 つ以上なら「n 個のファイル · 合計」の 1 行 (`#homeFileBox`) に畳み、押すと一覧を開く。1 つならそのまま出す
- 見本のデータは `home.js` の `WORK_SAMPLES` (`samples/customer-voice`、`samples/inquiries`、`samples/contracts`)。`handOver.open('ask', { sample, questions, definedQuestions })` で渡す。質問の文と設問定義 (`defined`、分類・段階を含む) は見本のデータの一部なので、i18n ではなく `WORK_SAMPLES` に ja / en で持ち、開いたときに AI を呼ばず即座に列にする。契約書の質問は `samples/contracts/checklist.txt` と揃える (「はい」が望ましい答え)。最近使ったものとピン留めの合計が 3 件以上なら、カードを 1 行 (`#homeWorkFold`) に畳み、押すと開く (消さない)。最近の一覧が読めるまでは出さない
- `GET /api/home/samples` (`HomeEndpoints.cs`) が、実際にある見本だけを返す。見本を足すときは `HomeEndpoints.Samples`、`WORK_SAMPLES`、`home.work.<id>.*` を揃える
- 見本の CSV は各フォルダの `New-Sample*.py` が作る (標準ライブラリだけ、乱数の種は固定)。手で直さず、スクリプトを直して作り直す
- 最近使ったものには、まとめて質問の仕事 (`GET /api/ask`、読むのは `loadAsked` だけ) もパイプラインと新しい順に混ぜる。取れなければ出さない
- 「AI と相談しながら、自動の流れを作る」 (`#homeConsultBtn`) を押すと、同じ画面の中で `#homeConsult` が開く。目的の入力欄、AI の選択、添付、完成した見本、例はこの中にある。「過去の判断から作る」は `#/learn` に移る
- `homeChatContext()` は、開いている面 (ドロップ欄か相談か) と、ドロップ欄で待っているファイル名・文章の文字数・質問を AI に渡す。ファイルの中身は渡さない

利用者が「じっくり作る」に目的を書くと、アプリ内チャットの AI が 1 問ずつ聞き取り、プロファイル・パイプライン・見本ファイルを提案し、利用者がボタンで保存して最大 3 件試します。

- 聞き取りの手順は `ChatService.GoalInterviewGuide` (MCP あり・なしで共通) に書く。変わる値は入れない
- 質問はチャット専用の提案ツール `ask_user_choice` (`question` / `why` / `options[{label, hint, attach}]` 1〜6 個 / `plan`)。`plan` は「できあがる流れ」の表示に使うだけで、保存も実行もしない
- ホームは開いているチャットの質問と提案から描く。`editorContext()` は、ホームでは未保存の変更がない限り、裏で選択中のプロファイルとパイプラインを送らない。このチャットで保存したキーと直近の試行結果は `homeContext` で渡る
- 保存は利用者がボタンを押したときだけ。直接保存できるのは新規のキーと、ホームで作ってから他で変わっていないキー。それ以外は通常の差分確認に回す
- 「最近使ったもの」のパイプラインにファイルをドロップすると、そのパイプラインの「使う」を開いて今回だけの入力にする (`handOverToPipeline`)。実行はしない。ピン留めは `localStorage` の `ds.homePins` に残し、最近の 3 件より上に出す。目的の入力欄へのドロップは添付にする
- 「完成した見本を使ってみる」は `home.js` の `SAMPLES` にある、データ付きの見本を「使う」で開く。実行はしない。最近使ったものとピン留めの合計が 3 件になると出さない。見本を足すときは `home.sample<n>.*` の文言も足す
- 入力欄の右下のボタン (`#homeAi`) で、一緒に作る通常の LLM・モデル・思考の深さを選ぶ。「まとめて質問」 (`#askAi`) と「過去の判断から作る」 (`#learnAi`) の右上にも同じメニューがあり、その左に各行を判定する「判定 AI」ボタン (`#askJudgeBtn` / `#learnJudgeBtn`、設定の判定エンジンを開く) を並べて役割を区別する。すべて `ai-picker.js` が描く。値はチャットの選択 (`#chatBackend` / `#chatModel` / `#chatEffort`) が持ち、ここでは写して表示し、変えるだけ。チャット側が変わると `syncAiPickers` で描き直し、`ds:ai-changed` を送る。思考の深さはチャットにしか渡らないので、ホームだけに出す
- 使える AI がないときは、`#homeAiOff` に案内を出す (`checkAi`。開いた時点で調べ、案内は相談の面の中にある)
- ガイドツアーはホームから始めると短い版 (`tour.js` の `HOME_STEPS`)、ほかの画面からは全体版になる
- 試行は `PipelineRunRequest.trial: true` で、後続処理を動かさず「確認待ち」にも入れない
- `input.folderPath` と `input.filePaths` の相対パスは、`pipelines/` を置いたフォルダを基準に読む (`PipelineStore.ResolveInputPath`)。同梱する見本は `samples/<名前>/inbox` のように相対パスで書き、PC 固有の絶対パスを入れない。`samples/` は配布 zip にも入る
- 自動更新のアップデーターは `profiles` / `pipelines` / `samples` に触らない。見本は署名付きビルドの exe に埋め込み (`Update-Release.ps1` の `New-SamplePack`)、更新後の起動が成功してから `SampleFiles.Refresh` が書く。新しい見本を足し、過去の版と内容が同じ (未編集の) ものだけ新しくする。渡した見本は `history/samples.json` に残し、消されたものは戻さない。見本の改名や削除は、更新した利用者のフォルダには反映されない
- ホームで作ったものの `samples/...` は、保存時にプロファイルフォルダの隣を基準に絶対パスにする

GitHub Copilot の判定 API は、choice の `value` に半角英数字と `_ - . / :` 以外があると全体を拒否します (64 文字まで)。`CopilotDecisionBackend.SendableOptions` が送信時だけ置き換えて回答で元に戻すので、定義には日本語の値を書けます。

## パイプラインの「使う」と「編集」

保存済みのパイプラインには 2 つの面があり、画面上部のパイプライン名のすぐ右 (`#pipeSides`) で切り替えます。「使う」 (`#/use/<key>`、`use.js` / `use.css` / `use-i18n.js`) は実行と結果の確認だけの面、「編集」 (`#/pipeline/<key>`) は従来のエディターです。選んだ側はパイプラインごとに `localStorage` の `ds.pipeFace` に残り、初回は「使う」、新しい下書きは「編集」で開きます。

- 「使う」の実行は画面の Mock / Live に関係なく常に Live。3 件の試行は `trial: true`。どちらも `runFullPipeline` を通す
- 結果がないときの画面は `use-lead` (説明)・`use-main` (実行)・`use-side` (AI への依頼) の 3 つに分ける。幅が 1080px 以上なら説明と依頼を右の列に置き、狭ければ縦に並べる。開始の下に「流れ」 (`flowSteps`、最大 4 マス: 読む・下準備・判定・最後の処理。使わない段階は出さず、押せるようにしない) を 1 行で出し、狭ければ一覧にする。「こう分けます」は、分岐があれば振り分け先ごとに分ける (`use-kinds`。2 種類なら横に並べ、3 種類以上は縦)。ルートごとの後続処理は「こう分けます」の同じ行に出し、「終わったら」にはそれ以外だけを出す。それが 1 つだけなら「流れ」に入れて「終わったら」は出さない。分岐がなく中央の列が 860px 以上なら、この 2 つを横に並べる (`use-flow`)。結果が出たら、説明も含めて一覧の下の「流れと分け方」に折りたたみ、AI への依頼は右上の「AI」の例から行う。右の列の依頼は枠を付けず、中央より目立たせない。読み込むものを変えるボタンは、その場で変えられるフォルダ入力のときだけ出す
- 結果があるときは、上から `use-top` (読み込むものの 1 行と知らせ)、`use-main` (結果の一覧。`tableConfig.answerTable` があれば「まとめて質問」と同じ表。下の answerTable の項)、`use-side is-one` (選んだ 1 件の詳細) に組み替える。1 行 (`lineHtml`) に出すのは場所・件数・次のチェックだけで、やり直し・フォルダの変更・今回だけの入力は「…」(`.use-more`) に入れる。確認なしで動く処理の名前は「…」に隠さない。右の列は `#pipelineWorkspace` の幅が 900px 以上 (`SPLIT_FROM`) のときだけで、狭ければ選んだ行の下に開く。幅は `ResizeObserver` で見て、CSS には `is-split` で渡す
- 右の列 (結果がないときの説明と依頼、結果があるときの 1 件の詳細) は、AI ボタンの隣のアイコン (`#useSideBtn`) で下へ移せる (`moveSide`、`localStorage` の `ds.useSideBelow`、全パイプライン共通)。下に置くときは枠で囲んで区切る。結果はほかの画面やパイプラインを見て戻っても残る (下の結果保持の項)
- 結果は最初に「あなたが見る」(`MINE`。判定できなかった件と、判断を待っている件) で絞り、先頭の 1 件を選んで開く (`place`、実行ごとに 1 回)。0 件なら「すべて」にする。試しの 3 件は全部を見てもらうためのもので、判断待ちにもならないので「すべて」で開く。表 (answerTable) でも同じ初期表示にし、帯に「あなたが見る n 件」のチップを出す。広い画面では一覧があるのに何も選んでいない状態にしない。ほかの画面から戻ってきたときは保持した絞り込み・開いた件を優先し、`place` で上書きしない
- 判断を待つ件は、右の詳細でそのまま決められる (`deskHtml` / `decide`)。決める部品は詳細の下の帯 (`rev-desk`) に固定し、選択肢・コメント・保存は `reviews.js` の `window.reviewDesk` を「確認待ち」と共有し、片方だけに書かない。「AI の判定どおりにする」は追加の処理が動かないので 1 回で確定して次へ移る。「別の結果に変える」は選択肢と動く処理を見せてから「確定」で保存し、最初から選んでおかない。コメントとテスト追加は「コメントを付ける」で開くまで畳む。確定したら次の判断待ちへ移り、なくなれば「すべて」に戻る。書きかけの選択とコメントは件ごとに `use.drafts` に残す。ほかで先に決まっていれば 409 を伝えて読み直す。この画面で判定し直した件は「確認待ち」の件と違うものになるので、ここでは決めさせない (`sameJudgement`)
- 後続処理の承認はこの判断に含めない。結果を変えて増えた承認待ちは件数と「確認待ちを開く」だけを出す
- 判断待ちの件には「合っている / 違う」を出さず、分け方を直す依頼だけを出す (「合っている」はテストの追加で代わる)
- 文字の変換中 (`composing`) は、検索欄でもコメント欄でも画面を描き直さず、`compositionend` で描く
- 設定や内部名を出さない。結果の理由は、一致したルート条件から `inputSchema` の `description`、`whenTrue` / `whenFalse`、選択肢・段階の説明を使って文にする
- パイプラインの `description`、ルートの `label` と `description`、後続処理の `description` はそのまま表示されるので、短い普段の言葉で書く。1 件を見分ける項目を `tableConfig.pinnedColumns` に 1〜3 個入れる
- `tableConfig.answerTable` があるときは、結果を「まとめて質問」と同じ表で出す (`answersHtml`)。`marks` は ○ × ？ －、`words` は答えの言葉。記号の決め方・凡例・矢印キーは `answer-table.js`、見た目は `ask.css` を両方の画面で使い、片方だけに書かない。？ にする線は、ルートの `confidence` `lt` の条件から取る (`sureFrom`)。分岐があるときや判定プロファイルが 1 つでないときは、いつもの一覧に戻す。切り替えは結果の見出しの横の「見せ方」 (`facesHtml`、一覧 / ○ × の表 / 言葉の表) だけに置き、編集側には足さない。押すとその場で保存する (`applyAndSave`。保存が終わるまで「まだ保存していない変更があります」を出さない。ほかに未保存の変更があるときは下書きに入れるだけ)
- 結果は、ほかの画面やパイプラインを見て戻っても残る。アプリを開いている間は `pipeline.js` の `keepRun` / `bringBackRun` がパイプラインごとに持ち (「編集」も同じ、最近の 12 本)、「使う」は絞り込みや開いている件も戻す (`left` / `PLACE`)。ページを読み直したときは `sessionStorage` の `ds.useRun` から履歴を読む (試行は除く)。戻ったときに「確認待ち」での決定も読み直す (`readReviews`)
- 結果の一覧は `records()` が決める (種類の絞り込み・検索・並び順)。前へ / 次へ、Excel、「すべての項目を見る」、AI への文脈はすべてこの並びを使う。検索と並び順は結果が 10 件を超えるときだけ出す。「AI が迷った順」は、ルート条件が見る設問のうち最も低い確信度で並べる
- 検索欄は日本語の変換中に描き直さない (`isComposing` の間は待ち、`compositionend` で反映)
- AI の後続処理が書いた内容も出す。1 件ごとの内容 (結果の `recordFields`) は詳細の「AI が書いた内容」に、全体への回答 (`outputText`) は「チェックの後に行ったこと」に入る。見出しは `outputSchema` の `description` なので、短い普段の言葉で書く
- 後続処理は、失敗したものとファイルや文章を残したものだけを結果の上に出し、残りの終わったものは結果の下に 1 行で折りたたむ (`doneSteps` / `restHtml`)。種類の絞り込みは高さ 32px の切り替え (`use-tiles`) にまとめ、0 件の種類は出さない
- AI を使わない分岐の理由は、一致した条件の項目すべてに `inputSchema` の説明があればそれで、なければ分岐の `description` で示す。分岐の `description` には、そこに進む理由を書く
- Excel は一覧にある件だけを同じ順で、「結果」「理由」の列を付けて書き出す (`export-xlsx` の `screen`)。編集側の書き出しは従来どおり全件
- 列ごとのフィルターや再実行など、作る人向けの操作は足さずに編集側へ渡す (`showInEdit`)。一覧の「すべての項目を見る」は同じ絞り込みの表を拡大して開く。拡大は「使う」に戻るか別のパイプラインを開くと解除する。「使う」/「編集」の記憶は変えない。編集側では `pState.handedRecords` が絞り込みを持ち、結果の上のボタンで外せる
- 1 件の「判定の詳細を見る」は編集側へ移らず、編集側と同じ詳細のダイアログを「使う」の上に開く (`showJudgement`)。前後への移動は一覧の並びに従い、一覧で開いている件も一緒に動く。「テストに追加」は「使う」では出さない
- 「合っている」は、その件を判定したプロファイルのテストに追加する (`use.js` の `right` / `editTests`)。押す前に追加されることと追加先の名前を、押した後に結果 (追加した・すでにある・別の結果で入っている・追加できない) を、ボタンのすぐ下に出す。同じ内容のテストは重ねて足さない。取り消すとテストからも外す。連鎖した別のプロファイルが最後に判定した件と、途中で切れた入力は追加しない。プロファイルに未保存の変更があるときは、その下書きに足す
- 「違う」は AI チャットへの依頼になる。開いているパイプラインとその判定プロファイルへの提案は、この面で変更点を平易に示して確認し、利用者が押したときに保存する (`takeProposalInUse`)。未保存の編集があるときなどは通常の差分確認に回す
- AI には `editorContext().useContext` で、「流れ」・見えている結果・開いている 1 件・「違う」とされた件・「合っている」とされた件とテストの ID が渡る
- 件数は `POST /api/pipelines/count-input` で数える (ファイルの中身は読まない)
- 開いた画面は、ルール・件数・実行履歴がそろってから 1 回で描く (`use.js` の `open` / `drawable`)。それまでは前の表示を操作できない状態で残し、0.3 秒を超えたら先に描いて開始ボタンだけ待たせる。ほかの画面から開くときも前の画面を残し、1.5 秒を超えたら「開いています…」に替える (`app.js` の `beginArrival` / `waitForArrival`)。中身のない編集画面は見せない。画面に出すものを新しく読み込むときは、この待ち合わせに加える
- ホームなど別の画面からパイプラインを開くときは、前の画面を残したまま裏で用意し、描けてから切り替える (`app.js` の `beginArrival` / `settleArrival`、最長 1.5 秒)。パイプラインへの移動は `navigateTo` を通し、`showView('pipeline')` を直接呼ばない
- 今回だけのファイルや文章は、ドロップ・選択・貼り付けで渡せる (入力が `folder` / `files` のとき)。定義は変えず、渡しただけでは実行しない。`POST /api/pipelines/quick-input` (`StageQuickInputAsync`) が `history/quick-input/<日時>-<id>/input` に置き、スクリプトが名前で参照する隣のファイルも並べて、いつものフォルダと同じ手順で読む。後から承認する処理が使うため自動では消さない。編集側の「ブラウザで選択」は `inlineFiles` で送り、`StageInlineFilesAsync` が同じ場所に置いて、フォルダと同じ絞り込みで `folderPath` の代わりに読む。別のパイプラインを開くと消える
- 今回だけのファイルを判定した実行には `oneOff: true` が付く (`PipelineRunResult` と `PipelineRunSummary`)。「使う」の「前回」はいつもの入力の実行だけを出し、今回だけの分は別の行に出す
- 確認が必要な後続処理は既存の一括承認の画面で人が承認する。「使う」に承認を省く道を作らない
- UI テストは `AppSession` が「編集」を既定にする。「使う」を試すときは `openOnUseSide: true`
- 「編集」の上の帯: 基本情報・環境変数・定期実行・版の履歴・ポータブル版は右の「•••」(`.pipe-more`) の中。基本情報はその中で開き、パイプライン名のクリックでも同じ所が開く。定期実行のピルは ON のときだけ帯に出し、OFF から入るのは「•••」の項目から。実行 (範囲の分割ボタン) は保存・「•••」の右、AI ボタンの左。Mock / Live・実行範囲・承認の手順は変えない
- 「編集」のフロー図は 90% より縮めない (`ZOOM_MIN`)。全体表示や横向きの自動合わせで 90% を下回るときは、まずノードを番号と名前の 2 行に畳み (`pState.canvasCompact` / `.is-compact`、文字は `--pc-zoom` で割り戻して 12px 以上、確認・承認待ちの札は残す)、畳んでも入らなければ「一覧」で開く (`openCanvasInList`。表示の好み `ds.pipeView` は書き換えず、同じパイプラインで「フロー」を選び直すか向きを切り替えたら、図を選んだものとして図のままにする `listSettledKey`)。一覧表示では畳まない。結果の引き出しの件数は 0 の間隠す (`setDrawerCount`)

### 結果を文で示す (`plain-words.js`)

「使う」と、判定結果の 1 件の詳細 (`recordJudgementHtml`) と「確認待ち」は、同じ `window.plainWords` で理由を文にします。条件の評価や言い回しを片方だけに書かないでください。

- 理由と入力は `inputSchema` の `description`、回答は `whenTrue` / `whenFalse` と選択肢・段階の説明から作る。詳細では、項目名・設問名・選択肢の値を `title` (マウスを重ねたとき) だけに出す
- 詳細は、左に結論 (`#recordDetailVerdict`) と次にすること・理由・折りたたんだ「AI の回答をすべて見る」と「判定のしくみ」・この後の処理、右に判定に使った材料を置く。タイトルはレコードの名前だけにする
- 次にすることは、ルートの `description` の「当てはまる場合: 次にすること」のコロンより後 (`routeParts`)。コロンがなければ全文を出す
- 計算の理由は、`true` なら説明だけの言い切りにし (上限額を超えている)、それ以外は値を付ける (`fact`)。「〜か」「有無」のように尋ねる説明には `true` でも値を付ける
- AI の理由は、設問に `explainedBy` があれば、その設問の答えの説明を出す (`explaining`)。答えが `none` などのときと、指定がないときは `whenTrue` を出す
- 迷い具合の条件 (`field`) で「AI が答えに迷いました」と出すのは、迷いを求める条件 (`lt` / `lte`、`tied`) だけ。「80% 以上」のような逆向きの条件は、答えを理由に出す (`asksDoubt`)
- 回答の値 (はい / いいえ、段階) は `result-tag` の札で出し、説明文と見分けられるようにする (`yesNoTag`)
- 材料の JSON に `checks` があれば「対象の内容」と「機械チェックの結果」に分ける (`materialHtml`)。前処理の LLM が `checks` を書いたときは、計算とは言えないので分けない。`null` は「不明」、空の値は「なし」と出す
- 「AI の回答をすべて見る」には、全部の回答を設問文・確率・しきい値と一緒に出す。どのルートも `explainedBy` も参照しない回答には「参考: 結論には使っていません」を付ける。使ったルール・条件式・実行情報は「判定のしくみ」に入れる
- `true` / `false` に良し悪しの色を付けない。`true` が正常の項目 (金額が一致する) と異常の項目 (重複している) があるため
- 表の見出しは、説明の先頭が 16 文字 (英語は 28 文字) 以内のときだけ置き換える (`shortTold`)。分岐ごとのプロファイルで説明が食い違う項目は、項目名のまま出す (`told`)

## プロファイルの「試す」

- 上から、入力 (`#tab-try`)、フロー図の順に置き、結果は右の列 (幅 1030px 以下ではフロー図の下) に出す。入力は 3 行で、カーソルがある間だけ広げる (`setupTryInput`)。高さを変えるのはボタンを離した後だけにし、外を押したクリックが別の場所に当たらないようにする
- フロー図は、3 行の入力の下に全体が収まる高さまで縮める (75% まで)。入力の上下に行を足すときは、`styles.css` の `410px` も合わせる
- 「判定を実行」は入力の右下に普通の幅で置き、下に貼り付く帯は作らない。「繰り返して比較」は横の「⌄」(`#kitRepeatMenu`) から回数を選ぶ (Live だけ)。中止のボタンは実行ボタンの上に出し、実行ボタンを動かさない
- テストケースのボタン (`#caseToolbar`) は「試す」では入力の上、ほかのモードと全画面表示ではフロー図の上に移す (`placeCaseToolbar`)
- しきい値を動かしたときの保存は画面上部の「保存」だけ。フロー図側には「戻す」だけを出す
- 文字の変換中 (`isComposing`) はフロー図も結果も描き直さず、`compositionend` で描く

## まとめて質問 (`#/ask/<id>`)

一覧や文書を置き、質問を書くと列が増える画面です (`ask.js` / `ask.css` / `ask-i18n.js`、`src/Decision.Core/Ask/`、`AskEndpoints.cs`)。パイプラインやプロファイルを知らない人が使うので、画面にその言葉を出しません。

- 保存先は `history/ask/<id>/`。`work.json` (列・送る列・質問・短い見出し・抜き取り確認)、`finds.json` (AI が探した箇所)、`rows.json` (読み込んだ行。書き換えない)、`answers.json` (約 1 秒ごとと終了時に保存) と、元のファイル。実行履歴 (`ExecutionHistoryStore`) には入れない。上限は 5,000 行、質問は 20 個
- 回答は質問と送る列の指紋を持つ。質問を直すとその列だけが「まだ」に戻り、送る列を変えると全部戻る。抜き取り確認の「合っている / 違う」も同じ指紋で外れる
- 名前・メール・電話・住所・生年月日らしい列は「個人情報かもしれません」と示し、最初は送らない。長い本文の列は外さない。AI に渡るのは送る列だけで、`askChatContext()` にも個人情報らしい列の値は入れない
- 送る前の確認は、窓ではなく表の上の帯 (`#askRun` の `.ask-send`) で行う。開始ボタンと並べて、送り先 (判定 AI)・件数・時間の目安・送る列を必ず出す。送る列は、一覧なら列の見出しのチェック、書類なら帯の中のチェックで選ぶ。個人情報かもしれない列を選ぶと、帯に列の名前を出す。0 列では押せない
- 帯に出した内容 (`plan().mark`) を `S.seen` に残し、押した時点の内容と違えば送らずに描き直して、もう一度押してもらう (`start`)。`run` には帯に出した件数を必ず `limit` で渡す。この照合を通らずに `run` を呼ばない
- 列にチェックを入れただけでは保存も送信もせず (`S.send`)、開始を押したときに `sendColumns` に入れる。外したときは、答えがまだなければすぐ保存する (質問の下書きにも渡さないため)。答えがあるときに変えると、始めた時点で全部聞き直すので、帯にそう出して件数も全件から数え直す
- 判定は `POST /api/ask/{id}/run-stream` (NDJSON)。画面は常に Live。答えのないマスだけを、1 行につき 1 回で聞く。`rateLimited` は少し待って聞き直し、同じ失敗が続いたら止めて理由を出す。接続が切れたら止めて、そこまでを保存する
- 質問の下書き (`/api/ask/draft`、`AskService.DraftAsync`) は、`(A・B・C)` のようなカッコ書き選択肢や `(3 段階)` のような段階指定があれば AI を呼ばずその場で `choice` / `score` に分解する (`TryParseWrittenQuestion`)。それ以外はまず判定 AI (`ClassifyKindAsync`) で `boolean` / `choice` / `score` を決め、`boolean` は通常の LLM を待たずに列にする。`score` は通常の LLM に質問文だけを渡して段階の説明を書かせ (一覧の中身は渡さない)、使えなければ標準の 3 段階にする。自由な `choice` の選択肢を作るときは通常の LLM (画面で足した質問には先頭の 5 件の送る列も渡す。ホームから渡した質問は `id` を付けず文だけ) を呼び、LLM が使えない・失敗したときは無言で「はい / いいえ」に落とさず、理由を示して選択肢の入力ダイアログを開く。分類には必ず「その他・分からない」を足す。件数や合計を尋ねる文には「計算は表計算のほうが確実」と添える
- 「十分」「適切」「問題ない」のように基準が人で変わる言葉があり、基準が書かれていない「はい / いいえ」の質問には、開始ボタンの上に「何なら「はい」ですか?」(`#askVague`) を出し、`whenTrue` / `whenFalse` を書いてもらう。確信度が高いまま間違えるので「要確認」では拾えない。見分けるのは `QuestionCheck.VagueWord` だけ (JS に規則を書かない) で、`AskView.vague` で画面に、`propose_questions` の `warnings` で AI に返す。開始は止めない。「このまま聞く」は質問の指紋で `AskWork.AsIs` に残し、質問を直すとまた出る。言葉を足すときは `AskTests` に拾う例と拾わない例を足す
- AI チャットの `propose_questions` は、同じ `name` ならその列を置き換え、違えば列を足す
- 「毎回使う」は `ask/<名前>` のプロファイルとパイプラインを新しいキーで保存する (既存は上書きしない)。迷った件と、AI が答えなかった件と、確認する答えの件は `ask_human`。確認する答えの初期値は、文書なら「× が 1 つでもある」 (`AskReviewWhen.Any`)、一覧なら「最初の「はい / いいえ」が「はい」」。短い見出しは設問の `label` に、表の形は `tableConfig.answerTable` に入れ、「使う」でも同じ表にする。読み込み先の初期値は `inbox/<名前>` で、一覧は UTF-8 の CSV、文書は元のファイルをそのまま置く。コンテキストは `{{_value.<列名>}}` で組み、送る列以外は判定に渡らない。全部「合っている」にした行はテストになる
- 後から置く一覧は Excel か CSV (UTF-8 か Shift_JIS)。列の名前は変えない。文書の仕事のパイプラインは `*.xlsx` / `*.xlsm` も 1 冊 1 件で読む (`expandStructuredFiles` はオフ)
- Excel が 1 つだけなら一覧、複数なら 1 冊 1 件の文書。1 つのときは「このブックの読み方」で「文書 (全シートで 1 件)」に変えて読み直せる (`Reread` の `asDocument`)。見出しのない列や、見出しより下で横に結合したセルが多いとき (`LooksLikeDocument`、縦の結合は一覧の分類にもあるので数えない) は「文書として読む」を案内し、一覧として 1 行も残らないときは自動で文書として読む
- 個人情報らしい列の推測は `Work/PersonalData.Looks` だけで行い、「まとめて質問」と「過去の判断から作る」が同じものを使う
- 開く・読み込むのに 1 秒かかるまでは前の画面をそのまま残す (`startLoading`、操作だけ止める)。開けなかったときは開始画面に戻さず、その場に理由と「もう一度試す」を出す (`S.openError`)。最近使ったものの一覧が読めないときも同じ場所に出す

### 表を主役にする

- 答えが 1 つでも付いたら (実行中も)、質問を足す欄 (`#askAdd`) を「＋ 質問を足す」 (`#askAddToggle`) に畳む。畳むのは `hidden` の切り替えだけで、欄は描き直さない (`renderAdd`)。書きかけの文字があるときは畳まない。利用者が開け閉めした状態は `S.addOpen` に持ち、次の実行で戻す
- 表の上は `.ask-bar` にまとめる。聞く件が残っているときは、開始ボタンと送る内容の帯 (`#askRun`) が 1 段目になり、残りは次の 1 行に並べる。全部答えたら 1 行だけになる: 開始 / 止める (`#askRun`)、件数と絞り込みと「5 件だけ確かめる」 (`#askSummary`)、並び順 (`#askTools`)、「＋ 質問を足す」。書類の表の絞り込みは「すべて」「？あり」「×あり」で、答えなしと「AI と違う答え」はあるときだけ足す。一覧では「あなたが見るとよいのは n 件」と、質問ごとの件数の行 (`#askGroups`) を出す
- 記号の説明は、画面名の右の「?」の図と、絞り込みのボタンの `title` に書く。マスの総数は件数の `title` と読み上げ用の文字だけに出す
- 表と右の詳細の境界は、ドラッグか ← → で幅を変え、ダブルクリックで戻す (`setupInspectorResizer`、`localStorage` の `decision.askDetailWidth`)。左右に並ぶ幅 (900px 以上) のときだけ出す
- `.ask-main` が窓の残りの高さを全部使い、動くのは表だけにする (`max-height` を `vh` で書かない)。欄や案内を開いて表の高さが 320px を下回るときと、狭い画面で詳細を開いたときだけ、ページも動く
- 列の幅は `fitColumns` が、詳細を開く前の幅から決める。マスを押しても列の幅と見出しの高さを変えない。書類の表の行は 40px (幅 640px 以下は名前と数を縦に置くので高くなる)

### 書類 × 観点の表

文書を置いた仕事 (`kind` が `documents`) は、質問が 1 つでもあると、縦に書類、横に観点の ○×？ の表になります (`ask.js` の `renderMatrix`。一覧の表は `renderGrid` のまま)。

- マスは「はい」で確か = ○、「いいえ」で確か = ×、迷い = ？、まだ = 空、答えなし = －。分類と段階は値を出す。色だけに頼らず、記号と `aria-label` で示す。矢印キーで移動し、タブ順に入るマスは 1 つ。回答中はマスのボタンをその場で書き換える (`patchCells`)
- 列の見出し (`headButton`) を押すと質問の内容を編集するダイアログが開き、その下のごみ箱で消す (確認あり)。列の見出しに並べ替えやメニューは置かない。「追加済みの質問 n 個を見る・直す」 (`#askAdded`、`renderAdded`、質問があれば一覧の仕事でも出す) は、下の入力の表と同じ並びの欄で直し、欄を離れたときに `saveField` が保存する。入力中の欄は描き直さない。分類と段階は選択肢を 1 つのボタンで示し、ダイアログで直す
- 「複数のチェック項目をまとめて入れる」 (`#askChecklist`、質問カードの折りたたみ、既定は閉じる。質問欄に複数行を貼り付けると自動で開く) は、見出し・質問・「はい」「いいえ」の条件を別々の欄に書く表 (`#askList`、`S.items`。部品は `item-table.js` / `item-table.css` の `itemTable.create` で、ホームと共通)。書いた文のまま「はい / いいえ」の質問にし (`POST /api/ask/{id}/checklist` の `items`、AI は使わない)、条件は `whenTrue` / `whenFalse` に入れる。見出しは 16 文字以内で `AskWork.Labels` に置き、質問の定義と指紋と判定には入れない (一覧の仕事では欄を出さない)。上限は 20 列で、入らない行と質問が空の行は表に残す
- 貼り付けた文章とファイル (.txt / .csv / .xlsx) を欄に分けるのは `AskService.ReadItems` だけ (`POST /api/ask/checklist-file`、JS に規則を書かない)。Excel から写したセルは貼り付けた欄から右へ、`短い名前: 質問 (はい: …、いいえ: …)` の行は 4 つの欄に、見出し行 (質問・観点・はい・いいえ など) があればその列に入れる。質問が入っている行は上書きしない。ホームの見本 (`text` で渡す) は、測った文のまま分けない
- 質問一覧のテキストを誤って調べる文書として 1 件開いたときは、上部に案内を出す
- 判定 AI は、数の大小 (「2 か月以上」に「3 か月前」)、打ち消し、基準のない言葉 (「十分ですか」)、「すべての項目に桁数がある」のような表の全件の確認が苦手 (全件の確認は前処理で数える)。見本の観点は「何なら「はい」で、何なら「いいえ」か」を質問の中に書く。書き換えたら Live で 30 件を判定し、`reference/answers.csv` と比べる
- `handOver.open('ask', { sample, questions, asWritten: true })` は、質問をこの一覧として入れる (ホームの契約書の見本)
- 「該当する箇所を AI に探してもらう」は `POST /api/ask/{id}/find`。チャットで選んだ文章を書く AI に、その 1 件の本文 (分けて判定した書類は、答えの元になった部分だけ) と質問だけを送る。抜き書きは `AskService.Locate` が本文にあるものだけを残し (空白と改行の違いは無視)、表示する文字も本文から切り出す。確かめられない抜き書きが混じったときや、説明の引用が本文にないときは、AI の説明を出さない。判定は変えない。結果は質問の指紋付きで `finds.json` に残し、質問を直すと出なくなる。この照合を緩めない
- 「？の n 件分の箇所を探す」 (`findAll` / `findEach`、「？あり」の表の上と ？ のマスの詳細) は、送り先・件数・送るものを確認画面で見せ、利用者が押してから、上の `find` を 1 件ずつ呼ぶ。送る先は確認したときの AI のまま変えない。箇所が見つかっていない、まだ答えていない ？ だけを送り、待つ間に答えたものは送らない。途中で止められ、失敗した件の理由はそのマスに残す (`S.findError`)。同じ失敗が 3 回続いたら止める
- 本文は「本文を見る (n 文字)」 (`data-act="body"`) を押すまで描かない。部分や抜き書きを押すと開いてその場所へ移り、開いた状態はその書類の間だけ保つ (`S.bodyRow`)。約 15 万文字を描くと詳細の幅の変更が重くなるため、`.ask-doc-text` は行の切れ目で約 2,000 文字の塊に分け、`content-visibility: auto` で見える塊だけを組む。移動先は高さが推定なので、描いた後に合わせ直す (`scrollToMark`)
- マスの記号は、○ と × が同じ大きさに見えるよう文字の大きさを変え、4 辺の余白を罫線を含めて 4px にそろえる
- マスの詳細は、根拠 (`.ask-find`、部分ごとの答え)、判断と次へ (`.ask-decide`、スクロールしても見える位置に残す)、本文の順。判断は「はい / いいえ」、分類と段階は選択肢のボタンで、AI と同じ答えなら `marks` の `right: true` (合っている)、違えば `false` (違う) を送る。`marks` は選んだ値を持たないので、3 つ以上の選択肢で AI と違う答えにしたときに何を選んだかは、開き直すと分からない
- 答えると、まだ答えていない次のマスへ自動で移る (後ろになければ先頭から)。「前の / 次の」は絞り込みに従う (`wanted`: ？あり は ？、×あり は ×、すべては × と ？)。すべての表で ？ に答えたときは次の ？ へ移る。ダブルクリックと Enter の押し続けで次の件まで答えないようにする
- 1 回の判定に渡すのは 64,000 文字まで (`AskService.MaxTextPerValue`)。GitHub Copilot は漢字の多い文章を 80,000 文字まで受け付け、90,000 文字は `tooLarge` で拒否する (2026-12 に測定)。拒否されたら半分にして聞き直す (`AskRowAsync`、16,000 文字まで)
- それより長い書類は `AskService.Parts.cs` が分けて判定し、1 つの答えにまとめる。`Split` はシート・段落・行の切れ目で分けて 2,000 文字重ね (シートの切れ目では重ねない)、シートの途中から始まる部分にはシート名を付ける。合計 640,000 文字 (`MaxTextPerDocument`) まで読み、それを超えた長さは `AskAnswer.CutAt` に残して「先頭の文字だけを見ています」と出す。一覧の行は分けず、1 つの値を切る
- まとめ方 (`Merge`): 「はい / いいえ」は、1 つの部分にでもあれば「ある」 (「〜はありませんか」は「いいえ」が 1 つでもあれば「いいえ」)。「すべて」「各」「漏れなく」などで全体を尋ねる質問 (`QuestionCheck.AsksAboutAll`、質問と `whenTrue` の言葉で見分ける。言葉を足すときは `AskTests` に例を足す) と段階で部分の答えが違うとき、分類で「その他」以外が割れたときは `Mixed` で要確認。部分ごとの答えは `Parts`、採用した部分は `DecidedBy`。各部分に「関係する記述があるか」も聞く方式は、測ると正解率が下がったので使わない
- 「毎回使う」のパイプラインも `input.splitLong` で同じように分けて判定する。答えが決まらない設問は「答えが決まらなかったので確認」に進む。分けて判定した行はテストにしない (テストは 1 回で判定するため)
- 後ろを読んでいない本文への「書いていない」という答え (ふつうの質問の「いいえ」、「〜はありませんか」や「すべて〜ありますか」(`QuestionCheck.AsksAboutAll`) の「はい」、分類の「その他」) は、確信度が高くても `AskAnswer.Unread` で要確認 (？) にする。向きは `QuestionCheck.AsksAboutAll` と `QuestionCheck.SaysAbsent` が決める
- 上限を変えると、前の上限で切れていた行の答えは `ForgetCutRows` が消して「まだ」に戻す (`AskWork.TextLimit`)
- Excel は見出しが短い名前 (なければ質問の全文)、値が ○ × ？ －。本文の列は出さない
- `askChatContext()` は、短い名前、× と ？ の数、開いているマス (書類名・質問・答え・見つけた箇所) を渡す。本文全体は渡さない

### 書類の読み込みとチェックリスト

`Work/DocumentText.cs` が Word (.docx / .docm、自前で zip と XML を読む)、Excel (.xlsx / .xlsm、同じく自前) と PDF (PdfPig、Apache-2.0) の文章を読みます。まとめて質問 (`TableReader`)、パイプラインのフォルダ / ファイル入力、AI チャットの `read_local_file` が同じものを使います (`read_local_file` の xlsx は既定でシートごとのセル、`asDocument: true` で文書としての文章)。

- 返すのは文章と PDF のページ数。読めないものは `Problem` が `scanned` (文字がない) / `locked` (パスワード) / `unreadable` (壊れている)。`.doc` は読まない
- Word は段落・表 (セルはタブ)・自動番号と箇条書き・脚注・ヘッダー / フッター (同じ内容は 1 回) を読み、変更履歴の削除分は除く。展開後 50 MB、入れ子 200 段まで。DTD は禁止
- PDF は行の位置から読み順を組み立てる。長い行が左右に並ぶページは左の段から読み、表は行のまま残す。縦書きと画像の中の文字 (OCR) は扱わない。500 ページか 60 秒で打ち切り、本文の末尾にその旨を書く (`Truncated`)
- Excel は `DocumentText.Excel.cs` が読み、zip と展開上限の処理は `DocumentText.Office.cs` で Word と共通にする。`CanRead` は Word と PDF だけのままで、Excel は `IsWorkbook` を見て呼び出し側が一覧か文書かを決める (1 つのブックは一覧でも文書でもありうるため)
- Excel の非表示のシート・行・列と取り消し線の文字は、見る人にとって有効でないので読まず、その旨を本文に書く (旧仕様で ○ が付くのを防ぐ)。フィルターと折りたたみは一時的な表示なので読む
- Excel の図形の文字は、表を切らないようにセルの後にまとめる。数式は保存済みの値、なければ式
- 表とみなすのは、セルの始まる列がそろう 3 列以上の行の並びで、空のセルを残し、縦の結合セル (40 文字以内) は各行に補う。空行で区切るが、結合セルや非表示の行による隙間では区切らない
- シートはストリームで読み、展開後 50 MB を超えたらそこまでを `Truncated` で返す (先頭から読めなければ `unreadable`)
- 根拠探しの `Locate` は空白と改行を無視するので、Excel のために照合は変えていない
- 見本は `samples/contracts/` (架空の業務委託契約書 30 件は `inbox/`、観点は `checklist.txt` (`短い名前: 質問`)、正解表は `reference/answers.csv`)。`New-SampleContracts.py` で作り直す

## 過去の判断から作る (`#/learn/<id>`)

人が判断し終えた一覧 (Excel / CSV と判断の列) から基準を作り、残りの行で答え合わせをして、任せる量を決めてから保存する画面です (`learn.js` / `learn.css` / `learn-i18n.js`、`LearnEndpoints.cs`、`src/Decision.Core/Learn/`)。画面に「プロファイル」「パイプライン」「確信度」などの内部の言葉は出しません。作業は `history/learn/<id>/` (`WorkFolder`) に残り、実行履歴 (`ExecutionHistoryStore`) には書きません。

- 分け方 (`LearnTable`): 判断は NFKC と空白をそろえて同じ種類にまとめ、2〜12 種類。乱数の種は固定。基準を書く行は種類ごとに最大 8 件・合計 40 件、答え合わせは残りから最大 200 件 (割合を保つ)。同じ内容の行は両側に入れない。答え合わせが 10 件未満なら始めず、30 件未満は目安と表示する
- 列の選び方: 判断の列と、判断が分かってしまう列 (名前が理由や担当、値がほぼ 1 対 1) は AI に渡さない。個人情報らしい列は最初は外す。送る前の確認 (`handOver.confirmSend`) で外した列は設定にも反映する
- 基準は設問 1 つで、名前は `decision`。2 種類なら boolean (`yesLabel` が「はい」)、3 種類以上は choice (選択肢の値は判断の言葉のまま)。AI が書くときは `IPipelineAiRunner` (チャットで選んだ AI) を使い、件数の偏りは渡さない。AI がなければ利用者が自分で書ける
- 任せる量 (`LearnMath`): 回答の確信度が線以上で、同点でないものを「任せる」に数える。保存するルール (`LearnRules.Profile`) の「迷ったら人が確認」と一致させること (片方だけ変えない)。おすすめは、任せる 10 件以上で過去と一致が 95% 以上の中で、任せる件数が最も多い線
- 「答え合わせに進む」と答え合わせの開始は、欄が足りなくても押せる。押すと足りない欄の理由 (`learn.missing.*`) を出し、その欄へスクロールしてフォーカスする (`goToMissing`、変換中は描き直さない)。任せる量のつまみと保存は手順 4 の下の帯 (`.learn-desk`、sticky) に置き、食い違いの一覧は先頭 3 件＋「残りの n 件を見る」 (`showAllDiffer`)
- 食い違いの「AI が正しい」は、一覧を書き換えずに正しい値だけを持つ。「過去が正しい」の行は、基準を直すと以後の計算とテストから外し、答え合わせをやり直す
- 「この基準で使い始める」は新しいキーだけで保存する (上書きしない)。プロファイル、テスト (最大 30 件)、`inbox/<キー>` を読むパイプラインを作り、「使う」を開く
- パイプラインのフォルダ入力は、`searchPattern` に `*.xlsx` / `*.xlsm` を明記して `expandStructuredFiles` を使うと、Excel の 1 枚目のシートを 1 行 1 件で読む。文章と CSV は Shift_JIS も読める
- AI チャットには `learnChatContext()` で、ファイル名・判断の列・種類と件数・基準・答え合わせの要約・食い違いの先頭 10 件 (送る列だけ) を渡す。`propose_questions` は設問 1 つで、種類の値を変える提案は受け付けない
- 見本は `samples/past-decisions/inquiries.csv` (`New-Inquiries.py` で作り直す)

## AI の見張り番 (`#/guard`)

Claude Code の `PreToolUse` フックとして、コマンド実行・ファイル変更・Web 取得の直前に確かめます (`src/Decision.Core/Guard/`、`GuardEndpoints.cs`、`guard.js` / `guard.css` / `guard-i18n.js`)。安全に関わるので、迷ったら「聞く」に倒します。

- フックは `Decision.Cli.exe guard-hook --settings <settings.json>` (`GuardHook`)。標準出力は JSON 以外を出さない。何も出さない = Claude Code のいつもの確認。フックの失敗や時間切れは素通しになるので、例外・読めない入力・20 秒超過は必ず `ask` を返す
- 順番: 固定の決まり (`GuardRules`) → 読むだけの早道 (`IsReadOnly`、許可リスト。連結・リダイレクト・置換があれば使わない) → 起動中のアプリの `POST /api/guard/check` → アプリがいなければ CLI 内の同じ `GuardService` (既定は固定の決まりだけ)
- 判定は Live だけ。Mock・エラー・時間切れ・`inputWarnings`・答えのそろわない回答・`agentAction` のないルートは `ask`。`allow` は利用者が「確認を省く」をオンにし、内容を全部 AI が見たときだけ
- AI に送る内容と記録は `SecretRedactor` で伏せる。記録は `history/guard/<yyyy-MM-dd>.jsonl` (30 日)
- アプリの住所と起動ごとの合い言葉は `settings.json` の隣の `guard-endpoint.json`。見張りを登録した利用者だけに書き、終了時に消す
- 設定は `UserSettings.Guard`。CLI は作業フォルダからプロファイルを探さない (リポジトリが自分に甘い決まりを持ち込めるため)。`ProfilesDir` / `LogDir` はアプリが書く
- 登録 (`GuardRegistration`) は変更前後を見せ、`token` が一致するときだけ書く。`args` に `guard-hook` があるものだけを触る。テストは `GuardHome` / `GuardCli` 設定で一時フォルダを使い、本物の `~/.claude` に触らない
- 固定の決まりを足すときは、`GuardRules` の id と既定、`GuardTexts` の理由、`guard.rule.<id>` の文言、`GuardRulesTests` のすり抜けと誤検知の例を足す
- AI チャットには `guardChatContext()` で状態・今日の件数・開いている記録を渡すだけ。登録や決まりを変えるツールは足さない

## 画面をまたぐ部品 (`hand-over.js` / `src/Decision.Core/Work/`)

- ファイルの受け取り (`handOver.readFiles` / `dropZone` / `pickFiles`)、ほかの画面への受け渡し (`handOver.open(view, { files, text, sample, questions })` と、開いた側の `handOver.take(view)`)、送る前の確認 (`handOver.confirmSend`) は共通のものを使う。「まとめて質問」だけは窓を出さず、同じ内容を表の上の帯で確かめる (件数と時間の文は `handOver.sendFacts` で共通)
- AI を使うボタンには、使う AI のアイコンを付ける (`styles.css`)。チャットや文章を書く AI に頼むボタンは `ai-mark` (きらめき)、判定 AI で各行を判定するボタンは `judge-mark` (天秤)。編集画面の実行ボタンのように Mock もあるものは `judge-live` を足し、Live のときだけ出す。新しいボタンもこれに揃える
- 文章を書かせる AI (質問や基準の下書き) は、チャットで選ばれているもの (`handOver.writingAi()`) を使う。判定エンジンとは別
- 表と文書の読み込みは `TableReader.Read`、画面ごとの保存は `WorkFolder` (`history/<画面>/<id>/work.json` と `files/`)、設問の検査は `QuestionCheck`
- 「これは何?」の図は `explain.js` / `explain.css` / `explain-i18n.js`。ホーム・まとめて質問・過去の判断から作る・見張り番の 4 画面の、画面名のすぐ右の「?」 (`data-explain-view`。文字は付けず、名前は `title` と `aria-label` だけ) を押すと、`#explainModal` に開く。自動では開かない
- 図は「渡すもの → すること → 結果」の 3 コマで、見本に近い具体例を使う。図の例は実際の動き (見張り番なら既定の決まり) と合わせ、「はい / いいえ」に良し悪しの色を付けない。画面の動きを変えたら図も直す
- 見た目の共通スケール: 文字 12・14・15・17・20・28 (ホームの見出しだけ 28、本文と入力は 14)、余白は 4 の倍数、角丸 4・8・12・20、並ぶボタン・入力・選択欄の高さ 32。共通部品 (`.btn` / `.input` / カード / 見出し / 帯 / サイドバー) はこの段に寄せ、色のトークンは変えない。読む画面 (ホーム・過去の判断から作る・AI の見張り番) は幅 760 で中央、表の画面 (まとめて質問・使う・編集など) は全幅。ホームの画面名もほかの画面と同じ `h1`。「✕」だけのボタンには読み上げ用の名前を付ける (対象が分かるものはその名前、閉じるものは「閉じる」)
- AI チャットには `window.<view>ChatContext()` (`workContext`) で画面の内容を渡し、質問の提案は `propose_questions` を `window.questionTakers[view]` で受け取る

## 利用可能な MCP ツール (`decision-studio`)

- `get_authoring_guide`: プロファイル・パイプライン JSON のスキーマ・規約・テンプレート取得 (`section` は `profile` が既定。パイプラインを書くときは `pipeline`、両方は `all`)
- `list_decision_profiles`: プロファイル一覧 (キー・名前・説明・`contextKind`)。設問・ルート・`inputSchema` も要るときは `detail: "full"`
- `get_decision_profile`: 指定プロファイルの設定 JSON と単体テスト取得。`view: "contract"` は呼び出しに必要な分 (入力の形、設問、ルートと `agentAction`) だけ
- `save_decision_profile`: プロファイル & 単体テストの作成・更新。既存の変更は `edits` (差分。パスは `profile.` か `testSuite.` から) で送れる
- `run_decision_profile`: 単発テキスト / JSON の判定実行
- `run_decision_tests`: 単体テストスイートの実行 (PASS / WARN / FAIL)
- `run_decision_folder`: ローカルフォルダ配下のファイルを条件フィルタ付きで一括ループ判定 (`dryRun` 対応)。既定は短い結果で、確率なども要るときは `detail: "full"`
- `ask_decision_adhoc`: 未登録の臨時設問を直接実行
- `list_connectors`: コネクタの一覧と設定項目を取得
- `list_pending_reviews`: 確認待ち (人の判断待ち) の一覧と内容を取得。読み取り専用
- `list_definition_versions` / `get_definition_version`: プロファイル・パイプラインの過去の版を取得

### プロジェクトへの登録 (画面の「MCP / CLI 連携」)

選んだフォルダの `.mcp.json` に `decision-studio` を書き込みます。Claude Code、GitHub Copilot CLI、VS Code が同じファイルを読みます (`src/Decision.Core/Storage/McpRegistration.cs`、`mcp-register.js`)。

- `POST /api/mcp/register/preview` で変更前後を返し、`POST /api/mcp/register` は確認時の `token` と一致するときだけ書く。書くのは `.mcp.json` だけ
- ほかのサーバーと、`decision-studio` に利用者が足した項目は残す。コメント付き・壊れた JSON・`mcpServers` 以外の形式は変更しない
- 書き込む内容は `/api/meta` の `mcpSnippet` と同じ `BuildMcpServerEntry` から作る
- 登録と解除は人がボタンで行う。AI チャットには `mcpContext` で状態だけを渡し、書き込むツールは足さない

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
- 数値比較 (`boolean` 確率 / `score` 数値): `{ "question": "severity", "operator": "gte", "value": 2.5 }` (`operator`: `gte`, `gt`, `lte`, `lt`, `eq`, `neq`)。`score` の数値はどの判定エンジンでも、最初の段階を 1 とする段階番号の期待値 (3 段階なら 1.0〜3.0)。確率が割れると中間の値になるので、「2 段階目以上」は `value: 1.5` のように段階の間で区切るか、段階名で比べる
- 文字列一致 (`choice` 値 / `score` レベル名): `{ "question": "category", "operator": "eq", "stringValue": "urgent" }` (`operator`: `eq`, `neq`)
- デフォルト: `{ "isDefault": true }`
- AND (すべて満たす): `{ "all": [ <条件>, <条件>, ... ] }`
- OR (いずれかを満たす): `{ "any": [ <条件>, <条件>, ... ] }`
- モデルの迷い具合で分岐: 単一条件に `"field"` を付ける。`confidence` (最有力の答えの確率。どの判定エンジンでも同じで、API が返す独自の confidence は使わない。boolean は max(p, 1-p))、`margin` (上位 2 候補の確率差。boolean は |2p-1|)、`tied` (同点なら 1)。例 `{ "question": "category", "field": "margin", "operator": "lt", "value": 0.2 }`。`field` と `stringValue` は併用しない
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

`contextKind: "json"` のプロファイルには、受け取る JSON の形を `inputSchema` (JSON Schema のサブセット: `type`, `required`, `properties`, `additionalProperties: false`, `items`, `enum`, `description`) で書きます (GUI では編集画面の STEP 5)。`get_decision_profile` (`view: "contract"`) と `list_decision_profiles` (`detail: "full"`) が返すので、MCP 経由で呼ぶ AI エージェントは推測せずに入力を組み立てられます。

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

- STEP 5 の「受け取る項目」は `inputSchema` の表 (`schema-table.js`) で、JSON 表示と切り替えられる (`localStorage` の `ds.schemaView`)。表は定義をその場で書き換え、表に出さないキーワードは残す。項目の集まりでないスキーマと、読めない JSON は JSON 表示だけで編集する。「サンプル入力から足りない項目を追加」は、既存の項目と説明を変えない
- 入力条件 (`input`) が参照するパスはすべて `inputSchema` で宣言し、`description` を書く。`save_decision_profile` は未宣言のパスや、スキーマに合わないテストケース入力を警告する
- STEP 3 の「入力のパス」は、`inputSchema` とテストケースの JSON 入力から集めた項目を一覧で選ばせる。`description` はそこにそのまま出る
- 候補を出す入力欄は `pick-list.js` にまとめ、`<input data-pick="<候補の出どころ>">` と書く (`pickSources` に足す)。`<datalist>` を `list` 属性で直接つなぐと、値が入った後にほかの候補が見えなくなるので使わず、`data-pick="list"` と `data-pick-list="<datalist の id>"` にする。パイプラインの分岐条件の候補は `pipeline.js` の `branchInputOptions`
- 判定時、種類の指定がない入力はプロファイルの `contextKind` で読む。JSON プロファイルに text として JSON オブジェクトや配列が来たときは JSON として読む
- スキーマと合わない入力は判定を止めず、結果の `inputWarnings` に返す。結果の `contextKind` は実際の読み方。エージェントは `inputWarnings` があれば入力を直して再実行してから、ルートに従って動く
- `inputSchema` の `description` は、届いた項目の分だけ `_fieldDescriptions` として JSON の先頭に足し、判定 AI に渡す (`InputDescriber`。Live だけで、Mock と履歴の入力には入れない)。最初の「。」 (英語は `. ` と大文字) までを画面の名前に使う (`plainWords.lead`) ので、短い名前の後に、書き方の決まりなど判断の手がかりを続ける。書き換えたら Live でテストする
- スキーマは形の宣言だけで変換しない。照合は `InputSchemaValidator` が 1 か所で行い、合わない項目を `inputProblems` (`path` / `code` / `expected` / `actual`) にも返す。前処理テストとドライランではレコードに付く。画面は `input-match.js` が、分岐パネル・STEP 3・フロー図の「入力 ✓ / ⚠ n / 未確認」・結果の一覧・詳細・「使う」に出す。前処理や条件やスキーマが変わったら「未確認」に戻す (`signature`)。照合の規則を JS 側に書かない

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

### 確認待ちと版の履歴

パイプライン実行で `agentAction: "ask_human"` のルートになったレコード (最後の判定で見る。どのルートにも `agentAction` がないプロファイルでは `useProfileWarnThreshold` を使うルート) と、承認待ちで止まった後続処理は、サイドバーの「確認待ち」に入ります。ドライランとポータブル版の実行は入りません。

- 人が AI のルートのまま確定すると何も実行しない。画面では下の帯に固定した「AI の判定どおりにする」の 1 回で確定して次の件へ移り、理由は `plain-words.js` の文で出す (判定したときの版のプロファイルの言葉で)。ルートを変えるときは「別の結果に変える」で選択肢と動く処理を見せてから確定し、そのルートの `trigger: "route"` の後続処理だけをそのレコードに実行し、`requireConfirmation` の付いた処理は新しい承認待ちにする。`trigger: "complete"` は動かさない。後続処理の承認は帯の右端が「承認して実行」、その左が「却下」で、承認の手順は省かない。コメントとテスト追加は「コメントを付ける」で開くまで畳む
- 判断せずに外すのは「取り下げる」 (開いた件の右上) と「選んで取り下げる」 (一覧の上で複数選択。検索で隠れている件は含めない)。状態は `withdrawn` で何も実行せず、テストにも足さない。「判断済みも表示」で出して「元に戻す」と取り下げる前の状態に戻る (`POST /api/reviews/withdraw` / `restore`)。処理中と判断済みの件は変えない。確定と同じく人だけが行い、AI チャットと MCP にツールを追加しない
- 後続スクリプトのレコードでは `_route` が人の選んだルート、`_aiRoute` が AI のルート、`_reviewComment` がコメント
- 実行時のパイプライン定義とレコードを `history/reviews/<runId>.json` に保存し、後の編集や実行履歴の削除に影響されない
- 確定と承認は画面で人だけが行う。AI チャットと MCP に確定・承認のツールを追加しない
- 一覧や 1 件の読み込みに失敗したら、「選んでください」や空の一覧に戻さず、その場所に理由と「もう一度試す」を出す (`inbox.loadError` / `inbox.openError`)。決める帯のボタンは、読み込めた件のものだけを出す
- 保存した定義は `history/versions/` に版として残る (保存 100 版、未保存で実行した下書き 20 版)。以前の版に戻すときは `get_definition_version` で読み、`propose_*` で提案する。シークレットの値は含まれない

### 「はい」の理由を具体的に示す (`explainedBy`)

`boolean` の設問に、その「はい」の中身を答える `choice` (または `score`) の設問の名前を書きます (GUI では STEP 2 の設問カードの「理由を具体的に示す設問」)。

```json
{ "kind": "boolean", "name": "hasConcern", "instructions": "...", "whenTrue": "...", "explainedBy": "concernType" }
```

- 結果の画面は、`whenTrue` の代わりに、選ばれた選択肢の `description` (最初の「。」まで) を理由に出す
- 判定 AI には送らず、ルートも変わらない。空のときはキーごと省略する
- 存在しない設問や `boolean` の設問を指すと、保存時と AI の提案時に警告する
- ルートの `description` は「当てはまる場合: 次にすること」の形で書くと、結論の下に次にすることだけが出る

### 結果の表の見出し (`label`)

設問に短い名前 (16 文字くらいまで) を書くと、結果の表の見出しに設問名の代わりに出ます (GUI では STEP 2 の設問カードの「短い見出し」)。判定 AI には送らず、ルートも「新着だけ」の判定のしかたの比較も変わりません。空のときはキーごと省略します。

```json
{ "kind": "boolean", "name": "q1", "label": "エラー処理", "instructions": "エラーが起きたときの処理が書かれていますか?" }
```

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
- スクリプトの制限時間は `preprocess.timeoutSec` と、スクリプト後続処理の `timeoutSec` で指定する (秒、省略時 60、5〜3600)。GUI では STEP 2 のスクリプト欄と後続処理の「秒でタイムアウト」

パイプラインの拡大エディター、定期実行、ポータブル版の書き出し画面でも、右上の AI または Ctrl+J で同じチャットを開けます。拡大エディターでは、編集中のスクリプト、テンプレート、LLM プロンプト、エージェントの指示文のどれを開いているかが AI に伝わります。例えば「このスクリプトにエラー処理を追加して」と依頼し、差分を確認して適用すると、開いている欄に変更が反映されます。保存はパイプライン画面で行います。

AI チャットでは「MCP なし」(direct) と MCP モードのどちらでも、AI は既存の定義の変更を `edits` (変更する項目だけの差分) で提案できます。パイプラインは `propose_decision_pipeline`、プロファイルは `propose_decision_profile` と `test_draft_profile` が受け付けます。`{ "path": "preprocess.script", "oldText": "...", "newText": "..." }` は文字列項目の一部置換 (`oldText` は 1 か所だけ一致)、`{ "path": "branches[id=review].label", "value": ... }` は値の設定、`{ "path": "postActions[id=old]", "remove": true }` は削除です。パスはドット区切りで、パイプラインはルートから、プロファイルは `profile.` または `testSuite.` から書きます (例 `profile.questions[name=hasRisk].instructions`)。配列は `[n]`・`[id=x]`・`[name=x]`・`[+]` (末尾に追加) で指定します。アプリは編集中のドラフト (同じキーでなければ保存済みファイル) に差分を当て、完全な定義にしてから検証・提案カード表示・ログ保存を行います (`src/Decision.Core/Chat/PipelineEdits.cs`、`ChatAuthoring.ExpandEdits`)。当てられない差分はそのターン内で AI に返します。前回の送信から変わっていない定義のスナップショットは、同じ AI セッションが続いていれば送り直さず「unchanged」と伝えます (`ChatService.BuildPrompt` の `knownSnapshots`)。プロンプトに入れる JSON は日本語を `\uXXXX` にエスケープしない (`ChatJson.Prompt`)。

チャットのトークンを増やさないための決まり:

- 新規プロファイルは `test_draft_profile` に 1 回だけ全文を書き、同じターンの提案は `fromTestedDraft: true` (必要なら `edits` を追加) で済ませる。提案がモックテストで不合格だったときの修正も同じ書き方にする (`edits` だけだと開いているドラフトからやり直しになり、最初の変更が消える)。テスト済み・提案済みの下書きは `ChatDrafts` が持ち、次のターンには引き継がない
- MCP モードでは、未保存の編集内容をチャットごとの固定パスのファイル (`--chat-draft`、`ChatDraftFile`) で MCP プロセスに渡す。Copilot は MCP プロセスを使い回すため、ターンごとに変わる値を起動引数に入れない。ファイルはターン終了時に消す
- システムプロンプト (`BuildSystemPrompt` / `DirectChat.SystemPrompt`) には日時・画面・選択中の項目など変わる値を入れない (プロンプトキャッシュが効かなくなる)。変わる値はメッセージ側に入れる。Claude Code には `--system-prompt-file` で渡し、標準のプロンプトは使わない
- Copilot SDK は 20KB を超えるツール結果を一時ファイルに逃がし、AI には冒頭しか渡さない。チャットからそのファイルは開けないため、`CopilotChatBackend.MaxToolOutputBytes` で上限を上げている。ガイドなどの戻り値はこの上限に収める
- AI に返す JSON は `UnsafeRelaxedJsonEscaping` で書き、JSON を文字列として二重に包まない
- チャット用のテスト結果は `ChatAuthoring.CompactTests` で短くし、合格したケースは 1 行にする。MCP モードの一覧ツールもキー・名前・説明だけを返す。外部の MCP クライアント向けは `McpServerHost.Results.cs` で短くし、全部入りは `detail: "full"` で返す (`run_decision_tests` は常に全部入り)
- `get_authoring_guide` は `section` (`profile` / `pipeline` / `all`) で必要な側だけを返せる。ガイドに項目を足したら、`ChatAuthoring` の `PipelineOnlyGuide` / `ProfileOnlyGuide` のどちらに入るかも決める

## パイプライン定義 (`pipelines/**/*.pipeline.json`)

パイプライン実行時だけ前処理・後続処理スクリプト (PowerShell / Python) に渡す環境変数を、定義の最上位 `env` (`[{ "name": "TARGET_MONTH", "value": "2026-04", "note": "..." }, { "name": "API_TOKEN", "secret": true }]`) で設定できます (GUI ではヘッダー右の「•••」→「⚙ 環境変数」)。PowerShell は `$env:NAME`、Python は `os.environ.get("NAME")` で参照できます。`secret: true` の値はこの PC の `%LocalAppData%\DecisionStudio\pipeline-secrets.json` に Windows DPAPI (CurrentUser) で暗号化保存され、`.pipeline.json`・ポータブル版・AI チャットには出力されず、スクリプトの標準出力・標準エラー・ログでは `***` にマスクされます。予約変数 (`DECISION_INPUT_FOLDER` 等) は上書きできません。

プロファイルとパイプラインの左サイドバーのフォルダ開閉状態は、画面ごとにブラウザーの `localStorage` に保存され、次回起動時に復元されます。

保存済みパイプラインの「•••」→「定期実行」(ON のときはヘッダーのピルからも) から、この PC の Windows タスクを確認付きで登録・更新・解除できます。更新は上の間隔、モード、自動許可を使い、未保存の変更も保存します。解除は Windows タスクだけを削除します。直接登録した同一ユーザー・保存先・キーのタスクだけを操作します。パイプラインやそのフォルダを削除・移動・改名すると、元のキーで登録したタスクは自動で解除されます (新しいキーで使うときは登録し直す)。AI チャットでは schedule の変更を提案し、Windows への反映は利用者が画面で確認します。XML と PowerShell は詳細オプションです。

「Decision Studio 起動中に定期実行する」は `schedule.enabled` に対応します。保存すると起動中に `schedule.intervalMinutes` 分ごとに `schedule.mode` で実行します。Windows タスク スケジューラ用の `pipeline-schedule` は、登録用 PowerShell を表示するだけです。CLI で `--interval-minutes`（1～10080）を省略すると毎日 9 時になります。画面では保存後に「登録用 PowerShell をコピー」を押し、PowerShell に貼り付けて 1 回実行すると指定間隔で登録できます。組み込みと Windows の二重実行に注意してください。「タスク XML を保存」は同じ設定と絶対パスを使い、作成時刻の 1 間隔後からログオン中に繰り返す Windows タスク定義を出力します。利用者が「タスクのインポート」で登録します。Windows のみで動かすなら `schedule.enabled` は false にします。

フォルダ / ファイル入力は Word、PDF、Excel も読めます (`input.searchPattern` に `*.docx;*.pdf;*.xlsx` を書く。既定には含まない)。Excel は、フォルダ入力で `expandStructuredFiles` がオン (既定) なら 1 枚目のシートを 1 行 1 件、オフなら 1 冊 1 件の文書 (`content` に全シートの文章)。`files` 入力ではオフのときだけ Excel を読む。画面のチェックは「CSV・Excel の行 / JSON配列を個別レコードに展開」。前処理スクリプトがなければ 1 ファイル 1 件 (`content`、PDF は `pages` も) で、読めないファイルはログに理由を出して除きます。前処理スクリプトにはファイルのパスだけが渡ります (`PipelineExecutionService.Documents.cs`)。

`input.maxCharsPerRecord` を超えるレコードは、既定では先頭だけを判定します。`input.splitLong: true` (GUI では STEP 1 の「長いものは分けて判定する」) にすると、その文字数ごとに分けて判定し、「まとめて質問」と同じ `AskService.Merge` で 1 つの答えにまとめます (`Engine/LongInput.cs`)。

- JSON の入力では、最も長い文字列の項目だけを分け、ほかの項目は全部の部分に付ける。ルートの `input` 条件は分ける前の入力で見る。全体で 640,000 文字まで
- 部分の答えが食い違うなどで決まらない設問は `kind: "refused"` にし、`reason` に `partsDisagree` / `partNotAnswered` / `notReadToTheEnd` を入れる。どの条件にも一致しないので、既定のルートは `ask_human` にする (違えば `ValidatePipeline` が警告する)
- 分けた数は結果の `partCount`。切ったときと分けたときは、「使う」と 1 件の詳細に `plainWords.longNote` が出す。切った件があれば、「使う」の一覧の上にも件数を出す。単発の判定とテストは分けない

判定結果テーブルの列は、「列の表示設定」の 📌 で左端に固定できます。定義には `tableConfig.pinnedColumns` (配列。`in:<入力項目>` または `q:<設問名>`) として保存され、AI チャットの `propose_decision_pipeline` でも指定できます。「使う」の結果の形は `tableConfig.answerTable` (`marks` = 質問ごとの ○ × ？、`words` = 答えの言葉、省略 = 1 件に 1 つの結果) で決まり、「使う」の結果の見出しの横の「見せ方」で切り替えます。既存のパイプラインも切り替えられます。

パイプラインを開くと、使っているプロファイルがその下に自動で表示されます (`pState.openedPipeline`)。ほかのパイプラインも行の右端の矢印を開くと、主判定または分岐と、入れ子を含む後続処理で参照するプロファイルが表示されます。プロファイル名でも検索できます。子項目を選ぶと、パイプラインの一覧を保ったまま編集画面が開き (`openingFromPipeline` / `pipelineOrigin`)、上部の「← パイプライン名」で戻れます。複数のパイプラインで使うものには「共有 n」が付きます。「参照先なし」は保存先のキーを確認してください。

サイドバーは上から、仕事の入口 (ホーム・まとめて質問・過去の判断から作る・確認待ち)、パイプラインとプロファイルの一覧、見返すもの (実行履歴)、最下段の 1 行 (設定・「連携」・ヘルプ) の順です。「連携」を押すと、コネクタ・AI の見張り番・MCP / CLI 連携が開きます。一覧のタブは「パイプライン (処理の流れ全体)」「プロファイル (中で使うルール)」の順で、起動時はパイプラインの一覧を出します (`#/profile` で開いたときはプロファイル)。一覧の検索欄は表示中の一覧が 10 件を超えるときだけ出し、`Ctrl+K` では件数にかかわらず開いてフォーカスします (絞り込みの文字が入っている間も出し続け、変換中は描き直しません)。`Ctrl+N` とメニューの「新しいフォルダ」は、表示中の一覧 (`state.sidebarList`) の側に作ります。プロファイルを開くと、名前の下の「使用先」 (`renderProfileUsedBy`) に使っているパイプラインが 3 件まで出て、押すと移動します。未使用なら「このプロファイルでパイプラインを作る」 (`newPipelineForProfile`) を出し、そのプロファイルを選んだ未保存の下書きを開きます。AI チャットには同じ内容が `editorContext().referencingPipelines` で渡ります。

プロファイル一覧では、検索と「パイプラインで使用中」「パイプラインで未使用」を組み合わせて絞り込めます。件数は保存済みの参照元パイプライン数です。同じパイプライン内で何度使っても1件です。未使用でも CLI や MCP から直接使われている可能性があります。共有プロファイルを変更する前に、AI チャットで「この変更が影響するパイプラインは？」と確認できます。サイドバーのプロファイル行では使用状況を鎖アイコンで示し (未使用は薄表示)、詳細は `title` のツールチップに出ます。

`list_decision_pipelines` の `referencedProfileKeys` は保存済み定義から集計した読み取り専用の一覧です。変更は `profileKey`、`branches[].profileKey`、または連鎖の `targetProfileKey` に提案してください。

判定ロジック (`.decision.json`) と前後処理 (`.pipeline.json`) は分離して管理します。パイプラインも多階層フォルダで整理できます。

- `list_decision_pipelines`: 保存済みパイプライン一覧を取得
- `get_decision_pipeline`: パイプライン定義 JSON を取得
- `save_decision_pipeline`: 前処理スクリプト・テンプレート・対象プロファイル・後続処理を保存。既存の変更は `edits` (差分) で送れる
- `run_decision_pipeline`: パイプラインを実行 (`dryRun: true` で前処理プレビューのみ)
- `list_pipeline_runs`: 保存されたパイプライン実行履歴を取得。`runId` でその回の結果、`recordId` も付けると 1 件の全詳細

`run_decision_pipeline` は、保存済みの入力の代わりに今回だけのデータを渡せます (`PipelineExecutionService.ExecuteHandedOverAsync`)。

- `inputFiles`: ファイルの絶対パス (フォルダを書くと、直下の対象ファイル)。`inputText`: 文章や JSON。`inputTextName`: 種類が大事なときのファイル名 (例 `claims.csv`)。合計 20 MB、200 ファイルまで
- 入力が `folder` / `files` のパイプラインだけで使える。読めない種類やパスの誤りはエラーにし、保存済みの入力では実行しない
- 定義は変えない。「使う」と同じく `history/quick-input/` に写して読み、履歴には `oneOff` が付く
- `trial: true`: 入力全体から最大 3 件だけ判定し、後続処理を動かさず「確認待ち」にも入れない
- 結果は件数と、エラー・`stop`・`ask_human` を先頭にした最大 20 件 (`resultLimit` で 0〜200)。項目や確率まで全件要るときは `detail: "full"`

パイプライン定義の最上位に `"concurrency": 8` のように書くと、判定ステップと連鎖プロファイルで同時に判定する件数を指定できます (省略時 4、1〜64)。Jev のような速い判定モデルで大量のレコードを回すときは上げ、判定 API が `rateLimited` を返すときは下げてください。保存される結果は、終わった順ではなく入力順に並びます。

STEP 2 (前処理) 直後に AI を使わず機械的に複数の STEP 3 (判定プロファイル) または AI スキップ (直接後続処理) へ振り分けたいときは、パイプライン最上位に `"branches": [ ... ]` を指定します。各ブランチは `condition` (`input` パス・数値/文字列比較・`contains`/`not_contains`・`all`/`any`・`isDefault`)、`profileKey` (空または `null` で AI スキップ)、任意の `contextKind`/`contextTemplate` 上書き、`note`、配下の `postActions` を持ちます。全体共通の `trigger: "complete"` アクションはトップレベル `postActions` に置きます (例: `pipelines/Sample/multi-branch-triage-sample.pipeline.json`)。

### 新しく届いたものだけを判定する (`input.newOnly`)

`input.newOnly: { "enabled": true, "keyField": "問い合わせ番号" }` を書くと、保存済みパイプラインは前の Live 実行で判定したものを飛ばし、新しく届いたものと中身が変わったものだけを判定します。省略時は無効です (GUI では STEP 1 のチェック、フロー図の入力の箱に「新着だけ」)。

- 1 件の見分け方: `keyField` があればその項目の値。空なら、1 ファイル 1 件の入力はファイル (`source`)、行のある入力 (CSV / Excel / コネクタ) は中身のハッシュ。ハッシュは前処理スクリプトの後の項目から作り、`_` で始まる項目、`sizeBytes`、更新時刻は使わない
- 照合は `preprocess.llm` の前、`maxRecords` で切る前。新しい件が `maxRecords` に達するまで読み進める
- 覚えるのは Live で正常に判定できた件だけ。エラーの件は次回も判定する。Mock、ドライラン、試行、今回だけのファイル、選んだ件の再実行、未保存のパイプラインでは、絞り込みも記録もしない。途中で止めた実行は何も覚えない (その件は後続処理にも「確認待ち」にも渡っていないため)
- 記憶は `history/new-only/` (`NewOnlyStore`)。パイプラインの削除・移動・改名に合わせて消す・移す。ポータブル版には同梱せず、受け取った側のフォルダの `history/` にたまる
- 判定のしかた (参照するプロファイルの設問・ルート・しきい値・モデル・escalation と、前処理・テンプレート・分岐) が変わっても、自動ではやり直さない。`rulesChanged` を返し、「使う」で利用者が選ぶ
- 新着がないときは後続処理を動かさない。定期実行は実行履歴にも残さない
- `PipelineRunRequest.recheckAll` (MCP `run_decision_pipeline` の `recheckAll`、CLI `pipeline-run --recheck-all`、ポータブル版は `run.cmd --recheck-all`) で全件をやり直す。結果と実行履歴の `newOnly` に `newCount` / `changedCount` / `knownCount` / `rulesChanged` を返し、中身が変わった件には `changed: true` が付く
- `GET /api/pipelines/new-only/{key}` は覚えている件数、最後の実行、直近 14 日の日ごとの件数を返す。`DELETE` で記憶を消し、`POST` は変わった判定のしかたを受け入れる (前の件はやり直さない)
- 「使う」では主ボタンが「新しく届いた分をチェック」になり、「全部やり直す」は確認を挟む。新着だけでないフォルダ・コネクタのパイプラインには、2 回目の実行の後に 1 回だけ切り替えを提案する (`localStorage` の `ds.newOnlyAsked`)
- 抜き取り確認: 結果が 10 件以上で、人が見なくてよい件が 5 件以上あるとき、5 件を選んで「合っている」「違う」で確かめる。同じ実行では同じ 5 件で、進み具合は `localStorage` の `ds.spot.<key>`

### STEP 2 (前処理) で LLM 構造化抽出を使う (`preprocess.llm`)

書式がバラバラな非構造化テキスト (メール本文・メモ・問い合わせ文など) から、スクリプトの正規表現ではなく軽量 LLM で JSON 項目を抜き出したいときは、`preprocess.llm` を使います (GUI では STEP 2 の「LLM 構造化抽出」)。

- 実行順: 入力読み込み → (有効なら) 前処理スクリプト → `preprocess.llm` (レコードごとに並列実行、ツールなし) → `contextTemplate` 展開 → `branches[]` 評価 → STEP 3 判定
- 主な項目: `enabled` (`true`), `engine` (`"claude"` | `"copilot"`), `model` (例 `"haiku"`), `prompt` (`{{field}}` テンプレート), `outputSchema` (JSON Schema。各トップレベルプロパティがレコードの項目になり、`contextTemplate` や `branches[]` からそのまま参照できる), `outputField` (任意), `concurrency` (1〜8、既定 2), `timeoutSec` (既定 90), `mockOutput` (任意。空なら `outputSchema` から仮の JSON を生成), `note` (編集者メモ)
- Mock モードではエンジンを呼ばず、`mockOutput` または `outputSchema` 由来の仮データを使う。Live に切り替えて「前処理テスト」または本実行すると実際の LLM を呼ぶ
- 例: `pipelines/Sample/ai/llm-preprocess-extract-sample.pipeline.json`

### 迷った件だけエージェント調査して再判定する (Triage -> Enrich -> Re-decide)

全件に重い前処理や外部調査をかけるのではなく、まず STEP 3 で軽量に 1 次判定し、明確な許可・ブロックはそのまま終了させます。要確認 (`review`) になった件だけ STEP 4 の同じルートに `actionType: "agent"` (作業フォルダのポリシーや資料を調べて `{{_resultsFile}}` に根拠を追記) を置き、その次の後続処理として同じルートに `actionType: "profile"` (2 次判定プロファイル。自己循環を避けるため別プロファイル) を並べることで、必要な件だけ調査してから再判定できます。

- 例: `pipelines/Sample/ai/triage-agent-redecide-sample.pipeline.json`

### 後続処理で LLM やエージェントを使う (`actionType: "llm"` / `"agent"`)

後続処理には、スクリプトとプロファイル連携のほかに、Claude Code または GitHub Copilot を使う 2 種類があります。どちらも文章やファイルを作るだけで、ルートは決めません。LLM の出力で分岐させたいときは、その項目を読むプロファイルを連携 (`actionType: "profile"`) で挟んでください。

- エンジンは `engine` に `"claude"` (Claude Code CLI) か `"copilot"` (GitHub Copilot SDK) を書く。`model` は任意 (Claude は `haiku` / `sonnet` / `opus` などの別名も可、Copilot は空なら既定のモデル)
- Mock モードではエンジンを呼ばず、`mockOutput` (`{{項目名}}` テンプレート) を結果にする。単体テストやサンプルの確認は Mock で行う
- `llm`: ツールなしの単発生成。`executionMode: "per-item"` はレコードごとに呼び、結果をレコードの項目 `llm.outputField` (既定 `llmOutput`) に書く。後続のスクリプト、結果テーブル、出力ファイルからそのまま使える。`"batch"` は対象レコード全体で 1 回呼び、`{{_records}}` (JSON 配列) と `{{_count}}` を使える。結果は後続処理の結果 (`outputText`) に入る
- `agent`: 対象レコード全体に対して 1 回動かす。レコードは `<workDirectory>/.decision-agent/<日時>-<id>/records.json` に置かれ、タスクから `{{_recordsFile}}` (作業フォルダからの相対パス)・`{{_runDir}}`・`{{_workDir}}`・`{{_count}}` で参照する。相対パスの `workDirectory` は `pipelines/` を置いたフォルダ基準
- `agent.allowedTools` は Claude Code の書き方 (`Read`, `Glob`, `Grep`, `Write(out/**)`, `Edit`) で書く。`Write(パス)` で書き込み先を絞れる。ファイル操作以外のツール (Bash・PowerShell・WebFetch・WebSearch・Task などのサブエージェント・MCP ツール) は常に拒否し、ファイル操作は作業フォルダ内に限る。配列の 1 要素に 1 ツールを書く (`"Read,Grep"` のようにカンマやスペースで並べた要素は拒否される) (Copilot では `view` / `glob` / `grep` / `create` / `edit` / `apply_patch` に読み替え、権限ハンドラで同じ範囲を確認する)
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

### コネクタ (`input.connector` / `actionType: "connector"`)

コネクタは設定フォームを持つ入力・出力の部品です。入力は `input.sourceType: "connector"` と `input.connector: { "id", "settings" }` (GUI では STEP 1 の「コネクタ」タブ)、出力は後続処理の `actionType: "connector"` と `connector: { "id", "settings" }` です。

- 組み込みは `excel` (入力・出力)、`teams` (出力、Workflows の Webhook)、`slack` (出力、Incoming Webhook)、`sqlserver` / `github` / `jira` / `outlook` (入力・出力、常に batch)
- 設定名は `list_connectors` で確認する。`excel` は `path` / `sheet` / `headerRow`、出力はさらに `keyColumn` / `keyField` / `columns` / `outputPath` / `overwriteSource`。`teams` / `slack` は `webhookUrl` / `title` / `message` / `item` / `maxItems`
- `excel` 入力: 1 行 1 レコード。`_row` / `_rowHash` / `source` が付く。数値は数値のまま、日付は `yyyy-MM-dd`。Mock でも実際にファイルを読む。前処理スクリプトは行を `$InputRecords` / `InputRecords` で受け取る
- `excel` 出力: 対象レコード全体で 1 回。`columns` は 1 行 1 つの「列名 = テンプレート」。`keyColumn` で照合し、空なら `_row` (読み込み後に行が変わっていないこと)。既定は元の隣に新しいファイル。`outputPath` は実行のたびに元から作り直すので、同じ `outputPath` をルートごとに置かず `trigger: "complete"` の 1 ステップにする。`overwriteSource` は元を書き換えて `.bak` を残す。数式セルは上書きしない。一致しない行はログに出る
- `teams` / `slack`: batch は 1 通 (`{{_count}}` とレコードごとの行を `maxItems` まで)、per-item は `maxItems` までレコードごとに 1 通。per-item が途中で失敗して再実行すると、送信済みの分も再送される
- `sqlserver`: `server` / `database` / `user` (空なら Windows 認証) / `password` / `trustServerCertificate`。入力は `query` (列名が項目名。必ずロールバックするのでデータは変わらない) と `mockRecords` (Mock 用の JSON 配列)。出力は `statement` を 1 トランザクションでレコードごとに 1 回実行し、値は `@名前` と `parameters` (1 行 1 つの「名前 = テンプレート」) で渡す。`statement` に `{{項目}}` は書けない
- `github` / `jira`: 入力は `repository` / `kind` / `state` / `labels` / `includeDiff`、Jira は `baseUrl` / `email` (Data Center は空) / `jql` / `extraFields`。出力は `action` が `comment` (`{{number}}` / `{{key}}` の課題に `body`・`labels`、Jira は `transition` も) か `create-issue` (`title` / `body`、Jira は `project` / `issueType` も)。途中で失敗して再実行すると、書き込み済みの分も重複する
- `outlook`: 従来の Outlook (classic) が必要。入力は `mailbox` / `folder` / `unreadOnly` / `days` / `subjectContains`、出力は `reply` (下書き保存だけで送信しない) / `category` / `markRead` / `moveTo`。出力は Outlook 入力のレコードだけが対象で、前処理スクリプトは `_entryId` と `_storeId` を残す
- `sqlserver` / `github` / `jira` / `outlook` は Mock では接続せず見本のレコードを返す。SQL Server と Outlook の処理は `src/Decision.Core/Connectors/Scripts/*.ps1` (埋め込み、Windows PowerShell で実行)
- `webhookUrl` / `token` / `password` には値ではなく、「⚙ 環境変数」に秘密として登録した変数の名前を書く
- `requireConfirmation` は既定で true で、確認待ちで止まる。定期実行の `allowAutoScripts` はコネクタに効かない。通知など 1 ステップだけ false にすると定期実行でも確認なしで動く。Mock は書き込みも送信もせず、内容を表示するだけ。AI チャットの提案で false の処理があれば、提案カードに警告が出る。新しく false にする提案は `propose_decision_pipeline` が差し戻し、利用者が承認なしを求めた言葉を `userAskedNoApproval` に入れたときだけ通す (保存済みの定義で既に false の処理は対象外)
- 自作コネクタ: `pipelines/` の隣の `connectors/<id>/` に `connector.json` とスクリプトを置く。フォルダ名 = id (英小文字・数字・ハイフン)。`engine` は `powershell` / `pwsh` / `python`、設定の型は `text` / `multiline` / `number` / `boolean` / `select` / `secret`。スクリプトは `CONNECTOR_SETTINGS` (JSON、シークレット解決と既定値の反映済み)、`CONNECTOR_KIND` (`input` / `output`)、`CONNECTOR_DIR` を読む。入力は前処理と同じくオブジェクトを出力し、出力は後続スクリプトと同じく `$Records` / `Records` を受け取る。`mockRecords` は Mock の入力レコード。入力スクリプトは Live で確認なしに実行される
- AI チャット: `list_connectors` で調べ、コネクタのステップ追加や自作コネクタの作成を依頼できる (`connectors/` 配下のファイルは差分で提案される)
- 出力のテンプレートでは、設問の回答を `{{_answer.<設問名>}}` で書ける (choice は選んだ値、score は段階名、boolean は確率)。存在しない `{{_項目}}` は空になり、入力が組み込みコネクタで前処理スクリプトがないときは検証で警告する
- コネクタの設定フォームは `connector-form.js`。Excel はブックを読んでシート・見出しの行・列を選ばせ (`/api/connectors/excel/files`・`/inspect`)、SQL Server は SQL 文の `@名前` を拾って値を選ばせる。保存する JSON の形はフォームに関係なく同じで、出力の接続設定が入力と同じ間は、入力を変えると出力にも反映する。組み込みコネクタに設定を足すときは、フォームでの見え方 (詳細設定に入れるか、値の選択にするか、操作によって隠すか) も `connector-form.js` で決める
- サイドバーの「コネクタ」画面 (`connectors.js`) は、一覧・使用中のパイプライン・読み込めない自作コネクタを表示し、選んだパイプラインに未保存の変更として追加する。AI チャットには `connectorContext` として渡る
- 例: `pipelines/Sample/excel/excel-connector-sample.pipeline.json` (Excel の読み書き)、`pipelines/Sample/connectors/github-issue-triage-sample.pipeline.json` (GitHub の Issue にコメント)、`samples/connectors/local-json/` (自作)

## パイプラインをポータブル版で配布する

アプリをインストールしたくない人にパイプラインを渡すときは、1 つのパイプラインと必要なものだけを書き出します。受け取る人は zip を展開し、`input/` にファイルを置いて `run.cmd` を実行するだけで使えます (結果は `output/` に `.xlsx` と `.json`)。受け取る人は Claude Code または GitHub Copilot を使える前提です。

- 書き出し: GUI のパイプライン画面「ポータブル版を書き出す」、CLI `Decision.Cli.exe export-pipeline <pipelineKey> [--out <dir>] [--definitions-only] [--no-tests] [--include-input-samples] [--no-zip]`、MCP ツール `export_pipeline_portable`
- 事前確認: 読み取り専用の MCP ツール `preview_pipeline_export` で、同梱されるプロファイルと警告を書き出す前に確認する。AI チャットでは、これで内容を説明し問題点を指摘してから書き出す
- モード: 「実行ファイルも同梱」 (`Decision.Cli.exe` と GitHub Copilot ランタイムを含む。約 430 MB。`publish.cmd` で発行した版が必要) と「定義だけ」 (数 KB。受け取る人がアプリまたは `Decision.Cli.exe` を用意する)
- 含まれるもの: パイプライン、参照するすべてのプロファイル (`profileKey`、`branches[].profileKey`、連鎖する `profile` 後続処理、入れ子の後続処理)、その `.tests.json`、エージェントの作業フォルダ。`scriptFile` は中身が埋め込まれ、`input.folderPath` は `input` に書き換わる
- コネクタ: 自作コネクタは同梱し、Excel のパスは `input/` と `output/` に書き換える。シークレットの値は含まれない
- 含まれないもの: アプリ設定 (API キー)、実行履歴、パイプラインの実行履歴、チャットログ

```
<name>-portable/
  run.cmd, README.txt, CLAUDE.md, AGENTS.md, portable.json
  pipelines/..., profiles/..., input/, output/
  bin/Decision.Cli.exe, bin/runtimes/..., bin/LICENSE.txt, bin/THIRD-PARTY-NOTICES.txt   (実行ファイル同梱のときだけ)
```

書き出し前に直すべき警告 (警告が出ても書き出しは進む):

- インラインスクリプト内の絶対パスは書き換わらない。`input/` / `output/` からの相対パスか、バンドルのルート基準で書く (例: Excel サンプルの出力先)
- スクリプトが入力フォルダの隣のファイル (例: `Split-Path -Parent $InputFolder` で探す `vendor-master.csv`) をファイル名で参照していれば、バンドル直下 (input の隣) に自動で同梱し警告に出す。マスタ類は入力フォルダの隣に置き、スクリプトからファイル名で参照すると配布しやすい
- `openai:` / `foundry:` のモデルを使うプロファイルは、受け取る人が API キーを設定する必要がある
- `jev-` のモデルを使うプロファイルは、受け取る人の環境で使えるか確認する
- スケジュール設定は引き継がれない。フォルダ以外の入力ソースは `input` フォルダに変換される

実行時の Claude / Copilot の選択:

- `run.cmd [入力] [--input <dir>] [--mode live|mock] [--ai-engine claude|copilot] [--yes] [--no-pause]`。`--yes` か `--no-pause` (または環境変数 `DECISION_NO_PAUSE`) があると最後のキー待ちをしないので、エージェントから呼ぶときに付ける。同梱の参照ファイルを使うパイプラインは、外部フォルダを渡さず `input/` に入れて実行する。LLM / エージェントの後続処理があるときだけ、実行時に Claude Code か GitHub Copilot を選ばせる
- 選べるのは後続処理 (`actionType: "llm"` / `"agent"`) の `engine` だけ。判定 (設問 → ルート) は常にプロファイルの判定エンジン (既定は GitHub Copilot) で行い、Claude は判定エンジンではない
- 承認が必要なステップ (`requireConfirmation` 付きスクリプト、エージェント) は実行前に一覧し、1 回だけ承認する。N ならスキップして承認待ちとして報告する
- 関連 CLI: `pipeline-run` の `--input <dir>` / `--ai-engine claude|copilot` / `--approve <id,...>` / `--approve-all`、`run.cmd` が内部で呼ぶ `portable-run --bundle <dir>`
- 制限: Windows (win-x64) のみ。実行ファイル同梱は大きい

## アプリ改修時の必須ルール (AI チャット編集対応の担保)

Decision Studio の GUI 画面・タブ・編集可能項目・データモデルを追加・変更するときは、必ず同じ変更の中でアプリ内 AI チャットからもその画面や項目を読み取り・編集提案できるように同期してください。アプリ本体の改修にチャット側が追いつかない状態を残してはいけません。

利用者は画面を直接触るより、サイドの AI チャットに頼んでプロファイルやパイプラインを作ることが多いです。新しい機能や設定項目は、AI チャットから作れて初めて使える機能になります。次の 3 点を、機能追加と同じ変更 (同じコミット) で必ず済ませてください。後回しにしたり、別の作業に分けたりしないでください。

- AI チャットとの同期: 下のチェックリストを上から確認し、新しい項目を AI が読めて、提案でき、検証できるようにする。項目を足しただけで終わらせない
- AI チャットでの作成確認: 実際にサイドチャット (Claude Code と GitHub Copilot の両方が望ましい) に「サンプルと同じようなものを作って」と頼み、提案された JSON に新しい項目が正しく入るかを確かめる。入らない、または誤るときは `BuildSystemPrompt` と `get_authoring_guide` を直して再確認する
- マニュアルとガイドの更新: `docs/manual/index.html` (日本語) と `docs/manual/index.en.html` (英語) に、新しい項目の意味と使い方を書き足す。このファイル (AGENTS.md) のスキーマ説明と、画面のヒント文 (`i18n.js`) も合わせて更新する

### 確認とエラー表示

- 削除・消去の確認 (`openConfirmModal` の `destructive: true`) は、題名に対象の名前を書き、キャンセルを選んだ状態で開く。Enter の押し続けで確定させない。送信・保存の確認は今までどおり、進めるボタンを選んで開く。確認・承認そのものは省かない
- 右下の知らせ (`showToast`) は、エラーは閉じるボタン (`#toastClose`、読み上げ名「閉じる」) を押すまで残し、成功だけ自動で消す。ポインターやキーボードが乗っている間は消えるまでの時間を止める。下に固定した帯 (`.rev-desk` など) と重なるときは帯の上に出し、帯のボタンを覆わない (`placeToast`)
- 開けなかった・読み込めなかったときは、その場所に理由と「もう一度試す」を出す。開始画面や「選んでください」に黙って戻さない

### テストの回し方

- 毎回全件は回さない。変更に関連するテストだけを `--filter` で選んで実行する (例: 「使う」の画面なら `dotnet test src/Decision.UiTests --filter "FullyQualifiedName~UseTests"`)
- 全件を回すのは本当に必要なときだけにする。共通の部品やデータモデルのように影響範囲を絞れない変更、リリース前、利用者に頼まれたときなど
- 完了の報告には、どのテストを実行したかを書く

### 配布に含めるライブラリを足す・更新するとき

- ルートの `THIRD-PARTY-NOTICES.txt` に、名前・版・ライセンスの原文を載せる。先頭の一覧の「名前 版」は csproj と揃える (`ThirdPartyNoticesTests` が確かめる)
- `Microsoft.Copilot.SDK` を更新したら、一緒に入る Copilot ランタイムの版とライセンス (`obj/**/copilot-cli/<版>/*/LICENSE.md`)、推移的に入るパッケージの版も直す
- 発行 (`Publish-Desktop.ps1`) は exe の隣に、ポータブル版は `bin/` に、これとアプリ本体の `LICENSE` (AGPL-3.0、`LICENSE.txt` として) を置く
- main に push すると CI がリリース「latest」を公開するので、push の前に済ませる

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
   - 提案ツールのバリデーションとディスク非書き込み、`BuildPrompt` のコンテキスト出力、SSE ストリーム配信のテストを追加し、関連するテストが PASS することを確認すること (範囲は「テストの回し方」のとおり)
   - 新しい項目を含む `propose_*` の提案がバリデーションを通ること、`get_authoring_guide` にその項目の説明があることもテストすること
6. 実機確認とマニュアル
   - サイドチャットで新しい項目を使ったものを作らせ、提案の差分を確認してエディタに反映し、保存と実行まで通ることを確かめること
   - `docs/manual/index.html` と `docs/manual/index.en.html` に説明を追加すること (画面の名前・項目名・使い方・注意点)


