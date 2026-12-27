/* Decision Studio — review inbox (Reviews screen) and version history dialog. */
(() => {
  const $ = id => document.getElementById(id);
  const when = iso => new Date(iso).toLocaleString(currentLang === 'ja' ? 'ja-JP' : 'en-US', { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' });
  const isOpen = s => s === 'pending' || s === 'processing' || s === 'failed';
  const keyPath = key => key.split('/').map(encodeURIComponent).join('/');
  const pretty = text => { try { return JSON.stringify(JSON.parse(text), null, 2); } catch { return text; } };
  const list = names => names.map(n => esc(n)).join(currentLang === 'ja' ? '、' : ', ');

  /* ---------- Inbox ---------- */
  const inbox = { entries: [], mode: 'live', closed: false, q: '', sel: null, shown: null, batch: null, choice: null, comment: '', addTest: false, busy: false, openLive: 0, openMock: 0, seq: 0 };
  const entryKey = e => e.runId + ':' + e.id;
  const selected = () => inbox.entries.find(e => entryKey(e) === inbox.sel) || null;
  const visible = () => {
    const q = inbox.q.trim().toLowerCase();
    return q ? inbox.entries.filter(e => [e.title, e.pipelineName, e.pipelineKey].some(v => String(v || '').toLowerCase().includes(q))) : inbox.entries;
  };

  function renderBadge() {
    const badge = $('reviewNavCount');
    if (!badge) return;
    badge.textContent = String(inbox.openLive);
    badge.classList.toggle('hidden', !inbox.openLive);
    window.homeReviewsChanged?.();
  }

  async function load() {
    const seq = ++inbox.seq;
    const query = new URLSearchParams();
    if (inbox.mode) query.set('mode', inbox.mode);
    if (inbox.closed) query.set('all', 'true');
    const res = await api('/api/reviews?' + query);
    if (seq !== inbox.seq) return false;
    Object.assign(inbox, { entries: res.entries, openLive: res.openLive, openMock: res.openMock });
    renderBadge();
    return true;
  }

  async function reload(autoSelect = true) {
    try {
      // A newer load owns the selection; going on from here would pick from the old list.
      if (!await load()) return;
      if (selected()) return void await openEntry(inbox.sel, false);
      const first = autoSelect && (visible().find(e => e.status === 'pending') || visible()[0]);
      if (first) await openEntry(entryKey(first));
      else { inbox.sel = null; inbox.shown = null; inbox.batch = null; render(); }
    } catch (e) { showToast(e.message, true); }
  }

  async function openEntry(key, reset = true) {
    const entry = inbox.entries.find(e => entryKey(e) === key);
    if (!entry) return;
    if (reset && inbox.sel !== key) Object.assign(inbox, { choice: null, comment: '', addTest: false });
    inbox.sel = key;
    // Never leave another item's buttons on screen while this one loads: they would act on the new selection.
    if (inbox.shown !== key) { inbox.batch = null; inbox.shown = key; render(); }
    try {
      const batch = await api('/api/reviews/' + encodeURIComponent(entry.runId));
      if (inbox.sel !== key) return;
      inbox.batch = batch;
      const item = batch.items.find(i => i.id === entry.id);
      // A failed decision can only continue with the same route.
      if (item?.status === 'failed') inbox.choice = item.finalRoute;
    } catch (e) {
      if (inbox.sel !== key) return;
      inbox.batch = null;
      showToast(e.message, true);
    }
    render();
  }

  function render() {
    if (state.view !== 'reviews') return;
    renderList();
    renderDetail();
    window.renderChatContext?.();
  }

  function statusChip(status, kind) {
    const tone = { pending: 'warn', processing: 'info', resolved: 'success', failed: 'danger' }[status] || 'muted';
    const label = status === 'pending' && kind === 'approval' ? 'awaiting' : status;
    return '<span class="kit-chip" data-tone="' + tone + '">' + esc(t('rev.st.' + label)) + '</span>';
  }

  function renderList() {
    const host = $('reviewList');
    document.querySelectorAll('[data-review-mode]').forEach(b => {
      const on = b.dataset.reviewMode === inbox.mode;
      b.classList.toggle('active', on);
      b.setAttribute('aria-pressed', String(on));
    });
    const rows = visible();
    if (!rows.length) {
      const other = inbox.q ? null : inbox.mode === 'live' && inbox.openMock ? { mode: 'mock', n: inbox.openMock, title: 'rev.emptyMock', button: 'rev.showMock' }
        : inbox.mode === 'mock' && inbox.openLive ? { mode: 'live', n: inbox.openLive, title: 'rev.emptyLive', button: 'rev.showLive' } : null;
      host.innerHTML = '<div class="rev-empty"><strong>' + esc(other ? t(other.title, { n: other.n }) : t('rev.empty')) + '</strong><p>' + esc(t('rev.emptyHint')) + '</p>'
        + (other ? '<button type="button" class="btn btn-default btn-sm" data-show-mode="' + other.mode + '">' + esc(t(other.button, { n: other.n })) + '</button>' : '') + '</div>';
      return;
    }
    host.innerHTML = rows.map(e => {
      const key = entryKey(e);
      const act = { connector: 'pipe.actConnector', script: 'pipe.actScript', agent: 'pipe.actAgent', llm: 'pipe.actLlm', profile: 'pipe.actProfile' }[e.actionType];
      const sub = e.kind === 'approval' ? (act ? t(act) : e.actionType) + ' · ' + t('rev.records', { n: e.recordCount })
        : e.aiRouteLabel + (e.probability != null ? ' · ' + Math.round(e.probability * 100) + '%' : '');
      return '<button type="button" class="rev-row' + (key === inbox.sel ? ' active' : '') + '" data-key="' + esc(key) + '"' + (key === inbox.sel ? ' aria-current="true"' : '') + '>'
        + '<span class="rev-row-top"><span class="rev-kind">' + esc(t('rev.kind.' + e.kind)) + '</span>'
        + (e.mode === 'live' ? '' : '<span class="badge">Mock</span>') + (e.status === 'pending' ? '' : statusChip(e.status)) + '<time>' + esc(when(e.timestamp)) + '</time></span>'
        + '<span class="rev-row-title">' + esc(e.title) + '</span><span class="rev-row-sub">' + esc(sub) + ' · ' + esc(e.pipelineName || e.pipelineKey) + '</span></button>';
    }).join('');
  }

  const section = (title, body) => '<section class="rev-sec"><h3>' + esc(title) + '</h3>' + body + '</section>';

  function answerText(a) {
    if (a.kind === 'boolean') return a.probability == null ? '-' : Math.round(a.probability * 100) + '%';
    if (a.kind === 'score') return [a.level, a.score == null ? '' : '(' + Number(a.score).toFixed(2) + ')'].filter(Boolean).join(' ');
    return a.value ?? '-';
  }

  function resultsHtml(results) {
    if (!results?.length) return '';
    return section(t('rev.results'), '<ul class="rev-results">' + results.map(r => {
      const note = r.errorMessage || window.postPreviewText(r);
      return '<li><span class="badge badge-' + (r.status === 'ok' ? 'pass' : r.status === 'error' ? 'fail' : 'warn') + '">' + esc(r.status === 'pending_approval' ? t('pipe.pendingApproval') : r.status) + '</span> '
        + esc(r.description || r.actionId) + (note ? '<div class="muted small">' + esc(note) + '</div>' : '') + '</li>';
    }).join('') + '</ul>');
  }

  function renderDetail() {
    const host = $('reviewDetail');
    const entry = selected();
    if (!entry || !inbox.batch) { host.innerHTML = '<div class="rev-empty"><p>' + esc(t('rev.pick')) + '</p></div>'; return; }
    const head = title => '<header class="rev-head"><div><h2>' + esc(title) + '</h2><p class="muted small">' + esc(inbox.batch.pipelineName || inbox.batch.pipelineKey) + ' · ' + esc(when(inbox.batch.timestamp)) + '</p></div>'
      + '<div class="rev-head-actions">' + statusChip(entry.status, entry.kind) + '<button type="button" class="btn btn-ghost btn-sm" data-act="pipeline">' + esc(t('rev.openPipeline')) + '</button></div></header>'
      + (inbox.batch.mode === 'live' ? '' : '<p class="rev-note">' + esc(t('rev.mockNote')) + '</p>');
    const approval = inbox.batch.approvals.find(a => a.id === entry.id);
    const item = inbox.batch.items.find(i => i.id === entry.id);
    host.innerHTML = approval ? approvalHtml(approval, head) : item ? itemHtml(item, head) : '';
  }

  const commentHtml = (value, prefix = 'review') => '<label class="rev-comment"><span>' + esc(t('rev.comment')) + '</span><textarea id="' + prefix + 'Comment" class="input" rows="2">' + esc(value) + '</textarea></label>';
  const errorHtml = msg => msg ? '<p class="rev-note is-error" role="alert">' + esc(msg) + '</p>' : '';
  const processingHtml = () => '<div class="rev-foot"><button type="button" class="btn btn-default" data-act="reset">' + esc(t('rev.reset')) + '</button><span class="muted small">' + esc(t('rev.resetHint')) + '</span></div>';

  function canBeTest(item, rec) { return !item.parentActionId && !rec.truncated && !!findProfileInTree(state.tree, item.profileKey); }

  function itemHtml(item, head) {
    const rec = inbox.batch.records[item.recordIndex];
    const exec = item.parentActionId ? [...(rec.chainedResults || [])].reverse().find(c => c.actionId === item.parentActionId)?.execution : rec.execution;
    const route = id => item.routes.find(r => r.id === id);
    const ai = route(item.aiRoute);
    let html = head(rec.source) + errorHtml(item.errorMessage)
      + '<p class="rev-ai"><span>' + esc(t('rev.aiSaid')) + '</span> <span class="badge badge-' + esc(ai?.color || 'info') + '">' + esc(item.aiRouteLabel) + '</span> <span class="muted small">' + esc(item.profileName) + '</span>'
      + (item.profileHash ? ' <button type="button" class="link-btn" data-act="version">' + esc(t('rev.version')) + ' ' + esc(item.profileHash.slice(0, 7)) + '</button>' : '') + '</p>'
      + (ai?.description ? '<p class="rev-desc">' + esc(ai.description) + '</p>' : '')
      + section(t('rev.input'), '<pre class="code-pre rev-input">' + esc(pretty(rec.contextText)) + '</pre>')
      + section(t('rev.answers'), '<dl class="rev-answers">' + (exec?.answers || []).map(a => '<div><dt>' + esc(a.name) + '</dt><dd>' + esc(answerText(a)) + '</dd></div>').join('') + '</dl>');
    if (item.status === 'processing') return html + processingHtml();
    return html + (isOpen(item.status) ? decideHtml(item, rec, inbox, { busy: inbox.busy }) : decidedHtml(item));
  }

  /** What a person decided, and what ran because of it. */
  function decidedHtml(item) {
    const final = item.routes.find(r => r.id === item.finalRoute);
    return (final ? section(t('rev.decided'), '<p><span class="badge badge-' + esc(final.color) + '">' + esc(final.label) + '</span> ' + esc(item.comment || '') + '</p>') : '') + resultsHtml(item.actionResults);
  }

  /** The person's choice for an open item: draft is { choice, comment, addTest }. The Use side (use.js) shows the same with its own ids and data attribute. */
  function decideHtml(item, rec, draft, { prefix = 'review', attr = 'data-act', busy = false } = {}) {
    const options = [item.routes.find(r => r.id === item.aiRoute), ...item.routes.filter(r => r.id !== item.aiRoute)].filter(Boolean);
    const locked = item.status === 'failed' && !!item.finalRoute && item.finalRoute !== item.aiRoute;
    let html = resultsHtml(item.actionResults) + '<fieldset class="rev-choices"><legend>' + esc(t('rev.choose')) + '</legend>' + options.map(r => {
      const keep = r.id === item.aiRoute;
      const now = r.actions.filter(a => !a.needsApproval).map(a => a.description || a.id);
      const waits = r.actions.filter(a => a.needsApproval).map(a => a.description || a.id);
      const hint = keep ? esc(t('rev.keepHint')) : !r.actions.length ? esc(t('rev.noActions'))
        : [now.length ? esc(t('rev.runsNow', { list: '\x00' })).replace('\x00', () => list(now)) : '', waits.length ? esc(t('rev.waits', { list: '\x00' })).replace('\x00', () => list(waits)) : ''].filter(Boolean).join('<br>');
      return '<label class="rev-choice" data-tone="' + esc(r.color) + '"><input type="radio" name="' + prefix + 'Route" value="' + esc(r.id) + '"' + (draft.choice === r.id ? ' checked' : '') + (busy || locked && r.id !== item.finalRoute ? ' disabled' : '') + '>'
        + '<span><strong>' + esc(t(keep ? 'rev.keep' : 'rev.change', { route: r.label })) + '</strong><span class="muted small">' + hint + '</span></span></label>';
    }).join('') + '</fieldset>' + commentHtml(draft.comment, prefix);
    const testable = canBeTest(item, rec);
    html += '<label class="rev-test"' + (testable ? '' : ' title="' + esc(t('rev.addTestNo')) + '"') + '><input type="checkbox" id="' + prefix + 'AddTest"' + (testable ? '' : ' disabled') + (draft.addTest && testable ? ' checked' : '') + '> ' + esc(t('rev.addTest')) + '</label>';
    return html + '<div class="rev-foot"><button type="button" class="btn btn-primary" ' + attr + '="settle"' + (draft.choice && !busy ? '' : ' disabled') + '>' + esc(t(item.status === 'failed' ? 'rev.retry' : 'rev.settle')) + '</button></div>';
  }

  /** Saves the choice, tells what came of it, and returns the batch as it is now. addCase(key, record, route, name) keeps the decision as a test. */
  async function settle(runId, item, draft, addCase) {
    const batch = await api('/api/reviews/resolve', { method: 'POST', body: JSON.stringify({ runId, comment: draft.comment, itemId: item.id, route: draft.choice }) });
    const done = batch.items.find(i => i.id === item.id);
    const queued = done.actionResults.filter(r => r.status === 'pending_approval').length;
    const failed = done.status === 'failed' ? done.errorMessage || t('rev.st.failed') : null;
    // Only a finished decision becomes a case, so retrying a failed step cannot add it twice.
    const addTest = draft.addTest && !failed;
    if (addTest) await addCase(item.profileKey, batch.records[item.recordIndex], done.finalRoute, item.profileName);
    if (failed) showToast(t('rev.doneFailed', { msg: failed }), true);
    else if (queued || !addTest) showToast(queued ? t('rev.doneQueued', { n: queued }) : t('rev.done'));
    return { batch, failed };
  }

  function approvalHtml(a, head) {
    const sources = a.recordIndexes.map(i => inbox.batch.records[i]?.source || '-');
    let html = head(a.description || a.actionId) + errorHtml(a.errorMessage)
      + section(t('rev.targets') + ' · ' + t('rev.records', { n: sources.length }), '<ul class="rev-targets">' + sources.slice(0, 20).map(s => '<li>' + esc(s) + '</li>').join('')
        + (sources.length > 20 ? '<li class="muted">' + esc(t('rev.more', { n: sources.length - 20 })) + '</li>' : '') + '</ul>')
      + section(t('rev.script'), '<pre class="code-pre rev-input">' + esc(a.scriptPreview || '') + '</pre>') + resultsHtml(a.actionResults);
    if (a.status === 'processing') return html + processingHtml();
    if (!isOpen(a.status)) return html + (a.comment ? section(t('rev.decided'), '<p>' + esc(a.comment) + '</p>') : '');
    const off = inbox.busy ? ' disabled' : '';
    return html + commentHtml(inbox.comment) + '<div class="rev-foot"><button type="button" class="btn btn-primary" data-act="approve"' + off + '>' + esc(t(a.status === 'failed' ? 'rev.retry' : 'rev.approve')) + '</button>'
      + '<button type="button" class="btn btn-default" data-act="reject"' + off + '>' + esc(t('rev.reject')) + '</button></div>';
  }

  async function act(kind) {
    const entry = selected();
    if (!entry || !inbox.batch || inbox.busy) return;
    if (kind === 'pipeline') return void navigateTo('pipeline', inbox.batch.pipelineKey, 'edit');
    const item = inbox.batch.items.find(i => i.id === entry.id);
    if (kind === 'version') return openVersions('profile', item.profileKey, item.profileHash);
    const approval = inbox.batch.approvals.find(a => a.id === entry.id);
    const post = (path, body) => api('/api/reviews/' + path, { method: 'POST', body: JSON.stringify({ runId: entry.runId, comment: inbox.comment, ...body }) });
    const order = visible().map(entryKey);
    inbox.busy = true;
    renderDetail();
    try {
      let failed = null;
      if (kind === 'reset') await post('reset', { id: entry.id });
      else if (kind === 'settle') {
        ({ failed } = await settle(entry.runId, item, inbox, (key, rec, expectedRoute, name) => window.kitAddCases(key, [{ rec, expectedRoute }], name)));
      } else {
        const batch = await post('approve', { approvalId: entry.id, approve: kind === 'approve', scriptPreview: approval.scriptPreview });
        const done = batch.approvals.find(a => a.id === entry.id);
        failed = done.status === 'failed' ? done.errorMessage : null;
        showToast(failed || (done.status === 'rejected' && done.errorMessage) || t(kind === 'approve' ? 'rev.approved' : 'rev.rejected'), !!failed);
      }
      inbox.busy = false;
      await load();
      if (failed || kind === 'reset') return void await openEntry(inbox.sel, false);
      // Go on with the next one that waits, below the one just settled first.
      const at = order.indexOf(inbox.sel);
      const waiting = new Set(visible().filter(e => e.status === 'pending' && entryKey(e) !== inbox.sel).map(entryKey));
      const next = [...order.slice(at + 1), ...order.slice(0, at), ...waiting].find(k => waiting.has(k));
      if (next) { await openEntry(next); $('reviewDetail').scrollTop = 0; $('reviewDetail').focus({ preventScroll: true }); }
      else { inbox.sel = null; inbox.shown = null; inbox.batch = null; render(); }
    } catch (e) {
      inbox.busy = false;
      showToast(e.status === 409 ? t('rev.conflict') : e.message, true);
      // Picking another item here would put its approve button where the next click lands.
      await reload(false);
    }
  }

  // For the Use side, where the same items are decided beside the results.
  window.reviewDesk = { isOpen, decideHtml, decidedHtml, settle };
  window.openReviewsView = () => { render(); reload(); };
  window.reviewChatContext = () => {
    if (state.view !== 'reviews') return null;
    const e = selected();
    return 'filter=' + (inbox.mode || 'live+mock') + '; open live=' + inbox.openLive + ', mock=' + inbox.openMock
      + (e ? '; selected ' + e.kind + ' runId=' + e.runId + '; id=' + e.id + '; pipeline=' + e.pipelineKey + '; status=' + e.status + '; title=' + e.title : '; nothing selected');
  };

  /* ---------- Version history ---------- */
  const ver = { kind: 'profile', key: '', versions: [], hash: null, def: null, current: null, seq: 0 };
  const verOpen = () => !$('versionsModal').classList.contains('hidden');

  function editorDefinition(kind, key) {
    if (kind === 'profile') return state.doc && state.selectedKey === key ? state.doc.profile : null;
    return window.currentPipelineKey?.() === key ? window.chatPipelineBridge?.getContext?.()?.pipeline || null : null;
  }

  // Same key order on both sides and no empty members (the editor fills in blanks), so the diff shows real changes only.
  function align(value, ref) {
    if (Array.isArray(value)) return value.map((v, i) => align(v, Array.isArray(ref) ? ref[i] : undefined));
    if (!value || typeof value !== 'object') return value;
    const r = ref && typeof ref === 'object' && !Array.isArray(ref) ? ref : {};
    const keys = [...Object.keys(r).filter(k => k in value), ...Object.keys(value).filter(k => !(k in r))];
    return Object.fromEntries(keys.filter(k => value[k] !== null && value[k] !== undefined && value[k] !== '' && !(Array.isArray(value[k]) && !value[k].length)).map(k => [k, align(value[k], r[k])]));
  }

  async function openVersions(kind, key, hash = null) {
    if (!key) { showToast(t('ver.needSaved'), true); return; }
    const seq = ++ver.seq;
    try {
      const path = '/api/versions/' + kind + '/' + keyPath(key);
      const [res, doc] = await Promise.all([api(path), editorDefinition(kind, key) || api('/api/' + kind + 's/' + keyPath(key)).then(d => d[kind]).catch(() => null)]);
      if (seq !== ver.seq) return;
      Object.assign(ver, { kind, key, versions: res.versions, current: doc, hash: null, def: null });
      $('versionsModal').classList.remove('hidden');
      renderVersions();
      const first = hash || ver.versions[1]?.hash || ver.versions[0]?.hash;
      if (first) await pickVersion(first);
    } catch (e) { showToast(e.message, true); }
  }

  async function pickVersion(hash) {
    ver.hash = hash;
    ver.def = null;
    try { ver.def = (await api('/api/versions/' + ver.kind + '/' + keyPath(ver.key) + '?hash=' + encodeURIComponent(hash))).definition; }
    catch { ver.def = false; }
    if (ver.hash === hash) renderVersions();
  }

  function renderVersions() {
    $('versionsKey').textContent = ver.key;
    const onDisk = ver.versions.findIndex(v => v.source !== 'draft');
    $('versionsList').innerHTML = ver.versions.length ? ver.versions.map((v, i) =>
      '<button type="button" class="rev-row' + (v.hash === ver.hash ? ' active' : '') + '" data-hash="' + esc(v.hash) + '"><span class="rev-row-top"><span class="rev-kind">' + esc(t('ver.src.' + v.source)) + '</span>'
      + (i === onDisk ? '<span class="badge badge-pass">' + esc(t('ver.current')) + '</span>' : '') + '<code>' + esc(v.hash.slice(0, 7)) + '</code></span><span class="rev-row-title">' + esc(when(v.savedAt)) + '</span><span class="rev-row-sub">' + esc(v.name) + '</span></button>').join('')
      : '<div class="rev-empty"><p>' + esc(t('ver.empty')) + '</p></div>';
    const host = $('versionsDetail');
    const restore = $('versionsRestore');
    restore.disabled = true;
    if (ver.def === false) { host.innerHTML = '<p class="rev-note is-error">' + esc(t('ver.missing')) + '</p>'; return; }
    if (!ver.def) { host.innerHTML = ''; return; }
    const shape = d => (ver.kind === 'pipeline' && window.chatPipelineBridge ? window.chatPipelineBridge.normalize(ver.key, d) : d);
    const base = shape(ver.def);
    const before = JSON.stringify(align(base, null), null, 2);
    const after = ver.current ? JSON.stringify(align(shape(ver.current), base), null, 2) : '';
    const same = before === after;
    restore.disabled = same;
    host.innerHTML = same ? '<p class="rev-note">' + esc(t('ver.same')) + '</p>'
      : '<h4>' + esc(t('ver.diff')) + '</h4><div class="json-diff">' + buildLineDiff(before, after) + '</div>';
    window.renderChatContext?.();
  }

  async function restoreVersion() {
    const { kind, key, def, current } = ver;
    if (!def) return;
    closeModal('versionsModal');
    if (state.view !== kind || !editorDefinition(kind, key)) {
      if (await navigateTo(kind, key) === false || !editorDefinition(kind, key)) return;
    }
    const definition = cloneJson(def);
    if (current?.id) definition.id = current.id; // the definition may have been renamed since
    const toolId = 'version:' + ver.hash;
    if (kind === 'profile') applyChatProposal({ toolId, profileKey: key, profile: definition }, state.doc.testSuite, false);
    else applyPipelineProposal({ toolId, pipelineKey: key, pipeline: definition }, false);
  }

  window.openVersions = openVersions;
  window.openCurrentVersions = kind => openVersions(kind, kind === 'profile' ? state.selectedKey : window.currentPipelineKey?.());
  window.versionChatContext = () => verOpen() ? 'kind=' + ver.kind + '; key=' + ver.key + (ver.hash ? '; selected hash=' + ver.hash : '') : null;

  /* ---------- Wiring ---------- */
  // The button goes away with the empty state, so hand the focus to what replaced it.
  async function showMode(mode) {
    inbox.mode = mode;
    await reload();
    const list = $('reviewList');
    if (document.activeElement !== document.body && !list.contains(document.activeElement)) return;
    const row = list.querySelector('.rev-row.active') || list.querySelector('.rev-row');
    if (!row) list.tabIndex = -1;
    (row || list).focus();
  }

  $('reviewList').addEventListener('click', e => {
    const show = e.target.closest('[data-show-mode]');
    if (show) return void showMode(show.dataset.showMode);
    const row = e.target.closest('[data-key]');
    if (row) openEntry(row.dataset.key);
  });
  $('reviewDetail').addEventListener('click', e => { const b = e.target.closest('[data-act]'); if (b && !b.disabled) act(b.dataset.act); });
  $('reviewDetail').addEventListener('input', e => { if (e.target.id === 'reviewComment') inbox.comment = e.target.value; });
  $('reviewDetail').addEventListener('change', e => {
    if (e.target.name === 'reviewRoute') {
      inbox.choice = e.target.value;
      $('reviewDetail').querySelector('[data-act="settle"]').disabled = false;
    }
    if (e.target.id === 'reviewAddTest') inbox.addTest = e.target.checked;
  });
  document.querySelectorAll('[data-review-mode]').forEach(b => b.addEventListener('click', () => { inbox.mode = b.dataset.reviewMode; reload(); }));
  $('reviewClosed').addEventListener('change', e => { inbox.closed = e.target.checked; reload(); });
  $('reviewSearch').addEventListener('input', e => { inbox.q = e.target.value; renderList(); });
  $('reviewReload').addEventListener('click', () => reload());
  $('versionsList').addEventListener('click', e => { const row = e.target.closest('[data-hash]'); if (row) pickVersion(row.dataset.hash); });
  $('versionsRestore').addEventListener('click', restoreVersion);

  const setLanguageBase = window.setLanguage;
  window.setLanguage = (...args) => { const r = setLanguageBase(...args); render(); if (verOpen()) renderVersions(); return r; };

  // Scheduled runs add items while nobody clicks anything. Only the count changes under the reader; the list waits for Reload.
  const poll = () => { if (!document.hidden) api('/api/reviews?mode=none').then(r => { Object.assign(inbox, { openLive: r.openLive, openMock: r.openMock }); renderBadge(); }).catch(() => {}); };
  window.refreshReviewBadge = poll;
  poll();
  setInterval(poll, 30000);
  document.addEventListener('visibilitychange', poll);
  if (state.view === 'reviews') window.openReviewsView();
})();
