/* Decision Studio — the "Use" side of a pipeline: run it, read the results in plain words, say when one is wrong.
   The same open pipeline, run and results as the editor (pipeline.js keeps them); only the face differs.
   Checks started here are always Live, and Mock results are never shown as results. Loaded after chat.js. */
(() => {
  const TRIAL = 3, PAGE = 50, SEARCH_ABOVE = 10, ASK_ABOVE = 20, DROP_BYTES = 20 * 1024 * 1024, PATIENCE = 300;
  const MINE = 'mine', SPLIT_FROM = 900; // The filter for what a person has to look at; the width from which one result opens beside the list.
  const COLORS = ['danger', 'warn', 'success', 'info', 'purple'];
  const box = document.getElementById('pipeUse');
  const K = () => window.kitPipeline;
  const ps = () => K().state;
  let side = 'use';
  let html = '';
  let use = blank('');

  function blank(key) {
    return {
      key,
      run: null,            // the results on this page
      phase: '',            // '' | 'read' | 'judge' | 'recheck'
      total: 0,
      abort: null,
      error: '',
      stopped: null,        // { done, n } after Stop
      count: null,          // { sig, exists, n } of a folder input
      loaded: false,        // profiles and count are in: before that only half of the page could be drawn
      overdue: false,       // they take too long, so draw what is there
      counted: false,       // the count is in, failed, or took too long to wait for
      filter: '',
      query: '',            // words looked for in the results
      sort: '',             // 'group' | 'order' | 'unsure', or empty for the usual one: see sortOf()
      open: '',
      q: '',                // the question of the opened cell, in the table of answers
      limit: PAGE,
      picking: '',
      why: '',
      editing: null,        // text of the folder field while it is being changed
      drop: null,           // [{ name, size, data }] handed over for this check only, instead of the saved input
      ranDrop: null,        // what the last check here was made from, and its run
      dropRun: '',
      staged: null,         // { drop, pipe, folder } where the server put them
      paste: null,          // text of the paste box while it is open
      verdicts: new Map(),  // recordId -> { ok, test, key, caseId } | { to, label }; test: see right()
      trialRun: '',
      sig: null,            // the definition the results on screen were made with
      partial: false,       // some records were judged again after a change
      memory: undefined,    // what a new-only pipeline remembers: undefined = not read yet, null = could not be read
      memorySig: '',        // the definition the memory was read for
      memoryAsked: 0,
      placed: '',           // the run whose results were opened: the first one to look at is picked once
      batch: null,          // { runId, data, loading } what this run left for a person, as Reviews has it
      drafts: new Map(),    // review item -> { choice, comment, addTest, changing, noting } not confirmed yet
      deciding: '',         // recordId whose decision is being saved
      spot: false,          // the spot check is open
      spotAt: 0
    };
  }

  /* ---------- Which side is open ---------- */
  const MEMORY = 'ds.pipeFace';
  function remembered() {
    try { return JSON.parse(localStorage.getItem(MEMORY)) || {}; } catch { return {}; }
  }
  const saved = () => !ps().emptyState && !!ps().currentKey && ps().pipelines.some(d => d.pipelineKey === ps().currentKey);
  const isUse = () => side === 'use' && state.view === 'pipeline' && saved();

  /** 'use' / 'edit' opens that side, 'keep' changes nothing, '' goes by how this pipeline was last looked at. */
  function show(next = '') {
    if (next !== 'keep') {
      const memory = remembered();
      side = next || memory[ps().currentKey] || memory['*'] || 'use';
    }
    const before = use;
    render();
    if (state.view === 'pipeline') syncHash(true);
    if (isUse() && use === before) refresh(); // A pipeline just opened is being read already.
    window.renderChatContext?.();
  }

  function choose(next, remember = true) {
    if (next === side && isUse() === (next === 'use')) return;
    side = next;
    if (remember) try { localStorage.setItem(MEMORY, JSON.stringify({ ...remembered(), [ps().currentKey]: next })); } catch { /* private window */ }
    html = '';
    render();
    syncHash();
    if (next === 'use') refresh();
    else window.renderPipelineUi?.(); // Its diagram could not measure anything while it was hidden.
    document.querySelector('.workspace').scrollTop = 0;
    window.renderChatContext?.();
    renderChatMessages(); // Proposal cards read differently on the two sides.
  }

  /* What may have changed elsewhere: the profiles, and the files in the folder. */
  async function refresh() {
    const mine = use;
    mine.memorySig = '';
    await Promise.all([K().reloadProfiles(profileKeys()), countFiles(true), newOnly() ? loadMemory() : null,
      bringBack(mine).then(async () => { await readReviews(); if (mine.batch) await loadBatch(currentRun(), true); })]);
    mine.loaded = true;
    if (mine === use) render();
  }

  /** Everything the page is made of is here, or has kept us waiting long enough. */
  const drawable = () => use.overdue || use.loaded && ps().ownRunsLoaded && (ps().pipeline.input?.sourceType !== 'connector' || !!ps().connectors)
    && (!newOnly() || use.memory !== undefined);

  /* Coming back to a pipeline shows its results as they were left: opened, filtered, marked right or wrong. */
  const left = new Map();
  const PLACE = ['run', 'filter', 'query', 'sort', 'open', 'q', 'limit', 'verdicts', 'trialRun', 'ranDrop', 'dropRun', 'stopped', 'sig', 'partial', 'error', 'engineError', 'placed', 'drafts', 'batch'];

  /* The page was loaded again since: the run is read from the history. */
  const SHOWN = 'ds.useRun';
  function shownRuns() {
    try { return JSON.parse(sessionStorage.getItem(SHOWN)) || {}; } catch { return {}; }
  }
  function noteRun() {
    const run = use.run = currentRun();
    if (!run?.runId || isTrial(run) || running() || shownRuns()[use.key] === run.runId) return;
    try { sessionStorage.setItem(SHOWN, JSON.stringify({ ...shownRuns(), [use.key]: run.runId })); } catch { /* private window */ }
  }
  async function bringBack(mine) {
    const id = shownRuns()[mine.key];
    if (id && !ps().runResult) await window.loadSavedPipelineRun(id, true, () => mine === use && !ps().runResult && !running());
  }

  /** What people decided meanwhile, in Pending review. */
  async function readReviews() {
    const run = currentRun();
    if (!run?.runId || running() || !(run.records.some(waitsForPerson) || K().pendingSteps().length)) return;
    try {
      const now = await api(`/api/pipeline-runs/${encodeURIComponent(run.runId)}`), byId = new Map(now.records.map(r => [r.recordId, r]));
      for (const r of run.records) if (byId.get(r.recordId)?.review) r.review = byId.get(r.recordId).review;
      run.postActionResults = now.postActionResults;
    } catch { /* deleted from the history: it stays as it was */ }
  }

  /** Another pipeline was opened: read what its page shows, then draw it once. */
  function open() {
    // The files handed over are let go; that there were some is enough.
    if (use.key) left.set(use.key, { ...Object.fromEntries(PLACE.map(k => [k, use[k]])), ranDrop: use.ranDrop && [] });
    const before = left.get(ps().currentKey);
    const mine = use = blank(ps().currentKey);
    if (before?.run && before.run === currentRun()) for (const k of PLACE) mine[k] = before[k];
    setTimeout(() => { if (mine === use && !drawable()) { mine.overdue = true; render(); } }, PATIENCE);
    refresh();
  }

  /* ---------- Only what is new: what was judged before is skipped ---------- */
  const newOnly = () => !!ps().pipeline.input?.newOnly?.enabled;
  /** Files handed over for one check are judged whole, so the memory plays no part in them. */
  const skipsKnown = () => newOnly() && !use.drop && !(K().inlineFilesToSend() || []).length;
  const keyPath = () => ps().currentKey.split('/').map(encodeURIComponent).join('/');

  async function loadMemory() {
    const mine = use, asked = ++mine.memoryAsked;
    let status = null;
    try { status = await api(`/api/pipelines/new-only/${keyPath()}`); }
    catch (e) { if (mine === use) showToast(t('use.memoryError', { msg: e.message }), true); }
    if (mine !== use || asked !== mine.memoryAsked) return;
    mine.memory = status;
    schedule();
  }

  /** Saving or a changed rule changes what the memory says, so it is read again. */
  function watchMemory() {
    if (!newOnly() || running()) return;
    const now = JSON.stringify([signature(), K().isDirty()]);
    if (use.memorySig === now) return;
    const first = !use.memorySig && use.memory !== undefined;
    use.memorySig = now;
    if (!first) loadMemory();
  }

  const num = n => Number(n || 0).toLocaleString();

  function memoryHtml() {
    const m = use.memory;
    if (!skipsKnown() || !m || running()) return '';
    return `<p class="use-memory">${esc(m.remembered
      ? t('use.memory', { at: shortTime(m.lastRunAt), n: num(m.remembered) })
      : t('use.memoryNone'))}</p>`;
  }

  function rulesHtml() {
    const m = use.memory;
    if (!skipsKnown() || !m?.rulesChanged || !m.remembered || running()) return '';
    return `<section class="home-card" role="status"><p>${esc(t('use.rulesChanged', { n: num(m.remembered) }))}</p><div class="home-actions">
      ${btn('recheck-all', t('use.rulesRedo'), 'btn btn-primary')}${btn('accept-rules', t('use.rulesKeep'))}</div></section>`;
  }

  function nothingNewHtml(run) {
    if (!run?.newOnly || run.records.length || running()) return '';
    return `<section class="home-card use-nothing" role="status"><h2>${esc(t('use.nothingNew'))}</h2><p>${esc(t('use.nothingNewBody', { n: num(run.newOnly.knownCount) }))}</p></section>`;
  }

  async function recheckAll() {
    const m = use.memory;
    if (!m || running()) return;
    const max = ps().pipeline.input?.maxRecords || 500;
    const ok = await new Promise(resolve => openConfirmModal(t('use.redoTitle'),
      t('use.redoBody', { n: num(m.remembered) }) + (m.remembered > max ? ' ' + t('use.redoMax', { n: num(max) }) : ''),
      () => resolve(true), { okLabel: t('use.redoOk'), okVariant: 'primary', onCancel: () => resolve(false) }));
    if (ok) await run(false, true);
  }

  async function acceptRules() {
    const mine = use;
    try {
      const status = await api(`/api/pipelines/new-only/${keyPath()}`, { method: 'POST' });
      if (mine === use) mine.memory = status;
    } catch (e) { showToast(t('use.memoryError', { msg: e.message }), true); }
    render();
  }

  /* How many arrived each day, and how many of them a person had to look at. */
  function daysHtml() {
    const days = use.memory?.days || [];
    if (!newOnly() || days.filter(d => d.arrived > 0).length < 2) return '';
    const max = Math.max(...days.map(d => d.arrived), 1);
    const date = d => d.date.slice(5).replace('-', '/').replace(/^0/, '');
    const bar = (n, cls) => `<i class="${cls}" style="height:${n ? Math.max(4, Math.round(n / max * 100)) : 0}%"></i>`;
    return `<section class="use-days"><h2>${esc(t('use.days', { n: days.length }))}</h2>
      <ol>${days.map(d => { const told = t('use.daysOne', { date: date(d), a: d.arrived, s: d.seen }); return `<li title="${esc(told)}" aria-label="${esc(told)}">${bar(d.arrived, 'is-arrived')}${bar(d.seen, 'is-seen')}</li>`; }).join('')}</ol>
      <p class="use-days-axis"><span>${esc(date(days[0]))}</span><span>${esc(date(days[days.length - 1]))}</span></p>
      <p class="use-days-key"><span class="is-arrived">${esc(t('use.daysArrived'))}</span><span class="is-seen">${esc(t('use.daysSeen'))}</span></p></section>`;
  }

  /* Offered once to a pipeline that has been run again over input that grows. */
  const OFFERED = 'ds.newOnlyAsked';
  function offered() {
    try { return JSON.parse(localStorage.getItem(OFFERED)) || {}; } catch { return {}; }
  }
  const markOffered = () => { try { localStorage.setItem(OFFERED, JSON.stringify({ ...offered(), [ps().currentKey]: true })); } catch { /* private window */ } };

  function offerHtml(run) {
    if (!run?.records?.length || running() || newOnly() || use.drop || run.oneOff || isTrial(run) || unsaved()) return '';
    if (!['folder', 'connector'].includes(ps().pipeline.input?.sourceType || 'folder') || offered()[ps().currentKey]) return '';
    if (liveRuns().filter(r => !r.oneOff).length < 2) return '';
    return `<div class="use-offer"><div><b>${esc(t('use.offer'))}</b><p class="use-hint">${esc(t('use.offerBody'))}</p></div>
      <div class="home-actions">${btn('offer-yes', t('use.offerYes'), 'btn btn-default btn-sm')}${btn('offer-no', t('use.offerNo'), 'home-link')}</div></div>`;
  }

  /* A change made here is saved at once. Until that is done it is not "unsaved": the notice would only flash.
     Where other changes were waiting already, it joins them and the user saves. Returns whether it was saved. */
  let savingNow = false;
  const unsaved = () => K().isDirty() && !savingNow;
  async function applyAndSave(next) {
    const alone = !K().isDirty();
    savingNow = alone;
    try {
      window.chatPipelineBridge.applyProposal(ps().currentKey, next, false);
      render();
      return alone && !!(await window.saveCurrentPipeline());
    } finally { savingNow = false; render(); }
  }

  async function turnOnNewOnly() {
    const mine = use;
    const next = window.chatPipelineBridge.getContext().pipeline;
    next.input = { ...next.input, newOnly: { enabled: true, ...(next.input.newOnly?.keyField ? { keyField: next.input.newOnly.keyField } : {}) } };
    if (!(await applyAndSave(next)) || mine !== use) return;
    markOffered();
    // Only what is judged next time changed, not how: the results on screen still stand.
    const run = currentRun();
    if (run?.runId) use.sig = { runId: run.runId, ...signature() };
    showToast(t('use.offerDone'));
    await loadMemory();
    render();
  }

  /* ---------- Spot check: a few of those nobody has to look at ---------- */
  const SPOT = 5, SPOT_FROM = 10;
  const spotStore = () => 'ds.spot.' + ps().currentKey;
  function spotRead(run) {
    try {
      const s = JSON.parse(localStorage.getItem(spotStore()));
      return s?.runId && s.runId === run?.runId ? s : null;
    } catch { return null; }
  }
  const spotWrite = s => { try { localStorage.setItem(spotStore(), JSON.stringify(s)); } catch { /* private window */ } };

  function spotMark(id, value) {
    const s = spotRead(currentRun());
    if (!s?.ids.includes(id)) return;
    if (value) s.marks[id] = value; else delete s.marks[id];
    spotWrite(s);
  }

  const leftToAi = run => run.records.filter(r => !failed(r) && !r.review && verdictOf(r) && !waitsForPerson(r));

  /* The same five for the same run, without keeping a seed. */
  function hash(text) {
    let h = 2166136261;
    for (let i = 0; i < text.length; i++) h = Math.imul(h ^ text.charCodeAt(i), 16777619);
    return h >>> 0;
  }

  function spotStart() {
    const run = currentRun();
    let s = spotRead(run);
    if (!s) {
      const ids = leftToAi(run).map(r => r.recordId).sort((a, b) => hash(run.runId + a) - hash(run.runId + b)).slice(0, SPOT);
      s = { runId: run.runId, ids, marks: {} };
      for (const id of ids) { const v = use.verdicts.get(id); if (v) s.marks[id] = v.ok ? 'ok' : 'ng'; }
      spotWrite(s);
    }
    Object.assign(use, { spot: true, spotAt: Math.max(0, s.ids.findIndex(id => !s.marks[id])), open: '', picking: '', why: '' });
    render();
  }

  function spotNext() {
    const s = spotRead(currentRun());
    const later = s.ids.findIndex((id, i) => i > use.spotAt && !s.marks[id]);
    const at = later >= 0 ? later : s.ids.findIndex(id => !s.marks[id]);
    Object.assign(use, at >= 0 ? { spotAt: at } : { spot: false }, { picking: '', why: '' });
    render();
    box.querySelector('.use-spot')?.scrollIntoView({ block: 'nearest' });
  }

  function spotHtml(run) {
    if (!run?.runId || running() || isTrial(run) || use.stopped || run.records.length < SPOT_FROM) return '';
    const s = spotRead(run);
    const auto = leftToAi(run);
    if (!s) {
      return auto.length < SPOT ? '' : `<div class="use-spot-start">${btn('spot-start', t('use.spotStart', { n: num(auto.length), k: SPOT }))}</div>`;
    }
    const marked = s.ids.filter(id => s.marks[id]).length;
    const wrong = s.ids.filter(id => s.marks[id] === 'ng').length;
    const r = use.spot ? run.records.find(x => x.recordId === s.ids[use.spotAt]) : null;
    if (!r) {
      if (marked < s.ids.length) return `<div class="use-spot-start">${btn('spot-start', t('use.spotMore', { done: marked, k: s.ids.length }))}</div>`;
      return `<section class="home-card use-spot" role="status"><p><b class="${wrong ? 'use-bad' : 'home-ok'}">${esc(wrong ? t('use.spotSomeWrong', { k: s.ids.length, n: wrong }) : t('use.spotAllRight', { k: s.ids.length }))}</b></p></section>`;
    }
    const groups = resultGroups(run), g = groups.find(x => x.id === groupOf(r).id);
    const ex = verdictOf(r), profile = judgedProfile(ex, ex.profileKey || r.profileKey || ps().pipeline.profileKey);
    const [title, ...rest] = cells(r).map(clip);
    const v = use.verdicts.get(r.recordId);
    return `<section class="home-card use-spot use-detail"><div class="use-head"><h2>${esc(t('use.spotTitle', { i: use.spotAt + 1, k: s.ids.length }))}</h2>
      <span class="use-out">${btn('spot-close', t('use.spotClose'), 'home-link')}</span></div>
      <p>${tag(g.label, g.color)} <b>${esc(title)}</b> ${rest.map(x => `<span class="muted">${esc(x)}</span>`).join(' ')}</p>
      ${reasonsHtml(reasons(r).map(x => ({ ...x, sure: null })))}${longHtml(r)}
      ${inputHtml(r, profile)}
      ${verdictHtml(r, g, groups)}
      ${s.marks[r.recordId] && !v ? `<p class="use-hint">${esc(t(s.marks[r.recordId] === 'ok' ? 'use.spotWasRight' : 'use.spotWasWrong'))}</p>` : ''}
      ${s.marks[r.recordId] && !v?.busy ? `<div class="home-actions">${btn('spot-next', t(marked < s.ids.length ? 'use.spotNext' : 'use.spotResult'), 'btn btn-primary')}</div>` : ''}</section>`;
  }

  /* ---------- The definition in plain words ---------- */
  const branches = () => (ps().pipeline.branches || []).filter(b => b.enabled !== false);
  const profileKeys = () => [...new Set(branches().length ? branches().map(b => b.profileKey).filter(Boolean) : [ps().pipeline.profileKey].filter(Boolean))];
  const baseName = p => String(p || '').split(/[\\/]/).filter(Boolean).pop() || '';

  function definedGroups() {
    const out = [];
    const add = (key, profile, via) => (profile?.routes || []).forEach(r => {
      const id = `${key}|${r.id}`;
      if (!out.some(g => g.id === id)) out.push({ id, route: r.id, name: r.label || r.id, label: r.label || r.id, color: r.color, desc: r.description || '', via });
    });
    if (branches().length) {
      // Branches that share a profile share its results.
      const via = key => branches().filter(b => b.profileKey === key).map(b => b.label || b.id).join(' / ');
      for (const b of branches()) {
        if (b.profileKey) add(b.profileKey, K().getProfileByKey(b.profileKey), via(b.profileKey));
        else out.push({ id: 'b:' + b.id, name: b.label || b.id, label: b.label || b.id, color: b.color, desc: b.description || t('use.noAi') });
      }
    } else add(ps().pipeline.profileKey, K().getProfileByKey(ps().pipeline.profileKey));
    for (const g of out) if (g.via && out.some(o => o !== g && o.name === g.name)) g.label = `${g.via}: ${g.name}`;
    return out;
  }

  /* Every step after the judgement, nested ones and those of branches included. */
  function steps(pipeline = ps().pipeline) {
    const out = [];
    const walk = (list, profileKey, branch = '') => (list || []).forEach(a => {
      if (!a || a.enabled === false) return;
      const route = a.trigger === 'route' ? (K().getProfileByKey(profileKey)?.routes || []).find(r => r.id === a.routeId) : null;
      const writes = ['script', 'connector', 'agent'].includes(a.actionType || 'script');
      out.push({ id: a.id, name: a.description || a.name || a.id, route, group: route ? `${profileKey}|${route.id}` : branch, schema: (a.llm || a.agent)?.outputSchema, writes, asks: writes && a.requireConfirmation !== false });
      walk(a.postActions, a.actionType === 'profile' ? a.targetProfileKey : profileKey, branch);
    });
    for (const b of pipeline.branches || []) if (b.enabled !== false) walk(b.postActions, b.profileKey, b.profileKey ? '' : 'b:' + b.id);
    walk(pipeline.postActions, pipeline.profileKey);
    return out;
  }
  const looseSteps = pipeline => steps(pipeline).filter(s => s.writes && !s.asks);

  /* ---------- Files or text handed over for one check. The saved input stays as it is. ---------- */
  const canDrop = () => ['folder', 'files'].includes(ps().pipeline.input?.sourceType || 'folder');
  /** The results on screen are not from what would be read now. */
  function newInput() {
    const run = currentRun();
    if (!run) return false;
    if (use.drop) return use.drop !== use.ranDrop || run.runId !== use.dropRun;
    return !!run.oneOff || (!run.runId && !!use.ranDrop); // Stopped halfway: there is no saved run to tell.
  }

  function patterns() {
    const input = ps().pipeline.input || {};
    const list = input.sourceType === 'files' ? [] : String(input.searchPattern || '').split(/[;,]/).map(x => x.trim()).filter(Boolean);
    if (list.length) return list;
    // The staged files are read as a folder, which takes workbooks only by name.
    return input.expandStructuredFiles === false ? ['*', '*.xlsx', '*.xlsm'] : ['*'];
  }
  const fits = name => patterns().some(p => p === '*.*'
    || new RegExp('^' + p.replace(/[.+^${}()|[\]\\]/g, '\\$&').replace(/\*/g, '.*').replace(/\?/g, '.') + '$', 'i').test(name));

  /** The file name pasted text gets, one this pipeline reads. '' when it reads no text. */
  function pasteName() {
    const name = t('use.pasteName');
    return ['.txt', '.md', '.log', '.csv', '.json'].flatMap(ext => [name + ext, ...patterns().filter(p => p.toLowerCase().endsWith(ext)).map(p => p.replace(/\*/g, name).replace(/\?/g, '1'))]).find(fits) || '';
  }

  function base64(bytes) {
    let s = '';
    for (let i = 0; i < bytes.length; i += 0x8000) s += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
    return btoa(s);
  }

  async function addFiles(list) {
    if (running()) return showToast(t('use.dropBusy'), true);
    if (!canDrop()) return showToast(t('use.dropNotHere'), true);
    const mine = use, added = [], other = [], unread = [];
    const max = ps().pipeline.preprocess?.enabled ? DROP_BYTES : ps().pipeline.input?.maxSizeBytes || DROP_BYTES;
    let total = (use.drop || []).reduce((n, f) => n + f.size, 0);
    for (const f of list) {
      if (!fits(f.name)) { other.push(f.name); continue; }
      if (f.size > max || total + f.size > DROP_BYTES) return showToast(t('use.dropTooBig', { name: f.name }), true);
      try {
        added.push({ name: f.name, size: f.size, data: base64(new Uint8Array(await f.arrayBuffer())) });
        total += f.size;
      } catch { unread.push(f.name); } // A folder, or a file another program holds.
    }
    if (mine !== use || running()) return;
    if (other.length) showToast(t('use.dropOther', { name: other.join(', '), pattern: patterns().join(', ') }), true);
    else if (unread.length) showToast(t('use.dropUnread', { name: unread.join(', ') }), true);
    if (!added.length) return;
    // The same name again is the newer copy of that file.
    Object.assign(use, { drop: [...(use.drop || []).filter(o => !added.some(a => a.name === o.name)), ...added], editing: null, error: '', issues: [] });
    render();
  }

  /** Files dropped on this pipeline from another screen: opens it with them in place of any handed over before. Starts nothing. */
  async function handOver(key, files) {
    if (!(await navigateTo('pipeline', key, 'use')) || !isUse() || ps().currentKey !== key) return;
    if (!running()) use.drop = null;
    await addFiles(files);
    render();
  }

  let activePicker = null;
  function pickFiles() {
    activePicker?.remove();
    const el = document.createElement('input');
    el.type = 'file';
    el.multiple = true;
    el.style.display = 'none';
    const cleanup = () => { el.remove(); if (activePicker === el) activePicker = null; };
    el.addEventListener('change', () => {
      const picked = el.files?.length ? [...el.files] : [];
      cleanup();
      if (picked.length) addFiles(picked);
    });
    el.addEventListener('cancel', cleanup);
    document.body.appendChild(el);
    activePicker = el;
    el.click();
  }

  function openPaste(text = '') {
    if (running()) return showToast(t('use.dropBusy'), true);
    if (!canDrop() || !pasteName()) return showToast(t('use.dropNotHere'), true);
    use.paste = text;
    render();
    document.getElementById('usePaste')?.focus();
  }

  async function addPaste() {
    const text = use.paste || '';
    if (!text.trim()) return document.getElementById('usePaste')?.focus();
    use.paste = null;
    let name = pasteName();
    for (let n = 2; use.drop?.some(f => f.name === name); n++) name = pasteName().replace(/(\.[^.]+)$/, ` (${n})$1`);
    await addFiles([new File([text], name)]);
    render();
  }

  /** The definition that reads the handed-over files the way it reads its folder. */
  async function dropPipeline(pipeline, signal) {
    const { drop } = use, pipe = signature().pipe, mine = use;
    if (use.staged?.drop !== drop || use.staged.pipe !== pipe) {
      const { folderPath } = await api('/api/pipelines/quick-input', {
        method: 'POST', signal, body: JSON.stringify({ pipeline: ps().pipeline, files: drop.map(f => ({ name: f.name, data: f.data })) })
      });
      mine.staged = { drop, pipe, folder: folderPath };
    }
    return { ...pipeline, input: { ...pipeline.input, sourceType: 'folder', folderPath: mine.staged.folder, searchPattern: patterns().join(';'),
      excludePattern: null, includeSubdirectories: false, minSizeBytes: null, modifiedWithinHours: null, contentContains: null } };
  }

  function source() {
    if (use.drop) return { text: use.drop.map(f => f.name).join(', '), n: use.drop.length, drop: true };
    const input = ps().pipeline.input || {};
    const files = K().inlineFilesToSend() || [];
    if (files.length) return { text: t('use.sourceInline', { n: files.length }), n: files.length };
    if (input.sourceType === 'connector') {
      const c = input.connector || {}, s = c.settings || {};
      const name = ps().connectors?.connectors?.find(x => x.id === c.id)?.name || c.id || '';
      if (s.path) return { text: s.path, path: s.path, label: name };
      const where = [s.repository, s.baseUrl, s.server, s.database, s.mailbox, s.folder].filter(Boolean).join(' / ');
      return { text: [name, where].filter(Boolean).join(': ') || t('use.sourceNone') };
    }
    if (input.sourceType === 'files') return { text: t('use.sourceInline', { n: input.filePaths?.length || 0 }), n: input.filePaths?.length || 0 };
    if (input.sourceType === 'previous-run') return { text: t('use.sourcePrevious') };
    if (input.sourceType === 'script') return { text: t('use.sourceScript') };
    return { text: input.folderPath || t('use.sourceNone'), path: input.folderPath, folder: true };
  }

  async function countFiles(force = false) {
    const mine = use;
    // A slow network folder must not keep the start button away.
    if (!mine.counted) setTimeout(() => { if (!mine.counted) { mine.counted = true; schedule(); } }, 2000);
    await count(mine, force);
    mine.counted = true;
  }

  async function count(mine, force) {
    const input = ps().pipeline.input || {};
    if ((input.sourceType || 'folder') !== 'folder' || !input.folderPath || ps().inlineFiles?.length) { use.count = null; return; }
    const sig = JSON.stringify(input);
    if (!force && mine.count?.sig === sig) return;
    try {
      const res = await api('/api/pipelines/count-input', { method: 'POST', body: JSON.stringify(input) });
      if (mine === use) mine.count = { sig, exists: res.exists, n: res.count, folder: res.folder };
    } catch { if (mine === use) mine.count = null; }
  }

  /* ---------- The results ---------- */
  /** The results to show: this pipeline's own, judged by the AI. */
  function currentRun() {
    const run = ps().runResult;
    return run && !K().isForeignRun() && String(run.mode).toLowerCase() === 'live' ? run : null;
  }
  const running = () => !!use.phase || !!ps().abortController;
  /** There are results to read, so they come first and what starts a check is one line. */
  const shown = run => !!run?.records?.length && !running();
  const wide = () => document.getElementById('pipelineWorkspace').clientWidth >= SPLIT_FROM;
  const isTrial = run => !!run?.runId && run.runId === use.trialRun;

  /* A chained profile has the last word. */
  function verdictOf(r) {
    const last = (r.chainedResults || []).filter(c => c.execution && !c.execution.errorKind).pop();
    return last?.execution || r.execution;
  }
  const failed = r => r.status === 'error' || !!r.execution?.errorKind || (!r.execution && !r.skippedAi && r.status !== 'unmatched');

  function groupOf(r) {
    if (failed(r)) return { id: 'error', label: t('use.failedGroup'), color: 'danger' };
    if (r.skippedAi) return { id: 'b:' + r.branchId, label: r.branchLabel || r.branchId, color: r.branchColor };
    const ex = verdictOf(r);
    if (!ex) return { id: 'none', label: t('use.unmatchedGroup'), color: 'warn' };
    const key = ex.profileKey || r.profileKey || ps().pipeline.profileKey;
    const route = r.review?.route || ex.route;
    return { id: `${key}|${route}`, route, label: r.review?.routeLabel || ex.routeLabel || route, color: r.review ? '' : ex.routeColor };
  }

  function resultGroups(run) {
    const groups = definedGroups().map(g => ({ ...g, n: 0 }));
    for (const r of run.records) {
      const g = groupOf(r);
      let at = groups.find(x => x.id === g.id);
      if (!at) groups.push(at = { ...g, n: 0 });
      at.n++;
    }
    return groups;
  }

  /* ---------- What waits for a person: the items of Reviews, decided here beside the results ---------- */
  const desk = () => window.reviewDesk;
  const recordKey = r => `${r.recordId}|${r.index}`;
  /* A record judged again on this page is no longer the one Reviews asks about. */
  const sameJudgement = (a, b) => verdictOf(a)?.route === verdictOf(b)?.route && verdictOf(a)?.profileHash === verdictOf(b)?.profileHash;

  async function loadBatch(run, again = false) {
    if (!run?.runId || isTrial(run) || (!again && use.batch?.runId === run.runId)) return;
    const mine = use, had = use.batch?.runId === run.runId ? use.batch.data : null;
    const batch = mine.batch = { runId: run.runId, data: had, loading: true };
    try { batch.data = await api('/api/reviews/' + encodeURIComponent(run.runId)); }
    catch (e) { if (e.status === 404) batch.data = null; } // Nothing was left for a person, or it is gone.
    batch.loading = false;
    if (mine !== use || mine.batch !== batch) return;
    batch.byRecord = null;
    // Decided in Reviews, or in another window, since these results were read.
    const late = (batch.data?.records || []).filter(x => x.review && run.records.some(r => recordKey(r) === recordKey(x) && !r.review && sameJudgement(r, x)));
    if (late.length) await takeDecided(run, late);
    schedule();
  }

  async function takeDecided(run, records) {
    const saved = await api('/api/pipeline-runs/' + encodeURIComponent(run.runId)).catch(() => null); // Old runs are dropped from the history.
    if (ps().runResult === run) K().takeReviewed(records, saved?.postActionResults);
  }

  /** What Reviews has about this record: the question still open, else the last one. */
  function itemOf(r) {
    const batch = use.batch;
    if (!batch?.data || batch.runId !== currentRun()?.runId) return null;
    if (!batch.byRecord) {
      batch.byRecord = new Map();
      for (const i of batch.data.items) {
        const key = recordKey(batch.data.records[i.recordIndex]);
        batch.byRecord.set(key, [...(batch.byRecord.get(key) || []), i]);
      }
    }
    const items = batch.byRecord.get(recordKey(r)) || [];
    const item = items.find(i => desk().isOpen(i.status)) || items.at(-1);
    return item && sameJudgement(batch.data.records[item.recordIndex], r) ? item : null;
  }

  /** A person has to look at it: it could not be judged, or it waits for a decision. */
  function needsYou(r) {
    if (failed(r)) return true;
    const item = itemOf(r);
    return item ? desk().isOpen(item.status) : waitsForPerson(r);
  }

  function draftOf(item) {
    const key = `${use.batch.runId}:${item.id}`;
    if (!use.drafts.has(key)) use.drafts.set(key, { choice: null, comment: '', addTest: false, changing: false, noting: false });
    const draft = use.drafts.get(key);
    if (desk().locked(item)) draft.choice = item.finalRoute; // It can only go on with the same result.
    return draft;
  }

  const openRecord = () => currentRun()?.records.find(r => r.recordId === use.open);
  function openDraft() {
    const r = openRecord(), item = r && itemOf(r);
    return item && desk().isOpen(item.status) ? draftOf(item) : null;
  }

  /** Keeps the decision as a test, with the same care as "Right". */
  async function keepAsTest(key, rec, expectedRoute, name) {
    let told = 'use.testAdded';
    try {
      const draft = await editTests(key, cases => {
        const twin = cases.find(c => c.contextText === rec.contextText);
        if (twin) { told = same(twin.expectedRoute, expectedRoute) ? 'use.testKnown' : 'use.testOther'; return false; }
        cases.push(...window.kitMakeCases(cases, [{ rec, expectedRoute }]));
        return true;
      });
      if (draft && told === 'use.testAdded') told = 'use.testDraft';
      showToast(`${t('rev.done')} ${t(told, { name })}`);
    } catch (e) { showToast(t('use.testFailed', { msg: e.message }), true); }
  }

  /** Confirms the open result the way Reviews does, then goes on with the next one that waits. keep: as the AI judged it, which runs nothing more. */
  async function decide(keep = false) {
    const mine = use, run = currentRun(), r = openRecord(), item = r && itemOf(r), draft = openDraft();
    const choice = keep ? item?.aiRoute : draft?.choice;
    if (!draft || !choice || mine.deciding || item.status === 'processing') return;
    const id = r.recordId, order = records(run).map(x => x.r.recordId), at = order.indexOf(id);
    mine.deciding = id;
    render();
    let next = '';
    try {
      const { batch, failed: broke } = await desk().settle(run.runId, item, { ...draft, choice }, keepAsTest);
      if (mine.batch?.runId === run.runId) mine.batch = { runId: run.runId, data: batch, loading: false };
      await takeDecided(run, [batch.records[item.recordIndex]]);
      if (!broke) {
        mine.drafts.delete(`${run.runId}:${item.id}`);
        const waits = new Set(run.records.filter(x => itemOf(x)?.status === 'pending').map(x => x.recordId));
        // A later step may ask about the same one again.
        next = waits.has(id) ? id : [...order.slice(at + 1), ...order.slice(0, at)].find(x => waits.has(x)) || '';
      }
    } catch (e) {
      showToast(e.status === 409 ? t('rev.conflict') : e.message, true);
      if (mine === use) await loadBatch(run, true);
    }
    mine.deciding = '';
    window.refreshReviewBadge?.();
    if (mine !== use || !isUse() || currentRun() !== run) return;
    // Another one may have been opened while this one was being saved: it stays.
    const moved = next && next !== id && use.open === id;
    if (moved) Object.assign(use, { open: next, picking: '', why: '' });
    render();
    if (!moved) return;
    const pane = box.querySelector('.use-side.is-one, .ask-detail');
    if (pane) { pane.scrollTop = 0; if (pane.classList.contains('is-one')) pane.focus({ preventScroll: true }); }
    box.querySelector('.use-item.is-open, .ask-matrix tr.is-open')?.scrollIntoView({ block: 'nearest' });
  }

  /** The decision for the opened result: the same choices as in Reviews. */
  function deskHtml(r) {
    const run = currentRun();
    if (!run?.runId || isTrial(run)) return '';
    const item = itemOf(r), elsewhere = text => `<p class="use-hint">${esc(text)} ${btn('reviews', t('use.reviewsOpen'), 'home-link')}</p>`;
    if (!item) return waitsForPerson(r) && !use.batch?.loading ? elsewhere(t('use.decideElsewhere')) : '';
    if (item.status === 'processing') return elsewhere(t('use.decideRunning'));
    if (desk().isOpen(item.status)) {
      // Not wrapped: the bar with the buttons stays in sight only within its parent, which has to be the whole detail.
      return `${item.errorMessage ? `<p class="rev-note is-error" role="alert">${esc(item.errorMessage)}</p>` : ''}
        ${desk().decideHtml(item, use.batch.data.records[item.recordIndex], draftOf(item), { prefix: 'use', attr: 'data-use', busy: !!use.deciding })}`;
    }
    return `<section class="use-decide">${item.status === 'resolved' ? '' : `<p class="use-hint">${esc(t('rev.st.' + item.status))}</p>`}${desk().decidedHtml(item)}</section>`;
  }

  /** Opens or closes a part of the bar, and hands the focus to what replaced the button. */
  function turnDesk(change, focus) {
    const draft = openDraft();
    if (!draft || use.deciding) return;
    Object.assign(draft, change);
    render();
    box.querySelector(`.rev-desk ${focus}`)?.focus({ preventScroll: true });
  }

  /** Steps that a decision made here has queued. They are approved in Reviews, one by one. */
  const queuedSteps = run => use.batch?.runId === run.runId ? (use.batch.data?.approvals || []).filter(a => a.fromReview && desk().isOpen(a.status)).length : 0;

  /** Results open on what waits for a person, with the first one picked; without any, on all of them. The list is never left empty by it. */
  function place(run) {
    if (!shown(run)) return;
    if (run.records.some(r => r.review || waitsForPerson(r))) loadBatch(run);
    const id = run.runId || 'stopped', fresh = use.placed !== id;
    // A trial is there to look at each of its few results, and nothing of it waits for a decision.
    // Only a run seen for the first time is placed this way: results kept from before keep their filter and open item.
    if (fresh) Object.assign(use, { placed: id, filter: run.runId && !isTrial(run) ? MINE : '', open: '', q: '', picking: '' });
    if (use.filter === MINE && !run.records.some(needsYou)) use.filter = '';
    const groups = resultGroups(run);
    if (use.filter && use.filter !== MINE && !(tableKind() && use.filter.startsWith(NO)) && !groups.some(g => g.id === use.filter && g.n)) use.filter = '';
    use.split = wide();
    if (use.spot) return;
    const list = records(run, groups);
    let at = list.findIndex(x => x.r.recordId === use.open);
    // The first one is picked at first sight. In the list the pane beside it is never left empty;
    // in the table a panel the user closed stays closed, and on a narrow window it does not cover the table unasked.
    if (at < 0 && (fresh && (!tableKind() || use.split) || use.split && !tableKind())) { at = 0; Object.assign(use, { open: list[0]?.r.recordId || '', picking: '' }); }
    if (use.open && tableKind() && !columnsOf(run).some(q => same(q.name, use.q))) use.q = columnsOf(run)[0]?.name || '';
    if (at >= use.limit) use.limit = Math.ceil((at + 1) / PAGE) * PAGE;
  }

  /* ---------- The table of answers: the same one as in Ask in bulk, for flows made there ---------- */

  /** 'marks' (a circle or a cross), 'words', or '' for the list. Only where every record gets the same questions. */
  const canTable = () => !branches().length && profileKeys().length === 1;
  const tableKind = () => {
    const kind = ps().pipeline.tableConfig?.answerTable;
    return ['marks', 'words'].includes(kind) && canTable() ? kind : '';
  };

  /** The switch between the list and the tables, right where the results are. Signs need a yes/no question. */
  function facesHtml(run) {
    if (!canTable() || !run.questionColumns?.length) return '';
    const now = tableKind(), signs = now === 'marks' || columnsOf(run).some(q => q.kind === 'boolean');
    return `<span class="use-faces" title="${esc(t('use.faceHint'))}"><span class="muted">${esc(t('use.face'))}</span><span class="mode-switch" role="group" aria-label="${esc(t('use.face'))}">${['', ...(signs ? ['marks'] : []), 'words'].map(v =>
      `<button type="button" id="useFace-${v || 'list'}" class="mode-btn${v === now ? ' active' : ''}" data-use="face" data-id="${v}" aria-pressed="${v === now}">${esc(t('use.face.' + (v || 'list')))}</button>`).join('')}</span></span>`;
  }

  /** Kept with the pipeline, so it opens the same way next time. Other unsaved changes are not saved along with it. */
  async function setFace(kind) {
    if (kind === tableKind()) return;
    const next = window.chatPipelineBridge.getContext().pipeline;
    next.tableConfig = { ...next.tableConfig };
    if (kind) next.tableConfig.answerTable = kind; else delete next.tableConfig.answerTable;
    Object.assign(use, { open: '', q: '', picking: '' });
    await applyAndSave(next);
  }

  const sortOf = () => use.sort || (tableKind() ? 'order' : 'group');
  const NO = 'no:'; // A filter on one column: the records with a cross there.

  /** The questions as they were asked in this run, with the headings they have now. */
  function columnsOf(run) {
    const now = K().getProfileByKey(profileKeys()[0])?.questions || [];
    return (run.questionColumns || []).map(c => {
      const current = now.find(x => same(x.name, c.name)), q = { ...current, ...c, label: current ? current.label : c.label };
      return { ...q, heading: answerTable.heading(q.label, q.instructions || q.name) };
    });
  }

  /** Below this the first step of the rules calls an answer unsure. */
  function sureFrom(profile, q) {
    let at = q.kind === 'boolean' ? 0.8 : 0.7;
    profile?.routes?.forEach(x => forEachLeafCondition(x.condition, c => { if (same(c.question, q.name) && c.field === 'confidence' && c.operator === 'lt') at = c.value; }));
    return at;
  }

  function answerIn(r, q) {
    const a = failed(r) ? null : r.execution?.answers?.find(x => same(x.name, q.name));
    if (!a) return null;
    // The parts of a long record left it open: that is a doubt to settle, not a missing answer.
    if (a.kind === 'refused') return { ...a, unsettled: ['partsDisagree', 'notReadToTheEnd'].includes(a.reason) };
    const sure = certainty(a);
    return { ...a, value: a.value ?? a.level, sure, unsure: sure == null || sure < sureFrom(judgedProfile(r.execution, r.execution.profileKey || r.profileKey || profileKeys()[0]), q) };
  }

  function cellOf(r, q) {
    const a = answerIn(r, q), s = answerTable.sign(a);
    if (tableKind() === 'marks' || a?.kind !== 'boolean') return s;
    const word = t(a.probability >= 0.5 ? 'ask.yes' : 'ask.no'); // A list: "yes" is not good or bad by itself.
    return a.unsure ? { cls: 'unsure', sign: '？ ' + word, word: t('ask.grid.unsureValue', { v: word }) } : { cls: 'value', sign: word, word };
  }

  /** The results as they are listed: picked by kind and by words, in the chosen order. */
  function records(run, groups = resultGroups(run)) {
    const rank = new Map(groups.map((g, i) => [g.id, i]));
    const words = folded(use.query).split(/\s+/).filter(Boolean);
    const list = run.records.map(r => ({ r, g: groups.find(x => x.id === groupOf(r).id) }))
      .filter(x => !use.filter || (use.filter === MINE ? needsYou(x.r)
        : use.filter.startsWith(NO) ? cellOf(x.r, { name: use.filter.slice(NO.length), kind: 'boolean' }).cls === 'no' : x.g.id === use.filter))
      .filter(x => { if (!words.length) return true; const text = searchText(x); return words.every(w => text.includes(w)); });
    const inOrder = (a, b) => (a.r.index ?? 0) - (b.r.index ?? 0);
    if (sortOf() === 'order') return list.sort(inOrder);
    if (sortOf() === 'unsure') {
      for (const x of list) x.sure = sureness(x.r);
      return list.sort((a, b) => (a.sure ?? 2) - (b.sure ?? 2) || inOrder(a, b));
    }
    return list.sort((a, b) => rank.get(a.g.id) - rank.get(b.g.id) || inOrder(a, b));
  }

  /* Full-width and half-width letters find each other. */
  const folded = s => String(s ?? '').normalize('NFKC').toLowerCase();
  const clip = text => text.length > 90 ? text.slice(0, 89) + '…' : text;
  const searchText = ({ r, g }) => folded([g.label, r.source, ...cells(r), ...reasons(r).map(x => x.text), r.contextText || r.contextPreview, ...Object.values(r.fields || {}).map(plainValue)].join('\n'));

  /** How sure the AI was where it mattered: its least certain answer among those the routes look at. Null without an answer of the AI. */
  function sureness(r) {
    const ex = verdictOf(r);
    if (!ex || failed(r) || r.review) return null;
    const names = new Set();
    judgedProfile(ex, ex.profileKey || r.profileKey || ps().pipeline.profileKey)?.routes?.forEach(x => forEachLeafCondition(x.condition, c => { if (c.question) names.add(folded(c.question)); }));
    const asked = ex.answers.filter(a => names.has(folded(a.name)));
    const sure = (asked.length ? asked : ex.answers).map(a => answerMetric(a, 'confidence')).filter(v => v != null);
    return sure.length ? Math.min(...sure) : null;
  }

  const AI_STEPS = ['llm', 'agent'];
  /** What later AI steps wrote for this record alone, as [label, value]. What they say about all of them is told once, with the step. */
  function written(r) {
    const out = new Map();
    for (const p of currentRun()?.postActionResults || []) {
      if (!AI_STEPS.includes(p.actionType)) continue;
      let names = p.recordFields || (p.actionType === 'llm' && p.outputField ? p.outputField.split(', ') : []); // Runs from before recordFields.
      if (names.length > 1) names = names.filter(n => !same(n, p.outputField)); // The same answer once more, as JSON.
      const step = steps().find(s => s.id === p.actionId);
      for (const n of names) {
        const key = Object.keys(r.fields || {}).find(k => same(k, n));
        const value = key && r.fields[key];
        if (value != null && value !== '') out.set(key, [schemaAt(step?.schema, n)?.description || (names.length === 1 && step?.name) || key, value]);
      }
    }
    return [...out.values()];
  }

  /* The wording of a reason has to come from the profile as it was when the record was judged. */
  const judged = new Map();
  function judgedProfile(ex, key) {
    if (!ex?.profileHash) return K().getProfileByKey(key);
    const id = `${key}|${ex.profileHash}`;
    if (!judged.has(id)) {
      judged.set(id, null);
      api(`/api/versions/profile/${encodeKeyPath(key)}?hash=${encodeURIComponent(ex.profileHash)}`)
        .then(res => { judged.set(id, res.definition || null); schedule(); })
        .catch(() => { /* that version is gone: the current wording is the best there is */ });
    }
    return judged.get(id) || K().getProfileByKey(key);
  }

  const { same, schemaAt, plainValue, answerText, certainty, routeReasons, whyRoute, branchReasons, reasonsHtml, answersHtml: answerListHtml, lead, fact, routeParts, yesNoTag, reasonText } = window.plainWords;

  /** Why a record got its result: [{ by: 'calc' | 'ai' | '', text }], the most telling one first. */
  function reasons(r) {
    const ex = verdictOf(r);
    if (failed(r)) return [{ by: '', text: r.note || r.execution?.errorMessage || r.status }];
    if (r.review) return [{ by: '', text: t('use.personChose', { ai: ex?.routeLabel || ex?.route || '' }) }];
    if (r.skippedAi && !ex) {
      const why = branchReasons(branches().find(b => b.id === r.branchId), r.fields, profileKeys().map(K().getProfileByKey));
      return why.length ? why : [{ by: '', text: t('use.noAi') }];
    }
    if (!ex) return [{ by: '', text: r.note || '' }];
    const profile = judgedProfile(ex, ex.profileKey || r.profileKey || ps().pipeline.profileKey);
    return whyRoute(ex, profile);
  }

  /* How a person tells the records apart: the pinned columns, else the file and the start of its text. */
  function cells(r) {
    const pinned = (ps().pipeline.tableConfig?.pinnedColumns || []).map(id => {
      if (id.startsWith('in:')) return plainValue(r.fields?.[id.slice(3)]);
      const a = verdictOf(r)?.answers?.find(x => x.name === id.slice(2));
      return a ? String(a.value ?? a.level ?? formatPercent(a.probability)) : '';
    }).filter(Boolean);
    if (pinned.length) return pinned;
    return [baseName(r.source) || r.recordId, excerpt(r)].filter(Boolean);
  }

  function excerpt(r) {
    let text = String(r.contextText || r.contextPreview || '');
    if (r.contextKind === 'json') {
      try {
        const texts = Object.values(JSON.parse(text)).filter(v => typeof v === 'string');
        text = texts.sort((a, b) => b.length - a.length)[0] || text;
      } catch { /* cut off: show it as it is */ }
    }
    return text.replace(/\s*\n\s*/g, ' / ').slice(0, 90);
  }

  /* ---------- What was judged against what is defined now ---------- */
  /** The editor and saving reorder the fields and fill in empty ones as null: that changes nothing about how it judges. */
  const meant = (_key, v) => v === null ? undefined
    : typeof v === 'object' && !Array.isArray(v) ? Object.fromEntries(Object.entries(v).sort(([a], [b]) => a < b ? -1 : 1)) : v;
  function signature() {
    const { tableConfig, schedule: _, name, description, ...pipe } = ps().pipeline;
    return { pipe: JSON.stringify(pipe, meant), profiles: JSON.stringify(profileKeys().map(k => K().getProfileByKey(k))) };
  }
  function changedSince(run) {
    if (!run?.runId || profileKeys().some(k => !K().getProfileByKey(k))) return ''; // Still loading.
    const now = signature();
    // An earlier run was opened: changes count from here.
    if (use.sig?.runId !== run.runId) use.sig = { runId: run.runId, ...now };
    return now.pipe !== use.sig.pipe ? 'pipeline' : now.profiles !== use.sig.profiles ? 'profile' : '';
  }

  /* ---------- Drawing ---------- */
  /** Which AI a button starts: checks use the Decision AI when the flow has rules for it, corrections go to the chat. */
  const markOf = act => act === 'fix' ? ' ai-mark' : ['run', 'try', 'recheck', 'recheck-all'].includes(act) && profileKeys().length ? ' judge-mark' : '';
  const btn = (act, label, cls = 'btn btn-default', attrs = '') => `<button type="button" class="${cls}${markOf(act)}" data-use="${act}" ${attrs}>${esc(label)}</button>`;
  const tag = (label, color) => `<span class="home-tag is-${COLORS.includes(color) ? color : 'info'}">${esc(label)}</span>`;
  const shortTime = iso => { const d = new Date(iso); return Number.isNaN(d.getTime()) ? '' : d.toLocaleString([], { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' }); };

  function dropHtml() {
    if (!canDrop() || running()) return '';
    if (use.paste !== null) {
      return `<div class="use-drop"><label class="use-label" for="usePaste">${esc(t('use.pasteLabel'))}</label>
        <textarea id="usePaste" class="input" rows="7">${esc(use.paste)}</textarea>
        <div class="home-actions">${btn('paste-add', t('use.pasteAdd'), 'btn btn-primary')}${btn('paste-cancel', t('use.cancel'), 'home-link')}</div></div>`;
    }
    return `<div class="use-drop"><span>${esc(t(use.drop ? 'use.dropMore' : 'use.dropHere'))}</span>
      ${btn('drop-pick', t('use.dropPick'), 'home-link')}${pasteName() ? btn('paste', t('use.paste'), 'home-link') : ''}</div>`;
  }

  function sourceHtml(src) {
    if (src.drop) {
      return `<div class="use-source"><div class="use-label">${esc(t('use.dropSource', { n: src.n }))}</div>
        <div class="use-row"><b class="use-path">${esc(src.text)}</b>${running() ? '' : btn('drop-clear', t('use.dropClear'), 'btn btn-default btn-sm')}</div></div>`;
    }
    if (use.editing !== null) {
      return `<div class="use-source is-editing"><label class="use-label" for="useFolder">${esc(t('use.source'))}</label>
        <div class="use-row"><input id="useFolder" class="input mono" value="${esc(use.editing)}">
        ${isDesktop ? btn('pick-folder', t('use.pickFolder')) : ''}
        ${btn('folder-save', t('use.save'), 'btn btn-primary')}${btn('folder-cancel', t('use.cancel'), 'home-link')}</div></div>`;
    }
    const n = use.count;
    const count = src.folder && src.path ? (!n ? t('use.counting') : n.exists ? t('use.count', { n: n.n }) : '') : '';
    return `<div class="use-source"><div class="use-label">${esc(t('use.source'))}</div>
      <div class="use-row"><b class="use-path" title="${esc(src.text)}">${esc(src.text)}</b>${count ? `<span class="use-count">${esc(count)}</span>` : ''}
      ${src.path && n?.exists !== false ? btn('open-source', t(src.folder ? 'use.openFolder' : 'use.openFile'), 'btn btn-default btn-sm') : ''}
      ${src.folder ? btn('change-source', t(src.path ? 'use.changeFolder' : 'use.pickFolder'), 'btn btn-default btn-sm') : ''}</div></div>`;
  }

  const liveRuns = () => ps().ownRuns.filter(r => String(r.mode).toLowerCase() === 'live');

  function startHtml(run) {
    const src = source();
    const n = src.n ?? (src.folder && use.count?.exists ? use.count.n : null);
    const nothing = src.folder && !!src.path && !!use.count && (!use.count.exists || !use.count.n);
    const usesAi = profileKeys().length > 0 || steps().some(s => !s.writes) || !!ps().pipeline.preprocess?.llm?.enabled;
    const loose = looseSteps();
    const trial = isTrial(run) && !newInput();
    const all = n ? t('use.runFiles', { n }) : t('use.run');
    // Which buttons fit depends on the count and the earlier runs. Until both are in, only their place is kept.
    const ready = use.drop || (use.counted && ps().ownRunsLoaded);
    let actions;
    if (running()) {
      // A new-only check learns its number from the server, once it has read the input.
      const total = use.phase === 'judge' ? use.total || ps().runResult?.totalRecords || 0 : 0;
      const done = total ? Math.min(ps().runResult?.records?.length || 0, total) : 0;
      const text = !total ? t('use.reading') : done < total ? t('use.judging', { done, n: total }) : t('use.finishing');
      const stopping = (use.abort || ps().abortController)?.signal.aborted;
      actions = `<div class="use-progress" role="status"><span>${esc(stopping ? t('use.stopping') : text)}</span>
        <progress ${total ? `value="${done}" max="${total}"` : ''} aria-label="${esc(text)}"></progress>
        ${btn('stop', t('use.stop'), 'btn btn-default', stopping ? 'disabled' : '')}</div>`;
    } else if (use.paste !== null) {
      actions = ''; // A start button here would check the usual input, not the text being written.
    } else {
      const off = nothing ? 'disabled' : '';
      const first = !run || trial || newInput();
      const skips = skipsKnown(), remembered = use.memory?.remembered || 0;
      const canTry = (!run || newInput()) && (n == null || n > TRIAL) && !(skips && remembered);
      // Never checked before: start small.
      const fresh = canTry && !liveRuns().some(r => !r.oneOff);
      const tryBtn = canTry ? btn('try', t('use.tryFew', { n: TRIAL }), `btn ${fresh ? 'btn-primary' : 'btn-default'}`, off) : '';
      const redoBtn = skips && remembered ? btn('recheck-all', t('use.redo'), 'btn btn-default', off) : '';
      const runBtn = skips ? btn('run', t('use.runNew'), `btn ${fresh ? 'btn-default' : 'btn-primary'}`, off) + redoBtn
        : changedSince(run) && !newInput() ? '' : btn('run', first ? all : t('use.runAgain'), `btn ${first && !fresh ? 'btn-primary' : 'btn-default'}`, off);
      actions = `<div class="home-actions${ready ? '' : ' is-waiting'}">${fresh ? tryBtn + runBtn : runBtn + tryBtn}</div>`;
      const notes = [];
      if (first) {
        notes.push(t(usesAi ? 'use.quota' : 'use.quotaNone'));
        if (steps().some(s => s.asks)) notes.push(t('use.asksFirst'));
      }
      if (loose.length) notes.push(t('use.runsItself', { steps: loose.map(s => s.name).join(', ') }));
      if (ps().pipeline.schedule?.enabled) notes.push(t('use.scheduled', { n: ps().pipeline.schedule.intervalMinutes }));
      actions += notes.length ? `<p class="use-hint">${notes.map(esc).join(getLang() === 'ja' ? '' : ' ')}</p>` : '';
    }
    const missing = !nothing ? '' : `<p class="use-warn">${esc(!use.count.exists ? t('use.noFolder')
      : ps().pipeline.input.searchPattern && ps().pipeline.input.searchPattern !== '*' ? t('use.noFilesPattern', { pattern: ps().pipeline.input.searchPattern }) : t('use.noFiles'))}</p>`;
    // A check of a few dropped files must not hide the last one of the usual input.
    const runs = run || running() || !ready ? [] : liveRuns().filter(r => !(r.newOnly && !r.totalRecords));
    const last = runs.find(r => !r.oneOff), once = runs[0]?.oneOff ? runs[0] : null;
    const lastHtml = (r, label) => r ? `<p class="use-hint">${esc(t(label, { at: shortTime(r.timestamp), n: r.totalRecords }))} ${btn('last', t('use.lastOpen'), 'home-link', `data-run="${esc(r.runId)}"`)}</p>` : '';
    if (shown(run) && use.paste === null && use.editing === null && !newInput()) return lineHtml(run, src, missing);
    return `<section class="use-card">${sourceHtml(src)}${missing}${memoryHtml()}${actions}
      ${lastHtml(last, 'use.last')}${lastHtml(once, 'use.lastOnce')}${dropHtml()}</section>`;
  }

  /* Once there are results: the place and the button to go on. The rest is behind "…". */
  function lineHtml(run, src, missing) {
    const off = missing ? 'disabled' : '', skips = skipsKnown(), m = use.memory, trial = isTrial(run), changed = changedSince(run);
    const n = src.n ?? (src.folder && use.count?.exists ? use.count.n : null);
    const start = skips ? btn('run', t('use.runNew'), 'btn btn-primary', off) : changed ? ''
      : btn('run', !trial ? t('use.runAgain') : n ? t('use.runFiles', { n }) : t('use.run'), `btn ${trial ? 'btn-primary' : 'btn-default'}`, off);
    const item = (act, label, attrs = '') => btn(act, label, 'use-menu-item', attrs);
    const told = [skips && m ? memoryHtml() : '', ps().pipeline.schedule?.enabled ? `<p class="use-hint">${esc(t('use.scheduled', { n: ps().pipeline.schedule.intervalMinutes }))}</p>` : ''].join('');
    const menu = [
      skips && m?.remembered ? item('recheck-all', t('use.redo'), off) : '',
      src.path && use.count?.exists !== false ? item('open-source', t(src.folder ? 'use.openFolder' : 'use.openFile')) : '',
      src.folder && !src.drop ? item('change-source', t(src.path ? 'use.changeFolder' : 'use.pickFolder')) : '',
      canDrop() ? item('drop-pick', t('use.menuFiles')) + (pasteName() ? item('paste', t('use.menuPaste')) : '') : ''
    ].join('');
    const loose = looseSteps(); // Said beside the button for as long as it is there.
    return `<section class="use-card is-line"><div class="use-line-row"><b class="use-path" title="${esc(src.text)}">${esc(src.text)}</b>
      ${src.folder && src.path && use.count?.exists ? `<span class="use-count">${esc(t('use.count', { n: use.count.n }))}</span>` : ''}
      <span class="use-out">${src.drop ? btn('drop-clear', t('use.dropClear')) : ''}${start}
      ${menu || told ? `<details class="meta-menu use-more"><summary id="useMore" class="meta-menu-btn" aria-label="${esc(t('use.menu'))}" title="${esc(t('use.menu'))}">…</summary><div class="meta-menu-pop">${told}${menu}</div></details>` : ''}</span></div>
      ${missing}${trial && !changed ? `<p class="use-hint"><b>${esc(t('use.trialDone'))}</b> ${esc(t('use.trialDoneBody'))}</p>` : ''}
      ${loose.length ? `<p class="use-hint">${esc(t('use.runsItself', { steps: loose.map(s => s.name).join(', ') }))}</p>` : ''}</section>`;
  }

  function problemHtml() {
    if (running()) return '';
    const issues = use.issues || [];
    if (issues.length) {
      return `<section class="home-card is-error" role="alert"><h2>${esc(t('use.issues'))}</h2><ul>${issues.map(i => `<li>${esc(i)}</li>`).join('')}</ul>
        <div class="home-actions">${btn('fix', t('use.fix'))}</div></section>`;
    }
    if (use.error) {
      return `<section class="home-card is-error" role="alert"><h2>${esc(t('use.failed'))}</h2><p>${esc(use.error)}</p>
        ${use.engineError ? `<p>${esc(t('use.engineHint'))}</p>` : ''}
        <div class="home-actions">${use.engineError ? btn('engine', t('use.engineOpen')) : ''}${btn('fix', t('use.fix'))}</div></section>`;
    }
    return use.stopped ? `<p class="use-warn">${esc(t('use.stopped', use.stopped))}</p>` : '';
  }

  /* The profile got something else than it expects, so its results may be wrong. */
  function matchHtml(run) {
    const text = running() ? '' : window.inputMatch.runText(run);
    return text ? `<section class="home-card use-match" role="alert"><p>⚠ ${esc(text)}</p><div class="home-actions">${btn('fix-input', t('match.openFix'))}</div></section>` : '';
  }

  function changedHtml(run) {
    const change = changedSince(run);
    if (!change || running()) return '';
    const wrong = [...use.verdicts].filter(([id, v]) => v.to && run.records.some(r => r.recordId === id));
    const now = wrong.filter(([id, v]) => groupOf(run.records.find(r => r.recordId === id)).id === v.to).length;
    const text = use.partial ? t('use.checkedFixed', { ok: now, n: wrong.length }) : t('use.changed');
    return `<section class="home-card" role="status"><p>${esc(text)}</p>${K().pendingSteps().length ? `<p>${esc(t('use.nextStale'))}</p>` : ''}<div class="home-actions">
      ${change === 'profile' && wrong.length && !use.partial ? btn('recheck', t('use.checkFixed', { n: wrong.length }), 'btn btn-primary') : ''}
      ${newInput() || skipsKnown() ? '' : btn('run', t('use.runAgain'), change === 'profile' && wrong.length && !use.partial ? 'btn btn-default' : 'btn btn-primary')}</div></section>`;
  }

  function verdictHtml(r, g, groups) {
    if (failed(r) || !verdictOf(r) || r.review) return '';
    const id = esc(r.recordId), v = use.verdicts.get(r.recordId);
    if (use.picking === r.recordId) {
      const others = groups.filter(x => x.route && x.id !== g.id && x.id.split('|')[0] === g.id.split('|')[0]);
      return `<div class="use-verdict"><b>${esc(t('use.pick'))}</b>
        <input id="useWhy" class="input" value="${esc(use.why)}" placeholder="${esc(t('use.reason'))}" aria-label="${esc(t('use.reason'))}">
        <div class="home-actions">${others.map(x => btn('to', x.label, 'btn btn-default', `data-id="${id}" data-to="${esc(x.id)}"`)).join('')}${btn('pick-cancel', t('use.cancel'), 'home-link')}</div></div>`;
    }
    if (v?.ok) {
      const name = profileName(v.key), told = { added: 'use.testAdded', draft: 'use.testDraft', known: 'use.testKnown', other: 'use.testOther', none: 'use.testNone' }[v.test];
      return `<div class="use-verdict"><span class="home-ok">${esc(t('use.rightDone'))}</span>${v.busy ? '' : btn('undo', t(v.caseId ? 'use.undoTest' : 'use.undo'), 'home-link', `data-id="${id}"`)}
        <p class="use-tested" role="status">${esc(v.busy ? t('use.testBusy') : t(told, { name }))}${v.busy || v.test === 'none' ? '' : ` ${btn('tests', t('use.testOpen'), 'home-link', `data-id="${esc(v.key)}"`)}`}</p></div>`;
    }
    if (v) return `<div class="use-verdict"><span>${esc(verdictText(r, v))}</span>${btn('undo', t('use.undo'), 'home-link', `data-id="${id}"`)}</div>`;
    // The decision above says whether the result stands. What is left to say is that the rules are wrong.
    const item = isTrial(currentRun()) ? null : itemOf(r);
    if (item && desk().isOpen(item.status)) return `<div class="use-verdict">${btn('wrong', t('use.fixRules'), 'home-link', `data-id="${id}"`)}</div>`;
    const key = testProfile(r);
    return `<div class="use-verdict"><span>${esc(t('use.isIt'))}</span>${btn('right', t('use.right'), 'btn btn-default btn-sm', `data-id="${id}"`)}${btn('wrong', t('use.wrong'), 'btn btn-default btn-sm', `data-id="${id}"`)}
      <p class="use-tested">${esc(key ? t('use.rightHint', { name: profileName(key) }) : t('use.testNone'))}</p></div>`;
  }

  function verdictText(r, v) {
    if (v.ok) return t(v.caseId && !v.busy ? 'use.rightTested' : 'use.rightDone');
    if (groupOf(r).id === v.to) return t('use.fixedDone');
    return t(use.partial ? 'use.stillWrong' : 'use.wrongDone', { to: v.label });
  }

  /* What was read: described values as a list, long texts below them. */
  function inputHtml(r, profile) {
    const text = String(r.contextText || r.contextPreview || '');
    let data = null;
    if (r.contextKind === 'json') { try { data = JSON.parse(text); } catch { /* shown as text */ } }
    if (!data || typeof data !== 'object' || Array.isArray(data)) return `<pre>${esc(text.slice(0, 6000))}</pre>`;
    return valuesHtml(labelled(data, profile?.inputSchema));
  }

  /* Every value of an object, named by its description. */
  function labelled(data, schema) {
    const out = [];
    const walk = (obj, path) => Object.entries(obj).forEach(([k, v]) => {
      const at = path ? `${path}.${k}` : k;
      if (v == null || v === '' || (Array.isArray(v) && !v.length)) return;
      if (typeof v === 'object' && !Array.isArray(v)) return void walk(v, at);
      out.push([lead(schemaAt(schema, at)?.description) || k, v]);
    });
    walk(data, '');
    return out;
  }

  function valuesHtml(values) {
    const list = [], long = [];
    for (const [label, v] of values) {
      const shown = plainValue(v);
      (shown.length > 120 || shown.includes('\n') ? long : list).push([label, shown, v]);
    }
    return (list.length ? `<dl>${list.map(([k, v, raw]) => `<div><dt>${esc(k)}</dt><dd>${typeof raw === 'boolean' ? yesNoTag(raw) : esc(v)}</dd></div>`).join('')}</dl>` : '')
      + long.map(([k, v]) => `<h4>${esc(k)}</h4><pre>${esc(v.slice(0, 6000))}</pre>`).join('');
  }

  /* What an AI step says about all records together. */
  function outputHtml(p) {
    if (!AI_STEPS.includes(p.actionType) || !p.outputText) return '';
    let data = null;
    try { data = JSON.parse(p.outputText); } catch { /* a text */ }
    const schema = steps().find(s => s.id === p.actionId)?.schema;
    return `<details><summary data-id="${esc(`${p.branchId || ''}/${p.actionId}`)}">${esc(t('use.aiText'))}</summary>${data && typeof data === 'object' && !Array.isArray(data) ? valuesHtml(labelled(data, schema)) : `<pre>${esc(p.outputText)}</pre>`}</details>`;
  }

  function joinPath(folder, rel) {
    const base = String(folder || '').replace(/[\\/]+$/, '');
    const child = String(rel || '');
    if (!base) return child;
    if (base.startsWith('/')) return base + '/' + child.replace(/\\/g, '/').replace(/^\/+/, '');
    return base + '\\' + child.replace(/\//g, '\\').replace(/^\\+/, '');
  }

  function filePath(r) {
    const abs = s => /^([A-Za-z]:[\\/]|\\\\|\/)/.test(s || '');
    if (abs(r.fields?.path)) return r.fields.path;
    if (abs(r.source)) return r.source;
    const input = ps().pipeline.input || {};
    const folder = abs(input.folderPath) ? input.folderPath : use.count?.folder; // A relative folder starts at the data folder.
    return (input.sourceType || 'folder') === 'folder' && abs(folder) && r.source && !ps().inlineFiles?.length
      ? joinPath(folder, r.source) : '';
  }

  const longHtml = r => { const note = window.plainWords.longNote(r); return note ? `<p class="use-hint">${esc(note)}</p>` : ''; };
  function previewUrlFor(r) {
    const src = String(r?.source || r?.fields?.fileName || '').trim();
    if (!src || !window.imageUi?.isPreviewable(src)) return '';
    const params = new URLSearchParams({ source: src });
    if (use.drop?.folder) params.set('quickFolder', use.drop.folder);
    else if (ps().currentKey) params.set('pipelineKey', ps().currentKey);
    else return '';
    return '/api/pipelines/preview?' + params.toString();
  }

  /** inTable: the table beside it already shows every answer, so only what it cannot show is left. */
  function detailHtml(r, g, groups, at, total, inTable = false) {
    const ex = verdictOf(r);
    const profile = ex ? judgedProfile(ex, ex.profileKey || r.profileKey || ps().pipeline.profileKey) : null;
    const answers = ex?.errorKind ? [] : ex?.answers || [];
    const path = filePath(r), wrote = written(r), item = itemOf(r);
    const deciding = !isTrial(currentRun()) && !!item && desk().isOpen(item.status) && item.status !== 'processing';
    const reading = use.split && deciding; // Whoever decides reads it: not folded away.
    const [title, ...rest] = cells(r).map(clip);
    const previewUrl = previewUrlFor(r);
    const previewName = String(r?.fields?.fileName || r?.source || '');
    return `<div class="use-detail">
      ${use.split && !inTable ? `<header class="use-one"><h2>${esc(title)}</h2><p>${tag(g.label, g.color)} ${rest.map(x => `<span class="muted">${esc(x)}</span>`).join(' ')}</p></header>` : ''}
      ${total > 1 ? `<div class="use-walk">${btn('prev', t('use.prev'), 'home-link', at ? '' : 'disabled')}<span>${at + 1} / ${total}</span>${btn('next', t('use.next1'), 'home-link', at < total - 1 ? '' : 'disabled')}</div>` : ''}
      ${previewUrl ? window.imageUi.previewBoxHtml(previewUrl, previewName, { open: true }) : ''}
      ${inTable && !deciding && !failed(r) && !r.review ? '' : `<h3>${esc(t('use.why'))}</h3>${reasonsHtml(reasons(r))}`}${longHtml(r)}
      ${window.inputMatch.recordHtml(ex, profile?.inputSchema)}
      ${reading || deciding ? '' : deskHtml(r)}
      ${verdictHtml(r, g, groups)}
      ${reading ? `<div class="use-read"><h3>${esc(t('use.input'))}</h3>${inputHtml(r, profile)}</div>` : ''}
      ${wrote.length ? `<div class="use-wrote"><h3>${esc(t('use.wrote'))}</h3>${valuesHtml(wrote)}</div>` : ''}
      ${answers.length && !inTable ? `<details><summary>${esc(t('use.answers'))}</summary>${answerListHtml(answers, profile)}</details>` : ''}
      ${reading ? '' : `<details><summary>${esc(t('use.input'))}</summary>${inputHtml(r, profile)}</details>`}
      <div class="home-actions">${path ? btn('open-file', t('use.openFile'), 'home-link', `data-path="${esc(path)}"`) : ''}${btn('judgement', t('use.judgement'), 'home-link')}</div>
      ${deciding ? deskHtml(r) : ''}</div>`;
  }

  /** Every × and ？ that is listed, in reading order. */
  const badCells = (list, columns) => list.flatMap(({ r }) => columns.filter(q => ['no', 'unsure'].includes(cellOf(r, q).cls)).map(q => ({ id: r.recordId, q: q.name })));

  function stepBad(by) {
    const run = currentRun(), list = records(run), columns = columnsOf(run), bad = badCells(list, columns);
    const place = c => list.findIndex(x => x.r.recordId === c.id) * 1000 + columns.findIndex(q => same(q.name, c.q));
    const here = place({ id: use.open, q: use.q });
    const to = by > 0 ? bad.find(c => place(c) > here) : bad.findLast(c => place(c) < here);
    if (!to) return;
    use.q = to.q;
    openAt(list, list.findIndex(x => x.r.recordId === to.id));
    box.querySelector('.ask-cell.is-open')?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  }

  function cellHtml(r, q, stop) {
    const c = cellOf(r, q), label = `${cells(r)[0]} / ${q.heading}: ${c.word}`;
    return `<td class="ask-a"><button type="button" class="ask-cell is-${c.cls}${use.open === r.recordId && same(use.q, q.name) ? ' is-open' : ''}" data-use="cell" data-id="${esc(`${r.recordId}|${q.name}`)}" tabindex="${stop ? 0 : -1}" aria-label="${esc(label)}" title="${esc(label)}">${esc(c.sign)}</button></td>`;
  }

  /** One answer beside the table, then what the rules made of the whole record. */
  function answerPanel(run, list, groups, columns) {
    const x = list.find(y => y.r.recordId === use.open);
    if (!x) return '';
    const marks = tableKind() === 'marks';
    const { r, g } = x, q = columns.find(c => same(c.name, use.q)) || columns[0], a = answerIn(r, q), c = cellOf(r, q);
    const bad = badCells(list, columns), order = [...list.flatMap(y => columns.map(k => `${y.r.recordId}|${k.name}`))];
    const here = order.indexOf(`${r.recordId}|${q.name}`), at = bad.map(b => order.indexOf(`${b.id}|${b.q}`));
    const value = a && a.kind !== 'refused' ? a.kind === 'boolean' ? t(a.probability >= 0.5 ? 'ask.yes' : 'ask.no') : a.value : '';
    const said = !value ? esc(a && window.plainWords.refusedText(a) || a?.reason || t('ask.grid.noAnswer'))
      : esc(t(a.unsure ? 'ask.grid.leaning' : 'ask.grid.sure', { v: value, p: Math.round((a.sure || 0) * 100) + '%' }));
    const standards = q.kind === 'boolean' ? ['whenTrue', 'whenFalse'].filter(p => q[p]) : [];
    return `<aside class="ask-detail${q.heading.length > 8 ? ' is-long-heading' : ''}" data-scroll="panel" aria-label="${esc(t('ask.detail'))}"><header><h2>${esc(q.heading)}</h2>
        ${btn('bad-prev', t(marks ? 'ask.grid.prev' : 'use.prevUnsure'), 'btn btn-default btn-sm', at.some(n => n < here) ? '' : 'disabled')}${btn('bad-next', t(marks ? 'ask.grid.next' : 'use.nextUnsure'), 'btn btn-default btn-sm', at.some(n => n > here) ? '' : 'disabled')}${btn('panel-close', t('ask.detail.close'), 'btn btn-ghost btn-sm')}</header>
      <p class="ask-doc-title">${esc(cells(r)[0])}</p>
      ${q.instructions && q.instructions !== q.heading ? `<p class="ask-full">${esc(q.instructions)}</p>` : ''}
      ${standards.length ? `<dl class="ask-standard">${standards.map(p => `<dt>${esc(t('items.' + p))}</dt><dd>${esc(q[p])}</dd>`).join('')}</dl>` : ''}
      <p class="ask-answer"><b class="ask-sign is-${c.cls}" aria-hidden="true">${esc(c.sign)}</b> <span class="ask-pct">${said}</span></p>
      <section class="use-whole"><h3>${esc(t('use.whole'))} ${tag(g.label, g.color)}</h3>${detailHtml(r, g, groups, 0, 1, true)}</section></aside>`;
  }

  function answersHtml(run, list, groups) {
    const marks = tableKind() === 'marks', columns = columnsOf(run);
    const crosses = q => run.records.filter(r => cellOf(r, q).cls === 'no').length;
    const head = q => {
      const n = marks ? crosses(q) : 0, on = use.filter === NO + q.name;
      return `<th scope="col" class="ask-q" title="${esc(q.instructions || q.name)}"><div class="ask-q-head"><span>${esc(q.heading)}</span></div>
        ${n || on ? `<div class="ask-q-tools"><button type="button" class="ask-col-no" data-use="filter" data-id="${esc(NO + q.name)}" aria-pressed="${on}" aria-label="${esc(t('ask.grid.columnNo', { q: q.heading, n: num(n) }))}">× ${num(n)}</button></div>` : ''}</th>`;
    };
    const shown = list.slice(0, use.limit);
    const stop = shown.some(x => x.r.recordId === use.open) ? `${use.open}|${columns.find(q => same(q.name, use.q))?.name || columns[0]?.name}` : `${shown[0]?.r.recordId}|${columns[0]?.name}`;
    const row = ({ r, g }) => {
      const states = columns.map(q => cellOf(r, q).cls), [title, ...rest] = cells(r).map(clip), v = use.verdicts.get(r.recordId);
      const count = marks ? answerTable.counts({ no: states.filter(s => s === 'no').length, unsure: states.filter(s => s === 'unsure').length }) : '';
      const parts = r.execution?.partCount ? t('ask.parts.row', { n: r.execution.partCount }) : '';
      return `<tr class="${use.open === r.recordId ? 'is-open' : ''}"><th scope="row" class="ask-doc"><button type="button" class="ask-doc-name" data-use="row" data-id="${esc(r.recordId)}" title="${esc(title)}">${esc(title)}</button>
        ${marks ? '' : `${rest.map(x => `<span class="use-more">${esc(x)}</span>`).join('')}${waitsForPerson(r) || r.review ? tag(g.label, g.color) : ''}`}
        <span class="ask-row-counts">${esc([count, parts].filter(Boolean).join(' · '))}</span>
        ${failed(r) ? `<span class="ask-bad">${esc(clip(reasons(r)[0]?.text || t('use.failedGroup')))}</span>` : ''}${r.changed ? `<em class="use-by">${esc(t('use.changedItem'))}</em>` : ''}${v ? `<span class="${v.ok ? 'home-ok' : 'muted'}">${esc(verdictText(r, v))}</span>` : ''}</th>
        ${columns.map(q => cellHtml(r, q, stop === `${r.recordId}|${q.name}`)).join('')}</tr>`;
    };
    const panel = answerPanel(run, shown, groups, columns), below = sideBelow && !!panel;
    return `<div class="ask-body use-answers">${marks ? answerTable.legend() : ''}<div class="ask-main is-docs${panel && !below ? ' has-detail' : ''}">
        <div class="ask-grid-wrap"><div class="ask-grid is-matrix" data-scroll="grid"><table class="ask-matrix${marks ? '' : ' is-words'}"><thead><tr><th scope="col" class="ask-doc">${esc(t(marks ? 'ask.grid.document' : 'use.item'))}</th>${columns.map(head).join('')}</tr></thead>
          <tbody>${shown.map(row).join('')}</tbody></table>${list.length ? '' : `<p class="ask-empty">${esc(t('ask.noRows'))}</p>`}</div></div>${below ? '' : panel}</div>${below ? panel : ''}</div>`;
  }

  /** How many cells there are and what to look at, as in Ask in bulk. */
  function bandHtml(run, groups) {
    const columns = columnsOf(run), states = run.records.flatMap(r => columns.map(q => cellOf(r, q).cls)), n = s => num(states.filter(x => x === s).length);
    const chip = g => `<button type="button" class="ask-tile${['warn', 'danger'].includes(g.color) ? ' is-warn' : ''}" data-use="filter" data-id="${esc(g.id)}" aria-pressed="${use.filter === g.id}">${esc(t('use.kindCount', { kind: g.label, n: num(g.n) }))}</button>`;
    const mine = run.records.filter(needsYou).length;
    return `<div class="ask-band">${tableKind() === 'marks' ? `<span class="ask-total">${esc(t('ask.grid.total', { docs: num(run.records.length), items: num(columns.length), cells: num(states.length) }))} ${esc(t('ask.grid.totalBad', { no: n('no'), unsure: n('unsure') }))}</span>` : ''}
      ${mine ? chip({ id: MINE, label: t('use.mine'), n: mine }) : ''}${groups.filter(g => g.n).map(chip).join('')}${use.filter ? btn('filter', t('ask.sum.clear'), 'btn btn-ghost btn-sm', 'data-id=""') : ''}</div>`;
  }

  function rowHtml({ r, g, sure }, groups, at, total) {
    const open = use.open === r.recordId, why = reasons(r), v = use.verdicts.get(r.recordId);
    const [title, ...rest] = cells(r).map(clip);
    const reason = why.length > 1 ? t('use.andMore', { text: why[0].text, n: why.length - 1 }) : why[0]?.text || '';
    return `<li class="use-item${open ? ' is-open' : ''}"><button type="button" class="use-line" data-use="open" data-id="${esc(r.recordId)}" ${use.split ? open ? 'aria-current="true"' : '' : `aria-expanded="${open}"`}>
      ${tag(g.label, g.color)}<span class="use-who"><b>${esc(title)}</b>${rest.map(x => `<span>${esc(x)}</span>`).join('')}${r.changed ? `<em class="use-by">${esc(t('use.changedItem'))}</em>` : ''}</span>
      <span class="use-why">${esc(reason)}${sure == null ? '' : `<small>${esc(t('use.sure', { p: Math.round(sure * 100) + '%' }))}</small>`}</span>${v ? `<span class="use-mark ${v.ok ? 'home-ok' : ''}">${esc(verdictText(r, v))}</span>` : ''}</button>
      ${open && !use.split ? detailHtml(r, g, groups, at, total) : ''}</li>`;
  }

  /* A short list is read at a glance and needs none of this. */
  function toolsHtml(run, list) {
    if (run.records.length <= SEARCH_ABOVE && !use.query && !use.sort) return '';
    return `<div class="use-tools"><input id="useSearch" class="input" type="search" value="${esc(use.query)}" placeholder="${esc(t('use.search'))}" aria-label="${esc(t('use.search'))}">
      ${use.query.trim() ? `<span class="muted">${esc(t('use.found', { n: list.length }))}</span>` : ''}
      <label>${esc(t('use.sort'))}<select id="useSort" class="input">${['group', 'order', 'unsure'].map(s => `<option value="${s}" ${s === sortOf() ? 'selected' : ''}>${esc(t('use.sort.' + s))}</option>`).join('')}</select></label></div>`;
  }

  function openAt(list, at) {
    Object.assign(use, { open: list[at].r.recordId, picking: '', why: '', limit: Math.max(use.limit, Math.ceil((at + 1) / PAGE) * PAGE) });
    render();
  }

  /** Opens the result before or after. The button stays under the pointer, so that it can be pressed again and again. */
  function walk(b, by) {
    const list = records(currentRun()), at = list.findIndex(x => x.r.recordId === use.open) + by;
    if (!list[at]) return;
    const { top } = b.getBoundingClientRect(), other = by > 0 ? 'prev' : 'next';
    openAt(list, at);
    const now = box.querySelector(`[data-use="${by > 0 ? 'next' : 'prev'}"]`);
    if (now.disabled) box.querySelector(`[data-use="${other}"]`).focus({ preventScroll: true });
    if (use.split) box.querySelector('.use-item.is-open')?.scrollIntoView({ block: 'nearest' });
    else document.querySelector('.workspace').scrollTop += now.getBoundingClientRect().top - top;
  }

  const filterLabel = run => [use.filter === MINE ? t('use.mine')
    : use.filter.startsWith(NO) ? `${columnsOf(run).find(q => q.name === use.filter.slice(NO.length))?.heading}: ×`
    : use.filter && resultGroups(run).find(g => g.id === use.filter)?.label, use.query.trim() && `"${use.query.trim()}"`].filter(Boolean).join(' · ');

  /** Everything about how the open result was judged, in a dialog over this side. The list follows it, so closing it leaves the same result open. */
  function showJudgement() {
    const run = currentRun(), list = records(run), at = list.findIndex(x => x.r.recordId === use.open);
    if (!list[at]) return;
    const lane = list.map(x => run.records.indexOf(x.r));
    K().openPipelineRecordDetail(lane[at], lane, id => {
      const now = records(run), to = now.findIndex(x => x.r.recordId === id);
      if (!now[to]) return;
      openAt(now, to);
      box.querySelector('.use-item.is-open')?.scrollIntoView({ block: 'nearest' });
    });
  }

  /** The same results in the editor's table. Only a look: this side stays the one that opens next time. */
  let lookedIn = ''; // The pipeline whose table was opened large from here.
  function showInEdit() {
    const run = currentRun(), ids = records(run).map(x => x.r.recordId), label = filterLabel(run);
    choose('edit', false);
    K().showRecords({ ids, label });
    lookedIn = ps().currentKey;
  }

  /** The results as listed here, with their reasons. */
  function saveExcel() {
    const run = currentRun(), columns = tableKind() ? columnsOf(run) : [];
    window.exportPipelineXlsx({
      headers: [...columns.map(q => q.label || q.instructions || q.name), t('use.excelResult'), t('use.why')],
      rows: records(run).map(({ r, g }) => ({ recordId: r.recordId, values: [...columns.map(q => cellOf(r, q).sign), g.label, reasons(r).map(x => x.text).join(' / ')] }))
    });
  }

  function resultsHtml(run) {
    if (!shown(run)) return '';
    const groups = resultGroups(run), mine = run.records.filter(needsYou).length, table = !!tableKind();
    if (use.filter && use.filter !== MINE && !(table && use.filter.startsWith(NO)) && !groups.some(g => g.id === use.filter && g.n)) use.filter = '';
    const list = records(run, groups);
    // Kinds nothing fell into are left out: how it sorts is told beside the results.
    const tile = (id, label, n, color) => `<button type="button" class="use-tile${color ? ` is-${COLORS.includes(color) ? color : 'info'}` : ''}" data-use="filter" data-id="${esc(id)}" aria-pressed="${use.filter === id}" title="${esc(label)}"><span>${esc(label)}</span><b>${n}</b></button>`;
    const cut = run.records.filter(r => r.truncated && window.plainWords.longNote(r)); // Looks as sure as the others otherwise.
    const at = run.timestamp || run.startedAt || ps().ownRuns.find(r => r.runId === run.runId)?.timestamp;
    const fresh = run.newOnly && !run.newOnly.recheckAll ? run.newOnly : null;
    const heading = fresh
      ? t('use.newResults', { a: num(fresh.newCount + fresh.changedCount), s: num(mine) })
      : t('use.results');
    return `<section class="use-results"><div class="use-head"><h2>${esc(heading)}</h2>${fresh?.changedCount ? `<span class="muted">${esc(t('use.changedCount', { n: num(fresh.changedCount) }))}</span>` : ''}${run.oneOff ? `<span class="use-by">${esc(t('history.oneOff'))}</span>` : ''}
      <span class="muted">${esc(at ? t('use.resultsLead', { n: run.records.length, at: shortTime(at) }) : '')}</span>
      ${facesHtml(run)}<span class="use-out">${btn('table', t('use.table'), 'home-link', `title="${esc(t('use.inEditHint'))}"`)}${btn('excel', list.length < run.records.length ? t('use.excelSome', { n: list.length }) : t('use.excel'), 'btn btn-default', list.length ? '' : 'disabled')}</span></div>
      ${table ? bandHtml(run, groups) : `<div class="use-tiles" role="group" aria-label="${esc(t('use.results'))}">${mine ? tile(MINE, t('use.mine'), mine) : ''}${tile('', t('use.all'), run.records.length)}${groups.filter(g => g.n).map(g => tile(g.id, g.label, g.n, g.color)).join('')}</div>`}
      ${cut.length ? `<p class="use-long">⚠ ${esc(t('use.long.count', { n: num(cut.length) }))} ${esc(window.plainWords.longNote(cut[0]))}</p>` : ''}
      ${toolsHtml(run, list)}
      ${table ? answersHtml(run, list, groups) : `<ul class="use-list">${list.slice(0, use.limit).map((x, i) => rowHtml(x, groups, i, list.length)).join('') || `<li class="muted">${esc(t('use.none'))}</li>`}</ul>`}
      ${list.length > use.limit ? btn('more', t('use.more', { n: list.length - use.limit })) : ''}</section>`;
  }

  function waitsForPerson(r) {
    const ex = verdictOf(r);
    if (!ex || ex.errorKind || r.review) return false;
    const profile = K().getProfileByKey(ex.profileKey || r.profileKey || ps().pipeline.profileKey);
    if (profile?.routes?.some(x => x.agentAction)) return ex.agentAction === 'ask_human';
    let warn = false;
    forEachLeafCondition(profile?.routes?.find(x => x.id === ex.route)?.condition, c => { if (c.useProfileWarnThreshold) warn = true; });
    return warn;
  }

  /* The steps that ran. One tells something when it failed or left a file or a text to open. */
  function doneSteps(run) {
    return (run.postActionResults || []).filter(p => ['ok', 'error', 'failed'].includes(p.status)).map(p => {
      const ok = p.status === 'ok';
      const more = `${p.errorMessage ? `<p>${esc(p.errorMessage)}</p>` : ''}${K().outputPathsHtml([p.outputText, p.outputPreview, ...(p.logs || []).map(l => l.message)].filter(Boolean).join('\n'))}${outputHtml(p)}`;
      return { ok, tells: !ok || !!more, name: steps().find(s => s.id === p.actionId)?.name || p.actionId, more };
    });
  }
  const doneList = list => `<ul class="use-done">${list.map(s => `<li><span class="${s.ok ? 'home-ok' : 'use-bad'}">${esc(t(s.ok ? 'use.stepOk' : 'use.stepError'))}</span><div><b>${esc(s.name)}</b>${s.more}</div></li>`).join('')}</ul>`;

  /* Those with nothing to look at come after the results, in one line. */
  function restHtml(run) {
    if (!run || running() || isTrial(run) || use.stopped) return '';
    const all = doneSteps(run), rest = all.filter(s => !s.tells);
    return rest.length ? `<details class="use-rest"><summary>${esc(t(rest.length < all.length ? 'use.doneOthers' : 'use.doneAll', { n: rest.length }))}</summary>${doneList(rest)}</details>` : '';
  }

  function afterHtml(run) {
    if (!run || running() || isTrial(run) || use.stopped) return '';
    let out = '';
    const pending = K().pendingSteps();
    const name = id => steps().find(s => s.id === id)?.name || id;
    if (pending.length && !changedSince(run)) {
      out += `<section class="home-card use-next"><h2>${esc(t('use.next'))}</h2>
        <ul>${pending.map(e => `<li>${esc(name(e.pr.actionId))}</li>`).join('')}</ul>
        <div class="home-actions">${btn('approve', t('use.nextOpen'), 'btn btn-primary')}</div></section>`;
    }
    const shown = doneSteps(run).filter(s => s.tells);
    if (shown.length) out += `<section><h2>${esc(t('use.done'))}</h2>${doneList(shown)}</section>`;
    const queued = queuedSteps(run);
    if (queued) out += `<p class="use-hint">${esc(t('use.queued', { n: queued }))} ${btn('reviews', t('use.reviewsOpen'), 'home-link')}</p>`;
    return out;
  }

  /* The way from what is read to what is left behind, in at most four steps. Only names the pipeline and its profiles already have. */
  const KINDS = { xlsx: 'Excel', xlsm: 'Excel', xls: 'Excel', docx: 'Word', pptx: 'PowerPoint', pdf: 'PDF', csv: 'CSV', json: 'JSON', eml: 'EML', png: 'PNG', jpg: 'JPEG', jpeg: 'JPEG', webp: 'WebP', bmp: 'BMP', tif: 'TIFF', tiff: 'TIFF' };
  function flowSteps() {
    const { input = {}, preprocess: pre = {}, profileKey } = ps().pipeline;
    const type = input.sourceType || 'folder', script = type === 'script', parts = branches();
    const kind = type === 'folder' && !use.drop ? KINDS[/^\*\.(\w+)$/.exec(input.searchPattern || '')?.[1]?.toLowerCase()] : '';
    const reads = use.drop ? t('use.flowOnce') : type === 'connector' ? ps().connectors?.connectors?.find(x => x.id === input.connector?.id)?.name || input.connector?.id || t('use.sourceNone')
      : kind ? t('use.flowKind', { kind }) : type === 'folder' ? t('use.flowFiles') : source().text;
    const out = [{ label: t('use.flowRead'), text: reads }];
    if (pre.llm?.enabled) out.push({ label: t('use.flowPrepare'), text: t('use.flowExtract') });
    else if (pre.enabled && !script) out.push({ label: t('use.flowPrepare'), text: t('use.flowTidy') });
    if (parts.length) out.push({ label: t(profileKeys().length ? 'use.flowSortJudge' : 'use.flowSort'), text: t('use.flowKinds', { n: parts.length }) });
    else if (profileKey) out.push({ label: t('use.flowJudge'), text: K().getProfileByKey(profileKey)?.name || baseName(profileKey) });
    const { own, rest, only } = afterwards();
    if (only) out.push({ label: t(only.asks ? 'use.afterAsk' : 'use.afterAuto'), text: only.name });
    else if (rest.length || own.length) out.push({ label: t('use.after'), text: t(rest.length ? 'use.flowSteps' : 'use.flowOwnSteps', { n: rest.length || own.length }) });
    return out;
  }

  /** What follows one result is told with that result; the rest comes after all of them. A single last step fits into the flow. */
  function afterwards(groups = definedGroups()) {
    const own = [], rest = [];
    for (const s of steps()) (groups.some(g => g.id === s.group) ? own : rest).push(s);
    return { own, rest, only: rest.length === 1 && !rest[0].route ? rest[0] : null };
  }

  /** folded: below the results, together with what the pipeline is for. */
  function meaningsHtml(folded) {
    const groups = definedGroups(), { own, rest, only } = afterwards(groups), desc = folded ? ps().pipeline.description : '';
    if (!groups.length && !rest.length && !desc) return '';
    const how = s => `<small class="use-by">${esc(t(s.asks ? 'use.afterAsk' : 'use.afterAuto'))}</small>`;
    const list = (items, noAi) => `<ul class="use-meanings">${items.map(g => `<li>${tag(g.name, g.color)}<div>${g.desc && !(noAi && g.desc === t('use.noAi')) ? `<p>${esc(g.desc)}</p>` : ''}${own.filter(s => s.group === g.id).map(s => `<p class="use-then"><span>${esc(s.name)}</span>${how(s)}</p>`).join('')}</div></li>`).join('')}</ul>`;
    // One list for each kind of record: the kinds have results of the same name.
    const kinds = [...new Set(groups.map(g => g.via || ''))];
    const sorted = kinds.length < 2 ? list(groups) : `<div class="use-kinds${kinds.length > 2 ? ' is-many' : ''}">${kinds.map(k => `<section><h3>${esc(k || t('use.noAi'))}</h3>${list(groups.filter(g => (g.via || '') === k), !k)}</section>`).join('')}</div>`;
    const lists = (groups.length ? `<div><h2>${esc(t('use.meanings'))}</h2>${sorted}</div>` : '')
      + (rest.length && !only ? `<div><h2>${esc(t('use.after'))}</h2><ul class="use-after">${rest.map(s => `<li>${s.route ? tag(s.route.label || s.route.id, s.route.color) : ''}<p><span>${esc(s.name)}</span>${how(s)}</p></li>`).join('')}</ul></div>` : '');
    const body = `<div class="use-way"><h2>${esc(t('use.flow'))}</h2><ol class="use-steps">${flowSteps().map(s => `<li><small>${esc(s.label)}</small><span>${esc(s.text)}</span></li>`).join('')}</ol></div>
      <div class="use-flow${kinds.length > 1 ? ' is-sorted' : ''}">${lists}</div>`;
    return folded ? `<details class="use-about"><summary>${esc(t('use.overview'))}</summary><div class="use-overview">${desc ? `<p>${esc(desc)}</p>` : ''}${body}</div></details>` : `<section class="use-overview">${body}</section>`;
  }

  /** The result picked in the list, beside it or below it. During a spot check, the one to check.
     In the table of answers the panel beside the table is this detail, so no second pane is drawn. */
  function sideHtml(run, spot) {
    const groups = resultGroups(run), list = records(run, groups), at = list.findIndex(x => x.r.recordId === use.open);
    const body = spot || (at < 0 ? `<p class="muted">${esc(t('use.pickOne'))}</p>` : detailHtml(list[at].r, list[at].g, groups, at, list.length));
    return `<aside class="use-side is-one" tabindex="-1" aria-label="${esc(t('use.one'))}">${body}</aside>`;
  }

  /* Beside the work, or below it when the results need the width. The same for every pipeline in this browser.
     With results the right column is the picked result (or its panel in the table); before a check it is
     what the pipeline is for and what to ask the AI. */
  const SIDE = 'ds.useSideBelow';
  let sideBelow = false;
  try { sideBelow = localStorage.getItem(SIDE) === '1'; } catch { /* private window */ }
  const sideBtn = document.getElementById('useSideBtn');
  sideBtn.addEventListener('click', moveSide);
  function moveSide() {
    sideBelow = !sideBelow;
    try { localStorage.setItem(SIDE, sideBelow ? '1' : '0'); } catch { /* private window */ }
    render();
  }

  /* Before a check: the work in the middle; what it is and what to ask for beside it, or above and below it when there is no room.
     With results: what starts the next check in one line, then the results and the picked result. */
  function draw() {
    const run = currentRun(), desc = ps().pipeline.description, results = shown(run);
    const spot = spotHtml(run), table = !!tableKind(), beside = results && use.split && use.spot && !table; // The card itself; its start and its outcome stay above the list.
    const ocrWarn = run?.ocrWarning && window.imageUi ? window.imageUi.warningBannerHtml(run.ocrWarning) : '';
    const top = (unsaved() ? `<div class="use-dirty"><span>${esc(t('use.dirty'))}</span>${btn('save', t('use.save'), 'btn btn-default btn-sm')}${btn('discard', t('use.discard'), 'home-link')}</div>` : '')
      + startHtml(run) + ocrWarn + problemHtml() + rulesHtml() + nothingNewHtml(run) + matchHtml(run) + changedHtml(run) + afterHtml(run) + (beside ? '' : spot);
    if (results) {
      return `<div class="use-top">${top}</div><div class="use-main">${resultsHtml(run)}${offerHtml(run)}${restHtml(run)}${daysHtml()}${meaningsHtml(true)}</div>${use.split && !table ? sideHtml(run, beside ? spot : '') : ''}`;
    }
    return (desc ? `<section class="use-lead"><h2>${esc(t('use.about'))}</h2><p>${esc(desc)}</p></section>` : '')
      + `<div class="use-main">${top}${restHtml(run)}${meaningsHtml(false)}</div>`
      + `<div class="use-side">${daysHtml()}<section><h2 class="ai-mark">${esc(t('use.ask'))}</h2><div class="use-chips">${[1, 2, 3, 4].map(n => btn('ask', t('use.ask' + n), 'chat-example', `data-n="${n}"`)).join('')}</div></section></div>`;
  }

  function render() {
    const on = isUse(), root = document.getElementById('pipelineWorkspace');
    // The look is over: the next visit to Edit shows its diagram again.
    if (lookedIn && (on || lookedIn !== ps().currentKey)) { lookedIn = ''; K().toggleResultsSize(false); }
    root.classList.toggle('is-use', on);
    box.classList.toggle('is-side-below', sideBelow);
    sideBtn.setAttribute('aria-pressed', String(!sideBelow));
    sideBtn.title = t(sideBelow ? 'use.sideBeside' : 'use.sideBelow');
    document.documentElement.classList.toggle('is-using', on);
    if (on && box.classList.contains('hidden')) box.innerHTML = html = ''; // Left over from the last visit.
    box.classList.toggle('hidden', !on);
    document.getElementById('pipeSides').classList.toggle('hidden', !saved());
    document.querySelectorAll('[data-pipe-side]').forEach(b => {
      const active = (b.dataset.pipeSide === 'use') === on;
      b.classList.toggle('active', active);
      b.setAttribute('aria-pressed', String(active));
    });
    const title = document.getElementById('pipelineTitle');
    if (on) { title.removeAttribute('role'); title.removeAttribute('tabindex'); }
    else { title.setAttribute('role', 'button'); title.tabIndex = 0; }
    if (!on) { html = ''; window.settleArrival?.(); return; }
    if (use.key !== ps().currentKey) {
      use.abort?.abort();
      open();
    }
    watchMemory();
    // Until then the previous page stays, out of reach, instead of a half-filled one.
    box.inert = !drawable();
    if (box.inert) return;
    place(currentRun());
    noteRun();
    const next = draw();
    if (next === html) return void window.settleArrival?.();
    // Drawing again would break off a word that is still being converted (IME): compositionend draws it.
    if (composing && box.contains(document.activeElement)) { late = true; return void window.settleArrival?.(); }
    html = next;
    const results = shown(currentRun());
    box.classList.toggle('has-results', results);
    box.classList.toggle('is-split', results && use.split && !sideBelow && !tableKind());
    // Keep the place: the field being typed in, or the button just pressed.
    const active = box.contains(document.activeElement) ? document.activeElement : null;
    const back = active?.id ? '#' + active.id
      : active?.name === 'useRoute' ? `[name="useRoute"][value="${CSS.escape(active.value)}"]`
      : active?.dataset.use ? `[data-use="${active.dataset.use}"]` + (active.dataset.id != null ? `[data-id="${CSS.escape(active.dataset.id)}"]` : '') : '';
    const caret = active?.selectionStart;
    const paneAt = box.querySelector('.use-side.is-one')?.scrollTop || 0, deskAt = box.querySelector('.rev-desk-body')?.scrollTop || 0;
    const named = s => `${s.dataset.id || ''} ${s.textContent}`;
    const opened = [...box.querySelectorAll('details[open] > summary')].map(named);
    const at = [...box.querySelectorAll('[data-scroll]')].map(el => [el.dataset.scroll, el.scrollLeft, el.scrollTop, use.shown]);
    box.innerHTML = next;
    box.querySelectorAll('details > summary').forEach(s => { if (opened.includes(named(s))) s.parentElement.open = true; });
    use.shown = use.open + '|' + use.q;
    for (const [name, left, top, was] of at) {
      const el = box.querySelector(`[data-scroll="${name}"]`);
      if (el && (name === 'grid' || was === use.shown)) Object.assign(el, { scrollLeft: left, scrollTop: top });
    }
    const el = back && box.querySelector(back);
    if (el) { el.focus({ preventScroll: true }); if (caret != null) el.setSelectionRange?.(caret, caret); }
    const pane = box.querySelector('.use-side.is-one');
    if (pane && drawnOne === use.open) pane.scrollTop = paneAt;
    const choices = box.querySelector('.rev-desk-body');
    if (choices && drawnOne === use.open) choices.scrollTop = deskAt;
    drawnOne = use.open;
    window.imageUi?.mountPreviews(box);
    window.settleArrival?.();
    window.renderChatContext?.();
  }

  let composing = false, late = false; // late: something was to be drawn in the meantime.
  let drawnOne = ''; // The result in the pane beside the list: while it stays, so does the place in it.
  let timer = 0;
  function schedule() {
    if (timer) return;
    timer = setTimeout(() => { timer = 0; render(); }, 0);
  }

  /* ---------- Checking ---------- */
  function confirmMany(n) {
    return new Promise(resolve => openConfirmModal(t('use.confirmMany', { n }), t('use.confirmManyBody', { n }), () => resolve(true),
      { okLabel: t('use.confirmManyOk', { n }), okVariant: 'primary', onCancel: () => resolve(false) }));
  }

  /* The first files of a folder are often alike: take the first, the middle and the last. */
  function spread(all) {
    if (all.length <= TRIAL) return all;
    return Array.from({ length: TRIAL }, (_, i) => all[Math.round(i * (all.length - 1) / (TRIAL - 1))]);
  }

  /* The judging AI is not signed in or not set up: changing the pipeline cannot help. */
  const NOT_READY = ['unauthenticated', 'unauthorized', 'notEnabled', 'noModel', 'unavailable'];

  async function run(trial, recheck = false) {
    if (running()) return;
    const mine = use, ac = new AbortController();
    use.issues = K().issues().filter(i => i.level === 'error' && !(trial && i.node?.kind === 'action') && !(use.drop && i.node?.step === 'input')).map(i => i.text);
    Object.assign(use, { error: '', engineError: false, stopped: null });
    if (use.issues.length) return render();
    Object.assign(use, { phase: 'read', abort: ac, total: 0, picking: '' });
    setMode('live', true);
    render();
    try {
      await K().loadProfiles();
      // Reading everything lets the trial pick records from all over the input. With an LLM in the reading step that would cost quota.
      const few = trial && ps().pipeline.preprocess?.llm?.enabled;
      let pipeline = few ? { ...ps().pipeline, input: { ...ps().pipeline.input, maxRecords: TRIAL } } : ps().pipeline;
      const sig = signature(), { drop } = use;
      if (drop) pipeline = await dropPipeline(pipeline, ac.signal);
      // What is new is decided by the server while it runs. The records of a preview would skip that.
      const skips = !trial && skipsKnown();
      if (skips && recheck) return await judge(null, 0, { trial, drop, ac, sig, recheck });
      const pre = await api('/api/pipelines/preprocess', {
        method: 'POST', signal: ac.signal,
        body: JSON.stringify({ pipeline, pipelineKey: ps().currentKey, mode: 'live', inlineFiles: drop ? null : K().inlineFilesToSend(), ...(skips ? { newOnly: true } : {}) })
      });
      if (!pre.success) throw new Error(pre.errorMessage || pre.logs?.filter(l => l.level === 'error').map(l => l.message).join(' ') || t('use.failed'));
      if (!pre.records?.length && !skips) throw new Error(t('use.noRecords'));
      // "Open the file" has to find the copy, not a file of that name in the usual folder.
      if (drop) for (const r of pre.records) if (r.fields && !r.fields.path && drop.some(f => f.name === r.source)) r.fields.path = joinPath(pipeline.input.folderPath, r.source);
      const list = trial ? spread(pre.records) : pre.records;
      const toAi = list.filter(r => !r.branchSkippedAi).length;
      // The button already named the number of files. Ask only when far more came out of them; the new-only button names none.
      const named = skips ? 0 : (drop ? drop.length : use.count?.n) || 0;
      if (!trial && profileKeys().length && toAi > Math.max(ASK_ABOVE, named) && !(await confirmMany(toAi))) return;
      if (ac.signal.aborted || mine !== use) return;
      await judge(skips ? null : list, list.length, { trial, drop, ac, sig, recheck });
    } catch (e) {
      if (!ac.signal.aborted) mine.error = e.message;
    } finally {
      Object.assign(mine, { phase: '', abort: null, memorySig: '' });
      render();
      if (mine === use && newOnly()) loadMemory();
      window.homeReviewsChanged?.();
    }

    async function judge(records, total, { trial, drop, ac, sig, recheck }) {
      Object.assign(use, { phase: 'judge', total, open: '', filter: '', query: '', limit: PAGE, partial: false, ranDrop: drop, spot: false });
      use.verdicts.clear();
      ps().runResult = null;
      render();
      const res = await window.runFullPipeline({ records, trial, oneOff: !!drop, recheckAll: recheck, abort: ac, onError: e => { mine.error = e.message; } });
      if (mine !== use) return;
      const shown = ps().runResult;
      if (res?.runId) {
        use.sig = { runId: res.runId, ...sig };
        use.trialRun = trial ? res.runId : '';
        use.dropRun = drop ? res.runId : '';
        if (res.records.some(waitsForPerson)) await loadBatch(res); // So that the results are drawn once, with what waits.
        if (mine !== use) return;
        const bad = res.records.filter(failed);
        if (bad.length && bad.length === res.records.length && !use.error) {
          use.error = bad[0].note || bad[0].execution?.errorMessage || bad[0].status;
          use.engineError = NOT_READY.includes(bad[0].execution?.errorKind);
        }
      } else if (ac.signal.aborted && shown) use.stopped = { done: shown.records.length, n: total || shown.totalRecords };
    }
  }

  async function recheck() {
    const mine = use;
    ps().selectedRecordIds = new Set([...use.verdicts].filter(([, v]) => v.to).map(([id]) => id));
    use.phase = 'recheck';
    setMode('live', true);
    render();
    try {
      // On failure it has shown the reason, and the old results still stand.
      if (await window.rerunSelectedPipelineRecords()) mine.partial = true;
    } finally {
      ps().selectedRecordIds.clear();
      mine.phase = '';
      render();
    }
  }

  /* ---------- "Right" keeps the record as a test of the profile that judged it ---------- */
  const profileName = key => K().getProfileByKey(key)?.name || baseName(key);

  /** The profile whose tests can take this record, or ''. A later profile judged another input, and a shortened input or a result that is gone would test something else. */
  function testProfile(r) {
    const ex = r.execution, key = ex?.profileKey || r.profileKey || ps().pipeline.profileKey;
    return ex && verdictOf(r) === ex && !r.truncated && !ex.partCount && r.contextText && K().getProfileByKey(key)?.routes?.some(x => x.id === ex.route) ? key : '';
  }

  let testsQueue = Promise.resolve(); // One at a time: each change reads the file and writes it back.
  /** change(cases) edits the list and says whether it did. With unsaved edits open in the editor the case joins them, or saving those would drop it. */
  function editTests(key, change) {
    const open = () => state.doc?.profileKey === key;
    const redraw = dirty => {
      markDirty(dirty);
      document.getElementById('tabTestCount').textContent = String(state.doc.testSuite.cases.length);
      renderQuickTestButtons();
      renderTestCasesTable();
      autoRunTests();
    };
    const work = async () => {
      if (open() && state.dirty) {
        if (change(state.doc.testSuite.cases)) redraw(true);
        return true;
      }
      const doc = await api(`/api/profiles/${encodeKeyPath(key)}`);
      const suite = doc.testSuite || { profileId: doc.profile.id, cases: [] };
      suite.cases ||= [];
      if (!change(suite.cases)) return false;
      await api(`/api/tests/${encodeKeyPath(key)}`, { method: 'PUT', body: JSON.stringify(suite) });
      if (open() && !state.dirty) { state.doc.testSuite = suite; redraw(false); }
      return false;
    };
    return testsQueue = testsQueue.catch(() => {}).then(work);
  }

  /** test: 'added' | 'draft' (added to unsaved edits) | 'known' (was there) | 'other' (there with another result) | 'none' (cannot be one) */
  async function right(id) {
    const mine = use, r = currentRun().records.find(x => x.recordId === id), key = testProfile(r);
    const v = { ok: true, test: 'none', key, busy: !!key };
    mine.verdicts.set(id, v);
    spotMark(id, 'ok');
    render();
    if (!key) return;
    try {
      const draft = await editTests(key, cases => {
        const twin = cases.find(c => c.contextText === r.contextText);
        if (twin) { v.test = same(twin.expectedRoute, r.execution.route) ? 'known' : 'other'; return false; }
        const [made] = window.kitMakeCases(cases, [{ rec: r, expectedRoute: r.execution.route }]);
        cases.push(made);
        Object.assign(v, { test: 'added', caseId: made.id });
        return true;
      });
      if (draft && v.caseId) v.test = 'draft';
    } catch (e) {
      mine.verdicts.delete(id);
      spotMark(id, '');
      showToast(t('use.testFailed', { msg: e.message }), true);
    }
    v.busy = false;
    render();
  }

  async function undo(id) {
    const mine = use, v = mine.verdicts.get(id), r = currentRun().records.find(x => x.recordId === id);
    if (v.caseId) {
      v.busy = true;
      render();
      try {
        await editTests(v.key, cases => {
          const at = cases.findIndex(c => c.id === v.caseId && c.contextText === r.contextText);
          if (at >= 0) cases.splice(at, 1);
          return at >= 0;
        });
      } catch (e) {
        v.busy = false;
        showToast(t('use.testFailed', { msg: e.message }), true);
        return render();
      }
    }
    mine.verdicts.delete(id);
    spotMark(id, '');
    render();
  }

  async function showTests(key) {
    await openProfileFromPipeline(key, ps().currentKey);
    if (state.view === 'profile' && state.selectedKey === key) switchMode('tests');
  }

  /* ---------- Talking to the AI ---------- */
  async function tell(text) {
    if (chat.running) { showToast(t('chat.busy'), true); return false; }
    toggleChat(true);
    if (!chat.backends.length) await loadChatBackends(); // Not loaded until the chat is opened for the first time.
    if (!currentBackend()) { showToast(t('home.noAi'), true); return false; }
    sendChatMessage(text);
    return true;
  }

  async function correct(id, to) {
    const run = currentRun(), r = run?.records.find(x => x.recordId === id);
    const label = resultGroups(run).find(g => g.id === to)?.label || to;
    const why = use.why.trim();
    if (!(await tell(t('use.wrongText', { source: cells(r)[0], from: groupOf(r).label, to: label, why: why ? t('home.wrongWhy', { why }) : '' })))) return;
    use.verdicts.set(id, { to, label });
    spotMark(id, 'ng');
    Object.assign(use, { picking: '', why: '' });
    render();
  }

  /** What the AI is told about this screen, in [Screen]. */
  function context() {
    if (!isUse()) return '';
    const out = [use.drop ? `Reads, for this check only, ${use.drop.length} files the user dropped or pasted: ${source().text.slice(0, 500)}. The saved input is not changed.`
      : `Reads from: ${source().text}` + (use.count ? ` (${use.count.exists ? use.count.n + ' files' : 'folder not found'})` : '')];
    out.push('Profiles that judge: ' + (profileKeys().join(', ') || 'none (no AI)'));
    out.push('Flow shown: ' + flowSteps().map(s => `${s.label}: ${s.text}`).join(' -> '));
    if (use.issues?.length) out.push('Cannot run: ' + use.issues.join(' / '));
    if (use.error) out.push('Shown error: ' + use.error);
    if (newOnly()) out.push('Judges only new or changed items' + (use.memory ? `; ${use.memory.remembered} remembered${use.memory.rulesChanged ? ', judged by rules that have changed since' : ''}` : '') + '.');
    const run = currentRun();
    if (run?.newOnly) out.push(`This check: ${run.newOnly.newCount} new, ${run.newOnly.changedCount} changed, ${run.newOnly.knownCount} skipped as judged before.`);
    if (!run?.records?.length) { out.push('No results on screen yet.'); return out.join('\n'); }
    out.push(`Results on screen${isTrial(run) ? ' (a trial of a few records)' : ''}${run.oneOff ? ' (files handed over once, not the saved input)' : ''}: ` + resultGroups(run).filter(g => g.n).map(g => `${g.label} ${g.n}`).join(', '));
    const unfit = window.inputMatch.runText(run);
    if (unfit) out.push('Warning on screen, the input did not match the profile: ' + unfit);
    const change = changedSince(run);
    if (change) out.push('The definition was changed after these results.');
    const describe = r => JSON.stringify({
      source: r.source, contextKind: r.contextKind, input: String(r.contextText || '').slice(0, 1500), profileKey: verdictOf(r)?.profileKey || r.profileKey || undefined,
      aiWrote: written(r).length ? Object.fromEntries(written(r).map(([k, v]) => [k, plainValue(v).slice(0, 500)])) : undefined,
      result: groupOf(r).route || groupOf(r).label, reasons: reasons(r).map(x => x.text), answers: (verdictOf(r)?.answers || []).map(summarizeAnswer)
    });
    const listed = records(run), narrowed = filterLabel(run);
    if (narrowed) out.push(`Only these are listed: ${narrowed} (${listed.length} of ${run.records.length})`);
    if (canTable()) out.push(`Results are shown as: ${{ marks: 'a table of ○ × ？', words: 'a table of answers in words' }[tableKind()] || 'a list with one result each'} (switched with "${t('use.face')}" above the results)`);
    if (tableKind()) {
      const columns = columnsOf(run);
      out.push(`Shown as a table of items against questions, as in Ask in bulk${tableKind() === 'marks' ? ' (○ yes, × no, ？ unsure, － no answer)' : ''}: ${columns.map(q => `${q.name} = ${q.heading}`).join(', ')}`);
      out.push(...listed.slice(0, 20).map(({ r }) => `${cells(r)[0]}: ${columns.map(q => `${q.heading} ${cellOf(r, q).sign}`).join(', ')}`));
      const q = use.open && columns.find(c => same(c.name, use.q));
      if (q) out.push(`Opened answer: ${q.heading} (${q.instructions})`);
    } else if (sortOf() !== 'group') out.push(use.sort === 'unsure' ? 'Listed with the answers the AI was least sure of first.' : 'Listed in the order they were read.');
    const opened = listed.find(x => x.r.recordId === use.open)?.r;
    if (opened) out.push('Opened result: ' + describe(opened));
    const waits = run.records.filter(needsYou).length, asked = opened && !isTrial(run) ? itemOf(opened) : null;
    if (waits) out.push(`${waits} results need the user (could not be judged, or wait for a decision).`);
    if (asked) out.push(desk().isOpen(asked.status) ? `The opened result waits for the user's decision, which only the user can confirm, on this screen or in Reviews.${draftOf(asked).choice ? ` Chosen but not confirmed: route "${draftOf(asked).choice}".` : ''}`
      : `The opened result was decided: ${asked.status}${asked.finalRoute ? `, route "${asked.finalRoute}"` : ''}.`);
    const wrong = run.records.filter(r => use.verdicts.get(r.recordId)?.to).slice(-3);
    for (const r of wrong) out.push(`The user says this one is wrong and should be route "${use.verdicts.get(r.recordId).to.split('|')[1]}": ` + (r === opened ? r.source : describe(r)));
    const right = run.records.filter(r => use.verdicts.get(r.recordId)?.ok);
    if (right.length) out.push('The user says these are right: ' + right.slice(0, 20).map(r => `${r.source}${use.verdicts.get(r.recordId).caseId ? ` (added to the tests of ${use.verdicts.get(r.recordId).key} as ${use.verdicts.get(r.recordId).caseId})` : ''}`).join(', ') + (right.length > 20 ? ` and ${right.length - 20} more` : ''));
    return out.join('\n');
  }

  /* ---------- Accepting a change the AI proposes: one plain list, then saved ---------- */
  /* One condition as a sentence, taken from the descriptions the profile gives. */
  function conditionText(c, profile) {
    if (c.input) {
      const label = lead(schemaAt(profile?.inputSchema, c.input)?.description) || c.input;
      return c.stringValue != null && !same(c.operator, 'neq') ? fact(label, c.stringValue) : `${label} ${formatOperatorSymbol(c.operator || 'gte')} ${c.stringValue ?? c.value ?? 0}`;
    }
    const q = profile?.questions?.find(x => same(x.name, c.question));
    if (conditionMetric(c)) return t('use.unsure');
    if (q?.kind === 'boolean' && !['lt', 'lte'].includes(String(c.operator).toLowerCase()) && (c.useProfileThreshold || c.useProfileWarnThreshold))
      return c.useProfileThreshold ? q.whenTrue || q.instructions : t('use.maybe', { text: q.whenTrue || q.instructions });
    if (c.stringValue && same(c.operator || 'eq', 'eq')) return answerText(q, { kind: q?.kind || '', value: c.stringValue, level: c.stringValue, reason: c.stringValue });
    return describeCondition(c, profile?.threshold ?? 0.75, (profile?.threshold ?? 0.75) - (profile?.warnBand ?? 0));
  }

  function changeRows(kind, before, after) {
    const rows = new Map();
    let tests = 0;
    const empty = v => v == null || v === '' || v === false || (Array.isArray(v) && !v.length) || (typeof v === 'object' && !Object.keys(v).length);
    for (const c of chatChanges(before, after)) {
      if (c.path[0] === 'testSuite') { tests++; continue; }
      if ((c.a === undefined && empty(c.b)) || (c.b === undefined && empty(c.a))) continue; // Defaults the editor fills in.
      const at = c.path.indexOf('condition');
      const owner = c.path.slice(0, at < 0 ? 3 : at).reduce((v, k) => v?.[k], before);
      let title = kind === 'profile' ? c.title.split(' › ').slice(1).join(' › ') : c.title;
      if (c.path[1] === 'routes' && owner?.label) title = [owner.label, ...title.split(' › ').slice(2)].join(' › ');
      if (c.path.length > 2 && c.path.at(-1) === 'description') title = title.split(' › ').slice(0, -1).concat(t('use.reviewDesc')).join(' › ');
      if (at < 0) { rows.set(title, { ...c, title }); continue; }
      const read = root => c.path.slice(0, at + 1).reduce((v, k) => v?.[k], root);
      const texts = root => { const out = []; forEachLeafCondition(read(root), leaf => out.push(conditionText(leaf, root.profile))); return [...new Set(out)]; };
      const [was, is] = [texts(before), texts(after)];
      const gone = was.filter(x => !is.includes(x)), added = is.filter(x => !was.includes(x));
      title = t('use.reviewCondition', { name: owner?.label || owner?.id || c.title.split(' › ')[1] || '' });
      const whole = root => { const p = root.profile || {}, v = read(root); return v ? describeCondition(v, p.threshold ?? 0.75, (p.threshold ?? 0.75) - (p.warnBand ?? 0)) : undefined; };
      rows.set(title, gone.length || added.length ? { title, gone, added } : { title, a: whole(before), b: whole(after) }); // Only AND / OR changed.
    }
    return { rows: [...rows.values()], tests };
  }

  function reviewHtml(p, kind, before, after) {
    const { rows, tests } = changeRows(kind, before, after);
    const value = v => typeof v === 'string' ? v : typeof v === 'boolean' ? plainValue(v) : v?.label || v?.description || JSON.stringify(v, null, 2);
    const cell = (label, v, cls) => `<div class="${cls}"><small>${esc(label)}</small><p>${esc(value(v))}</p></div>`;
    const old = kind === 'pipeline' ? looseSteps(before).map(s => s.id) : [];
    const loose = kind === 'pipeline' ? looseSteps(after).filter(s => !old.includes(s.id)) : [];
    return (p.text ? `<p>${esc(p.text)}</p>` : '')
      + (loose.length ? `<p class="use-warn">${esc(t('use.reviewLoose', { steps: loose.map(s => s.name).join(', ') }))}</p>` : '')
      + `<ul class="use-changes">${rows.map(c => {
        const long = typeof c.a === 'string' && typeof c.b === 'string' && (c.a.includes('\n') || c.b.includes('\n'));
        return `<li><b>${esc(c.title)}</b>${c.gone ? c.gone.map(x => cell(t('use.reviewRemoved'), x, 'is-old')).join('') + c.added.map(x => cell(t('use.reviewAdded'), x, 'is-new')).join('')
          : long ? `<div class="json-diff">${buildLineDiff(c.a, c.b)}</div>`
          : c.a === undefined ? cell(t('use.reviewAdded'), c.b, 'is-new') : c.b === undefined ? cell(t('use.reviewRemoved'), c.a, 'is-old')
          : cell(t('use.reviewNow'), c.a, 'is-old') + cell(t('use.reviewNew'), c.b, 'is-new')}</li>`;
      }).join('')}</ul>`
      + (tests ? `<p class="muted">${esc(t('use.reviewTests', { n: tests }))}</p>` : '')
      + `<details><summary>${esc(t('chat.fullDiff'))}</summary><div class="json-diff">${buildLineDiff(JSON.stringify(before, null, 2), JSON.stringify(after, null, 2))}</div></details>
      <p class="muted">${esc(t('use.reviewFoot'))}</p>`;
  }

  async function reviewHere(p, kind) {
    const pipeline = kind === 'pipeline';
    const read = async () => {
      if (pipeline) return window.chatPipelineBridge.getContext().pipeline;
      const doc = await api(`/api/profiles/${encodeKeyPath(p.profileKey)}`);
      return { profile: doc.profile, testSuite: doc.testSuite ?? null };
    };
    const before = await read();
    const after = pipeline ? p.pipeline : { profile: p.profile, testSuite: p.testSuite ?? before.testSuite };
    if (JSON.stringify(before) === JSON.stringify(after)) return showToast(t('chat.proposalNoChange'));
    const key = ps().currentKey;
    openConfirmModal(t('use.reviewTitle'), '', async () => {
      if (!isUse() || ps().currentKey !== key || (pipeline && K().isDirty()) || JSON.stringify(await read()) !== JSON.stringify(before)) return showToast(t('use.reviewStale'), true);
      if (pipeline) {
        if (!(await applyAndSave(cloneJson(after)))) return;
        use.issues = [];
      } else {
        const res = await api(`/api/profiles/${encodeKeyPath(p.profileKey)}`, { method: 'PUT', body: JSON.stringify(after) });
        state.tree = res.tree;
        if (state.selectedKey === p.profileKey) await selectProfile(p.profileKey, { force: true, keepView: true });
        await K().reloadProfiles([p.profileKey]);
        showToast(t('use.reviewSaved'));
      }
      chat.appliedProposals.add(p.toolId);
      use.error = '';
      renderChatMessages();
      await countFiles();
      render();
      window.renderChatContext?.();
    }, { html: reviewHtml(p, kind, before, after), wide: true, okLabel: t('use.reviewSave'), okVariant: 'primary' });
    // Focusing the button scrolls a long list to its end.
    setTimeout(() => { document.querySelector('#confirmModal .modal-body').scrollTop = 0; }, 40);
  }

  /** True when the proposal is about the pipeline in use: it is then reviewed and saved here instead of in the editor. */
  function takeProposal(p) {
    if (!isMine(p)) return false;
    reviewHere(p, proposalKindOf(p)).catch(e => showToast(e.message, true));
    return true;
  }

  function isMine(p) {
    if (!isUse()) return false;
    const kind = proposalKindOf(p);
    return kind === 'pipeline' ? p.pipelineKey === ps().currentKey && !K().isDirty()
      : kind === 'profile' && profileKeys().includes(p.profileKey) && !(state.dirty && state.selectedKey === p.profileKey);
  }

  /** The chat card of such a proposal: what changes, without keys and counts. */
  function proposalCard(p) {
    if (!isMine(p)) return '';
    const done = chat.appliedProposals.has(p.toolId);
    return `<div class="chat-proposal${done ? ' is-applied' : ''}"><div class="chat-proposal-body"><div class="chat-proposal-summary">${esc(p.text || p.pipelineKey || p.profileKey)}</div></div>
      <div class="chat-proposal-actions">${done ? `<div class="chat-proposal-done">${esc(t('use.reviewSaved'))}</div>`
        : `<button class="chat-proposal-accept" type="button" onclick="reviewChatProposal('${jsAttr(esc(p.toolId))}')">${esc(t('use.reviewOpen'))}</button>`}</div></div>`;
  }

  /* ---------- Events ---------- */
  async function openPath(path) {
    try { await api('/api/local/open-path', { method: 'POST', body: JSON.stringify({ path }) }); }
    catch (e) { showToast(e.message, true); }
  }

  async function saveFolder(path) {
    path = path.trim().replace(/^"|"$/g, '');
    use.editing = null;
    if (path && path !== ps().pipeline.input.folderPath) {
      const next = window.chatPipelineBridge.getContext().pipeline;
      next.input.folderPath = path;
      await applyAndSave(next);
      Object.assign(use, { count: null, counted: false });
      await countFiles();
    }
    render();
  }

  box.addEventListener('click', async e => {
    const b = e.target.closest('[data-use]');
    if (!b || b.disabled) return;
    if (e.detail > 1 && b.closest('.rev-desk')) return; // The second press of a double click would decide the next one.
    const id = b.dataset.id;
    b.closest('.use-more')?.removeAttribute('open');
    switch (b.dataset.use) {
      case 'run': return void run(false);
      case 'recheck-all': return void recheckAll();
      case 'accept-rules': return void acceptRules();
      case 'offer-yes': return void turnOnNewOnly();
      case 'offer-no': markOffered(); return render();
      case 'spot-start': return spotStart();
      case 'spot-next': return spotNext();
      case 'spot-close': Object.assign(use, { spot: false, picking: '' }); return render();
      case 'try': return void run(true);
      case 'stop': (use.abort || ps().abortController)?.abort(); return render();
      case 'recheck': return void recheck();
      case 'last': return void window.loadSavedPipelineRun(b.dataset.run, true);
      case 'open-source': return void openPath(source().path);
      case 'open-file': return void openPath(b.dataset.path);
      case 'change-source':
        use.editing = ps().pipeline.input.folderPath || '';
        render();
        return document.getElementById('useFolder').focus();
      case 'pick-folder': {
        const path = await desktopRequest('pickFolder', { initial: use.editing });
        if (path) await saveFolder(path);
        return;
      }
      case 'folder-save': return void saveFolder(use.editing);
      case 'folder-cancel': use.editing = null; return render();
      case 'drop-pick': return pickFiles();
      case 'drop-clear': use.drop = null; return render();
      case 'paste': return openPaste();
      case 'paste-add': return void addPaste();
      case 'paste-cancel': use.paste = null; return render();
      case 'engine': return void openProviderModal();
      case 'fix-input': choose('edit', false); return window.inputMatch.openFix();
      case 'fix': return void tell(t('use.fixText', { msg: use.issues?.length ? use.issues.join(' / ') : use.error }));
      case 'save': await window.saveCurrentPipeline(); renderChatMessages(); return render();
      case 'discard': K().discard(); renderChatMessages(); return render();
      case 'face': return void setFace(id);
      case 'filter': Object.assign(use, { filter: tableKind() && use.filter === id ? '' : id, limit: PAGE, spot: false }); return render();
      case 'settle': return void decide();
      case 'desk-keep': return void decide(true);
      case 'desk-change': return turnDesk({ changing: true, choice: null }, 'input[type=radio]:not(:disabled)');
      case 'desk-back': return turnDesk({ changing: false, choice: null }, '[data-use="desk-change"]');
      case 'desk-note': return turnDesk({ noting: true }, 'textarea');
      case 'cell': case 'row': {
        const [record, q] = b.dataset.use === 'row' ? [id, use.q] : [id.slice(0, id.lastIndexOf('|')), id.slice(id.lastIndexOf('|') + 1)];
        Object.assign(use, { open: record, q: q || columnsOf(currentRun())[0]?.name || '', picking: '', spot: false });
        return render();
      }
      case 'bad-prev': return stepBad(-1);
      case 'bad-next': return stepBad(1);
      case 'panel-close': {
        const back = `${use.open}|${use.q}`;
        use.open = '';
        render();
        return box.querySelector(`.ask-cell[data-id="${CSS.escape(back)}"]`)?.focus({ preventScroll: true });
      }
      case 'more': use.limit += PAGE; return render();
      case 'open': use.open = use.open === id && !use.split ? '' : id; use.picking = ''; use.spot = false; return render();
      case 'right': return void right(id);
      case 'undo': return void undo(id);
      case 'tests': return void showTests(id);
      case 'wrong': Object.assign(use, { picking: id, why: '' }); render(); return document.getElementById('useWhy')?.focus();
      case 'pick-cancel': use.picking = ''; return render();
      case 'to': return void correct(id, b.dataset.to);
      case 'prev': return walk(b, -1);
      case 'next': return walk(b, 1);
      case 'table': return showInEdit();
      case 'judgement': return showJudgement();
      case 'excel': return saveExcel();
      case 'approve': setMode('live', true); return window.openBulkApproveModal();
      case 'reviews': return void navigateTo('reviews');
      case 'ask': return askChat(t(`use.ask${b.dataset.n}Text`));
    }
  });
  function search(text) {
    if (text === use.query) return;
    Object.assign(use, { query: text, limit: PAGE });
    render();
  }
  // Drawing again would break off a word that is still being converted (IME).
  box.addEventListener('compositionstart', () => { composing = true; });
  box.addEventListener('compositionend', e => {
    composing = false;
    if (e.target.id === 'useSearch') search(e.target.value);
    if (late) { late = false; schedule(); }
  });
  box.addEventListener('change', e => {
    const draft = e.target.name === 'useRoute' || e.target.id === 'useAddTest' ? openDraft() : null;
    if (!draft) return;
    if (e.target.id === 'useAddTest') draft.addTest = e.target.checked; else draft.choice = e.target.value;
    render();
  });
  box.addEventListener('change', e => { if (e.target.id === 'useSort') { Object.assign(use, { sort: e.target.value, limit: PAGE }); render(); } });
  box.addEventListener('input', e => {
    if (e.target.id === 'useSearch' && !e.isComposing) search(e.target.value);
    if (e.target.id === 'useWhy') use.why = e.target.value;
    if (e.target.id === 'useComment') { const draft = openDraft(); if (draft) draft.comment = e.target.value; }
    if (e.target.id === 'useFolder') use.editing = e.target.value;
    if (e.target.id === 'usePaste') use.paste = e.target.value;
  });
  box.addEventListener('keydown', e => { if (e.repeat && e.key === 'Enter' && e.target.closest('.rev-desk [data-use]')) e.preventDefault(); }); // So would holding the key down.
  box.addEventListener('keydown', e => {
    if (e.target.matches('.ask-cell') && answerTable.move(e.target, e.key)) return void e.preventDefault();
    if (e.target.id !== 'useFolder' || isImeComposing(e)) return;
    if (e.key === 'Enter') saveFolder(use.editing);
    if (e.key === 'Escape') { use.editing = null; render(); }
  });
  // Files can be dropped anywhere on this side, and pasted without opening the box first.
  const area = document.getElementById('pipelineWorkspace');
  const dragged = e => isUse() && Array.from(e.dataTransfer?.types || []).includes('Files');
  let depth = 0;
  const mark = () => box.classList.toggle('is-dragover', depth > 0 && canDrop() && !running());
  area.addEventListener('dragenter', e => { if (dragged(e)) { e.preventDefault(); depth++; mark(); } });
  area.addEventListener('dragover', e => { if (dragged(e)) e.preventDefault(); });
  area.addEventListener('dragleave', e => { if (dragged(e)) { depth = Math.max(0, depth - 1); mark(); } });
  area.addEventListener('drop', e => {
    if (!dragged(e)) return;
    e.preventDefault();
    depth = 0;
    mark();
    addFiles([...e.dataTransfer.files]);
  });
  document.addEventListener('paste', e => {
    if (!isUse() || e.defaultPrevented || e.target.closest?.('input, textarea, [contenteditable], .chat-drawer') || document.querySelector('.modal-backdrop:not(.hidden)')) return;
    const files = [...(e.clipboardData?.files || [])], text = e.clipboardData?.getData('text/plain') || '';
    if (!files.length && !text.trim()) return;
    e.preventDefault();
    if (files.length) addFiles(files); else openPaste(text);
  });
  document.getElementById('pipeSides').addEventListener('click', e => {
    const b = e.target.closest('[data-pipe-side]');
    if (b) choose(b.dataset.pipeSide);
  });
  // One result opens beside the list or under its line, depending on the room: the chat and the sidebar change it too.
  new ResizeObserver(() => { if (isUse() && shown(currentRun()) && wide() !== use.split) schedule(); }).observe(area);
  // Files are usually added in Explorer: count again when the user comes back.
  window.addEventListener('focus', () => { if (isUse() && !running()) countFiles(true).then(schedule); });

  Object.assign(window, { isUseSide: isUse, isPipelineDrawn: () => !isUse() || use.key === ps().currentKey && !box.inert, showPipelineSide: show, handOverToPipeline: handOver, renderUse: schedule, useChatContext: context, takeProposalInUse: takeProposal, useProposalCard: proposalCard });
  if (state.view === 'pipeline') show();
})();
