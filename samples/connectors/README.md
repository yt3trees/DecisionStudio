# カスタムコネクタのサンプル

コネクタは、設定フォームを持つ入力や出力の部品です。組み込みの excel / teams / slack のほかに、自分でスクリプトを書いて追加できます。

## local-json

JSON 配列のファイルを読み、要素ごとに 1 レコードにする入力コネクタです。

## 使い方

- `local-json` フォルダを、`pipelines/` と同じ階層の `connectors/` にコピーします (`connectors/local-json/connector.json` になります)
- パイプラインの STEP 1 で「コネクタ」タブを開き、「ローカル JSON ファイル」を選びます
- 「JSON ファイル」にパスを指定します。相対パスは `connectors/` を置いたフォルダが基準です
- Mock モードではファイルを読まず、`connector.json` の `mockRecords` が使われます
- Live モードでは、前処理スクリプトと同じく確認なしで `run.ps1` が実行されます

## ファイルの例

```json
[
  { "id": "1", "title": "起動しない", "body": "アプリが起動しません" },
  { "id": "2", "title": "要望", "body": "CSV で出力したい" }
]
```

## 自分で作るとき

- フォルダ名と `id` を同じにします。使える文字は英小文字、数字、ハイフンです
- `engine` は `powershell` / `pwsh` / `python` のいずれかです
- 設定の `type` は `text` / `multiline` / `number` / `boolean` / `select` / `secret` です
- スクリプトは次の環境変数を読みます
- `CONNECTOR_SETTINGS`: 設定の JSON (シークレットは値に置き換え済み、既定値も反映済み)
- `CONNECTOR_KIND`: `input` または `output`
- `CONNECTOR_DIR`: コネクタのフォルダ
- 入力コネクタは、前処理スクリプトと同じようにオブジェクトを出力します
- 出力コネクタは、後続スクリプトと同じように `$Records` (Python は `Records`) を受け取ります
