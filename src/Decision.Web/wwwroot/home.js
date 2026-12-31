/* Decision Studio — Home: put files down and write what you want to know (handed to "Ask in bulk"), or build a flow with
   the AI: start from a goal in plain words, answer its questions, then save and try a few records.
   What is on screen while building comes from the open chat: the plan in its latest question (ask_user_choice) and the newest proposals.
   Nothing is saved until the user presses the save button here, and definitions that were not made in this session go
   through the normal diff review instead. Loaded after chat.js. */
(() => {
  const TRIAL = 3;
  const $ = id => document.getElementById(id);
  const home = {
    made: new Map(),       // 'profile:<key>' / 'pipeline:<key>' -> JSON as saved from here, to notice later edits elsewhere
    pipelineKey: '',
    profileKey: '',
    busy: '',              // '' | 'save' | 'trial'
    abort: null,
    error: '',
    trial: null,           // { mode, records, routes }
    verdicts: new Map(),   // record index -> { ok } | { to }
    picking: -1,
    why: '',
    reveal: true,
    recent: null,
    asked: [],             // recent work of "Ask in bulk"
    available: [],         // sample lists that are on this PC
    listed: 0,             // rows under "Recently used"
    samplesOpen: false,    // the folded sample lists were opened
    consult: false,        // the "build with the AI" panel is open
    files: [],             // waiting in the drop box
    oneFile: false,        // there was a single file, shown without folding
    pasting: false,        // the drop box holds pasted text instead
    items: [],             // rows of the item table, when the questions are written there
    itemMode: false,
    html: ''
  };

  const strings = v => (Array.isArray(v) ? v : v ? [v] : []).map(x => typeof x === 'string' ? x : x?.label || x?.name || '').filter(Boolean);
  const COLORS = ['danger', 'warn', 'success', 'info', 'purple'];
  const tag = (label, color) => `<span class="home-tag is-${COLORS.includes(color) ? color : 'info'}">${esc(label)}</span>`;

  /* ---------- What the open chat holds ---------- */
  function session() {
    const out = { goal: '', plan: {}, questions: 0, profiles: new Map(), pipelines: new Map(), files: new Map() };
    for (const m of chat.messages) {
      if (m.role === 'user' && !out.goal) out.goal = m.text;
      for (const seg of m.segments || []) {
        if (seg.type !== 'proposal') continue;
        const p = seg.proposal;
        const kind = proposalKindOf(p);
        if (kind === 'question') {
          out.questions++;
          for (const [k, v] of Object.entries(p.question?.plan || {})) if (v != null && v !== '' && !(Array.isArray(v) && !v.length)) out.plan[k] = v;
        } else if (kind === 'profile') out.profiles.set(p.profileKey, p);
        else if (kind === 'pipeline') out.pipelines.set(p.pipelineKey, p);
        else if (kind === 'file') out.files.set(p.filePath, p);
      }
    }
    return out;
  }
  const isActive = s => chat.messages.length > 0 && (chat.origin === 'home' || s.questions > 0);
  const open = map => [...map.values()].filter(p => !chat.appliedProposals.has(p.toolId));
  const onDisk = (kind, key) => kind === 'profile' ? !!findProfileInTree(state.tree || [], key) : !!window.chatPipelineBridge?.exists?.(key);
  const existsAlready = (kind, key) => !home.made.has(kind + ':' + key) && onDisk(kind, key);

  /* What this conversation made. A reopened chat has only its proposals, so take the newest key that is on disk. */
  function savedKey(kind, s = session()) {
    const own = kind === 'pipeline' ? home.pipelineKey : home.profileKey;
    const map = kind === 'pipeline' ? s.pipelines : s.profiles;
    return own || [...map.keys()].reverse().find(key => onDisk(kind, key)) || '';
  }

  /* ---------- Drawing ---------- */
  function stepHtml(title, body, extra = '', changeable = true) {
    return `<li><div class="home-step${body ? '' : ' is-empty'}"><div><h3>${esc(title)}</h3><p>${esc(body || t('home.undecided'))}</p>${extra}</div>`
      + (body && changeable ? `<button type="button" class="home-link ai-mark" data-home="change" data-step="${esc(title)}" aria-label="${esc(title)}: ${esc(t('home.change'))}">${esc(t('home.change'))}</button>` : '') + '</div></li>';
  }

  function flowHtml(plan) {
    const checks = strings(plan.checks);
    const outcomes = (Array.isArray(plan.outcomes) ? plan.outcomes : []).map(o => typeof o === 'string' ? { label: o } : o).filter(o => o?.label);
    const steps = [stepHtml(t('home.step.source'), plan.source)];
    if (checks.length) steps.push(stepHtml(t('home.step.checks'), t('home.step.checksNote'), `<ul>${checks.map(c => `<li>${esc(c)}</li>`).join('')}</ul>`));
    steps.push(stepHtml(t('home.step.judge'), plan.judge || (outcomes.length ? outcomes.map(o => o.label).join(' / ') : ''),
      outcomes.length ? `<div class="home-tags">${outcomes.map(o => tag(o.label, o.color)).join('')}</div>` : ''));
    steps.push(stepHtml(t('home.step.unsure'), plan.unsure), stepHtml(t('home.step.after'), plan.after));
    return `<ol class="home-flow">${steps.join('')}</ol>`;
  }

  function readyHtml(s) {
    const profiles = open(s.profiles), pipelines = open(s.pipelines), files = open(s.files);
    if (!profiles.length && !pipelines.length && !files.length) return '';
    const items = [
      ...profiles.map(p => [p, t('home.item.profile', { name: p.profile?.name || p.profileKey })]),
      ...pipelines.map(p => [p, t('home.item.pipeline', { name: p.pipeline?.name || p.pipelineKey })])
    ];
    const row = ([p, label]) => `<li><div><b>${esc(label)}</b>${p.text ? `<span>${esc(p.text)}</span>` : ''}</div>`
      + `<button type="button" class="home-link" data-home="review" data-id="${esc(p.toolId)}">${esc(t('home.review'))}</button></li>`;
    const fileRows = files.map(p => [p, t('home.item.file', { name: p.filePath })]);
    const list = `<ul class="home-items">${[...items, ...(fileRows.length > 2 ? [] : fileRows)].map(row).join('')}</ul>`
      + (fileRows.length > 2 ? `<details><summary>${esc(t('home.files', { n: fileRows.length }))}</summary><ul class="home-items">${fileRows.map(row).join('')}</ul></details>` : '');
    const old = profiles.some(p => existsAlready('profile', p.profileKey)) || pipelines.some(p => existsAlready('pipeline', p.pipelineKey));
    if (old) return `<section class="home-card"><h2>${esc(t('home.exists'))}</h2><p>${esc(t('home.reviewNeeded'))}</p>${list}</section>`;

    const scripts = pipelines.filter(p => p.pipeline?.preprocess?.enabled && p.pipeline.preprocess.script).map(p => p.pipeline.preprocess.script);
    const loose = pipelines.flatMap(p => unconfirmedConnectorSteps(p.pipeline));
    const scheduled = pipelines.find(p => p.pipeline?.schedule?.enabled);
    const canTry = pipelines.length || home.pipelineKey;
    return `<section class="home-card"><h2>${esc(t('home.ready'))}</h2><p>${esc(t('home.readyLead'))}</p>${list}`
      + (scripts.length ? `<details><summary>${esc(t('home.script'))}</summary>${scripts.map(x => `<pre>${esc(x)}</pre>`).join('')}</details>` : '')
      + (scheduled ? `<p class="home-warn">${esc(t('home.schedule', { n: scheduled.pipeline.schedule.intervalMinutes || 60 }))}</p>` : '')
      + (loose.length ? `<p class="home-warn">${esc(t('home.unconfirmed', { steps: loose.join(', ') }))}</p>` : '')
      + `<div class="home-actions">${canTry
        ? `<button type="button" class="btn btn-primary judge-mark" data-home="save-live">${esc(t('home.saveTry', { n: TRIAL }))}</button><button type="button" class="btn btn-default" data-home="save-mock">${esc(t('home.saveMock'))}</button>`
        : `<button type="button" class="btn btn-primary" data-home="save-only">${esc(t('home.saveOnly'))}</button>`}</div>`
      + (canTry ? `<p class="home-hint">${esc(t('home.saveTryNote'))}</p>` : '') + '</section>';
  }

  const routeOf = r => r.execution ? { id: r.execution.route, label: r.execution.routeLabel || r.execution.route, color: r.execution.routeColor }
    : { id: '', label: r.branchLabel || r.status || '-', color: r.branchColor };

  const failedRecord = r => r.status === 'error' || !!r.execution?.errorKind || (!r.execution && !r.skippedAi);

  /* What a person would read: the longest text of a JSON record, not its braces. */
  function excerpt(r) {
    let text = String(r.contextText || r.contextPreview || '');
    if (r.contextKind === 'json') {
      try {
        const texts = Object.values(JSON.parse(text)).filter(v => typeof v === 'string');
        text = texts.sort((a, b) => b.length - a.length)[0] || text;
      } catch { /* cut off or not an object: show it as it is */ }
    }
    return text.replace(/\s*\n\s*/g, ' / ').slice(0, 160);
  }

  function recordHtml(r, i, trial) {
    const route = routeOf(r), ex = r.execution, v = home.verdicts.get(i);
    const answers = Object.values(ex?.answers || {});
    const failed = failedRecord(r);
    const reason = failed ? (r.note || ex?.errorMessage || r.status) : (ex?.routeDescription || '');
    let foot = '';
    if (!failed && trial.mode === 'live' && ex) {
      if (home.picking === i) {
        foot = `<div class="home-pick"><label>${esc(t('home.why'))}<input id="homeWhy" type="text" value="${esc(home.why)}"></label><p>${esc(t('home.pick'))}</p><div class="home-actions">`
          + trial.routes.filter(x => x.id !== route.id).map(x => `<button type="button" class="btn btn-default btn-sm" data-home="to" data-i="${i}" data-route="${esc(x.id)}">${esc(x.label)}</button>`).join('')
          + `<button type="button" class="home-link" data-home="pick-cancel">${esc(t('home.cancel'))}</button></div></div>`;
      } else if (v) {
        foot = `<div class="home-actions"><span class="${v.ok ? 'home-ok' : ''}">${esc(v.ok ? t('home.rightDone') : t('home.wrongDone', { to: v.to }))}</span>`
          + (v.ok ? `<button type="button" class="home-link" data-home="undo" data-i="${i}">${esc(t('home.undo'))}</button>` : '') + '</div>';
      } else {
        foot = `<div class="home-actions"><button type="button" class="btn btn-default btn-sm" data-home="right" data-i="${i}">${esc(t('home.right'))}</button>`
          + `<button type="button" class="btn btn-default btn-sm" data-home="wrong" data-i="${i}">${esc(t('home.wrong'))}</button></div>`;
      }
    }
    return `<article class="home-record"><header><h3>${esc(r.source || r.recordId)}</h3>${failed ? '' : tag(route.label, route.color)}</header>`
      + `<p class="home-excerpt">${esc(excerpt(r))}</p>`
      + (reason ? `<p class="${failed ? 'home-warn' : ''}">${esc(reason)}</p>` : '')
      + (!failed && trial.mode === 'live' && answers.length ? `<details><summary>${esc(t('home.answers'))}${ex.decisionConfidence != null ? ` · ${esc(t('home.sure', { p: formatPercent(ex.decisionConfidence) }))}` : ''}</summary><ul>${answers.map(a => `<li>${esc(summarizeAnswer(a))}</li>`).join('')}</ul></details>` : '')
      + foot + '</article>';
  }

  function trialHtml(s) {
    if (home.busy === 'trial') return `<section class="home-card" role="status"><p>${esc(t('home.running', { n: TRIAL }))}</p><div class="home-actions"><button type="button" class="btn btn-default" data-home="stop">${esc(t('home.stop'))}</button></div></section>`;
    const pending = open(s.profiles).length + open(s.pipelines).length + open(s.files).length > 0;
    let html = '';
    if (home.error) html += `<section class="home-card is-error" role="alert"><p>${esc(home.error)}</p><div class="home-actions"><button type="button" class="btn btn-default ai-mark" data-home="fix">${esc(t('home.trialFix'))}</button></div></section>`;
    const trial = home.trial;
    if (trial) {
      const live = trial.mode === 'live', done = home.verdicts.size, all = live && trial.records.length > 0 && trial.records.every((_, i) => home.verdicts.get(i)?.ok);
      html += `<section class="home-results"><h2>${esc(t(live ? 'home.results' : 'home.mockResults'))}</h2>`
        + `<p class="home-lead">${esc(live ? (all ? t('home.doneLead') : t('home.resultsLead', { done, n: trial.records.length })) : t('home.mockLead'))}</p>`
        + trial.records.map((r, i) => recordHtml(r, i, trial)).join('') + '</section>';
      if (all) html += `<div class="home-actions"><button type="button" class="btn btn-primary" data-home="open">${esc(t('home.openAll'))}</button></div>`;
      else if (!pending) html += homeSavedActions(s);
    } else if (!home.busy) html += homeSavedActions(s, pending);
    return html;
  }

  /* With unsaved proposals a trial would use the saved version, so only the way to its screen is offered. */
  function homeSavedActions(s, pending = false) {
    if (savedKey('pipeline', s)) return `<div class="home-actions">${pending ? '' : `<button type="button" class="btn btn-default judge-mark" data-home="again">${esc(t('home.again', { n: TRIAL }))}</button>`}<button type="button" class="home-link" data-home="open">${esc(t('home.openAll'))}</button></div>`;
    return savedKey('profile', s) ? `<div class="home-actions"><button type="button" class="btn btn-primary" data-home="open">${esc(t('home.openProfile'))}</button></div>` : '';
  }

  function render() {
    if (state.view !== 'home') return;
    const s = session(), active = isActive(s);
    $('homeStart').classList.toggle('hidden', active);
    const box = $('homeBuild');
    box.classList.toggle('hidden', !active);
    $('homeExplainBtn').classList.toggle('hidden', active);
    $('homeAttachments').innerHTML = active ? '' : chat.attachments.map((a, i) => attachmentChip(a, i)).join('');
    if (!active) { home.html = ''; box.innerHTML = ''; drawStart(); return; }
    const html = `<div class="home-build-head"><div><h1>${esc(s.plan.name || s.goal.split('\n')[0].slice(0, 80))}</h1><p class="home-lead">${esc(t('home.building'))}</p></div>`
      + `<div class="home-actions">${chat.open ? '' : `<button type="button" class="btn btn-default" data-home="chat">${esc(t('home.openChat'))}</button>`}<button type="button" class="btn btn-default" data-home="new">${esc(t('home.new'))}</button></div></div>`
      + flowHtml(s.plan) + readyHtml(s) + trialHtml(s);
    const ready = /data-home="save-|class="home-results"|role="alert"/.test(html);
    if (!ready) home.reveal = true;
    if (html !== home.html) { // Streaming calls this many times a second; keep focus and open details.
      const opened = [...box.querySelectorAll('details')].map(d => d.open);
      home.html = html;
      box.innerHTML = html;
      box.querySelectorAll('details').forEach((d, i) => { d.open = !!opened[i]; });
      box.setAttribute('aria-busy', String(!!home.busy));
      if (home.busy) box.querySelectorAll('button').forEach(b => { if (b.dataset.home !== 'stop') b.disabled = true; });
    }
    // The next thing to do sits below the flow: bring it into view once, when it is ready.
    if (ready && home.reveal && !chat.running && !home.busy) {
      home.reveal = false;
      box.querySelector('.home-card, .home-results')?.scrollIntoView({ block: 'start' });
    }
  }

  /* ---------- The drop box: files or pasted text and the questions, kept here until "Ask in bulk" takes them ---------- */
  const MAX_BYTES = 50 * 1024 * 1024; // The same limit as handOver.readFiles, said before the questions are written.
  function setHtml(el, html) { // Drawn often; an unchanged list keeps its focus.
    if (el._html !== html) { el._html = html; el.innerHTML = html; }
  }

  function drawIntake() {
    const ready = home.files.length > 0 || home.pasting;
    $('homeDropEmpty').classList.toggle('hidden', ready);
    $('homeDropReady').classList.toggle('hidden', !ready);
    $('homePaste').classList.toggle('hidden', !home.pasting);
    // One file is its own line. Several are one line with the total, and the list opens on a press.
    const box = $('homeFileBox'), one = home.files.length === 1;
    box.classList.toggle('hidden', !home.files.length);
    $('homeFileCount').classList.toggle('hidden', one);
    $('homeFileCount').textContent = t('home.drop.count', { n: home.files.length.toLocaleString(), size: formatBytes(home.files.reduce((n, f) => n + f.size, 0)) });
    if (one) box.open = true;
    else if (home.oneFile || !home.files.length) box.open = false;
    home.oneFile = one;
    setHtml($('homeFiles'), home.files.map((f, i) => `<li><b>${esc(f.name)}</b><span>${esc(formatBytes(f.size))}</span>`
      + `<button type="button" data-home="unfile" data-i="${i}" aria-label="${esc(t('home.drop.remove', { name: f.name }))}" title="${esc(t('home.drop.remove', { name: f.name }))}">✕</button></li>`).join(''));
    const hasVisual = home.files.some(f => window.imageUi?.isPreviewable(f.name));
    $('homeOcrModeBar')?.classList.toggle('hidden', !hasVisual);
    updateHomeOcrWarning(hasVisual);
    setHtml($('homeQuestionExamples'), [1, 2, 3].map(n => `<button type="button" data-home="ex-question" data-n="${n}">${esc(t('home.q.ex' + n))}</button>`).join(''));
    const on = home.itemMode;
    for (const id of ['homeQuestions', 'homeQuestionExamples']) $(id).classList.toggle('hidden', on);
    $('homeItems').classList.toggle('hidden', !on);
    $('homeItemsBtn').textContent = t(on ? 'home.q.withoutItems' : 'home.q.withItems');
    $('homeQuestionHint').textContent = t(on ? 'home.q.itemsHint' : 'home.q.hint');
    if (on) {
      if (itemRows && home.itemLang !== getLang()) itemRows.render();
      itemRows ||= itemTable.create($('homeItems'), { rows: home.items, changed: () => dropError('') });
      home.itemLang = getLang();
      // A heading names a column of the table of documents; a single list has none.
      itemRows.heading(!home.pasting && !(home.files.length === 1 && /\.(xlsx|xlsm|csv)$/i.test(home.files[0].name)));
    }
  }

  let itemRows = null;
  const focusQuestions = () => { if (home.itemMode) itemRows.focus(0); else $('homeQuestions').focus({ preventScroll: true }); };

  /** What is written moves along between the single field and the table. */
  async function switchItems() {
    if (!home.itemMode) {
      const text = $('homeQuestions').value;
      let items = [];
      try { if (text.trim()) items = await itemTable.read({ text }); } catch (e) { showToast(e.message, true); return; }
      home.itemMode = true;
      home.items.splice(0, home.items.length, ...items);
      drawIntake();
      itemRows.render();
    } else {
      const ja = getLang() === 'ja';
      $('homeQuestions').value = home.items.filter(i => i.question?.trim()).map(i => {
        const said = [i.whenTrue?.trim() && `${ja ? 'はい' : 'Yes'}: ${i.whenTrue.trim()}`, i.whenFalse?.trim() && `${ja ? 'いいえ' : 'No'}: ${i.whenFalse.trim()}`].filter(Boolean);
        return (i.label?.trim() ? i.label.trim() + ': ' : '') + i.question.trim() + (said.length ? ` (${said.join(ja ? '、' : '; ')})` : '');
      }).join('\n');
      home.itemMode = false;
      drawIntake();
    }
    focusQuestions();
  }

  function dropError(text) { $('homeDropError').textContent = text; }

  const pastedText = () => home.pasting ? $('homePaste').value.trim() : '';
  const questionLines = () => $('homeQuestions').value.split('\n').map(x => x.trim()).filter(Boolean);

  function addFiles(list) {
    const added = [...list];
    if (!added.length) return;
    if (pastedText()) { dropError(t('home.drop.both')); return; }
    const files = [...home.files.filter(f => !added.some(a => a.name === f.name && a.size === f.size)), ...added];
    if (files.reduce((n, f) => n + f.size, 0) > MAX_BYTES) { dropError(t('hand.tooBig', { name: added[added.length - 1].name })); return; }
    home.files = files;
    home.pasting = false;
    $('homePaste').value = '';
    dropError('');
    drawIntake();
    focusQuestions();
  }

  function paste(text = '') {
    if (home.files.length) { dropError(t('home.drop.both')); return; }
    home.pasting = true;
    if (text) $('homePaste').value = [$('homePaste').value, text].filter(Boolean).join('\n');
    dropError('');
    drawIntake();
    if (text) focusQuestions(); else $('homePaste').focus({ preventScroll: true });
  }

  function clearIntake() {
    home.files = [];
    home.pasting = false;
    $('homePaste').value = $('homeQuestions').value = '';
    home.itemMode = false;
    home.items.splice(0);
    dropError('');
    drawIntake();
  }

  function homeOcrMode() {
    const fallback = (typeof IS_MAC !== 'undefined' && IS_MAC) ? 'ai' : 'local';
    return document.querySelector('input[name="homeOcrMode"]:checked')?.value || fallback;
  }

  function updateHomeOcrWarning(hasVisual) {
    const host = $('homeOcrWarn');
    if (!host) return;
    if (!hasVisual || homeOcrMode() !== 'local' || !window.imageUi) {
      host.innerHTML = '';
      return;
    }
    window.imageUi.getOcrStatus().then(st => {
      if (!st || !home.files.some(f => window.imageUi.isPreviewable(f.name)) || homeOcrMode() !== 'local') {
        host.innerHTML = '';
        return;
      }
      if (st.available === false) {
        host.innerHTML = window.imageUi.warningBannerHtml('ocr_unavailable', {
          fallbackAttr: 'data-home="ocr-ai"',
          fallbackLabel: t('ocr.switchAi')
        });
      } else if (!st.hasJapanese && getLang() === 'ja') {
        host.innerHTML = window.imageUi.warningBannerHtml('ocr_no_japanese_pack', {
          fallbackAttr: 'data-home="ocr-ai"',
          fallbackLabel: t('ocr.switchAi')
        });
      } else {
        host.innerHTML = '';
      }
    });
  }

  async function ask() {
    const text = pastedText(), asked = home.itemMode ? { items: itemRows.asked() } : { questions: questionLines() };
    if (!home.files.length && !text) { dropError(t('home.drop.empty')); $('homePaste').focus(); return; }
    if (home.itemMode && itemRows.unfinished() >= 0) { const i = itemRows.unfinished(); dropError(t('items.noQuestion')); itemRows.focus(i); return; }
    const hasVisual = home.files.some(f => window.imageUi?.isPreviewable(f.name));
    const ocrOpts = hasVisual
      ? (() => {
          const mode = homeOcrMode();
          const ai = mode === 'ai' ? window.imageUi.currentAiChoice() : { engine: null, model: null };
          return { imageReadMode: mode, imageAiEngine: ai.engine, imageAiModel: ai.model };
        })()
      : {};
    // Only opens the screen with them; no row is sent to an AI until the user confirms there (the questions are, to tidy them).
    if (await handOver.open('ask', home.files.length ? { files: home.files, ...ocrOpts, ...asked } : { text, ...asked })) clearIntake();
  }

  /* ---------- Sample lists to try "Ask in bulk" with. Their questions are data of the sample, not words of the screen. ---------- */
  const WORK_SAMPLES = [
    {
      id: 'voice', sample: 'samples/customer-voice/inbox/customer-voices.csv',
      questions: {
        ja: ['解約や、もう利用しないことをほのめかしていますか?', '何についての声ですか? (商品・接客・価格・店舗や設備・アプリや予約・その他)', '不満はどのくらい強いですか?'],
        en: ['Does the customer hint at cancelling or not coming back?', 'What is it about? (products, service, price, the shop, app or booking, other)', 'How strong is the complaint?']
      },
      defined: {
        ja: [
          { kind: 'boolean', instructions: '解約や、もう利用しないことをほのめかしていますか?', whenTrue: '解約・退会・他店への乗り換え・もう行かない等の意向が見える', whenFalse: 'そうした記述はない' },
          { kind: 'choice', instructions: '何についての声ですか?', options: [
            { value: '商品', description: '味・品質・品揃え・提供内容' }, { value: '接客', description: '店員の対応・言葉遣い・案内' },
            { value: '価格', description: '値段・会計・コスパ' }, { value: '店舗や設備', description: '清潔さ・席・空調・騒音・駐車場' },
            { value: 'アプリや予約', description: 'モバイルオーダー・通知・予約画面' }, { value: 'その他・分からない', description: 'どれにも当てはまらない、または判断できない' }
          ] },
          { kind: 'score', instructions: '不満はどのくらい強いですか?', levels: [
            { label: 'なし・好評', description: 'お礼や満足の声で不満はない' }, { label: '軽い要望', description: '改善の希望や小さな気付き' }, { label: '強い不満', description: '明確な苦情・怒り・返金や謝罪の要求' }
          ] }
        ],
        en: [
          { kind: 'boolean', instructions: 'Does the customer hint at cancelling or not coming back?', whenTrue: 'Mentions cancelling, switching or not returning', whenFalse: 'No such hint' },
          { kind: 'choice', instructions: 'What is it about?', options: [
            { value: 'Products', description: 'Quality, taste or selection' }, { value: 'Service', description: 'Staff attitude or waiting' },
            { value: 'Price', description: 'Pricing or billing' }, { value: 'Shop & facilities', description: 'Cleanliness, seating, noise or parking' },
            { value: 'App & booking', description: 'Mobile order, notifications or reservation' }, { value: 'Other or cannot tell', description: 'None of the others, or it cannot be told' }
          ] },
          { kind: 'score', instructions: 'How strong is the complaint?', levels: [
            { label: 'None / praise', description: 'Positive feedback with no complaint' }, { label: 'Mild request', description: 'A small suggestion or minor annoyance' }, { label: 'Strong complaint', description: 'Clear anger, serious issue or refund demand' }
          ] }
        ]
      }
    },
    {
      id: 'inquiry', sample: 'samples/inquiries/inbox/inquiries.csv',
      questions: {
        ja: ['今日中に返信が必要ですか?', 'どの担当に回しますか? (配送・請求と支払い・定期便の契約・商品の不具合・アカウントと個人情報・その他)', '個人情報の漏えいや、けが・体調不良などの事故に関わりますか?'],
        en: ['Does it need a reply today?', 'Who should handle it? (delivery, billing, subscription, faulty goods, account and personal data, other)', 'Does it involve leaked personal data, or an injury or illness?']
      },
      defined: {
        ja: [
          { kind: 'boolean', instructions: '今日中に返信が必要ですか?', whenTrue: '事故・業務停止・今日が期限・強い怒りなどで当日中の対応が必要', whenFalse: '通常の順番で返信してよい' },
          { kind: 'choice', instructions: 'どの担当に回しますか?', options: [
            { value: '配送', description: '発送・到着日・住所変更・未着' }, { value: '請求と支払い', description: '請求金額・決済・領収書・返金' },
            { value: '定期便の契約', description: '解約・休止・周期やコース変更' }, { value: '商品の不具合', description: '破損・不良品・異物・交換' },
            { value: 'アカウントと個人情報', description: 'ログイン・登録情報・個人情報の扱い' }, { value: 'その他・分からない', description: 'どれにも当てはまらない、または判断できない' }
          ] },
          { kind: 'boolean', instructions: '個人情報の漏えいや、けが・体調不良などの事故に関わりますか?', whenTrue: '他人の情報の誤表示・誤配送、またはけが・体調不良・発煙などの安全上の事故がある', whenFalse: '関わらない' }
        ],
        en: [
          { kind: 'boolean', instructions: 'Does it need a reply today?', whenTrue: 'Safety issue, urgent deadline today, or severe escalation', whenFalse: 'Can be answered in normal order' },
          { kind: 'choice', instructions: 'Who should handle it?', options: [
            { value: 'Delivery', description: 'Shipping status, address or missing parcel' }, { value: 'Billing', description: 'Charges, payment, invoice or refund' },
            { value: 'Subscription', description: 'Cancel, pause or change plan' }, { value: 'Faulty goods', description: 'Damaged or defective item' },
            { value: 'Account & privacy', description: 'Sign-in, profile or personal data' }, { value: 'Other or cannot tell', description: 'None of the others, or it cannot be told' }
          ] },
          { kind: 'boolean', instructions: 'Does it involve leaked personal data, or an injury or illness?', whenTrue: 'Mentions exposed personal data, injury, illness or hazard', whenFalse: 'No such incident' }
        ]
      }
    },
    {
      id: 'contract', sample: 'samples/contracts/inbox',
      // The same items as samples/contracts/checklist.txt, so that "yes" is the good answer. "short name: question".
      asWritten: true,
      questions: {
        ja: ['支払条件: 支払期日がはっきり定められ、締め日の翌月末日以降の後払いになっていますか?', '契約期間: 契約の開始日と終了日が定められていますか?',
          '自動更新: 契約の更新の決まりが書かれていて、甲にとって無理のない内容ですか? (自動では更新しない、または1年ごとの更新なら「はい」。3年などの長い更新や、更新の条項がない場合は「いいえ」)', '秘密保持: 甲と乙の両方が秘密保持の義務を負っていますか?',
          '再委託: 乙が再委託するには、甲の事前の書面による承諾が必要になっていますか?', '賠償の上限: 乙が甲に損害を与えたとき、甲は十分な賠償を受けられますか? (上限の定めがない、または12か月分の委託料が上限なら「はい」。1か月分などの低い上限や、賠償の条項がない場合は「いいえ」)',
          '解約の予告: 乙が途中で解約するには、数か月前の予告が必要ですか?', '準拠法: 準拠法が日本法と定められていますか?',
          '管轄: 裁判の管轄が、東京地方裁判所など甲の所在地の裁判所になっていますか?', '反社条項: 反社会的勢力を排除し、違反した相手との契約をすぐに解除できる定めがありますか?',
          '成果物の権利: 成果物の著作権などの権利が甲に移る定めになっていますか?', '検収: 検収の期間が納品から10日以上あり、不合格のときの直し方が定められていますか?'],
        en: ['Payment terms: Is the payment date clear, and no earlier than the end of the month after closing?', 'Contract period: Are the start and end dates of the contract set?',
          'Auto renewal: Are the renewal terms written down and reasonable for the client? (Yes: no automatic renewal, or renewal one year at a time. No: a long renewal such as 3 years, or no renewal clause)', 'Confidentiality: Do both parties have to keep information secret?',
          'Subcontracting: Does the contractor need prior written consent to subcontract?', 'Liability cap: If the contractor causes damage, is the client well compensated? (Yes: no cap, or a cap of 12 months of fees. No: a low cap such as 1 month of fees, or no damages clause)',
          'Notice to end: Must the contractor give notice several months ahead to end the contract early?', 'Governing law: Is Japanese law the governing law?',
          'Court: Is the court the one where the client is, such as the Tokyo District Court?', 'Anti-social: Are anti-social forces excluded, with immediate termination if breached?',
          'Copyrights: Do the copyrights in the deliverables pass to the client?', 'Acceptance: Is acceptance at least 10 days from delivery, with a way to fix what fails?']
      }
    }
  ];

  /* One line once three things of one's own are listed above. Not before that list is there: the cards would fold under the pointer. */
  function drawWorkSamples() {
    const there = WORK_SAMPLES.filter(x => home.available.includes(x.sample));
    const fold = home.listed >= 3;
    $('homeWorkSamples').classList.toggle('hidden', !there.length || !home.recent);
    $('homeWorkTitle').classList.toggle('hidden', fold);
    $('homeWorkFold').classList.toggle('hidden', !fold);
    $('homeWorkFold').setAttribute('aria-expanded', String(home.samplesOpen));
    $('homeWorkBody').classList.toggle('hidden', fold && !home.samplesOpen);
    setHtml($('homeWorkSampleList'), there.map(x => `<button class="home-example" type="button" data-home="work" data-id="${x.id}"><b>${esc(t(`home.work.${x.id}.title`))}</b><span>${esc(t(`home.work.${x.id}.body`))}</span></button>`).join(''));
  }

  function openWorkSample(id) {
    const x = WORK_SAMPLES.find(v => v.id === id);
    const lang = getLang() === 'ja' ? 'ja' : 'en';
    handOver.open('ask', {
      sample: x.sample,
      asWritten: x.asWritten,
      questions: [...x.questions[lang]],
      definedQuestions: x.defined?.[lang]?.map(q => JSON.parse(JSON.stringify(q)))
    });
  }

  function drawStart() {
    $('homeConsult').classList.toggle('hidden', !home.consult);
    $('homeConsultBtn').setAttribute('aria-expanded', String(home.consult));
    drawIntake();
    drawWorkSamples();
    renderRecent();
  }

  function openConsult(open) {
    home.consult = open;
    drawStart();
    if (open) { $('homeAsk').focus({ preventScroll: true }); $('homeAsk').scrollIntoView({ block: 'nearest' }); }
  }

  /* Read in one place; anything else shows nothing. */
  async function loadAsked() {
    try {
      return ((await api('/api/ask')).items || []).map(x => ({ id: x.id, name: x.name, rows: x.count, questions: x.questions, at: x.updatedAt }));
    } catch { return []; }
  }

  async function loadSamples() {
    try { home.available = (await api('/api/home/samples'))?.available || []; } catch { home.available = []; }
    drawWorkSamples();
  }

  async function loadRecent() {
    const asked = loadAsked();
    try {
      const [runs] = await Promise.all([api('/api/pipeline-runs?limit=50'), window.ensurePipelineList?.()]);
      const seen = new Set();
      home.recent = (runs || []).filter(r => window.chatPipelineBridge?.exists?.(r.pipelineKey) && !seen.has(r.pipelineKey) && seen.add(r.pipelineKey));
    } catch { home.recent = []; }
    home.asked = await asked;
    renderRecent();
  }

  /* Pinned pipelines stay at the top, also when their runs are no longer among the latest. */
  const PINS = 'ds.homePins';
  function pins() {
    try { const v = JSON.parse(localStorage.getItem(PINS)); return Array.isArray(v) ? v : []; } catch { return []; }
  }
  function togglePin(key) {
    const now = pins();
    try { localStorage.setItem(PINS, JSON.stringify(now.includes(key) ? now.filter(k => k !== key) : [...now, key])); } catch { /* private window */ }
    renderRecent();
    document.querySelector(`#homeRecentList [data-home="pin"][data-key="${CSS.escape(key)}"]`)?.focus();
  }

  function rowHtml(key, run, pinned) {
    const name = run?.pipelineName || window.kitPipeline?.state.pipelines.find(d => d.pipelineKey === key)?.pipeline?.name || key;
    const label = t(pinned ? 'home.unpin' : 'home.pin', { name });
    return `<div class="home-row" data-key="${esc(key)}"><button type="button" data-home="recent" data-key="${esc(key)}"><b>${esc(name)}</b>${run ? `<span>${esc(t(run.oneOff ? 'home.recentOnce' : 'home.recentRun', { at: formatHistoryTime(run.timestamp).slice(0, 16), n: run.processedCount }))}</span>` : ''}</button>
      <button type="button" class="home-pin" data-home="pin" data-key="${esc(key)}" aria-pressed="${pinned}" aria-label="${esc(label)}" title="${esc(label)}"><svg viewBox="0 0 16 16" width="15" height="15" aria-hidden="true"><path d="M5.5 1.8h5l-.7 4.4 2.4 2.6H3.8l2.4-2.6zM8 8.8v5.4" fill="${pinned ? 'currentColor' : 'none'}" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round" stroke-linecap="round"/></svg></button></div>`;
  }

  function askRowHtml(x) {
    return `<div class="home-row"><button type="button" data-home="ask-recent" data-id="${esc(x.id)}"><b>${esc(x.name)}</b><span>${esc(t('home.askRun', { at: x.at ? formatHistoryTime(x.at).slice(0, 16) : '', n: x.rows.toLocaleString(), q: x.questions }))}</span></button></div>`;
  }

  function renderRecent() {
    if (!home.recent) return;
    const kept = pins().filter(k => window.chatPipelineBridge?.exists?.(k));
    const latest = [
      ...home.recent.filter(r => !kept.includes(r.pipelineKey)).map(r => ({ at: Date.parse(r.timestamp) || 0, html: () => rowHtml(r.pipelineKey, r, false) })),
      ...home.asked.map(x => ({ at: Date.parse(x.at) || 0, html: () => askRowHtml(x) }))
    ].sort((a, b) => b.at - a.at).slice(0, 3);
    const rows = [...kept.map(k => rowHtml(k, home.recent.find(r => r.pipelineKey === k), true)), ...latest.map(x => x.html())];
    const reviewBadge = $('reviewNavCount');
    const waiting = Number(reviewBadge?.dataset.count || reviewBadge?.textContent) || 0;
    $('homeRecent').classList.toggle('hidden', !rows.length && !waiting);
    $('homeRecentHint').classList.toggle('hidden', !rows.some(r => r.includes('data-key=')));
    $('homeRecentList').innerHTML = (waiting ? `<button type="button" data-home="reviews"><b>${esc(t('home.waiting', { n: waiting }))}</b></button>` : '')
      + rows.join('');
    home.listed = rows.length;
    drawWorkSamples();
    renderSamples();
  }

  /* Finished pipelines that ship with the app. They step aside once enough pipelines of one's own are listed. */
  const SAMPLES = ['Sample/invoice-risk-batch', 'Sample/expense-claim-batch', 'Sample/excel/excel-connector-sample'];
  function renderSamples() {
    const listed = document.querySelectorAll('#homeRecentList .home-row');
    const used = new Set([...listed].map(r => r.dataset.key));
    const left = listed.length >= 3 ? [] : SAMPLES.map((key, i) => ({ key, n: i + 1 })).filter(x => !used.has(x.key) && window.chatPipelineBridge?.exists?.(x.key));
    $('homeSamples').classList.toggle('hidden', !left.length);
    $('homeSampleList').innerHTML = left.map(x => `<button class="home-example" type="button" data-home="sample" data-key="${esc(x.key)}"><b>${esc(t(`home.sample${x.n}.title`))}</b><span>${esc(t(`home.sample${x.n}.body`))}</span></button>`).join('');
  }

  /* Say that no AI is there before someone has written what they want. */
  const aiReady = () => chat.backends.some(b => b.available);
  async function checkAi(again = false) {
    if (again || !chat.backends.length) await loadChatBackends();
    $('homeAiOff').classList.toggle('hidden', !chat.backends.length || aiReady());
  }

  $('homeAiMenu').addEventListener('click', e => { if (e.target.closest('[data-ai]')) $('homeError').textContent = ''; });

  /* ---------- Starting ---------- */
  async function start(text) {
    const hint = $('homeError');
    hint.textContent = '';
    if (!text && !chat.attachments.length) { hint.textContent = t('home.empty'); $('homeAsk').focus(); return; }
    if (chat.running) { showToast(t('chat.busy'), true); return; }
    toggleChat(true);
    if (!chat.backends.length) await loadChatBackends();
    if (!aiReady()) { hint.textContent = t('home.noAi'); checkAi(); return; }
    if (!currentBackend()?.available) await loadChatBackends(); // It may have been set up since.
    if (!currentBackend()?.available) { hint.textContent = t('home.aiGone', { name: currentBackend()?.name || '' }); return; }
    newChat(); // Also forgets what the previous conversation saved.
    chatEl('chatInput').value = text;
    const sending = sendChatMessage(); // Takes the attachments along.
    $('homeAsk').value = '';
    render();
    await sending;
  }

  function resetSession() {
    home.abort?.abort();
    Object.assign(home, { pipelineKey: '', profileKey: '', busy: '', abort: null, error: '', trial: null, picking: -1, why: '' });
    home.verdicts.clear();
  }

  /* ---------- Saving ---------- */
  const isAbsolute = p => /^([a-z]:[\\/]|[\\/]{2}|\/)/i.test(p);
  function joinInputPath(root, p) {
    if (!p || !root || isAbsolute(p)) return p;
    const base = String(root).replace(/[\\/]+$/, '');
    if (!base) return p;
    const isPosix = base.startsWith('/') || (base.includes('/') && !/^[a-z]:/i.test(base) && !base.includes('\\'));
    const rel = String(p).replace(/^\.[\\/]+/, '');
    return isPosix
      ? base + '/' + rel.replace(/\\/g, '/').replace(/^\/+/, '')
      : base + '\\' + rel.replace(/\//g, '\\').replace(/^\\+/, '');
  }
  /* The AI writes samples/... relative to the work folder; the server would resolve it against its own start folder. */
  function withAbsoluteInput(pipeline) {
    const root = String(state.meta?.profilesDir || '').replace(/[\\/]+[^\\/]+[\\/]*$/, '');
    const full = p => joinInputPath(root, p);
    const next = cloneJson(pipeline);
    if (!next.input) return next;
    if (next.input.folderPath) next.input.folderPath = full(next.input.folderPath);
    if (Array.isArray(next.input.filePaths)) next.input.filePaths = next.input.filePaths.map(full);
    const settings = next.input.connector?.settings;
    if (next.input.connector?.id === 'excel' && typeof settings?.path === 'string') settings.path = full(settings.path);
    return next;
  }

  async function assertUntouched(kind, key, url, pick) {
    const known = home.made.get(kind + ':' + key);
    if (known === undefined) {
      let existing = null;
      try {
        existing = await api(url);
      } catch (e) {
        if (e.status === 404) return;
        throw e;
      }
      if (existing) throw new Error(t('home.changed', { key }));
      return;
    }
    const doc = await api(url).catch(() => null);
    if (doc && JSON.stringify(pick(doc)) !== known) throw new Error(t('home.changed', { key }));
  }

  async function saveProposals() {
    const s = session();
    const editing = window.chatPipelineBridge?.getContext?.() || {};
    for (const p of open(s.profiles)) {
      if (state.dirty && state.selectedKey === p.profileKey) throw new Error(t('home.dirty', { key: p.profileKey }));
    }
    for (const p of open(s.pipelines)) {
      if (editing.dirty && editing.pipelineKey === p.pipelineKey) throw new Error(t('home.dirty', { key: p.pipelineKey }));
    }
    const done = p => chat.appliedProposals.add(p.toolId);
    for (const p of open(s.files)) {
      const plan = await api('/api/chat/files/preview', { method: 'POST', body: JSON.stringify(fileProposalRequest(p)) });
      const name = plan.displayPath || p.filePath;
      if (plan.error) throw new Error(plan.error);
      if (plan.outside) throw new Error(t('home.fileOutside', { name }));
      if (plan.exists) throw new Error(t('home.fileExists', { name }));
      await api('/api/chat/files/apply', { method: 'POST', body: JSON.stringify({ ...fileProposalRequest(p), expectedSha256: plan.currentSha256 || '', confirmOutside: false }) });
      done(p);
    }
    const profilePart = d => [d.profile, d.testSuite];
    for (const p of open(s.profiles)) {
      const url = `/api/profiles/${encodeKeyPath(p.profileKey)}`;
      await assertUntouched('profile', p.profileKey, url, profilePart);
      const res = await api(url, { method: 'PUT', body: JSON.stringify({ profile: p.profile, testSuite: p.testSuite || { profileId: p.profile.id, cases: [] } }) });
      home.profileKey = res.document.profileKey;
      home.made.set('profile:' + home.profileKey, JSON.stringify(profilePart(await api(url))));
      done(p);
      state.tree = res.tree;
      renderTree();
      if (state.selectedKey === home.profileKey) await selectProfile(home.profileKey, { force: true, keepView: true });
    }
    for (const p of open(s.pipelines)) {
      const url = `/api/pipelines/${encodeKeyPath(p.pipelineKey)}`;
      await assertUntouched('pipeline', p.pipelineKey, url, d => d.pipeline);
      const res = await api(url, { method: 'PUT', body: JSON.stringify(withAbsoluteInput(p.pipeline)) });
      home.pipelineKey = res.document.pipelineKey;
      home.made.set('pipeline:' + home.pipelineKey, JSON.stringify((await api(url)).pipeline));
      done(p);
      await window.refreshSavedPipeline(home.pipelineKey);
    }
  }

  async function save(mode) {
    if (home.busy) return;
    if (chat.running) { showToast(t('chat.busy'), true); return; }
    home.busy = 'save';
    home.error = '';
    render();
    let ok = false;
    try {
      await saveProposals();
      ok = true;
      showToast(t('home.saved'));
    } catch (e) {
      home.error = t('home.saveFailed', { msg: e.message });
    }
    home.busy = '';
    renderChatMessages();
    render();
    if (ok && mode && home.pipelineKey) await runTrial(mode);
  }

  /* ---------- Trying a few records ---------- */
  async function runTrial(mode) {
    if (home.busy) return;
    const ac = new AbortController();
    Object.assign(home, { busy: 'trial', abort: ac, error: '', trial: null, picking: -1, why: '' });
    home.verdicts.clear();
    render();
    try {
      const key = savedKey('pipeline');
      const { pipeline } = await api(`/api/pipelines/${encodeKeyPath(key)}`, { signal: ac.signal });
      const small = { ...pipeline, input: { ...pipeline.input, maxRecords: TRIAL } };
      const pre = await api('/api/pipelines/preprocess', { method: 'POST', signal: ac.signal, body: JSON.stringify({ pipeline: small, pipelineKey: key, mode }) });
      if (!pre.success) throw new Error(pre.errorMessage || pre.logs?.filter(l => l.level === 'error').map(l => l.message).join(' ') || 'preprocess');
      if (!pre.records?.length) throw new Error(t('home.noRecords'));
      // trial: these records do not enter the review inbox; steps after the judgement stay off.
      const run = await api('/api/pipelines/run', {
        method: 'POST', signal: ac.signal,
        body: JSON.stringify({ pipelineKey: key, pipeline, mode, autoRunPostActions: false, trial: true, preloadedRecords: pre.records.slice(0, TRIAL) })
      });
      if (run.errorMessage) throw new Error(run.errorMessage);
      const routes = new Map();
      for (const k of new Set([pipeline.profileKey, ...(pipeline.branches || []).map(b => b.profileKey)].filter(Boolean))) {
        const doc = await api(`/api/profiles/${encodeKeyPath(k)}`, { signal: ac.signal });
        for (const r of doc.profile.routes || []) if (!routes.has(r.id)) routes.set(r.id, { id: r.id, label: r.label || r.id });
      }
      const bad = (run.records || []).filter(failedRecord);
      if (bad.length && bad.length === run.records.length) throw new Error(`${t('home.allFailed', { n: bad.length })} (${bad[0].note || bad[0].execution?.errorMessage || bad[0].status})`);
      if (home.abort === ac) home.trial = { mode, records: run.records || [], routes: [...routes.values()] };
    } catch (e) {
      if (home.abort === ac && !ac.signal.aborted) home.error = t('home.trialFailed', { msg: e.message });
    } finally {
      if (home.abort === ac) { home.abort = null; home.busy = ''; home.reveal = true; }
      render();
    }
  }

  function tell(text) {
    if (chat.running) { showToast(t('chat.busy'), true); return false; }
    toggleChat(true);
    sendChatMessage(text);
    return true;
  }

  function correct(i, routeId) {
    const r = home.trial.records[i], to = home.trial.routes.find(x => x.id === routeId);
    const why = home.why.trim();
    const sent = tell(t('home.wrongText', { source: r.source || r.recordId, from: routeOf(r).label, to: to.label, why: why ? t('home.wrongWhy', { why }) : '' }));
    if (!sent) return;
    home.verdicts.set(i, { to: to.label });
    home.picking = -1;
    home.why = '';
    render();
  }

  /* Sent with each message from Home, so the AI edits what this conversation made and sees what the trial showed. */
  window.homeChatContext = () => {
    if (state.view !== 'home') return '';
    const parts = [];
    if (!isActive(session())) {
      parts.push('Open on Home: ' + (home.consult ? 'the panel for building a flow with the AI' : 'the drop box, where files are put down and questions are asked about every row'));
      // Names and questions only: what is in the files stays here until the user sends it from "Ask in bulk".
      if (home.files.length) parts.push('Files waiting in the drop box: ' + home.files.map(f => f.name).join(', '));
      if (pastedText()) parts.push(`Pasted text waiting in the drop box: ${pastedText().length} characters`);
      const typed = home.items.filter(i => !itemTable.blank(i));
      if (home.itemMode && typed.length) parts.push('Yes / no items typed there (heading, question, what counts as yes and no): ' + JSON.stringify(typed));
      else if (questionLines().length) parts.push('Questions typed there: ' + questionLines().join(' / '));
    }
    if (home.profileKey) parts.push(`Saved in this conversation: profile ${home.profileKey}`);
    if (home.pipelineKey) parts.push(`Saved in this conversation: pipeline ${home.pipelineKey}`);
    for (const kind of ['profile', 'pipeline']) {
      const key = savedKey(kind);
      if (key && !home[kind + 'Key']) parts.push(`Proposed earlier in this conversation and on disk now: ${kind} ${key} (read it before editing)`);
    }
    if (home.error) parts.push('Shown error: ' + home.error);
    if (home.trial) {
      parts.push(`Last trial (${home.trial.mode}):`);
      home.trial.records.forEach(r => parts.push(JSON.stringify({
        source: r.source, contextKind: r.contextKind, input: String(r.contextText || '').slice(0, 1500),
        route: routeOf(r).id || routeOf(r).label, answers: Object.values(r.execution?.answers || {}).map(summarizeAnswer), note: r.note || undefined
      })));
    }
    return parts.join('\n');
  };

  /* ---------- Events ---------- */
  document.addEventListener('change', e => {
    if (e.target?.name === 'homeOcrMode') updateHomeOcrWarning(home.files.some(f => window.imageUi?.isPreviewable(f.name)));
  });

  document.addEventListener('click', e => {
    const b = e.target.closest?.('#homeWorkspace [data-home]');
    if (!b || b.disabled) return;
    const i = Number(b.dataset.i);
    switch (b.dataset.home) {
      case 'pick': handOver.pickFiles(addFiles); break;
      case 'paste': paste(); break;
      case 'unfile': home.files.splice(i, 1); drawIntake(); if (home.files.length) focusQuestions(); else $('homeDrop').querySelector('button').focus(); break;
      case 'clear': clearIntake(); $('homeDrop').querySelector('button').focus(); break;
      case 'ask': ask(); break;
      case 'ocr-ai': {
        const radio = document.querySelector('input[name="homeOcrMode"][value="ai"]');
        if (radio) { radio.checked = true; updateHomeOcrWarning(true); }
        break;
      }
      case 'items': switchItems(); break;
      case 'ex-question': {
        const q = $('homeQuestions'), line = t('home.q.ex' + b.dataset.n);
        if (!questionLines().includes(line)) q.value = [...questionLines(), line].join('\n');
        q.focus();
        break;
      }
      case 'work-fold': home.samplesOpen = !home.samplesOpen; drawWorkSamples(); break;
      case 'work': openWorkSample(b.dataset.id); break;
      case 'consult': openConsult(!home.consult); break;
      case 'learn': navigateTo('learn'); break;
      case 'ask-recent': navigateTo('ask', b.dataset.id); break;
      case 'start': start($('homeAsk').value.trim()); break;
      case 'example': start(t(`home.ex${b.dataset.n}.prompt`)); break;
      case 'attach': $('homeFile').click(); break;
      case 'pin': togglePin(b.dataset.key); break;
      case 'sample': navigateTo('pipeline', b.dataset.key, 'use'); break;
      case 'ai-check': b.disabled = true; checkAi(true).finally(() => { b.disabled = false; }); break;
      case 'recent': navigateTo('pipeline', b.dataset.key); break;
      case 'reviews': navigateTo('reviews'); break;
      case 'chat': toggleChat(true); render(); break;
      case 'new': if (chat.running) { showToast(t('chat.busy'), true); break; } newChat(); render(); loadRecent(); openConsult(true); break;
      case 'change': askChat(t('home.changeText', { step: b.dataset.step })); break;
      case 'review': reviewChatProposal(b.dataset.id); break;
      case 'save-live': save('live'); break;
      case 'save-mock': save('mock'); break;
      case 'save-only': save(''); break;
      case 'again': runTrial('live'); break;
      case 'stop': home.abort?.abort(); break;
      case 'fix': tell(t('home.trialFixText', { msg: home.error })); break;
      case 'right': home.verdicts.set(i, { ok: true }); render(); break;
      case 'undo': home.verdicts.delete(i); render(); break;
      case 'wrong': home.picking = i; home.why = ''; render(); $('homeWhy')?.focus(); break;
      case 'pick-cancel': home.picking = -1; render(); break;
      case 'to': correct(i, b.dataset.route); break;
      case 'open':
        // The detailed screens start in Mock; after a trial with AI, placeholders there would look like real results.
        if (home.trial?.mode === 'live') setMode('live', true);
        savedKey('pipeline') ? navigateTo('pipeline', savedKey('pipeline'), 'use') : navigateTo('profile', savedKey('profile')); break;
    }
  });
  document.addEventListener('input', e => { if (e.target.id === 'homeWhy') home.why = e.target.value; });
  $('homeAsk').addEventListener('keydown', e => {
    if (e.key === 'Enter' && (e.ctrlKey || e.metaKey) && !isImeComposing(e)) { e.preventDefault(); start(e.target.value.trim()); }
  });
  $('homeFile').addEventListener('change', async e => { const files = [...e.target.files]; e.target.value = ''; await addChatFiles(files); });

  /* Files: on a pipeline they are checked there once, on the goal box they are attached. Elsewhere a drop does nothing,
     as the browser would otherwise leave the app and open the file. */
  const area = $('homeWorkspace');
  let over = null;
  const mark = el => { if (el !== over) { over?.classList.remove('is-dragover'); el?.classList.add('is-dragover'); over = el; } };
  const place = e => e.target.closest?.('.home-row[data-key], .home-ask, #homeDrop') || null;
  const dragged = e => Array.from(e.dataTransfer?.types || []).includes('Files');
  area.addEventListener('dragover', e => {
    if (!dragged(e)) return;
    e.preventDefault();
    mark(place(e));
    e.dataTransfer.dropEffect = over ? 'copy' : 'none';
  });
  area.addEventListener('dragleave', e => { if (!area.contains(e.relatedTarget)) mark(null); });
  area.addEventListener('drop', e => {
    if (!dragged(e)) return;
    e.preventDefault();
    const at = place(e), files = [...e.dataTransfer.files]; // The list is emptied once this handler returns.
    mark(null);
    if (at?.dataset.key) window.handOverToPipeline(at.dataset.key, files);
    else if (at?.id === 'homeDrop') {
      // A folder arrives as one entry that cannot be read.
      if ([...e.dataTransfer.items].some(x => x.webkitGetAsEntry?.()?.isDirectory)) dropError(t('home.drop.folder'));
      else addFiles(files);
    } else if (at) addChatFiles(files);
  });

  /* Ctrl+V anywhere on the start screen; inside a text box only copied files are taken, the text goes where it was typed. */
  document.addEventListener('paste', e => {
    if (state.view !== 'home' || e.defaultPrevented || $('homeStart').classList.contains('hidden') || getTopOpenModal() || e.target.closest?.('#chatDrawer, .home-ask')) return;
    const files = [...(e.clipboardData?.files || [])], text = e.clipboardData?.getData('text/plain') || '';
    if (files.length) { e.preventDefault(); addFiles(files); }
    else if (text.trim() && !e.target.closest?.('input, textarea, select, [contenteditable]')) { e.preventDefault(); paste(text); }
  });
  for (const id of ['homeQuestions', 'homeItems']) $(id).addEventListener('keydown', e => {
    if (e.key === 'Enter' && (e.ctrlKey || e.metaKey) && !isImeComposing(e)) { e.preventDefault(); ask(); }
  });
  // A pasted list that already has headings or standards opens the table with them in their fields.
  $('homeQuestions').addEventListener('paste', async e => {
    const text = e.clipboardData?.getData('text/plain') || '';
    if (!/[\n\t]/.test(text.trim())) return;
    try {
      if ((await itemTable.read({ text })).some(i => i.label || i.whenTrue || i.whenFalse) && !home.itemMode) switchItems();
    } catch { /* It stays in the field as pasted. */ }
  });

  window.openHomeView = () => { home.html = ''; dropError(''); render(); loadRecent().then(render); loadSamples(); checkAi(); }; // The list tells what is on disk.
  window.renderHome = render;
  window.homeSubmitGoal = () => start($('homeAsk').value.trim());
  window.homeSubmitAsk = () => ask();
  window.homeSessionChanged = resetSession;
  /* The same sample lists, for the start of "Ask in bulk". */
  window.homeSample = {
    ready: async id => { if (!home.available.length) await loadSamples(); return home.available.includes(WORK_SAMPLES.find(x => x.id === id).sample); },
    open: openWorkSample
  };
  window.homeReviewsChanged = () => { if (state.view === 'home') loadRecent(); };
  if (state.view === 'home') window.openHomeView();
})();
