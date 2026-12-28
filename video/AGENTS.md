# Decision Studio 紹介動画の作り方

このフォルダ内で素材の読み込み、3D 描画、音声の合成、書き出しまで完結します。Decision Studio 本体の起動、外部 AI への接続、リポジトリのほかのフォルダは不要です。コマンド例は Windows の PowerShell で、このファイルと同じ `video` ディレクトリから実行します。

## すぐに試す

この PC には `.venv` を作成済みです。パイプライン編、Prism と Sapphire は Blender 4.5 LTS と NVIDIA OptiX を使います。初回は Blender のレンダリング後に動画を合成します。前の判定フロー拡大版は `.\render.cmd --flow` で生成できます。

```powershell
.\render.cmd --prism --out output/prism-release
.\render.cmd --prism --uhd --out output/prism-release
```

生成先は `output/` です。同じ名前の生成物は再実行で置き換わります。残しておきたい試作には `--out output/take2` のように別のフォルダを指定します。`video` 直下の完成版 MP4 と元の MP3 は通常の再生成では変わりません。

| コマンド | 内容 | 出力ファイル |
| --- | --- | --- |
| `.\render.cmd --pipeline` | 第2弾「パイプライン編」。経費申請の機械分岐、AI 判定、後続処理とチャット提案 | `Decision-Studio-Pipeline.mp4` |
| `.\render.cmd --pipeline --uhd` | パイプライン編を 3840×2160 で合成 | `Decision-Studio-Pipeline-4K.mp4` |
| `.\render.cmd --pipeline --frame 17.35` | AI を呼ばない 2 経路と AI 判定の比較 | `Decision-Studio-Pipeline-17.35s.png` |
| `.\render.cmd --prism` | Prism。障害報告の振り分けと通知基準の変更をテストする例 | `Decision-Studio-Prism.mp4` |
| `.\render.cmd --prism --uhd` | Prism を 3840×2160 で合成 | `Decision-Studio-Prism-4K.mp4` |
| `.\render.cmd --blender` | Sapphire。Cycles の封筒、ロゴ、業務例のアイコンと実画面を合成 | `Decision-Studio-Sapphire.mp4` |
| `.\render.cmd --blender --uhd` | Sapphire を 3840×2160 で合成 | `Decision-Studio-Sapphire-4K.mp4` |
| `.\render.cmd --flow` | 判定フロー拡大版。全サービス停止の報告から判定値と通知基準の比較、振り分けまでをカメラで追う | `Decision-Studio-Flow.mp4` |
| `.\render.cmd --flow --uhd` | 判定フロー拡大版を 3840×2160 で直接描画 | `Decision-Studio-Flow-4K.mp4` |
| `.\render.cmd --refined` | 改訂版。全サービス停止の報告がどこに振り分けられるかを、判定フロー、テスト、Claude Code で追う | `Decision-Studio-Refined.mp4` |
| `.\render.cmd --refined --uhd` | 改訂版を 3840×2160 で直接描画 | `Decision-Studio-Refined-4K.mp4` |
| `.\render.cmd --film` | 改訂前の紹介動画。100 件の問い合わせの一括振り分け、AI と作るルール、テスト、他の業務での活用と外部連携 | `Decision-Studio-Film.mp4` |
| `.\render.cmd --story` | 旧ストーリー版。100 件を振り分ける例 | `Decision-Studio-Story.mp4` |
| `.\render.cmd --workflow` | 業務活用版。問い合わせの一括判定、ほかの業務例、画面と Claude Code からの実行を紹介 | `Decision-Studio-Workflow.mp4` |
| `.\render.cmd` | キック連動版。しきい値を調整してテストする流れを紹介 | `Decision-Studio-Sync.mp4` |
| `.\render.cmd --original` | 初版。一定の拍に合わせた背景 | `Decision-Studio.mp4` |

どの版でも `--frame 12.5` のように秒数を付けると、その時刻の PNG だけを生成します。指定範囲は 0 秒以上、動画の終了時刻未満です。`--pipeline`、`--prism`、`--flow`、`--blender` は約 51.77 秒、ほかの版は約 47.33 秒です。`render.cmd` は同じフォルダの `.venv\Scripts\python.exe` で `render.py` を実行します。

## 別の PC で準備する

Windows x64、Python 3.10、OpenGL 3.3 以上と 4x MSAA に対応する GPU・ドライバーを使用します。フォントは Windows の游ゴシック、Segoe UI、Consolas などを `studio.py` の `font()` から読み込みます。日本語の文字が出ない場合は游ゴシックの有無を確認してください。

移すものは `*.py`、`render.cmd`、`requirements.txt`、`assets/`、`Reveal Mode.mp3`、このガイドです。`.venv` は移動先で作り直します。初回のパッケージ取得にはネット接続が必要です。FFmpeg は `imageio-ffmpeg` に同梱されています。

```powershell
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements.txt
.\.venv\Scripts\python.exe -m pip check
.\render.cmd --workflow --frame 16.5
```

## 映像を編集する

### 初めて見る人向けの紹介動画 (`promo/`)

Excel の設計書 30 冊に同じ 12 問を聞き、売上計上の設計書 (F-104) の記載漏れを見つけて直します。続いて、判定結果に応じた通知と台帳への記録をパイプラインで設定します。長さは約 3 分 5 秒です。白い紙のカードと実際のアプリの画面を、明るい青の机に並べた 3D の世界で見せます。緑は ○、赤は ×、黄は AI が迷った箇所です。ほかの版と違い、`render.cmd` ではなく `promo/render.py` で書き出します。

主役は「たまった一覧や文書を置いて聞けば、AI が 1 件ずつ答え、人は迷った分から見る」という使い方です。AI は迷わずに間違えることもあるので「迷った分だけ見ればよい」とは言わず、迷わなかった答えの抜き取り確認も見せます。Excel の設計書のレビューは、使い方を見せるための例です。冒頭から修正後まで同じ設計書を追い、ほかの業務は最後に並べます。設計書の操作には「例: Excel の設計書レビュー」の札を付けます。

```powershell
.\.venv\Scripts\python.exe promo\render.py
.\.venv\Scripts\python.exe promo\render.py --uhd
.\.venv\Scripts\python.exe promo\render.py --frames 5.8,12.3
.\.venv\Scripts\python.exe promo\render.py --sheet 0-10 --samples .3
ffmpeg -i output\promo\Decision-Studio-Promo.mp4 -c:v libx264 -preset slow -crf 24 -tune film -pix_fmt yuv420p -colorspace bt709 -color_primaries bt709 -color_trc bt709 -c:a copy -movflags +faststart Decision-Studio-Promo.mp4
```

出力先は `output/promo/` です。100 MB を超えると GitHub に push できないため、必要なら上の最後のコマンドで圧縮し、完成版を `video` の直下に置きます。OpenGL 4.3 に対応する GPU と、PATH の通った FFmpeg が必要です。`--frames` は指定した秒の PNG、`--sheet` はその間を 0.5 秒ごと (`--step` で変更) に並べた 1 枚、`--range 9-12` はその間だけの無音の動画を書きます。`--samples` を下げると、粗い代わりに速く確認できます。

- `film.py` が演出です。時刻は小節で書き、`0.167 + 小節 × 2.2222` 秒に換算します (108 BPM)。カメラの通過点は `TOUR` (冒頭から始め方まで)、各場面の中身は `SCENES` の関数、画面に固定した文字は `words()`、効果音の合図は `score()` にあります
- 各場面は机の上の離れた場所 (`FIT`、`HOME_`〜`START_`) にあり、カメラが移動してつなぎます。場面の移動中も前後の画面が見えるよう、`SCENES` の時間は少し重ねています
- 画面の文字を読む間は、`TOUR` の傾きを小さくし、押す場所の文字が読める大きさまで寄ります。止めて読ませる時間は 3 秒前後を目安にします
- `engine.py` は描画です。1 コマを 64〜128 回に分け、時刻・レンズ・光の位置を少しずつ変えて平均します。影、ボケ、動きのブレはこの平均から出ます。速く動く時間は `weight()` で回数を増やします
- 数える数字は `NOW` (コマの時刻) で決めます。コマの途中の時刻で決めると、数字が二重に写ります。`words()` の `n` はこの時刻なので、ループの変数に使いません
- `scene(秒)` は時刻だけで絵が決まるので、どのコマからでも並列に描けます
- 見出しは `bake.py` の `TYPE`、画面の下の説明は `CAPTIONS` (始まりと終わりの小節つき)、カードの面は同じファイルの `bake_cards` です。冒頭の 30 枚と修正前後のカードは `specs.books()` と `specs.second()` から作ります。直したら `python promo/bake.py` で `type/` と `cards/` を作り直します (Playwright と Noto Sans JP、Bahnschrift、Segoe UI を使用)。左の見出しは、画面の板に重ならないよう 1 行 8 文字以内にします
- 画面の下の説明は 1 秒に 5 文字前後までにし、見出しと同じことを繰り返しません。`scene()` が `veil` の 3 つ目で画面の下 (高さ 890 付近から下) を机の色にぼかし、説明の場所を空けます。押す場所や読ませる文字は、高さ 840 より上に来るよう `TOUR` で合わせます
- `sound.py` が BGM (`Launch Theme.mp3`) と効果音を合成します。原曲の 69〜76 小節を省き、最後の和音を 81 小節目のロゴに合わせます。長さと小節の換算は `timing.py` で共有します。効果音の高さはニ長調です。全体は一定の倍率で -16 LUFS にそろえます。音だけの調整なら、`cues.json` がある状態で `sound.py` だけを実行できます
- `shots/` は実際のアプリの画面 (ライト表示) です。`boxes.json` は押す場所やマスの位置で、`film.py` が読みます。撮り直したら、座標を直接書いている `ask_list`、`ask_look`、`ask_save`、`ask_again` も確かめます
- 画面に出る架空の設計書 30 冊、12 の観点、答えは `specs.py` にあります。答えは設計書の文と対応しています (○ 313、× 38、？ 9)。特定の製品名と実在の会社名は使いません
- 撮り直しは `promo/capture.py --app <Decision.Web.exe> --data <作業フォルダ>` です。場面は `capture_scenes.py` にあり、`--only` で群 (`home` / `list` / `send` / `sheet` / `find` / `excel` / `again` / `pipeline`) を選びます。撮影専用の作業フォルダに `profiles` / `pipelines` / `samples` をコピーして渡します。撮影時にこの中の履歴や設計書を作り直します。外部の AI は呼ばず、`specs.py` の答えを画面に流すか、この PC の中の代わりの判定 API に答えさせます。`--port` と作業フォルダを変えれば同時に撮れます
- 位置は群ごとに `boxes-<ポート>.json` に出ます。全部を撮り終えたら、中身を 1 つの `boxes.json` にまとめます。パイプラインの撮影 (`--only pipeline`) には `again` で作った作業フォルダを使います。この部分の座標は `pipe-boxes.json` に自動で保存します。Teams と Excel は承認後に実行する例で、撮影時には実行しません

| 小節 | 見せる内容 | 確認用の秒 |
| --- | --- | --- |
| 0〜6 | F-104 から 30 冊に引いて、1 冊 12 問の答えを見せる | 1、6、12 |
| 6〜8 | 最初の設計書の「再実行」に × が付く | 15.4、16.8 |
| 8〜13 | ロゴと、設計書の用意・質問・回答の確認の 3 段階 | 20.5、28.3 |
| 13〜23 | 設計書 30 冊を置き、12 の観点を貼り付ける | 33.2、43.9、49.2 |
| 23〜33 | 表の上で送り先と送る列を確認し、360 か所に答えが付く | 57.2、60.5、64.5、70.8 |
| 33〜41.5 | × の理由を確かめ、迷った分を人が見て、迷わなかった分は抜き取りで確かめる | 79.5、88、91 |
| 41.5〜44 | Excel に保存 | 97 |
| 44〜49 | 次からは、新しい 2 冊と直した 3 冊だけ | 104.6、107.5 |
| 49〜57 | F-104 の「再実行」の修正前と修正後を見比べる | 112.4、121 |
| 57〜62 | 設計書のチェック後の連絡について AI に相談し、判定フローを開く | 130、136 |
| 62〜69.5 | フォルダと判定ルールを選び、記載漏れの通知と全件の記録を設定する | 139、145、149、153 |
| 69.5〜73 | 完成したパイプラインと承認の説明 | 156、160 |
| 73〜81 | ほかの使いみちと始め方 | 168、176 |
| 81〜83 | 製品名 | 183 |

件数と答えは説明用で、AI の精度を示すものではありません。動画の中にもそう表示しています。`index.html`、`film.css`、`film.js`、`voices.js`、`near.json` は前の版 (暗い画面、HTML で描画) のもので、いまの書き出しには使いません。

### 第2弾「パイプライン編」 (`--pipeline`)

```powershell
.\render.cmd --pipeline --out output/pipeline-release
.\render.cmd --pipeline --uhd --out output/pipeline-release
.\render.cmd --pipeline --frame 34.8 --out output/pipeline-check
```

カットと効果音は `pipeline_film.py` にあります。拍は `flow.seconds(beat)` で `0.095 + beat × 0.5535` 秒に換算します。Prism と同じく、ロゴの組み立ては 519 フレーム目、製品名の表示は 578 フレーム目からで、タイトルは 16 拍をまたぎます。40 拍目から全体図を 2 小節（266 フレーム）延長し、仕分けを 26.67 秒から 54 拍目までに収めています。表の確認時刻は延長後の動画の秒数です。

| 拍 | 見せる内容 | 確認用の `--frame`（秒） |
| --- | --- | --- |
| 0〜16 | 3 枚の申請カードを中央で見せ、490〜540 フレーム目で左へ送りロゴを組み立てる | 3.8、7.0、8.94 |
| 16〜40 | ロゴの退場後、STEP 1・2 と検算結果に寄る。紫の AI 判定ノードから左下のカードを引き出し、リスク確率 68% と要確認基準 60% を比較 | 10.6333、11.3、13.8、17.35、20.15 |
| 40〜約48 | 4 ステップ全体を固定し、3 経路に光を流す | 24.4 |
| 約48〜54 | 100 件を仕分け。AI スキップ 56 件（38・18）、AI 判定 44 件（24・14・6） | 28.3、29.45 |
| 54〜69.6 | 背景の結果表を消し、REQ-004 の REVIEW 行と LLM の `reviewComment` を拡大。実行前承認、Excel と CSV 出力へ移る | 30.7、32.9、34.8、36.45、38.05 |
| 69.6〜78.75 | 実チャット画面の「差分を見て反映」を押し、4 列を組み立てて約 2 秒間表示 | 39.8、41.05、42.5 |
| 78.75〜終了 | CLI と MCP の一括実行例。端末と軌道リングが消え、中央でロゴが最終和音に合わせて光る | 45.9、47.5、48.83、49.42 |

提案ボタンの押下と効果音は `APPLY`（71.85 拍）、各列の着地と上昇和音は `LAND`（72.7、73.35、74、74.65 拍）を共用します。74.97 拍で全体図への切り替えが完了し、78.75 拍まで約 2.09 秒間保持します。

透過素材は `output/atelier/letter/` と `output/prism-plates/` の `logo`、`routes`、`resolve` を共有します。Blender とフォントの設定は Prism と共通です。`FLIGHTS` の着地フレームを描画、件数、クリック音で共用し、`TYPING` でコメントと打鍵音を合わせます。`soundtrack.tracks(flow)` の BGM は全編固定ゲインです。48 kHz ステレオの合成時に各チャンネル 2,484,800 サンプルと有限値を検証します。2930 フレーム目の `GLINT_FRAME` はロゴ上部だけを光らせます。

実行例は Mock です。100 件の内訳、`expenses` という保存名、チャットの会話、コメントと出力ファイルは説明用です。実際の AI 呼び出しやスクリプト実行はありません。通常のレンダリングには撮影済みの `assets/pipeline-canvas.png`、`assets/pipeline-results.png`、`assets/chat-pipeline.png` を使います。

画面を撮り直す場合だけ、リポジトリ全体と Playwright を導入した Python、Microsoft Edge が必要です。`video` で `python output/capture-pipeline.py` を実行すると、ローカルの `src/Decision.Web/wwwroot` の描画関数で 3 枚を上書きします。通信はローカル素材の応答に限定し、日本語、ダークモード、4 倍で撮影します。`multi-branch-triage-sample.pipeline.json` の経費 3 分岐を映像用に横 4 列に並べ、結果表の「AI なし・直接処理」を「AI スキップ」と表示します。配置を変えたら `COLUMNS`、`fork()`、`results()` の切り出し座標も確認してください。`chat()` の押下位置は撮影時に出力される `button centre` を使います。

### Prism (`--prism`)

Blender とフォントの設定は Sapphire と共通です。`blender/letter.blend` と `blender/logo.blend` を読み、`prism_cycles.py` がメモリ上で赤い封筒、障害報告の動き、ガラスの照明を調整します。`prism_routes.py` は `blender/routes.blend` から振り分け先ごとの緑・黄・赤の封筒を各 160 フレームと、振り分け前の青い封筒を 1 枚描きます。色が切り替わっても反射がつながるよう、向きと照明の動きは 3 色で共通です。元のプロジェクトには保存しません。冒頭の青い封筒は Sapphire の `output/atelier/letter/` の先頭 150 フレームを使います。それ以外の透過 PNG は `output/prism-plates/`（約 11 GB）に置きます。両解像度で共有し、不足したフレームや素材の更新分だけを再生成します。

問い合わせは利用例の一つです。冒頭の `brand_reveal()` では赤い封筒を一定の大きさで左へ送り、`LOGO_IN` から青いロゴを右から入れて組み立てます。`TITLE_IN` からは製品名と「AIの判断基準を、つくって試せる。」のコピーを表示します。赤い面を全画面に拡大したり、封筒がアプリに入る動きで例と製品紹介をつなげたりしません。Claude Code の場面も `envelope=None` で呼び出し、入力と判定結果を見せます。

`prism_resolve.py` は 2796〜2916 フレームで、判定結果の横にあるロゴを一体のまま傾けて正面に戻す素材を作ります。`prism.py` の `ending()` で端末をその場でフェードさせ、ロゴ全体を見せたまま中央に移します。最後のフレームはそのまま保持します。動きを変更したら 7〜11 秒と 45〜51 秒を前後の場面も含めて確認します。

Prism のロゴは `prism_cycles.py` の `sapphire_logo()` でガラスの透過率と青い下地を調整し、48 サンプルで描画します。左上まで青の階調を残すため、下地の対角方向の値（−0.62〜0.68）をグラデーション全体に割り当てています。色を変更したら `--prism --frame 10.6333`（タイトル）と `--prism --frame 49.4167`（エンディング）で確認できます。

カットと音は `prism.py` で編集します。拍を秒に換算する式は `0.095 + 拍数 × 0.5535` です。画面の例と単体テストは Mock です。実際の通知や AI への問い合わせは行いません。

| 拍 | 内容 |
| --- | --- |
| 0–16 | 中央の封筒が赤に変わる瞬間に周囲の 99 通の動きを遅くし、障害報告を開く |
| 16–40 | ロゴと判定フロー。TC-04 の 98% と通知基準 75% を比較し、即時通知の経路を示す |
| 40–50 | 100 件を 42・34・24 件に振り分け、中央の黄色い封筒を追う |
| 50–58 | 管理者権限の変更（TC-03）の判定値 67% を固定し、通知基準を 75% から 65% に下げる |
| 58–69.6 | TC-03 の行を拡大し、4 件中 1 件の不合格を表示。基準を 75% に戻して再テストし全件合格 |
| 69.6–78.75 | AI チャットでルールとテストを提案。反映後に実画面のフローを左から順に組み立てる |
| 78.75–終了 | Claude Code から同じルールで判定し、ロゴで締めくくる |

判定フローは `GRAPH` の 28〜30 拍で 98% と 75% を比較し、32 拍目で通知先に着きます。`flow.product()` が光の位置を `studio.py` のシェーダーに渡し、カードと文字に反射を加えます。1 枚の確認には `.\render.cmd --prism --frame 18.1 --out output/prism` を使えます。

100 通の位置と着地時刻は `FLIGHTS` で管理します。`sorting()` が 3 本の曲線に沿って封筒を移動させ、`sorting_type()` がレンズ処理後に件数を描きます。最後の封筒は 3 列とも 44 拍目（24.45 秒）で着地します。`mix_audio()` の着地音も同じ時刻を使います。

通知基準は `threshold_motion()`、下げるときの効果音は `slider_beat()`、戻すときの時刻は `RESET_START` と `RESET_END` で設定します。`test_evidence()` は `assets/tests-65.png`、`assets/tests-75.png` の見出しと TC-03 の行を切り出します。テスト画面を更新したら 33.7 秒と 37.8 秒の切り出しを確認します。チャット後の `build_flow()` は `assets/outage-flow.png` と `flow.NODES` を使い、`LAND` で各列の表示と着地音を合わせます。

最後のロゴは原曲の和音が立ち上がる 44.402 秒（`soundtrack.FINAL_ATTACK_FRAME`）に合わせます。Prism では延長分の 266 フレームを加えた 2930 フレーム目（0 始まり、48.833 秒）でロゴの上部だけを光らせます。エンディングでは全画面のフラッシュと背景の拍連動を止めています。タイトルとその下のコピーは `optics.render()` の `overlay` でレンズ処理後に一度だけ描画します。BGM のゲインは効果音の有無にかかわらず一定です。

`GRAPH` や `AGENT` でカメラの速度を変える場合は、効果音を `cue_beat()` で動画の拍に換算します。冒頭の減速は `orbit_clock()` で周囲の封筒だけに適用します。

### Sapphire (`--blender`)

`blender/` の 4 ファイルを別の PC にもコピーします。Blender の探索順は環境変数 `BLENDER_EXE`、`output/blender-tools/blender-4.5.18-windows-x64/blender.exe`、PATH です。テキスト描画には `studio.py` が参照する Noto Sans JP の Black、Bold、Medium の OTF が必要です。

| シーン | 内容 | 透過素材の一辺 | フレーム数 |
| --- | --- | ---: | ---: |
| `letter.blend` | 開封、質問、障害報告 | 1536 px | 539 |
| `logo.blend` | タイトル、Claude Code 連携、エンディング | 1080 px | 870 |
| `routes.blend` | 自動返信、要確認、即時通知の封筒 | 720 px | 480 |
| `tools.blend` | 議事録とコードレビュー | 840 px | 400 |

Blender で対象のシーンを編集して保存すると、次回の `--blender` 実行時に `cinema.prepare()` が更新されたシーンと足りない連番を再描画します。フレーム範囲は 0 始まりです。`output/atelier/` に約 1.9 GB の中間 PNG が生成されます。これらは再生成できます。必要な 1 枚だけ確認する例は次の通りです。

```powershell
& .\output\blender-tools\blender-4.5.18-windows-x64\blender.exe -b --factory-startup --python-exit-code 1 -P atelier.py -- letter --from-project --test --frames 444
```

`atelier.py` には各シーンの構築手順もあります。`--project-only` は新規作成専用です。合成は `cinema.py`、画面とタイミングは `flow.py`、`refined.py`、音は `soundtrack.py` で編集します。実画面と文字は出力解像度で合成し、判定フロー全体を約 4.9 秒表示します。

### 判定フロー拡大版 (`--flow`)

`flow.py` では全体図の表示に 2 小節（266 フレーム）を追加し、全長を約 51.77 秒にしています。`.\render.cmd --flow --frame 14.7` で判定値と通知基準の比較を確認できます。

- 11.16〜17.35 秒は `assets/outage-flow.png` の TC-04 に説明用のパネルを重ねます。全サービス停止の報告から、引き継ぎの必要性 98% と通知基準 75% の比較、担当者への即時通知までを追い、最後に元の実画面へ戻ります。数値は Mock の例です。
- 素材を差し替える際は `NODES` の中心位置と幅・高さ（画像の幅を 1800 に換算）、`face()` の表示内容と切り出し倍率を合わせます。`TRAVEL` はロゴ開始からの拍数で、光の移動と効果音が同じ時刻を参照します。
- 17.35〜22.24 秒は全体図を固定し、`overview()` で経路を順に光らせます。`HOLD_FRAMES` が延長分です。`soundtrack.py` の `extend_overview()` は曲の同じ長さの区間を繰り返し、キック直前でクロスフェードします。
- 22.24 秒から一括振り分け、27.78 秒からチャット、32.20 秒からテスト、36.63 秒から他の活用例です。`EDITS` で元の開始拍と新しい開始拍を対応づけ、封筒の着地と効果音も合わせます。39.95 秒から改訂版と同じ Claude Code とロゴの場面に戻ります。

### 改訂版 (`--refined`)

`refined.py` の `CUTS` がシーンの開始拍を決めます。各シーンの `b` は開始からの拍数です。時刻は `0.095 + (開始拍 + b) × 0.5535` 秒で求められます。

- 0〜8.95 秒は `inbox()` で封筒を開き、営業時間の質問と障害報告を順に表示します。
- 8.95〜13.38 秒は `product()` でロゴと判定フローを表示します。`assets/outage-flow.png` は問い合わせ振り分けの日本語サンプルで TC-04 を選んだときのフローです。実画面の描画処理に Mock 結果を渡し、4 倍の解像度で撮影しました。画像を差し替える場合は光の通り道も確認してください。
- 13.38〜21.13 秒は `sorting()` で 100 通を 42・34・24 通に振り分けます。`transit()` の着地時刻を件数表示と効果音で共有しています。100 通は説明用のデータで、4 件のテストとは別です。
- 21.13〜31.10 秒は `chat()` と `tests()` です。チャットの提案例に続いて、4 件の Mock テストのうち TC-04 の結果を拡大表示します。
- 31.10 秒以降は `other_uses()` と `agent()` です。議事録とコードレビューの例から、Claude Code の呼び出し例とロゴにつなぎます。実際の通知や外部 AI への問い合わせは発生しません。

### 改訂前の紹介動画 (`--film`)

`--film` のシーンは `film.py` の `camera()` で切り替えます。照明やピント、モーションブラーは `optics.py` で調整します。別の PC では Windows の Fonts フォルダに NotoSansJP-Black.otf、NotoSansJP-Bold.otf、NotoSansJP-Medium.otf が必要です。

- 0〜13.4 秒は営業時間の質問とサービス停止の報告を見せ、実画面の判定フローに寄ります。
- 13.4〜21.1 秒は `inbox.py` の説明用データ 100 件を 3 列に振り分け、それぞれの具体例を見せます。`film.py` の `mail_delay()` が各封筒の動きと着地音を同期します。
- 21.1〜26.7 秒は AI がルールとテストを提案します。`assets/chat-routing.png` はアプリのチャット画面に会話例を表示した 4 倍解像度の素材です。
- 26.7〜31.1 秒は `assets/tests-75.png` に収めたサンプルの Mock テスト 4 件です。31.1〜35.5 秒は議事録とコードレビューでの活用例です。
- 35.5 秒以降は Claude Code からの呼び出し例とロゴです。レンダリング中に外部サービスへの問い合わせや通知は行いません。

### 旧版の構成

`render.py` の `render(t)` がシーンを選びます。各シーンの `t` は曲の先頭からの秒数、`b` はそのシーン内の拍数です。`WORKFLOW` は `--workflow` のときだけ有効です。共通関数の変更はほかの版にも反映されます。

| およその秒数 | 関数 | 業務活用版の内容 |
| --- | --- | --- |
| 0–4.5 | `opener` | ロゴとメッセージ |
| 4.5–8.9 | `screen` | 実画面と判定フローの拡大 |
| 8.9–13.4 | `incoming` | 問い合わせの例 |
| 13.4–17.8 | `questions` | AI が担当チームや緊急度を判定 |
| 17.8–22.2 | `gate` | 引き継ぎの必要性 67% を「要確認」に振り分け |
| 22.2–26.7 | `slider` | 通知対象を広げる AI の提案例。75% から 65% に変更 |
| 26.7–31.1 | `batch` | 同じ基準で複数件を振り分け。従来版は `compare` |
| 31.1–35.5 | `examples` | 障害報告、コードレビュー、コマンド実行。従来版は `testing` |
| 35.5–42.2 | `access` | 画面から直接実行、Claude Code から MCP 経由で実行。従来版は `integration` |
| 42.2–47.3 | `closer` | ロゴと余韻 |

- 見出しは `banner()`、文言は各シーンの `text()`、3D の位置・回転・縮尺は `T()` で調整します。`studio.py` に描画処理、色、フォント、シェーダーがあります。
- `assets/ja.png` は判定画面、`change.png` はしきい値変更時、`results.png` はテスト結果です。撮影時の表示領域は 1680×945、倍率は 2 倍、PNG は 3360×1890 です。`shot()` は指定した切り出し座標を 2 倍にします。UI の配置が変わったときは `screen`、`compare`、`testing` の切り出し範囲も合わせます。
- 判定値は問い合わせ振り分けの Mock サンプルです。AI の提案、一括判定、外部連携の図は説明用の例です。実際の通知や返信は行いません。

## BGM と書き出し

`--pipeline` では `pipeline_film.mix_audio()`、`--prism` では `prism.mix_audio()`、`--blender`、`--flow`、改訂版、`--film` では `soundtrack.build()` がステレオ効果音を合成し、`Reveal Mode.mp3` とミックスします。ほかの版は同曲のみです。`assets/kick-track.json` にはキックの時刻と強さが 74 組あります。通常はそのまま使います。再検出する場合は次を実行します。既存の JSON が更新されます。

```powershell
.\.venv\Scripts\python.exe kicks.py
```

`studio.py` の `response()` が光の立ち上がりと減衰、背景シェーダーの `wash` が明るさを制御します。曲を差し替える場合は `kicks.py` の参照キック（現曲は 4.520 秒）、`studio.py` の `begin()` の拍間隔、`render.py` のカット位置、フェード、フレーム数、曲名を一緒に見直します。

既定の解像度は 1920×1080 です。`--uhd` を付けると 3840×2160 で描画し、ファイル名に `-4K` が付きます。どちらも 60 fps、H.264 と AAC ステレオです。`--pipeline`、`--prism`、`--flow`、`--blender` は 3106 フレーム、ほかの版は 2840 フレームです。書き出し後は字幕の見切れ、実画面の拡大位置、音と背景の同期、最後の余韻を確認します。`.venv/`、`output/`（撮影用の `capture-pipeline.py` を除く）、`__pycache__/` はこのフォルダの Git 管理対象から外しています。
