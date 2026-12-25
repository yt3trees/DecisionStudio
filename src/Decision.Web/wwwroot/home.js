/* Decision Studio — Home: start from a goal in plain words, answer the AI's questions, then save and try a few records.
   What is on screen comes from the open chat: the plan in its latest question (ask_user_choice) and the newest proposals.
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
      + (body && changeable ? `<button type="button" class="home-link" data-home="change" data-step="${esc(title)}" aria-label="${esc(title)}: ${esc(t('home.change'))}">${esc(t('home.change'))}</button>` : '') + '</div></li>';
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
        ? `<button type="button" class="btn btn-primary" data-home="save-live">${esc(t('home.saveTry', { n: TRIAL }))}</button><button type="button" class="btn btn-default" data-home="save-mock">${esc(t('home.saveMock'))}</button>`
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
    if (home.error) html += `<section class="home-card is-error" role="alert"><p>${esc(home.error)}</p><div class="home-actions"><button type="button" class="btn btn-default" data-home="fix">${esc(t('home.trialFix'))}</button></div></section>`;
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
    if (savedKey('pipeline', s)) return `<div class="home-actions">${pending ? '' : `<button type="button" class="btn btn-default" data-home="again">${esc(t('home.again', { n: TRIAL }))}</button>`}<button type="button" class="home-link" data-home="open">${esc(t('home.openAll'))}</button></div>`;
    return savedKey('profile', s) ? `<div class="home-actions"><button type="button" class="btn btn-primary" data-home="open">${esc(t('home.openProfile'))}</button></div>` : '';
  }

  function render() {
    if (state.view !== 'home') return;
    const s = session(), active = isActive(s);
    $('homeStart').classList.toggle('hidden', active);
    const box = $('homeBuild');
    box.classList.toggle('hidden', !active);
    $('homeAttachments').innerHTML = active ? '' : chat.attachments.map((a, i) => attachmentChip(a, i)).join('');
    if (!active) { home.html = ''; box.innerHTML = ''; renderRecent(); return; }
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

  async function loadRecent() {
    try {
      const [runs] = await Promise.all([api('/api/pipeline-runs?limit=50'), window.ensurePipelineList?.()]);
      const seen = new Set();
      home.recent = (runs || []).filter(r => window.chatPipelineBridge?.exists?.(r.pipelineKey) && !seen.has(r.pipelineKey) && seen.add(r.pipelineKey));
    } catch { home.recent = []; }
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

  function renderRecent() {
    if (!home.recent) return;
    const kept = pins().filter(k => window.chatPipelineBridge?.exists?.(k));
    const rows = [...kept.map(k => rowHtml(k, home.recent.find(r => r.pipelineKey === k), true)),
      ...home.recent.filter(r => !kept.includes(r.pipelineKey)).slice(0, 3).map(r => rowHtml(r.pipelineKey, r, false))];
    const waiting = Number($('reviewNavCount')?.textContent) || 0;
    $('homeRecent').classList.toggle('hidden', !rows.length && !waiting);
    $('homeRecentHint').classList.toggle('hidden', !rows.length);
    $('homeRecentList').innerHTML = (waiting ? `<button type="button" data-home="reviews"><b>${esc(t('home.waiting', { n: waiting }))}</b></button>` : '')
      + rows.join('');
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

  /* ---------- Which AI builds with you: the chat's own choice, shown where the goal is written ---------- */
  function drawAi() {
    const b = currentBackend(), menu = $('homeAiMenu');
    $('homeAi').classList.toggle('hidden', !b);
    if (!b) return;
    const models = chat.models[b.id] || [], now = selectedModel(), effort = chatEl('chatEffort');
    const name = id => id === '' ? t('chat.modelDefault') : id === 'auto' ? t('chat.modelAuto') : models.find(m => m.id === id)?.name || id;
    const ids = [...chatEl('chatModel').options].map(o => o.value).filter(v => v !== '__custom__');
    const custom = chatEl('chatModel').value === '__custom__';
    $('homeAiLabel').innerHTML = `${esc(b.name)}<b>${esc(now === 'auto' ? t('home.aiAuto') : name(now))}</b>${effort.value ? `<span>${esc(effort.value)}</span>` : ''}`;
    menu.innerHTML = `<div class="mode-switch" role="group" aria-label="${esc(t('chat.backend'))}">${chat.backends.map(x => `<button type="button" class="mode-btn${x === b ? ' active' : ''}" data-ai="${esc(x.id)}" aria-pressed="${x === b}" ${x.available ? '' : `disabled title="${esc(x.detail || '')}"`}>${esc(x.name)}</button>`).join('')}</div>
      <div class="home-ai-models" role="group" aria-label="${esc(t('chat.model'))}">${ids.map((id, i) => `<button type="button" class="split-item" data-model="${esc(id)}" aria-pressed="${!custom && id === now}"><span>${esc(name(id))}</span>${!custom && id === now ? '<i aria-hidden="true">✓</i>' : i < 9 ? `<kbd aria-hidden="true">${i + 1}</kbd>` : ''}</button>`).join('')}</div>
      ${effort.options.length > 1 ? `<label class="home-ai-row"><span>${esc(t('chat.effort'))}</span><select id="homeEffort">${effort.innerHTML}</select></label>` : ''}
      ${b.allowCustomModel ? `<label class="home-ai-row"><span>${esc(t('home.aiOther'))}</span><input id="homeModel" class="input input-sm" spellcheck="false" placeholder="${esc(t('chat.modelCustomPlaceholder'))}" value="${custom ? esc(now) : ''}"></label>` : ''}
      <p>${esc(t('home.aiHint'))}</p>`;
    if ($('homeEffort')) $('homeEffort').value = effort.value;
  }
  let aiTimer = 0;
  // Later, not now: a menu redrawn during its own click counts as a click outside and closes.
  window.syncHomeAi = () => { clearTimeout(aiTimer); aiTimer = setTimeout(() => {
    const had = $('homeAiMenu').contains(document.activeElement) ? document.activeElement : null;
    const back = had?.dataset.ai ? `[data-ai="${CSS.escape(had.dataset.ai)}"]` : had?.id ? '#' + had.id : '';
    drawAi();
    if (back) $('homeAiMenu').querySelector(back)?.focus();
  }, 0); };
  function pickModel(id, own = false) {
    if (own) chatEl('chatModelCustom').value = id;
    chatEl('chatModel').value = own ? '__custom__' : id;
    onChatModelChange();
  }
  $('homeAi').addEventListener('toggle', () => { if ($('homeAi').open) $('homeAiMenu').querySelector('.split-item[aria-pressed="true"]')?.focus(); });
  $('homeAiMenu').addEventListener('click', e => {
    const b = e.target.closest('button');
    if (b?.dataset.ai) { chatEl('chatBackend').value = b.dataset.ai; onChatBackendChange(); $('homeError').textContent = ''; }
    else if (b) { pickModel(b.dataset.model); $('homeAi').querySelector('summary').focus(); }
  });
  $('homeAiMenu').addEventListener('change', e => {
    if (e.target.id === 'homeEffort') { chatEl('chatEffort').value = e.target.value; onChatEffortChange(); }
    if (e.target.id === 'homeModel') { const v = e.target.value.trim(); pickModel(v || chatEl('chatModel').options[0].value, !!v); }
  });
  $('homeAiMenu').addEventListener('keydown', e => {
    if (e.target.matches('input, select') || e.ctrlKey || e.metaKey || e.altKey) return;
    const items = [...$('homeAiMenu').querySelectorAll('.split-item')], at = items.indexOf(document.activeElement);
    if (/^[1-9]$/.test(e.key)) items[e.key - 1]?.click();
    else if (e.key === 'ArrowDown') items[Math.min(at + 1, items.length - 1)]?.focus();
    else if (e.key === 'ArrowUp') items[Math.max(at - 1, 0)]?.focus();
    else return;
    e.preventDefault();
  });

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
  /* The AI writes samples/... relative to the work folder; the server would resolve it against its own start folder. */
  function withAbsoluteInput(pipeline) {
    const root = String(state.meta?.profilesDir || '').replace(/[\\/]+[^\\/]+[\\/]*$/, '');
    const full = p => !p || !root || isAbsolute(p) ? p : root + '\\' + p.replace(/^\.[\\/]/, '').replace(/\//g, '\\');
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
    if (known === undefined) return;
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
  document.addEventListener('click', e => {
    const b = e.target.closest?.('#homeWorkspace [data-home]');
    if (!b || b.disabled) return;
    const i = Number(b.dataset.i);
    switch (b.dataset.home) {
      case 'start': start($('homeAsk').value.trim()); break;
      case 'example': start(t(`home.ex${b.dataset.n}.prompt`)); break;
      case 'attach': $('homeFile').click(); break;
      case 'pin': togglePin(b.dataset.key); break;
      case 'sample': navigateTo('pipeline', b.dataset.key, 'use'); break;
      case 'ai-check': b.disabled = true; checkAi(true).finally(() => { b.disabled = false; }); break;
      case 'recent': navigateTo('pipeline', b.dataset.key); break;
      case 'reviews': navigateTo('reviews'); break;
      case 'chat': toggleChat(true); render(); break;
      case 'new': if (chat.running) { showToast(t('chat.busy'), true); break; } newChat(); render(); loadRecent(); $('homeAsk').focus(); break;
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
    if (e.key === 'Enter' && (e.ctrlKey || e.metaKey) && !e.isComposing) { e.preventDefault(); start(e.target.value.trim()); }
  });
  $('homeFile').addEventListener('change', async e => { const files = [...e.target.files]; e.target.value = ''; await addChatFiles(files); });

  /* Files: on a pipeline they are checked there once, on the goal box they are attached. Elsewhere a drop does nothing,
     as the browser would otherwise leave the app and open the file. */
  const area = $('homeWorkspace');
  let over = null;
  const mark = el => { if (el !== over) { over?.classList.remove('is-dragover'); el?.classList.add('is-dragover'); over = el; } };
  const place = e => e.target.closest?.('.home-row, .home-ask') || null;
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
    else if (at) addChatFiles(files);
  });

  window.openHomeView = () => { home.html = ''; render(); loadRecent().then(render); checkAi(); }; // The list tells what is on disk.
  window.renderHome = render;
  window.homeSessionChanged = resetSession;
  window.homeReviewsChanged = () => { if (state.view === 'home') loadRecent(); };
  if (state.view === 'home') window.openHomeView();
})();
