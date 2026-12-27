// Keep the live editor untouched while reviewing a proposal. Paths always point into the current draft.
function chatChanges(before, after, isNew = false) {
  const changes = [];
  const labels = new Map(Object.entries({
    profile: 'chat.toolsCat.profile', questions: 'chat.questions', routes: 'chat.routes', testSuite: 'tabs.tests',
    name: 'field.name', description: 'field.desc', threshold: 'field.threshold', warnBand: 'field.warnBand',
    primaryQuestion: 'flow.primaryQuestion', instructions: 'q.instructions', label: 'routes.label', note: 'memo.label',
    input: 'pipe.cvInput', preprocess: 'pipe.cvPre', postActions: 'chat.postActions', branches: 'chat.branches', script: 'chat.script'
  }));
  function visit(a, b, path, title) {
    if (a === b) return;
    if (Array.isArray(a) && Array.isArray(b)) {
      const id = path.at(-1) === 'questions' ? 'name' : 'id';
      const keyed = list => list.every(x => typeof x?.[id] === 'string' && x[id])
        && new Set(list.map(x => x[id])).size === list.length;
      if (keyed(a) && keyed(b)) {
        const old = new Map(a.map((x, i) => [x[id], i]));
        const next = new Map(b.map(x => [x[id], x]));
        const common = a.map(x => x[id]).filter(k => next.has(k));
        const order = b.map(x => x[id]).filter(k => old.has(k));
        if (common.some((k, i) => order[i] !== k)) changes.push({ path, title: title + " › " + t("chat.reorder"), a: common, b: order, orderBy: id });
        for (const [k, i] of old) visit(a[i], next.get(k), [...path, i], title + ' › ' + k);
        b.forEach((x, i) => {
          if (old.has(x[id])) return;
          const following = b.slice(i + 1).find(item => old.has(item[id]));
          changes.push({ path: isNew ? [...path, i] : path, title: title + ' › ' + x[id],
            b: x, insert: { path, index: following ? old.get(following[id]) : a.length } });
        });
      } else {
        for (let i = 0; i < Math.max(a.length, b.length); i++)
          visit(a[i], b[i], [...path, i], title + ' [' + (i + 1) + ']');
      }
    } else if (a && b && typeof a === 'object' && typeof b === 'object' && !Array.isArray(a) && !Array.isArray(b)) {
      for (const k of new Set([...Object.keys(a), ...Object.keys(b)])) {
        const name = labels.has(k) ? t(labels.get(k)) : k;
        visit(Object.hasOwn(a, k) ? a[k] : undefined, Object.hasOwn(b, k) ? b[k] : undefined, [...path, k], title ? title + ' › ' + name : name);
      }
    } else changes.push({ path, title, a, b });
  }
  visit(before, after, [], '');
  return changes;
}

// Apply one change against the exact snapshot used by the review. Recompute paths after each adoption.
function chatDraftWithChange(before, change) {
  const draft = cloneJson(before);
  const at = path => path.reduce((value, key) => {
    if (!Object.hasOwn(value, key)) throw new Error(t('chat.reviewStale'));
    return value[key];
  }, draft);
  const { path, b, insert, orderBy } = change;
  if (insert) {
    at(insert.path).splice(insert.index, 0, cloneJson(b));
  } else if (orderBy) {
    // Move only shared items. Preserve current values and items whose removal has not been accepted.
    const list = at(path);
    const byId = new Map(list.map(item => [item[orderBy], item]));
    const shared = new Set(b);
    let next = 0;
    list.forEach((item, i) => {
      if (shared.has(item[orderBy])) list[i] = byId.get(b[next++]);
    });
  } else {
    const parent = at(path.slice(0, -1));
    const key = path.at(-1);
    if (Array.isArray(parent)) {
      if (b === undefined) parent.splice(key, 1);
      else parent[Math.min(key, parent.length)] = cloneJson(b);
    } else if (b === undefined) delete parent[key];
    else Object.defineProperty(parent, key, { value: cloneJson(b), enumerable: true, configurable: true, writable: true });
  }
  return draft;
}

function chatChangeTarget(kind, path, preview) {
  const find = id => preview ? preview.querySelector('[data-preview-id="' + CSS.escape(id) + '"]') : chatEl(id);

  const [root, key, index, field] = path;
  if (kind === 'tryInput') return find(root === 'contextText' ? 'playContextText' : 'playContextKind');
  if (kind === 'pipeline') {
    const modal = preview ? null : getTopOpenModal();
    if (modal?.hasAttribute('data-chat-modal')) {
      const focus = window.chatPipelineBridge?.getContext()?.selection;
      const prop = path.map(k => typeof k === 'number' ? '[' + k + ']' : '.' + k).join('').slice(1);
      if (focus === 'editor: ' + prop) return find('pipeCodeEditorTextarea');
      if (root === 'schedule' && modal.id === 'pipelineScheduleModal') return modal.querySelector('.modal-dialog');
      if (root === 'env' && modal.id === 'pipelineEnvModal') return modal.querySelector('.modal-dialog');
      return null;
    }
    if (!preview && ['id', 'name', 'description', 'env', 'schedule'].includes(root)) {
      const details = chatEl('pipelineMetaMenu');
      const more = document.querySelector('#pipelineWorkspace .pipe-more');
      if (more && !more.open) { more.open = true; more.dataset.chatOpened = 'true'; }
      if (['id', 'name', 'description'].includes(root) && !details.open) { details.open = true; details.dataset.chatOpened = 'true'; }
    }
    if (root === 'id') return find('pipelineKeyInput');
    if (root === 'name') return find('pipelineNameInput');
    if (root === 'description') return find('pipelineDescInput');
    if (root === 'env') return find('pipelineEnvBtn');
    if (root === 'schedule') return find('pipelineScheduleMenuBtn');
    const node = k => find('pipeCanvas')?.querySelector('[data-node="' + CSS.escape(k) + '"]');
    const ids = [];
    if (root === 'branches' && Number.isInteger(key)) ids.push('b' + key);
    path.forEach((v, i) => { if (v === 'postActions' && Number.isInteger(path[i+1])) ids.push(path[i+1]); });
    while (ids.length) {
      const item = node((String(ids.at(-1)).startsWith('b') ? 'branch:' : 'action:') + ids.join('.'));
      if (item) return item;
      ids.pop();
    }
    if (root === 'postActions' || (root === 'stepNotes' && key === 'post')) return find('pipeCanvasScroll');
    const step = root === 'stepNotes' ? key : root;
    return node('step:' + (['input','preprocess'].includes(step) ? step : 'decision')) || find('pipeCanvasScroll');
  }
  if (root === 'testSuite') {
    return find('testCasesTbody').querySelector('[data-chat-case="' + (Number.isInteger(index) ? index : -1) + '"]')
      || find('testCasesTbody').closest('table');
  }
  if (key === 'questions' || key === 'routes') {
    const card = find((key === 'questions' ? 'q' : 'r') + '-card-' + index);
    if (!card) return find(key + 'EditorList').closest('.panel-card');
    return [...card.querySelectorAll('[oninput],[onchange]')].find(el =>
      [el.getAttribute('oninput'), el.getAttribute('onchange')].some(s => s?.includes("'" + field + "'"))) || card;
  }
  if (key === 'escalation') return find('escalationCard');
  if (['inputSchema','contextKind','onErrorAction'].includes(key)) {
    const card = find('inputContractCard');
    const row = key === 'inputSchema' && window.schemaTable.rowFor(card, path.slice(2));
    if (row) return row;
    const field = { inputSchema: '#inputSchemaText, [data-preview-id="inputSchemaText"], .schema-table-wrap', contextKind: 'select[onchange*="setProfileContextKind"]',
      onErrorAction: 'select[onchange*="setProfileOnErrorAction"]' }[key];
    return card.querySelector(field) || card;
  }
  return key && find('edit' + key[0]?.toUpperCase() + key.slice(1));
}

// Render the actual editor templates synchronously against a copy. Restore the live elements
// (including listeners, unparsed text and selection) before returning to the browser event loop.
function newChatPreview(p, after) {
  const preview = document.createElement('section');
  preview.id = 'chatNewPreview';
  const title = document.createElement('h2');
  title.textContent = (p.pipeline ? t('chat.proposalNewPipeline') : t('chat.proposalNew')) + ' · ' + (p.pipelineKey || p.profileKey);
  preview.append(title);
  if (p.pipeline) {
    const meta = document.createElement('div');
    meta.className = 'panel-card form-grid-2';
    for (const [id, value] of [['pipelineNameInput', after.name], ['pipelineKeyInput', p.pipelineKey], ['pipelineDescInput', after.description]]) {
      const label = chatEl(id).closest('label').cloneNode(true);
      label.querySelector('input').value = value || '';
      meta.append(label);
    }
    const schedule = chatEl('pipelineScheduleBtn').cloneNode(true);
    schedule.classList.remove('hidden'); // the header pill hides while off; the preview always shows it
    schedule.textContent = t('pipe.scheduleModalTitle') + ' · ' + (after.schedule?.enabled ? after.schedule.intervalMinutes + ' min' : 'OFF');
    meta.append(schedule);
    const scroll = document.createElement('div');
    scroll.id = 'pipeCanvasScroll';
    scroll.className = 'pipe-canvas-scroll';
    const canvas = document.createElement('div');
    canvas.id = 'pipeCanvas';
    canvas.className = 'pipe-canvas';
    scroll.append(canvas);
    preview.append(meta, scroll);
    window.chatPipelineBridge.previewCanvas(canvas, after);
  } else {
    const saved = { doc: state.doc, inputSchemaDraft: state.inputSchemaDraft, testFilter: state.testFilter,
      lastSuiteResult: state.lastSuiteResult, expandedTestRows: state.expandedTestRows };
    const tabs = ['tab-editor', 'tab-tests'].map(id => chatEl(id));
    const copies = tabs.map(tab => tab.cloneNode(true));
    try {
      Object.assign(state, { doc: { profileKey: p.profileKey, ...cloneJson(after) }, inputSchemaDraft: null,
        testFilter: 'all', lastSuiteResult: null, expandedTestRows: new Set() });
      tabs.forEach((tab, i) => tab.replaceWith(copies[i]));
      populateEditorForm();
      if (!after.profile.routes?.length) { renderEscalationEditor(); renderInputContractEditor(); }
      renderTestCasesTable();
      chatEl('testsProfileKey').textContent = p.profileKey + '.tests.json';
      chatEl('editorUnsavedBanner').classList.add('hidden');
    } finally {
      Object.assign(state, saved);
      copies.forEach((copy, i) => copy.replaceWith(tabs[i]));
    }
    preview.append(...copies);
  }
  for (const el of preview.querySelectorAll('[id]')) {
    el.dataset.previewId = el.id;
    el.removeAttribute('id');
  }
  for (const el of preview.children) el.inert = true;
  document.querySelector('main.workspace').prepend(preview);
  return preview;
}

function chatReviewValue(value, target) {
  if (!value || typeof value !== 'object') {
    const text = document.createElement('pre');
    text.textContent = typeof value === 'string' && value ? value : JSON.stringify(value);
    target.append(text);
    return;
  }
  const list = document.createElement('dl');
  for (const [k, v] of Object.entries(value)) {
    const key = document.createElement('dt');
    key.textContent = Array.isArray(value) ? '#' + (Number(k) + 1) : k;
    const details = document.createElement('dd');
    chatReviewValue(v, details);
    list.append(key, details);
  }
  if (!list.childElementCount) list.textContent = Array.isArray(value) ? '[]' : '{}';
  target.append(list);
}

function closeReviewDetails() {
  const details = chatEl('pipelineMetaMenu');
  if (details?.dataset.chatOpened) { details.open = false; delete details.dataset.chatOpened; }
  const more = document.querySelector('#pipelineWorkspace .pipe-more');
  if (more?.dataset.chatOpened) { more.open = false; delete more.dataset.chatOpened; }
}

function closeChatReview() {
  closeReviewDetails();
  document.querySelectorAll('.chat-change-target').forEach(el => el.classList.remove('chat-change-target'));
  chatEl('chatReview')?.remove();
  chatEl('chatNewPreview')?.remove();
}

// The pipeline form fills in defaults. Compare only the adopted draft while the editor still matches it.
const partialPipelineReviews = new WeakMap();

function showChatReview(p, before, after, isCurrent, apply, fullDiff) {
  closeChatReview();
  const kind = proposalKindOf(p);
  const isNew = before === null;
  if (isNew) {
    before = kind === 'profile' ? { profile: { questions: [], routes: [] }, testSuite: { cases: [] } }
      : { branches: [], postActions: [] };
    if (kind === 'pipeline') {
      for (const k of ['branches', 'postActions']) if (!after[k]) delete before[k];
    }
  }
  const partial = partialPipelineReviews.get(p);
  const resume = partial && !isNew && partial.snapshot === JSON.stringify(before);
  if (resume) before = partial.draft;
  const previewNew = isNew || (resume && partial.previewNew)
    || (kind === 'profile' && !findProfileInTree(state.tree, p.profileKey));
  const items = chatChanges(before, after, previewNew);
  if (!items.length) { showToast(t('chat.proposalNoChange')); return; }
  const panel = document.createElement('section');
  panel.id = 'chatReview';
  panel.innerHTML = '<header><button type="button" class="btn btn-default btn-sm" data-close></button><b></b></header>'
    + '<div class="chat-change-nav"><select class="input"></select><button type="button" class="btn btn-default" data-prev>↑</button><button type="button" class="btn btn-default" data-next>↓</button></div>'
    + '<div class="chat-change-body" aria-live="polite"></div><small></small>'
    + '<button type="button" class="btn btn-default btn-sm" data-full></button>'
    + '<footer><button type="button" class="chat-proposal-accept" data-one></button><button type="button" class="btn btn-default" data-apply></button></footer>';
  chatEl('chatMain').prepend(panel);
  const get = sel => panel.querySelector(sel);
  const select = get('select');
  const label = c => (c.a === undefined ? t('chat.addChange') + ' · ' : c.b === undefined ? t('chat.removeChange') + ' · ' : '') + c.title;
  items.forEach((c, i) => select.add(new Option((i + 1) + '. ' + label(c), i)));
  select.setAttribute('aria-label', t('chat.changeList'));
  get('small').textContent = t(kind === 'tryInput' ? 'chat.proposalTryIntro' : 'chat.partial');
  get('[data-close]').textContent = t('chat.backToChat');
  get('[data-close]').onclick = closeChatReview;
  get('[data-full]').textContent = t('chat.fullDiff');
  get('[data-one]').textContent = t('chat.applyOne');
  get('[data-one]').title = t('chat.partial');
  get('[data-apply]').textContent = t('chat.applyAll', { n: items.length });
  get('[data-apply]').hidden = items.length === 1;
  function check() {
    if (isCurrent()) return true;
    closeChatReview();
    showToast(t('chat.reviewStale'), true);
    return false;
  }
  get('[data-one]').onclick = async () => {
    if (!check()) return;
    if (items.length === 1) { closeChatReview(); apply(); return; }
    const index = select.selectedIndex;
    const draft = chatDraftWithChange(before, items[index]);
    closeChatReview();
    if (kind === 'profile') {
      if (isNew) {
        draft.profile.id ||= p.profileKey.split('/').pop();
        draft.testSuite.profileId ||= draft.profile.id;
      }
      applyChatProposal({ ...p, profile: draft.profile }, draft.testSuite, isNew, true);
    } else if (kind === 'pipeline') {
      if (isNew) draft.id ||= p.pipelineKey.split('/').pop();
      applyPipelineProposal({ ...p, pipeline: draft }, isNew, true);
      partialPipelineReviews.set(p, { draft, previewNew, snapshot: JSON.stringify(window.chatPipelineBridge.getContext().pipeline) });
    } else {
      applyTryInputProposal(p, draft.contextKind, draft.contextText, true);
    }
    await reviewChatProposal(p.toolId);
    const remaining = chatEl('chatReview')?.querySelector('select');
    if (remaining && index > 0) {
      remaining.selectedIndex = Math.min(index, remaining.options.length - 1);
      remaining.onchange();
    }
  };
  get('[data-full]').onclick = () => { if (check()) fullDiff(); };
  get('[data-apply]').onclick = () => { if (check()) { closeChatReview(); apply(); } };
  // Only offer the companion from the same answer. Each proposal still has its own review.
  const reply = chat.messages.find(m => m.segments?.some(s => s.proposal === p));
  const other = kind === 'profile' ? 'pipeline' : kind === 'pipeline' ? 'profile' : null;
  const companion = reply?.segments.find(s => s.proposal && proposalKindOf(s.proposal) === other &&
    !chat.appliedProposals.has(s.proposal.toolId))?.proposal;
  if (companion) {
    const next = document.createElement('button');
    next.type = 'button';
    next.className = 'btn btn-default';
    next.dataset.reviewCompanion = '';
    next.textContent = t(other === 'pipeline' ? 'chat.nextPipeline' : 'chat.nextProfile');
    next.title = companion.pipelineKey || companion.profileKey;
    next.onclick = async () => {
      if (!check()) return;
      closeChatReview();
      apply();
      await reviewChatProposal(companion.toolId);
    };
    panel.append(next);
  }
  let preview = null;
  if (previewNew) {
    try { preview = newChatPreview(p, after); }
    catch (err) { closeChatReview(); showToast(err.message, true); return fullDiff(); }
  }
  function show(i) {
    if (!check()) return;
    select.selectedIndex = (i + items.length) % items.length;
    const c = items[select.selectedIndex];
    get('b').textContent = (select.selectedIndex + 1) + ' / ' + items.length;
    const body = get('.chat-change-body');
    body.replaceChildren();
    const heading = document.createElement('strong');
    heading.textContent = label(c);
    body.append(heading);
    for (const [value, key] of [[c.a, 'before'], [c.b, 'after']]) {
      if (value === undefined) continue;
      const tag = document.createElement('div');
      tag.textContent = t('chat.' + key);
      const text = document.createElement('section');
      text.className = key;
      chatReviewValue(value, text);
      body.append(tag, text);
    }
    body.scrollTop = 0;
    document.querySelectorAll('.chat-change-target').forEach(el => el.classList.remove('chat-change-target'));
    closeReviewDetails();
    if (!preview && kind === 'profile') switchMode(c.path[0] === 'testSuite' ? 'tests' : 'editor');
    if (kind === 'tryInput') switchMode('try');
    if (preview && kind === 'profile') {
      const mode = c.path[0] === 'testSuite' ? 'tab-tests' : 'tab-editor';
      preview.querySelectorAll('.tab-panel').forEach(tab => tab.classList.toggle('active', tab.dataset.previewId === mode));
    }
    const target = chatChangeTarget(kind, c.path, preview);
    const stepCard = !preview && target?.closest('#tab-editor .editor-grid > .panel-card');
    if (stepCard) showProfileStep(Array.from(stepCard.parentElement.children).indexOf(stepCard) + 1);
    if (target?.getClientRects().length) {
      target.classList.add('chat-change-target');
      target.scrollIntoView({ block: 'center', inline: 'center' });
    } else body.append(t('chat.noTarget'));
  }
  select.onchange = () => show(select.selectedIndex);
  for (const [button, dir, key] of [['prev', -1, 'chat.prevChange'], ['next', 1, 'chat.nextChange']]) {
    const btn = get('[data-' + button + ']');
    btn.title = t(key);
    btn.setAttribute('aria-label', btn.title);
    btn.disabled = items.length < 2;
    btn.onclick = () => show(select.selectedIndex + dir);
  }
  show(0);
  select.focus();
}
