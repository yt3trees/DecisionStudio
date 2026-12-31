# Decision Studio

[English](README.md) | 日本語　·　[ダウンロード (Windows / macOS)](https://github.com/yt3trees/DecisionStudio/releases)　·　[使い方](docs/workflows.ja.md)

Decision Studio は、表や文書を AI でチェックし、あらかじめ決めたルールに沿って振り分けるアプリです。たとえば経費精算では、領収書との金額照合と AI による申請理由のチェックを組み合わせ、申請を「承認」「要確認」「差し戻し」に分けられます。

![経費精算の流れ。前処理で金額を照合し、AI の回答と照合結果をプロファイルのルールで判定して、申請を振り分けます。](docs/images/overview-ja.svg)

入力から出力までの手順を**パイプライン**、判定に使う設問とルールをまとめたものを**プロファイル**と呼びます。プロファイルは単体でテストでき、複数のパイプラインで使い回せます。

## まずは質問する

アプリは手元の PC で動きます。判定に使うデータは、選んだ AI に送られます。

1. ホームに Excel、CSV、PDF などをドロップするか、文章を貼り付けます。
2. 知りたいことを 1 行に 1 つずつ書き、「質問する」を押します。
3. 送り先の AI、送る列、件数を確認して開始します。質問ごとに列が増え、回答を表で見比べられます。

![ホームで経費申請の CSV を選び、確認したいことを 1 行ずつ入力したところ](docs/images/start-ja.png)

同じチェックを繰り返すなら、「毎回使う」で質問と振り分け方を保存できます。

## 判定基準と処理の流れを編集する

| プロファイルで判定基準を調整 | パイプラインで処理の流れを編集 |
|---|---|
| [![設問としきい値、判定結果](docs/images/profile-inquiry-ja.png)](docs/images/profile-inquiry-ja.png) | [![入力から条件分岐、後続処理までのフロー](docs/images/pipeline-expenses-ja.png)](docs/images/pipeline-expenses-ja.png) |

## インストールと使い方

Windows x64 では [Releases](https://github.com/yt3trees/DecisionStudio/releases) から ZIP をダウンロードし、展開して `DecisionStudio.exe` を起動します。Mac (macOS 14 以降) では、同じページの DMG を開いてアプリケーションフォルダに入れます。初回の開き方は [起動と設定](docs/setup.ja.md#mac-版を起動する) を参照してください。画面の操作に迷ったら F1 でマニュアルを開けます。

- [AI の接続設定・ソースからの起動・更新](docs/setup.ja.md)
- [質問の保存・判定のテスト・結果の確認](docs/workflows.ja.md)
- [CLI・PowerShell・MCP からの実行](docs/automation.ja.md)

[GNU Affero General Public License v3.0 以降 (AGPL-3.0-or-later)](LICENSE) · [同梱ライブラリのライセンス](THIRD-PARTY-NOTICES.txt)
