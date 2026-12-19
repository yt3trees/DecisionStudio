# Decision Studio 紹介動画の作り方

このフォルダ内で素材の読み込み、3D 描画、音声の合成、書き出しまで完結します。Decision Studio 本体の起動、外部 AI への接続、リポジトリのほかのフォルダは不要です。コマンド例は Windows の PowerShell で、このファイルと同じ `video` ディレクトリから実行します。

## すぐに試す

この PC には `.venv` を作成済みです。最新版の Sapphire は Blender 4.5 LTS と NVIDIA OptiX を使います。初回は 4 シーンのレンダリング後に動画を合成します。前の判定フロー拡大版は `.\render.cmd --flow` で生成できます。

```powershell
.\render.cmd --blender --out output/sapphire
.\render.cmd --blender --uhd --out output/sapphire
```

生成先は `output/` です。同じ名前の生成物は再実行で置き換わります。残しておきたい試作には `--out output/take2` のように別のフォルダを指定します。`video` 直下の完成版 MP4 と元の MP3 は通常の再生成では変わりません。

| コマンド | 内容 | 出力ファイル |
| --- | --- | --- |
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

どの版でも `--frame 25.3` のように秒数を付けると、その時刻の PNG だけを生成します。指定範囲は 0 秒以上、動画の終了時刻未満です。`--flow` と `--blender` は約 51.77 秒、ほかの版は約 47.33 秒です。`render.cmd` は同じフォルダの `.venv\Scripts\python.exe` で `render.py` を実行します。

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

`--blender`、`--flow`、改訂版、`--film` では `soundtrack.py` がステレオ効果音を合成し、`Reveal Mode.mp3` とミックスします。ほかの版は同曲のみです。`assets/kick-track.json` にはキックの時刻と強さが 74 組あります。通常はそのまま使います。再検出する場合は次を実行します。既存の JSON が更新されます。

```powershell
.\.venv\Scripts\python.exe kicks.py
```

`studio.py` の `response()` が光の立ち上がりと減衰、背景シェーダーの `wash` が明るさを制御します。曲を差し替える場合は `kicks.py` の参照キック（現曲は 4.520 秒）、`studio.py` の `begin()` の拍間隔、`render.py` のカット位置、フェード、フレーム数、曲名を一緒に見直します。

既定の解像度は 1920×1080 です。`--uhd` を付けると 3840×2160 で描画し、ファイル名に `-4K` が付きます。どちらも 60 fps、H.264 と AAC ステレオです。`--flow` と `--blender` は 3106 フレーム、ほかの版は 2840 フレームです。書き出し後は字幕の見切れ、実画面の拡大位置、音と背景の同期、最後の余韻を確認します。`.venv/`、`output/`、`__pycache__/` はこのフォルダの Git 管理対象から外しています。
