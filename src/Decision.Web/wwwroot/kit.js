/* Decision Studio — result views modelled on UI Stacks (uistacks.dev).
   #4 confidence band (Task confidence), #13 repeat runs (Attempt compare), #10 scorecard + confusion matrix
   (Eval scorecard), #2 saved vs draft grid (Eval grid / Eval compare), #5 run estimate (Cost estimate),
   #6 streamed run + route board (Streaming table / Agent board), #11 threshold histogram (Histogram range),
   #1 review labeler (Dataset labeler).
   Those UI Stacks components are Pro; their code is not public, so these are rebuilt from the public previews and
   the MIT motion guide. No UI Stacks source is copied. Loaded after app.js and pipeline.js. */
(function () {
  'use strict';

  /* ---------- strings ---------- */
  Object.assign(I18N.en, {
    'kit.zone.low': 'Below warn',
    'kit.zone.mid': 'Warn band',
    'kit.zone.high': 'At or above threshold',
    'kit.conf.word': '{q}: {zone} → <b>{route}</b>',
    'kit.conf.up': 'Rose from run #{seq}: {from} → {to}',
    'kit.conf.down': 'Fell from run #{seq}: {from} → {to}',
    'kit.conf.same': 'Same band as run #{seq} ({from} → {to})',
    'kit.repeat.button': 'Repeat and compare',
    'kit.repeat.times': '{n} times',
    'kit.repeat.mockNote': 'Mock answers are the same every time. Switch to Live to see how much results vary.',
    'kit.repeat.liveNote': 'Calls Live {n} times with the current input.',
    'kit.repeat.title': '{q} · {mode} × {n}',
    'kit.repeat.sub': 'Same input, {n} runs. Pick one to show it in the result.',
    'kit.repeat.agree': 'Routes agree ({n}/{total})',
    'kit.repeat.split': 'Routes split ({parts})',
    'kit.repeat.spread': 'Spread ±{d}',
    'kit.repeat.addTest': 'Add this input as a test',
    'kit.repeat.stop': 'Stop',
    'kit.repeat.running': 'Running {i} of {n}…',
    'kit.repeat.failed': 'Failed',
    'kit.repeat.picked': 'Showing run {n} in the result',
    'source.repeat': 'Repeat run',
    'kit.score.title': 'Pass rate',
    'kit.score.vsPrev': 'vs previous run {p}',
    'kit.score.noPrev': 'Run again to compare with this run',
    'kit.score.counts': 'PASS {p} · WARN {w} · FAIL {f}{e}',
    'kit.score.errors': ' · ERROR {n}',
    'kit.score.baseline': 'Previous',
    'kit.score.failing': 'Failing cases · Select to see what to adjust',
    'kit.score.none': 'Every case passes.',
    'kit.cm.title': 'Expected × actual route',
    'kit.cm.expected': 'Expected ↓',
    'kit.cm.actual': 'Actual →',
    'kit.cm.error': 'Error',
    'kit.cm.cell': '{n} case(s): expected {e}, got {a}',
    'kit.cm.hint': 'Off-diagonal cells are wrong routes. Click one to open its first case.',
    'kit.cal.title': 'Automation vs accuracy',
    'kit.cal.sub': 'Automate only the cases the model is most sure of (by first-pass decision confidence) and send the rest to review or a stronger model.',
    'kit.cal.at80': 'Top 80% automated: {a} correct',
    'kit.cal.overall': 'all cases: {a}',
    'kit.cal.target': 'Target {t}',
    'kit.cal.row': 'automate when confidence ≥ {c} → {cov} of cases',
    'kit.cal.none': 'not reachable',
    'kit.cal.apply': 'Escalate below this',
    'kit.cal.applyTitle': 'Set STEP 4 so that answers below {c} are re-asked with the escalation model',
    'kit.cal.few': 'Only {n} cases with a confidence: add at least 10 labelled cases before trusting a cutoff.',
    'kit.cal.mock': 'Mock answers are synthetic. Measure in Live, and measure again whenever the model changes.',
    'kit.cal.axisX': 'share automated',
    'kit.cal.axisY': 'accuracy',
    'kit.insights.jump': 'View analysis',
    'kit.grid.button': 'Compare with saved',
    'kit.grid.title': 'Saved vs draft',
    'kit.grid.titlePrev': 'Previous run vs this run',
    'kit.grid.sub': '{n} cases · {mode} · same test suite on both',
    'kit.grid.saved': 'Saved',
    'kit.grid.savedSub': 'Baseline',
    'kit.grid.draft': 'Draft',
    'kit.grid.draftSub': 'Unsaved edits',
    'kit.grid.prev': 'Previous run',
    'kit.grid.this': 'This run',
    'kit.grid.all': 'All',
    'kit.grid.reg': 'Regressions',
    'kit.grid.fixed': 'Fixed',
    'kit.grid.fails': 'Failing',
    'kit.grid.case': 'Case',
    'kit.grid.passRate': 'Pass rate',
    'kit.grid.mean': 'Mean p',
    'kit.grid.passOf': '{p} pass of {n} · mean {m}',
    'kit.grid.noDiff': 'No unsaved edits, so both columns use the same profile. Edit the profile to see what changes.',
    'kit.grid.detail': 'Expected {e} · {a}: {ra} ({pa}) · {b}: {rb} ({pb})',
    'kit.grid.liveConfirm': 'This runs the test suite twice in Live ({n} calls). Continue?',
    'kit.grid.close': 'Close',
    'kit.grid.rerun': 'Run again',
    'kit.grid.none': 'No rows match this filter.',
    'kit.grid.pts': '{d} pts',
    'kit.est.title': '{n} records with {profile}',
    'kit.est.sub': '{pipe} · {mode}',
    'kit.est.records': 'Records',
    'kit.est.tokens': 'Input tokens',
    'kit.est.calls': 'Live calls',
    'kit.est.callsMock': 'Calls',
    'kit.est.time': 'Time',
    'kit.est.basisHist': 'Time uses the median of the last {k} {mode} runs of this profile ({ms} ms each). Tokens are estimated from character counts.',
    'kit.est.basisNone': 'No {mode} history for this profile yet, so time assumes {ms} ms per record. Tokens are estimated from character counts.',
    'kit.est.liveChip': 'Live · uses Copilot quota',
    'kit.est.mockChip': 'Mock · no calls',
    'kit.est.run': 'Run ~{time}',
    'kit.est.cancel': 'Cancel',
    'kit.est.dialog': 'Before this run',
    'kit.est.loading': 'Reading the input…',
    'kit.view.table': 'Table',
    'kit.view.board': 'Board',
    'kit.view.aria': 'Result view',
    'kit.run.progress': '{done} / {total}',
    'kit.pre.running': 'Preprocessing… {s} elapsed (limit {limit})',
    'kit.pre.noOutput': 'No script output yet. Lines the script prints (Write-Host, print) show up here as it runs.',
    'kit.step.preprocess.start': '▶ Preprocess script started',
    'kit.step.preprocess.done': '✔ Preprocess finished: {n} record(s) · {s}',
    'kit.step.preprocess.failed': '✖ Preprocess failed · {s}',
    'kit.step.decision.start': '▶ Decision started: {n} record(s)',
    'kit.step.post.start': '▶ Post-actions started ({n})',
    'kit.step.gate.start': '▶ Reading input (preprocess script) before the estimate',
    'kit.step.in.engine': 'script engine: {v}',
    'kit.step.in.input': 'input: {v}',
    'kit.step.in.scriptFile': 'script file: {v}',
    'kit.step.in.scriptChars': 'inline script: {n} chars',
    'kit.step.in.inline': 'attached files: {n}',
    'kit.step.in.modeTimeout': 'mode: {mode} · time limit: {limit}',
    'kit.step.out.fields': 'output fields ({n}): {v}',
    'kit.step.out.filtered': 'filtered out: {f} · skipped: {s}',
    'kit.step.out.error': 'error: {v}',
    'kit.run.streaming': 'Running',
    'kit.lane.queued': 'Queued',
    'kit.lane.working': 'Working',
    'kit.lane.error': 'Error',
    'kit.lane.more': '+{n} more',
    'kit.lane.empty': 'Nothing here',
    'kit.lane.label': 'Review {n}',
    'kit.card.judging': 'Judging…',
    'kit.hist.title': '{q} distribution',
    'kit.hist.sub': '{n} records · drag the warn and threshold handles',
    'kit.hist.changed': '<b>{n}</b> record(s) change route',
    'kit.hist.same': 'Same routes as this run',
    'kit.hist.apply': 'Apply to profile',
    'kit.hist.reset': 'Reset',
    'kit.hist.applied': 'Threshold {th} / warn {w} set on the profile (unsaved).',
    'kit.hist.min': 'Warn boundary',
    'kit.hist.max': 'Threshold',
    'kit.hist.valuetext': '{v}: {n} records at or above',
    'kit.hist.img': '{n} records between 0 and 1. Warn {w}, threshold {th}.',
    'kit.lab.open': 'Label {route}',
    'kit.lab.title': 'Review {route}',
    'kit.lab.hint': 'Keys 1, 2 and 3. Z undoes.',
    'kit.lab.good': 'Right',
    'kit.lab.bad': 'Wrong',
    'kit.lab.skip': 'Skip',
    'kit.lab.undo': 'Undo',
    'kit.lab.pick': 'Correct route?',
    'kit.lab.item': 'Item {i} of {n}',
    'kit.lab.input': 'Input',
    'kit.lab.status': '{i} of {n} labelled',
    'kit.lab.done': 'All {n} labelled',
    'kit.lab.counts': '{g} right · {b} wrong · {s} skipped',
    'kit.lab.add': 'Add {n} as tests',
    'kit.lab.again': 'Label again',
    'kit.lab.empty': 'No records to review.',
    'kit.lab.addedOpen': '{n} test case(s) added to {profile} (unsaved).',
    'kit.lab.addedSaved': '{n} test case(s) saved to {profile}.',
    'kit.lab.addFailed': 'Could not add tests: {msg}'
  });
  Object.assign(I18N.ja, {
    'kit.zone.low': 'warn 未満',
    'kit.zone.mid': 'warn 帯',
    'kit.zone.high': 'threshold 以上',
    'kit.conf.word': '{q}: {zone} → <b>{route}</b>',
    'kit.conf.up': '#{seq} から上がりました: {from} → {to}',
    'kit.conf.down': '#{seq} から下がりました: {from} → {to}',
    'kit.conf.same': '#{seq} と同じ帯です ({from} → {to})',
    'kit.repeat.button': '繰り返して比較',
    'kit.repeat.times': '{n} 回',
    'kit.repeat.mockNote': 'Mock は毎回同じ答えを返します。結果のぶれを見るには Live に切り替えてください。',
    'kit.repeat.liveNote': 'いまの入力で Live を {n} 回呼び出します。',
    'kit.repeat.title': '{q} · {mode} × {n} 回',
    'kit.repeat.sub': '同じ入力で {n} 回実行しました。選ぶと結果欄に表示します。',
    'kit.repeat.agree': 'ルートが一致 ({n}/{total})',
    'kit.repeat.split': 'ルートが割れた ({parts})',
    'kit.repeat.spread': 'ばらつき ±{d}',
    'kit.repeat.addTest': 'この入力をテストに追加',
    'kit.repeat.stop': '中止',
    'kit.repeat.running': '{n} 回中 {i} 回目を実行中…',
    'kit.repeat.failed': '失敗',
    'kit.repeat.picked': '{n} 回目の結果を表示しています',
    'source.repeat': '繰り返し実行',
    'kit.score.title': '合格率',
    'kit.score.vsPrev': '前回 {p} との比較',
    'kit.score.noPrev': 'もう一度実行すると前回と比べられます',
    'kit.score.counts': 'PASS {p} · WARN {w} · FAIL {f}{e}',
    'kit.score.errors': ' · ERROR {n}',
    'kit.score.baseline': '前回',
    'kit.score.failing': '失敗したケース · 選択して見直し箇所を表示',
    'kit.score.none': 'すべてのケースが通っています。',
    'kit.cm.title': '期待ルート × 実際のルート',
    'kit.cm.expected': '期待 ↓',
    'kit.cm.actual': '実際 →',
    'kit.cm.error': 'エラー',
    'kit.cm.cell': '{n} 件: 期待 {e} → 実際 {a}',
    'kit.cm.hint': '対角線の外が取り違えです。押すとその最初のケースを開きます。',
    'kit.cal.title': '自動化率と正答率',
    'kit.cal.sub': 'モデルの確信度 (1 回目の判定確信度) が高いケースだけを自動処理し、残りを人の確認や上位モデルに回した場合の正答率です。',
    'kit.cal.at80': '上位 80% を自動処理: 正答率 {a}',
    'kit.cal.overall': '全件: {a}',
    'kit.cal.target': '目標 {t}',
    'kit.cal.row': '確信度 ≥ {c} なら自動処理 → 全体の {cov}',
    'kit.cal.none': '達成できない',
    'kit.cal.apply': 'これ未満を回送',
    'kit.cal.applyTitle': '確信度が {c} 未満の回答を回送先モデルで判定し直すよう STEP 4 を設定します',
    'kit.cal.few': '確信度のあるケースが {n} 件だけです。しきい値を決めるには、ラベル付きケースを 10 件以上にしてください。',
    'kit.cal.mock': 'Mock の回答は擬似値です。Live で測り、モデルを変えたら測り直してください。',
    'kit.cal.axisX': '自動化率',
    'kit.cal.axisY': '正答率',
    'kit.insights.jump': '分析を見る',
    'kit.grid.button': '保存版と比較',
    'kit.grid.title': '保存版と編集中の比較',
    'kit.grid.titlePrev': '前回の実行と今回の比較',
    'kit.grid.sub': '{n} ケース · {mode} · 両方とも同じテストで実行',
    'kit.grid.saved': '保存済み',
    'kit.grid.savedSub': '基準',
    'kit.grid.draft': '編集中',
    'kit.grid.draftSub': '未保存の変更',
    'kit.grid.prev': '前回の実行',
    'kit.grid.this': '今回の実行',
    'kit.grid.all': 'すべて',
    'kit.grid.reg': '悪化',
    'kit.grid.fixed': '改善',
    'kit.grid.fails': '失敗',
    'kit.grid.case': 'ケース',
    'kit.grid.passRate': '合格率',
    'kit.grid.mean': '平均 p',
    'kit.grid.passOf': '{n} 件中 {p} 件合格 · 平均 {m}',
    'kit.grid.noDiff': '未保存の変更がないため、両方の列が同じプロファイルです。プロファイルを編集すると差が表示されます。',
    'kit.grid.detail': '期待 {e} · {a}: {ra} ({pa}) · {b}: {rb} ({pb})',
    'kit.grid.liveConfirm': 'Live でテストを 2 回実行します ({n} 回の呼び出し)。続けますか？',
    'kit.grid.close': '閉じる',
    'kit.grid.rerun': '再実行',
    'kit.grid.none': 'この条件に合う行はありません。',
    'kit.grid.pts': '{d} pt',
    'kit.est.title': '「{profile}」で {n} 件を判定',
    'kit.est.sub': '{pipe} · {mode}',
    'kit.est.records': '件数',
    'kit.est.tokens': '入力トークン',
    'kit.est.calls': 'Live 呼び出し',
    'kit.est.callsMock': '呼び出し',
    'kit.est.time': '所要時間',
    'kit.est.basisHist': '時間はこのプロファイルの直近 {k} 件の {mode} 実行の中央値 ({ms} ms/件) から計算しています。トークンは文字数からの目安です。',
    'kit.est.basisNone': 'このプロファイルの {mode} 実行履歴がまだないため、時間は 1 件 {ms} ms として計算しています。トークンは文字数からの目安です。',
    'kit.est.liveChip': 'Live · Copilot の利用枠を消費',
    'kit.est.mockChip': 'Mock · 外部呼び出しなし',
    'kit.est.run': '実行 (約 {time})',
    'kit.est.cancel': 'キャンセル',
    'kit.est.dialog': '実行前の見積もり',
    'kit.est.loading': '入力を読み込んでいます…',
    'kit.view.table': '表',
    'kit.view.board': 'ボード',
    'kit.view.aria': '結果の表示',
    'kit.run.progress': '{done} / {total}',
    'kit.pre.running': '前処理を実行中 · 経過 {s} / 上限 {limit}',
    'kit.pre.noOutput': 'スクリプトの出力はまだありません。Write-Host や print で出した行が、実行中にここへ表示されます。',
    'kit.step.preprocess.start': '▶ 前処理スクリプトを開始しました',
    'kit.step.preprocess.done': '✔ 前処理が完了しました: {n} 件 · {s}',
    'kit.step.preprocess.failed': '✖ 前処理が失敗しました · {s}',
    'kit.step.decision.start': '▶ 判定を開始しました: {n} 件',
    'kit.step.post.start': '▶ 後続処理を開始しました ({n} 件)',
    'kit.step.gate.start': '▶ 見積もりのため入力(前処理スクリプト)の読み込みを開始しました',
    'kit.step.in.engine': 'スクリプトエンジン: {v}',
    'kit.step.in.input': '入力: {v}',
    'kit.step.in.scriptFile': 'スクリプトファイル: {v}',
    'kit.step.in.scriptChars': 'インラインスクリプト: {n} 文字',
    'kit.step.in.inline': '添付ファイル: {n} 件',
    'kit.step.in.modeTimeout': 'モード: {mode} · 制限時間: {limit}',
    'kit.step.out.fields': '出力項目 ({n}): {v}',
    'kit.step.out.filtered': '除外: {f} 件 · スキップ: {s} 件',
    'kit.step.out.error': 'エラー: {v}',
    'kit.run.streaming': '実行中',
    'kit.lane.queued': '待機',
    'kit.lane.working': '判定中',
    'kit.lane.error': 'エラー',
    'kit.lane.more': 'ほか {n} 件',
    'kit.lane.empty': 'まだありません',
    'kit.lane.label': '{n} 件を確認',
    'kit.card.judging': '判定中…',
    'kit.hist.title': '{q} の分布',
    'kit.hist.sub': '{n} 件 · warn と threshold のつまみを動かせます',
    'kit.hist.changed': '<b>{n}</b> 件のルートが変わります',
    'kit.hist.same': '今回の実行と同じルートです',
    'kit.hist.apply': 'プロファイルに反映',
    'kit.hist.reset': '元に戻す',
    'kit.hist.applied': 'threshold {th} / warn {w} をプロファイルに反映しました (未保存)。',
    'kit.hist.min': 'warn 境界',
    'kit.hist.max': 'threshold',
    'kit.hist.valuetext': '{v}: これ以上が {n} 件',
    'kit.hist.img': '0〜1 に {n} 件。warn {w}、threshold {th}。',
    'kit.lab.open': '「{route}」を確認',
    'kit.lab.title': '「{route}」の確認',
    'kit.lab.hint': 'キー 1・2・3。Z で取り消し。',
    'kit.lab.good': '正しい',
    'kit.lab.bad': '誤り',
    'kit.lab.skip': 'スキップ',
    'kit.lab.undo': '取り消し',
    'kit.lab.pick': '正しいルートは？',
    'kit.lab.item': '{n} 件中 {i} 件目',
    'kit.lab.input': '入力',
    'kit.lab.status': '{n} 件中 {i} 件をラベル付け',
    'kit.lab.done': '{n} 件すべて確認しました',
    'kit.lab.counts': '正しい {g} · 誤り {b} · スキップ {s}',
    'kit.lab.add': '{n} 件をテストに追加',
    'kit.lab.again': 'もう一度',
    'kit.lab.empty': '確認する結果がありません。',
    'kit.lab.addedOpen': '{profile} に {n} 件のテストケースを追加しました (未保存)。',
    'kit.lab.addedSaved': '{profile} のテストに {n} 件を保存しました。',
    'kit.lab.addFailed': 'テストを追加できませんでした: {msg}'
  });
  if (typeof HISTORY_SOURCE_LABEL_KEYS === 'object') HISTORY_SOURCE_LABEL_KEYS.repeat = 'source.repeat';

  /* ---------- shared helpers ---------- */
  const TONES = new Set(['danger', 'warn', 'success', 'info', 'purple']);
  const tone = c => (TONES.has(c) ? c : 'info');
  const reduced = () => matchMedia('(prefers-reduced-motion: reduce)').matches;
  const clamp = (v, lo, hi) => Math.min(hi, Math.max(lo, v));
  const fmtP = v => (v == null || !Number.isFinite(Number(v)) ? '-' : Number(v).toFixed(2));
  const pct = v => `${Math.round(v * 100)}%`;
  const springEasing = () => getComputedStyle(document.documentElement).getPropertyValue('--kit-spring').trim() || 'ease-out';
  const SPRING_MS = 425;
  const $ = id => document.getElementById(id);

  function fmtDuration(ms) {
    if (!Number.isFinite(ms)) return '-';
    if (ms < 1000) return `${Math.round(ms)} ms`;
    const s = ms / 1000;
    if (s < 60) return `${s < 10 ? s.toFixed(1) : Math.round(s)}s`;
    const m = Math.floor(s / 60);
    return `${m}m ${String(Math.round(s % 60)).padStart(2, '0')}s`;
  }
  function fmtCompact(n) {
    if (n >= 1e6) return `${(n / 1e6).toFixed(1)}M`;
    if (n >= 1e4) return `${Math.round(n / 1e3)}K`;
    if (n >= 1e3) return `${(n / 1e3).toFixed(1)}K`;
    return String(Math.round(n));
  }

  /* A number that counts from what it last showed to the new value, in place (after the MIT Rolling number:
     about 0.6 s on cubic-bezier(0.22, 1, 0.36, 1)). */
  const rollState = new WeakMap();
  function roll(el, to, format = v => String(Math.round(v))) {
    if (!el) return;
    const prev = rollState.get(el);
    const from = prev ? prev.current : 0;
    if (prev?.raf) cancelAnimationFrame(prev.raf);
    const st = { current: from, raf: 0 };
    rollState.set(el, st);
    el.setAttribute('aria-label', format(to));
    if (reduced() || from === to) { st.current = to; el.textContent = format(to); return; }
    const ease = x => { // cubic-bezier(0.22,1,0.36,1) approximated by easeOutQuint-like curve
      return 1 - Math.pow(1 - x, 4);
    };
    const t0 = performance.now();
    const step = now => {
      const x = Math.min(1, (now - t0) / 600);
      st.current = from + (to - from) * ease(x);
      el.textContent = format(x >= 1 ? to : st.current);
      if (x < 1) st.raf = requestAnimationFrame(step);
    };
    st.raf = requestAnimationFrame(step);
  }
  function rollAll(root) {
    root.querySelectorAll('[data-roll]').forEach(el => {
      const to = Number(el.dataset.roll);
      const kind = el.dataset.rollFmt;
      const f = kind === 'pct' ? v => pct(v) : kind === 'p2' ? v => fmtP(v) : kind === 'compact' ? v => `~${fmtCompact(v)}` : kind === 'dur' ? v => `~${fmtDuration(v)}` : v => String(Math.round(v));
      roll(el, to, f);
    });
  }

  /* Segmented control with a sliding thumb. */
  function segHtml(id, items, value, aria) {
    return `<div class="kit-seg" id="${id}" role="radiogroup" aria-label="${esc(aria)}">
      <span class="kit-seg-thumb" aria-hidden="true"></span>
      ${items.map(it => `<button type="button" role="radio" aria-checked="${it.value === value}" tabindex="${it.value === value ? 0 : -1}" data-value="${esc(it.value)}">${esc(it.label)}${it.count != null ? `<span>${it.count}</span>` : ''}</button>`).join('')}
    </div>`;
  }
  function wireSeg(root, onPick) {
    if (!root) return;
    const place = () => {
      const on = root.querySelector('[aria-checked="true"]');
      const thumb = root.querySelector('.kit-seg-thumb');
      if (on && thumb) { thumb.style.left = `${on.offsetLeft}px`; thumb.style.width = `${on.offsetWidth}px`; }
    };
    const buttons = [...root.querySelectorAll('button')];
    buttons.forEach((b, i) => {
      b.addEventListener('click', () => onPick(b.dataset.value));
      b.addEventListener('keydown', e => {
        let j = null;
        if (e.key === 'ArrowRight' || e.key === 'ArrowDown') j = (i + 1) % buttons.length;
        if (e.key === 'ArrowLeft' || e.key === 'ArrowUp') j = (i - 1 + buttons.length) % buttons.length;
        if (e.key === 'Home') j = 0;
        if (e.key === 'End') j = buttons.length - 1;
        if (j == null) return;
        e.preventDefault();
        onPick(buttons[j].dataset.value);
        requestAnimationFrame(() => root.ownerDocument.querySelector(`#${root.id} [data-value="${CSS.escape(buttons[j].dataset.value)}"]`)?.focus());
      });
    });
    const thumb = root.querySelector('.kit-seg-thumb');
    if (thumb) { thumb.style.transition = 'none'; place(); requestAnimationFrame(() => { thumb.style.transition = ''; }); }
    return place;
  }

  function primaryQuestion(profile) {
    const name = profile?.primaryQuestion;
    return (profile?.questions || []).find(q => q.name === name) || null;
  }
  function routeOf(routes, id) { return (routes || []).find(r => r.id === id) || null; }
  function labelOf(routes, id) { return routeOf(routes, id)?.label || id || '-'; }
  function conditionUses(cond, key) {
    if (!cond) return false;
    if (cond[key]) return true;
    return [...(cond.all || []), ...(cond.any || [])].some(c => conditionUses(c, key));
  }
  function reviewRoute(routes) {
    return (routes || []).find(r => conditionUses(r.condition, 'useProfileWarnThreshold')) || null;
  }

  /* ======================================================================
     #4 Confidence band — Task confidence: three steps lit up to the band the run landed in, the word, and why.
     ====================================================================== */
  let lastConfExec = null;
  function zoneOf(p, warn, th) { return p >= th ? 2 : p >= warn ? 1 : 0; }

  function renderConfidence(exec) {
    const host = $('resultGauge');
    if (!host || !exec || exec.errorKind || exec.primaryProbability == null) return false;
    const q = primaryQuestion(state.doc?.profile);
    if (q && q.kind !== 'boolean') return false;
    const p = clamp(Number(exec.primaryProbability), 0, 1);
    const th = clamp(Number(exec.threshold ?? state.doc?.profile?.threshold ?? 0.75), 0, 1);
    const warn = clamp(Number(exec.warnThreshold ?? th - (state.doc?.profile?.warnBand ?? 0.15)), 0, th);
    const zone = zoneOf(p, warn, th);
    const stamp = state.playRunStamps?.get(exec);
    const prev = stamp?.prev;
    const prevZone = prev?.primaryProbability != null ? zoneOf(prev.primaryProbability, warn, th) : null;
    const widths = [warn, th - warn, 1 - th].map(w => Math.max(w, 0.0001));
    const zones = [t('kit.zone.low'), t('kit.zone.mid'), t('kit.zone.high')];
    const ranges = [`0–${fmtP(warn)}`, `${fmtP(warn)}–${fmtP(th)}`, `${fmtP(th)}–1`];
    const animate = exec !== lastConfExec && !reduced();
    lastConfExec = exec;
    let why = '';
    if (prev && prevZone != null) {
      const key = zone > prevZone ? 'kit.conf.up' : zone < prevZone ? 'kit.conf.down' : 'kit.conf.same';
      why = t(key, { seq: prev.seq, from: fmtP(prev.primaryProbability), to: fmtP(p) });
    }
    host.innerHTML = `
      <div class="kit-conf" data-tone="${tone(exec.routeColor)}" role="meter" aria-valuemin="0" aria-valuemax="1" aria-valuenow="${p}"
        aria-valuetext="${esc(`${exec.primaryQuestion || ''} ${fmtP(p)} · ${zones[zone]} · ${exec.routeLabel || exec.route}`)}">
        <div class="kit-conf-head">
          <span class="kit-conf-word" title="${esc(`${exec.primaryQuestion || q?.name || ''}: ${zones[zone]} → ${exec.routeLabel || exec.route}`)}">${t('kit.conf.word', { q: esc(exec.primaryQuestion || q?.name || ''), zone: esc(zones[zone]), route: esc(exec.routeLabel || exec.route) })}</span>
          <span class="kit-conf-value kit-num" data-roll="${p}" data-roll-fmt="p2">${fmtP(p)}</span>
        </div>
        <div class="kit-conf-steps">
          ${widths.map((w, i) => {
            const lost = prevZone != null && i <= prevZone && i > zone;
            return `<div class="kit-conf-step${lost ? ' is-lost' : ''}" style="flex-grow:${w}"><i style="${animate ? '' : `transform:scaleX(${i <= zone ? 1 : 0});transition:none`}" data-on="${i <= zone ? 1 : 0}" data-i="${i}"></i></div>`;
          }).join('')}
          <span class="kit-conf-needle" style="left:${animate ? 0 : p * 100}%" data-left="${p * 100}"></span>
        </div>
        <div class="kit-conf-labels">
          ${widths.map((w, i) => `<span class="${i === zone ? 'is-on' : ''}" style="flex-grow:${w};flex-basis:0">${esc(zones[i])}<small>${ranges[i]}</small></span>`).join('')}
        </div>
        ${why ? `<p class="kit-conf-why">${esc(why)}</p>` : ''}
      </div>`;
    const root = host.firstElementChild;
    if (animate) {
      requestAnimationFrame(() => requestAnimationFrame(() => {
        root.querySelectorAll('.kit-conf-step > i').forEach(i => {
          i.style.transitionDelay = `${Number(i.dataset.i) * 90}ms`;
          i.style.transform = `scaleX(${i.dataset.on})`;
        });
        const needle = root.querySelector('.kit-conf-needle');
        needle.style.left = `${needle.dataset.left}%`;
      }));
      rollAll(root);
    } else {
      root.querySelectorAll('[data-roll]').forEach(el => { el.textContent = fmtP(p); });
    }
    return true;
  }

  /* ======================================================================
     #13 Repeat runs — Attempt compare: the same input N times side by side; pick one and the rest fold away.
     ====================================================================== */
  const rep = { running: false, abort: null, runs: [], n: 3, picked: -1, input: '', mode: 'mock' };

  // The menu next to the run button. While it repeats, Stop takes its place above the button.
  function mountRepeatControls() {
    const split = $('runSplit');
    if (!split || $('kitRepeatMenu')) return;
    const menu = document.createElement('details');
    menu.id = 'kitRepeatMenu';
    menu.className = 'split-menu';
    split.append(menu);
    const stop = document.createElement('button');
    stop.id = 'kitRepeatStop';
    stop.type = 'button';
    stop.className = 'btn btn-danger hidden';
    stop.addEventListener('click', () => rep.abort?.abort());
    split.before(stop);
    const panel = document.createElement('section');
    panel.id = 'kitAttempts';
    panel.className = 'kit-attempts hidden';
    panel.setAttribute('aria-live', 'polite');
    $('resultSummary')?.insertAdjacentElement('afterend', panel);
    renderRepeatControls();
  }

  function renderRepeatControls() {
    const menu = $('kitRepeatMenu');
    if (!menu) return;
    const live = state.mode === 'live';
    const stop = $('kitRepeatStop');
    const label = esc(t('kit.repeat.button'));
    stop.textContent = t('kit.repeat.stop');
    stop.classList.toggle('hidden', !rep.running);
    menu.classList.toggle('hidden', rep.running);
    menu.innerHTML = `
      <summary class="btn btn-primary split-toggle" title="${label}" aria-label="${label}">
        <svg viewBox="0 0 20 20" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M5.5 8l4.5 4.5L14.5 8"></path></svg>
      </summary>
      <div class="split-pop run-repeat-pop" role="group" aria-label="${label}">
        <div class="split-pop-head">${label}</div>
        ${[3, 5].map(n => `<button class="split-item" type="button" data-repeat="${n}" ${live && state.doc ? '' : 'disabled'}>
          <span class="split-item-text"><span class="split-item-title">${esc(t('kit.repeat.times', { n }))}</span>${live ? `<span class="split-item-desc">${esc(t('kit.repeat.liveNote', { n }))}</span>` : ''}</span>
        </button>`).join('')}
        ${live ? '' : `<p>${esc(t('kit.repeat.mockNote'))}</p>`}
      </div>`;
    menu.querySelectorAll('[data-repeat]').forEach(b => b.addEventListener('click', () => {
      rep.n = Number(b.dataset.repeat);
      menu.open = false;
      runRepeat();
      if (rep.running) stop.focus({ preventScroll: true });
    }));
  }

  async function runRepeat() {
    if (rep.running || !state.doc || state.mode !== 'live') return;
    const doc = state.doc;
    const contextKind = $('playContextKind').value;
    const contextText = $('playContextText').value;
    rep.running = true;
    rep.abort = new AbortController();
    rep.runs = Array.from({ length: rep.n }, () => ({ status: 'waiting' }));
    rep.picked = -1;
    rep.input = contextText;
    rep.mode = state.mode;
    renderRepeatControls();
    renderAttempts();
    try {
      for (let i = 0; i < rep.runs.length; i++) {
        rep.runs[i] = { status: 'running' };
        renderAttempts();
        try {
          const exec = await api('/api/execute-draft', {
            method: 'POST',
            signal: rep.abort.signal,
            body: JSON.stringify({
              profileKey: doc.profileKey,
              profile: doc.profile,
              contextKind,
              contextText,
              mode: state.mode,
              thresholdOverride: Number(doc.profile.threshold ?? 0.75),
              source: 'repeat',
              sourceName: `${i + 1}/${rep.runs.length}`
            })
          });
          rep.runs[i] = { status: exec.errorKind ? 'failed' : 'done', exec };
        } catch (e) {
          if (e.name === 'AbortError') { rep.runs = rep.runs.slice(0, i); break; }
          rep.runs[i] = { status: 'failed', error: e.message };
        }
        renderAttempts();
      }
    } finally {
      const stopFocused = document.activeElement === $('kitRepeatStop');
      rep.running = false;
      rep.abort = null;
      renderRepeatControls();
      if (stopFocused) $('playRunBtn').focus({ preventScroll: true });
      renderAttempts();
      if (typeof scheduleHistoryReload === 'function') scheduleHistoryReload();
    }
  }

  function renderAttempts() {
    const panel = $('kitAttempts');
    if (!panel) return;
    if (!rep.runs.length) { panel.classList.add('hidden'); panel.innerHTML = ''; return; }
    panel.classList.remove('hidden');
    const done = rep.runs.filter(r => r.status === 'done');
    const first = done[0]?.exec;
    const qName = first?.primaryQuestion || state.doc?.profile?.primaryQuestion || '';
    const th = first?.threshold ?? state.doc?.profile?.threshold ?? 0.75;
    const warn = first?.warnThreshold ?? th - (state.doc?.profile?.warnBand ?? 0.15);
    const probs = done.map(r => r.exec.primaryProbability).filter(v => v != null);
    const lo = probs.length ? Math.min(...probs) : null;
    const hi = probs.length ? Math.max(...probs) : null;
    const counts = {};
    done.forEach(r => { const k = r.exec.routeLabel || r.exec.route; counts[k] = (counts[k] || 0) + 1; });
    const parts = Object.entries(counts).sort((a, b) => b[1] - a[1]);
    const split = parts.length > 1;
    const finished = !rep.running;
    let verdict = '';
    if (done.length >= 2) {
      verdict = split
        ? `<span class="kit-chip" data-tone="warn">${esc(t('kit.repeat.split', { parts: parts.map(([k, v]) => `${k} ${v}`).join(' : ') }))}</span>`
        : `<span class="kit-chip" data-tone="success">${esc(t('kit.repeat.agree', { n: done.length, total: rep.runs.length }))}</span>`;
    }
    const runningIdx = rep.runs.findIndex(r => r.status === 'running');
    panel.innerHTML = `
      <div class="kit-attempts-head">
        <div>
          <h3>${esc(t('kit.repeat.title', { q: qName, mode: rep.mode === 'live' ? 'Live' : 'Mock', n: rep.runs.length }))}</h3>
          <div class="kit-attempts-sub">${esc(rep.running && runningIdx >= 0 ? t('kit.repeat.running', { i: runningIdx + 1, n: rep.runs.length }) : t('kit.repeat.sub', { n: rep.runs.length }))}</div>
        </div>
        ${verdict}
      </div>
      <div class="kit-strip" aria-hidden="true">
        <div class="kit-strip-axis"></div>
        ${lo != null && hi > lo ? `<div class="kit-strip-spread" style="left:${lo * 100}%;width:${(hi - lo) * 100}%"></div>` : ''}
        <div class="kit-strip-mark" style="left:${warn * 100}%"><span>${fmtP(warn)}</span></div>
        <div class="kit-strip-mark" style="left:${th * 100}%"><span>${fmtP(th)}</span></div>
        ${done.map(r => r.exec.primaryProbability == null ? '' : `<span class="kit-strip-dot" data-tone="${tone(r.exec.routeColor)}" style="left:${r.exec.primaryProbability * 100}%"></span>`).join('')}
      </div>
      <div class="kit-attempt-grid" role="list">
        ${rep.runs.map((r, i) => attemptCard(r, i)).join('')}
      </div>
      ${finished && done.length ? `<div class="kit-attempts-foot">
        <span>${lo != null ? esc(t('kit.repeat.spread', { d: ((hi - lo) / 2).toFixed(2) })) : ''}${rep.picked >= 0 ? ` · ${esc(t('kit.repeat.picked', { n: rep.picked + 1 }))}` : ''}</span>
        ${split ? `<button type="button" class="kit-pill-btn" id="kitRepeatAdd">${esc(t('kit.repeat.addTest'))}</button>` : ''}
      </div>` : ''}`;
    panel.querySelectorAll('.kit-attempt[data-i]').forEach(b => b.addEventListener('click', () => pickAttempt(Number(b.dataset.i))));
    $('kitRepeatAdd')?.addEventListener('click', () => { if (typeof addPlaygroundAsTestCase === 'function') addPlaygroundAsTestCase(); });
  }

  function attemptCard(r, i) {
    if (r.status === 'waiting' || r.status === 'running') {
      return `<div class="kit-attempt is-waiting" role="listitem" aria-busy="${r.status === 'running'}">
        <span class="kit-attempt-n">#${i + 1}</span>
        <span class="kit-shimmer" style="width:70%;${r.status === 'waiting' ? 'animation:none' : ''}"></span>
        <span class="kit-shimmer" style="width:50%;${r.status === 'waiting' ? 'animation:none' : ''}"></span>
      </div>`;
    }
    if (r.status === 'failed') {
      return `<div class="kit-attempt is-waiting kit-enter" role="listitem"><span class="kit-attempt-n">#${i + 1}</span>
        <span class="kit-chip" data-tone="danger">${esc(t('kit.repeat.failed'))}</span>
        <span class="kit-attempt-ms" title="${esc(r.error || r.exec?.errorMessage || '')}">${esc(r.exec?.errorKind || '')}</span></div>`;
    }
    const e = r.exec;
    const cls = rep.picked === i ? ' is-picked' : rep.picked >= 0 ? ' is-folded' : '';
    return `<button type="button" class="kit-attempt kit-enter${cls}" role="listitem" data-i="${i}" ${rep.running ? 'disabled' : ''}
        aria-label="#${i + 1} ${esc(e.routeLabel || e.route)} ${fmtP(e.primaryProbability)}">
      <span class="kit-attempt-n">#${i + 1} · ${esc(e.model || 'default')}</span>
      <span class="kit-attempt-p">${fmtP(e.primaryProbability)}</span>
      <span class="kit-chip" data-tone="${tone(e.routeColor)}"><span class="kit-dot"></span>${esc(e.routeLabel || e.route)}</span>
      <span class="kit-attempt-ms">${e.latencyMs} ms</span>
    </button>`;
  }

  function pickAttempt(i) {
    const r = rep.runs[i];
    if (!r?.exec || rep.running) return;
    rep.picked = i;
    if ($('playContextText').value === rep.input) {
      state.selectedCaseIndex = -1;
      state.lastExecution = r.exec;
      if (typeof renderQuickTestButtons === 'function') renderQuickTestButtons();
      if (typeof renderFlowDiagram === 'function') renderFlowDiagram();
      if (typeof renderExecutionSummary === 'function') renderExecutionSummary();
    }
    renderAttempts();
  }

  /* ======================================================================
     #10 Scorecard + confusion matrix — Eval scorecard
     ====================================================================== */
  /* app.js re-scores the current suite result in place when the gate moves, so the previous run is kept as a
     copy taken when it first arrived, not as a reference. */
  const suiteTrack = { key: '', seen: null, seenSnap: null, prev: null };
  const snap = s => (s ? JSON.parse(JSON.stringify(s)) : null);

  function trackSuite() {
    const key = state.doc?.profileKey || '';
    const cur = state.lastSuiteResult;
    if (key !== suiteTrack.key) { Object.assign(suiteTrack, { key, seen: cur, seenSnap: snap(cur), prev: null }); return; }
    if (cur && cur !== suiteTrack.seen) {
      if (suiteTrack.seenSnap) suiteTrack.prev = suiteTrack.seenSnap;
      suiteTrack.seen = cur;
      suiteTrack.seenSnap = snap(cur);
    }
  }

  function suiteStats(s) {
    const n = s?.cases?.length || 0;
    const ok = (s?.passed || 0) + (s?.warned || 0);
    const probs = (s?.cases || []).map(c => c.execution?.primaryProbability).filter(v => v != null);
    return { n, ok, rate: n ? ok / n : 0, mean: probs.length ? probs.reduce((a, b) => a + b, 0) / probs.length : null };
  }

  function mountTestsInsights() {
    const card = document.querySelector('#tab-tests .panel-card');
    if (!card || $('kitTestsInsights')) return;
    const head = card.querySelector('.panel-head');
    const grid = document.createElement('div');
    grid.id = 'kitEvalGrid';
    const ins = document.createElement('div');
    ins.id = 'kitTestsInsights';
    ins.className = 'kit-tests-insights';
    head.insertAdjacentElement('afterend', grid);
    // The case list comes first; the analysis follows it and is reached with the button.
    card.querySelector('.table-wrap').insertAdjacentElement('afterend', ins);
    const btn = document.createElement('button');
    btn.id = 'kitGridBtn';
    btn.type = 'button';
    btn.className = 'btn btn-default btn-sm';
    btn.addEventListener('click', openEvalGrid);
    const jump = document.createElement('button');
    jump.id = 'kitInsightsBtn';
    jump.type = 'button';
    jump.className = 'btn btn-default btn-sm hidden';
    jump.addEventListener('click', () => {
      ins.scrollIntoView({ block: 'start', behavior: reduced() ? 'auto' : 'smooth' });
      $('kitScoreTitle')?.focus({ preventScroll: true });
    });
    head.querySelector('.panel-head-actions')?.prepend(btn, jump);
  }

  let lastInsightsSuite = null;
  function renderTestsInsights() {
    mountTestsInsights();
    const host = $('kitTestsInsights');
    const btn = $('kitGridBtn');
    if (btn) btn.textContent = t('kit.grid.button');
    const jump = $('kitInsightsBtn');
    if (jump) jump.textContent = t('kit.insights.jump');
    if (!host) return;
    trackSuite();
    const s = state.lastSuiteResult;
    const cases = state.doc?.testSuite?.cases || [];
    const hasInsights = !!(s?.cases?.length && state.doc);
    jump?.classList.toggle('hidden', !hasInsights);
    if (!hasInsights) { host.innerHTML = ''; return; }
    const routes = state.doc.profile.routes || [];
    const st = suiteStats(s);
    const prev = suiteTrack.prev && suiteTrack.prev.cases?.length ? suiteStats(suiteTrack.prev) : null;
    const delta = prev ? Math.round((st.rate - prev.rate) * 100) : null;
    const animate = s !== lastInsightsSuite;
    lastInsightsSuite = s;

    // matrix
    const rowIds = [...routes.map(r => r.id)];
    s.cases.forEach(c => { if (c.expectedRoute && !rowIds.includes(c.expectedRoute)) rowIds.push(c.expectedRoute); });
    const colIds = [...rowIds];
    s.cases.forEach(c => { if (c.actualRoute && c.status !== 'error' && !colIds.includes(c.actualRoute)) colIds.push(c.actualRoute); });
    const ERR = '\u0000error';
    const hasErr = s.cases.some(c => c.status === 'error');
    if (hasErr) colIds.push(ERR);
    const cell = {};
    let maxOff = 1;
    s.cases.forEach((c, i) => {
      const a = c.status === 'error' ? ERR : c.actualRoute;
      const k = `${c.expectedRoute}|${a}`;
      (cell[k] ||= []).push(i);
      if (c.expectedRoute !== a) maxOff = Math.max(maxOff, cell[k].length);
    });
    const colName = id => (id === ERR ? t('kit.cm.error') : labelOf(routes, id));
    const fails = s.cases.map((c, i) => ({ c, i })).filter(x => x.c.status === 'fail' || x.c.status === 'error');

    host.innerHTML = `
      <section class="kit-card" aria-labelledby="kitScoreTitle">
        <div class="kit-card-title"><span id="kitScoreTitle" role="heading" aria-level="3" tabindex="-1">${esc(t('kit.score.title'))}</span>
          ${delta != null ? `<span class="kit-chip" data-tone="${delta > 0 ? 'success' : delta < 0 ? 'danger' : 'muted'}">${esc(t('kit.grid.pts', { d: `${delta > 0 ? '+' : delta < 0 ? '−' : '±'}${Math.abs(delta)}` }))}<span class="kit-sr">${delta > 0 ? esc(t('kit.grid.fixed')) : delta < 0 ? esc(t('kit.grid.reg')) : ''}</span></span>` : ''}
        </div>
        <div class="kit-score-big"><span class="kit-num" ${animate ? `data-roll="${st.rate}" data-roll-fmt="pct"` : ''}>${pct(st.rate)}</span>
          <span class="kit-score-sub">${esc(t('kit.score.counts', { p: s.passed, w: s.warned, f: s.failed, e: s.errors ? t('kit.score.errors', { n: s.errors }) : '' }))}</span></div>
        <div class="kit-bar" role="img" aria-label="${esc(`${pct(st.rate)}${prev ? ` / ${t('kit.score.baseline')} ${pct(prev.rate)}` : ''}`)}">
          <i style="width:${animate && !reduced() ? 0 : st.rate * 100}%" data-w="${st.rate * 100}"></i>
          ${prev ? `<b style="left:${prev.rate * 100}%" title="${esc(t('kit.score.baseline'))} ${pct(prev.rate)}"></b>` : ''}
        </div>
        <div class="kit-bar-legend"><span>${esc(prev ? t('kit.score.vsPrev', { p: pct(prev.rate) }) : t('kit.score.noPrev'))}</span><span>${s.mode === 'live' ? 'Live' : 'Mock'}</span></div>
        <div class="kit-card-title" style="margin:14px 0 0">${esc(t('kit.score.failing'))}</div>
        ${fails.length ? `<ul class="kit-fails">${fails.slice(0, 5).map(({ c, i }) => `
          <li><button type="button" data-case="${i}"><span class="x">✕</span><span class="truncate">${esc(cases[i]?.name || c.caseName || c.caseId)}</span>
            <span class="why">${esc(c.status === 'error' ? (c.execution?.errorKind || 'error') : `${labelOf(routes, c.expectedRoute)} → ${labelOf(routes, c.actualRoute)}`)}</span></button></li>`).join('')}</ul>`
          : `<p class="kit-score-sub" style="margin:6px 0 0">${esc(t('kit.score.none'))}</p>`}
      </section>
      <section class="kit-card" aria-labelledby="kitCmTitle">
        <div class="kit-card-title"><span id="kitCmTitle">${esc(t('kit.cm.title'))}</span><span>${esc(t('kit.cm.actual'))}</span></div>
        <table class="kit-cm">
          <thead><tr><th scope="col"><span class="kit-sr">${esc(t('kit.cm.expected'))}</span></th>${colIds.map(id => `<th scope="col" title="${esc(colName(id))}">${esc(colName(id))}</th>`).join('')}</tr></thead>
          <tbody>${rowIds.map(r => `<tr><th scope="row" title="${esc(labelOf(routes, r))}">${esc(labelOf(routes, r))}</th>${colIds.map(c => {
            const list = cell[`${r}|${c}`] || [];
            const hit = r === c;
            const cls = !list.length ? 'is-zero' : hit ? 'is-hit' : 'is-miss';
            const label = t('kit.cm.cell', { n: list.length, e: labelOf(routes, r), a: colName(c) });
            return `<td><button type="button" class="${cls}" style="--heat:${hit ? 0 : list.length / maxOff}" ${list.length && !hit ? `data-case="${list[0]}"` : 'tabindex="-1"'}
              title="${esc(label + (list.length ? ` · ${list.map(i => cases[i]?.id).join(', ')}` : ''))}" aria-label="${esc(label)}">${list.length}</button></td>`;
          }).join('')}</tr>`).join('')}</tbody>
        </table>
        <div class="kit-cm-axis"><span>${esc(t('kit.cm.expected'))}</span><span>${esc(t('kit.cm.hint'))}</span></div>
      </section>
      ${calibrationCardHtml(s)}`;
    host.querySelectorAll('[data-cal-cutoff]').forEach(b => b.addEventListener('click', () => {
      if (typeof setEscalationCutoff === 'function') setEscalationCutoff(Number(b.dataset.calCutoff));
    }));
    host.querySelectorAll('[data-case]').forEach(b => b.addEventListener('click', () => {
      const i = Number(b.dataset.case);
      if (typeof selectQuickCase === 'function') selectQuickCase(i);
      if (['fail', 'error'].includes(s.cases[i]?.status)) {
        if (state.testFilter === 'warn') setTestFilter('fail');
        const diagnosis = $('test-diagnosis-' + i);
        if (diagnosis) {
          diagnosis.focus({ preventScroll: true });
          diagnosis.scrollIntoView({ block: 'center' });
          return;
        }
      }
      if (typeof focusPlayground === 'function') focusPlayground();
    }));
    if (animate) {
      rollAll(host);
      const bar = host.querySelector('.kit-bar > i');
      if (bar && !reduced()) requestAnimationFrame(() => requestAnimationFrame(() => { bar.style.width = `${bar.dataset.w}%`; }));
    }
  }

  /* Automation vs accuracy: computed here (not from the server report) so it follows gate re-scoring. */
  function calibrationOf(s) {
    const samples = (s?.cases || []).filter(c => c && c.status !== 'error' && c.expectedRoute).map(c => {
      const e = c.execution || {};
      const conf = e.escalation ? (e.escalation.initialDecisionConfidence ?? null) : e.decisionConfidence;
      return conf == null ? null : { conf: Number(conf), ok: c.actualRoute === c.expectedRoute };
    }).filter(Boolean);
    if (!samples.length) return null;
    samples.sort((a, b) => b.conf - a.conf || Number(a.ok) - Number(b.ok));
    const points = [];
    let ok = 0;
    samples.forEach((x, i) => {
      if (x.ok) ok++;
      const next = samples[i + 1];
      if (next && Math.abs(next.conf - x.conf) < 1e-9) return;
      points.push({ k: i + 1, coverage: (i + 1) / samples.length, accuracy: ok / (i + 1), cutoff: x.conf });
    });
    const overall = samples.filter(x => x.ok).length / samples.length;
    const at80 = points.find(p => p.coverage >= 0.8 - 1e-9);
    const recs = [1, 0.95, 0.9].map(target => ({ target, best: [...points].reverse().find(p => p.accuracy + 1e-9 >= target) || null }));
    return { n: samples.length, points, overall, at80, recs };
  }

  // Plain-text summary of the last test run for the in-app AI chat [Screen] block.
  window.testsSummaryForChat = function () {
    const s = state.lastSuiteResult;
    if (!s?.cases?.length || !state.doc) return null;
    const lines = [`mode=${s.mode}, cases=${s.cases.length}, pass=${s.passed}, warn=${s.warned}, fail=${s.failed}, error=${s.errors}`];
    const failing = s.cases.filter(c => c.status === 'fail' || c.status === 'error').slice(0, 5)
      .map(c => `${c.caseId}: expected ${c.expectedRoute}, got ${c.actualRoute}`);
    if (failing.length) lines.push('failing: ' + failing.join('; '));
    const cal = calibrationOf(s);
    if (cal) {
      lines.push(`automation vs accuracy (n=${cal.n}): overall ${pct(cal.overall)}, top 80% automated ${cal.at80 ? pct(cal.at80.accuracy) : '-'}`);
      lines.push('recommended escalation cutoffs: ' + cal.recs.map(r => r.best
        ? `target ${pct(r.target)} -> confidence >= ${r.best.cutoff.toFixed(2)} automates ${pct(r.best.coverage)}`
        : `target ${pct(r.target)} not reachable`).join('; '));
    }
    return lines.join('\n');
  };

  function calibrationCardHtml(s) {
    const cal = calibrationOf(s);
    if (!cal) return '';
    const W = 260, H = 120, P = 22;
    const minY = Math.min(0.5, ...cal.points.map(p => p.accuracy));
    const x = c => P + c * (W - P - 6);
    const y = a => 6 + (1 - (a - minY) / Math.max(1e-6, 1 - minY)) * (H - P - 6);
    const path = cal.points.map((p, i) => `${i ? 'L' : 'M'}${x(p.coverage).toFixed(1)},${y(p.accuracy).toFixed(1)}`).join(' ');
    const at80x = x(0.8);
    return `
      <section class="kit-card kit-cal" aria-labelledby="kitCalTitle">
        <div class="kit-card-title"><span id="kitCalTitle">${esc(t('kit.cal.title'))}</span><span>${s.mode === 'live' ? 'Live' : 'Mock'}</span></div>
        <p class="kit-score-sub" style="margin:0 0 8px">${esc(t('kit.cal.sub'))}</p>
        <div class="kit-cal-body">
          <svg class="kit-cal-chart" viewBox="0 0 ${W} ${H}" role="img" aria-label="${esc(cal.points.map(p => `${pct(p.coverage)}: ${pct(p.accuracy)}`).join(', '))}">
            <line x1="${P}" y1="${H - P}" x2="${W - 6}" y2="${H - P}" class="axis" />
            <line x1="${P}" y1="6" x2="${P}" y2="${H - P}" class="axis" />
            <line x1="${at80x}" y1="6" x2="${at80x}" y2="${H - P}" class="mark" />
            <text x="${P}" y="${H - 6}" class="lbl">0%</text><text x="${W - 6}" y="${H - 6}" class="lbl" text-anchor="end">100% ${esc(t('kit.cal.axisX'))}</text>
            <text x="${P - 3}" y="12" class="lbl" text-anchor="end">100</text><text x="${P - 3}" y="${H - P}" class="lbl" text-anchor="end">${Math.round(minY * 100)}</text>
            <path d="${path}" class="line" />
            ${cal.points.map(p => `<circle cx="${x(p.coverage).toFixed(1)}" cy="${y(p.accuracy).toFixed(1)}" r="2.5" class="dot"><title>${esc(t('kit.cal.row', { c: p.cutoff.toFixed(2), cov: pct(p.coverage) }))} · ${pct(p.accuracy)}</title></circle>`).join('')}
          </svg>
          <div class="kit-cal-side">
            <div class="kit-cal-big">${esc(t('kit.cal.at80', { a: cal.at80 ? pct(cal.at80.accuracy) : '-' }))}</div>
            <div class="kit-score-sub">${esc(t('kit.cal.overall', { a: pct(cal.overall) }))}</div>
            <ul class="kit-cal-recs">${cal.recs.map(({ target, best }) => `
              <li><span class="kit-chip" data-tone="${best ? 'success' : 'muted'}">${esc(t('kit.cal.target', { t: pct(target) }))}</span>
                <span class="small">${best ? esc(t('kit.cal.row', { c: best.cutoff.toFixed(2), cov: pct(best.coverage) })) : esc(t('kit.cal.none'))}</span>
                ${best && best.coverage < 1 ? `<button type="button" class="btn btn-ghost btn-sm" data-cal-cutoff="${best.cutoff}" title="${esc(t('kit.cal.applyTitle', { c: best.cutoff.toFixed(2) }))}">${esc(t('kit.cal.apply'))}</button>` : ''}</li>`).join('')}
            </ul>
          </div>
        </div>
        ${cal.n < 10 ? `<p class="kit-score-sub kit-cal-note">⚠ ${esc(t('kit.cal.few', { n: cal.n }))}</p>` : ''}
        ${s.mode !== 'live' ? `<p class="kit-score-sub kit-cal-note">${esc(t('kit.cal.mock'))}</p>` : ''}
      </section>`;
  }

  /* ======================================================================
     #2 Eval grid — saved vs draft on the same cases; cells fill as each column returns.
     ====================================================================== */
  const grid = { open: false, key: '', cols: [], filter: 'all', expanded: new Set(), seq: 0, focus: [0, 0] };

  function openEvalGrid() {
    if (!state.doc) return;
    const n = state.doc.testSuite?.cases?.length || 0;
    if (!n) return;
    const go = () => startEvalGrid();
    if (state.mode === 'live' && state.dirty) {
      openConfirmModal(t('kit.grid.title'), t('kit.grid.liveConfirm', { n: n * 2 }), go);
    } else go();
  }

  async function startEvalGrid() {
    const doc = state.doc;
    const seq = ++grid.seq;
    grid.open = true;
    grid.key = doc.profileKey;
    grid.filter = 'all';
    grid.expanded.clear();
    grid.noDiff = false;
    const suite = doc.testSuite;
    if (!state.dirty && suiteTrack.prev?.cases?.length === suite.cases.length && state.lastSuiteResult) {
      grid.mode = 'prev';
      grid.cols = [
        { name: t('kit.grid.prev'), sub: suiteTrack.prev.mode === 'live' ? 'Live' : 'Mock', status: 'done', res: suiteTrack.prev },
        { name: t('kit.grid.this'), sub: state.lastSuiteResult.mode === 'live' ? 'Live' : 'Mock', status: 'done', res: state.lastSuiteResult }
      ];
      renderEvalGrid(true);
      return;
    }
    grid.mode = 'draft';
    grid.noDiff = !state.dirty;
    const saved = state.savedProfile || doc.profile;
    grid.cols = [
      { name: t('kit.grid.saved'), sub: t('kit.grid.savedSub'), status: 'running', profile: saved },
      { name: t('kit.grid.draft'), sub: t('kit.grid.draftSub'), status: 'running', profile: doc.profile }
    ];
    renderEvalGrid();
    $('kitEvalGrid')?.scrollIntoView({ block: 'nearest', behavior: reduced() ? 'auto' : 'smooth' });
    await Promise.all(grid.cols.map(async col => {
      try {
        col.res = await api('/api/test-run-draft', {
          method: 'POST',
          body: JSON.stringify({ profileKey: doc.profileKey, profile: col.profile, testSuite: suite, mode: state.mode, thresholdOverride: Number(col.profile.threshold ?? 0.75) })
        });
        col.status = 'done';
      } catch (e) {
        col.status = 'error';
        col.error = e.message;
      }
      if (seq === grid.seq) renderEvalGrid(true);
    }));
  }

  function cellStatus(col, i) {
    if (col.status === 'running') return 'run';
    if (col.status === 'error') return 'error';
    const c = col.res?.cases?.[i];
    return c ? c.status : 'wait';
  }
  const isOk = s => s === 'pass' || s === 'warn';

  function renderEvalGrid(fill = false) {
    const host = $('kitEvalGrid');
    if (!host) return;
    if (!grid.open || !state.doc || grid.key !== state.doc.profileKey) { host.innerHTML = ''; return; }
    const cases = state.doc.testSuite?.cases || [];
    const routes = state.doc.profile.routes || [];
    const [A, B] = grid.cols;
    const rows = cases.map((tc, i) => {
      const a = cellStatus(A, i), b = cellStatus(B, i);
      const done = A.status === 'done' && B.status === 'done';
      return { tc, i, a, b, reg: done && isOk(a) && !isOk(b), fixed: done && !isOk(a) && isOk(b) };
    });
    const counts = { all: rows.length, reg: rows.filter(r => r.reg).length, fixed: rows.filter(r => r.fixed).length, fails: rows.filter(r => r.b === 'fail' || r.b === 'error').length };
    const visible = rows.filter(r => grid.filter === 'all' || (grid.filter === 'reg' && r.reg) || (grid.filter === 'fixed' && r.fixed) || (grid.filter === 'fails' && (r.b === 'fail' || r.b === 'error')));
    const stat = col => (col.status === 'done' ? suiteStats(col.res) : null);
    const sa = stat(A), sb = stat(B);
    const delta = sa && sb ? Math.round((sb.rate - sa.rate) * 100) : null;
    const verCard = (col, s) => `<div class="kit-ver">
        <div class="kit-ver-name"><b>${esc(col.name)}</b> · ${esc(col.sub)}</div>
        ${s ? `<span class="kit-num big" ${fill ? `data-roll="${s.rate}" data-roll-fmt="pct"` : ''}>${pct(s.rate)}</span>
          <div class="kit-score-sub">${esc(t('kit.grid.passOf', { p: s.ok, n: s.n, m: fmtP(s.mean) }))}</div>
          <div class="kit-bar" role="meter" aria-valuemin="0" aria-valuemax="1" aria-valuenow="${s.rate}" aria-valuetext="${esc(`${col.name}: ${s.ok} / ${s.n}`)}"><i style="width:${s.rate * 100}%"></i></div>`
          : col.status === 'error' ? `<div class="kit-score-sub" style="color:var(--danger-fg)">${esc(col.error || 'error')}</div>`
          : `<span class="kit-shimmer" style="display:block;height:26px;width:60%;border-radius:6px;margin-top:4px"></span><span class="kit-shimmer" style="display:block;height:5px;margin-top:12px;border-radius:4px"></span>`}
      </div>`;
    const cellHtml = (s, col, r, colIdx) => {
      const ex = col.res?.cases?.[r.i]?.execution;
      const p = ex?.primaryProbability;
      const icon = s === 'pass' ? '✓' : s === 'warn' ? '△' : s === 'fail' ? '✕' : s === 'error' ? '⚠' : '';
      const text = s === 'error' ? 'Error' : s === 'run' || s === 'wait' ? '' : fmtP(p);
      const mark = colIdx === 1 && r.reg ? '<span class="reg" aria-hidden="true"></span>' : colIdx === 1 && r.fixed ? '<span class="fix" aria-hidden="true"></span>' : '';
      const label = `${col.name} · ${r.tc.name} · ${s.toUpperCase()}${text && s !== 'error' ? ` ${text}` : ''}${colIdx === 1 && r.reg ? ` · ${t('kit.grid.reg')}` : ''}${colIdx === 1 && r.fixed ? ` · ${t('kit.grid.fixed')}` : ''}`;
      const delay = fill && !reduced() ? `transition-delay:${r.i * 30}ms` : '';
      return `<td><button type="button" class="kit-cell is-${s}${s === 'run' ? ' kit-shimmer' : ''}" style="${delay}" data-r="${r.i}" data-c="${colIdx}" tabindex="-1" aria-label="${esc(label)}">${icon ? `<span aria-hidden="true">${icon}</span>` : ''}${esc(text)}${mark}</button></td>`;
    };
    host.innerHTML = `
      <section class="kit-card kit-grid-card kit-enter" aria-labelledby="kitGridTitle">
        <div class="kit-grid-head">
          <div><h3 id="kitGridTitle">${esc(grid.mode === 'prev' ? t('kit.grid.titlePrev') : t('kit.grid.title'))}</h3>
            <div class="kit-score-sub">${esc(t('kit.grid.sub', { n: cases.length, mode: state.mode === 'live' ? 'Live' : 'Mock' }))}</div></div>
          <div style="display:flex;gap:6px;align-items:center">
            ${delta != null ? `<span class="kit-chip" data-tone="${delta > 0 ? 'success' : delta < 0 ? 'danger' : 'muted'}">${esc(t('kit.grid.pts', { d: `${delta > 0 ? '+' : delta < 0 ? '−' : '±'}${Math.abs(delta)}` }))}</span>` : ''}
            <button type="button" class="btn btn-ghost btn-sm" id="kitGridRerun">${esc(t('kit.grid.rerun'))}</button>
            <button type="button" class="icon-btn" id="kitGridClose" aria-label="${esc(t('kit.grid.close'))}" title="${esc(t('kit.grid.close'))}">✕</button>
          </div>
        </div>
        <div class="kit-grid-cols">${verCard(A, sa)}<span class="kit-grid-arrow" aria-hidden="true">→</span>${verCard(B, sb)}</div>
        ${segHtml('kitGridSeg', [
          { value: 'all', label: t('kit.grid.all'), count: counts.all },
          { value: 'reg', label: t('kit.grid.reg'), count: counts.reg },
          { value: 'fixed', label: t('kit.grid.fixed'), count: counts.fixed },
          { value: 'fails', label: t('kit.grid.fails'), count: counts.fails }
        ], grid.filter, t('kit.grid.title'))}
        <table class="kit-eg" role="grid" aria-labelledby="kitGridTitle">
          <colgroup><col><col style="width:22%"><col style="width:22%"></colgroup>
          <thead><tr><th class="case" scope="col">${esc(t('kit.grid.case'))}</th>
            <th scope="col">${esc(A.name)}<small>${esc(A.sub)}</small></th><th scope="col">${esc(B.name)}<small>${esc(B.sub)}</small></th></tr></thead>
          <tbody>${visible.length ? visible.map(r => {
            const open = grid.expanded.has(r.i);
            const ea = A.res?.cases?.[r.i], eb = B.res?.cases?.[r.i];
            return `<tr><td class="case${r.reg ? ' has-reg' : ''}" title="${esc(r.tc.name)}"><span class="id">${esc(r.tc.id)}</span>${esc(r.tc.name)}</td>
              ${cellHtml(r.a, A, r, 0)}${cellHtml(r.b, B, r, 1)}</tr>
              ${open ? `<tr class="kit-eg-detail"><td colspan="3">${esc(t('kit.grid.detail', {
                e: labelOf(routes, r.tc.expectedRoute), a: A.name, b: B.name,
                ra: ea ? labelOf(routes, ea.actualRoute) : '-', pa: fmtP(ea?.execution?.primaryProbability),
                rb: eb ? labelOf(routes, eb.actualRoute) : '-', pb: fmtP(eb?.execution?.primaryProbability)
              }))}</td></tr>` : ''}`;
          }).join('') : `<tr><td colspan="3" class="kit-score-sub" style="padding:12px">${esc(t('kit.grid.none'))}</td></tr>`}</tbody>
          <tfoot><tr><td class="case">${esc(t('kit.grid.passRate'))} · ${esc(t('kit.grid.mean'))}</td>
            <td>${sa ? `<b>${pct(sa.rate)}</b> · ${sa.ok}/${sa.n}<br>${fmtP(sa.mean)}` : '-'}</td>
            <td>${sb ? `<b>${pct(sb.rate)}</b> · ${sb.ok}/${sb.n}<br>${fmtP(sb.mean)}` : '-'}</td></tr></tfoot>
        </table>
        ${grid.noDiff ? `<p class="kit-grid-note">${esc(t('kit.grid.noDiff'))}</p>` : ''}
        <div class="kit-sr" role="status">${sa && sb ? esc(`${A.name} ${sa.ok}/${sa.n}, ${B.name} ${sb.ok}/${sb.n}`) : ''}</div>
      </section>`;
    wireSeg($('kitGridSeg'), v => { grid.filter = v; renderEvalGrid(); });
    $('kitGridClose')?.addEventListener('click', () => { grid.open = false; grid.seq++; renderEvalGrid(); });
    $('kitGridRerun')?.addEventListener('click', openEvalGrid);
    // One tab stop for the grid; arrows move between cells, Enter opens the row.
    const cells = [...host.querySelectorAll('.kit-cell')];
    if (cells.length) {
      const at = cells.find(c => Number(c.dataset.r) === grid.focus[0] && Number(c.dataset.c) === grid.focus[1]) || cells[0];
      at.tabIndex = 0;
    }
    cells.forEach((c, k) => {
      c.addEventListener('click', () => toggleGridRow(Number(c.dataset.r), c));
      c.addEventListener('keydown', e => {
        const per = 2;
        let j = null;
        if (e.key === 'ArrowRight') j = k + 1;
        if (e.key === 'ArrowLeft') j = k - 1;
        if (e.key === 'ArrowDown') j = k + per;
        if (e.key === 'ArrowUp') j = k - per;
        if (e.key === 'Home') j = e.ctrlKey ? 0 : k - (k % per);
        if (e.key === 'End') j = e.ctrlKey ? cells.length - 1 : k - (k % per) + per - 1;
        if (j == null || j < 0 || j >= cells.length) return;
        e.preventDefault();
        c.tabIndex = -1;
        cells[j].tabIndex = 0;
        cells[j].focus();
        grid.focus = [Number(cells[j].dataset.r), Number(cells[j].dataset.c)];
      });
    });
    if (fill) rollAll(host);
  }

  function toggleGridRow(i, cellEl) {
    grid.focus = [i, Number(cellEl?.dataset.c || 0)];
    if (grid.expanded.has(i)) grid.expanded.delete(i); else grid.expanded.add(i);
    renderEvalGrid();
    $('kitEvalGrid')?.querySelector(`.kit-cell[data-r="${i}"][data-c="${grid.focus[1]}"]`)?.focus();
  }

  /* ======================================================================
     #5 Estimate — Cost estimate: records, tokens, calls and time before a run; numbers count in place.
     ====================================================================== */
  const latencyCache = new Map();
  async function medianLatency(profileKey, mode) {
    const k = `${profileKey}|${mode}`;
    if (latencyCache.has(k)) return latencyCache.get(k);
    let out = null;
    try {
      const res = await api(`/api/history?profile=${encodeURIComponent(profileKey)}&mode=${mode}&limit=60`);
      const ms = (res.entries || []).filter(e => !e.errorKind && e.latencyMs > 0).map(e => e.latencyMs).sort((a, b) => a - b);
      if (ms.length) out = { ms: ms[Math.floor(ms.length / 2)], k: ms.length };
    } catch { /* estimate without history */ }
    latencyCache.set(k, out);
    setTimeout(() => latencyCache.delete(k), 60000);
    return out;
  }

  function estimateTokens(text) {
    let ascii = 0, other = 0;
    for (const ch of text) { if (ch.charCodeAt(0) < 128) ascii++; else other++; }
    return ascii / 4 + other / 1.3;
  }

  async function buildEstimate(records, profile, profileKey, mode) {
    const qText = (profile?.questions || []).map(q => [q.instructions, q.whenTrue, q.whenFalse,
      ...(q.options || []).map(o => `${o.value} ${o.description || ''}`), ...(q.levels || []).map(l => `${l.label} ${l.description || ''}`)].join(' ')).join(' ');
    const perRecordOverhead = estimateTokens(qText) + 120;
    let tokens = 0;
    for (const r of records) tokens += estimateTokens(r.contextText || r.contextPreview || '') + perRecordOverhead;
    const hist = await medianLatency(profileKey, mode);
    const fallback = mode === 'live' ? 2500 : 30;
    const per = hist?.ms ?? fallback;
    return { n: records.length, tokens, calls: records.length, timeMs: per * records.length, per, hist, mode, questions: (profile?.questions || []).length };
  }

  function estimateHtml(est, title, sub, withActions) {
    const live = est.mode === 'live';
    const basis = est.hist
      ? t('kit.est.basisHist', { k: est.hist.k, mode: live ? 'Live' : 'Mock', ms: est.hist.ms })
      : t('kit.est.basisNone', { mode: live ? 'Live' : 'Mock', ms: est.per });
    return `<section class="kit-est" aria-labelledby="kitEstTitle" aria-busy="false">
      <div class="kit-est-head">
        <span class="kit-est-icon" aria-hidden="true"><svg viewBox="0 0 20 20" width="18" height="18" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round"><path d="M4 16V9M8 16V5M12 16v-4M16 16V7"/></svg></span>
        <div><h3 id="kitEstTitle">${esc(title)}</h3><p>${esc(sub)}</p></div>
      </div>
      <dl class="kit-est-grid">
        <div><dt>${esc(t('kit.est.records'))}</dt><dd><span class="kit-num" data-roll="${est.n}">${est.n}</span></dd></div>
        <div><dt>${esc(t('kit.est.tokens'))}</dt><dd><span class="kit-num" data-roll="${est.tokens}" data-roll-fmt="compact">~${fmtCompact(est.tokens)}</span></dd></div>
        <div><dt>${esc(live ? t('kit.est.calls') : t('kit.est.callsMock'))}</dt><dd><span class="kit-num" data-roll="${est.calls}">${est.calls}</span></dd></div>
        <div><dt>${esc(t('kit.est.time'))}</dt><dd><span class="kit-num" data-roll="${est.timeMs}" data-roll-fmt="dur">~${fmtDuration(est.timeMs)}</span></dd></div>
      </dl>
      <p class="kit-est-basis">${esc(basis)}</p>
      ${withActions ? `<div class="kit-est-foot">
        <span class="kit-chip" data-tone="${live ? 'warn' : 'muted'}"><span class="kit-dot"></span>${esc(live ? t('kit.est.liveChip') : t('kit.est.mockChip'))}</span>
        <button type="button" class="kit-pill-btn" data-est="cancel">${esc(t('kit.est.cancel'))}</button>
        <button type="button" class="kit-pill-btn is-primary" data-est="run">${esc(t('kit.est.run', { time: fmtDuration(est.timeMs) }))}</button>
      </div>` : ''}
    </section>`;
  }

  function ensureModal(id) {
    let m = $(id);
    if (m) return m;
    m = document.createElement('div');
    m.id = id;
    m.className = 'modal-backdrop hidden';
    m.innerHTML = `<div class="modal-dialog" role="dialog" aria-modal="true"><div class="modal-body"></div></div>`;
    m.addEventListener('click', e => { if (e.target === m) closeKitModal(m); });
    document.body.appendChild(m);
    return m;
  }
  function openKitModal(m) {
    m.classList.remove('hidden');
    const dlg = m.querySelector('.modal-dialog');
    if (!reduced()) dlg.animate([{ opacity: 0, transform: 'scale(0.96)' }, { opacity: 1, transform: 'scale(1)' }], { duration: 220, easing: 'cubic-bezier(0.22, 1, 0.36, 1)' });
    if (typeof onModalOpened === 'function') { try { onModalOpened(m); } catch { /* optional */ } }
  }
  function closeKitModal(m) {
    m.classList.add('hidden');
    m.dispatchEvent(new CustomEvent('kit-close'));
    if (typeof onModalClosed === 'function') { try { onModalClosed(m); } catch { /* optional */ } }
  }

  /* Returns true to go ahead with the run. */
  async function confirmEstimate({ records, profile, profileKey, pipelineName, mode }) {
    const est = await buildEstimate(records, profile, profileKey, mode);
    const m = ensureModal('kitEstimateModal');
    const dlg = m.querySelector('.modal-dialog');
    dlg.style.maxWidth = '560px';
    dlg.setAttribute('aria-label', t('kit.est.dialog'));
    const body = m.querySelector('.modal-body');
    body.innerHTML = estimateHtml(est,
      t('kit.est.title', { n: est.n, profile: profile?.name || profileKey }),
      t('kit.est.sub', { pipe: pipelineName || '', mode: mode === 'live' ? 'Live' : 'Mock' }), true);
    openKitModal(m);
    rollAll(body);
    body.querySelector('[data-est="run"]')?.focus();
    return new Promise(resolve => {
      let settled = false;
      const done = ok => { if (settled) return; settled = true; closeKitModal(m); resolve(ok); };
      body.querySelector('[data-est="run"]').addEventListener('click', () => done(true));
      body.querySelector('[data-est="cancel"]').addEventListener('click', () => done(false));
      m.addEventListener('kit-close', () => done(false), { once: true });
      m.addEventListener('keydown', e => { if (e.key === 'Escape') { e.stopPropagation(); done(false); } }, { once: true });
    });
  }

  /* ======================================================================
     Pipeline results: #6 streamed run + board view, #11 histogram, #1 labeler entry points.
     ====================================================================== */
  const P = () => window.kitPipeline;
  const run = { active: false, total: 0, order: [], working: new Set(), startedAt: 0, endedAt: 0, done: 0 };
  let resultsView = localStorage.getItem('ds.pipeResultsView') === 'board' ? 'board' : 'table';
  window.kitResultsView = () => resultsView;

  function activePipelineBranchProfileKey() {
    const ps = P()?.state;
    if (!ps) return '';
    const rr = ps.runResult;
    const hasB = !!(rr?.hasBranches || (ps.pipeline?.branches && ps.pipeline.branches.length));
    if (!hasB) return ps.pipeline?.profileKey || '';
    const filter = ps.resultBranchFilter || '';
    if (filter && filter !== '__unmatched__') {
      const s = (rr?.branchSummaries || []).find(x => (x.branchId || '').toLowerCase() === filter.toLowerCase());
      if (s) return s.profileKey || '';
      const b = (ps.pipeline?.branches || []).find(x => (x.id || '').toLowerCase() === filter.toLowerCase());
      return b?.profileKey || '';
    }
    const aiKeys = new Set(
      ((rr?.branchSummaries?.length ? rr.branchSummaries : (ps.pipeline?.branches || [])) || [])
        .map(x => x.profileKey)
        .filter(Boolean)
    );
    return aiKeys.size === 1 ? Array.from(aiKeys)[0] : '';
  }

  function pipelineProfile() {
    const ps = P()?.state;
    if (!ps) return null;
    const key = activePipelineBranchProfileKey();
    if (!key) return null;
    if (state.doc && state.doc.profileKey === key) return state.doc.profile;
    return P().getProfileByKey(key) || null;
  }

  function scopedPipelineRecords(rr) {
    const recs = (rr?.records || []).map((rec, idx) => ({ rec, idx })).filter(({ rec }) => P().isHanded(rec));
    const filter = P()?.state?.resultBranchFilter || '';
    if (!filter || !rr?.hasBranches) return recs;
    return recs.filter(({ rec }) => {
      if (filter === '__unmatched__') return rec.status === 'unmatched' || !rec.branchId;
      return (rec.branchId || '').toLowerCase() === filter.toLowerCase();
    });
  }

  /* What the step was given and what it produced: the lines under a step's start / finish row. */
  function stepDetails(d) {
    const out = [];
    if (d.stage !== 'preprocess') return out;
    if (d.state === 'start') {
      out.push(t('kit.step.in.engine', { v: d.engine || '-' }));
      if (d.input) out.push(t('kit.step.in.input', { v: d.input }));
      if (d.scriptFile) out.push(t('kit.step.in.scriptFile', { v: d.scriptFile }));
      else if (d.scriptChars) out.push(t('kit.step.in.scriptChars', { n: d.scriptChars }));
      if (d.inlineFiles) out.push(t('kit.step.in.inline', { n: d.inlineFiles }));
      out.push(t('kit.step.in.modeTimeout', { mode: d.mode || '-', limit: d.timeoutSec ? fmtDuration(d.timeoutSec * 1000) : '-' }));
    } else {
      if (d.error) out.push(t('kit.step.out.error', { v: d.error }));
      if (d.columnCount) out.push(t('kit.step.out.fields', { n: d.columnCount, v: (d.columns || []).join(', ') + (d.columnCount > (d.columns || []).length ? ', …' : '') }));
      if (d.filteredOut || d.skipped) out.push(t('kit.step.out.filtered', { f: d.filteredOut || 0, s: d.skipped || 0 }));
    }
    return out;
  }

  const stepLine = text => `[${new Date().toTimeString().slice(0, 8)}] ${text}`;

  async function runPipelineStream(body, signal) {
    const res = await fetch('/api/pipelines/run-stream', {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body), signal
    });
    if (res.status === 404 || res.status === 405) {
      // A server started before the streaming endpoint existed: run in one call and show the final result.
      return api('/api/pipelines/run', { method: 'POST', signal, body: JSON.stringify(body) });
    }
    if (!res.ok || !res.body) {
      let msg = `HTTP ${res.status}`;
      try { const j = await res.json(); msg = j.error || msg; } catch { /* keep status */ }
      throw new Error(msg);
    }
    const ps = P().state;
    const reader = res.body.getReader();
    const dec = new TextDecoder();
    let buf = '';
    let final = null;
    let paintTimer = 0;
    let paintedAt = 0;
    let paintCost = 0;
    const pre = { lines: [], shown: false };
    /* A redraw rebuilds every row and card, so space redraws by what the last one cost: input stays responsive. */
    const paint = () => {
      if (paintTimer) return;
      const wait = Math.max(0, paintedAt + Math.max(250, paintCost * 5) - performance.now());
      paintTimer = setTimeout(() => {
        paintTimer = 0;
        const t0 = performance.now();
        P().renderPipelineResultsTable();
        requestAnimationFrame(() => setTimeout(() => { paintedAt = performance.now(); paintCost = paintedAt - t0; }, 0));
      }, wait);
    };
    const handle = ev => {
      const d = ev.data;
      if (ev.type === 'preprocess') {
        pre.elapsedMs = d.elapsedMs;
        pre.timeoutSec = d.timeoutSec;
        for (const l of d.lines || []) pre.lines.push(l);
        if (pre.lines.length > 2000) pre.lines.splice(0, pre.lines.length - 2000);
        if (!pre.shown) { pre.shown = true; P().switchPipelineSubTab('logs'); }
        renderPreprocessLive(pre);
      } else if (ev.type === 'step') {
        const key = `kit.step.${d.stage}.${d.state}`;
        pre.lines.push(stepLine(t(key, { n: d.count ?? 0, s: fmtDuration(d.elapsedMs || 0) })));
        for (const l of stepDetails(d)) pre.lines.push('    ' + l);
        if (d.stage === 'preprocess' && !pre.shown) { pre.shown = true; P().switchPipelineSubTab('logs'); }
        renderPreprocessLive(pre);
      } else if (ev.type === 'start') {
        pre.lines.push(stepLine(t('kit.step.decision.start', { n: d.totalRecords })));
        renderPreprocessLive(pre);
        Object.assign(run, { active: true, total: d.totalRecords, order: d.records || [], working: new Set(), startedAt: performance.now(), endedAt: 0, done: 0 });
        ps.runResult = {
          runId: d.runId, mode: d.mode, threshold: d.threshold, columns: d.columns || [], questionColumns: d.questionColumns || [],
          hasBranches: !!d.hasBranches, branchSummaries: d.branchSummaries || null, unmatchedCount: 0,
          records: [], routeCounts: {}, processedCount: 0, errorCount: 0, totalRecords: d.totalRecords, durationMs: 0, postActionResults: [], logs: []
        };
        ps.selectedRecordIds?.clear();
        P().switchPipelineSubTab('results');
        paint();
      } else if (ev.type === 'working') {
        run.working.add(d.recordId);
        paint();
      } else if (ev.type === 'record') {
        const rr = ps.runResult;
        // Records can finish out of order when several are judged at once; keep them in input order.
        const at = rr.records.findIndex(r => (r.index ?? 0) > (d.index ?? 0));
        if (at < 0) rr.records.push(d);
        else {
          rr.records.splice(at, 0, d);
          if (typeof ps.selectedRecordIndex === 'number' && ps.selectedRecordIndex >= at) ps.selectedRecordIndex++;
        }
        run.done = rr.records.length;
        const bSum = d.branchId && rr.branchSummaries
          ? rr.branchSummaries.find(s => (s.branchId || '').toLowerCase() === d.branchId.toLowerCase())
          : null;
        if (bSum) bSum.recordCount = (bSum.recordCount || 0) + 1;
        if (d.status === 'ok') {
          rr.processedCount++;
          if (bSum) bSum.processedCount = (bSum.processedCount || 0) + 1;
          if (d.execution) {
            rr.routeCounts[d.execution.route] = (rr.routeCounts[d.execution.route] || 0) + 1;
            if (bSum) {
              bSum.routeCounts = bSum.routeCounts || {};
              bSum.routeCounts[d.execution.route] = (bSum.routeCounts[d.execution.route] || 0) + 1;
            }
          }
        } else if (d.status === 'unmatched') {
          rr.unmatchedCount = (rr.unmatchedCount || 0) + 1;
        } else {
          rr.errorCount++;
          if (bSum) bSum.errorCount = (bSum.errorCount || 0) + 1;
        }
        run.working.delete(d.recordId);
        paint();
      } else if (ev.type === 'done') {
        final = d;
      } else if (ev.type === 'error') {
        throw new Error(d?.error || 'error');
      }
    };
    try {
      for (;;) {
        const { value, done } = await reader.read();
        if (done) break;
        buf += dec.decode(value, { stream: true });
        let nl;
        while ((nl = buf.indexOf('\n')) >= 0) {
          const line = buf.slice(0, nl).trim();
          buf = buf.slice(nl + 1);
          if (line) handle(JSON.parse(line));
        }
      }
      if (buf.trim()) handle(JSON.parse(buf.trim()));
    } finally {
      run.active = false;
      run.working = new Set();
      run.endedAt = performance.now();
      if (paintTimer) {
        clearTimeout(paintTimer);
        P().renderPipelineResultsTable();
      }
    }
    if (!final) throw new Error('The run ended before it finished.');
    return final;
  }

  /* While a streamed run is still in its preprocess: elapsed time against the limit, and what the script printed so far. */
  function renderPreprocessLive(pre) {
    const list = $('pipeLogsList');
    if (!list) return;
    const mmss = ms => { const s = Math.max(0, Math.floor(ms / 1000)); return `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}`; };
    const atBottom = list.scrollHeight - list.scrollTop - list.clientHeight < 24;
    const head = t('kit.pre.running', { s: mmss(pre.elapsedMs || 0), limit: pre.timeoutSec ? mmss(pre.timeoutSec * 1000) : '-' });
    list.innerHTML = `<div class="pipe-pre-live" role="status" aria-live="polite">${esc(head)}</div>`
      + (pre.lines.length
        ? pre.lines.map(l => `<div class="pipe-log-row${l.startsWith('[stderr]') ? ' pipe-log-warn' : ''}" style="grid-template-columns:84px 1fr"><span class="muted">preprocess</span><span>${esc(l)}</span></div>`).join('')
        : `<div class="muted small" style="padding:8px 12px;">${esc(t('kit.pre.noOutput'))}</div>`);
    const count = $('pipeLogCount');
    if (count) { count.textContent = String(pre.lines.length); count.classList.toggle('hidden', !pre.lines.length); }
    if (atBottom) list.scrollTop = list.scrollHeight;
  }

  /* Before a Live run: read the input (if not read yet) and show the estimate. */
  async function gateLiveRun(signal) {
    const ps = P()?.state;
    if (!ps || state.mode !== 'live') return true;
    const hasBranches = Array.isArray(ps.pipeline?.branches) && ps.pipeline.branches.length > 0;
    // Every branch handles its records without AI: there is nothing to estimate, so do not read the input twice.
    if (hasBranches && !ps.pipeline.branches.some(b => b.enabled !== false && b.profileKey)) return true;
    const fresh = () => ps.previewFingerprint === P().previewFingerprint?.();
    let records = ps.previewResult?.success && fresh() ? ps.previewResult.records : null;
    const needFreshBranchPreview = hasBranches && (!records || ps.previewBranchesStale || !records.some(r => r.branchId != null));
    if (!records || needFreshBranchPreview) {
      try {
        const fingerprint = P().previewFingerprint?.();
        // This read runs the preprocess script (e.g. az / aws CLI) and can take minutes: show the elapsed time instead of a silent spinner.
        const t0 = performance.now();
        const live = { lines: [stepLine(t('kit.step.gate.start'))], elapsedMs: 0, timeoutSec: ps.pipeline?.preprocess?.timeoutSec || 0 };
        P().switchPipelineSubTab('logs');
        renderPreprocessLive(live);
        const timer = setInterval(() => { live.elapsedMs = performance.now() - t0; renderPreprocessLive(live); }, 1000);
        let res;
        try {
          res = await api('/api/pipelines/preprocess', {
            method: 'POST',
            signal,
            body: JSON.stringify({ pipeline: ps.pipeline, inlineFiles: window.kitPipeline.inlineFilesToSend() })
          });
        } finally {
          clearInterval(timer);
        }
        if (!res.success) return true; // let the run report the input error
        ps.previewResult = res;
        ps.previewFingerprint = fingerprint;
        ps.previewMode = 'mock';
        ps.previewBranchesStale = false;
        records = res.records;
      } catch (e) {
        if (e.name === 'AbortError') throw e; // Stop pressed while the input was being read
        return true;
      }
    }
    const aiRecords = hasBranches ? records.filter(r => r.branchId && !r.branchSkippedAi) : records;
    if (hasBranches && aiRecords.length === 0) return true;
    const firstAiKey = hasBranches ? (ps.pipeline.branches.find(b => b.enabled !== false && b.profileKey)?.profileKey || '') : ps.pipeline.profileKey;
    const profile = pipelineProfile() || (firstAiKey ? P().getProfileByKey(firstAiKey) : null);
    return confirmEstimate({
      records: aiRecords,
      profile,
      profileKey: hasBranches ? t('pipe.modeBranched') : firstAiKey,
      pipelineName: ps.pipeline.name || ps.pipeline.id,
      mode: 'live'
    });
  }

  async function renderPreviewEstimate() {
    const ps = P()?.state;
    const panel = $('pipeSubPanel-preview')?.querySelector('.panel-card');
    if (!ps || !panel) return;
    let host = $('kitPreviewEstimate');
    if (!host) {
      host = document.createElement('div');
      host.id = 'kitPreviewEstimate';
      host.className = 'kit-est-inline';
      panel.querySelector('.panel-head')?.insertAdjacentElement('afterend', host);
    }
    const records = ps.previewResult?.success ? ps.previewResult.records : null;
    if (!records?.length) { host.innerHTML = ''; return; }
    const hasBranches = Array.isArray(ps.pipeline?.branches) && ps.pipeline.branches.length > 0;
    const aiRecords = hasBranches ? records.filter(r => r.branchId && !r.branchSkippedAi) : records;
    if (hasBranches && aiRecords.length === 0) {
      host.innerHTML = `<div class="kit-hist-hint">${esc(t('pipe.branchSkipBadge'))} (${records.length} / AI calls: 0)</div>`;
      return;
    }
    const firstAiKey = hasBranches ? (ps.pipeline.branches.find(b => b.enabled !== false && b.profileKey)?.profileKey || '') : ps.pipeline.profileKey;
    const profile = pipelineProfile() || (firstAiKey ? P().getProfileByKey(firstAiKey) : null);
    const est = await buildEstimate(aiRecords, profile, firstAiKey, state.mode);
    const label = hasBranches ? t('pipe.modeBranched') : (profile?.name || ps.pipeline.profileKey);
    host.innerHTML = estimateHtml(est,
      t('kit.est.title', { n: est.n, profile: label }),
      t('kit.est.sub', { pipe: ps.pipeline.name || ps.pipeline.id, mode: state.mode === 'live' ? 'Live' : 'Mock' }), false);
    rollAll(host);
  }

  function mountResultsHosts() {
    const card = $('pipeSubPanel-results')?.querySelector('.panel-card');
    if (!card || $('kitHist')) return;
    const summary = $('batchSummaryBar');
    const prog = document.createElement('div');
    prog.id = 'kitRunProgress';
    const hist = document.createElement('div');
    hist.id = 'kitHist';
    const board = document.createElement('div');
    board.id = 'kitBoard';
    summary.insertAdjacentElement('beforebegin', prog);
    summary.insertAdjacentElement('afterend', hist);
    hist.insertAdjacentElement('afterend', board);
  }

  function afterPipelineResults() {
    mountResultsHosts();
    const ps = P()?.state;
    const rr = ps?.runResult;
    const has = !!rr && (run.active || rr.records?.length);
    if (rr?.runId && rr.runId !== afterPipelineResults.counted) { afterPipelineResults.counted = rr.runId; window.refreshReviewBadge?.(); }
    const tools = $('kitResultsTools'), prog = $('kitRunProgress'), board = $('kitBoard'), hist = $('kitHist');
    if (!has) {
      [tools, prog, board, hist].forEach(el => { if (el) el.innerHTML = ''; });
      return;
    }
    if (run.active) {
      $('pipeResultsEmpty')?.classList.add('hidden');
      $('batchResultsWrap')?.classList.toggle('hidden', resultsView === 'board');
    }
    renderResultsTools();
    renderRunProgress();
    const isBoard = resultsView === 'board';
    ['batchResultsWrap', 'pipeResultsToolbar', 'pipeSelectionBar'].forEach(id => { if (isBoard) $(id)?.classList.add('hidden'); });
    if (!isBoard && !run.active) ['batchResultsWrap', 'pipeResultsToolbar'].forEach(id => $(id)?.classList.remove('hidden'));
    if (isBoard) renderBoard(); else board.innerHTML = '';
    if (!run.active) renderHistogram(); else hist.innerHTML = '';
    renderHistToggle();
  }

  // The distribution starts closed; its button sits in the summary row and only when there is something to open.
  function renderHistToggle() {
    const host = $('kitHist'), end = $('batchSummaryBar')?.querySelector('.pipe-summary-end');
    if (!host) return;
    const open = localStorage.getItem('ds.histOpen') === '1';
    host.hidden = !open;
    let btn = $('kitHistToggle');
    if (!end || !host.innerHTML) { btn?.remove(); return; }
    if (!btn) {
      btn = document.createElement('button');
      btn.type = 'button';
      btn.id = 'kitHistToggle';
      btn.className = 'btn btn-default btn-sm';
      btn.setAttribute('aria-controls', 'kitHist');
      btn.addEventListener('click', () => {
        localStorage.setItem('ds.histOpen', localStorage.getItem('ds.histOpen') === '1' ? '0' : '1');
        renderHistToggle();
      });
      end.prepend(btn);
    }
    btn.textContent = t('pipe.histToggle');
    btn.setAttribute('aria-expanded', String(open));
  }

  function renderResultsTools() {
    const host = $('kitResultsTools');
    const rr = P().state.runResult;
    const profile = pipelineProfile();
    const reviewIdx = reviewRecords(rr, profile);
    host.innerHTML = `${segHtml('kitViewSeg', [
      { value: 'table', label: t('kit.view.table') },
      { value: 'board', label: t('kit.view.board') }
    ], resultsView, t('kit.view.aria'))}
      ${!run.active && reviewIdx.length ? `<button type="button" class="kit-pill-btn" id="kitLabOpen">${esc(t('kit.lab.open', { route: reviewRoute(profile?.routes)?.label || 'REVIEW' }))} <span class="kit-key">${reviewIdx.length}</span></button>` : ''}`;
    wireSeg($('kitViewSeg'), v => {
      resultsView = v;
      localStorage.setItem('ds.pipeResultsView', v);
      P().renderPipelineResultsTable();
    });
    $('kitLabOpen')?.addEventListener('click', () => openLabeler(reviewIdx, reviewRoute(profile?.routes)));
  }

  function renderRunProgress() {
    const host = $('kitRunProgress');
    const rr = P().state.runResult;
    const total = run.active ? run.total : (rr.totalRecords || rr.records.length);
    const done = rr.records.length;
    const routes = pipelineProfile()?.routes || [];
    const routeIds = [...routes.map(r => r.id), ...Object.keys(rr.routeCounts || {}).filter(id => !routes.some(r => r.id === id))];
    // Only while running: afterwards the summary row says the same.
    if (!run.active) { host.innerHTML = ''; return; }
    const existing = host.querySelector('.kit-progress');
    if (!existing) {
      host.innerHTML = `<div class="kit-progress" role="status" aria-live="polite">
        <span class="kit-progress-count kit-num"></span>
        <div class="kit-progress-track" role="progressbar" aria-valuemin="0"><i></i></div>
        <div class="kit-progress-routes"></div></div>`;
    }
    const box = host.querySelector('.kit-progress');
    box.querySelector('.kit-progress-count').textContent = t('kit.run.progress', { done, total });
    const bar = box.querySelector('.kit-progress-track');
    bar.setAttribute('aria-valuemax', String(total));
    bar.setAttribute('aria-valuenow', String(done));
    bar.querySelector('i').style.width = `${total ? (done / total) * 100 : 0}%`;
    const chips = box.querySelector('.kit-progress-routes');
    const want = routeIds.filter(id => rr.routeCounts?.[id] || run.active);
    const skipCount = (rr.records || []).filter(r => r.skippedAi && r.status === 'ok').length;
    const unmCount = rr.unmatchedCount || (rr.records || []).filter(r => r.status === 'unmatched').length;
    chips.innerHTML = want.map(id => {
      const r = routeOf(routes, id);
      const sampleRec = !r ? (rr.records || []).find(x => x.execution?.route === id) : null;
      return `<span class="kit-chip" data-tone="${tone(r?.color || sampleRec?.execution?.routeColor)}"><span class="kit-dot"></span>${esc(r?.label || sampleRec?.execution?.routeLabel || id)} <span class="kit-num" data-rid="${esc(id)}">${rr.routeCounts?.[id] || 0}</span></span>`;
    }).join('')
      + (skipCount ? `<span class="kit-chip" data-tone="muted"><span class="kit-dot"></span>${esc(t('pipe.branchSkipBadge'))} <span class="kit-num">${skipCount}</span></span>` : '')
      + (unmCount ? `<span class="kit-chip" data-tone="warn"><span class="kit-dot"></span>${esc(t('pipe.branchUnmatched'))} <span class="kit-num">${unmCount}</span></span>` : '')
      + (rr.errorCount ? `<span class="kit-chip" data-tone="danger">${esc(t('kit.lane.error'))} ${rr.errorCount}</span>` : '');
  }

  function reviewRecords(rr, profile) {
    if (!profile) return [];
    const scoped = scopedPipelineRecords(rr);
    const rv = reviewRoute(profile.routes);
    if (rv) return scoped.filter(x => x.rec.execution?.route === rv.id).map(x => x.idx);
    const th = rr?.threshold ?? profile.threshold ?? 0.75;
    const warn = th - (profile.warnBand ?? 0.15);
    return scoped.filter(x => {
      const p = x.rec.execution?.primaryProbability;
      return p != null && p >= warn && p < th;
    }).map(x => x.idx);
  }

  /* Board: Queued and Working lanes while streaming, then one lane per route in profile order.
     Cards slide from Working into their route lane (FLIP on a spring). */
  const flying = new Set();
  function renderBoard() {
    flying.forEach(a => a.finish());
    const host = $('kitBoard');
    const ps = P().state;
    const rr = ps.runResult;
    const profile = pipelineProfile();
    const routes = profile?.routes || [];
    const scoped = scopedPipelineRecords(rr);
    const recs = rr.records || [];
    const doneIds = new Set(recs.map(r => r.recordId));
    const oldRects = new Map();
    host.querySelectorAll('.kit-bcard[data-rid]').forEach(el => oldRects.set(el.dataset.rid, el.getBoundingClientRect()));
    const scrolls = new Map();
    host.querySelectorAll('.kit-lane').forEach(l => scrolls.set(l.dataset.lane, l.querySelector('.kit-lane-body')?.scrollTop || 0));
    const qName = profile?.primaryQuestion || '';
    const rv = reviewRoute(routes);

    const lanes = [];
    if (run.active) {
      const working = run.working instanceof Set ? run.working : new Set();
      const queued = run.order.filter(o => !doneIds.has(o.recordId) && !working.has(o.recordId));
      lanes.push({ id: '__queued', label: t('kit.lane.queued'), tone: 'muted', cards: queued.slice(0, 8).map(o => ({ kind: 'queued', o })), more: Math.max(0, queued.length - 8), count: queued.length });
      const w = run.order.filter(o => working.has(o.recordId) && !doneIds.has(o.recordId));
      lanes.push({ id: '__working', label: t('kit.lane.working'), tone: 'info', cards: w.slice(0, 8).map(o => ({ kind: 'working', o })), more: Math.max(0, w.length - 8), count: w.length });
    }
    const scopedRouteIds = [...new Set(scoped.map(x => x.rec.execution?.route).filter(Boolean))];
    const ids = [...routes.map(r => r.id), ...scopedRouteIds.filter(id => !routes.some(r => r.id === id))];
    ids.forEach(id => {
      const r = routeOf(routes, id);
      const items = scoped.filter(x => x.rec.execution && x.rec.status === 'ok' && x.rec.execution.route === id);
      lanes.push({ id, label: r?.label || items[0]?.rec.execution?.routeLabel || id, tone: tone(r?.color || items[0]?.rec.execution.routeColor), cards: items.map(x => ({ kind: 'done', ...x })), count: items.length, review: rv?.id === id });
    });
    const skipped = scoped.filter(x => x.rec.skippedAi && x.rec.status === 'ok');
    if (skipped.length) lanes.push({ id: '__skipped_ai', label: t('pipe.branchSkipBadge'), tone: 'muted', cards: skipped.map(x => ({ kind: 'skip', ...x })), count: skipped.length });
    const unmatched = scoped.filter(x => x.rec.status === 'unmatched');
    if (unmatched.length) lanes.push({ id: '__unmatched', label: t('pipe.branchUnmatched'), tone: 'warn', cards: unmatched.map(x => ({ kind: 'unmatched', ...x })), count: unmatched.length });
    const errs = scoped.filter(x => x.rec.status !== 'ok' && x.rec.status !== 'unmatched');
    if (errs.length) lanes.push({ id: '__error', label: t('kit.lane.error'), tone: 'danger', cards: errs.map(x => ({ kind: 'error', ...x })), count: errs.length });

    const showBranchTag = !!(rr.hasBranches && !ps.resultBranchFilter);
    const card = c => {
      if (c.kind === 'queued') {
        return `<div class="kit-bcard" data-rid="${esc(c.o.recordId)}" style="cursor:default"><span class="kit-bcard-title">${esc(c.o.source || c.o.recordId)}</span></div>`;
      }
      if (c.kind === 'working') {
        return `<div class="kit-bcard" data-rid="${esc(c.o.recordId)}" style="cursor:default" aria-busy="true"><span class="kit-bcard-title">${esc(c.o.source || c.o.recordId)}</span>
          <span class="kit-bcard-sub">${esc(t('kit.card.judging'))}</span><div class="kit-bcard-progress"><i></i></div></div>`;
      }
      const ex = c.rec.execution;
      const first = String(c.rec.contextPreview || c.rec.contextText || '').split(/\r?\n/).find(s => s.trim()) || '';
      const sel = ps.selectedRecordIndex === c.idx ? ' is-selected' : '';
      const cardTone = c.kind === 'error' ? 'danger' : c.kind === 'unmatched' ? 'warn' : c.kind === 'skip' ? tone(c.rec.branchColor || 'muted') : tone(ex?.routeColor);
      const branchMeta = showBranchTag && c.rec.branchId
        ? `<span class="badge badge-${esc(c.rec.branchColor || 'info')} kit-bcard-branch" title="${esc(c.rec.branchLabel || c.rec.branchId)}">${esc(c.rec.branchLabel || c.rec.branchId)}</span>`
        : '';
      return `<button type="button" class="kit-bcard${sel}" data-rid="${esc(c.rec.recordId)}" data-idx="${c.idx}" data-tone="${cardTone}">
        <span class="kit-bcard-row">${(c.kind === 'error' || c.kind === 'unmatched') ? '' : '<span class="kit-bcard-check" aria-hidden="true">✓</span>'}<span class="kit-bcard-title" title="${esc(c.rec.source || c.rec.recordId)}">${esc(c.rec.source || c.rec.recordId)}</span></span>
        ${branchMeta}
        <span class="kit-bcard-sub" title="${esc(first)}">${esc((c.kind === 'error' || c.kind === 'unmatched') ? (c.rec.note || c.kind) : first)}</span>
        ${ex ? `<span class="kit-bcard-foot"><span>${esc(ex.primaryQuestion || qName)} <span class="p">${fmtP(ex.primaryProbability)}</span></span><span>${ex.latencyMs} ms</span></span>` : ''}
      </button>`;
    };
    host.innerHTML = `<div class="kit-board" role="list">${lanes.map(l => `
      <section class="kit-lane" data-lane="${esc(l.id)}" data-tone="${l.tone}" role="listitem" aria-label="${esc(`${l.label} ${l.count}`)}">
        <div class="kit-lane-head"><span class="kit-dot"></span><span class="t">${esc(l.label)}</span><span class="n">${l.count}</span></div>
        <div class="kit-lane-body">${l.cards.length ? l.cards.map(card).join('') : `<div class="kit-lane-empty">${esc(t('kit.lane.empty'))}</div>`}
          ${l.more ? `<div class="kit-lane-more">${esc(t('kit.lane.more', { n: l.more }))}</div>` : ''}</div>
        ${l.review && !run.active && l.count ? `<button type="button" class="kit-pill-btn kit-lane-action" data-lab="${esc(l.id)}">${esc(t('kit.lane.label', { n: l.count }))}</button>` : ''}
      </section>`).join('')}</div>`;
    host.querySelectorAll('.kit-lane').forEach(l => { const b = l.querySelector('.kit-lane-body'); if (b) b.scrollTop = scrolls.get(l.dataset.lane) || 0; });
    host.querySelectorAll('.kit-bcard[data-idx]').forEach(b => b.addEventListener('click', () => {
      const idx = Number(b.dataset.idx);
      const laneIdx = [...(b.closest('.kit-lane')?.querySelectorAll('.kit-bcard[data-idx]') || [])].map(x => Number(x.dataset.idx));
      P().selectPipelineRecord(idx);
      P().openPipelineRecordDetail?.(idx, laneIdx);
    }));
    host.querySelectorAll('[data-lab]').forEach(b => b.addEventListener('click', () => {
      const id = b.dataset.lab;
      const idx = scoped.filter(x => x.rec.execution?.route === id).map(x => x.idx);
      openLabeler(idx, routeOf(routes, id));
    }));
    if (reduced()) return;
    const easing = springEasing();
    host.querySelectorAll('.kit-bcard[data-rid]').forEach(el => {
      const old = oldRects.get(el.dataset.rid);
      if (!old) {
        if (oldRects.size || run.active) el.animate([{ opacity: 0, transform: 'translateY(6px) scale(0.96)' }, { opacity: 1, transform: 'none' }], { duration: SPRING_MS, easing });
        return;
      }
      const now = el.getBoundingClientRect();
      const dx = old.left - now.left, dy = old.top - now.top;
      if (Math.abs(dx) < 1 && Math.abs(dy) < 1) return;
      if (Math.abs(dx) < 4) {
        el.animate([{ transform: `translate(0, ${dy}px)` }, { transform: 'none' }], { duration: SPRING_MS, easing });
        return;
      }
      /* Lanes scroll and clip, so a card that changes lane flies as a fixed clone above the board. */
      const ghost = el.cloneNode(true);
      Object.assign(ghost.style, { position: 'fixed', left: `${now.left}px`, top: `${now.top}px`, width: `${now.width}px`, height: `${now.height}px`, margin: '0', zIndex: '60', pointerEvents: 'none', boxShadow: 'var(--shadow-float)' });
      ghost.removeAttribute('data-rid');
      document.body.appendChild(ghost);
      el.style.visibility = 'hidden';
      const anim = ghost.animate([
        { transform: `translate(${dx}px, ${dy}px) scale(1)` },
        { transform: `translate(${dx * 0.5}px, ${dy * 0.5 - 10}px) scale(1.03)`, offset: 0.45 },
        { transform: 'none' }
      ], { duration: SPRING_MS + 120, easing });
      const end = () => { ghost.remove(); el.style.visibility = ''; flying.delete(anim); };
      flying.add(anim);
      anim.onfinish = end;
      anim.oncancel = end;
    });
  }

  /* ======================================================================
     #11 Histogram range — two handles (warn boundary, threshold) over the run's own distribution; the routes
     each setting would give come from /api/gate-preview, so compound and choice conditions count right.
     ====================================================================== */
  const hist = { runId: null, lo: 0.6, hi: 0.75, base: null, outcomes: null, seq: 0, timer: 0 };

  function renderHistogram() {
    const host = $('kitHist');
    const ps = P().state;
    const rr = ps.runResult;
    const profile = pipelineProfile();
    const scoped = scopedPipelineRecords(rr).map(x => ({ rec: x.rec, i: x.idx }));
    const items = scoped.filter(x => x.rec.execution?.primaryProbability != null && x.rec.status === 'ok');
    if (rr?.hasBranches && !profile && items.length >= 3) {
      host.innerHTML = `<div class="kit-hist-hint">${esc(t('pipe.kitHistPickBranch'))}</div>`;
      return;
    }
    const q = primaryQuestion(profile);
    if (!profile || (q && q.kind !== 'boolean') || items.length < 3) { host.innerHTML = ''; return; }
    const activeBranchKey = activePipelineBranchProfileKey();
    const bSum = rr?.hasBranches && ps.resultBranchFilter
      ? (rr.branchSummaries || []).find(s => (s.branchId || '').toLowerCase() === ps.resultBranchFilter.toLowerCase())
      : null;
    const th = Number(bSum?.threshold ?? rr.threshold ?? profile.threshold ?? 0.75);
    const wb = Number(profile.warnBand ?? 0.15);
    const key = `${rr.runId || ''}|${ps.resultBranchFilter || ''}|${items.length}`;
    if (hist.runId !== key) {
      Object.assign(hist, { runId: key, lo: clamp(th - wb, 0, th), hi: th, base: { lo: clamp(th - wb, 0, th), hi: th }, outcomes: null });
    }
    const routes = profile.routes || [];
    const outcomeFor = x => hist.outcomes?.get(x.i) || { routeId: x.rec.execution.route, routeColor: x.rec.execution.routeColor };
    const BINS = 20;
    const bins = Array.from({ length: BINS }, () => new Map());
    items.forEach(x => {
      const b = Math.min(BINS - 1, Math.floor(clamp(x.rec.execution.primaryProbability, 0, 1) * BINS));
      const o = outcomeFor(x);
      bins[b].set(o.routeId, (bins[b].get(o.routeId) || 0) + 1);
    });
    const maxBin = Math.max(1, ...bins.map(m => [...m.values()].reduce((a, v) => a + v, 0)));
    const counts = {};
    let changed = 0;
    items.forEach(x => {
      const o = outcomeFor(x);
      counts[o.routeId] = (counts[o.routeId] || 0) + 1;
      if (o.routeId !== x.rec.execution.route) changed++;
    });
    const moved = Math.abs(hist.lo - hist.base.lo) > 1e-9 || Math.abs(hist.hi - hist.base.hi) > 1e-9;
    const canApply = moved && state.doc && state.doc.profileKey === activeBranchKey;
    const ord = [...routes.map(r => r.id), ...Object.keys(counts).filter(id => !routes.some(r => r.id === id))];
    const firstRender = !host.querySelector('.kit-hist');
    const above = v => items.filter(x => x.rec.execution.primaryProbability >= v).length;
    host.innerHTML = `
      <section class="kit-card kit-hist" aria-labelledby="kitHistTitle">
        <div class="kit-hist-top">
          <div><div class="kit-card-title" style="margin:0" id="kitHistTitle">${esc(t('kit.hist.title', { q: profile.primaryQuestion || '' }))}</div>
            <div class="kit-score-sub">${esc(t('kit.hist.sub', { n: items.length }))}</div></div>
          <div class="kit-hist-range">${fmtP(hist.lo)} – ${fmtP(hist.hi)}<small>warn – threshold</small></div>
        </div>
        <div class="kit-hist-plot" role="img" aria-label="${esc(t('kit.hist.img', { n: items.length, w: fmtP(hist.lo), th: fmtP(hist.hi) }))}">
          ${bins.map((m, bi) => {
            const total = [...m.values()].reduce((a, v) => a + v, 0);
            const mid = (bi + 0.5) / BINS;
            const inBand = mid >= hist.lo && mid < hist.hi;
            const segs = ord.filter(id => m.get(id)).map(id => `<i data-tone="${tone(routeOf(routes, id)?.color)}" style="height:${(m.get(id) / total) * 100}%"></i>`).join('');
            return `<span class="kit-hist-bar${total ? '' : ' is-empty'}" style="height:${total ? Math.max(4, (total / maxBin) * 100) : 3}%;opacity:${inBand || !total ? 1 : 0.72};${firstRender ? `animation-delay:${bi * 18}ms` : 'animation:none'}" title="${(bi / BINS).toFixed(2)}–${((bi + 1) / BINS).toFixed(2)}: ${total}">${segs}</span>`;
          }).join('')}
        </div>
        <div class="kit-hist-slider">
          <div class="rail"></div>
          <div class="sel" style="left:${hist.lo * 100}%;width:${(hist.hi - hist.lo) * 100}%"></div>
          <button type="button" class="kit-thumb" data-h="lo" role="slider" aria-label="${esc(t('kit.hist.min'))}" aria-valuemin="0" aria-valuemax="${hist.hi}" aria-valuenow="${hist.lo}"
            aria-valuetext="${esc(t('kit.hist.valuetext', { v: fmtP(hist.lo), n: above(hist.lo) }))}" style="left:${hist.lo * 100}%"></button>
          <button type="button" class="kit-thumb" data-h="hi" role="slider" aria-label="${esc(t('kit.hist.max'))}" aria-valuemin="${hist.lo}" aria-valuemax="0.99" aria-valuenow="${hist.hi}"
            aria-valuetext="${esc(t('kit.hist.valuetext', { v: fmtP(hist.hi), n: above(hist.hi) }))}" style="left:${hist.hi * 100}%"></button>
        </div>
        <div class="kit-hist-axis"><span>0</span><span>0.5</span><span>1</span></div>
        <div class="kit-hist-foot">
          ${ord.filter(id => counts[id]).map(id => { const r = routeOf(routes, id); return `<span class="kit-chip" data-tone="${tone(r?.color)}"><span class="kit-dot"></span>${esc(r?.label || id)} <span class="kit-num">${counts[id]}</span></span>`; }).join('')}
          <span class="changed">${moved ? t('kit.hist.changed', { n: changed }) : esc(t('kit.hist.same'))}</span>
          ${moved ? `<button type="button" class="kit-pill-btn" data-hist="reset">${esc(t('kit.hist.reset'))}</button>` : ''}
          ${canApply ? `<button type="button" class="kit-pill-btn is-primary" data-hist="apply">${esc(t('kit.hist.apply'))}</button>` : ''}
        </div>
      </section>`;
    wireHistogram(host, items, profile);
  }

  function wireHistogram(host, items, profile) {
    const slider = host.querySelector('.kit-hist-slider');
    const setVal = (which, v, commit) => {
      v = Math.round(clamp(v, 0, 0.99) * 100) / 100;
      if (which === 'lo') hist.lo = clamp(v, Math.max(0, hist.hi - 0.45), hist.hi);
      else hist.hi = clamp(v, Math.max(hist.lo, 0.05), Math.min(0.99, hist.lo + 0.45));
      // live update of handle and band without a full re-render while dragging
      host.querySelector('.sel').style.left = `${hist.lo * 100}%`;
      host.querySelector('.sel').style.width = `${(hist.hi - hist.lo) * 100}%`;
      host.querySelector('[data-h="lo"]').style.left = `${hist.lo * 100}%`;
      host.querySelector('[data-h="hi"]').style.left = `${hist.hi * 100}%`;
      host.querySelector('.kit-hist-range').firstChild.textContent = `${fmtP(hist.lo)} – ${fmtP(hist.hi)}`;
      clearTimeout(hist.timer);
      hist.timer = setTimeout(() => previewGate(items, profile, which), commit ? 0 : 140);
    };
    host.querySelectorAll('.kit-thumb').forEach(th => {
      const which = th.dataset.h;
      th.addEventListener('pointerdown', e => {
        e.preventDefault();
        th.setPointerCapture(e.pointerId);
        th.focus();
        const rect = slider.getBoundingClientRect();
        const move = ev => setVal(which, (ev.clientX - rect.left) / rect.width, false);
        const up = ev => { th.removeEventListener('pointermove', move); th.removeEventListener('pointerup', up); setVal(which, (ev.clientX - rect.left) / rect.width, true); };
        th.addEventListener('pointermove', move);
        th.addEventListener('pointerup', up);
      });
      th.addEventListener('keydown', e => {
        const cur = which === 'lo' ? hist.lo : hist.hi;
        const step = e.shiftKey ? 0.1 : 0.01;
        let v = null;
        if (e.key === 'ArrowRight' || e.key === 'ArrowUp') v = cur + step;
        if (e.key === 'ArrowLeft' || e.key === 'ArrowDown') v = cur - step;
        if (e.key === 'PageUp') v = cur + 0.1;
        if (e.key === 'PageDown') v = cur - 0.1;
        if (e.key === 'Home') v = 0;
        if (e.key === 'End') v = 1;
        if (v == null) return;
        e.preventDefault();
        setVal(which, v, false);
      });
    });
    host.querySelector('[data-hist="reset"]')?.addEventListener('click', () => {
      hist.lo = hist.base.lo; hist.hi = hist.base.hi; hist.outcomes = null; renderHistogram();
    });
    host.querySelector('[data-hist="apply"]')?.addEventListener('click', () => {
      const th = hist.hi, wb = Math.round((hist.hi - hist.lo) * 100) / 100;
      if (typeof applyThresholdPreset === 'function') applyThresholdPreset(th, wb);
      showToast(t('kit.hist.applied', { th: fmtP(th), w: fmtP(hist.lo) }));
      hist.base = { lo: hist.lo, hi: hist.hi };
      renderHistogram();
    });
  }

  async function previewGate(items, profile, focusWhich) {
    const seq = ++hist.seq;
    const draft = { ...profile, threshold: hist.hi, warnBand: Math.round((hist.hi - hist.lo) * 1000) / 1000 };
    try {
      const rows = await api('/api/gate-preview', {
        method: 'POST',
        body: JSON.stringify({ profile: draft, savedThreshold: hist.base.hi, savedWarnBand: hist.base.hi - hist.base.lo, rows: items.map(x => ({ answers: x.rec.execution.answers || [], test: null, inputValues: x.rec.execution.inputValues || null })) })
      });
      if (seq !== hist.seq) return;
      hist.outcomes = new Map(items.map((x, k) => [x.i, rows[k]?.outcome || { routeId: x.rec.execution.route, routeColor: x.rec.execution.routeColor }]));
    } catch (e) {
      if (seq !== hist.seq) return;
      hist.outcomes = null;
    }
    renderHistogram();
    $('kitHist')?.querySelector(`.kit-thumb[data-h="${focusWhich}"]`)?.focus();
  }

  /* ======================================================================
     #1 Dataset labeler — one record at a time; 1 right, 2 wrong (pick the right route), 3 skip, Z undo.
     Cards fly right, left or up on a spring; a split bar counts the labels; a summary closes the set.
     ====================================================================== */
  const lab = { items: [], labels: [], pos: 0, picking: false, route: null, profileKey: '', profile: null };

  function openLabeler(indices, route) {
    const ps = P().state;
    const recs = ps.runResult?.records || [];
    lab.items = indices.map(i => recs[i]).filter(Boolean);
    lab.labels = [];
    lab.pos = 0;
    lab.picking = false;
    lab.route = route;
    lab.profileKey = activePipelineBranchProfileKey() || lab.items[0]?.profileKey || lab.items[0]?.execution?.profileKey || ps.pipeline.profileKey;
    lab.profile = pipelineProfile() || (lab.profileKey ? P().getProfileByKey(lab.profileKey) : null);
    const m = ensureModal('kitLabelModal');
    const dlg = m.querySelector('.modal-dialog');
    dlg.style.maxWidth = '620px';
    dlg.setAttribute('aria-label', t('kit.lab.title', { route: route?.label || 'REVIEW' }));
    openKitModal(m);
    renderLabeler(true);
  }

  function labelCounts() {
    const c = { good: 0, bad: 0, skip: 0 };
    lab.labels.forEach(l => { c[l.label]++; });
    return c;
  }

  function renderLabeler(focus) {
    const m = $('kitLabelModal');
    const body = m.querySelector('.modal-body');
    const n = lab.items.length;
    const c = labelCounts();
    const routes = lab.profile?.routes || [];
    const top = lab.items[lab.pos];
    const done = lab.pos >= n;
    const card = (rec, cls) => {
      if (!rec) return '';
      const ex = rec.execution || {};
      return `<article class="kit-lab-card ${cls}" ${cls ? 'aria-hidden="true"' : `aria-label="${esc(t('kit.lab.item', { i: lab.pos + 1, n }))}"`}>
        <div class="kit-lab-meta"><span class="src" title="${esc(rec.source)}">${esc(rec.source || rec.recordId)}</span>
          <span class="kit-chip" data-tone="${tone(ex.routeColor)}"><span class="kit-dot"></span>${esc(ex.routeLabel || ex.route || '-')} · ${fmtP(ex.primaryProbability)}</span></div>
        <span class="kit-lab-label">${esc(t('kit.lab.input'))}</span>
        <pre class="kit-lab-input">${esc(rec.contextText || rec.contextPreview || '')}</pre>
        <div class="kit-lab-answers">${(ex.answers || []).slice(0, 4).map(a => `<span class="kit-chip" data-tone="muted">${esc(a.name)} ${esc(a.kind === 'boolean' ? fmtP(a.probability) : a.value || a.level || '')}</span>`).join('')}</div>
        ${!cls && lab.picking ? `<div class="kit-lab-pick" role="group" aria-label="${esc(t('kit.lab.pick'))}"><span>${esc(t('kit.lab.pick'))}</span>
          ${routes.filter(r => r.id !== ex.route).map((r, k) => `<button type="button" class="kit-pill-btn" data-route="${esc(r.id)}"><span class="kit-key">${k + 1}</span>${esc(r.label || r.id)}</button>`).join('')}</div>` : ''}
      </article>`;
    };
    const flex = v => `flex-grow:${v}`;
    body.innerHTML = `
      <div class="kit-lab" id="kitLab" tabindex="-1" aria-describedby="kitLabHint">
        <div class="kit-lab-top">
          <div><h3>${esc(t('kit.lab.title', { route: lab.route?.label || 'REVIEW' }))}</h3><p id="kitLabHint">${esc(t('kit.lab.hint'))}</p></div>
          <div style="display:flex;align-items:center;gap:10px"><span class="kit-lab-count kit-num">${Math.min(lab.pos + (done ? 0 : 1), n)} <span>/ ${n}</span></span>
            <button type="button" class="icon-btn" data-lab="close" aria-label="${esc(t('kit.grid.close'))}">✕</button></div>
        </div>
        <div class="kit-split" aria-hidden="true"><i class="g" style="${flex(c.good)}"></i><i class="b" style="${flex(c.bad)}"></i><i class="s" style="${flex(c.skip)}"></i><i class="r" style="${flex(n - lab.labels.length)}"></i></div>
        <div class="kit-lab-stack">
          ${!n ? `<div class="kit-lab-empty">${esc(t('kit.lab.empty'))}</div>` : done ? `
            <div class="kit-lab-done"><span class="ok" aria-hidden="true">✓</span><h4>${esc(t('kit.lab.done', { n }))}</h4>
              <p>${esc(t('kit.lab.counts', { g: c.good, b: c.bad, s: c.skip }))}</p>
              <div class="row">
                <button type="button" class="kit-pill-btn" data-lab="again">↺ ${esc(t('kit.lab.again'))}</button>
                <button type="button" class="kit-pill-btn is-primary" data-lab="add" ${c.good + c.bad ? '' : 'disabled'}>${esc(t('kit.lab.add', { n: c.good + c.bad }))}</button>
              </div></div>`
            : `${card(lab.items[lab.pos + 2], 'peek2')}${card(lab.items[lab.pos + 1], 'peek1')}${card(top, '')}`}
        </div>
        <div class="kit-lab-actions">
          <button type="button" class="kit-pill-btn" data-lab="undo" aria-label="${esc(t('kit.lab.undo'))}" title="${esc(t('kit.lab.undo'))} (Z)" ${lab.labels.length ? '' : 'disabled'}>↶</button>
          <span class="spacer"></span>
          <button type="button" class="kit-pill-btn" data-lab="good" aria-keyshortcuts="1" ${done || !n ? 'disabled' : ''}>${esc(t('kit.lab.good'))} <span class="kit-key">1</span></button>
          <button type="button" class="kit-pill-btn" data-lab="bad" aria-keyshortcuts="2" ${done || !n ? 'disabled' : ''}>${esc(t('kit.lab.bad'))} <span class="kit-key">2</span></button>
          <button type="button" class="kit-pill-btn" data-lab="skip" aria-keyshortcuts="3" ${done || !n ? 'disabled' : ''}>${esc(t('kit.lab.skip'))} <span class="kit-key">3</span></button>
        </div>
        <div class="kit-sr" role="status" aria-live="polite">${esc(t('kit.lab.status', { i: lab.labels.length, n }))}</div>
      </div>`;
    const root = $('kitLab');
    root.querySelectorAll('[data-lab]').forEach(b => b.addEventListener('click', () => labAction(b.dataset.lab)));
    root.querySelectorAll('[data-route]').forEach(b => b.addEventListener('click', () => commitLabel('bad', b.dataset.route)));
    root.addEventListener('keydown', onLabKey);
    if (focus) root.focus();
  }

  function onLabKey(e) {
    if (e.target.matches('input, textarea, select')) return;
    const k = e.key.toLowerCase();
    if (lab.picking) {
      const routes = (lab.profile?.routes || []).filter(r => r.id !== lab.items[lab.pos]?.execution?.route);
      const n = Number(k);
      if (n >= 1 && n <= routes.length) { e.preventDefault(); commitLabel('bad', routes[n - 1].id); return; }
      if (k === 'escape') { e.preventDefault(); e.stopPropagation(); lab.picking = false; renderLabeler(true); return; }
      return;
    }
    if (k === '1') { e.preventDefault(); labAction('good'); }
    else if (k === '2') { e.preventDefault(); labAction('bad'); }
    else if (k === '3') { e.preventDefault(); labAction('skip'); }
    else if (k === 'z' || k === 'backspace') { e.preventDefault(); labAction('undo'); }
  }

  function labAction(a) {
    if (a === 'close') { closeKitModal($('kitLabelModal')); return; }
    if (a === 'again') { lab.labels = []; lab.pos = 0; renderLabeler(true); return; }
    if (a === 'add') { addLabelledTests(); return; }
    if (a === 'undo') { undoLabel(); return; }
    if (lab.pos >= lab.items.length) return;
    if (a === 'bad') {
      const others = (lab.profile?.routes || []).filter(r => r.id !== lab.items[lab.pos]?.execution?.route);
      if (others.length === 1) { commitLabel('bad', others[0].id); return; }
      lab.picking = true;
      renderLabeler(true);
      return;
    }
    commitLabel(a, null);
  }

  function flyKeyframes(label, back = false) {
    const to = label === 'good' ? 'translate(115%, -12px) rotate(9deg)' : label === 'bad' ? 'translate(-115%, -12px) rotate(-9deg)' : 'translate(0, -70%) scale(0.92)';
    const frames = [{ transform: 'none', opacity: 1 }, { transform: to, opacity: 0 }];
    return back ? frames.reverse() : frames;
  }

  function commitLabel(label, expectedRoute) {
    const rec = lab.items[lab.pos];
    if (!rec) return;
    lab.picking = false;
    lab.labels.push({ rec, label, expectedRoute: label === 'good' ? rec.execution?.route : expectedRoute });
    const topCard = $('kitLab')?.querySelector('.kit-lab-card:not(.peek1):not(.peek2)');
    const advance = () => { lab.pos++; renderLabeler(true); };
    if (!topCard || reduced()) {
      if (topCard) topCard.animate([{ opacity: 1 }, { opacity: 0 }], { duration: 150 }).onfinish = advance; else advance();
      return;
    }
    // the cards behind step forward while the top one flies off
    $('kitLab').querySelector('.peek1')?.setAttribute('style', 'transform:none;opacity:1');
    $('kitLab').querySelector('.peek2')?.setAttribute('style', 'transform:translateY(8px) scale(0.96);opacity:0.55');
    topCard.animate(flyKeyframes(label), { duration: 360, easing: 'cubic-bezier(0.4, 0, 1, 1)', fill: 'forwards' }).onfinish = advance;
  }

  function undoLabel() {
    const last = lab.labels.pop();
    if (!last) return;
    lab.pos = Math.max(0, lab.pos - 1);
    lab.picking = false;
    renderLabeler(true);
    const topCard = $('kitLab')?.querySelector('.kit-lab-card:not(.peek1):not(.peek2)');
    if (topCard && !reduced()) topCard.animate(flyKeyframes(last.label, true), { duration: SPRING_MS, easing: springEasing() });
  }

  async function addLabelledTests() {
    const picked = lab.labels.filter(l => l.label !== 'skip' && l.expectedRoute);
    if (picked.length && await addCases(lab.profileKey, picked, lab.profile?.name)) closeKitModal($('kitLabelModal'));
  }

  // Test cases of judged records, numbered after those there are. Also used by the Use side (use.js).
  function makeCases(cases, picked) {
    let max = 0;
    cases.forEach(c => { const m = /^TC-(\d+)$/.exec(c.id || ''); if (m) max = Math.max(max, Number(m[1])); });
    return picked.map((l, k) => ({
      id: `TC-${String(max + k + 1).padStart(2, '0')}`,
      name: `Review: ${String(l.rec.source || l.rec.recordId).split(/[\\/]/).pop()}`,
      caller: 'Review labeler',
      contextKind: l.rec.contextKind || 'text',
      contextText: l.rec.contextText || l.rec.contextPreview || '',
      expectedRoute: l.expectedRoute,
      mockAnswers: l.rec.execution?.answers?.length ? l.rec.execution.answers : null
    }));
  }

  // Also used by the review inbox (reviews.js). picked: [{ rec, expectedRoute }]
  async function addCases(key, picked, profileName) {
    const mk = cases => makeCases(cases, picked);
    const name = profileName || key;
    try {
      if (state.doc && state.doc.profileKey === key) {
        const cases = state.doc.testSuite.cases;
        cases.push(...mk(cases));
        markDirty(true);
        const cnt = $('tabTestCount');
        if (cnt) cnt.textContent = String(cases.length);
        if (typeof renderQuickTestButtons === 'function') renderQuickTestButtons();
        if (typeof renderTestCasesTable === 'function') renderTestCasesTable();
        showToast(t('kit.lab.addedOpen', { n: picked.length, profile: name }));
      } else {
        const doc = await api(`/api/profiles/${encodeURIComponent(key).replace(/%2F/g, '/')}`);
        const suite = doc.testSuite || { profileId: doc.profile?.id, cases: [] };
        suite.cases = suite.cases || [];
        suite.cases.push(...mk(suite.cases));
        await api(`/api/tests/${encodeURIComponent(key).replace(/%2F/g, '/')}`, { method: 'PUT', body: JSON.stringify(suite) });
        P().state.profileCache?.delete?.(key);
        showToast(t('kit.lab.addedSaved', { n: picked.length, profile: name }));
      }
      return true;
    } catch (e) {
      showToast(t('kit.lab.addFailed', { msg: e.message }), true);
      return false;
    }
  }

  /* ---------- wiring into app.js (global functions are wrapped, not edited) ---------- */
  const wrap = (name, after) => {
    const orig = window[name];
    if (typeof orig !== 'function') return;
    window[name] = function (...args) {
      const out = orig.apply(this, args);
      try { after(out, ...args); } catch (e) { console.warn(`[kit] ${name}`, e); }
      return out;
    };
  };
  wrap('renderVerdict', (_, exec) => { renderConfidence(exec); });
  wrap('renderTestCasesTable', () => { renderTestsInsights(); if (grid.open) renderEvalGrid(); });
  wrap('setMode', () => { renderRepeatControls(); });
  wrap('selectProfile', () => { rep.runs = []; renderAttempts(); renderRepeatControls(); grid.open = false; renderEvalGrid(); });
  wrap('rerenderForLanguage', () => {
    renderRepeatControls();
    renderAttempts();
    lastConfExec = null;
    if (typeof renderExecutionSummary === 'function' && state.doc) renderExecutionSummary();
    renderTestsInsights();
    renderEvalGrid();
    if (P()?.state?.runResult) P().renderPipelineResultsTable();
    renderPreviewEstimate();
    if ($('kitLabelModal') && !$('kitLabelModal').classList.contains('hidden')) renderLabeler(false);
  });

  Object.assign(window, {
    kitFmtDuration: fmtDuration,
    kitAfterPipelineResults: afterPipelineResults,
    kitAfterPreprocess: renderPreviewEstimate,
    kitAddCases: addCases,
    kitMakeCases: makeCases,
    kitRunPipelineStream: runPipelineStream,
    kitGateLiveRun: gateLiveRun
  });

  function init() {
    mountRepeatControls();
    mountTestsInsights();
    renderTestsInsights();
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init); else init();
})();
