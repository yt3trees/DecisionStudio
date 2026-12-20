// Keep the live editor untouched while reviewing a proposal. Paths always point into the current draft.
function chatChanges(before, after) {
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
        if (common.some((k, i) => order[i] !== k)) changes.push({ path, title: title + " › " + t("chat.reorder"), a: common, b: order });
        for (const [k, i] of old) visit(a[i], next.get(k), [...path, i], title + ' › ' + k);
        for (const [k, x] of next) if (!old.has(k)) visit(undefined, x, path, title + ' › ' + k);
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

function chatChangeTarget(kind, path) {
  const [root, key, index, field] = path;
  if (kind === 'tryInput') return chatEl(root === 'contextText' ? 'playContextText' : 'playContextKind');
  if (kind === 'pipeline') {
    const modal = getTopOpenModal();
    if (modal?.hasAttribute('data-chat-modal')) {
      const focus = window.chatPipelineBridge?.getContext()?.selection;
      const prop = path.map(k => typeof k === 'number' ? '[' + k + ']' : '.' + k).join('').slice(1);
      if (focus === 'editor: ' + prop) return chatEl('pipeCodeEditorTextarea');
      return root === 'schedule' && modal.id === 'pipelineScheduleModal' ? modal.querySelector('.modal-dialog') : null;
    }
    if (root === 'name') return chatEl('pipelineNameInput');
    if (root === 'description') return chatEl('pipelineDescInput');
    if (root === 'schedule') return chatEl('pipelineScheduleBtn');
    const node = k => document.querySelector('#pipeCanvas [data-node="' + CSS.escape(k) + '"]');
    const ids = [];
    if (root === 'branches' && Number.isInteger(key)) ids.push('b' + key);
    path.forEach((v, i) => { if (v === 'postActions' && Number.isInteger(path[i+1])) ids.push(path[i+1]); });
    while (ids.length) {
      const item = node((String(ids.at(-1)).startsWith('b') ? 'branch:' : 'action:') + ids.join('.'));
      if (item) return item;
      ids.pop();
    }
    if (root === 'postActions' || (root === 'stepNotes' && key === 'post')) return chatEl('pipeCanvasScroll');
    const step = root === 'stepNotes' ? key : root;
    return node('step:' + (['input','preprocess'].includes(step) ? step : 'decision')) || chatEl('pipeCanvasScroll');
  }
  if (root === 'testSuite') {
    return document.querySelector('#testCasesTbody [data-chat-case="' + (Number.isInteger(index) ? index : -1) + '"]')
      || chatEl('testCasesTbody').closest('table');
  }
  if (key === 'questions' || key === 'routes') {
    const card = chatEl((key === 'questions' ? 'q' : 'r') + '-card-' + index);
    if (!card) return chatEl(key + 'EditorList').closest('.panel-card');
    return [...card.querySelectorAll('[oninput],[onchange]')].find(el =>
      [el.getAttribute('oninput'), el.getAttribute('onchange')].some(s => s?.includes("'" + field + "'"))) || card;
  }
  if (key === 'escalation') return chatEl('escalationCard');
  if (['inputSchema','contextKind','onErrorAction'].includes(key)) return chatEl('inputContractCard');
  return key && chatEl('edit' + key[0]?.toUpperCase() + key.slice(1));
}

// New definitions have no live controls yet. Render a read-only outline without replacing the open draft.
function newChatOutline(p, items, selectItem) {
  const preview = document.createElement('section');
  preview.id = 'chatNewOutline';
  const title = document.createElement('h2');
  title.textContent = (p.pipeline ? t('chat.proposalNewPipeline') : t('chat.proposalNew')) + ' · ' + (p.pipelineKey || p.profileKey);
  preview.append(title);
  const targets = items.map((item, i) => {
    const btn = document.createElement('button');
    btn.type = 'button';
    const name = document.createElement('strong');
    name.textContent = item.title;
    const summary = document.createElement('span');
    const value = item.b;
    summary.textContent = value?.instructions || value?.label || value?.name || value?.contextText ||
      (typeof value === 'object' && value ? Object.keys(value).join(' · ') : String(value ?? '—'));
    btn.append(name, summary);
    btn.onclick = () => selectItem(i);
    preview.append(btn);
    return btn;
  });
  document.querySelector('main.workspace').prepend(preview);
  return targets;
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

function closeChatReview() {
  document.querySelectorAll('.chat-change-target').forEach(el => el.classList.remove('chat-change-target'));
  chatEl('chatReview')?.remove();
  chatEl('chatNewOutline')?.remove();
}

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
  const items = chatChanges(before, after);
  if (!items.length) { showToast(t('chat.proposalNoChange')); return; }
  const panel = document.createElement('section');
  panel.id = 'chatReview';
  panel.innerHTML = '<header><button type="button" class="btn btn-default btn-sm" data-close></button><b></b></header>'
    + '<div class="chat-change-nav"><button type="button" class="btn btn-default" data-prev>↑</button><select class="input"></select><button type="button" class="btn btn-default" data-next>↓</button></div>'
    + '<div class="chat-change-body" aria-live="polite"></div><small></small>'
    + '<footer><button type="button" class="btn btn-default" data-full></button><button type="button" class="chat-proposal-accept" data-apply></button></footer>';
  chatEl('chatMain').prepend(panel);
  const get = sel => panel.querySelector(sel);
  const select = get('select');
  const label = c => (c.a === undefined ? t('chat.addChange') + ' · ' : c.b === undefined ? t('chat.removeChange') + ' · ' : '') + c.title;
  items.forEach((c, i) => select.add(new Option((i + 1) + '. ' + label(c), i)));
  select.setAttribute('aria-label', t('chat.changeList'));
  get('small').textContent = t(kind === 'pipeline' ? 'chat.proposalPipelineIntro' : kind === 'tryInput' ? 'chat.proposalTryIntro' : 'chat.proposalIntro');
  get('[data-close]').textContent = t('chat.backToChat');
  get('[data-close]').onclick = closeChatReview;
  get('[data-full]').textContent = t('chat.fullDiff');
  get('[data-apply]').textContent = t('chat.applyAll', { n: items.length });
  function check() {
    if (isCurrent()) return true;
    closeChatReview();
    showToast(t('chat.reviewStale'), true);
    return false;
  }
  get('[data-full]').onclick = () => { if (check()) fullDiff(); };
  get('[data-apply]').onclick = () => { if (check()) { closeChatReview(); apply(); } };
  const targets = isNew ? newChatOutline(p, items, show) : null;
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
    if (!isNew && kind === 'profile') switchMode(c.path[0] === 'testSuite' ? 'tests' : 'editor');
    if (kind === 'tryInput') switchMode('try');
    const target = targets?.[select.selectedIndex] || chatChangeTarget(kind, c.path);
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
