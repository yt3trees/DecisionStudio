/* Decision Studio — Ask in bulk screen: a list or documents, questions as columns, an answer in every row. */
(() => {
  const $ = id => document.getElementById(id);
  const PAGE = 200, TRY = 20;
  const S = { work: null, rows: [], answers: {}, seq: 0, run: null, recent: null, recentError: null, openError: null, loading: false, loadingSlow: false, loadingTimer: 0 };

  /* What belongs to the open work and is forgotten with it. */
  const fresh = () => ({
    errors: {}, filter: null, sort: '', open: null, shown: PAGE, pending: [], math: [], note: '',
    send: null, seen: '', // Columns ticked on screen (null = as saved), and what the bar above the table said would be sent.
    other: null, check: null, saved: null, mock: false, progress: null, queue: Promise.resolve(),
    // Documents against items: the open cell, the cell the keyboard is on, and passages found by the writing AI.
    vague: [], items: [], openQ: null, at: null, finds: {}, finding: null, findError: {}, writer: null, textLimit: 640000, shownCell: '',
    bodyRow: null, // The document whose text the user opened: it is long, and drawing it makes the panel slow.
   
    bulk: null, findNote: '', said: {}, marking: false, // Passages looked for one after another, and what the user answered since the work was opened.
    addOpen: null // The field for a new question: null = folded once there are answers.
  });
  Object.assign(S, fresh());

  const visibleHere = work => state.view === 'ask' && S.work === work;
  const num = n => Number(n).toLocaleString(getLang());
  const kindName = k => t('ask.kind.' + (k || 'boolean'));
  const columnName = c => S.work.kind === 'documents' && (c === 'fileName' || c === 'content') ? t('ask.name.' + c) : c;
  const textOf = v => v == null ? '' : typeof v === 'object' ? JSON.stringify(v) : String(v);
  const answerOf = (i, q) => S.answers[i]?.[q.name];
  const questionOf = name => S.work.questions.find(q => q.name === name);

  function problemText(data) {
    const key = 'ask.error.' + data?.code;
    return data?.code && key in I18N.en ? t(key, { detail: data.error }) : t('ask.error.generic', { detail: data?.error || '' });
  }

  async function call(url, options = {}) {
    const res = await fetch(url, { ...options, headers: { 'Content-Type': 'application/json' } });
    const data = await res.json().catch(() => null);
    if (!res.ok) throw Object.assign(new Error(problemText(data || { error: 'HTTP ' + res.status, code: res.status === 413 ? 'tooLarge' : '' })), { status: res.status });
    return data;
  }
  const post = (url, body) => call(url, { method: 'POST', body: JSON.stringify(body) });
  const workUrl = (tail = '') => '/api/ask/' + encodeURIComponent(S.work.id) + tail;

  /* ---------- opening ---------- */

  async function openAskView(key = '') {
    window.showAiPicker();
    const handed = handOver.take('ask');
    if (handed) { await startFrom(handed); return; }
    if (!key && S.run) key = S.work.id; // Coming back while it is still answering.
    if (!key) { showStart(); return; }
    if (S.work?.id === key) { renderAll(); return; }
    const seq = ++S.seq;
    const name = S.recent?.find(w => w.id === key)?.name || '';
    leaveWork();
    startLoading();
    renderAll();
    try {
      const view = await call('/api/ask/' + encodeURIComponent(key));
      if (seq !== S.seq) return;
      takeView(view);
    } catch (e) {
      if (seq !== S.seq) return;
      // Stay where the failure happened, with the reason and a way to try again,
      // instead of landing back on the start screen as if nothing was opened.
      S.loading = false;
      S.openError = { key, name, msg: e.message };
      renderAll();
    }
  }

  function leaveWork() {
    S.run?.abort();
    S.finding?.controller.abort();
    S.bulk?.controller.abort();
    clearTimeout(S.loadingTimer);
    Object.assign(S, fresh(), { work: null, rows: [], answers: {}, run: null, loading: false, loadingSlow: false, openError: null });
  }

  /* A load that finishes within a second never replaces the screen: the old one stays
     (out of reach) and the new one takes its place, so nothing flickers. */
  function startLoading() {
    S.loading = true;
    S.loadingSlow = false;
    clearTimeout(S.loadingTimer);
    S.loadingTimer = setTimeout(() => { S.loadingSlow = true; renderAll(); }, 1000);
  }

  function takeView(view) {
    clearTimeout(S.loadingTimer);
    S.loading = false;
    S.openError = null;
    S.work = view.work;
    if (view.rows) S.rows = view.rows;
    S.answers = view.answers || {};
    takeExtras(view);
    renderAll();
  }

  function showStart() {
    ++S.seq;
    leaveWork();
    renderAll();
    const seq = S.seq;
    homeSample.ready('voice').then(there => {
      S.sample = there;
      document.querySelector('#askBody [data-act=sample]')?.classList.toggle('hidden', !there);
    });
    loadRecent(seq);
  }

  function loadRecent(seq = S.seq) {
    S.recentError = null;
    call('/api/ask').then(r => {
      if (seq !== S.seq) return;
      S.recent = r.items || [];
      renderRecent();
    }).catch(e => {
      if (seq !== S.seq) return;
      S.recentError = e.message;
      renderRecent();
    });
  }

  async function startFrom(what) {
    const seq = ++S.seq;
    leaveWork();
    startLoading();
    renderAll();
    try {
      let files = null;
      if (what.files?.length) {
        files = await handOver.readFiles(what.files);
        if (!files) {
          if (seq !== S.seq) return;
          S.loading = false;
          S.openError = { what, name: what.files[0]?.name || '', msg: t('ask.openFailedHint') };
          renderAll();
          return;
        }
      }
      if (!files && !what.text?.trim() && !what.sample) { if (seq === S.seq) showStart(); return; }
      const hasVisual = !!(files && files.some(f => window.imageUi?.isPreviewable(f.name)));
      const macDefaultAi = hasVisual && !what.imageReadMode && typeof IS_MAC !== 'undefined' && IS_MAC;
      const imageReadMode = what.imageReadMode || (macDefaultAi ? 'ai' : null);
      const aiChoice = imageReadMode === 'ai' && !what.imageAiEngine ? window.imageUi?.currentAiChoice?.() : null;
      const view = await post('/api/ask', {
        files,
        text: files ? null : what.text,
        sample: what.sample,
        lang: getLang(),
        imageReadMode,
        imageAiEngine: what.imageAiEngine || aiChoice?.engine || null,
        imageAiModel: what.imageAiModel || aiChoice?.model || null
      });
      if (seq !== S.seq) return;
      takeView(view);
      if (state.view === 'ask') syncHash();
      // Sample definitions and checklists go in immediately without asking an AI to reword them.
      if (what.definedQuestions?.length) {
        await saveQuestions(S.work, what.definedQuestions.map((q, i) => ({ ...q, name: 'q' + (i + 1) })));
      } else if (what.items?.length) {
        await addChecklist({ items: what.items });
      } else if (what.asWritten && what.questions?.length) {
        await addChecklist({ text: what.questions.join('\n') });
      } else {
        for (const q of what.questions || []) addQuestion(q, false);
      }
    } catch (e) {
      if (seq !== S.seq) return;
      S.loading = false;
      if (S.work) { showToast(e.message, true); renderAll(); return; } // It opened; only what followed failed.
      S.openError = { what, name: what.files?.[0]?.name || '', msg: e.message };
      renderAll();
    }
  }

  const startFiles = files => startFrom({ files: [...files] });

  /* ---------- drawing ---------- */

  function renderAll() {
    if (state.view !== 'ask') return;
    const host = $('askBody');
    if (S.loading && !S.loadingSlow && host.innerHTML.trim()) { host.inert = true; host.setAttribute('aria-busy', 'true'); return; }
    host.inert = false;
    renderActions();
    window.renderChatContext?.();
    host.removeAttribute('aria-busy');
    if (S.loading) { host.innerHTML = `<div class="ask-empty" role="status">${esc(t('ask.loading'))}</div>`; host.dataset.work = ''; return; }
    if (!S.work && S.openError) {
      host.dataset.work = '';
      const f = S.openError;
      host.innerHTML = `<div class="ask-empty ask-failed" role="alert">
        <p><strong>${esc(f.name ? t('ask.openFailed', { name: f.name }) : t('ask.openFailedPlain'))}</strong></p>
        <p>${esc(f.msg)}</p>
        <div class="ask-drop-actions"><button type="button" class="btn btn-default" data-act="retryOpen">${esc(t('common.retry'))}</button>
          <button type="button" class="btn btn-ghost" data-act="another">${esc(t('ask.backToStart'))}</button></div>
      </div>`;
      return;
    }
    if (!S.work) {
      host.dataset.work = '';
      host.innerHTML = `<div class="ask-start">
        <p class="ask-lead">${esc(t('ask.start.lead'))}</p>
        <div class="ask-drop"><p>${esc(t('ask.start.drop'))}</p><div class="ask-drop-actions"><button type="button" class="btn btn-primary" data-act="pick">${esc(t('ask.start.pick'))}</button>
          <button type="button" class="btn btn-default${S.sample ? '' : ' hidden'}" data-act="sample">${esc(t('ask.start.sample'))}</button></div></div>
        <form class="ask-paste" data-form="paste">
          <label for="askPaste">${esc(t('ask.start.paste'))}</label>
          <textarea id="askPaste" rows="5"></textarea>
          <small>${esc(t('ask.start.pasteHint'))}</small>
          <button type="submit" class="btn btn-default">${esc(t('ask.start.pasteGo'))}</button>
        </form>
        <section id="askRecent" class="ask-recent" aria-live="polite"></section>
      </div>`;
      renderRecent();
      return;
    }

    // The question field is drawn once per work, so that typing (and Japanese conversion) is never disturbed.
    const mark = S.work.id + ':' + getLang() + ':' + S.work.sheet + ':' + S.work.headerRow;
    if (host.dataset.work !== mark) {
      const typed = $('askQuestion')?.value || '';
      const kind = $('askKind')?.value || 'auto';
      host.dataset.work = mark;
      host.innerHTML = `<div class="ask-open">
        <div id="askInfo" class="ask-info"></div>
        <form id="askAdd" class="ask-add" data-form="add">
          <label for="askQuestion">${esc(t('ask.add.label'))}</label>
          <div class="ask-add-line">
            <input id="askQuestion" type="text" maxlength="500" autocomplete="off" placeholder="${esc(t('ask.add.placeholder'))}">
            <select id="askKind" aria-label="${esc(t('ask.edit.kind'))}">${['auto', 'boolean', 'choice', 'score'].map(k => `<option value="${k}">${esc(t('ask.kind.' + k))}</option>`).join('')}</select>
            <button type="submit" class="btn btn-default">${esc(t('ask.add.button'))}</button>
          </div>
          <div class="ask-examples"><span>${esc(t('ask.add.examples'))}</span>${[1, 2, 3].map(n => `<button type="button" data-act="example" data-n="${n}">${esc(t('ask.ex' + n))}</button>`).join('')}</div>
          <p class="ask-hint">${esc(t('ask.add.reads'))}</p>
          <p id="askBusy" class="ask-hint hidden">${esc(t('ask.add.busy'))}</p>
          ${checklistHtml()}
        </form>
        <form id="askVague" class="ask-note ask-vague is-warn hidden" data-form="vague"></form>
        <div class="ask-bar">
          <div id="askRun" class="ask-run"></div>
          <div id="askSummary" class="ask-band"></div>
          <div id="askTools" class="ask-tools"></div>
          <button id="askAddToggle" type="button" class="btn btn-default btn-sm hidden" data-act="toggleAdd" aria-controls="askAdd">${esc(t('ask.add.open'))}</button>
          <details id="askAdded" class="ask-added hidden"><summary></summary><div>
            <div id="askAddedRows" class="item-table" role="group" aria-label="${esc(t('ask.added.label'))}"></div>
            <p class="ask-hint">${esc(t('ask.added.hint'))}</p></div></details>
        </div>
        <div id="askGroups" class="ask-groups"></div>
        <div id="askNotes" class="ask-notes"></div>
        <div class="ask-main">
          <div class="ask-grid-wrap"><div id="askGrid" class="ask-grid"></div></div>
          <div class="inspector-resizer" role="separator" tabindex="0" aria-orientation="vertical" aria-controls="askDetail" aria-valuemin="300" aria-label="${esc(t('ask.detail.resize'))}" title="${esc(t('ask.detail.resize'))}"></div>
          <aside id="askDetail" class="ask-detail hidden" aria-label="${esc(t('ask.detail'))}"></aside>
        </div>
      </div>`;
      $('askQuestion').value = typed;
      $('askKind').value = kind;
      if ($('askList')) {
        itemRows = null; // It reports its first count while it is being made.
        itemRows = itemTable.create($('askList'), { rows: S.items, heading: S.work.kind === 'documents', disabled: () => S.run, changed: renderListCount });
        renderListCount();
        handOver.dropZone($('askChecklist'), files => readList(files[0]));
      }
      new ResizeObserver(fitColumns).observe(host.querySelector('.ask-main'));
      setupInspectorResizer(host.querySelector('.ask-main > .inspector-resizer'));
      renderInfo();
    }
    renderInfoNotice();
    renderAdded();
    renderVague();
    renderRun();
    renderSummary();
    renderNotes();
    renderGrid();
    renderDetail();
  }

  function renderRecent() {
    const host = $('askRecent');
    if (!host) return;
    const items = S.recent;
    const failed = S.recentError ? `<div class="ask-note is-warn" role="alert"><p>${esc(t('ask.recentFailed'))} ${esc(S.recentError)}</p><button type="button" class="btn btn-default btn-sm" data-act="retryRecent">${esc(t('common.retry'))}</button></div>` : '';
    if (!items) { host.innerHTML = failed; return; }
    host.innerHTML = `<h2>${esc(t('ask.start.recent'))}</h2>` + failed + (items.length ? '<ul>' + items.map(w => `<li>
      <button type="button" class="ask-recent-open" data-act="open" data-id="${esc(w.id)}"><b>${esc(w.name)}</b><small>${esc(t('ask.recent.meta', { n: num(w.count), q: w.questions, date: new Date(w.updatedAt).toLocaleString(getLang(), { dateStyle: 'short', timeStyle: 'short' }) }))}</small></button>
      <button type="button" class="btn btn-ghost btn-sm" data-act="delete" data-id="${esc(w.id)}" aria-label="${esc(t('ask.recent.delete', { name: w.name }))}">✕</button></li>`).join('') + '</ul>'
      : `<p class="ask-hint">${esc(t('ask.start.none'))}</p>`);
  }

  function renderActions() {
    const host = $('askActions');
    if (!S.work) { host.innerHTML = ''; return; }
    const hasQuestions = S.work.questions.length > 0;
    host.innerHTML = (hasQuestions ? `<button type="button" class="btn btn-default" data-act="excel">${esc(t('ask.excel'))}</button>
      <button type="button" class="btn btn-default" data-act="every" ${!S.run ? '' : 'disabled'}>${esc(t('ask.every'))}</button>` : '')
      + `<button type="button" class="btn btn-default" data-act="another">${esc(t('ask.other'))}</button>`;
  }

  function looksLikeQuestionList() {
    const w = S.work;
    if (!w || w.kind !== 'documents' || w.count !== 1 || w.questions.length > 0 || S.rows.length !== 1) return false;
    const lines = contentOf(0).split('\n').map(l => l.trim()).filter(Boolean);
    return lines.length >= 2 && lines.length <= 60 && lines.filter(l => /[?？]$/.test(l)).length >= Math.ceil(lines.length * 0.6);
  }

  function renderInfoNotice() {
    const slot = $('askInfoNotice');
    if (!slot) return;
    slot.innerHTML = looksLikeQuestionList()
      ? `<div class="ask-note is-warn"><p>${esc(t('ask.looksLikeList', { name: S.work.name }))}</p><button type="button" class="btn btn-default btn-sm" data-act="another">${esc(t('ask.other'))}</button></div>`
      : looksLikeDocument()
        ? `<div class="ask-note is-warn"><p>${esc(t('ask.looksLikeDocument', { name: S.work.name }))}</p><button type="button" class="btn btn-default btn-sm" data-act="asDocument">${esc(t('ask.looksLikeDocument.go'))}</button></div>`
        : '';
  }

  /* A single workbook is a list or one document: only the person who has it can tell for sure. */
  const oneWorkbook = () => S.work?.files?.length === 1 && /\.xls[xm]$/i.test(S.work.files[0]);

  const looksLikeDocument = () => !!S.work?.looksLikeDocument && oneWorkbook() && !Object.keys(S.answers).length;

  function readAgain(options) {
    return queue(async work => {
      const view = await post(workUrl('/sheet'), options);
      if (S.work !== work) return;
      S.finding?.controller.abort();
      S.bulk?.controller.abort();
      Object.assign(S, fresh(), { queue: S.queue });
      $('askBody').dataset.work = '';
      takeView(view);
    });
  }

  function renderInfo() {
    const w = S.work;
    const problems = (w.problems || []).map(p => `${p.file} (${t('ask.problem.' + p.code)})`);
    $('askInfo').innerHTML = `<p class="ask-name"><b>${esc(w.name)}</b> <span>${esc(t(w.kind === 'documents' ? 'ask.count.docs' : 'ask.count.rows', { n: num(w.count) }))}</span></p>`
      + (w.truncated ? `<p class="ask-warn">${esc(t('ask.truncated', { n: num(w.count) }))}</p>` : '')
      + (problems.length ? `<p class="ask-warn">${esc(t('ask.unreadable', { list: problems.join(', ') }))}</p>` : '')
      + (oneWorkbook() ? `<form class="ask-sheet" data-form="sheet" ${w.kind === 'documents' ? 'data-as="document"' : ''}>
          <label>${esc(t('ask.readAs'))}<select id="askReadAs"><option value="list">${esc(t('ask.readAs.list'))}</option><option value="document" ${w.kind === 'documents' ? 'selected' : ''}>${esc(t('ask.readAs.document'))}</option></select></label>
          <label class="ask-as-list ${w.sheets?.length > 1 ? '' : 'hidden'}">${esc(t('ask.sheet'))}<select id="askSheetName">${(w.sheets || []).map(s => `<option ${s === w.sheet ? 'selected' : ''}>${esc(s)}</option>`).join('')}</select></label>
          <label class="ask-as-list ${w.sheets?.length > 1 ? '' : 'hidden'}">${esc(t('ask.headerRow'))}<input id="askHeaderRow" type="number" min="1" value="${esc(w.headerRow || '')}"></label>
          <button type="submit" class="btn btn-default btn-sm">${esc(t('ask.reread'))}</button></form>` : '')
      + '<div id="askInfoNotice"></div>';
  }

  const answeredAll = i => S.work.questions.length > 0 && S.work.questions.every(q => answerOf(i, q));
  const markedWrong = i => S.work.marks.some(m => m.row === i && !m.right);
  const worthALook = i => !!S.errors[i] || markedWrong(i) || S.work.questions.some(q => answerOf(i, q)?.unsure);
  const allRows = () => S.rows.map((_, i) => i);
  const remaining = () => S.work.questions.length ? allRows().filter(i => !answeredAll(i)) : [];

  /** Once there are answers the table comes first. The field is only hidden, never drawn again, and stays while something is typed in it. */
  function renderAdd() {
    const form = $('askAdd'), toggle = $('askAddToggle');
    const settled = !!S.run || Object.keys(S.answers).length > 0;
    const typed = !!$('askQuestion').value.trim() || S.items.some(i => !itemTable.blank(i));
    const open = !settled || (S.addOpen ?? typed);
    form.classList.toggle('hidden', !open);
    toggle.classList.toggle('hidden', !settled);
    toggle.setAttribute('aria-expanded', String(open));
  }

  function renderRun() {
    const host = $('askRun');
    if (!host) return;
    renderAdd();
    const busy = !!S.run;
    $('askQuestion').disabled = busy;
    if ($('askKind')) $('askKind').disabled = busy;
    document.querySelector('.ask-add button[type=submit]').disabled = busy;
    document.querySelectorAll('[data-act=example]').forEach(b => { b.disabled = busy; });
    $('askBusy').classList.toggle('hidden', !busy);
    renderListCount();
    if (busy) {
      const p = S.progress || { done: 0, total: 0 };
      // Kept while running so the Stop button does not lose the focus on every row.
      if (!host.querySelector('[data-act=stop]')) {
        host.innerHTML = `<button type="button" class="btn btn-default" data-act="stop">${esc(t('ask.run.stop'))}</button><progress></progress><span role="status"></span>`;
      }
      const bar = host.querySelector('progress');
      bar.max = p.total || 1;
      bar.value = p.done;
      host.querySelector('[role=status]').textContent = t('ask.run.progress', { done: num(p.done), total: num(p.total) });
      return;
    }
    const p = plan();
    let html = '';
    S.seen = '';
    if (!S.work.questions.length) {
      html = `<span class="ask-hint">${esc(t(S.pending.length ? 'ask.thinking' : 'ask.run.firstHint'))}</span>`;
    } else if (p.count) {
      html = sendHtml(p);
      S.seen = p.mark;
    } else {
      html = ''; // The counts line below already says every row is answered.
    }
    const had = host.contains(document.activeElement) ? document.activeElement.dataset : null;
    host.innerHTML = html + (S.note ? `<span class="ask-hint" role="status">${esc(S.note)}</span>` : '')
      + (S.mock ? `<span class="ask-warn">${esc(t('ask.run.mock'))}</span>` : '');
    if (had) [...host.querySelectorAll('button, input')].find(x => x.dataset.act === had.act && x.dataset.sendCol === had.sendCol)?.focus();
  }

  /* ---------- what is sent, confirmed in the bar above the table ---------- */

  const isSent = name => (S.send || S.work.sendColumns).includes(name);

  /** What pressing the button sends. mark is everything the user has to have seen before that. */
  function plan() {
    const w = S.work;
    const columns = w.columns.map(c => c.name).filter(isSent);
    const changed = columns.length !== w.sendColumns.length || columns.some(c => !w.sendColumns.includes(c));
    const answered = allRows().some(i => S.answers[i]);
    const left = changed && w.questions.length ? S.rows.length : remaining().length; // Other columns make every answer old.
    const started = answered && !changed;
    const trial = !started && left > TRY;
    const count = trial ? TRY : left;
    const judge = window.activeJudgeName();
    return { columns, changed, answered, left, started, trial, count, judge, mark: JSON.stringify([judge, count, columns]) };
  }

  function sendHtml(p) {
    const w = S.work, docs = w.kind === 'documents';
    const label = p.started ? t('ask.run.rest', { n: num(p.left) }) : p.trial ? t('ask.run.try') : t('ask.run.all', { n: num(p.left) });
    const facts = handOver.sendFacts({ count: p.count, docs, estimateMs: w.msPerRow ? w.msPerRow * p.count : null });
    const names = p.columns.map(columnName).join(t('ask.send.comma'));
    const personal = w.columns.filter(c => c.personal && p.columns.includes(c.name)).map(c => columnName(c.name));
    const fact = (name, html, title = '') => `<div><dt>${esc(name)}</dt><dd ${title ? `title="${esc(title)}"` : ''}>${html}</dd></div>`;
    // The table of documents has no headings for these columns, so they are ticked here.
    const columns = docs
      ? w.columns.map(c => `<label title="${esc(c.sample || '')}"><input type="checkbox" data-send-col="${esc(c.name)}" ${p.columns.includes(c.name) ? 'checked' : ''}>${esc(columnName(c.name))}</label>`).join('')
      : `${esc(names || '-')} <small>${esc(t('ask.send.of', { n: num(p.columns.length), total: num(w.columns.length) }))}</small>`;
    return `<div class="ask-send" role="group" aria-label="${esc(t('send.title'))}">
      <button type="button" class="btn btn-primary judge-mark" data-act="run" aria-describedby="askSendFacts" ${p.columns.length ? '' : 'disabled'}>${esc(label)}</button>
      <dl id="askSendFacts">${fact(t('ask.send.to'), esc(t('send.judgeSuffix', { name: p.judge })))}${fact(t('send.what'), esc(facts.what))}${fact(t('send.time'), esc(facts.time))}${fact(t('ask.send.columns'), columns, docs ? '' : names)}</dl>
      ${p.columns.length ? '' : `<p class="ask-bad" role="alert">${esc(t('send.none'))}</p>`}
      ${personal.length ? `<p class="ask-warn">${esc(t('ask.send.personal', { list: personal.join(t('ask.send.comma')) }))}</p>` : ''}
      ${p.changed && p.answered ? `<p class="ask-warn">${esc(t('ask.send.again'))}</p>` : ''}</div>`;
  }

  const sendNote = c => [c.personal ? t('send.personal') : '', isSent(c.name) ? '' : t('ask.col.notSent')].filter(Boolean).join(' · ');

  const columnHead = c => `<th scope="col" class="ask-v"><label class="ask-send-col"><input type="checkbox" data-send-col="${esc(c.name)}" ${isSent(c.name) ? 'checked' : ''} ${S.run ? 'disabled' : ''} aria-label="${esc(t('ask.send.column', { name: columnName(c.name) }))}" title="${esc(t('ask.send.column', { name: columnName(c.name) }))}"><span>${esc(columnName(c.name))}</span></label><small>${esc(sendNote(c))}</small></th>`;

  /**
   * A tick only counts once the button is pressed: until then no AI gets that column. Taking one out counts at once,
   * as long as there are no answers that it would empty.
   */
  function toggleSend(name, on) {
    if (S.run) return;
    const w = S.work;
    S.send = w.columns.map(c => c.name).filter(c => c === name ? on : isSent(c));
    if (S.note === t('ask.send.changed')) S.note = '';
    renderRun();
    for (const box of $('askGrid').querySelectorAll('[data-send-col]')) {
      box.closest('th').querySelector('small').textContent = sendNote(w.columns.find(c => c.name === box.dataset.sendCol));
    }
    if (on || Object.keys(S.answers).length) return;
    queue(work => {
      const keep = work.sendColumns.filter(isSent);
      if (!S.run && !Object.keys(S.answers).length && keep.length < work.sendColumns.length) return saveQuestions(work, work.questions, keep);
    });
  }

  function tile(filter, label, tone = '', hint = '') {
    const on = JSON.stringify(S.filter) === JSON.stringify(filter);
    return `<button type="button" class="ask-tile ${tone}" data-act="filter" data-filter="${esc(JSON.stringify(filter))}" aria-pressed="${on}" ${hint ? `title="${esc(hint)}"` : ''}>${esc(label)}</button>`;
  }

  /** The one line above the table: how far it is, and what to list. */
  function bandHtml(done, total, filters, detail = '', offer = '') {
    const all = done === total;
    return `<b class="${all ? 'ask-done' : ''}" ${detail ? `title="${esc(detail)}"` : ''}>${esc(t('ask.sum.answered', { total: num(total), done: num(done) }))}</b>`
      + (detail ? `<span class="ask-total kit-sr">${esc(detail)}</span>` : '')
      + (filters ? `<div class="ask-filters" role="group" aria-label="${esc(t('ask.sum.filters'))}"><button type="button" class="ask-tile" data-act="clear" aria-pressed="${!S.filter}">${esc(t('ask.sum.all', { n: num(total) }))}</button>${filters}</div>` : '')
      + (offer || spotOffer());
  }

  /** Draws and puts the focus back on the button that had it. */
  function drawBand(host, html) {
    const had = host.contains(document.activeElement) ? document.activeElement.dataset : null;
    host.innerHTML = html;
    if (had) [...host.querySelectorAll('button')].find(b => b.dataset.act === had.act && b.dataset.filter === had.filter)?.focus();
  }

  function renderSummary() {
    const host = $('askSummary');
    if (!host) return;
    const w = S.work;
    if (isMatrix()) { renderMatrixSummary(host); return; }
    const groupHost = $('askGroups');
    if (!w.questions.length || !Object.keys(S.answers).length && !Object.keys(S.errors).length) { host.innerHTML = groupHost.innerHTML = ''; return; }
    const rows = allRows();
    const done = rows.filter(answeredAll).length;
    const look = rows.filter(worthALook).length;
    const groups = w.questions.map(q => {
      const answers = rows.map(i => answerOf(i, q)).filter(Boolean);
      if (!answers.length) return '';
      let tiles;
      if (q.kind === 'boolean') {
        const yes = answers.filter(a => a.kind === 'boolean' && a.probability >= 0.5).length;
        const no = answers.filter(a => a.kind === 'boolean' && a.probability < 0.5).length;
        tiles = tile({ q: q.name, value: 'true' }, t('ask.sum.yes', { n: num(yes) })) + tile({ q: q.name, value: 'false' }, t('ask.sum.no', { n: num(no) }));
      } else {
        const values = q.kind === 'choice' ? q.options.map(o => o.value) : q.levels.map(l => l.label);
        tiles = values.map(v => [v, answers.filter(a => a.value === v).length]).filter(x => x[1])
          .map(([v, n]) => tile({ q: q.name, value: v }, t('ask.sum.value', { v, n: num(n) }))).join('');
      }
      const unsure = answers.filter(a => a.unsure).length;
      return `<div class="ask-group"><span title="${esc(q.instructions)}">${esc(q.instructions)}</span>${tiles}${unsure ? tile({ q: q.name, unsure: true }, t('ask.sum.unsure', { n: num(unsure) }), 'is-warn') : ''}</div>`;
    }).join('');
    drawBand(host, bandHtml(done, rows.length, tile({ look: true }, t('ask.sum.look', { n: num(look) }), look ? 'is-warn' : '')));
    drawBand(groupHost, groups);
  }

  function matches(i) {
    const f = S.filter;
    if (!f) return true;
    if (f.look) return worthALook(i);
    if (f.bad) return S.work.questions.some(q => cellState(i, q).cls === 'no');
    if (f.wrong) return markedWrong(i);
    if (f.state) return S.work.questions.some(q => (!f.q || q.name === f.q) && cellState(i, q).cls === f.state);
    const q = questionOf(f.q);
    const a = q && answerOf(i, q);
    if (!a) return false;
    if (f.unsure) return a.unsure;
    return q.kind === 'boolean' ? a.kind === 'boolean' && String(a.probability >= 0.5) === f.value : a.value === f.value;
  }

  /** The rows listed, in order. The table, the detail's previous / next and Excel all use it. */
  function visible() {
    const rows = allRows().filter(matches);
    if (S.sort === 'bad') {
      const score = new Map(rows.map(i => { const c = rowCounts(i); return [i, c.no + c.unsure]; }));
      rows.sort((a, b) => score.get(b) - score.get(a) || a - b);
    }
    return rows;
  }

  function chip(a) {
    if (a.kind === 'refused') return `<span class="ask-chip is-warn">${esc(t('ask.failed'))}</span>`;
    const label = a.kind === 'boolean' ? t(a.probability >= 0.5 ? 'ask.yes' : 'ask.no') : a.value;
    return `<span class="ask-chip${a.unsure ? ' is-warn' : ''}">${esc(label)}</span>${a.unsure ? `<em class="ask-flag">${esc(t('ask.check'))}</em>` : ''}`;
  }

  function answerCell(i, q) {
    const a = answerOf(i, q);
    const inner = a ? chip(a) : S.errors[i] ? `<span class="ask-bad">${esc(t('ask.failed'))}</span><small class="ask-reason" title="${esc(S.errors[i])}">${esc(S.errors[i])}</small>`
      : `<span class="ask-none">${esc(t('ask.none'))}</span>`;
    return `<td class="ask-a" data-q="${esc(q.name)}">${inner}</td>`;
  }

  function rowHtml(i) {
    const w = S.work;
    return `<tr data-row="${i}" tabindex="0" class="${S.open === i ? 'is-open' : ''}" aria-label="${esc(t('ask.detail.open', { n: i + 1 }))}">
      <th scope="row" class="ask-no">${i + 1}</th>
      ${w.columns.map(c => { const v = textOf(S.rows[i][c.name]); return `<td class="ask-v${v.length > 40 ? ' is-long' : ''}"><div>${esc(v.length > 400 ? v.slice(0, 400) + '…' : v)}</div></td>`; }).join('')}
      ${w.questions.map(q => answerCell(i, q)).join('')}
      ${S.pending.map(() => `<td class="ask-a"><span class="ask-none">…</span></td>`).join('')}
    </tr>`;
  }

  /** The heading of a column opens what the question says; next to it is the button that removes it. */
  const headButton = (q, text) => `<button type="button" class="ask-q-name" data-act="edit" data-q="${esc(q.name)}" title="${esc(t('ask.col.open', { q: q.instructions }))}" ${S.run ? 'disabled' : ''}><span>${esc(text)}</span></button>`;
  const removeButton = q => `<button type="button" class="ask-q-remove" data-act="remove" data-q="${esc(q.name)}" aria-label="${esc(t('ask.col.removeNamed', { q: q.instructions }))}" title="${esc(t('ask.col.remove'))}" ${S.run ? 'disabled' : ''}>${TREE_ICONS.trash}</button>`;

  /* One function draws the table, so that another view of the same work can replace it. */
  function renderGrid() {
    const host = $('askGrid');
    if (!host) return;
    const matrix = isMatrix();
    host.classList.toggle('is-matrix', matrix);
    renderOrder();
    if (matrix) { renderMatrix(host); fitColumns(); return; }
    const w = S.work;
    const rows = visible();
    const focused = host.contains(document.activeElement) ? document.activeElement.closest('tr[data-row]')?.dataset.row : null;
    const ticked = host.contains(document.activeElement) ? document.activeElement.dataset.sendCol : null;
    const questionHead = q => `<th scope="col" class="ask-q"><div class="ask-q-head">${headButton(q, q.instructions)}<small>${esc(kindName(q.kind))}</small></div>
      <div class="ask-q-tools">${removeButton(q)}</div></th>`;
    host.innerHTML = `<table><thead><tr><th scope="col" class="ask-no">#</th>
        ${w.columns.map(columnHead).join('')}
        ${w.questions.map(questionHead).join('')}
        ${S.pending.map(p => `<th scope="col" class="ask-q"><div class="ask-q-head"><span>${esc(p.text)}</span><small role="status">${esc(t('ask.thinking'))}</small></div></th>`).join('')}
      </tr></thead><tbody>${rows.slice(0, S.shown).map(rowHtml).join('')}</tbody></table>`
      + (rows.length ? '' : `<p class="ask-empty">${esc(t('ask.noRows'))}</p>`)
      + (rows.length > S.shown ? `<button type="button" class="btn btn-default ask-more" data-act="more">${esc(t('ask.more', { n: num(Math.min(PAGE, rows.length - S.shown)) }))}</button>` : '');
    fitColumns();
    if (focused != null) host.querySelector(`tr[data-row="${focused}"]`)?.focus();
    if (ticked != null) [...host.querySelectorAll('[data-send-col]')].find(x => x.dataset.sendCol === ticked)?.focus();
  }

  /** The widths come from the room without the detail, so that opening it moves neither a column nor the height of the headings. */
  function fitColumns() {
    const main = document.querySelector('#askBody .ask-main'), table = $('askGrid')?.querySelector('table');
    if (!main?.clientWidth || !table) return;
    const room = main.clientWidth - 18; // The border and the scroll bar of the table.
    if (!table.matches('.ask-matrix')) { table.style.minWidth = room + 'px'; return; }
    const [doc, ...cols] = table.querySelectorAll('col');
    const name = window.innerWidth <= 640 ? 128 : 260;
    const least = cols.map(c => c.dataset.wide ? 110 : 70);
    const free = room - name - least.reduce((a, b) => a + b, 0);
    const more = Math.max(0, Math.min(54, Math.floor(free / cols.length)));
    doc.style.width = name + 'px';
    cols.forEach((c, n) => { c.style.width = least[n] + more + 'px'; });
    table.style.width = name + least.reduce((a, b) => a + b + more, 0) + 'px';
  }

  /** While answering only the cells of the row change; the table is not drawn again. */
  function patchRow(i) {
    const tr = $('askGrid')?.querySelector(`tr[data-row="${i}"]`);
    if (!tr) return;
    if (isMatrix()) { patchCells(tr, i); return; }
    const cells = [...tr.querySelectorAll('td[data-q]')];
    for (const td of cells) {
      const q = questionOf(td.dataset.q);
      if (q) td.outerHTML = answerCell(i, q);
    }
  }

  function percent(p) { return Math.round((p || 0) * 100) + '%'; }

  function answerDetail(i, q) {
    const a = answerOf(i, q);
    let body;
    if (!a) body = S.errors[i] ? `<p class="ask-bad">${esc(t('ask.failed'))}: ${esc(S.errors[i])}</p>` : `<p class="ask-none">${esc(t('ask.none'))}</p>`;
    else if (a.kind === 'refused') body = `<p>${chip(a)}</p><p class="ask-hint">${esc(a.reason || t('ask.refused'))}</p>`;
    else if (a.kind === 'boolean') {
      body = `<p>${chip(a)} <span class="ask-pct">${esc(t(a.probability >= 0.5 ? 'ask.yes' : 'ask.no'))} ${percent(a.confidence)}</span></p>`;
    } else {
      body = `<p>${chip(a)} <span class="ask-pct">${percent(a.confidence)}</span></p><ul class="ask-probs">`
        + Object.entries(a.probabilities || {}).sort((x, y) => y[1] - x[1]).map(([k, v]) => `<li><span>${esc(k)}</span><span>${percent(v)}</span></li>`).join('') + '</ul>';
    }
    return `<div class="ask-detail-q"><h3>${esc(q.instructions)}</h3>${body}${a?.unread ? `<p class="ask-warn">${a.cutAt ? esc(t('ask.grid.partly', { n: num(a.cutAt) })) + ' ' : ''}${esc(unreadText(a))}</p>` : ''}</div>`;
  }

  function renderDetail() {
    const host = $('askDetail');
    if (!host) return;
    const i = S.open;
    host.classList.toggle('hidden', i == null);
    host.parentElement.classList.toggle('has-detail', i != null);
    host.parentElement.classList.toggle('is-docs', isMatrix());
    if (i == null) { host.innerHTML = ''; S.shownCell = ''; return; }
    if (isMatrix()) { renderCellDetail(host, i); return; }
    const rows = visible();
    const at = rows.indexOf(i);
    const focused = host.contains(document.activeElement) ? document.activeElement.dataset.act : null;
    const docFile = S.work.kind === 'documents' ? textOf(S.rows[i]?.fileName) : '';
    const previewHtml = docFile && window.imageUi?.isPreviewable(docFile)
      ? window.imageUi.previewBoxHtml(workUrl('/preview?file=' + encodeURIComponent(docFile)), docFile)
      : '';
    host.innerHTML = `<header><h2>${esc(t('ask.row', { n: i + 1 }))}</h2>
        <button type="button" class="btn btn-default btn-sm" data-act="prev" ${at > 0 ? '' : 'disabled'}>${esc(t('ask.detail.prev'))}</button>
        <button type="button" class="btn btn-default btn-sm" data-act="next" ${at >= 0 && at < rows.length - 1 ? '' : 'disabled'}>${esc(t('ask.detail.next'))}</button>
        <button type="button" class="btn btn-ghost btn-sm" data-act="close">${esc(t('ask.detail.close'))}</button></header>
      ${previewHtml}
      ${S.work.questions.map(q => answerDetail(i, q)).join('')}
      <dl>${S.work.columns.map(c => `<dt>${esc(columnName(c.name))}</dt><dd>${esc(textOf(S.rows[i][c.name]))}</dd>`).join('')}</dl>`;
    window.imageUi?.mountPreviews(host);
    if (focused) host.querySelector(`[data-act="${focused}"]:not(:disabled)`)?.focus();
  }

  function openRow(i) {
    S.open = i;
    if (i == null) S.openQ = null;
    $('askGrid').querySelectorAll('tr[data-row]').forEach(tr => tr.classList.toggle('is-open', +tr.dataset.row === i));
    renderDetail();
    window.renderChatContext?.();
  }

  function step(by) {
    const rows = visible();
    const next = rows[rows.indexOf(S.open) + by];
    if (next == null) return;
    if (rows.indexOf(next) >= S.shown) { S.shown += PAGE; renderGrid(); }
    openRow(next);
    $('askGrid').querySelector(`tr[data-row="${next}"]`)?.scrollIntoView({ block: 'nearest' });
  }

  /* ---------- questions whose standard is not written ---------- */

  /** Drawn again only when the questions in it change, so that typing (and Japanese conversion) is never disturbed. */
  function renderVague() {
    const host = $('askVague');
    if (!host) return;
    const items = S.vague.map(v => ({ ...v, q: questionOf(v.question) })).filter(v => v.q);
    const mark = JSON.stringify(items.map(v => [v.question, v.q.instructions]));
    host.classList.toggle('hidden', !items.length);
    if (host.dataset.mark !== mark) {
      const typed = new Map([...host.querySelectorAll('textarea')].map(el => [el.dataset.of, el.value]));
      const focused = host.contains(document.activeElement) ? document.activeElement.dataset.of : null;
      const open = new Set([...host.querySelectorAll('details[open]')].map(el => el.dataset.of));
      const isOpen = v => open.has(v.question);
      const first = items.some(isOpen) ? null : items[0]; // Several open ones would push the table off the screen.
      const field = (v, name) => {
        const of = JSON.stringify([v.question, v.q.instructions, name]);
        return `<label>${esc(t('ask.edit.' + name))}<textarea rows="1" maxlength="500" data-q="${esc(v.question)}" data-field="${name}" data-of="${esc(of)}" placeholder="${esc(t('ask.vague.' + name))}">${esc(typed.get(of) || '')}</textarea></label>`;
      };
      host.dataset.mark = mark;
      host.innerHTML = items.length ? `<p><b>${esc(t('ask.vague.title'))}</b></p><p>${esc(t('ask.vague.lead'))}</p>`
        + items.map(v => `<details data-of="${esc(v.question)}" ${v === first || isOpen(v) ? 'open' : ''}><summary>${esc(t('ask.vague.word', { q: v.q.instructions, word: v.word }))}</summary>
            <div class="ask-vague-fields">${field(v, 'whenTrue')}${field(v, 'whenFalse')}</div>
            <button type="button" class="btn btn-ghost btn-sm" data-act="asIs" data-q="${esc(v.question)}">${esc(t('ask.vague.asIs'))}</button></details>`).join('')
        + `<button type="submit" class="btn btn-default btn-sm">${esc(t('ask.vague.save'))}</button>` : '';
      if (focused) [...host.querySelectorAll('textarea')].find(el => el.dataset.of === focused)?.focus();
    }
    host.querySelectorAll('button').forEach(b => { b.disabled = !!S.run; });
  }

  function saveStandards() {
    if (S.run) return;
    const filled = {};
    for (const el of $('askVague').querySelectorAll('textarea')) {
      if (el.value.trim()) (filled[el.dataset.q] ||= {})[el.dataset.field] = el.value.trim();
    }
    if (!Object.keys(filled).length) { $('askVague').querySelector('textarea')?.focus(); return; }
    queue(work => {
      S.check = null;
      return saveQuestions(work, work.questions.map(q => filled[q.name] ? { ...q, ...filled[q.name] } : q));
    });
  }

  function askAsIs(name) {
    if (S.run) return;
    queue(async work => {
      const view = await call('/api/ask/' + encodeURIComponent(work.id), { method: 'PUT', body: JSON.stringify({ asIs: [name] }) });
      if (S.work === work) takeView({ ...view, work: Object.assign(work, view.work), rows: null });
    });
  }

  /* ---------- notes: arithmetic, "other", spot check, saved ---------- */

  const isOther = v => !!v && (v.includes('その他') || v.toLowerCase().startsWith('other'));

  function crowdedOther() {
    for (const q of S.work.questions.filter(q => q.kind === 'choice')) {
      const answers = allRows().map(i => answerOf(i, q)).filter(Boolean);
      const others = answers.filter(a => isOther(a.value)).length;
      if (others && others > answers.length / 10) return { q, n: others };
    }
    return null;
  }

  const sureRows = () => allRows().filter(i => answeredAll(i) && S.work.questions.every(q => !answerOf(i, q).unsure && answerOf(i, q).kind !== 'refused'));

  function renderNotes() {
    const host = $('askNotes');
    if (!host) return;
    const html = [];
    if (S.work?.ocrWarning && window.imageUi) {
      html.push(window.imageUi.warningBannerHtml(S.work.ocrWarning));
    }
    if (S.saved) {
      html.push(`<div class="ask-note is-ok"><p>${esc(t('ask.every.saved', { folder: S.saved.folderPath }))}${S.saved.wroteFile && S.work.kind === 'table' ? ' ' + esc(t('ask.every.savedCsv')) : ''}</p>
        <button type="button" class="btn btn-primary btn-sm" data-act="useIt">${esc(t('ask.every.open'))}</button></div>`);
    }
    for (const name of S.math) {
      const q = questionOf(name);
      if (q) html.push(`<div class="ask-note is-warn"><p>${esc(t('ask.math', { q: q.instructions }))}</p></div>`);
    }
    const crowded = !S.run && crowdedOther();
    if (crowded) {
      const o = S.other?.q === crowded.q.name ? S.other : null;
      html.push(`<div class="ask-note"><p>${esc(t('ask.other.ask', { q: crowded.q.instructions, n: num(crowded.n) }))}</p>`
        + (o?.options ? o.options.map((x, i) => `<label><input type="checkbox" data-other="${i}" checked> <b>${esc(x.value)}</b> ${esc(x.description || '')}</label>`).join('')
            + (o.options.length ? `<button type="button" class="btn btn-default btn-sm" data-act="addOptions">${esc(t('ask.other.add'))}</button>` : `<p class="ask-hint">${esc(t('ask.other.none'))}</p>`)
          : `<button type="button" class="btn btn-default btn-sm ai-mark" data-act="suggest" data-q="${esc(crowded.q.name)}" ${o?.busy ? 'disabled' : ''}>${esc(t(o?.busy ? 'ask.other.thinking' : 'ask.other.suggest'))}</button>`)
        + '</div>');
    }
    if (!S.run && S.check) html.push(spotHtml());
    const focused = host.contains(document.activeElement) ? document.activeElement.closest('[data-act]') : null;
    host.innerHTML = html.join('');
    if (focused) host.querySelector(`[data-act="${focused.dataset.act}"]`)?.focus();
  }

  function spotOffer() {
    if (S.run || S.check) return '';
    const sure = sureRows().length, label = t('ask.spot.offer', { n: num(sure) });
    return sure && !remaining().length || sure >= 5
      ? `<button type="button" class="btn btn-ghost btn-sm" data-act="spot" title="${esc(label)}" aria-label="${esc(label)}">${esc(t('ask.spot.short'))}</button>` : '';
  }

  function spotHtml() {
    const c = S.check;
    const i = c.rows[c.at];
    if (i == null) {
      const wrong = S.work.questions.filter(q => c.rows.some(r => c.said[r]?.[q.name] === false));
      const ok = c.rows.filter(r => Object.values(c.said[r] || {}).every(Boolean)).length;
      return `<div class="ask-note ${wrong.length ? 'is-warn' : 'is-ok'}" data-spot="result"><p><b>${esc(t('ask.spot.result', { n: c.rows.length, ok }))}</b></p>`
        + (wrong.length ? `<p>${esc(t('ask.spot.fix'))}</p>` + wrong.map(q => `<button type="button" class="btn btn-default btn-sm" data-act="edit" data-q="${esc(q.name)}">${esc(t('ask.spot.editQ', { q: q.instructions }))}</button>`).join('') : '')
        + `<button type="button" class="btn btn-ghost btn-sm" data-act="spotClose">${esc(t('ask.spot.close'))}</button></div>`;
    }
    return `<div class="ask-note ask-spot"><p><b>${esc(t('ask.spot.title', { n: c.rows.length, i: c.at + 1 }))}</b></p>
      <dl>${S.work.columns.filter(x => S.work.sendColumns.includes(x.name)).map(x => `<dt>${esc(columnName(x.name))}</dt><dd>${esc(textOf(S.rows[i][x.name]))}</dd>`).join('')}</dl>
      ${S.work.questions.map(q => {
        const said = c.said[i]?.[q.name];
        return `<div class="ask-spot-q"><span>${esc(q.instructions)}</span>${answerOf(i, q) ? chip(answerOf(i, q)) : ''}
          <button type="button" class="btn btn-default btn-sm" data-act="right" data-q="${esc(q.name)}" aria-pressed="${said === true}">${esc(t('ask.spot.right'))}</button>
          <button type="button" class="btn btn-default btn-sm" data-act="wrong" data-q="${esc(q.name)}" aria-pressed="${said === false}">${esc(t('ask.spot.wrong'))}</button></div>`;
      }).join('')}</div>`;
  }

  function startSpot() {
    const rows = sureRows();
    for (let i = rows.length - 1; i > 0; i--) {
      const j = Math.floor(Math.random() * (i + 1));
      [rows[i], rows[j]] = [rows[j], rows[i]];
    }
    S.check = { rows: rows.slice(0, 5).sort((a, b) => a - b), at: 0, said: {} };
    renderSummary();
    renderNotes();
    $('askNotes').querySelector('.ask-spot [data-act=right]')?.focus();
  }

  async function judge(name, right) {
    const work = S.work, c = S.check, i = c.rows[c.at];
    try {
      await post(workUrl('/marks'), { row: i, question: name, right });
    } catch (e) { showToast(e.message, true); return; }
    if (S.work !== work || S.check !== c || c.rows[c.at] !== i) return;
    work.marks = work.marks.filter(m => !(m.row === i && m.question === name)).concat({ row: i, question: name, right });
    (c.said[i] ||= {})[name] = right;
    if (work.questions.every(q => name === q.name || c.said[i][q.name] !== undefined)) c.at++;
    renderNotes();
    renderSummary();
  }

  /* ---------- questions ---------- */

  /** Changes to the work go out one at a time, so that two never overwrite each other. */
  function queue(job) {
    const work = S.work;
    S.queue = S.queue.then(async () => {
      if (S.work !== work) return;
      try { await job(work); } catch (e) { showToast(e.message, true); }
    });
    return S.queue;
  }

  async function saveQuestions(work, questions, sendColumns = work.sendColumns, labels) {
    const view = await call('/api/ask/' + encodeURIComponent(work.id), { method: 'PUT', body: JSON.stringify({ questions, sendColumns, labels }) });
    if (S.work !== work) return;
    takeView({ ...view, work: Object.assign(work, view.work), rows: null });
  }

  function newName(questions) {
    let n = 1;
    while (questions.some(q => q.name.toLowerCase() === 'q' + n)) n++;
    return 'q' + n;
  }

  const defaultScoreLevels = () => getLang() === 'ja'
    ? [{ label: '低い' }, { label: '中くらい' }, { label: '高い' }]
    : [{ label: 'Low' }, { label: 'Medium' }, { label: 'High' }];
  const otherCategory = () => getLang() === 'ja'
    ? { value: 'その他・分からない', description: 'どれにも当てはまらない、または判断できない' }
    : { value: 'Other or cannot tell', description: 'None of the others, or it cannot be told' };
  const shortErr = text => String(text || '').replace(/\s+/g, ' ').trim().slice(0, 140);

  /** withRows: the first rows go to the writing AI too. The field on this screen says so; a question handed over from Home was promised that no row leaves before the user has seen what is sent. */
  async function addQuestion(text, withRows = true, forcedKind = 'auto') {
    const work = S.work;
    if (!work || S.run || !text.trim()) return;
    const raw = text.trim();

    if (forcedKind === 'boolean') {
      return addChecklist({ text: raw });
    }
    if (forcedKind === 'choice' && !/[(\uff08].*[・/／、,|｜].*[)\uff09]/.test(raw)) {
      openQuestionModal(null, { kind: 'choice', instructions: raw, notice: t('ask.choiceNeedManual') });
      return;
    }
    if (forcedKind === 'score' && !/段階|levels?|stages?|point/i.test(raw)) {
      return queue(async w => {
        const name = newName(w.questions);
        await saveQuestions(w, [...w.questions, { kind: 'score', name, instructions: raw, levels: defaultScoreLevels() }]);
      });
    }

    const pending = { text: raw };
    S.pending.push(pending);
    renderRun();
    renderGrid();
    try {
      const ai = await handOver.writingAi();
      const draft = await post('/api/ask/draft', { id: withRows ? work.id : null, text: pending.text, mode: 'live', ...(ai || {}) });
      if (S.work !== work) return;
      S.pending = S.pending.filter(p => p !== pending);

      if (draft.wantedKind === 'choice' && !draft.drafted) {
        renderRun();
        renderGrid();
        openQuestionModal(null, {
          kind: 'choice',
          instructions: draft.question?.instructions || pending.text,
          label: draft.label || '',
          notice: draft.error ? t('ask.choiceNeedManualErr', { error: shortErr(draft.error) }) : t('ask.choiceNeedManual')
        });
        return;
      }

      await queue(async w => {
        const name = newName(w.questions);
        const question = { ...draft.question, name };
        if (draft.needsMath) S.math.push(question.name);
        if (draft.question?.kind === 'score' && draft.error) showToast(t('ask.scoreFallback', { error: shortErr(draft.error) }));
        else if (!draft.drafted) showToast(t('ask.draftedPlain'));
        const labels = draft.label ? { ...w.labels, [name]: draft.label } : undefined;
        await saveQuestions(w, [...w.questions, question], w.sendColumns, labels);
      });
    } catch (e) {
      if (S.work === work) showToast(e.message, true);
    } finally {
      if (S.work === work && S.pending.includes(pending)) {
        S.pending = S.pending.filter(p => p !== pending);
        renderRun();
        renderGrid();
      }
    }
  }

  /* ---------- the questions already added, in the same fields as the table of new items ---------- */

  const PARTS = ['label', 'question', 'whenTrue', 'whenFalse'];
  const partOf = (q, part) => (part === 'label' ? S.work.labels?.[q.name] : part === 'question' ? q.instructions : q[part]) || '';
  const choicesOf = q => (q.options?.map(o => o.value) || q.levels?.map(l => l.label) || []).join(getLang() === 'ja' ? '・' : ', ');

  /** Fields keep what is being typed: only a change of the rows themselves draws them again. */
  function renderAdded() {
    const box = $('askAdded'), host = $('askAddedRows');
    if (!box) return;
    const questions = S.work.questions, documents = S.work.kind === 'documents';
    box.classList.toggle('hidden', !questions.length);
    const summary = box.querySelector('summary');
    summary.textContent = t('ask.added.label') + ' ' + num(questions.length);
    summary.title = t('ask.added.title', { n: num(questions.length) });
    const field = (q, i, part) => `<label class="is-${part}"><span>${esc(t('items.' + part))}</span><textarea rows="1" maxlength="${part === 'label' ? 16 : 500}" data-q="${esc(q.name)}" data-part="${part}"></textarea></label>`;
    const shape = JSON.stringify([getLang(), documents, questions.map(q => [q.name, q.kind, q.kind === 'boolean' ? '' : choicesOf(q)])]);
    const at = host.contains(document.activeElement) ? document.activeElement : null;
    const typing = at?.matches('textarea') ? { q: at.dataset.q, part: at.dataset.part, value: at.value, from: at.selectionStart, to: at.selectionEnd } : null;
    if (host.dataset.shape !== shape) {
      host.dataset.shape = shape;
      host.classList.toggle('is-plain', !documents);
      host.innerHTML = `<div class="item-head" aria-hidden="true">${PARTS.map(p => `<span class="is-${p}">${esc(t('items.' + p))}</span>`).join('')}</div>`
        + questions.map((q, i) => `<div class="item-row" data-i="${i}">${field(q, i, 'label')}${field(q, i, 'question')}${q.kind === 'boolean' ? field(q, i, 'whenTrue') + field(q, i, 'whenFalse')
          : `<button type="button" class="ask-added-kind" data-act="edit" data-q="${esc(q.name)}" title="${esc(t('ask.added.choices'))}"><b>${esc(kindName(q.kind))}</b> ${esc(choicesOf(q))}</button>`}
          <button type="button" class="btn btn-ghost btn-sm" data-act="remove" data-q="${esc(q.name)}" aria-label="${esc(t('ask.col.removeNamed', { q: q.instructions }))}" title="${esc(t('ask.col.remove'))}">✕</button></div>`).join('');
    }
    for (const el of host.querySelectorAll('textarea')) {
      const mine = typing && el.dataset.q === typing.q && el.dataset.part === typing.part;
      if (mine && el !== document.activeElement) { el.value = typing.value; el.focus(); el.setSelectionRange(typing.from, typing.to); }
      else if (!mine) el.value = partOf(questionOf(el.dataset.q), el.dataset.part);
    }
    for (const el of host.querySelectorAll('textarea, button')) el.disabled = !!S.run;
  }

  // Leaving a field by pressing a button saves it; what that redraws must not take the button away before it is released.
  let released = Promise.resolve(), release = () => {};
  addEventListener('pointerdown', () => { release(); released = Promise.race([new Promise(r => { release = r; }), new Promise(r => setTimeout(r, 1000))]); }, true);
  for (const type of ['pointerup', 'pointercancel']) addEventListener(type, () => setTimeout(() => release()), true);

  /** Saved when the field is left. Only a question that says something else than before is answered again. */
  function saveField(el) {
    const { q: name, part } = el.dataset, value = el.value.trim(), before = questionOf(name);
    if (!before || value === partOf(before, part)) return;
    if (part === 'question' && !value) { el.value = before.instructions; showToast(t('ask.added.empty'), true); return; }
    queue(async work => {
      await released;
      if (S.work !== work || !questionOf(name)) return;
      if (part !== 'label') { S.check = null; if (S.filter?.q === name) S.filter = null; }
      const questions = part === 'label' ? work.questions : work.questions.map(q => q.name === name ? { ...q, [part === 'question' ? 'instructions' : part]: value } : q);
      try { await saveQuestions(work, questions, work.sendColumns, part === 'label' ? { ...work.labels, [name]: value } : undefined); }
      catch (e) { renderAdded(); throw e; }
    });
  }

  function removeQuestion(name) {
    const q = questionOf(name);
    openConfirmModal(t('ask.col.removeTitle', { q: q.instructions.length > 40 ? q.instructions.slice(0, 40) + '…' : q.instructions }), t('ask.col.removeMessage', { q: q.instructions }), () => queue(work => {
      if (S.filter?.q === name) S.filter = null;
      S.check = null;
      if (S.openQ === name) { S.open = null; S.openQ = null; }
      return saveQuestions(work, work.questions.filter(x => x.name !== name));
    }), { okLabel: t('ask.col.remove'), destructive: true });
  }

  function editQuestion(name) {
    openQuestionModal(name);
  }

  function openQuestionModal(name, seed = null) {
    if (S.run || !S.work) return;
    const isNew = !name;
    const original = isNew
      ? { kind: seed?.kind || 'choice', instructions: seed?.instructions || '', options: [{ value: '' }, { value: '' }, otherCategory()] }
      : questionOf(name);
    const q = JSON.parse(JSON.stringify(original));
    const documents = S.work.kind === 'documents';
    let label = isNew ? (seed?.label || '') : (S.work.labels?.[name] || '');
    const lines = () => q.kind === 'choice' ? (q.options ||= [{ value: '' }, { value: '' }]) : (q.levels ||= [{ label: '' }, { label: '' }, { label: '' }]);
    const key = () => q.kind === 'choice' ? 'value' : 'label';
    const fields = () => q.kind === 'boolean'
      ? ['whenTrue', 'whenFalse'].map(f => `<label>${esc(t('ask.edit.' + f))}<textarea rows="2" data-field="${f}">${esc(q[f] || '')}</textarea></label>`).join('')
      : `<fieldset><legend>${esc(t(q.kind === 'choice' ? 'ask.edit.options' : 'ask.edit.levels'))}</legend>${lines().map((o, i) => `<div class="ask-edit-line">
          <input type="text" data-line="${i}" data-part="${key()}" value="${esc(o[key()] || '')}" aria-label="${esc(t('ask.edit.name'))}" placeholder="${esc(t('ask.edit.name'))}">
          <input type="text" data-line="${i}" data-part="description" value="${esc(o.description || '')}" aria-label="${esc(t('ask.edit.desc'))}" placeholder="${esc(t('ask.edit.desc'))}">
          <button type="button" class="btn btn-ghost btn-sm" data-remove="${i}" aria-label="${esc(t('ask.edit.removeRow'))}">✕</button></div>`).join('')}
          <button type="button" class="btn btn-default btn-sm" data-add-line>${esc(t('ask.edit.addRow'))}</button></fieldset>`;
    const result = () => {
      const filled = q.kind === 'boolean' ? null : lines().filter(o => o[key()]?.trim());
      return {
        ...q, instructions: q.instructions.trim(), explainedBy: undefined,
        whenTrue: q.kind === 'boolean' ? q.whenTrue : undefined, whenFalse: q.kind === 'boolean' ? q.whenFalse : undefined,
        options: q.kind === 'choice' ? filled : undefined, levels: q.kind === 'score' ? filled : undefined
      };
    };
    const valid = () => {
      const r = result(), names = (r.options || r.levels || []).map(o => (o.value ?? o.label).trim().toLowerCase());
      return !!r.instructions && (r.kind === 'boolean' || names.length >= 2 && new Set(names).size === names.length && names.length <= (r.kind === 'score' ? 10 : 20));
    };
    openConfirmModal(t(isNew ? 'ask.edit.addTitle' : 'ask.edit.title'), '', () => {
      const changed = result();
      const heading = label;
      return queue(work => {
        S.check = null;
        if (isNew) {
          const newColName = newName(work.questions);
          const labels = heading ? { ...work.labels, [newColName]: heading } : undefined;
          return saveQuestions(work, [...work.questions, { ...changed, name: newColName }], work.sendColumns, labels);
        }
        if (S.filter?.q === name) S.filter = null;
        return saveQuestions(work, work.questions.map(x => x.name === name ? changed : x), work.sendColumns, documents ? { ...work.labels, [name]: heading } : undefined);
      });
    }, {
      okLabel: t(isNew ? 'ask.edit.addOk' : 'ask.edit.ok'), okVariant: 'primary', wide: true,
      html: `<div class="ask-edit">
        ${seed?.notice ? `<div class="ask-note is-warn"><p>${esc(seed.notice)}</p></div>` : ''}
        <label>${esc(t('ask.edit.question'))}<textarea rows="2" data-field="instructions">${esc(q.instructions)}</textarea></label>
        ${documents ? `<label>${esc(t('ask.edit.label'))}<input type="text" maxlength="16" data-label value="${esc(label)}"></label>` : ''}
        <label>${esc(t('ask.edit.kind'))}<select data-field="kind">${['boolean', 'choice', 'score'].map(k => `<option value="${k}" ${k === q.kind ? 'selected' : ''}>${esc(kindName(k))}</option>`).join('')}</select></label>
        <div class="ask-edit-fields">${fields()}</div>
        ${isNew ? '' : `<p class="ask-hint">${esc(t('ask.edit.note'))}</p>`}<p class="ask-bad" role="alert"></p></div>`
    });
    const box = $('confirmModalMessage').querySelector('.ask-edit');
    const ok = $('confirmModalOkBtn');
    const check = () => {
      ok.disabled = !valid();
      box.querySelector('[role=alert]').textContent = ok.disabled ? t('ask.edit.invalid') : '';
    };
    const redraw = () => { box.querySelector('.ask-edit-fields').innerHTML = fields(); check(); };
    box.addEventListener('input', e => {
      const el = e.target;
      if (el.dataset.label !== undefined) { label = el.value; return; }
      if (el.dataset.field === 'kind') { q.kind = el.value; redraw(); return; }
      if (el.dataset.field) q[el.dataset.field] = el.value;
      else if (el.dataset.line !== undefined) lines()[+el.dataset.line][el.dataset.part] = el.value;
      check();
    });
    box.addEventListener('click', e => {
      const remove = e.target.closest('[data-remove]');
      if (remove) { lines().splice(+remove.dataset.remove, 1); redraw(); }
      if (e.target.closest('[data-add-line]')) { lines().push(q.kind === 'choice' ? { value: '' } : { label: '' }); redraw(); box.querySelector('.ask-edit-line:last-of-type input')?.focus(); }
    });
    check();
  }

  async function suggestOptions(name) {
    const work = S.work;
    const ai = await handOver.writingAi();
    if (!ai) { showToast(t('ask.other.noAi'), true); return; }
    const mine = S.other = { q: name, busy: true };
    renderNotes();
    try {
      const res = await post(workUrl('/suggest-options'), { question: name, ...ai });
      if (S.work !== work || S.other !== mine) return;
      S.other = { q: name, options: res.options };
    } catch (e) {
      if (S.other === mine) S.other = null;
      showToast(e.message, true);
    }
    if (S.work === work) renderNotes();
  }

  function addOptions() {
    const chosen = [...$('askNotes').querySelectorAll('[data-other]:checked')].map(x => S.other.options[+x.dataset.other]);
    const name = S.other.q;
    if (!chosen.length || S.run) return;
    S.other = null;
    queue(work => saveQuestions(work, work.questions.map(q => {
      if (q.name !== name) return q;
      const options = [...q.options];
      const other = options.findIndex(o => isOther(o.value));
      options.splice(other < 0 ? options.length : other, 0, ...chosen);
      return { ...q, options: options.slice(0, 20) };
    })));
  }

  /* ---------- answering ---------- */

  async function provider() {
    if (!state.providerSettings) {
      try { state.providerSettings = await api('/api/settings/decision-provider'); } catch { /* The bar then names the usual one. */ }
    }
  }

  /**
   * The bar above the table is the confirmation: where it goes, how many, how long, which columns. Pressing its button
   * sends exactly that. When any of it is different by now, the bar is drawn again and nothing is sent.
   */
  async function start() {
    const work = S.work, seen = S.seen;
    if (!work || S.run || S.starting || !seen) return;
    S.starting = true;
    try {
      const here = () => S.work === work && !S.run;
      const same = () => {
        const p = plan();
        if (p.columns.length && p.count && p.mark === seen) return p;
        S.note = t('ask.send.changed');
        renderRun();
        return null;
      };
      await provider();
      await S.queue;
      if (!here()) return;
      let p = same();
      if (!p) return;
      if (p.changed) {
        try { await saveQuestions(work, work.questions, p.columns); } catch (e) { showToast(e.message, true); return; }
        if (!here()) return;
        p = same();
        if (!p) return;
      }
      await run(work, p.count);
    } finally {
      S.starting = false;
    }
  }

  async function run(work, limit) {
    const controller = S.run = new AbortController();
    S.errors = {};
    S.note = '';
    S.check = null;
    S.addOpen = null;
    S.progress = { done: 0, total: limit };
    let dirty = false, timer = null;
    const refresh = () => {
      timer = null;
      if (!visibleHere(work) || !dirty) return;
      dirty = false;
      renderRun();
      renderSummary();
    };
    renderAll();
    let failed = 0;
    const take = line => {
      const { type, data } = JSON.parse(line);
      if (type === 'start') S.progress.total = data.total;
      if (type === 'row') {
        if (data.error) S.errors[data.row] = data.error;
        else S.answers[data.row] = { ...S.answers[data.row], ...data.answers };
        S.progress.done++;
        if (visibleHere(work)) { patchRow(data.row); if (S.open === data.row) renderDetail(); }
        dirty = true;
        timer ||= setTimeout(refresh, 300);
      }
      if (type === 'done') {
        failed = data.counts.failed;
        S.note = data.stopped ? t('ask.run.gaveUp', { message: data.message }) : failed ? t('ask.run.failed', { n: num(failed) }) : '';
        if (data.counts.answered) work.msPerRow = data.elapsedMs / data.counts.answered;
      }
      if (type === 'error') throw new Error(problemText(data));
    };
    try {
      const res = await fetch('/api/ask/' + encodeURIComponent(work.id) + '/run-stream', {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, signal: controller.signal,
        body: JSON.stringify({ mode: 'live', limit })
      });
      if (!res.ok) throw new Error(problemText(await res.json().catch(() => ({ error: 'HTTP ' + res.status }))));
      const reader = res.body.getReader(), decoder = new TextDecoder();
      let buffered = '';
      for (;;) {
        const { value, done } = await reader.read();
        buffered += decoder.decode(value, { stream: !done });
        const lines = buffered.split('\n');
        buffered = done ? '' : lines.pop();
        for (const line of lines) if (line.trim() && S.work === work) take(line);
        if (done) break;
      }
    } catch (e) {
      if (S.work === work) {
        if (controller.signal.aborted) S.note = t('ask.run.stopped');
        else S.note = e.message;
      }
    } finally {
      clearTimeout(timer);
      if (S.run === controller) {
        S.run = null;
        S.progress = null;
        renderAll();
      }
    }
  }

  /* ---------- taking it out ---------- */

  async function excel() {
    const rows = visible();
    try {
      const res = await fetch(workUrl('/export'), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ rows, lang: getLang() }) });
      if (!res.ok) throw new Error(problemText(await res.json().catch(() => ({ error: 'HTTP ' + res.status }))));
      window.downloadBlob(await res.blob(), S.work.name.replace(/\.[^.]+$/, '') + '-answers.xlsx');
      showToast(t('ask.export.done', { n: num(rows.length) }));
    } catch (e) { showToast(e.message, true); }
  }

  function everyTime() {
    const work = S.work;
    const choices = [['', '', t('ask.every.whenDoubt')]];
    const documents = work.kind === 'documents';
    if (work.questions.some(q => q.kind === 'boolean')) choices.push(['*', 'false', t(documents ? 'ask.every.whenCross' : 'ask.every.whenNo')]);
    for (const q of work.questions) {
      const values = q.kind === 'boolean' ? [['true', t('ask.yes')], ['false', t('ask.no')]]
        : (q.kind === 'choice' ? q.options.map(o => o.value) : q.levels.map(l => l.label)).map(v => [v, v]);
      for (const [value, label] of values) choices.push([q.name, value, t('ask.every.whenIs', { q: q.instructions, v: label })]);
    }
    const first = work.questions.find(q => q.kind === 'boolean');
    openConfirmModal(t('ask.every.title'), '', () => queue(async () => {
      const [question, answer] = JSON.parse(picked.value);
      const saved = await post('/api/ask/' + encodeURIComponent(work.id) + '/pipeline', {
        name: picked.name, folderPath: picked.folder, lang: getLang(),
        reviewWhen: { question, answer } // Both empty: only when unsure. '*': any of the yes / no questions.
      });
      await Promise.all([window.reloadPipelineList?.(), loadTree()]);
      if (S.work !== work) return;
      S.saved = saved;
      renderNotes();
      $('askNotes')?.scrollIntoView({ block: 'nearest' });
    }), {
      okLabel: t('ask.every.ok'), okVariant: 'primary', wide: true,
      html: `<div class="ask-edit"><p>${esc(t('ask.every.lead'))}</p>
        <label>${esc(t('ask.every.name'))}<input type="text" id="askEveryName" value="${esc(work.name.replace(/\.[^.]+$/, ''))}"></label>
        <label>${esc(t('ask.every.folder'))}<input type="text" id="askEveryFolder"></label>
        <label>${esc(t('ask.every.when'))}<select id="askEveryWhen">${choices.map(([q, v, label]) =>
          `<option value="${esc(JSON.stringify([q, v]))}" ${first && (documents ? q === '*' : q === first.name && v === 'true') ? 'selected' : ''}>${esc(label)}</option>`).join('')}</select></label></div>`
    });
    // Read while the dialog is open: its contents are gone once OK closes it.
    const picked = {};
    const read = () => Object.assign(picked, { name: $('askEveryName').value, folder: $('askEveryFolder').value, value: $('askEveryWhen').value });
    $('confirmModalMessage').querySelector('.ask-edit').addEventListener('input', read);
    read();
  }

  /* ---------- documents against items ---------- */

  const isMatrix = () => !!S.work && S.work.kind === 'documents' && (S.work.questions.length > 0 || S.pending.length > 0);
  const cut = (text, n) => text.length > n ? text.slice(0, n - 1) + '…' : text;
  const headingOf = q => answerTable.heading(S.work.labels?.[q.name], q.instructions);
  const docName = i => textOf(S.rows[i].fileName) || t('ask.row', { n: i + 1 });
  const contentOf = i => textOf(S.rows[i].content);
  // The judgement reads only the start of a very long text; a note at the end says the reader itself stopped early.
  const readUpTo = i => Math.min(S.textLimit, ...Object.values(S.answers[i] || {}).map(a => a.cutAt ?? Infinity));
  const partlyRead = i => contentOf(i).length > readUpTo(i) || contentOf(i).endsWith('/ the rest was not read)');
  const partlyText = i => contentOf(i).length > readUpTo(i) ? t('ask.grid.partly', { n: num(readUpTo(i)) }) : t('ask.grid.partlyRead');

  function takeExtras(view) {
    if (view.textLimit) S.textLimit = view.textLimit;
    if (view.vague) S.vague = view.vague;
    if (view.finds) S.finds = Object.fromEntries(view.finds.map(f => [f.row + '/' + f.question, f]));
  }

  /** What one cell says: a sign, never colour alone. */
  function cellState(i, q) {
    const a = answerOf(i, q);
    if (!a) return S.errors[i] ? { cls: 'failed', sign: '－', word: t('ask.failed') } : { cls: 'todo', sign: '', word: t('ask.none') };
    return answerTable.sign(a);
  }

  function rowCounts(i) {
    const counts = { no: 0, unsure: 0 };
    for (const q of S.work.questions) {
      const cls = cellState(i, q).cls;
      if (cls in counts) counts[cls]++;
    }
    return counts;
  }

  function tableCounts() {
    const total = { no: 0, unsure: 0, columns: {} };
    for (const q of S.work.questions) total.columns[q.name] = 0;
    for (const i of allRows()) {
      for (const q of S.work.questions) {
        const cls = cellState(i, q).cls;
        if (cls === 'no') { total.no++; total.columns[q.name]++; }
        if (cls === 'unsure') total.unsure++;
      }
    }
    return total;
  }

  const rowCountText = i => {
    const parts = partCount(i);
    return [answerTable.counts(rowCounts(i)), parts ? t('ask.parts.short', { n: parts }) : ''].filter(Boolean).join('  ');
  };

  const markOf = (i, q) => S.work.marks.find(m => m.row === i && m.question === q.name);

  function cellAttributes(i, q) {
    const s = cellState(i, q);
    const said = markOf(i, q);
    const word = s.word + (said ? ' (' + t(said.right ? 'ask.grid.markedRight' : 'ask.grid.markedWrong') + ')' : '');
    return {
      className: `ask-cell is-${s.cls}${said ? said.right ? ' is-marked-right' : ' is-marked-wrong' : ''}${S.open === i && S.openQ === q.name ? ' is-open' : ''}`,
      label: `${docName(i)} / ${headingOf(q)}: ${word}`,
      sign: s.sign
    };
  }

  function matrixCell(i, q) {
    const a = cellAttributes(i, q);
    return `<td class="ask-a" data-q="${esc(q.name)}"><button type="button" class="${a.className}" data-act="cell" data-row="${i}" data-q="${esc(q.name)}" tabindex="-1" aria-label="${esc(a.label)}" title="${esc(a.label)}">${esc(a.sign)}</button></td>`;
  }

  /** Changes the buttons in place, so that the focus stays where it is while rows are answered. */
  function patchCells(tr, i) {
    for (const button of tr.querySelectorAll('.ask-cell')) {
      const q = questionOf(button.dataset.q);
      if (!q) continue;
      const a = cellAttributes(i, q);
      button.className = a.className;
      button.textContent = a.sign;
      button.title = a.label;
      button.setAttribute('aria-label', a.label);
    }
    tr.querySelector('.ask-row-counts').textContent = rowCountText(i);
  }

  function columnCount(q, n) {
    const on = JSON.stringify(S.filter) === JSON.stringify({ q: q.name, state: 'no' });
    return `<button type="button" class="ask-col-no" data-act="filter" data-column="${esc(q.name)}" data-filter="${esc(JSON.stringify({ q: q.name, state: 'no' }))}" aria-pressed="${on}" aria-label="${esc(t('ask.grid.columnNo', { q: headingOf(q), n: num(n) }))}" ${n || on ? '' : 'hidden'}>× ${num(n)}</button>`;
  }

  function renderMatrix(host) {
    const w = S.work;
    const rows = visible();
    const focused = host.contains(document.activeElement) && document.activeElement.matches('.ask-cell') ? document.activeElement.dataset : null;
    const back = focused && { row: +focused.row, q: focused.q };
    const counts = tableCounts();
    const head = q => `<th scope="col" class="ask-q"><div class="ask-q-head">${headButton(q, headingOf(q))}</div>
      <div class="ask-q-tools">${columnCount(q, counts.columns[q.name])}${removeButton(q)}</div></th>`;
    const row = i => `<tr data-row="${i}" class="${S.open === i ? 'is-open' : ''}">
      <th scope="row" class="ask-doc"><div class="ask-doc-line"><button type="button" class="ask-doc-name" data-act="doc" data-row="${i}" title="${esc(docName(i))}">${esc(docName(i))}</button>
        <span class="ask-row-counts" ${partCount(i) ? `title="${esc(t('ask.parts.row', { n: partCount(i) }))}"` : ''}>${esc(rowCountText(i))}</span>${partlyRead(i) ? `<span class="ask-partly" title="${esc(partlyText(i))}"><span aria-hidden="true">⚠</span><span class="kit-sr">${esc(partlyText(i))}</span></span>` : ''}</div></th>
      ${w.questions.map(q => matrixCell(i, q)).join('')}${S.pending.map(() => '<td class="ask-a"><span class="ask-none">…</span></td>').join('')}</tr>`;
    host.innerHTML = `<table class="ask-matrix"><colgroup><col>${w.questions.map(q => `<col ${q.kind === 'boolean' ? '' : 'data-wide="1"'}>`).join('')}${S.pending.map(() => '<col data-wide="1">').join('')}</colgroup><thead><tr><th scope="col" class="ask-doc">${esc(t('ask.grid.document'))}</th>
        ${w.questions.map(head).join('')}
        ${S.pending.map(p => `<th scope="col" class="ask-q"><div class="ask-q-head"><span>${esc(p.text)}</span><small role="status">${esc(t('ask.thinking'))}</small></div></th>`).join('')}
      </tr></thead><tbody>${rows.slice(0, S.shown).map(row).join('')}</tbody></table>`
      + (rows.length ? '' : `<p class="ask-empty">${esc(t('ask.noRows'))}</p>`)
      + (rows.length > S.shown ? `<button type="button" class="btn btn-default ask-more" data-act="more">${esc(t('ask.more', { n: num(Math.min(PAGE, rows.length - S.shown)) }))}</button>` : '');
    // One cell is in the tab order; the arrow keys move among the rest.
    const stop = (S.at && cellButton(S.at.row, S.at.q)) || host.querySelector('.ask-cell');
    if (stop) stop.tabIndex = 0;
    if (back) cellButton(back.row, back.q)?.focus({ preventScroll: true });
  }

  const cellButton = (i, q) => [...($('askGrid')?.querySelectorAll(`.ask-cell[data-row="${i}"]`) || [])].find(b => b.dataset.q === q);

  function setAt(button) {
    $('askGrid').querySelectorAll('.ask-cell[tabindex="0"]').forEach(b => { b.tabIndex = -1; });
    button.tabIndex = 0;
    S.at = { row: +button.dataset.row, q: button.dataset.q };
  }

  function markOpenCell() {
    $('askGrid').querySelectorAll('.ask-cell.is-open').forEach(b => b.classList.remove('is-open'));
    cellButton(S.open, S.openQ)?.classList.add('is-open');
  }

  async function openCell(i, q) {
    if (!q) return;
    S.openQ = q;
    openRow(i);
    markOpenCell();
    const button = cellButton(i, q);
    if (button) { setAt(button); button.scrollIntoView({ block: 'nearest', inline: 'nearest' }); } // The detail may have covered it.
    window.renderChatContext?.();
    const work = S.work;
    const writer = await handOver.writingAi().catch(() => null);
    if (S.work !== work) return;
    S.writer = writer;
    if (S.open != null) renderDetail();
  }

  // The detail names the AI that would look for the passage, and the run bar names the Decision AI.
  window.addEventListener('ds:ai-changed', async () => {
    const work = S.work;
    if (state.view !== 'ask' || !work) return;
    if (!S.run) renderRun();
    if (S.open == null) return;
    const writer = await handOver.writingAi().catch(() => null);
    if (S.work !== work || S.open == null || JSON.stringify(writer) === JSON.stringify(S.writer)) return;
    S.writer = writer;
    renderDetail();
  });

  /** Whether "next" stops at a cell: it follows what the table is narrowed to, and stops at × and ？ when it is not. */
  function wanted(i, q) {
    const f = S.filter, cls = cellState(i, q).cls;
    if (f?.wrong) return markOf(i, q)?.right === false;
    if (f?.state) return cls === f.state && (!f.q || q.name === f.q);
    return f?.bad ? cls === 'no' : cls === 'no' || cls === 'unsure';
  }
  function wantedSign() {
    const f = S.filter;
    return f?.wrong ? t('ask.cell.wrongSign') : f?.state === 'unsure' ? '？' : f?.state === 'failed' ? '－' : f?.bad || f?.state === 'no' ? '×' : '× ？';
  }

  /** The cells to stop at, in reading order. */
  function stops() {
    const list = [];
    visible().forEach((i, y) => S.work.questions.forEach((q, x) => {
      if (wanted(i, q)) list.push({ i, q: q.name, at: y * S.work.questions.length + x });
    }));
    return list;
  }
  const placeOf = (i, q) => visible().indexOf(i) * S.work.questions.length + S.work.questions.findIndex(x => x.name === q);

  function neighbour(by) {
    const at = placeOf(S.open, S.openQ), list = stops();
    return by > 0 ? list.find(c => c.at > at) : list.reverse().find(c => c.at < at);
  }

  /** What is left to answer. From a ？ in the whole table it goes on to the next ？, not to a ×. */
  function undecided() {
    const onlyUnsure = !S.filter && cellState(S.open, questionOf(S.openQ)).cls === 'unsure';
    return stops().filter(c => !markOf(c.i, questionOf(c.q)) && (!onlyUnsure || cellState(c.i, questionOf(c.q)).cls === 'unsure'));
  }

  async function goToCell(next) {
    if (!next) return;
    if (visible().indexOf(next.i) >= S.shown) { S.shown = visible().indexOf(next.i) + PAGE; renderGrid(); }
    await openCell(next.i, next.q);
  }

  // A long document is judged in parts; each start gets an anchor to jump to.
  function markedText(i, find, parts) {
    const text = contentOf(i);
    // Cut at line ends into blocks, so that the browser lays out only the ones in view (ask.css).
    let size = 0;
    const blocks = s => {
      let out = '';
      while (s) {
        if (size < 2000) {
          const head = s.slice(0, 2000 - size);
          out += esc(head); size += head.length; s = s.slice(head.length);
          continue;
        }
        const end = s.indexOf('\n');
        if (end < 0) break;
        out += esc(s.slice(0, end)) + '</div><div>'; s = s.slice(end + 1); size = 0;
      }
      return out + esc(s);
    };
    const starts = (parts || []).map((p, n) => ({ at: p.start, n }));
    const plain = (from, to) => {
      let html = '';
      while (starts.length && starts[0].at < to) {
        const { at, n } = starts.shift();
        html += blocks(text.slice(from, Math.max(from, at))) + `<span data-part="${n}"></span>`;
        from = Math.max(from, at);
      }
      return html + blocks(text.slice(from, to));
    };
    let html = '', from = 0;
    (find?.passages || []).forEach((p, n) => {
      html += plain(from, p.start) + `<mark data-passage="${n}">${esc(text.slice(p.start, p.start + p.length))}</mark>`;
      from = p.start + p.length;
    });
    return `<div>${html + plain(from, text.length)}</div>`;
  }
  const unreadText = a => a.cutAt ? t('ask.unread') : t('ask.unread.part', { n: (a.parts || []).flatMap((p, n) => p.kind === 'refused' ? [n + 1] : []).join(t('ask.unread.and')) });
  const partCount = i => Math.max(0, ...Object.values(S.answers[i] || {}).map(a => a.parts?.length || 0));
  function partsHtml(i, a) {
    if (!a?.parts) return '';
    const text = contentOf(i);
    // A workbook says which sheet a part starts in.
    const sheet = start => { const all = [...text.slice(0, start + 200).matchAll(/^=== (.+) ===$/gm)].filter(m => m.index <= start); return all.at(-1)?.[1]; };
    // One part that has it settles a yes / no question. The others then only say that it is not written there, which is no "no" for the whole.
    const yesOf = p => p.probability >= 0.5, given = a.parts.filter(p => p.kind !== 'refused');
    const settled = a.kind === 'boolean' && !a.mixed && given.some(p => yesOf(p) !== yesOf(a));
    const found = a.parts.flatMap((p, n) => p.kind !== 'refused' && yesOf(p) === yesOf(a) ? [n + 1] : []);
    const why = a.mixed ? t('ask.parts.mixed') : a.kind !== 'boolean' ? t('ask.parts.same')
      : settled ? t('ask.parts.found', { n: found.join(t('ask.unread.and')), v: t(yesOf(a) ? 'ask.yes' : 'ask.no') })
        : t(given.length < a.parts.length ? 'ask.parts.agreeSome' : 'ask.parts.agree');
    const item = (p, n) => {
      if (settled && p.kind !== 'refused' && yesOf(p) !== yesOf(a)) return row(p, n, `<span class="ask-none">${esc(t('ask.parts.notHere'))}</span>`);
      const refused = p.kind === 'refused', yes = p.probability >= 0.5;
      const unsure = !refused && p.confidence < (p.kind === 'boolean' ? 0.8 : 0.7);
      const cls = refused ? 'failed' : unsure ? 'unsure' : p.kind !== 'boolean' ? 'value' : yes ? 'yes' : 'no';
      const sign = refused ? '－' : p.kind !== 'boolean' ? '' : unsure ? '？' : yes ? '○' : '×';
      const said = refused ? t('ask.grid.noAnswer') : t(unsure ? 'ask.grid.leaning' : 'ask.grid.sure', { v: p.kind === 'boolean' ? t(yes ? 'ask.yes' : 'ask.no') : p.value, p: percent(p.confidence) });
      return row(p, n, `<span>${sign ? `<b class="ask-sign is-${cls}" aria-hidden="true">${sign}</b> ` : ''}${esc(said)}${!a.mixed && n === a.decidedBy ? ` <small>${esc(t('ask.parts.used'))}</small>` : ''}</span>`);
    };
    const row = (p, n, said) => {
      const name = sheet(p.start);
      return `<li><button type="button" data-act="part" data-n="${n}">${said}
        <small>${esc(t('ask.parts.where', { n: n + 1, from: num(p.start + 1), to: num(p.start + p.length) }) + (name ? ' ' + t('ask.parts.sheet', { name }) : ''))}</small></button></li>`;
    };
    return `<section class="ask-parts"><h3>${esc(t('ask.parts.title', { n: a.parts.length }))}</h3>
      <p class="${a.mixed ? 'ask-warn' : 'ask-hint'}">${esc(why)} ${esc(t('ask.parts.press'))}</p><ul>${a.parts.map(item).join('')}</ul></section>`;
  }

  function findHtml(i, q) {
    const key = i + '/' + q.name;
    if (!S.work.sendColumns.includes('content')) return `<p class="ask-hint">${esc(t('ask.find.noText'))}</p>`;
    if (S.finding?.key === key) {
      return `<p role="status">${esc(t('ask.find.busy'))}</p><button type="button" class="btn btn-default btn-sm" data-act="cancelFind">${esc(t('ask.find.stop'))}</button>`;
    }
    const find = S.finds[key];
    if (!find && S.bulk?.waiting.has(key)) return `<p role="status">${esc(t('ask.find.waiting'))}</p>`;
    let html = '';
    if (find) {
      html = find.passages.length
        ? `<ul class="ask-passages">${find.passages.map((p, n) => `<li><button type="button" data-act="passage" data-n="${n}">${esc(cut(p.text.replace(/\s+/g, ' '), 160))}</button></li>`).join('')}</ul>`
          + (find.note ? `<p>${esc(t('ask.find.note', { note: find.note }))}</p>` : '')
        : `<p>${esc(t('ask.find.none'))}</p>`;
      html += `<p class="ask-hint">${find.part ? esc(t('ask.find.part', { n: find.part })) + ' ' : ''}${esc(t('ask.find.reference'))}</p>`;
    }
    const to = S.writer ? t('ask.find.sends', { ai: S.writer.engine === 'claude' ? 'Claude Code' : 'GitHub Copilot' }) : t('ask.find.sendsChosen');
    const others = !find && cellState(i, q).cls === 'unsure' && !S.bulk ? findTargets().length : 0;
    return html + (S.findError[key] ? `<p class="ask-bad" role="alert">${esc(S.findError[key])}</p>` : '')
      + `<button type="button" class="btn btn-default btn-sm ai-mark" data-act="find" ${S.bulk ? 'disabled' : ''}>${esc(t(find ? 'ask.find.again' : 'ask.find.button'))}</button>
        <p class="ask-hint">${esc(to)}</p>`
      + (others > 1 ? `<button type="button" class="btn btn-ghost btn-sm" data-act="findAll">${esc(t('ask.findAll.button', { n: num(others) }))}</button>` : '');
  }

  /** What the user said counts as yes and as no. */
  const standardHtml = q => q.kind !== 'boolean' || !q.whenTrue && !q.whenFalse ? '' : `<dl class="ask-standard">${['whenTrue', 'whenFalse'].filter(p => q[p])
    .map(p => `<dt>${esc(t('items.' + p))}</dt><dd>${esc(q[p])}</dd>`).join('')}</dl>`;

  function renderCellDetail(host, i) {
    const q = questionOf(S.openQ) || S.work.questions[0];
    if (!q) { S.open = null; renderDetail(); return; }
    S.openQ = q.name;
    const key = i + '/' + q.name;
    const a = answerOf(i, q), s = cellState(i, q);
    const same = S.shownCell === key;
    const top = same ? host.scrollTop : 0;
    const had = host.contains(document.activeElement) ? { ...document.activeElement.dataset } : null;
    let answer;
    if (!a) answer = S.errors[i] ? `<span class="ask-bad">${esc(t('ask.failed'))}: ${esc(S.errors[i])}</span>` : `<span class="ask-none">${esc(t('ask.none'))}</span>`;
    else if (a.kind === 'refused') answer = esc(a.reason || t('ask.refused'));
    else {
      const value = a.kind === 'boolean' ? t(a.probability >= 0.5 ? 'ask.yes' : 'ask.no') : a.value;
      answer = `<b class="ask-sign is-${s.cls}" aria-hidden="true">${esc(s.sign)}</b> <span class="ask-pct">${esc(t(a.unread || a.mixed ? 'ask.grid.check' : a.unsure ? 'ask.grid.leaning' : 'ask.grid.sure', { v: value, p: percent(a.confidence) }))}</span>`;
    }
    const left = undecided().length;
    // In the order it is worked through: what the document says, the answer, the next one.
    host.innerHTML = `<header><h2>${esc(headingOf(q))}</h2>${left ? `<span class="ask-hint">${esc(t('ask.cell.left', { n: num(left) }))}</span>` : ''}
        <button type="button" class="btn btn-ghost btn-sm" data-act="close">${esc(t('ask.detail.close'))}</button></header>
      <p class="ask-doc-title">${esc(docName(i))}</p>
      ${window.imageUi?.isPreviewable(docName(i)) ? window.imageUi.previewBoxHtml(workUrl('/preview?file=' + encodeURIComponent(docName(i))), docName(i), { open: true }) : ''}
      <p class="ask-full">${esc(q.instructions)}</p>${standardHtml(q)}
      ${partlyRead(i) || a?.unread ? `<p class="ask-warn">${partlyRead(i) ? esc(partlyText(i)) + ' ' : ''}${a?.unread ? esc(unreadText(a)) : ''}</p>` : ''}
      <section class="ask-find">${findHtml(i, q)}</section>
      ${partsHtml(i, a)}
      <div class="ask-decide">
        <p class="ask-answer">${answer}</p>
        ${judgeHtml(i, q, a)}
        <div class="ask-steps"><button type="button" class="btn btn-ghost btn-sm" data-act="badPrev" ${neighbour(-1) ? '' : 'disabled'}>${esc(t('ask.grid.prev', { what: wantedSign() }))}</button>
          <button type="button" class="btn btn-ghost btn-sm" data-act="badNext" ${neighbour(1) ? '' : 'disabled'}>${esc(t('ask.grid.next', { what: wantedSign() }))}</button></div>
      </div>
      <button type="button" class="btn btn-default btn-sm ask-doc-toggle" data-act="body" aria-expanded="${S.bodyRow === i}">${esc(S.bodyRow === i ? t('ask.body.hide') : t('ask.body.show', { n: num(contentOf(i).length) }))}</button>
      ${S.bodyRow === i ? `<div class="ask-doc-text">${markedText(i, S.finds[key], a?.parts)}</div>` : ''}`;
    S.shownCell = key;
    window.imageUi?.mountPreviews(host);
    host.scrollTop = top;
    if (had) {
      const buttons = [...host.querySelectorAll('button:not(:disabled)')];
      (buttons.find(b => b.dataset.act === had.act && b.dataset.v === had.v && b.dataset.n === had.n) || buttons.find(b => b.dataset.act === had.act)
        || buttons.find(b => b.dataset.act === 'close'))?.focus({ preventScroll: true });
    }
  }

  const valueOf = a => a.kind === 'boolean' ? String(a.probability >= 0.5) : a.value;

  /** The user gives the answer. Whether it is the one the AI gave is kept, as right or wrong. */
  function judgeHtml(i, q, a) {
    if (!a || a.kind === 'refused') return '';
    const choices = q.kind === 'boolean' ? [['true', t('ask.yes')], ['false', t('ask.no')]]
      : q.kind === 'choice' ? q.options.map(o => [o.value, o.value, o.description]) : q.levels.map(l => [l.label, l.label, l.description]);
    const mark = markOf(i, q), others = choices.filter(c => c[0] !== valueOf(a));
    // Of a disagreement only that it was one is kept: which of several others is known only until the work is opened again.
    const said = !mark ? null : mark.right ? valueOf(a) : others.length === 1 ? others[0][0] : S.said[i + '/' + q.name];
    return `<div class="ask-judge" role="group" aria-label="${esc(`${docName(i)} / ${headingOf(q)}: ${t('ask.cell.yours')}`)}">${choices.map(([v, label, hint]) =>
        `<button type="button" class="btn btn-default btn-sm" data-act="say" data-v="${esc(v)}" aria-pressed="${said === v}" ${hint ? `title="${esc(hint)}"` : ''}>${esc(label)}</button>`).join('')}</div>
      ${mark ? `<p class="ask-hint">${esc(t(mark.right ? 'ask.cell.same' : 'ask.cell.other'))}</p>` : ''}`;
  }

  /** Scrolls the panel only; the page stays where the table is. */
  const scrollToPassage = n => scrollToMark(`mark[data-passage="${n}"]`);
  function scrollToMark(selector) {
    if (S.bodyRow !== S.open) { S.bodyRow = S.open; renderDetail(); }
    const host = $('askDetail');
    // Blocks out of view have only an estimated height until they come into view, so it is aimed again.
    const aim = left => {
      const mark = host.querySelector(selector);
      if (!mark) return;
      host.scrollTop += mark.getBoundingClientRect().top - host.getBoundingClientRect().top - host.clientHeight / 3;
      if (left) requestAnimationFrame(() => aim(left - 1));
    };
    aim(2);
  }

  async function sayCell(value) {
    const work = S.work, i = S.open, name = S.openQ, a = answerOf(i, questionOf(name));
    if (S.marking || !a) return;
    const right = value === valueOf(a);
    S.marking = true;
    try {
      await post(workUrl('/marks'), { row: i, question: name, right });
    } catch (e) { showToast(e.message, true); return; } finally { if (S.work === work) S.marking = false; }
    if (S.work !== work) return;
    work.marks = work.marks.filter(m => !(m.row === i && m.question === name)).concat({ row: i, question: name, right });
    S.said[i + '/' + name] = value;
    renderSummary();
    if (S.filter?.wrong) renderGrid();
    const tr = $('askGrid').querySelector(`tr[data-row="${i}"]`);
    if (tr) patchCells(tr, i);
    if (S.open !== i || S.openQ !== name) return; // The user has already moved on.
    if (S.filter?.wrong) { renderDetail(); return; } // Everything here is answered: it is being looked through again.
    const at = placeOf(i, name), left = undecided();
    if (left.length) { goToCell(left.find(c => c.at > at) || left[0]); return; }
    renderDetail();
    showToast(t('ask.cell.allDone'));
  }

  const drawCell = key => { if (S.open != null && S.open + '/' + S.openQ === key) renderDetail(); };

  /** Asks for the passages of one cell. Returns why it failed, or ''. */
  async function find(work, i, q, ai, controller, single) {
    const key = i + '/' + q.name;
    const mine = S.finding = { key, controller };
    delete S.findError[key];
    drawCell(key);
    try {
      if (!ai) ai = S.writer = await handOver.writingAi();
      if (!ai) throw new Error(t('ask.find.noAi', { detail: currentBackend()?.detail || '' }));
      const found = await call('/api/ask/' + encodeURIComponent(work.id) + '/find', { method: 'POST', body: JSON.stringify({ row: i, question: q.name, ...ai }), signal: controller.signal });
      // The question may have been reworded while the AI was reading.
      if (S.work !== work || JSON.stringify(questionOf(q.name)) !== JSON.stringify(q)) return '';
      S.finds[key] = found;
      if (single && S.shownCell === key) S.shownCell = ''; // Back to the top, where the passages are.
      return '';
    } catch (e) {
      if (S.work !== work || controller.signal.aborted) return '';
      return S.findError[key] = e.message;
    } finally {
      if (S.work === work) {
        if (S.finding === mine) S.finding = null;
        drawCell(key);
        window.renderChatContext?.();
      }
    }
  }

  function findPassage() {
    const q = questionOf(S.openQ);
    if (!q || S.bulk) return;
    S.finding?.controller.abort(); // One at a time: the one left behind on another cell is given up.
    find(S.work, S.open, q, null, new AbortController(), true);
  }

  /** The listed ？ that have neither a passage nor the user's answer yet. */
  const findTargets = () => !S.work.sendColumns.includes('content') ? []
    : visible().flatMap(i => S.work.questions.filter(q => cellState(i, q).cls === 'unsure' && !S.finds[i + '/' + q.name] && !markOf(i, q)).map(q => ({ i, q })));

  function findAllHtml() {
    if (S.bulk) {
      return `<span role="status">${esc(t('ask.findAll.progress', { done: num(S.bulk.done), total: num(S.bulk.total) }))}</span>
        <button type="button" class="btn btn-default btn-sm" data-act="stopFindAll">${esc(t('ask.find.stop'))}</button>`;
    }
    const n = S.filter?.state === 'unsure' && !S.run ? findTargets().length : 0;
    return n ? `<button type="button" class="btn btn-default btn-sm" data-act="findAll">${esc(t('ask.findAll.button', { n: num(n) }))}</button>` : '';
  }

  /** Nothing is sent before the user has seen how many go, and where to. */
  async function findAll() {
    const work = S.work, list = findTargets();
    if (!list.length || S.bulk) return;
    const ai = await handOver.writingAi().catch(() => null);
    if (S.work !== work || S.bulk) return;
    if (!ai) { showToast(t('ask.find.noAi', { detail: currentBackend()?.detail || '' }), true); return; }
    const to = (ai.engine === 'claude' ? 'Claude Code' : 'GitHub Copilot') + (ai.model ? ` (${ai.model})` : '');
    openConfirmModal(t('ask.findAll.title', { n: num(list.length) }), '', () => { if (S.work === work && !S.bulk) findEach(work, list, ai); }, {
      okLabel: t('ask.findAll.ok', { n: num(list.length) }), okVariant: 'primary',
      html: `<dl class="send-facts"><dt>${esc(t('send.to'))}</dt><dd>${esc(to)}</dd>
          <dt>${esc(t('ask.findAll.count'))}</dt><dd>${esc(t('ask.findAll.times', { n: num(list.length), docs: num(new Set(list.map(c => c.i)).size) }))}</dd>
          <dt>${esc(t('ask.findAll.what'))}</dt><dd>${esc(t('ask.findAll.text'))}</dd></dl>
        <p>${esc(t('ask.findAll.note'))}</p>`
    });
  }

  async function findEach(work, list, ai) {
    S.finding?.controller.abort();
    const keyOf = c => c.i + '/' + c.q.name;
    const controller = new AbortController();
    const mine = S.bulk = { controller, done: 0, total: list.length, waiting: new Set(list.map(keyOf)) };
    const here = () => S.work === work && S.bulk === mine;
    S.findNote = '';
    renderSummary();
    renderDetail();
    let failed = 0, found = 0, last = '', again = 0;
    for (const c of list) {
      if (!here() || controller.signal.aborted) break;
      const key = keyOf(c);
      mine.waiting.delete(key);
      // What was reworded, answered or found since then does not have to be sent any more.
      if (JSON.stringify(questionOf(c.q.name)) === JSON.stringify(c.q) && !markOf(c.i, c.q) && !S.finds[key]) {
        const problem = await find(work, c.i, c.q, ai, controller, false);
        if (!here() || controller.signal.aborted) break;
        if (problem) failed++; else if (S.finds[key]) found++;
        again = problem && problem === last ? again + 1 : problem ? 1 : 0;
        last = problem;
      }
      mine.done++;
      if (again >= 3) break; // The rest would fail the same way.
      renderSummary();
    }
    if (!here()) return;
    S.bulk = null;
    S.findNote = controller.signal.aborted ? t('ask.findAll.stopped')
      : again >= 3 ? t('ask.run.gaveUp', { message: last })
        : failed ? t('ask.findAll.failed', { n: num(failed), found: num(found) }) : '';
    if (!S.findNote) showToast(t('ask.findAll.done', { n: num(found) }));
    renderSummary();
    renderDetail();
  }

  function renderOrder() {
    const host = $('askTools');
    if (!isMatrix()) { host.innerHTML = ''; host.dataset.drawn = ''; return; }
    const option = (value, label) => `<option value="${esc(value)}" ${S.sort === value ? 'selected' : ''}>${esc(label)}</option>`;
    const html = `<label class="ask-order"><select id="askSort" aria-label="${esc(t('ask.grid.order'))}" title="${esc(t('ask.grid.order'))}">${option('', t('ask.grid.orderOriginal'))}${option('bad', t('ask.grid.orderBad'))}</select></label>`;
    if (host.dataset.drawn === html) return; // Keeps the focus of the select.
    const had = host.contains(document.activeElement);
    host.innerHTML = html;
    host.dataset.drawn = html;
    if (had) $('askSort').focus();
  }

  function renderMatrixSummary(host) {
    const w = S.work;
    if (!w.questions.length) { host.innerHTML = $('askGroups').innerHTML = ''; return; }
    const rows = allRows(), counts = tableCounts();
    const done = rows.filter(answeredAll).length;
    const having = cls => rows.filter(i => w.questions.some(q => cellState(i, q).cls === cls)).length;
    const started = rows.some(i => S.answers[i]) || Object.keys(S.errors).length > 0;
    const partly = rows.filter(partlyRead).length;
    const unsure = having('unsure'), failed = having('failed'), wrong = rows.filter(markedWrong).length;
    const mark = (filter, key, n, tone = '') => tile(filter, t(key, { n: num(n) }), tone, t(key + 'Hint'));
    const total = t('ask.grid.total', { docs: num(rows.length), items: num(w.questions.length), cells: num(rows.length * w.questions.length) })
      + (started ? ' ' + t('ask.grid.totalBad', { no: num(counts.no), unsure: num(counts.unsure) }) : '');
    drawBand(host, bandHtml(done, rows.length, started ? mark({ state: 'unsure' }, 'ask.sum.hasUnsure', unsure, unsure ? 'is-warn' : '')
      + mark({ bad: true }, 'ask.sum.hasNo', having('no'))
      + (failed ? mark({ state: 'failed' }, 'ask.sum.hasFailed', failed) : '')
      + (wrong ? mark({ wrong: true }, 'ask.sum.hasWrong', wrong) : '') : '', total, findAllHtml()));
    $('askGroups').innerHTML = (S.findNote ? `<p class="ask-warn" role="status">${esc(S.findNote)}</p>` : '') + (partly ? `<p class="ask-warn">${esc(t('ask.grid.partlyCount', { n: num(partly) }))}</p>` : '');
    // The counts in the headings follow the answers without the table being drawn again.
    for (const button of $('askGrid')?.querySelectorAll('[data-column]') || []) {
      const q = questionOf(button.dataset.column);
      if (!q) continue;
      const n = counts.columns[q.name];
      button.textContent = '× ' + num(n);
      button.hidden = !n && button.getAttribute('aria-pressed') !== 'true';
      button.setAttribute('aria-label', t('ask.grid.columnNo', { q: headingOf(q), n: num(n) }));
      button.setAttribute('aria-pressed', String(JSON.stringify(S.filter) === button.dataset.filter));
    }
  }

  /* ---------- a whole list of items ---------- */

  let itemRows = null; // The table of the open work; S.items holds what is typed.

  function checklistHtml() {
    return `<details id="askChecklist" class="ask-checklist">
      <summary>${esc(t('ask.list.title'))}</summary>
      <div>
        <div id="askList" role="group" aria-label="${esc(t('ask.list.title'))}"></div>
        <p class="ask-hint">${esc(t('ask.list.hint'))}</p>
        <p id="askListOver" class="ask-warn" role="status"></p>
        <div class="ask-list-actions"><button type="button" class="btn btn-default" data-act="addList"></button>
          <button type="button" class="btn btn-ghost" data-act="pickList">${esc(t('ask.list.file'))}</button></div>
      </div></details>`;
  }

  function renderListCount() {
    const button = document.querySelector('[data-act=addList]');
    if (!button || !itemRows) return;
    const count = itemRows.asked().length, room = Math.max(0, 20 - S.work.questions.length);
    button.textContent = count && room ? t('ask.list.add', { n: num(Math.min(count, room)) }) : t('ask.list.addNone');
    button.disabled = !!S.run || !count || !room;
    document.querySelector('[data-act=pickList]').disabled = !!S.run;
    itemRows.enable();
    $('askListOver').textContent = count > room ? t('ask.list.over', { n: num(count - room) }) : itemRows.unfinished() >= 0 ? t('items.noQuestion') : '';
  }

  /** The items of a pasted text or a file go below what is typed. */
  async function readItems(body) {
    const work = S.work;
    try {
      const items = await itemTable.read(body);
      if (S.work !== work || !$('askList')) return;
      $('askChecklist').open = true;
      itemRows.put(items);
    } catch (e) { showToast(e.message, true); }
  }

  async function readList(file) {
    if (!S.work || S.run || !file) return;
    const files = await handOver.readFiles([file]);
    if (files) await readItems({ file: files[0] });
  }

  /** Items become columns. What did not fit, or has no question yet, stays in the table. */
  function addChecklist(body) {
    if (!S.work || S.run) return;
    return queue(async work => {
      const result = await post(workUrl('/checklist'), body);
      if (S.work !== work) return;
      if (body.items) S.items.splice(0, S.items.length, ...result.left, ...S.items.filter(i => !itemTable.blank(i) && !i.question?.trim()));
      takeView({ ...result.view, work: Object.assign(work, result.view.work), rows: null });
      if (body.items && itemRows) {
        itemRows.render();
        $('askChecklist').open = !S.items.every(itemTable.blank);
      }
      if (result.left.length) showToast(t('ask.list.left', { n: num(result.left.length) }), true);
      else if (!result.added) showToast(t('ask.list.same'));
    });
  }

  /* ---------- events ---------- */

  const ACTIONS = {
    sample: () => homeSample.open('voice'),
    cell: el => openCell(+el.dataset.row, el.dataset.q),
    doc: el => openCell(+el.dataset.row, (S.work.questions.find(q => wanted(+el.dataset.row, q)) || S.work.questions[0])?.name),
    addList: () => { const items = itemRows.asked(); if (items.length) addChecklist({ items }); },
    pickList: () => handOver.pickFiles(files => readList(files[0]), '.txt,.csv,.xlsx,.xlsm'),
    asDocument: () => { if (!S.run) readAgain({ asDocument: true }); },
    say: el => sayCell(el.dataset.v),
    findAll,
    stopFindAll: () => S.bulk?.controller.abort(),
    find: findPassage,
    cancelFind: () => S.finding?.controller.abort(),
    body: () => { S.bodyRow = S.bodyRow === S.open ? null : S.open; renderDetail(); },
    passage: el => scrollToPassage(+el.dataset.n),
    part: el => scrollToMark(`[data-part="${el.dataset.n}"]`),
    badPrev: () => goToCell(neighbour(-1)),
    badNext: () => goToCell(neighbour(1)),
    pick: () => handOver.pickFiles(startFiles),
    retryOpen: () => { const f = S.openError; if (f?.key) openAskView(f.key); else if (f?.what) startFrom(f.what); },
    retryRecent: () => loadRecent(),
    open: el => navigateTo('ask', el.dataset.id),
    delete: el => {
      const item = S.recent.find(w => w.id === el.dataset.id);
      openConfirmModal(t('ask.recent.deleteTitle', { name: item.name }), t('ask.recent.deleteMessage', { name: item.name }), async () => {
        await call('/api/ask/' + encodeURIComponent(item.id), { method: 'DELETE' });
        S.recent = S.recent.filter(w => w !== item);
        renderRecent();
      }, { destructive: true });
    },
    toggleAdd: () => {
      S.addOpen = $('askAdd').classList.contains('hidden');
      renderAdd();
      if (S.addOpen) { $('askAdd').scrollIntoView({ block: 'nearest' }); $('askQuestion').focus(); }
    },
    another: () => navigateTo('ask'),
    excel, every: everyTime,
    example: el => { const input = $('askQuestion'); input.value = t('ask.ex' + el.dataset.n); input.focus(); },
    run: start,
    stop: () => S.run?.abort(),
    filter: el => {
      const filter = JSON.parse(el.dataset.filter);
      S.filter = JSON.stringify(S.filter) === JSON.stringify(filter) ? null : filter;
      S.shown = PAGE;
      renderSummary(); renderGrid(); renderDetail();
      window.renderChatContext?.();
    },
    clear: () => { S.filter = null; renderSummary(); renderGrid(); renderDetail(); window.renderChatContext?.(); },
    more: () => { S.shown += PAGE; renderGrid(); },
    edit: el => editQuestion(el.dataset.q),
    remove: el => removeQuestion(el.dataset.q),
    prev: () => step(-1),
    next: () => step(1),
    close: () => {
      const i = S.open, q = S.openQ;
      openRow(null);
      if (isMatrix()) { markOpenCell(); cellButton(i, q)?.focus(); }
      else $('askGrid').querySelector(`tr[data-row="${i}"]`)?.focus();
    },
    suggest: el => suggestOptions(el.dataset.q),
    addOptions,
    asIs: el => askAsIs(el.dataset.q),
    spot: startSpot,
    spotClose: () => { S.check = null; renderNotes(); renderSummary(); },
    right: el => judge(el.dataset.q, true),
    wrong: el => judge(el.dataset.q, false),
    useIt: () => navigateTo('pipeline', S.saved.pipelineKey, 'use')
  };

  function init() {
    const workspace = $('askWorkspace');
    workspace.addEventListener('click', e => {
      const el = e.target.closest('[data-act]');
      // The second press of a double click would answer the next cell, or stop what the first one started.
      if (['say', 'run', 'stop'].includes(el?.dataset.act) && e.detail > 1) return;
      if (el) { ACTIONS[el.dataset.act]?.(el); return; }
      const tr = e.target.closest('#askGrid tr[data-row]');
      if (tr && !isMatrix() && !String(window.getSelection())) openRow(+tr.dataset.row);
    });
    workspace.addEventListener('input', e => {
      if (e.target.matches('#askAddedRows textarea') && /[\r\n]/.test(e.target.value)) e.target.value = e.target.value.replace(/\s*[\r\n]+\s*/g, ' ');
    });
    workspace.addEventListener('keydown', e => {
      if (isImeComposing(e)) return;
      if (e.repeat && e.key === 'Enter' && e.target.matches('[data-act=say]')) { e.preventDefault(); return; } // So would holding the key down.
      if (e.key === 'Enter' && e.target.matches('#askAddedRows textarea')) {
        e.preventDefault(); // Goes down, as in the table of new items; the last row is just saved.
        const next = [...$('askAddedRows').querySelectorAll(`textarea[data-part=${e.target.dataset.part}]`)];
        (next[next.indexOf(e.target) + 1] || { focus: () => e.target.blur() }).focus();
        return;
      }
      if (e.target.matches('#askGrid .ask-cell') && answerTable.move(e.target, e.key)) { e.preventDefault(); return; }
      if (e.key === 'Enter' && e.target.matches('#askGrid tr[data-row]')) { e.preventDefault(); openRow(+e.target.dataset.row); $('askDetail').querySelector('button:not(:disabled)')?.focus(); }
      if (e.key === 'Escape' && S.open != null) ACTIONS.close();
    });
    workspace.addEventListener('change', e => {
      if (e.target.dataset.sendCol !== undefined) { toggleSend(e.target.dataset.sendCol, e.target.checked); return; }
      if (e.target.matches('#askAddedRows textarea')) { saveField(e.target); return; }
      if (e.target.id === 'askReadAs') e.target.form.dataset.as = e.target.value;
      if (e.target.id !== 'askSort') return;
      S.sort = e.target.value;
      S.shown = PAGE;
      renderGrid(); renderDetail();
    });
    workspace.addEventListener('focusin', e => { if (e.target.matches('#askGrid .ask-cell')) setAt(e.target); });
    workspace.addEventListener('paste', e => {
      if (S.run || e.target.id !== 'askQuestion' || !$('askList')) return;
      const text = e.clipboardData?.getData('text/plain') || '';
      if (text.split('\n').filter(l => l.trim()).length < 2) return;
      e.preventDefault();
      readItems({ text });
    });
    workspace.addEventListener('submit', e => {
      e.preventDefault();
      const form = e.target.dataset.form;
      if (form === 'add') {
        const input = $('askQuestion');
        const forcedKind = $('askKind')?.value || 'auto';
        if (!input.value.trim()) { input.focus(); return; }
        const val = input.value;
        input.value = '';
        if ($('askKind')) $('askKind').value = 'auto';
        addQuestion(val, true, forcedKind);
      }
      if (form === 'vague') saveStandards();
      if (form === 'paste') {
        const text = $('askPaste').value;
        if (text.trim()) startFrom({ text }); else $('askPaste').focus();
      }
      if (form === 'sheet' && !S.run) {
        readAgain($('askReadAs').value === 'document' ? { asDocument: true }
          : { sheet: $('askSheetName').value || null, headerRow: +$('askHeaderRow').value || null });
      }
    });
    handOver.dropZone($('askBody'), startFiles);
    new MutationObserver(renderAll).observe(document.documentElement, { attributes: true, attributeFilter: ['lang'] });
  }

  /* ---------- AI chat ---------- */

  window.askChatContext = () => {
    const w = S.work;
    if (!w) return 'Nothing is open yet: the user has not handed over a list or documents.';
    // Columns that may hold personal data are named but their values never leave with the chat.
    const documents = w.kind === 'documents';
    // Whole documents stay out of the chat: only their names, the items and the found passages go.
    const shared = w.columns.filter(c => w.sendColumns.includes(c.name) && !c.personal && !documents).map(c => c.name);
    const lines = [
      `file=${w.name} kind=${w.kind} rows=${w.count}`,
      ...(oneWorkbook() ? [`the workbook is read as ${documents ? 'one document (all visible sheets)' : 'a list (one row = one item)'}; the user can switch with 「${t('ask.readAs')}」 above the questions, which clears the answers`] : []),
      `columns=${JSON.stringify(w.columns.map(c => c.name))} sent to the decision model=${JSON.stringify(w.sendColumns)}`,
      ...(plan().changed ? [`columns ticked to be sent when the user presses the button=${JSON.stringify(plan().columns)}; nothing has gone with them yet`] : []),
      `questions=${JSON.stringify(w.questions)}`,
      `answered rows=${allRows().filter(answeredAll).length} worth a look=${allRows().filter(worthALook).length}`
    ];
    const typedItems = S.items.filter(i => !itemTable.blank(i));
    if (typedItems.length) lines.push(`typed in the item table, not added as questions yet=${JSON.stringify(typedItems)}`);
    if (S.vague.length) lines.push(`questions without a standard (the screen asks the user what counts as yes)=${JSON.stringify(S.vague)}`);
    for (const q of w.questions) {
      const counts = {};
      for (const i of allRows()) {
        const a = answerOf(i, q);
        if (!a) continue;
        const key = a.kind === 'boolean' ? (a.probability >= 0.5 ? 'yes' : 'no') : a.kind === 'refused' ? 'refused' : a.value;
        counts[key] = (counts[key] || 0) + 1;
        if (a.unsure) counts.unsure = (counts.unsure || 0) + 1;
      }
      lines.push(`counts ${q.name}=${JSON.stringify(counts)}`);
    }
    const cut = documents ? allRows().filter(partlyRead) : [];
    if (cut.length) lines.push(`only the start was judged of ${cut.length} documents: ${JSON.stringify(cut.slice(0, 10).map(docName))}; an answer that says "not there" about them is shown as ？`);
    const split = documents ? allRows().filter(partCount) : [];
    if (split.length) lines.push(`judged in parts because they are long: ${JSON.stringify(split.slice(0, 10).map(i => ({ document: docName(i), parts: partCount(i) })))}; decidedBy is the part (from 0) the answer comes from, mixed means the parts disagree and is shown as ？`);
    if (S.filter) lines.push(`filter=${JSON.stringify(S.filter)}`);
    if (documents && w.questions.length) {
      const totals = tableCounts();
      lines.push('shown as a table of documents against items (○ yes, × no, ? unsure)');
      lines.push(`short names=${JSON.stringify(Object.fromEntries(w.questions.map(q => [q.name, headingOf(q)])))} × cells=${totals.no} ? cells=${totals.unsure}`);
      if (S.bulk) lines.push(`looking for the passages of ${S.bulk.total} ? cells one by one, ${S.bulk.done} done`);
      const q = S.open != null && questionOf(S.openQ);
      if (q) {
        const find = S.finds[S.open + '/' + q.name];
        lines.push(`open cell: document=${docName(S.open)} item=${headingOf(q)} question=${q.instructions} answer=${JSON.stringify(answerOf(S.open, q) ?? null)}${markOf(S.open, q) ? ` the user said this answer is ${markOf(S.open, q).right ? 'right' : 'wrong'}` : ''}`);
        if (find) lines.push(`passages found for it=${JSON.stringify(find.passages.map(p => p.text.slice(0, 500)))}`);
      }
    } else if (S.open != null) {
      lines.push(`open row ${S.open + 1}=${JSON.stringify(Object.fromEntries(shared.map(c => [c, textOf(S.rows[S.open][c]).slice(0, 2000)])))}`);
      lines.push(`its answers=${JSON.stringify(w.questions.map(q => ({ name: q.name, answer: answerOf(S.open, q) ?? null })))}`);
    }
    return lines.join('\n');
  };
  window.askChatTitle = () => S.work?.name || '';

  window.questionTakers = window.questionTakers || {};
  window.questionTakers.ask = async proposed => {
    if (!S.work) { showToast(t('ask.chat.noWork'), true); return false; }
    if (S.run) { showToast(t('ask.add.busy'), true); return false; }
    let taken = false;
    await queue(async work => {
      const questions = [...work.questions];
      for (const p of proposed) {
        const at = questions.findIndex(q => q.name.toLowerCase() === String(p.name).toLowerCase());
        if (at < 0) questions.push(p); else questions[at] = { ...p, name: questions[at].name };
      }
      await saveQuestions(work, questions);
      taken = true;
    });
    return taken;
  };

  window.openAskView = openAskView;
  window.askKey = () => S.work?.id || '';
  init();
})();
