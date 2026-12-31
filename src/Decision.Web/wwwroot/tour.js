/* Decision Studio — guided tour.
   A spotlight walks through the main areas of the GUI. It starts by itself on the first visit and can be
   reopened from the sidebar ("Guided tour"). Steps whose target is not on screen (no profiles yet, narrow
   window, ...) are skipped. The view, profile tab and sidebar state are put back when the tour ends.
   Loaded after app.js and pipeline.js; uses their globals (state, navigateTo, switchMode, t). */
(function () {
  'use strict';

  const SEEN_KEY = 'decision.tourSeen';

  /* ---------- strings ---------- */
  Object.assign(I18N.en, {
    'tour.next': 'Next',
    'tour.back': 'Back',
    'tour.skip': 'Skip tour',
    'tour.done': 'Done',
    'tour.start': 'Start tour',
    'tour.later': 'Not now',
    'tour.count': '{n} / {total}',
    'tour.keys': '← → to move · Esc to close',
    'tour.welcome.title': 'Welcome to Decision Studio',
    'tour.welcome.body': 'Let AI sort and check your files and messages. You build the flow, called a <b>pipeline</b>, try it and run it, all from one screen.<br>This tour shows the main areas in about a minute.',
    'tour.home.title': 'Start here with the AI',
    'tour.home.body': 'Write what you want to sort or check. The AI asks a few questions, builds it with you and lets you try a few records. You do not need to know the screens that follow.',
    'tour.view.title': 'Pipelines and profiles',
    'tour.view.body': 'A <b>pipeline</b> is the whole flow: it reads the input, judges it and runs the follow-up actions.<br>A <b>profile</b> is the judging rule used inside it: questions for the AI and the routes its answers lead to.',
    'tour.tree.title': 'Profile list',
    'tour.tree.body': 'Profiles are grouped in folders. Click one to open it. <kbd>Ctrl</kbd>+<kbd>K</kbd> jumps to the search box, and <b>+</b> creates a new profile.',
    'tour.tabs.title': 'Five tabs per profile',
    'tour.tabs.body': '<b>Try</b> runs one input, <b>Edit</b> changes questions and routes, <b>Tests</b> holds the unit tests, <b>History</b> lists past runs, and <b>JSON</b> shows the raw definition.',
    'tour.flow.title': 'Decision flow',
    'tour.flow.body': 'Questions on the left, routes on the right. Routes are checked from the top and the first match wins.<br>Drag the <b>threshold</b> slider to see right away how the routes change.',
    'tour.try.title': 'Try an input',
    'tour.try.body': 'Paste text or JSON and press <b>Run</b> (<kbd>Ctrl</kbd>+<kbd>Enter</kbd>). The chosen route, the AI\'s answers and the reasons appear next to the flow.',
    'tour.mode.title': 'Mock and Live',
    'tour.mode.body': '<b>Mock</b> uses the answers written in the tests, so it is free and instant. <b>Live</b> asks the real model (GitHub Copilot, Jev, OpenAI or Microsoft Foundry) and uses quota.',
    'tour.tests.title': 'Run the tests',
    'tour.tests.body': 'Runs every test case of this profile (<kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>Enter</kbd>) and reports PASS / WARN / FAIL. The menu next to it reruns failed cases or all profiles.',
    'tour.editor.title': 'Edit the profile',
    'tour.editor.body': 'Set the questions (yes/no, choice, score), the routes and their conditions, the threshold and the escalation to a stronger model. The flow follows every change.',
    'tour.save.title': 'Save',
    'tour.save.body': 'Edits stay as a draft until you save (<kbd>Ctrl</kbd>+<kbd>S</kbd>). Profiles are plain JSON files under <code>profiles/</code>.',
    'tour.chat.title': 'AI chat',
    'tour.chat.body': 'Ask in plain words to create or change a profile or pipeline (<kbd>Ctrl</kbd>+<kbd>J</kbd>). The AI proposes a change; you review the diff before it reaches the editor.',
    'tour.pipeline.title': 'Pipelines',
    'tour.pipeline.body': 'Connect input (folders, files, scripts), preprocessing, the decision and follow-up actions into one flow. Pipelines can run on a schedule and wait for approval.',
    'tour.nav.title': 'History and integration',
    'tour.nav.body': (typeof IS_MAC !== 'undefined' && IS_MAC)
      ? 'See every run, connect Claude Code or GitHub Copilot through MCP, and open the full manual (Help → Manual).'
      : 'See every run, connect Claude Code or GitHub Copilot through MCP, and open the full manual (<kbd>F1</kbd>).',
    'tour.hello.title': 'Welcome to Decision Studio',
    'tour.hello.body': 'Let the AI read a pile of comments, inquiries or documents and answer your questions about each one.<br>Here are the places to know first. It takes about 30 seconds.',
    'tour.drop.title': 'Put your files here',
    'tour.drop.body': 'Excel, CSV or documents. Then write what you want to know, one question per line. No row is sent until you have seen what goes.',
    'tour.samples.title': 'Not sure yet? Try the sample data',
    'tour.samples.body': 'Hundreds of made-up comments and inquiries are included. Opening one does not start the check yet.',
    'tour.ask.title': 'Build it properly',
    'tour.ask.body': 'For work you repeat, build a flow together with the AI, or start from a list people have already judged.',
    'tour.places.title': 'What you make is kept here',
    'tour.places.body': '<b>Pipelines</b> are the checks you run. <b>Profiles</b> are the judging rules they use. You only need to open <b>Profiles</b> to adjust the rules in detail.',
    'tour.finish.title': 'You are ready',
    'tour.finish.body': 'Start with a sample, or write your own goal. For the detailed screens, open <b>Profiles</b> and choose <b>Guided tour</b> from <b>?</b>.',
    'tour.end.title': 'You are ready',
    'tour.end.body': 'Open a sample pipeline to start. You can replay this tour from <b>?</b> at any time.'
  });

  Object.assign(I18N.ja, {
    'tour.next': '次へ',
    'tour.back': '戻る',
    'tour.skip': 'ツアーを終了',
    'tour.done': '完了',
    'tour.start': 'ツアーを始める',
    'tour.later': 'あとで',
    'tour.count': '{n} / {total}',
    'tour.keys': '← → で移動 · Esc で閉じる',
    'tour.welcome.title': 'Decision Studio へようこそ',
    'tour.welcome.body': 'ファイルや文章の仕分け・チェックを AI に任せる流れ (<b>パイプライン</b>) を作り、試し、実行するまでを 1 つの画面で行えます。<br>主な場所を 1 分ほどで案内します。',
    'tour.home.title': 'まずはここから AI と作る',
    'tour.home.body': '仕分け・チェックしたいことを書くと、AI が質問しながら一緒に作り、数件で試せます。この先の画面を覚えなくても始められます。',
    'tour.view.title': 'パイプラインとプロファイル',
    'tour.view.body': '<b>パイプライン</b>は、入力の読み込みから判定、後続処理までの流れ全体です。<br><b>プロファイル</b>はその中で使う判定のルールです。AI への設問と、回答に応じた分岐ルートを持ちます。',
    'tour.tree.title': 'プロファイル一覧',
    'tour.tree.body': 'プロファイルはフォルダで整理されています。クリックで開きます。<kbd>Ctrl</kbd>+<kbd>K</kbd> で検索欄へ移動し、<b>+</b> で新規作成します。',
    'tour.tabs.title': 'プロファイルの 5 つのタブ',
    'tour.tabs.body': '<b>試す</b>で 1 件を判定し、<b>編集</b>で設問とルートを変え、<b>テスト</b>で単体テストを管理します。<b>履歴</b>は過去の実行、<b>JSON</b> は定義そのものです。',
    'tour.flow.title': '判定フロー',
    'tour.flow.body': '左が設問、右が分岐ルートです。ルートは上から評価され、最初に一致したものが採用されます。<br><b>しきい値</b>のスライダーを動かすと、分岐の変化をその場で確かめられます。',
    'tour.try.title': '入力を試す',
    'tour.try.body': 'テキストか JSON を貼り付けて<b>実行</b>します (<kbd>Ctrl</kbd>+<kbd>Enter</kbd>)。採用ルート、AI の回答と理由がフローの横に出ます。',
    'tour.mode.title': 'Mock と Live',
    'tour.mode.body': '<b>Mock</b> はテストに書いた回答を使うので、無料ですぐ結果が出ます。<b>Live</b> は実際のモデル (GitHub Copilot、Jev、OpenAI、Microsoft Foundry のいずれか) に問い合わせ、利用枠を消費します。',
    'tour.tests.title': 'テストを実行',
    'tour.tests.body': 'このプロファイルの全テストケースを実行し (<kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>Enter</kbd>)、PASS / WARN / FAIL を表示します。横のメニューから失敗分だけ、または全プロファイルを再実行できます。',
    'tour.editor.title': 'プロファイルを編集',
    'tour.editor.body': '設問 (はい/いいえ・選択・スコア)、ルートと条件、しきい値、上位モデルへのエスカレーションを設定します。変更はすぐフロー図に反映されます。',
    'tour.save.title': '保存',
    'tour.save.body': '編集内容は保存するまで下書きです (<kbd>Ctrl</kbd>+<kbd>S</kbd>)。プロファイルは <code>profiles/</code> 配下の JSON ファイルとして保存されます。',
    'tour.chat.title': 'AI チャット',
    'tour.chat.body': 'プロファイルやパイプラインの作成・修正を言葉で頼めます (<kbd>Ctrl</kbd>+<kbd>J</kbd>)。AI は変更を提案し、差分を確かめてからエディタに反映します。',
    'tour.pipeline.title': 'パイプライン',
    'tour.pipeline.body': '入力 (フォルダ・ファイル・スクリプト)、前処理、判定、後続処理を 1 本の流れにつなぎます。スケジュール実行や承認待ちも設定できます。',
    'tour.nav.title': '履歴と外部連携',
    'tour.nav.body': (typeof IS_MAC !== 'undefined' && IS_MAC)
      ? 'すべての実行履歴を見たり、MCP で Claude Code や GitHub Copilot とつないだり、詳しいマニュアル (ヘルプ → マニュアル) を開いたりできます。'
      : 'すべての実行履歴を見たり、MCP で Claude Code や GitHub Copilot とつないだり、詳しいマニュアル (<kbd>F1</kbd>) を開いたりできます。',
    'tour.hello.title': 'Decision Studio へようこそ',
    'tour.hello.body': 'たまっているお客様の声や問い合わせ、文書を AI が読み、聞きたいことに 1 件ずつ答えます。<br>最初に知っておくとよい場所を 30 秒ほどで案内します。',
    'tour.drop.title': 'ここにファイルを置く',
    'tour.drop.body': 'Excel、CSV、文書を置いて、知りたいことを 1 行に 1 つ書きます。送るものを確かめるまで、中身は送られません。',
    'tour.samples.title': '迷ったら見本のデータで',
    'tour.samples.body': '架空のお客様の声や問い合わせが何百件も入っています。開いただけでは判定は始まりません。',
    'tour.ask.title': 'じっくり作る',
    'tour.ask.body': '繰り返す仕事は、AI と相談しながら自動の流れを作れます。人が判断した一覧から作ることもできます。',
    'tour.places.title': '作ったものはここに入ります',
    'tour.places.body': '<b>パイプライン</b>は実行する自動処理、<b>プロファイル</b>はその中で使う判定のルールです。<b>プロファイル</b>を開くのは、ルールを細かく直したいときだけで大丈夫です。',
    'tour.finish.title': '準備ができました',
    'tour.finish.body': '見本を開くか、やりたいことを書いて始めてください。細かい画面の案内は、<b>プロファイル</b>を開いてから下の <b>?</b> の<b>ガイドツアー</b>で見られます。',
    'tour.end.title': '準備ができました',
    'tour.end.body': 'まずはサンプルのパイプラインを開いてみてください。このツアーは下の <b>?</b> からいつでも見直せます。'
  });

  // applyI18n() ran before these strings existed: translate the sidebar entry now.
  const navBtn = document.getElementById('tourNavBtn');
  if (navBtn && typeof applyI18n === 'function') applyI18n(navBtn);

  /* ---------- steps ---------- */
  // view: which workspace the step needs. mode: which profile tab. target: CSS selector (all visible matches are
  // spotlit together). A step without target is shown in the middle of the screen.
  const STEPS = [
    { id: 'welcome' },
    { id: 'home', target: '#homeNavBtn', placement: 'right' },
    { id: 'view', target: '.view-switch', placement: 'right' },
    { id: 'pipeline', target: '#pipeStudio .pipe-canvas-pane', view: 'pipeline', side: 'edit', placement: 'left' },
    { id: 'tree', target: '#folderTree', view: 'profile', placement: 'right' },
    { id: 'tabs', target: '#profileWorkspace .mode-tabs', view: 'profile', placement: 'bottom' },
    { id: 'flow', target: '#profileWorkspace .canvas-card', view: 'profile', mode: 'try', placement: 'top' },
    { id: 'try', target: '#tab-try', view: 'profile', mode: 'try', placement: 'bottom' },
    { id: 'mode', target: '#profileWorkspace .head-mode-switch', view: 'profile', placement: 'bottom' },
    { id: 'tests', target: '#profileWorkspace .page-actions .split-btn', view: 'profile', placement: 'bottom' },
    { id: 'editor', target: '#tabbtn-editor', view: 'profile', mode: 'editor', placement: 'bottom' },
    { id: 'save', target: '#saveProfileBtn', view: 'profile', placement: 'bottom' },
    { id: 'chat', target: '#profileWorkspace [data-chat-toggle]', view: 'profile', placement: 'bottom' },
    { id: 'nav', target: '.sidebar-nav-look, .sidebar-foot', placement: 'right' },
    { id: 'end', target: '#helpMenuBtn', placement: 'right' }
  ];

  // Started from Home: only what a first-time user needs. The detailed screens keep the full tour.
  const HOME_STEPS = [
    { id: 'hello' },
    { id: 'drop', target: '#homeDrop', placement: 'bottom' },
    { id: 'samples', target: '#homeWorkSamples', placement: 'top' },
    { id: 'ask', target: '#homeWays', placement: 'top' },
    { id: 'places', target: '.view-switch', placement: 'right' },
    { id: 'finish', target: '#helpMenuBtn', placement: 'right' }
  ];

  const PAD = 6;
  const GAP = 12;
  let tour = null;

  function isShown(el) {
    if (!el) return false;
    if (typeof el.checkVisibility === 'function' && !el.checkVisibility({ checkVisibilityCSS: true })) return false;
    const r = el.getBoundingClientRect();
    // An off-canvas sidebar (narrow window) is laid out but slid outside the viewport.
    return r.width > 0 && r.height > 0 && r.right > 0 && r.left < window.innerWidth;
  }

  function targetsOf(step) {
    if (!step.target) return [];
    return Array.from(document.querySelectorAll(step.target)).filter(isShown);
  }

  function unionRect(els) {
    const rects = els.map(el => el.getBoundingClientRect());
    const left = Math.min(...rects.map(r => r.left));
    const top = Math.min(...rects.map(r => r.top));
    const right = Math.max(...rects.map(r => r.right));
    const bottom = Math.max(...rects.map(r => r.bottom));
    // Clip to the viewport: a tall panel (the editor) must not push the spotlight off screen.
    const vt = Math.max(top, 8), vb = Math.min(bottom, window.innerHeight - 8);
    const vl = Math.max(left, 8), vr = Math.min(right, window.innerWidth - 8);
    return { left: vl, top: vt, width: Math.max(0, vr - vl), height: Math.max(0, vb - vt) };
  }

  /* ---------- DOM ---------- */
  function build() {
    const root = document.createElement('div');
    root.id = 'tourRoot';
    root.className = 'tour-root';
    root.innerHTML = `
      <div class="tour-blocker"></div>
      <div class="tour-spot hidden" aria-hidden="true"></div>
      <div class="tour-pop" role="dialog" aria-modal="true" aria-labelledby="tourTitle" aria-describedby="tourBody">
        <div class="tour-pop-head">
          <span class="tour-count mono" id="tourCount"></span>
          <button class="icon-btn tour-close" type="button" id="tourClose" aria-label="${esc(t('common.close'))}" title="${esc(t('common.close'))}">✕</button>
        </div>
        <h3 class="tour-title" id="tourTitle"></h3>
        <div class="tour-body" id="tourBody"></div>
        <div class="tour-dots" id="tourDots" aria-hidden="true"></div>
        <div class="tour-actions">
          <button class="btn btn-ghost btn-sm" type="button" id="tourSkip"></button>
          <span class="tour-actions-spacer"></span>
          <button class="btn btn-default btn-sm" type="button" id="tourBack"></button>
          <button class="btn btn-primary btn-sm" type="button" id="tourNext"></button>
        </div>
        <div class="tour-keys muted small" id="tourKeys"></div>
      </div>`;
    document.body.appendChild(root);
    root.querySelector('#tourClose').addEventListener('click', () => end(true));
    root.querySelector('#tourSkip').addEventListener('click', () => end(true));
    root.querySelector('#tourBack').addEventListener('click', () => go(-1));
    root.querySelector('#tourNext').addEventListener('click', () => go(1));
    return root;
  }

  async function prepare(step) {
    if (step.view && typeof state !== 'undefined' && state.view !== step.view) {
      const ok = await navigateTo(step.view, '', step.side, { keepProfileDraft: true });
      if (ok === false) return false;
    }
    if (step.mode && typeof state !== 'undefined' && state.profileMode !== step.mode) switchMode(step.mode);
    // Let the workspace lay itself out before measuring.
    // A background tab may never fire rAF, so a timer is the fallback.
    await new Promise(r => {
      requestAnimationFrame(() => requestAnimationFrame(r));
      setTimeout(r, 80);
    });
    return true;
  }

  async function show(index, dir) {
    if (!tour) return;
    const seq = ++tour.seq;
    tour.pending = index;
    // Walk in the chosen direction until a step can be shown (its target is on screen).
    let i = index;
    while (i >= 0 && i < tour.steps.length) {
      const step = tour.steps[i];
      const ready = await prepare(step);
      if (!tour || seq !== tour.seq) return;
      if (ready && (!step.target || targetsOf(step).length)) break;
      i += dir || 1;
    }
    if (i < 0) i = tour.index; // nothing earlier: stay
    if (i >= tour.steps.length) { end(false); return; }
    tour.index = i;
    tour.pending = null;
    const step = tour.steps[i];
    const els = targetsOf(step);
    if (els.length) els[0].scrollIntoView({ block: 'nearest', inline: 'nearest' });
    render();
  }

  function render() {
    const step = tour.steps[tour.index];
    const root = tour.root;
    const last = tour.index === tour.steps.length - 1;
    root.querySelector('#tourTitle').textContent = t(`tour.${step.id}.title`);
    root.querySelector('#tourBody').innerHTML = t(`tour.${step.id}.body`);
    root.querySelector('#tourCount').textContent = t('tour.count', { n: tour.index + 1, total: tour.steps.length });
    root.querySelector('#tourDots').innerHTML = tour.steps.map((_, k) => `<i class="${k === tour.index ? 'on' : k < tour.index ? 'past' : ''}"></i>`).join('');
    const first = tour.index === 0;
    const back = root.querySelector('#tourBack');
    const next = root.querySelector('#tourNext');
    const skip = root.querySelector('#tourSkip');
    back.textContent = t('tour.back');
    back.classList.toggle('hidden', first);
    next.textContent = first ? t('tour.start') : last ? t('tour.done') : t('tour.next');
    skip.textContent = first ? t('tour.later') : t('tour.skip');
    skip.classList.toggle('hidden', last);
    root.querySelector('#tourKeys').textContent = t('tour.keys');
    const close = root.querySelector('#tourClose');
    close.title = t('tour.skip');
    close.setAttribute('aria-label', t('tour.skip'));
    position();
    next.focus({ preventScroll: true });
  }

  function position() {
    if (!tour) return;
    const step = tour.steps[tour.index];
    const spot = tour.root.querySelector('.tour-spot');
    const pop = tour.root.querySelector('.tour-pop');
    const els = targetsOf(step);
    const vw = window.innerWidth, vh = window.innerHeight;
    if (!els.length) {
      spot.classList.add('hidden');
      tour.root.classList.add('is-centered');
      pop.style.left = `${Math.max(12, (vw - pop.offsetWidth) / 2)}px`;
      pop.style.top = `${Math.max(12, (vh - pop.offsetHeight) / 2)}px`;
      pop.dataset.side = 'center';
      return;
    }
    tour.root.classList.remove('is-centered');
    const r = unionRect(els);
    spot.classList.remove('hidden');
    spot.style.left = `${r.left - PAD}px`;
    spot.style.top = `${r.top - PAD}px`;
    spot.style.width = `${r.width + PAD * 2}px`;
    spot.style.height = `${r.height + PAD * 2}px`;

    const pw = pop.offsetWidth, ph = pop.offsetHeight;
    const room = {
      bottom: vh - (r.top + r.height) - PAD - GAP,
      top: r.top - PAD - GAP,
      right: vw - (r.left + r.width) - PAD - GAP,
      left: r.left - PAD - GAP
    };
    const fits = side => (side === 'top' || side === 'bottom') ? room[side] >= ph : room[side] >= pw;
    const order = [step.placement || 'bottom', 'bottom', 'top', 'right', 'left'];
    let side = order.find(fits);
    let left, top;
    if (!side) {
      // Nothing fits beside a large target: lay the card over its lower-right corner, inside the viewport.
      side = 'inside';
      left = r.left + r.width - pw - 16;
      top = r.top + r.height - ph - 16;
    } else if (side === 'bottom' || side === 'top') {
      left = r.left + r.width / 2 - pw / 2;
      top = side === 'bottom' ? r.top + r.height + PAD + GAP : r.top - PAD - GAP - ph;
    } else {
      top = r.top + r.height / 2 - ph / 2;
      left = side === 'right' ? r.left + r.width + PAD + GAP : r.left - PAD - GAP - pw;
    }
    left = Math.min(Math.max(12, left), vw - pw - 12);
    top = Math.min(Math.max(12, top), vh - ph - 12);
    pop.style.left = `${left}px`;
    pop.style.top = `${top}px`;
    pop.dataset.side = side;
  }

  function go(delta) {
    if (!tour) return;
    // Pressing again while a step is still loading moves on from that step, not from the one on screen.
    const nextIndex = (tour.pending ?? tour.index) + delta;
    if (nextIndex >= tour.steps.length) { end(false); return; }
    if (nextIndex < 0) return;
    show(nextIndex, delta);
  }

  function onKey(e) {
    if (!tour || e.isComposing) return;
    const handled = ['Escape', 'ArrowRight', 'ArrowLeft'].includes(e.key) || (e.key === 'Enter' && !e.target.closest?.('.tour-pop button'));
    if (e.key === 'Tab') {
      // Keep focus inside the card.
      const items = Array.from(tour.root.querySelectorAll('.tour-pop button:not(.hidden)'));
      if (!items.length) return;
      const at = items.indexOf(document.activeElement);
      const nextAt = e.shiftKey ? (at <= 0 ? items.length - 1 : at - 1) : (at === items.length - 1 ? 0 : at + 1);
      items[nextAt].focus();
      e.preventDefault();
      e.stopImmediatePropagation();
      return;
    }
    // App shortcuts (Ctrl+S, Ctrl+Enter, ...) must not run behind the overlay.
    if (!handled && !(e.ctrlKey || e.metaKey)) return;
    e.preventDefault();
    e.stopImmediatePropagation();
    if (e.key === 'Escape') end(true);
    else if (e.key === 'ArrowRight' || e.key === 'Enter') go(1);
    else if (e.key === 'ArrowLeft') go(-1);
  }

  function onReflow() {
    if (!tour || tour.raf) return;
    tour.raf = requestAnimationFrame(() => { if (tour) { tour.raf = 0; position(); } });
  }

  function start() {
    if (tour) return;
    const shell = document.getElementById('appShell');
    const steps = typeof state !== 'undefined' && state.view === 'home'
      ? HOME_STEPS.filter(x => !x.target || Array.from(document.querySelectorAll(x.target)).some(isShown)) : STEPS;
    tour = {
      steps,
      index: 0,
      seq: 0,
      raf: 0,
      root: document.getElementById('tourRoot') || build(),
      restore: {
        view: typeof state !== 'undefined' ? state.view : 'profile',
        mode: typeof state !== 'undefined' ? state.profileMode : 'try',
        collapsed: shell?.classList.contains('sidebar-collapsed') || false,
        scroll: document.querySelector('.workspace')?.scrollTop || 0,
        focus: document.activeElement
      }
    };
    shell?.classList.remove('sidebar-collapsed');
    document.querySelectorAll('details[open].settings-menu, details[open].split-menu, details[open].meta-menu').forEach(d => d.removeAttribute('open'));
    tour.root.classList.remove('hidden');
    document.documentElement.classList.add('tour-active');
    window.addEventListener('keydown', onKey, true);
    window.addEventListener('resize', onReflow);
    document.addEventListener('scroll', onReflow, true);
    show(0, 1);
  }

  async function end(skipped) {
    if (!tour) return;
    const { restore, root } = tour;
    tour = null;
    try { localStorage.setItem(SEEN_KEY, skipped ? 'skipped' : 'done'); } catch { /* storage unavailable */ }
    window.removeEventListener('keydown', onKey, true);
    window.removeEventListener('resize', onReflow);
    document.removeEventListener('scroll', onReflow, true);
    root.classList.add('hidden');
    document.documentElement.classList.remove('tour-active');
    if (typeof state !== 'undefined') {
      if (restore.view && state.view !== restore.view) await navigateTo(restore.view);
      if (restore.mode && state.profileMode !== restore.mode) switchMode(restore.mode);
    }
    if (restore.collapsed) document.getElementById('appShell')?.classList.add('sidebar-collapsed');
    const ws = document.querySelector('.workspace');
    if (ws) ws.scrollTop = restore.scroll;
    const back = skipped ? restore.focus : (document.getElementById('helpMenuBtn') || document.getElementById('tourNavBtn'));
    if (back && document.contains(back)) back.focus({ preventScroll: true });
    if (!skipped) showToast?.(t('tour.end.title'));
  }

  // Re-render the open card when the language changes.
  const origSetLanguage = window.setLanguage;
  if (typeof origSetLanguage === 'function') {
    window.setLanguage = function (...args) {
      const r = origSetLanguage.apply(this, args);
      if (tour) render();
      return r;
    };
  }

  function seen() {
    try { return !!localStorage.getItem(SEEN_KEY); } catch { return true; }
  }

  // First visit: wait until the app navigates away from Home and loads a profile (or finds none), then start once.
  let autoStartTimer = null;
  let autoStartBound = false;

  function stopAutoStartWait() {
    if (autoStartTimer) {
      clearTimeout(autoStartTimer);
      autoStartTimer = null;
    }
  }

  function unbindAutoStart() {
    stopAutoStartWait();
    if (autoStartBound) {
      window.removeEventListener('hashchange', maybeAutoStart);
      autoStartBound = false;
    }
  }

  function maybeAutoStart() {
    if (tour || seen() || /[?&]notour\b/.test(location.search)) {
      unbindAutoStart();
      return;
    }
    // Home explains itself; keep waiting via navigation events instead of aborting permanently.
    if (typeof state !== 'undefined' && state.view === 'home') {
      stopAutoStartWait();
      return;
    }
    const loaded = typeof state !== 'undefined' && (state.doc || state.profileEmpty);
    const modalOpen = document.querySelector('.modal-backdrop:not(.hidden)');
    if (loaded && !modalOpen) {
      unbindAutoStart();
      // Shown once: mark it seen now, so closing the app mid-tour does not bring it back.
      try { localStorage.setItem(SEEN_KEY, 'shown'); } catch { /* storage unavailable */ }
      setTimeout(start, 400);
      return;
    }
    if (!autoStartTimer) {
      autoStartTimer = setTimeout(() => {
        autoStartTimer = null;
        maybeAutoStart();
      }, 250);
    }
  }

  function autoStart() {
    if (seen() || /[?&]notour\b/.test(location.search)) return;
    if (!autoStartBound) {
      window.addEventListener('hashchange', maybeAutoStart);
      autoStartBound = true;
    }
    maybeAutoStart();
  }

  window.checkGuidedTourAutoStart = maybeAutoStart;
  window.startGuidedTour = start;
  window.endGuidedTour = () => end(true);
  if (document.readyState === 'complete') autoStart();
  else window.addEventListener('load', autoStart);
})();
