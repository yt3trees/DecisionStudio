/* Decision Studio — From past decisions: a judged list becomes criteria, is measured, and you choose how much to hand over.
   The server keeps the work (history/learn/<id>); this screen only draws it. Checks started here are always Live. */
(() => {
  const SAMPLE = 'past-decisions/inquiries.csv';
  const $ = id => document.getElementById(id);
  let S = blank('');
  let seq = 0;              // A newer open wins over an older answer.
  let queue = Promise.resolve();
  let pointer = false, composing = false, stale = false;

  function blank(id) {
    return {
      id, work: null, list: null, ai: null,
      busy: '',             // '' | 'create' | 'draft' | 'run' | 'save'
      abort: null,
      error: null,          // { step, text }
      open: {},             // step -> open, when the user chose otherwise than the default
      edit: null,           // criteria being written: { instructions, yesLabel, hints: { label: text } }
      pos: null,            // slider position in work.lines
      showAllDiffer: false, // disagreements beyond the first three, once asked for
      missing: null,        // { id, key, kind } the field still to fill, named when moving on is pressed
      name: null,
      progress: null,       // { done, total }
      stopped: false
    };
  }

  const n = v => Number(v || 0).toLocaleString();
  const percent = v => Math.floor(v * 100 + 1e-6);
  const shown = () => state.view === 'learn';

  /* ---------- Talking to the server ---------- */
  async function call(path, method = 'GET', body, signal) {
    const res = await fetch('/api/learn' + path, {
      method, signal,
      headers: { 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : JSON.stringify(body)
    });
    const text = await res.text();
    let data = null;
    try { data = text ? JSON.parse(text) : null; } catch { /* not JSON: an error page */ }
    if (!res.ok) throw Object.assign(new Error(data?.error || 'HTTP ' + res.status), { code: data?.code });
    return data;
  }

  const explain = e => {
    const key = 'learn.error.' + (e.code || 'failed');
    return I18N.en[key] ? t(key, { detail: e.message }) : t('learn.error.failed', { detail: e.message });
  };

  /** Changes run one after another, so an older answer never replaces a newer one. */
  function change(step, fn) {
    const mine = S;
    queue = queue.then(async () => {
      if (mine !== S) return false;
      try {
        const work = await fn(mine);
        if (mine !== S) return false;
        if (work) take(work);
        mine.error = null;
        render();
        return true;
      } catch (e) {
        if (mine !== S) return false;
        mine.error = e.name === 'AbortError' ? null : { step, text: explain(e) };
        render();
        return false;
      }
    });
    return queue;
  }

  /** A fresh view from the server. keepEdit: it answers a save of what is being typed, which must not be overwritten. */
  function take(work, keepEdit = false) {
    const before = S.work;
    S.work = work;
    const stored = c => c && JSON.stringify([c.instructions, c.yesLabel, c.kinds.map(k => [k.label, k.hint])]);
    if (!work.criteria) S.edit = null;
    else if (!S.edit || (!keepEdit && stored(before?.criteria) !== stored(work.criteria))) {
      S.edit = { instructions: work.criteria.instructions, yesLabel: work.criteria.yesLabel || '', hints: Object.fromEntries(work.criteria.kinds.map(k => [k.label, k.hint])) };
    }
    if (!work.lines.length) S.pos = null;
    else if (S.pos === null || JSON.stringify(before?.lines) !== JSON.stringify(work.lines)) S.pos = work.recommended ?? 0;
    // Saving what is being typed must not fold the editor away under the user.
    if (keepEdit) S.open[2] ??= true;
    else if (stepNow(before) !== stepNow(work)) S.open = {};
  }

  /* ---------- Opening ---------- */
  async function openLearnView(key = '') {
    window.showAiPicker();
    const given = window.handOver.take('learn');
    if (given) {
      if (S.abort) S.abort.abort();
      S = blank('');
      const files = given.files ? await window.handOver.readFiles(given.files) : null;
      if (files) { create({ files }); return; }
      if (given.sample) { create({ sample: given.sample }); return; }
      if (given.text) { create({ text: given.text }); return; }
    }

    // Coming back without a key keeps what was open.
    const id = key || (given ? '' : S.id);
    if (id && id === S.id && S.work) { render(); refreshAi(); return; }
    if (S.abort) S.abort.abort();
    S = blank(id);
    render();
    refreshAi();
    const mine = S, turn = ++seq;
    try {
      const data = id ? await call('/' + encodeURIComponent(id)) : await call('');
      if (turn !== seq || mine !== S) return;
      if (id) take(data); else mine.list = data;
    } catch (e) {
      if (turn !== seq || mine !== S) return;
      if (id) { S = blank(''); S.list = await call('').catch(() => []); }
      S.error = { step: 'start', text: explain(e) };
    }
    render();
    syncIfShown();
  }

  async function refreshAi() {
    const ai = await window.handOver.writingAi().catch(() => null);
    if (JSON.stringify(ai) === JSON.stringify(S.ai)) return;
    S.ai = ai;
    render();
  }

  window.addEventListener('ds:ai-changed', () => { if (shown()) refreshAi(); });

  function syncIfShown() {
    if (!shown()) return;
    syncHash(true);
    window.renderChatContext?.();
  }

  function create(body) {
    seq++;
    S = blank('');
    S.busy = 'create';
    render();
    refreshAi();
    const mine = S;
    change('start', async () => {
      try {
        const work = await call('', 'POST', body);
        mine.id = work.id;
        return work;
      } finally { mine.busy = ''; }
    }).then(async ok => {
      if (!ok && mine === S) { mine.list = await call('').catch(() => []); render(); }
      if (mine === S) syncIfShown();
    });
  }

  async function takeFiles(list) {
    if (list.length > 1) { showToast(t('learn.error.oneList'), true); return; }
    const files = await window.handOver.readFiles(list);
    if (files) create({ files });
  }

  function reset() {
    if (S.abort) S.abort.abort();
    seq++;
    S = blank('');
    S.list = [];
    render();
    syncIfShown();
    const mine = S;
    call('').then(list => { if (mine === S) { mine.list = list; render(); } }).catch(() => {});
  }

  /* ---------- Steps ---------- */
  function done(work, step) {
    if (!work) return false;
    if (step === 1) return !problemOf(work);
    if (step === 2) return done(work, 1) && !!work.criteria?.complete;
    if (step === 3) return done(work, 2) && work.answered >= work.test;
    return false;
  }
  function stepNow(work) {
    return !work ? 0 : [1, 2, 3].find(s => !done(work, s)) || 4;
  }
  function problemOf(work) {
    if (!work.decisionColumn) return 'noDecision';
    if (!work.inputColumns.length) return 'noColumns';
    if (work.classes.length < 2) return 'fewKinds';
    if (work.classes.length > 12) return 'manyKinds';
    if (work.test < 10) return 'fewRows';
    return '';
  }

  /** Whether what is on screen is enough to check with. The server is told when a field is left, so it may lag behind. */
  function filled() { return !missingField(); }

  /** The first field still to fill, so moving on can take the user to it instead of refusing silently. */
  function missingField() {
    const e = S.edit, w = S.work;
    if (!w) return null;
    if (!e) return { id: 'learnByHand', key: 'learn.incomplete' };
    if (!e.instructions.trim()) return { id: 'learnQuestion', key: 'learn.missing.question' };
    if (w.classes.length === 2 && !w.classes.some(c => c.label === e.yesLabel))
      return { id: 'learnYes', key: 'learn.missing.yes' };
    const i = w.classes.findIndex(c => !(e.hints[c.label] || '').trim());
    return i < 0 ? null : { id: 'learnHint' + i, key: 'learn.missing.hint', kind: w.classes[i].label };
  }

  const missingHtml = () => S.missing ? `<p class="learn-error" id="learnMissing" role="alert">${esc(t(S.missing.key, { kind: S.missing.kind }))}</p>` : '';
  const invalid = id => S.missing?.id === id ? ' aria-invalid="true" aria-describedby="learnMissing"' : '';

  /** Moving on with a field still empty: open the criteria, say what is missing, and put the cursor there. */
  function goToMissing() {
    S.missing = missingField();
    if (!S.missing) return false;
    S.open = { 2: true };
    render();
    const el = $(S.missing.id);
    el?.scrollIntoView({ block: 'center' });
    el?.focus({ preventScroll: true });
    return true;
  }

  const isOpen = step => S.open[step] ?? (step === stepNow(S.work));
  const reachable = step => step === 1 || (step === 4 ? !!S.work.lines.length : step === 3 ? done(S.work, 1) && !!S.edit : done(S.work, 1));

  function section(step, summary, body) {
    const can = reachable(step), open = can && isOpen(step);
    return `<section class="learn-step${open ? ' is-open' : ''}${can ? '' : ' is-waiting'}" data-step="${step}">
      <h2><button type="button" id="learnStep${step}" data-learn="toggle" data-step="${step}" aria-expanded="${open}" ${can ? '' : 'disabled'}>
        <span class="learn-num">${step}</span><span class="learn-step-name">${esc(t('learn.step' + step))}</span><span class="learn-step-sum">${esc(summary)}</span></button></h2>
      ${open ? `<div class="learn-step-body">${body()}${S.error?.step === step ? errorHtml() : ''}</div>` : ''}
    </section>`;
  }
  const errorHtml = () => S.error ? `<p class="learn-error" role="alert">${esc(S.error.text)}</p>` : '';

  /* ---------- Start ---------- */
  function startHtml() {
    const list = S.list || [];
    return `<div class="learn-start">
      <p class="learn-lead">${esc(t('learn.lead'))}</p>
      <div class="learn-drop" id="learnDrop">
        <p><b>${esc(t('learn.dropTitle'))}</b><span>${esc(t('learn.dropHint'))}</span></p>
        <div class="learn-row">
          <button type="button" class="btn btn-primary" id="learnPick" data-learn="pick">${esc(t('learn.pick'))}</button>
          <button type="button" class="btn btn-default" id="learnSample" data-learn="sample">${esc(t('learn.sample'))}</button>
        </div>
      </div>
      ${errorHtml()}
      ${list.length ? `<h2 class="learn-sub">${esc(t('learn.earlier'))}</h2><ul class="learn-earlier">${list.map(w => `<li>
        <button type="button" class="learn-earlier-open" data-learn="open" data-id="${esc(w.id)}"><b>${esc(w.name)}</b><span>${esc(new Date(w.createdAt).toLocaleString(currentLang))}${w.saved ? ' · ' + esc(t('learn.inUse')) : ''}</span></button>
        <button type="button" class="btn btn-default btn-sm" data-learn="remove" data-id="${esc(w.id)}" data-name="${esc(w.name)}">${esc(t('learn.remove'))}</button></li>`).join('')}</ul>` : ''}
    </div>`;
  }

  /* ---------- 1: the list and its columns ---------- */
  function listHtml() {
    const w = S.work, problem = problemOf(w);
    const sheets = w.sheets.length > 1 ? `<label class="field"><span>${esc(t('learn.sheet'))}</span><select class="input" id="learnSheet" data-change="sheet">${w.sheets.map(s => `<option ${s === w.sheet ? 'selected' : ''}>${esc(s)}</option>`).join('')}</select></label>` : '';
    const decision = `<label class="field"><span>${esc(t('learn.decisionColumn'))}</span><select class="input" id="learnDecision" data-change="decision">
      <option value="">${esc(t('learn.choose'))}</option>${w.columns.map(c => `<option value="${esc(c.name)}" ${c.name === w.decisionColumn ? 'selected' : ''} ${c.canDecide ? '' : 'disabled'}>${esc(c.name)}${c.canDecide ? '' : esc(t('learn.cannotDecide'))}</option>`).join('')}</select></label>`;
    const kinds = w.classes.length ? `<ul class="learn-kinds">${w.classes.map(c => `<li><span>${esc(c.label)}</span><b>${esc(t('learn.items', { n: n(c.count) }))}</b></li>`).join('')}</ul>` : '';
    const columns = w.decisionColumn ? `<fieldset class="learn-columns"><legend>${esc(t('learn.columns'))}</legend><ul>${w.columns.filter(c => c.name !== w.decisionColumn).map((c, i) => {
      const note = c.leak ? t('learn.leak') : c.personal ? t('send.personal') : !c.usable ? t('learn.unusable') : '';
      return `<li><label><input type="checkbox" id="learnCol${i}" data-change="column" value="${esc(c.name)}" ${w.inputColumns.includes(c.name) ? 'checked' : ''} ${c.usable ? '' : 'disabled'}>
        <b>${esc(c.name)}</b><small>${esc(c.sample)}</small>${note ? `<em>${esc(note)}</em>` : ''}</label></li>`;
    }).join('')}</ul></fieldset>` : '';
    const notes = [];
    if (w.truncated) notes.push(t('learn.truncated', { n: n(w.rowCount) }));
    if (w.duplicates) notes.push(t('learn.duplicates', { n: n(w.duplicates) }));
    if (w.emptyDecision) notes.push(t('learn.emptyRows', { n: n(w.emptyDecision) }));
    return `<div class="learn-fields">${sheets}${decision}</div>${kinds}${columns}
      ${problem ? `<p class="learn-error" role="alert">${esc(t('learn.problem.' + problem, { n: n(w.test) }))}</p>`
        : `<p class="learn-note">${esc(t('learn.split', { examples: n(w.examples), test: n(w.test) }))}</p>${w.test < 30 ? `<p class="learn-warn">${esc(t('learn.few'))}</p>` : ''}`}
      ${notes.map(x => `<p class="learn-note">${esc(x)}</p>`).join('')}`;
  }

  /* ---------- 2: the criteria ---------- */
  const valuesHtml = values => `<dl class="learn-values">${Object.entries(values).map(([k, v]) => `<dt>${esc(k)}</dt><dd>${esc(v)}</dd>`).join('')}</dl>`;

  function writeHtml() {
    const w = S.work, e = S.edit;
    const noAi = S.ai ? '' : `<p class="learn-warn">${esc(t('learn.noAi'))}</p>`;
    const stop = S.busy === 'draft' ? `<span class="learn-busy" role="status">${esc(t('learn.writing'))}</span><button type="button" class="btn btn-default btn-sm" id="learnStopDraft" data-learn="stop">${esc(t('learn.stop'))}</button>` : '';
    if (!e) {
      return `<p>${esc(t('learn.writeLead', { n: n(w.examples) }))}</p>${noAi}
        <div class="learn-row"><button type="button" class="btn btn-primary ai-mark" id="learnDraft" data-learn="draft" ${S.ai && !S.busy ? '' : 'disabled'}>${esc(t('learn.draft'))}</button>
        <button type="button" class="btn btn-default" id="learnByHand" data-learn="byHand" ${S.busy ? 'disabled' : ''}>${esc(t('learn.byHand'))}</button>${stop}</div>`;
    }

    const two = w.classes.length === 2;
    return `${noAi}<p class="learn-note">${esc(t('learn.editNote'))}</p>
      <label class="field"><span>${esc(t('learn.question'))}</span><textarea class="input" id="learnQuestion" data-edit="instructions" rows="2"${invalid('learnQuestion')}>${esc(e.instructions)}</textarea></label>
      ${two ? `<label class="field"><span>${esc(t('learn.yes'))}</span><select class="input" id="learnYes" data-change="yes"${invalid('learnYes')}><option value="">${esc(t('learn.choose'))}</option>${w.classes.map(c => `<option ${c.label === e.yesLabel ? 'selected' : ''}>${esc(c.label)}</option>`).join('')}</select></label>` : ''}
      <ol class="learn-hints">${w.classes.map((c, i) => {
        const kind = w.criteria?.kinds.find(k => k.label === c.label);
        const rows = kind?.evidence || [];
        return `<li><label class="field"><span><b>${esc(c.label)}</b> ${esc(t('learn.hint'))}</span><textarea class="input" id="learnHint${i}" data-edit="hint" data-kind="${esc(c.label)}" rows="3"${invalid('learnHint' + i)}>${esc(e.hints[c.label] || '')}</textarea></label>
          ${rows.length ? `<details data-evidence="${i}"><summary>${esc(t('learn.evidence', { rows: rows.map(r => r.no).join(', ') }))}</summary>${rows.map(r => `<div class="learn-evidence"><b>${esc(t('learn.rowNo', { n: r.no }))}</b>${valuesHtml(r.values)}</div>`).join('')}</details>` : ''}</li>`;
      }).join('')}</ol>
      ${missingHtml()}
      <div class="learn-row"><button type="button" class="btn btn-primary" id="learnNext" data-learn="next" ${S.busy ? 'disabled' : ''}>${esc(t('learn.next'))}</button>
      <button type="button" class="btn btn-default ai-mark" id="learnDraft" data-learn="draft" ${S.ai && !S.busy ? '' : 'disabled'}>${esc(t('learn.redraft'))}</button>${stop}</div>`;
  }

  /* ---------- 3: checking ---------- */
  function checkHtml() {
    const w = S.work;
    const left = w.test - w.answered + w.errors;
    if (S.busy === 'run') {
      const p = S.progress || { done: w.answered, total: w.test };
      return `<p id="learnProgressText" role="status">${esc(t('learn.progress', { done: n(p.done), total: n(p.total) }))}</p>
        <progress id="learnProgress" max="${p.total}" value="${p.done}"></progress>
        <div class="learn-row"><button type="button" class="btn btn-default" id="learnStopRun" data-learn="stop">${esc(t('learn.stop'))}</button></div>`;
    }

    const label = !w.answered ? t('learn.run', { n: n(w.test) }) : left ? t(w.answered < w.test ? 'learn.resume' : 'learn.retry', { n: n(left) }) : '';
    return `<p>${esc(t('learn.checkLead', { n: n(w.test) }))}</p>
      ${S.stopped ? `<p class="learn-note" role="status">${esc(t('learn.stoppedAt', { done: n(w.answered), total: n(w.test) }))}</p>` : ''}
      ${w.errors ? `<p class="learn-warn">${esc(t('learn.errors', { n: n(w.errors) }))}</p>` : ''}
      ${label ? `<div class="learn-row"><button type="button" class="btn btn-primary judge-mark" id="learnRun" data-learn="run" ${S.busy ? 'disabled' : ''}>${esc(label)}</button></div>` : ''}
      ${filled() ? '' : `<p class="learn-note">${esc(t('learn.incomplete'))}</p>`}`;
  }

  /* ---------- 4: how much to hand over ---------- */
  const line = () => S.work.lines[S.pos] || S.work.lines[0];
  const delegated = (d, l) => d.confidence + 1e-9 >= l.line;

  function amountHtml(l) {
    const total = l.auto + l.look, differ = l.auto - l.match;
    const seg = (cls, count) => count ? `<span class="learn-seg ${cls}" style="flex-grow:${count}"></span>` : '';
    return `<p class="learn-sentence">${esc(l.auto ? t('learn.sentence', { auto: n(l.auto), match: n(l.match), look: n(l.look) }) : t('learn.sentenceNone', { look: n(l.look) }))}</p>
      <div class="learn-bar" role="img" aria-label="${esc(t('learn.barLabel', { total: n(total), match: n(l.match), differ: n(differ), look: n(l.look) }))}">${seg('is-match', l.match)}${seg('is-differ', differ)}${seg('is-look', l.look)}</div>
      <ul class="learn-legend"><li><i class="is-match"></i>${esc(t('learn.match'))} <b>${n(l.match)}</b></li><li><i class="is-differ"></i>${esc(t('learn.differ'))} <b>${n(differ)}</b></li><li><i class="is-look"></i>${esc(t('learn.look'))} <b>${n(l.look)}</b></li></ul>
      <p class="learn-note">${esc(l.line > 1 ? t('learn.ruleNone') : t('learn.rule', { p: percent(l.line) }))}</p>
      <table class="learn-table"><thead><tr><th scope="col">${esc(t('learn.pastKind'))}</th><th scope="col">${esc(t('learn.match'))}</th><th scope="col">${esc(t('learn.differ'))}</th><th scope="col">${esc(t('learn.look'))}</th></tr></thead>
        <tbody>${l.kinds.map(k => `<tr><th scope="row">${esc(k.label)}</th><td>${n(k.match)}</td><td>${n(k.auto - k.match)}</td><td>${n(k.look)}</td></tr>`).join('')}</tbody></table>`;
  }

  function sliderText(l) {
    return l.auto ? t('learn.sentence', { auto: n(l.auto), match: n(l.match), look: n(l.look) }) : t('learn.sentenceNone', { look: n(l.look) });
  }

  function handHtml() {
    const w = S.work, l = line(), max = w.lines.length - 1, rec = w.recommended;
    const complete = w.answered >= w.test;
    const at = max ? (rec ?? 0) / max : 0;
    const differ = w.disagreements;
    const shown = S.showAllDiffer ? differ : differ.slice(0, 3);
    const name = S.name ?? (w.saved ? '' : t('learn.defaultName', { name: w.name.replace(/\.[^.]+$/, '').slice(0, 40) }));
    return `${complete ? '' : `<p class="learn-warn">${esc(t('learn.partial', { done: n(w.answered), total: n(w.test) }))}</p>`}
      ${w.answered < 30 ? `<p class="learn-warn">${esc(t('learn.few'))}</p>` : ''}
      <div id="learnAmount">${amountHtml(l)}</div>

      <h3 class="learn-sub">${esc(t('learn.disagreements', { n: n(differ.length) }))}</h3>
      ${differ.length ? `<p class="learn-note">${esc(t('learn.disagreeLead'))}</p>` : `<p class="learn-note">${esc(t('learn.noDisagreements'))}</p>`}
      ${w.excluded ? `<p class="learn-note">${esc(t('learn.excluded', { n: n(w.excluded) }))}</p>` : ''}
      <ul class="learn-differ">${shown.map(d => `<li data-row="${d.row}">
        <div class="learn-differ-head"><b>${esc(t('learn.rowNo', { n: d.row + 1 }))}</b><span class="learn-tag" data-tag="${d.row}">${esc(t(delegated(d, l) ? 'learn.tagAuto' : 'learn.tagLook'))}</span></div>
        ${valuesHtml(d.values)}
        <p class="learn-answers">${esc(t('learn.pastWas'))} <b>${esc(d.past)}</b> <span>${esc(t('learn.aiWas'))} <b>${esc(d.ai)}</b> ${esc(t('learn.sure', { p: percent(d.confidence) }))}</span></p>
        <div class="learn-row" role="group" aria-label="${esc(t('learn.whichRight'))}">${['past', 'ai', 'unsure'].map(v => `<button type="button" class="btn btn-default btn-sm" id="learnMark${d.row}${v}" data-learn="mark" data-row="${d.row}" data-verdict="${v}" aria-pressed="${d.verdict === v}" ${S.busy ? 'disabled' : ''}>${esc(t('learn.verdict.' + v))}</button>`).join('')}</div></li>`).join('')}</ul>
      ${differ.length > 3 ? `<div class="learn-row"><button type="button" class="btn btn-default btn-sm" id="learnShowRest" data-learn="showRest" aria-expanded="${S.showAllDiffer}">${esc(S.showAllDiffer ? t('learn.showLess') : t('learn.showRest', { n: n(differ.length - 3) }))}</button></div>` : ''}
      ${w.marked ? `<div class="learn-revise"><button type="button" class="btn btn-default" id="learnRevise" data-learn="revise" ${S.ai && !S.busy ? '' : 'disabled'}>${esc(t('learn.revise', { n: n(w.marked) }))}</button>
        ${S.busy === 'draft' ? `<span class="learn-busy" role="status">${esc(t('learn.writing'))}</span><button type="button" class="btn btn-default btn-sm" data-learn="stop">${esc(t('learn.stop'))}</button>` : ''}
        <p class="learn-note">${esc(S.ai ? t('learn.reviseNote') : t('learn.noAi'))}</p></div>` : ''}

      <div class="learn-desk">
        <div class="learn-desk-slider">
          <label class="learn-slider-label" for="learnSlider">${esc(t('learn.how'))}</label>
          <div class="learn-slider">
            <input type="range" id="learnSlider" min="0" max="${max}" step="1" value="${S.pos}" aria-valuetext="${esc(sliderText(l))}" ${max ? '' : 'disabled'}>
            ${rec === null || rec === undefined ? '' : `<span class="learn-mark" style="--at:${at}" aria-hidden="true">▲</span>`}
          </div>
          <div class="learn-ends"><span>${esc(t('learn.careful'))}</span><span>${esc(t('learn.more'))}</span></div>
          ${rec === null || rec === undefined ? `<p class="learn-note">${esc(t('learn.noRecommend'))}</p>`
            : `<div class="learn-row"><button type="button" class="btn btn-default btn-sm" id="learnRecommended" data-learn="recommended">▲ ${esc(t('learn.recommend', { n: n(w.lines[rec].auto) }))}</button><span class="learn-note">${esc(t('learn.recommendWhy'))}</span></div>`}
        </div>
        <div class="learn-save">
          ${w.saved ? `<p class="learn-saved" role="status">${esc(t('learn.savedAs', { folder: w.saved.inputFolder }))} <button type="button" class="btn btn-default btn-sm" id="learnOpenUse" data-learn="openUse">${esc(t('learn.openUse'))}</button></p>` : ''}
          <label class="field"><span>${esc(t('learn.name'))}</span><input class="input" id="learnName" maxlength="60" value="${esc(name)}" data-edit="name"></label>
          <button type="button" class="btn btn-primary" id="learnSave" data-learn="save" ${complete && !S.busy ? '' : 'disabled'}>${esc(t(w.saved ? 'learn.saveAgain' : 'learn.save'))}</button>
          <p class="learn-note">${esc(t(complete ? 'learn.saveNote' : 'learn.saveWait'))}</p>
        </div>
      </div>`;
  }

  /* ---------- Drawing ---------- */
  function html() {
    if (S.busy === 'create') return `<p class="learn-busy" role="status">${esc(t('learn.reading'))}</p>`;
    const w = S.work;
    if (!w) return S.id ? `<p class="learn-busy" role="status">${esc(t('learn.reading'))}</p>` : startHtml();
    return `<p class="learn-file"><b>${esc(w.name)}</b> <span>${esc(t('learn.items', { n: n(w.rowCount) }))}</span></p>
      ${S.error?.step === 'start' ? errorHtml() : ''}
      ${section(1, w.decisionColumn ? t('learn.sum1', { column: w.decisionColumn, kinds: w.classes.length }) : '', listHtml)}
      ${section(2, w.criteria?.complete ? t('learn.sum2') : '', writeHtml)}
      ${section(3, w.answered ? t('learn.sum3', { done: n(w.answered), total: n(w.test) }) : '', checkHtml)}
      ${section(4, w.lines.length ? t('learn.sum4', { auto: n(line().auto), look: n(line().look) }) : '', handHtml)}`;
  }

  function render() {
    // Redrawing under the pointer would swallow the click; during IME composition it would drop the text.
    if (pointer || composing) { stale = true; return; }
    stale = false;
    const body = $('learnBody');
    const focus = body.contains(document.activeElement) ? document.activeElement : null;
    const id = focus?.id, sel = focus && typeof focus.selectionStart === 'number' ? [focus.selectionStart, focus.selectionEnd] : null;
    const openDetails = new Set([...body.querySelectorAll('details[open]')].map(d => d.dataset.evidence));
    body.innerHTML = html();
    body.querySelectorAll('details').forEach(d => { d.open = openDetails.has(d.dataset.evidence); });
    if (id) {
      const next = $(id);
      next?.focus({ preventScroll: true });
      if (next && sel) try { next.setSelectionRange(...sel); } catch { /* not a text field */ }
    }
    $('learnActions').innerHTML = S.work ? `<button type="button" class="btn btn-default" data-learn="new">${esc(t('learn.other'))}</button>` : '';
    window.renderChatContext?.();
  }

  /* ---------- Actions ---------- */
  const path = suffix => '/' + encodeURIComponent(S.work.id) + suffix;

  function setColumns(decisionColumn, inputColumns) {
    return change(1, () => call(path('/columns'), 'POST', { decisionColumn, inputColumns }));
  }

  function saveEdit() {
    const e = S.edit;
    if (!e || !S.work) return queue;
    return change(2, async mine => {
      if (mine !== S || !S.work) return null;
      const work = await call(path('/criteria'), 'PUT', {
        instructions: e.instructions, yesLabel: e.yesLabel || null, source: S.work.criteria?.source || 'hand',
        kinds: S.work.classes.map(c => ({ label: c.label, hint: e.hints[c.label] || '' }))
      });
      if (mine === S) take(work, true);
      return null;
    });
  }

  /** Shows what leaves this PC. False when the user backs out; unticked columns are dropped first. */
  async function confirmSend(engine, count) {
    const w = S.work;
    const chosen = await window.handOver.confirmSend({
      engine, count,
      columns: w.inputColumns.map(name => {
        const c = w.columns.find(x => x.name === name);
        return { name, sample: c?.sample, personal: c?.personal, on: true };
      })
    });
    if (!chosen) return false;
    if (chosen.length !== w.inputColumns.length) return await setColumns(w.decisionColumn, chosen);
    return true;
  }

  async function write(kind) {
    if (S.busy || S.pending || !S.ai || !S.work) return;
    const mine = S, ai = S.ai;
    mine.pending = true;
    try {
      await queue;
      if (mine !== S || !S.work) return;
      const count = S.work.examples + (kind === 'revise' ? S.work.marked : 0);
      if (!(await confirmSend(ai.engine, count)) || mine !== S || !S.work) return;
      if (kind === 'revise' && !S.work.marked) return;
      mine.busy = 'draft';
      mine.abort = new AbortController();
      mine.error = null;
    } finally {
      mine.pending = false;
    }
    render();
    await change(kind === 'revise' ? 4 : 2, async () => {
      try {
        const work = await call(path('/' + kind), 'POST', ai, mine.abort.signal);
        if (mine !== S) return null;
        // New words to read: show them, and the check that has to follow.
        mine.busy = '';
        take(work);
        mine.open = { 2: true, 3: true };
        return null;
      } finally { mine.busy = ''; mine.abort = null; }
    });
  }

  async function run() {
    if (S.busy || S.pending || !S.work) return;
    const mine = S;
    mine.pending = true;
    try {
      await saveEdit();
      if (mine !== S || mine.error || !S.work?.criteria?.complete) return;
      const w = S.work;
      if (!(await confirmSend(undefined, w.test - w.answered + w.errors || w.test)) || mine !== S || !S.work) return;
      mine.busy = 'run';
      mine.stopped = false;
      mine.error = null;
      mine.abort = new AbortController();
      mine.progress = { done: S.work.answered - S.work.errors, total: S.work.test };
      mine.open = { 3: true };
    } finally {
      mine.pending = false;
    }
    render();
    let failed = null;
    try {
      const res = await fetch('/api/learn' + path('/run-stream'), {
        method: 'POST', signal: mine.abort.signal, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ mode: 'live' })
      });
      if (!res.ok) throw new Error('HTTP ' + res.status);
      const reader = res.body.getReader(), decoder = new TextDecoder();
      let rest = '', ended = false;
      for (;;) {
        const { value, done: end } = await reader.read();
        rest += decoder.decode(value, { stream: !end });
        const lines = rest.split('\n');
        rest = end ? '' : lines.pop();
        for (const text of lines.map(x => x.trim()).filter(Boolean)) {
          const msg = JSON.parse(text);
          if (msg.type === 'error') throw Object.assign(new Error(msg.error), { code: msg.code });
          if (msg.type === 'done') ended = true;
          if (msg.type === 'progress' && mine === S) {
            mine.progress = msg;
            if ($('learnProgress')) {
              $('learnProgress').value = msg.done;
              $('learnProgressText').textContent = t('learn.progress', { done: n(msg.done), total: n(msg.total) });
            }
          }
        }
        if (end) break;
      }
      if (!ended) throw new Error(t('learn.cut'));
    } catch (e) {
      if (e.name === 'AbortError') mine.stopped = true;
      else failed = explain(e);
    }
    if (mine !== S) return;
    mine.busy = '';
    mine.abort = null;
    try {
      const work = await call(path(''));
      if (mine !== S) return;
      take(work);
    } catch (e) { failed = failed || explain(e); }
    if (mine !== S) return;
    mine.open = mine.work.answered >= mine.work.test ? {} : { 3: true, 4: mine.work.lines.length > 0 };
    mine.error = failed ? { step: 3, text: failed } : null;
    if (failed) mine.open[3] = true;
    render();
  }

  async function save() {
    if (S.busy) return;
    const mine = S, name = ($('learnName')?.value || '').trim();
    if (!name) { S.error = { step: 4, text: t('learn.error.name') }; render(); $('learnName')?.focus(); return; }
    mine.busy = 'save';
    render();
    await change(4, async () => {
      try {
        const saved = await call(path('/save'), 'POST', { name, line: line().line });
        mine.work.saved = saved;
        await window.reloadPipelineList?.();
        await loadTree();
        mine.busy = '';
        if (mine === S && shown()) await navigateTo('pipeline', saved.pipelineKey, 'use');
      } finally { mine.busy = ''; }
      return null;
    });
  }

  function remove(id, name) {
    openConfirmModal(t('learn.removeTitle', { name }), t('learn.removeText', { name }), async () => {
      const mine = S;
      try { await call('/' + encodeURIComponent(id), 'DELETE'); } catch (e) { showToast(explain(e), true); }
      const list = await call('').catch(() => mine.list);
      if (mine === S) { mine.list = list; render(); }
    }, { okLabel: t('learn.remove'), destructive: true });
  }

  const root = $('learnWorkspace');
  root.addEventListener('click', e => {
    const b = e.target.closest('[data-learn]');
    if (!b || b.disabled) return;
    const what = b.dataset.learn;
    if (what === 'pick') window.handOver.pickFiles(takeFiles, '.xlsx,.xlsm,.csv,.tsv,.json');
    else if (what === 'sample') create({ sample: SAMPLE });
    else if (what === 'open') navigateTo('learn', b.dataset.id);
    else if (what === 'remove') remove(b.dataset.id, b.dataset.name);
    else if (what === 'new') reset();
    else if (what === 'toggle') { S.open[b.dataset.step] = !isOpen(+b.dataset.step); render(); }
    else if (what === 'draft') write('draft');
    else if (what === 'revise') write('revise');
    else if (what === 'byHand') {
      const w = S.work, [a, c] = w.classes;
      S.edit = {
        instructions: w.classes.length === 2 ? t('learn.handYesNo', { kind: a.label }) : t('learn.handChoice', { column: w.decisionColumn }),
        yesLabel: w.classes.length === 2 ? a.label : '',
        hints: {}
      };
      S.open = { 2: true };
      render();
      saveEdit();
    } else if (what === 'next') { if (!goToMissing()) { S.missing = null; S.open = { 3: true }; render(); saveEdit(); } }
    else if (what === 'run') { if (!goToMissing()) { S.missing = null; run(); } }
    else if (what === 'stop') S.abort?.abort();
    else if (what === 'mark') {
      const row = +b.dataset.row, verdict = b.getAttribute('aria-pressed') === 'true' ? '' : b.dataset.verdict;
      // Marking changes the counts; the chosen line stays where the user put it.
      const at = line().line;
      change(4, () => call(path('/mark'), 'POST', { row, verdict })).then(() => {
        const i = S.work?.lines.findIndex(l => l.line <= at + 1e-9 || l.line === at);
        if (i >= 0) { S.pos = i; S.open = { ...S.open, 4: true }; render(); }
      });
    } else if (what === 'showRest') { S.showAllDiffer = !S.showAllDiffer; render(); if (!S.showAllDiffer) $('learnShowRest')?.focus({ preventScroll: true }); }
    else if (what === 'recommended') { S.pos = S.work.recommended; render(); }
    else if (what === 'save') save();
    else if (what === 'openUse') navigateTo('pipeline', S.work.saved.pipelineKey, 'use');
  });

  root.addEventListener('change', e => {
    const el = e.target, what = el.dataset.change;
    if (what === 'decision') setColumns(el.value || null, []);
    else if (what === 'column') {
      setColumns(S.work.decisionColumn, [...root.querySelectorAll('[data-change=column]:checked')].map(x => x.value));
    } else if (what === 'sheet') change(1, () => call(path('/sheet'), 'POST', { sheet: el.value }));
    else if (what === 'yes') { S.edit.yesLabel = el.value; if (S.missing && filled()) S.missing = null; saveEdit(); }
    else if (el.dataset.edit === 'instructions' || el.dataset.edit === 'hint') saveEdit();
  });

  root.addEventListener('input', e => {
    const el = e.target;
    if (el.id === 'learnSlider') {
      // Only the numbers move, so dragging is not interrupted.
      S.pos = +el.value;
      const l = line();
      $('learnAmount').innerHTML = amountHtml(l);
      el.setAttribute('aria-valuetext', sliderText(l));
      root.querySelector('[data-step="4"] .learn-step-sum').textContent = t('learn.sum4', { auto: n(l.auto), look: n(l.look) });
      for (const d of S.work.disagreements) {
        const tag = root.querySelector(`[data-tag="${d.row}"]`);
        if (tag) tag.textContent = t(delegated(d, l) ? 'learn.tagAuto' : 'learn.tagLook');
      }
      window.renderChatContext?.();
    } else if (el.dataset.edit === 'name') S.name = el.value;
    else if (el.dataset.edit) {
      if (el.dataset.edit === 'hint') S.edit.hints[el.dataset.kind] = el.value;
      else S.edit.instructions = el.value;
      if (S.missing && filled()) { S.missing = null; $('learnMissing')?.remove(); root.querySelector('[aria-invalid="true"]')?.removeAttribute('aria-invalid'); }
    }
  });

  const flush = () => { if (stale) render(); };
  root.addEventListener('pointerdown', e => { if (e.target.closest('button, summary, label')) pointer = true; });
  for (const type of ['pointerup', 'pointercancel']) document.addEventListener(type, () => { if (pointer) { pointer = false; setTimeout(flush, 0); } });
  root.addEventListener('compositionstart', () => { composing = true; });
  root.addEventListener('compositionend', () => { composing = false; setTimeout(flush, 0); });
  window.handOver.dropZone(root, list => { if (S.busy !== 'create') takeFiles(list); });
  new MutationObserver(() => { if (shown()) render(); }).observe(document.documentElement, { attributes: true, attributeFilter: ['lang'] });

  /* ---------- AI chat ---------- */
  function chatContext() {
    const w = S.work;
    if (!w) return 'No list has been handed over yet.';
    const cut = v => String(v).slice(0, 200);
    const lines = [
      `file: ${w.name} (${w.rowCount} rows)`,
      `decision column: ${w.decisionColumn || '(not chosen)'}; columns shown to the AI: ${w.inputColumns.join(', ')}`,
      `kinds: ${w.classes.map(c => `${c.label} (${c.count})`).join(', ')}`
    ];
    if (S.edit) {
      lines.push(`criteria on screen: ${JSON.stringify({
        name: 'decision', kind: w.classes.length === 2 ? 'boolean' : 'choice', instructions: S.edit.instructions,
        ...(w.classes.length === 2
          ? { yesMeans: S.edit.yesLabel, whenTrue: S.edit.hints[S.edit.yesLabel] || '', whenFalse: S.edit.hints[w.classes.find(c => c.label !== S.edit.yesLabel)?.label] || '' }
          : { options: w.classes.map(c => ({ value: c.label, description: S.edit.hints[c.label] || '' })) })
      })}`);
    }
    if (w.lines.length) {
      const l = line();
      lines.push(`checked ${w.answered} of ${w.test}; at the chosen position the AI takes ${l.auto} (same as past ${l.match}), a person looks at ${l.look}`);
      lines.push('disagreements (first 10): ' + JSON.stringify(w.disagreements.slice(0, 10).map(d => ({
        row: d.row + 1, values: Object.fromEntries(Object.entries(d.values).map(([k, v]) => [k, cut(v)])), past: d.past, ai: d.ai, marked: d.verdict
      }))));
    }
    return lines.join('\n');
  }

  async function takeQuestions(questions) {
    const w = S.work, q = questions?.[0];
    if (!w || !S.edit || questions.length !== 1) { showToast(t('learn.proposalOne'), true); return false; }
    const labels = w.classes.map(c => c.label), two = labels.length === 2;
    const sameKinds = two ? (q.kind || 'boolean') === 'boolean'
      : q.kind === 'choice' && (q.options || []).length === labels.length && labels.every(l => q.options.some(o => o.value === l));
    if (!sameKinds || S.busy) { showToast(t('learn.proposalKinds'), true); return false; }
    S.edit.instructions = q.instructions || S.edit.instructions;
    if (two) {
      S.edit.hints[S.edit.yesLabel] = q.whenTrue || S.edit.hints[S.edit.yesLabel];
      const no = labels.find(l => l !== S.edit.yesLabel);
      S.edit.hints[no] = q.whenFalse || S.edit.hints[no];
    } else for (const o of q.options) S.edit.hints[o.value] = o.description || S.edit.hints[o.value];
    S.open = { 2: true, 3: true };
    render();
    return await saveEdit();
  }

  window.openLearnView = openLearnView;
  window.learnKey = () => S.id;
  window.learnChatTitle = () => S.work?.name || '';
  window.learnChatContext = chatContext;
  window.questionTakers = window.questionTakers || {};
  window.questionTakers.learn = takeQuestions;
})();
