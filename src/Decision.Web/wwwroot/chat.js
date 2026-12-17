/* In-app AI chat: Claude Code (CLI) or GitHub Copilot (SDK) drafts decision profiles.
   The AI never saves. A proposal is shown as a diff and applied to the editor as unsaved changes;
   the user saves it with the normal Save button. Depends on globals from app.js and i18n.js. */
const chat = {
  open: false,
  chatId: null,
  running: null,          // AbortController of the running turn
  backends: [],
  models: {},             // backend id -> ChatModelInfo[]
  messages: [],           // rendered items: { role, text, tools, proposal, notice, error, meta }
  proposals: new Map(),   // toolId -> proposal event
  appliedProposals: new Set(),
  lastModel: null,
  turnCost: null,        // USD of the latest turn (Claude Code estimate); null when the backend reports none
  totalCost: 0,          // USD summed over every turn of this chat
  view: 'chat',           // chat | sessions | log
  logRaw: false
};

const CHAT_PREF = {
  get backend() { return localStorage.getItem('decision.chat.backend') || 'claude'; },
  set backend(v) { localStorage.setItem('decision.chat.backend', v); },
  model(b) { return localStorage.getItem(`decision.chat.model.${b}`) ?? ''; },
  setModel(b, v) { localStorage.setItem(`decision.chat.model.${b}`, v ?? ''); },
  effort(b) { return localStorage.getItem(`decision.chat.effort.${b}`) ?? ''; },
  setEffort(b, v) { localStorage.setItem(`decision.chat.effort.${b}`, v ?? ''); }
};

const chatEl = id => document.getElementById(id);

function toggleChat(force) {
  chat.open = typeof force === 'boolean' ? force : !chat.open;
  chatEl('chatDrawer').classList.toggle('hidden', !chat.open);
  chatEl('chatNavBtn')?.classList.toggle('active', chat.open);
  document.documentElement.classList.toggle('chat-open', chat.open);
  if (chat.open) {
    if (!chat.backends.length) loadChatBackends();
    renderChatContext();
    setTimeout(() => chatEl('chatInput').focus(), 30);
  }
}

/* ---------- Backends, models, effort ---------- */
async function loadChatBackends() {
  const select = chatEl('chatBackend');
  chatEl('chatStatus').textContent = t('chat.checking');
  try {
    chat.backends = await api('/api/chat/backends');
  } catch (e) {
    chat.backends = [];
    chatEl('chatStatus').textContent = t('chat.failed', { msg: e.message });
    return;
  }
  select.innerHTML = chat.backends.map(b => `<option value="${esc(b.id)}">${esc(b.name)}${b.available ? '' : ' ⚠'}</option>`).join('');
  const preferred = chat.backends.find(b => b.id === CHAT_PREF.backend) || chat.backends.find(b => b.available) || chat.backends[0];
  if (preferred) select.value = preferred.id;
  await onChatBackendChange(true);
}

function currentBackend() {
  return chat.backends.find(b => b.id === chatEl('chatBackend').value) || null;
}

async function onChatBackendChange(initial = false) {
  const b = currentBackend();
  if (!b) return;
  if (!initial) CHAT_PREF.backend = b.id;
  renderChatStatus();
  if (!chat.models[b.id]) {
    try {
      chat.models[b.id] = await api(`/api/chat/models?backend=${encodeURIComponent(b.id)}`);
    } catch (e) {
      chat.models[b.id] = [];
    }
  }
  renderModelOptions();
}

function renderModelOptions() {
  const b = currentBackend();
  if (!b) return;
  const models = chat.models[b.id] || [];
  const saved = CHAT_PREF.model(b.id);
  const select = chatEl('chatModel');
  const hasAuto = models.some(m => m.id === 'auto');
  const opts = [];
  if (!hasAuto) opts.push(`<option value="">${esc(t('chat.modelDefault'))}</option>`);
  for (const m of models) {
    const label = m.id === 'auto' ? t('chat.modelAuto') : (m.name && m.name !== m.id ? `${m.name} (${m.id})` : m.id);
    opts.push(`<option value="${esc(m.id)}">${esc(label)}</option>`);
  }
  if (b.allowCustomModel) opts.push(`<option value="__custom__">${esc(t('chat.modelCustom'))}</option>`);
  select.innerHTML = opts.join('');
  const known = saved === '' ? !hasAuto : models.some(m => m.id === saved);
  if (known) select.value = saved;
  else if (saved && b.allowCustomModel) { select.value = '__custom__'; chatEl('chatModelCustom').value = saved; }
  else select.value = hasAuto ? 'auto' : '';
  chatEl('chatModelCustom').classList.toggle('hidden', select.value !== '__custom__');
  renderEffortOptions();
}

function selectedModel() {
  const v = chatEl('chatModel').value;
  return v === '__custom__' ? chatEl('chatModelCustom').value.trim() : v;
}

function onChatModelChange() {
  const b = currentBackend();
  if (!b) return;
  const custom = chatEl('chatModel').value === '__custom__';
  chatEl('chatModelCustom').classList.toggle('hidden', !custom);
  if (custom) chatEl('chatModelCustom').focus();
  CHAT_PREF.setModel(b.id, selectedModel());
  renderEffortOptions();
}

function renderEffortOptions() {
  const b = currentBackend();
  if (!b) return;
  const models = chat.models[b.id] || [];
  const model = models.find(m => m.id === selectedModel());
  // Claude aliases and custom names accept every level; Copilot lists the levels each model supports.
  const efforts = model?.efforts?.length ? model.efforts
    : b.id === 'claude' ? ['low', 'medium', 'high', 'xhigh', 'max'] : [];
  const select = chatEl('chatEffort');
  select.innerHTML = [`<option value="">${esc(t('chat.effortDefault'))}${model?.defaultEffort ? ` (${esc(model.defaultEffort)})` : ''}</option>`,
    ...efforts.map(e => `<option value="${esc(e)}">${esc(e)}</option>`)].join('');
  const saved = CHAT_PREF.effort(b.id);
  select.value = efforts.includes(saved) ? saved : '';
  chatEl('chatEffortWrap').classList.toggle('hidden', !efforts.length);
}

function onChatEffortChange() {
  const b = currentBackend();
  if (b) CHAT_PREF.setEffort(b.id, chatEl('chatEffort').value);
}

function renderChatStatus() {
  const b = currentBackend();
  const el = chatEl('chatStatus');
  if (!b) { el.textContent = ''; return; }
  const parts = [];
  if (!b.available) parts.push(t('chat.unavailable', { detail: b.detail || '' }));
  if (chat.lastModel) parts.push(t('chat.usedModel', { model: chat.lastModel }));
  if (chat.totalCost > 0) {
    const total = chat.totalCost.toFixed(4);
    parts.push(chat.turnCost != null
      ? t('chat.cost', { turn: chat.turnCost.toFixed(4), total })
      : t('chat.costTotalOnly', { total }));
  }
  el.textContent = parts.join(' · ');
  el.title = chat.totalCost > 0 ? t('chat.costHint') : '';
  el.classList.toggle('is-error', !b.available);
}

/* ---------- Context chip ---------- */
function renderChatContext() {
  const el = chatEl('chatContext');
  if (!el) return;
  if (!state.selectedKey || !state.doc) el.textContent = t('chat.contextNone');
  else el.textContent = t(state.dirty ? 'chat.contextDirty' : 'chat.contextSaved', { key: state.selectedKey });
  el.classList.toggle('is-dirty', !!state.dirty);
}

/* ---------- Rendering ---------- */
function renderChatMarkdown(text) {
  // Escape first, then add a small subset: fenced code, inline code, bold, line breaks.
  const blocks = String(text ?? '').split(/```/);
  return blocks.map((part, i) => {
    if (i % 2 === 1) {
      const body = part.replace(/^[\w-]*\n/, '');
      return `<pre class="chat-code"><code>${esc(body)}</code></pre>`;
    }
    return esc(part)
      .replace(/`([^`\n]+)`/g, '<code>$1</code>')
      .replace(/\*\*([^*\n]+)\*\*/g, '<strong>$1</strong>')
      .replace(/\n/g, '<br>');
  }).join('');
}

function toolLabel(name) {
  const key = `chat.tool.${name}`;
  const label = t(key);
  return label === key ? name : label;
}

function renderChatMessages() {
  const box = chatEl('chatMessages');
  const empty = chatEl('chatEmpty');
  empty.classList.toggle('hidden', chat.messages.length > 0);
  box.innerHTML = chat.messages.map((m, idx) => {
    if (m.role === 'user') return `<div class="chat-msg chat-user">${renderChatMarkdown(m.text)}</div>`;
    if (m.role === 'notice') return `<div class="chat-notice">${esc(m.text)}</div>`;
    if (m.role === 'error') return `<div class="chat-notice is-error">${esc(m.text)}</div>`;
    const parts = [];
    for (const seg of m.segments) {
      if (seg.type === 'text' && seg.text.trim()) parts.push(`<div class="chat-text">${renderChatMarkdown(seg.text)}</div>`);
      if (seg.type === 'tool') {
        const st = seg.ok === undefined ? 'is-running' : seg.ok ? 'is-ok' : 'is-failed';
        const target = seg.target ? ` <span class="mono">${esc(seg.target)}</span>` : '';
        parts.push(`<div class="chat-tool ${st}" title="${esc(seg.error || '')}"><span class="chat-tool-dot"></span>${esc(toolLabel(seg.name))}${target}${seg.ok === false ? ` · ${esc(t('chat.toolFailed'))}` : ''}</div>`);
      }
      if (seg.type === 'proposal') parts.push(renderProposalCard(seg.proposal));
    }
    if (m.pending) parts.push('<div class="chat-typing"><span></span><span></span><span></span></div>');
    return `<div class="chat-msg chat-assistant" data-idx="${idx}">${parts.join('')}</div>`;
  }).join('');
  box.scrollTop = box.scrollHeight;
}

function renderProposalCard(p) {
  const applied = chat.appliedProposals.has(p.toolId);
  const exists = !!findProfileInTree(state.tree, p.profileKey);
  const q = p.profile?.questions?.length ?? 0;
  const r = p.profile?.routes?.length ?? 0;
  const c = p.testSuite?.cases?.length ?? 0;
  return `<div class="chat-proposal${applied ? ' is-applied' : ''}">
    <div class="chat-proposal-head"><span class="chat-proposal-tag">${esc(t('chat.proposal'))}</span>
      <span class="mono">${esc(p.profileKey)}</span>${exists ? '' : ` <span class="chat-proposal-new">${esc(t('chat.proposalNew'))}</span>`}</div>
    ${p.text ? `<div class="chat-proposal-summary">${esc(p.text)}</div>` : ''}
    <div class="chat-proposal-meta">questions ${q} · routes ${r} · tests ${c}</div>
    ${applied
      ? `<div class="chat-proposal-done">${esc(t('chat.proposalApplied'))}</div>`
      : `<button class="btn btn-primary btn-sm" type="button" onclick="reviewChatProposal('${esc(p.toolId)}')">${esc(t('chat.proposalReview'))}</button>`}
  </div>`;
}

function lastAssistant() {
  let m = chat.messages[chat.messages.length - 1];
  if (!m || m.role !== 'assistant') {
    m = { role: 'assistant', segments: [], pending: true };
    chat.messages.push(m);
  }
  return m;
}

function toolTarget(name, input) {
  if (!input || typeof input !== 'object') return '';
  return input.profileKey || input.profileId || input.folder || input.template || '';
}

/* ---------- Sending ---------- */
function editorContext() {
  if (!state.doc) return null;
  return {
    selectedKey: state.selectedKey,
    dirty: !!state.dirty,
    profile: state.dirty ? state.doc.profile : undefined,
    testSuite: state.dirty ? state.doc.testSuite : undefined
  };
}

async function sendChatMessage(textOverride) {
  if (chat.running) { showToast(t('chat.busy'), true); return; }
  const input = chatEl('chatInput');
  const text = (textOverride ?? input.value).trim();
  if (!text) return;
  const b = currentBackend();
  if (!b) return;
  input.value = '';
  autoSizeChatInput();
  chat.view = 'chat';
  renderChatView();
  chat.messages.push({ role: 'user', text });
  const assistant = { role: 'assistant', segments: [], pending: true };
  chat.messages.push(assistant);
  renderChatMessages();

  const ac = new AbortController();
  chat.running = ac;
  setChatRunning(true);
  const body = {
    chatId: chat.chatId,
    backend: b.id,
    model: selectedModel() || null,
    effort: chatEl('chatEffort').value || null,
    message: text,
    lang: getLang(),
    editor: editorContext()
  };

  let finished = false;
  try {
    const res = await fetch('/api/chat/send', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
      signal: ac.signal
    });
    if (!res.ok || !res.body) throw new Error(`HTTP ${res.status}`);
    const reader = res.body.getReader();
    const decoder = new TextDecoder();
    let buf = '';
    while (true) {
      const { value, done } = await reader.read();
      if (done) break;
      buf += decoder.decode(value, { stream: true });
      let sep;
      while ((sep = buf.indexOf('\n\n')) >= 0) {
        const chunk = buf.slice(0, sep);
        buf = buf.slice(sep + 2);
        const line = chunk.split('\n').find(l => l.startsWith('data: '));
        if (!line) continue;
        let ev;
        try { ev = JSON.parse(line.slice(6)); } catch { continue; }
        if (handleChatEvent(assistant, ev)) finished = true;
      }
    }
  } catch (e) {
    if (ac.signal.aborted) {
      chat.messages.push({ role: 'notice', text: t('chat.stopped') });
    } else {
      chat.messages.push({ role: 'error', text: t('chat.failed', { msg: e.message }) });
    }
    finished = true;
  } finally {
    assistant.pending = false;
    if (!assistant.segments.length) chat.messages.splice(chat.messages.indexOf(assistant), 1);
    if (!finished) chat.messages.push({ role: 'error', text: t('chat.failed', { msg: 'stream ended' }) });
    chat.running = null;
    setChatRunning(false);
    renderChatMessages();
    renderChatStatus();
  }
}

// Returns true when the turn is over.
function handleChatEvent(assistant, ev) {
  switch (ev.type) {
    case 'chat':
      chat.chatId = ev.chatId;
      break;
    case 'session':
      if (ev.model && ev.model !== 'auto') { chat.lastModel = ev.model; renderChatStatus(); }
      break;
    case 'notice':
      chat.messages.splice(chat.messages.indexOf(assistant), 0, { role: 'notice', text: ev.text === 'backendSwitched' ? t('chat.backendSwitched') : ev.text });
      break;
    case 'text': {
      const segs = assistant.segments;
      const last = segs[segs.length - 1];
      if (last?.type === 'text') last.text += ev.text;
      else segs.push({ type: 'text', text: ev.text });
      break;
    }
    case 'tool':
      assistant.segments.push({ type: 'tool', id: ev.toolId, name: ev.tool, target: toolTarget(ev.tool, ev.input) });
      break;
    case 'toolResult': {
      const seg = assistant.segments.find(s => s.type === 'tool' && s.id === ev.toolId);
      if (seg) { seg.ok = !!ev.ok; if (!ev.ok) seg.error = ev.text || ''; }
      break;
    }
    case 'proposal':
      chat.proposals.set(ev.toolId, ev);
      assistant.segments.push({ type: 'proposal', proposal: ev });
      break;
    case 'error':
      assistant.segments.push({ type: 'text', text: `\n⚠ ${ev.text}\n` });
      break;
    case 'done':
      if (ev.model && ev.model !== 'auto') chat.lastModel = ev.model;
      chat.turnCost = typeof ev.costUsd === 'number' ? ev.costUsd : null;
      chat.totalCost += chat.turnCost || 0;
      if (ev.ok === false && ev.text) {
        chat.messages.push({ role: ev.text === 'Stopped.' ? 'notice' : 'error', text: ev.text === 'Stopped.' ? t('chat.stopped') : t('chat.failed', { msg: ev.text }) });
      }
      assistant.pending = false;
      renderChatMessages();
      return true;
  }
  renderChatMessages();
  return false;
}

function stopChat() {
  chat.running?.abort();
}

function setChatRunning(running) {
  chatEl('chatSendBtn').classList.toggle('hidden', running);
  chatEl('chatStopBtn').classList.toggle('hidden', !running);
  chatEl('chatBackend').disabled = running;
  chatEl('chatModel').disabled = running;
  chatEl('chatEffort').disabled = running;
}

function newChat() {
  if (chat.running) { showToast(t('chat.busy'), true); return; }
  chat.chatId = null;
  chat.messages = [];
  chat.proposals.clear();
  chat.lastModel = null;
  chat.turnCost = null;
  chat.totalCost = 0;
  chat.view = 'chat';
  renderChatView();
  renderChatMessages();
  renderChatStatus();
  chatEl('chatInput').focus();
}

function autoSizeChatInput() {
  const el = chatEl('chatInput');
  el.style.height = 'auto';
  el.style.height = Math.min(220, el.scrollHeight) + 'px';
}

/* ---------- Applying a proposal ---------- */
function cloneJson(v) { return v == null ? v : JSON.parse(JSON.stringify(v)); }

async function reviewChatProposal(toolId) {
  const p = chat.proposals.get(toolId);
  if (!p) return;
  const key = p.profileKey;
  const exists = !!findProfileInTree(state.tree, key);

  // Bring the target into the editor first (asks about unsaved edits when switching).
  if (state.selectedKey !== key) {
    if (exists) {
      await selectProfile(key);
      if (state.selectedKey !== key) return;
    } else if (!(await confirmLeaveDirty())) {
      return;
    }
  }

  const isNewDoc = !exists && state.selectedKey !== key;
  const proposedSuite = p.testSuite ? cloneJson(p.testSuite) : (isNewDoc ? { profileId: p.profile.id, cases: [] } : cloneJson(state.doc.testSuite));
  const before = isNewDoc ? '' : JSON.stringify({ profile: state.doc.profile, testSuite: state.doc.testSuite ?? null }, null, 2);
  const after = JSON.stringify({ profile: p.profile, testSuite: proposedSuite }, null, 2);
  if (before === after) { showToast(t('chat.proposalNoChange')); return; }

  openConfirmModal(t('chat.proposalTitle', { key }), '', () => applyChatProposal(p, proposedSuite, isNewDoc), {
    html: `<div class="json-diff-intro">${esc(t('chat.proposalIntro'))}</div><div class="json-diff">${buildLineDiff(before, after)}</div>`,
    wide: true,
    okLabel: t('chat.proposalApply'),
    okVariant: 'primary'
  });
}

function applyChatProposal(p, suite, isNewDoc) {
  const profile = cloneJson(p.profile);
  if (isNewDoc) {
    const parts = p.profileKey.split('/');
    parts.pop();
    state.selectedKey = p.profileKey;
    state.doc = { profileKey: p.profileKey, folderPath: parts.join('/'), profile, testSuite: suite };
    state.selectedCaseIndex = 0;
    state.lastExecution = null;
    state.lastSuiteResult = null;
    state.suiteInputs = [];
    markDirty(false);   // the proposal is the baseline for gate comparisons
    showEmptyState(false);
    document.getElementById('headerBreadcrumb').textContent = p.profileKey;
  } else {
    state.doc.profile = profile;
    state.doc.testSuite = suite;
  }
  state.flowSelection = null;
  state.previewSeq++;
  markDirty(true);
  renderTree();
  renderProfileHeader();
  populateEditorForm();
  renderTestCasesTable();
  renderQuickTestButtons();
  renderSuiteBadges();
  renderFlowDiagram();
  renderExecutionSummary();
  window.onPipelineProfileContextChanged?.();
  runCurrentTests(true);
  chat.appliedProposals.add(p.toolId);
  renderChatMessages();
  renderChatContext();
  showToast(t('chat.proposalApplied'));
}

/* ---------- Past chats ---------- */
function renderChatView() {
  chatEl('chatMain').classList.toggle('hidden', chat.view !== 'chat');
  chatEl('chatSessions').classList.toggle('hidden', chat.view !== 'sessions');
  chatEl('chatLogView').classList.toggle('hidden', chat.view !== 'log');
  chatEl('chatSessionsBtn').classList.toggle('active', chat.view === 'sessions');
  chatEl('chatLogBtn').classList.toggle('active', chat.view === 'log');
}

async function showChatSessions() {
  chat.view = chat.view === 'sessions' ? 'chat' : 'sessions';
  renderChatView();
  if (chat.view !== 'sessions') return;
  const box = chatEl('chatSessionsList');
  box.innerHTML = '';
  try {
    const list = await api('/api/chat/sessions');
    if (!list.length) { box.innerHTML = `<div class="chat-notice">${esc(t('chat.sessionsEmpty'))}</div>`; return; }
    box.innerHTML = list.map(s => `
      <div class="chat-session${s.chatId === chat.chatId ? ' is-current' : ''}">
        <button class="chat-session-main" type="button" onclick="openChatSession('${esc(s.chatId)}')">
          <span class="chat-session-title">${esc(s.title || s.chatId)}</span>
          <span class="chat-session-meta">${esc(formatHistoryTime(s.updatedAt))} · ${esc(s.backend)}${s.model ? ' · ' + esc(s.model) : ''} · ${esc(t('chat.sessionTurns', { turns: s.turns }))}</span>
        </button>
        <button class="icon-btn" type="button" title="${esc(t('chat.deleteSession'))}" aria-label="${esc(t('chat.deleteSession'))}" onclick="deleteChatSession('${esc(s.chatId)}', ${esc(JSON.stringify(s.title || s.chatId))})">✕</button>
      </div>`).join('');
  } catch (e) {
    box.innerHTML = `<div class="chat-notice is-error">${esc(e.message)}</div>`;
  }
}

async function openChatSession(chatId) {
  if (chat.running) { showToast(t('chat.busy'), true); return; }
  try {
    const res = await api(`/api/chat/sessions/${encodeURIComponent(chatId)}`);
    chat.chatId = chatId;
    chat.messages = [];
    chat.proposals.clear();
    chat.lastModel = null;
    chat.turnCost = null;
    chat.totalCost = res.summary.costUsd || 0;
    let assistant = null;
    const tools = new Map();
    for (const e of res.entries) {
      switch (e.kind) {
        case 'user':
          chat.messages.push({ role: 'user', text: e.text });
          assistant = null;
          break;
        case 'assistant':
          assistant ??= (chat.messages.push({ role: 'assistant', segments: [] }), chat.messages[chat.messages.length - 1]);
          assistant.segments.push({ type: 'text', text: e.text });
          break;
        case 'tool': {
          assistant ??= (chat.messages.push({ role: 'assistant', segments: [] }), chat.messages[chat.messages.length - 1]);
          const seg = { type: 'tool', id: e.toolId, name: e.tool, target: toolTarget(e.tool, e.input) };
          tools.set(e.toolId, seg);
          assistant.segments.push(seg);
          break;
        }
        case 'toolResult': {
          const seg = tools.get(e.toolId);
          if (seg) { seg.ok = !!e.ok; if (!e.ok) seg.error = e.text; }
          break;
        }
        case 'proposal': {
          const p = { toolId: e.toolId, profileKey: e.profileKey, text: e.text, profile: e.profile, testSuite: e.testSuite };
          chat.proposals.set(e.toolId, p);
          assistant?.segments.push({ type: 'proposal', proposal: p });
          break;
        }
        case 'turn':
          if (e.actualModel) chat.lastModel = e.actualModel;
          if (e.ok === false && e.error) chat.messages.push({ role: 'error', text: t('chat.failed', { msg: e.error }) });
          assistant = null;
          break;
      }
    }
    // Continue on the backend the chat used last.
    const backend = res.summary.backend;
    if (backend && chat.backends.some(b => b.id === backend) && chatEl('chatBackend').value !== backend) {
      chatEl('chatBackend').value = backend;
      await onChatBackendChange();
    }
    chat.messages.push({ role: 'notice', text: t('chat.resumed') });
    chat.view = 'chat';
    renderChatView();
    renderChatMessages();
    renderChatStatus();
  } catch (e) {
    showToast(e.message, true);
  }
}

function deleteChatSession(chatId, title) {
  openConfirmModal(t('chat.deleteSessionTitle'), t('chat.deleteSessionMessage', { title }), async () => {
    await api(`/api/chat/sessions/${encodeURIComponent(chatId)}`, { method: 'DELETE' });
    if (chat.chatId === chatId) newChat();
    chat.view = 'chat';
    await showChatSessions();
  });
}

/* ---------- Log ---------- */
async function showChatLog(raw) {
  if (typeof raw === 'boolean') chat.logRaw = raw;
  else chat.view = chat.view === 'log' ? 'chat' : 'log';
  renderChatView();
  if (chat.view !== 'log') return;
  chatEl('chatLogConvBtn').classList.toggle('active', !chat.logRaw);
  chatEl('chatLogRawBtn').classList.toggle('active', chat.logRaw);
  const pre = chatEl('chatLogText');
  try {
    const folder = await api('/api/chat/log-folder');
    chatEl('chatLogFolder').textContent = t('chat.logFolder', { path: folder.path });
  } catch { /* folder hint is optional */ }
  if (!chat.chatId) { pre.textContent = t('chat.logEmpty'); return; }
  try {
    const res = await fetch(`/api/chat/sessions/${encodeURIComponent(chat.chatId)}/log?raw=${chat.logRaw}`);
    pre.textContent = res.ok ? prettyChatLog(await res.text(), chat.logRaw) : t('chat.logEmpty');
  } catch (e) {
    pre.textContent = e.message;
  }
}

function prettyChatLog(text, raw) {
  return text.split('\n').filter(Boolean).map(line => {
    try {
      const e = JSON.parse(line);
      const at = (e.at || '').replace('T', ' ').slice(0, 19);
      if (raw) return `${at} [${e.channel}] ${e.text}`;
      const { at: _a, kind, ...rest } = e;
      const body = rest.text !== undefined && Object.keys(rest).length === 1 ? rest.text : JSON.stringify(rest, null, 2);
      return `${at} ${kind}\n${body}\n`;
    } catch {
      return line;
    }
  }).join('\n');
}

/* ---------- Wiring ---------- */
function renderChatUi() {
  if (!chatEl('chatDrawer')) return;
  if (chat.backends.length) renderModelOptions();
  renderChatContext();
  renderChatStatus();
  renderChatMessages();
}
window.renderChatUi = renderChatUi;

document.addEventListener('keydown', e => {
  const ctrl = e.ctrlKey || e.metaKey;
  if (ctrl && !e.shiftKey && e.key.toLowerCase() === 'j') {
    e.preventDefault();
    toggleChat();
  } else if (e.key === 'Escape' && chat.open && !getTopOpenModal() && document.activeElement?.closest('#chatDrawer')) {
    toggleChat(false);
  }
});

document.addEventListener('DOMContentLoaded', () => {
  const input = chatEl('chatInput');
  if (!input) return;
  input.addEventListener('input', autoSizeChatInput);
  input.addEventListener('keydown', e => {
    if (e.key === 'Enter' && (e.ctrlKey || e.metaKey) && !e.isComposing) {
      e.preventDefault();
      e.stopPropagation();
      sendChatMessage();
    }
  });
  chatEl('chatModelCustom').addEventListener('change', onChatModelChange);
  // Keep the context chip in step with the editor.
  const dirtyBadge = document.getElementById('dirtyBadge');
  if (dirtyBadge) new MutationObserver(renderChatContext).observe(dirtyBadge, { attributes: true, attributeFilter: ['class'] });
  const crumb = document.getElementById('headerBreadcrumb');
  if (crumb) new MutationObserver(renderChatContext).observe(crumb, { childList: true, characterData: true, subtree: true });
});
