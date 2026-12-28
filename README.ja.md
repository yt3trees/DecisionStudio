# Decision Studio

[English](README.md) | 日本語　·　[Windows 版をダウンロード](https://github.com/yt3trees/DecisionStudio/releases)　·　[使い方](docs/workflows.ja.md)

Decision Studio は、一覧や文書を AI でチェックし、決めたルールに沿って振り分けるアプリです。手元の PC で動き、判定に使うデータは選んだ AI に送られます。

## まずは質問する

1. ホームに Excel、CSV、PDF などをドロップするか、文章を貼り付けます。
2. 知りたいことを 1 行に 1 つずつ書き、「質問する」を押します。
3. 送り先の AI、送る列、件数を確認して開始します。質問ごとに列が増え、回答を表で見比べられます。

![ホームで経費申請の CSV を選び、確認したいことを 1 行ずつ入力したところ](docs/images/start-ja.png)

同じチェックを繰り返すなら、「毎回使う」で質問と振り分け方を保存できます。

## 判定の仕組み

**パイプライン**は、入力を読み込んでから結果を書き出すまでの手順です。途中の判定に使う設問とルールを**プロファイル**にまとめます。同じプロファイルを複数のパイプラインで使えます。

![経費精算の流れ。前処理で金額を照合し、AI の回答と照合結果をプロファイルのルールで判定して、申請を振り分けます。](docs/images/overview-ja.svg)

| プロファイルで判定基準を調整 | パイプラインで処理の流れを編集 |
|---|---|
| [![設問としきい値、判定結果](docs/images/screenshot-ja.png)](docs/images/screenshot-ja.png) | [![入力から条件分岐、後続処理までのフロー](docs/images/pipeline-branches-ja.png)](docs/images/pipeline-branches-ja.png) |

## インストールと使い方

Windows x64 では [Releases](https://github.com/yt3trees/DecisionStudio/releases) から ZIP をダウンロードし、展開して `DecisionStudio.exe` を起動します。画面の操作に迷ったら F1 でマニュアルを開けます。

- [AI の接続設定・ソースからの起動・更新](docs/setup.ja.md)
- [質問の保存・判定のテスト・結果の確認](docs/workflows.ja.md)
- [CLI・PowerShell・MCP からの実行](docs/automation.ja.md)

[MIT ライセンス](LICENSE) · [同梱ライブラリのライセンス](THIRD-PARTY-NOTICES.txt)
