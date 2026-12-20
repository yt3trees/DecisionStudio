# AI 後続処理のサンプルデータ

- `workspace/`: `pipelines/Sample/ai/agent-blocked-report-sample.pipeline.json` のエージェントが作業するフォルダ。
  - `policy/ops-safety-policy.md`: エージェントが読む架空の運用ポリシー
  - `out/`: エージェントが書いた報告書 (実行すると作られる。Git の管理外)
  - `.decision-agent/`: 実行ごとに作られるフォルダ。エージェントに渡した `records.json` が残る (Git の管理外)
