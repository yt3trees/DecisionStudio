/* In-app AI chat: Claude Code (CLI) or GitHub Copilot (SDK) drafts decision profiles.
   The AI never saves. A proposal is shown as a diff and applied to the editor as unsaved changes;
   the user saves it with the normal Save button. Depends on globals from app.js and i18n.js. */
const chat = {
  open: false,
  chatId: null,
  running: null,          // AbortController of the running turn
  backends: [],
  models: {},             // backend id -> ChatModelInfo[]
  toolsCatalog: null,     // ChatToolDescriptor[] loaded from /api/chat/tools
  messages: [],           // rendered items: { role, text, tools, proposal, notice, error, meta }
  proposals: new Map(),   // toolId -> proposal event
  appliedProposals: new Set(),
  attachments: [],        // files attached to the next message: { name, size, path?, uploading?, error? }
  lastModel: null,
  turnCost: null,        // USD of the latest turn (Claude Code estimate); null when the backend reports none
  totalCost: 0,          // USD summed over every turn of this chat
  view: 'chat',           // chat | sessions | log
  logRaw: false,
  sessionSeq: 0,
  logSeq: 0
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
  const modal = getTopOpenModal();
  if (modal && !modal.hasAttribute('data-chat-modal') && force !== false) return;
  chat.open = typeof force === 'boolean' ? force : !chat.open;
  if (!chat.open) closeChatReview();
  chatEl('chatDrawer').classList.toggle('hidden', !chat.open);
  chatEl('chatNavBtn')?.classList.toggle('active', chat.open);
  document.querySelectorAll('[data-chat-toggle]').forEach(el => {
    el.classList.toggle('active', chat.open);
    el.setAttribute('aria-pressed', String(chat.open));
  });
  document.documentElement.classList.toggle('chat-open', chat.open);
  if (modal?.hasAttribute('data-chat-modal')) {
    modal.querySelector('.modal-dialog').setAttribute('aria-modal', String(!chat.open));
    if (!chat.open && chatEl('chatDrawer').contains(document.activeElement)) {
      modal.querySelector('[data-chat-toggle]')?.focus();
    }
  }
  window.renderHome?.();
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
  const chosen = localStorage.getItem('decision.chat.backend');
  const preferred = chat.backends.find(b => b.id === chosen)
    || chat.backends.find(b => b.id === CHAT_PREF.backend && b.available) || chat.backends.find(b => b.available) || chat.backends[0];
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

function onChatModelChange(picked = false) {
  const b = currentBackend();
  if (!b) return;
  const custom = chatEl('chatModel').value === '__custom__';
  chatEl('chatModelCustom').classList.toggle('hidden', !custom);
  if (custom && picked) chatEl('chatModelCustom').focus();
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
  window.syncAiPickers?.();
}

function onChatEffortChange() {
  const b = currentBackend();
  if (b) CHAT_PREF.setEffort(b.id, chatEl('chatEffort').value);
  window.syncAiPickers?.();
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
  renderChatContextBase(el);
  renderChatExamples();
  const input = chatEl('chatInput');
  input.dataset.i18nPlaceholder = state.view === 'home' ? 'home.chatPlaceholder' : 'chat.placeholder';
  input.placeholder = t(input.dataset.i18nPlaceholder);
  if (window.versionChatContext?.()) el.textContent += ' · ' + t('ver.title');
  if (window.mcpChatContext?.()) el.textContent += ' · ' + t('mcpReg.context');
  if (state.view === 'profile' && state.pipelineOrigin) el.textContent += ' ← ' + state.pipelineOrigin.key;
  const n = chat.attachments.filter(a => a.path).length;
  if (n) el.textContent += ' · ' + t('chat.contextAttachments', { count: n });
}

/* Suggestions for an empty chat, matching the screen behind it. */
function renderChatExamples() {
  const view = state.view || 'profile';
  const keys = view === 'home' ? ['home.ex1.prompt', 'home.ex2.prompt', 'home.ex3.prompt']
    : view === 'profile' ? ['chat.example1', 'chat.example2', 'chat.example3']
    : ['1', '2', '3', '4'].map(n => `chat.example.${window.isUseSide?.() ? 'use' : view}${n}`).filter(k => k in I18N.en);
  const html = keys.map(k => `<button class="chat-example" type="button" onclick="sendChatMessage(t('${k}'))">${esc(t(k))}</button>`).join('');
  const box = chatEl('chatExamples');
  if (box && box._html !== html) { box._html = html; box.innerHTML = html; }
}

function renderChatContextBase(el) {
  if (state.view === 'home') {
    el.textContent = t('home.context');
    el.classList.remove('is-dirty');
    return;
  }
  if (state.view === 'pipeline') {
    const pCtx = window.chatPipelineBridge?.getContext?.();
    if (window.isUseSide?.()) {
      el.textContent = t('use.context', { name: pCtx.pipeline?.name || pCtx.pipelineKey });
      el.classList.toggle('is-dirty', !!pCtx.dirty);
      return;
    }
    if (pCtx?.pipelineKey) {
      el.textContent = t(pCtx.dirty ? 'chat.contextPipelineDirty' : 'chat.contextPipelineSaved', { key: pCtx.pipelineKey });
      el.classList.toggle('is-dirty', !!pCtx.dirty);
    } else {
      el.textContent = t('chat.contextPipelineNew');
      el.classList.add('is-dirty');
    }
    if (pCtx?.editorTitle) el.textContent = pCtx.editorTitle + ' · ' + el.textContent;
    if (pCtx?.selection?.startsWith('schedule')) el.textContent += ' · ' + t('pipe.scheduleModalTitle');
    if (portableDialogContext()) el.textContent += ' · ' + t('pipe.portableTitle');
    return;
  }
  if (state.view === 'reviews') {
    el.textContent = t('rev.context');
    el.classList.remove('is-dirty');
    return;
  }
  if (state.view === 'connectors') {
    el.textContent = t('con.title');
    el.classList.remove('is-dirty');
    return;
  }
  if (['ask', 'learn', 'guard'].includes(state.view)) {
    // Each screen names what is open in it, e.g. the file.
    el.textContent = [t(state.view + '.nav'), window[state.view + 'ChatTitle']?.()].filter(Boolean).join(' · ');
    el.classList.remove('is-dirty');
    return;
  }
  if (state.view === 'history') {
    el.textContent = t('chat.contextHistory');
    el.classList.remove('is-dirty');
    return;
  }
  if (!state.selectedKey || !state.doc) {
    el.textContent = t('chat.contextNone');
    el.classList.remove('is-dirty');
    return;
  }
  const isTry = state.profileMode === 'try';
  const msgKey = isTry
    ? (state.dirty ? 'chat.contextTryDirty' : 'chat.contextTry')
    : (state.dirty ? 'chat.contextDirty' : 'chat.contextSaved');
  el.textContent = t(msgKey, { key: state.selectedKey });
  el.classList.toggle('is-dirty', !!state.dirty);
}
window.renderChatContext = renderChatContext;

/* ---------- Rendering ---------- */
function renderChatInline(raw) {
  const tokens = [];
  let s = String(raw ?? '').replace(/`([^`\n]+)`/g, (_, code) => {
    const idx = tokens.length;
    tokens.push(`<code>${esc(code)}</code>`);
    return `\u0000CODE${idx}\u0000`;
  });
  s = esc(s)
    .replace(/\[([^\]]+)\]\((https?:\/\/[^\s)]+)\)/g, '<a class="chat-md-link" href="$2" target="_blank" rel="noopener noreferrer">$1</a>')
    .replace(/\*\*([^*\n]+)\*\*/g, '<strong>$1</strong>')
    .replace(/~~([^~\n]+)~~/g, '<del>$1</del>')
    .replace(/(^|[\s(])\*([^*\n]+)\*(?=[\s).,!?]|$)/g, '$1<em>$2</em>');
  return s.replace(/\u0000CODE(\d+)\u0000/g, (_, i) => tokens[Number(i)] || '');
}

function isMdTableSep(line) {
  return /^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)+\|?\s*$/.test(line);
}

function splitMdTableRow(line) {
  return line.trim().replace(/^\|/, '').replace(/\|$/, '').split('|').map(c => c.trim());
}

function renderChatMarkdownBlocks(chunk) {
  const lines = chunk.replace(/\r\n?/g, '\n').split('\n');
  const out = [];
  let i = 0;
  while (i < lines.length) {
    const line = lines[i];
    if (!line.trim()) { i++; continue; }

    // Heading (# .. ####)
    const hm = line.match(/^(#{1,4})\s+(.+?)\s*#*$/);
    if (hm) {
      const lvl = hm[1].length;
      out.push(`<h${lvl} class="chat-md-h chat-md-h${lvl}">${renderChatInline(hm[2])}</h${lvl}>`);
      i++; continue;
    }

    // Horizontal rule
    if (/^\s*([-*_])\1{2,}\s*$/.test(line)) {
      out.push('<hr class="chat-md-hr" />');
      i++; continue;
    }

    // GFM Table
    if (line.includes('|') && i + 1 < lines.length && isMdTableSep(lines[i + 1])) {
      const headers = splitMdTableRow(line);
      i += 2;
      const rows = [];
      while (i < lines.length && lines[i].trim() && lines[i].includes('|')) {
        rows.push(splitMdTableRow(lines[i]));
        i++;
      }
      const thead = `<thead><tr>${headers.map(h => `<th>${renderChatInline(h)}</th>`).join('')}</tr></thead>`;
      const tbody = rows.length
        ? `<tbody>${rows.map(r => `<tr>${headers.map((_, ci) => `<td>${renderChatInline(r[ci] ?? '')}</td>`).join('')}</tr>`).join('')}</tbody>`
        : '';
      out.push(`<div class="chat-md-table-wrap"><table class="chat-md-table">${thead}${tbody}</table></div>`);
      continue;
    }

    // Blockquote
    if (/^\s*>\s?/.test(line)) {
      const qLines = [];
      while (i < lines.length && /^\s*>\s?/.test(lines[i])) {
        qLines.push(lines[i].replace(/^\s*>\s?/, ''));
        i++;
      }
      out.push(`<blockquote class="chat-md-quote">${qLines.map(l => renderChatInline(l)).join('<br>')}</blockquote>`);
      continue;
    }

    // Lists (unordered / ordered)
    if (/^\s*([-*+]\s+|\d+\.\s+)/.test(line)) {
      const isOl = /^\s*\d+\.\s+/.test(line);
      const tag = isOl ? 'ol' : 'ul';
      const items = [];
      while (i < lines.length && /^\s*([-*+]\s+|\d+\.\s+)/.test(lines[i])) {
        const curIsOl = /^\s*\d+\.\s+/.test(lines[i]);
        const indent = (lines[i].match(/^(\s*)/)?.[1] || '').length;
        const body = lines[i].replace(/^\s*(?:[-*+]|\d+\.)\s+/, '');
        if (curIsOl !== isOl && indent === 0) break;
        const subClass = indent >= 2 ? ' class="is-sub"' : '';
        items.push(`<li${subClass}>${renderChatInline(body)}</li>`);
        i++;
      }
      out.push(`<${tag} class="chat-md-list">${items.join('')}</${tag}>`);
      continue;
    }

    // Paragraph
    const pLines = [];
    while (
      i < lines.length &&
      lines[i].trim() &&
      !/^#{1,4}\s+/.test(lines[i]) &&
      !/^\s*([-*_])\1{2,}\s*$/.test(lines[i]) &&
      !/^\s*>\s?/.test(lines[i]) &&
      !/^\s*([-*+]\s+|\d+\.\s+)/.test(lines[i]) &&
      !(lines[i].includes('|') && i + 1 < lines.length && isMdTableSep(lines[i + 1]))
    ) {
      pLines.push(renderChatInline(lines[i]));
      i++;
    }
    if (pLines.length) out.push(`<p class="chat-md-p">${pLines.join('<br>')}</p>`);
  }
  return out.join('');
}

const chatMdCache = new Map();
function renderChatMarkdown(text) {
  const key = String(text ?? '');
  const hit = chatMdCache.get(key);
  if (hit !== undefined) return hit;
  const html = renderChatMarkdownUncached(key);
  if (chatMdCache.size >= 300) chatMdCache.delete(chatMdCache.keys().next().value);
  chatMdCache.set(key, html);
  return html;
}

function renderChatMarkdownUncached(text) {
  const blocks = String(text ?? '').split(/```/);
  return blocks.map((part, i) => {
    if (i % 2 === 1) {
      const m = part.match(/^([\w-]+)\n([\s\S]*)$/);
      const lang = m ? m[1] : '';
      const body = m ? m[2] : part.replace(/^\n/, '');
      return `<pre class="chat-code">${lang ? `<span class="chat-code-lang">${esc(lang)}</span>` : ''}<code>${esc(body.replace(/\n$/, ''))}</code></pre>`;
    }
    return renderChatMarkdownBlocks(part);
  }).join('');
}

function updateChatToolResult(seg, event) {
  if (!seg) return;
  seg.ok = !!event.ok;
  if (!seg.ok) { seg.error = event.text || ''; return; }
  if (!['test_draft_profile', 'run_decision_tests', 'propose_decision_profile'].includes(seg.name)) return;
  try {
    const data = JSON.parse(event.text);
    const result = seg.name === 'propose_decision_profile' ? data.mockTests : (data.result || data);
    if (!result) return;
    const { passed, warned, failed, errors } = result;
    if (![passed, warned, failed, errors].every(Number.isInteger)) return;
    seg.tests = { mode: result.mode || 'mock', passed, warned, failed, errors };
  } catch { /* Older logs may contain truncated results. */ }
}

function toolLabel(name) {
  const key = `chat.tool.${name}`;
  const label = t(key);
  return label === key ? name : label;
}

function formatChatTime(ts) {
  if (!ts) return '';
  const d = ts instanceof Date ? ts : new Date(ts);
  if (Number.isNaN(d.getTime())) return '';
  return d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
}

function copyChatMessage(idx, btn) {
  const m = chat.messages[idx];
  if (!m || !m.segments) return;
  const text = m.segments.filter(s => s.type === 'text' && s.text.trim()).map(s => s.text.trim()).join('\n\n');
  if (!text) return;
  navigator.clipboard?.writeText(text).then(() => {
    if (!btn) return;
    btn.classList.add('is-done');
    const prev = btn.innerHTML;
    btn.innerHTML = '<svg viewBox="0 0 16 16" width="13" height="13" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3.5 8.5l3 3 6-7"></path></svg>';
    setTimeout(() => { btn.classList.remove('is-done'); btn.innerHTML = prev; }, 1400);
  }).catch(() => {});
}
window.copyChatMessage = copyChatMessage;

function renderChatMessages() {
  const box = chatEl('chatMessages');
  const empty = chatEl('chatEmpty');
  empty.classList.toggle('hidden', chat.messages.length > 0);
  const asstName = currentBackend()?.name || 'Decision AI';
  const avatarSvg = '<svg viewBox="0 0 24 24" width="12" height="12" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round"><circle cx="5" cy="12" r="2.4"></circle><circle cx="12" cy="5.5" r="2.4"></circle><circle cx="12" cy="18.5" r="2.4"></circle><circle cx="19" cy="12" r="2.4"></circle><path d="M7.2 10.6L9.9 7.4M7.2 13.4L9.9 16.6M14.1 7.4L16.8 10.6M14.1 16.6L16.8 13.4"></path></svg>';
  const copySvg = '<svg viewBox="0 0 16 16" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"><rect x="5" y="5" width="8" height="8" rx="1.8"></rect><path d="M3.5 11H3a1.5 1.5 0 01-1.5-1.5v-6A1.5 1.5 0 013 2h6a1.5 1.5 0 011.5 1.5v.5"></path></svg>';

  const nearBottom = box.scrollHeight - box.scrollTop - box.clientHeight < 80;
  const htmls = chat.messages.map((m, idx) => {
    if (m.role === 'user') return `<div class="chat-msg chat-user">${renderChatMarkdown(m.text)}${m.attachments?.length ? `<div class="chat-attachments">${m.attachments.map(a => attachmentChip(a)).join('')}</div>` : ''}</div>`;
    if (m.role === 'notice') return `<div class="chat-notice">${esc(m.text)}</div>`;
    if (m.role === 'error') return `<div class="chat-notice is-error">${esc(m.text)}${idx === chat.messages.length - 1 && !chat.running && chat.messages.some(x => x.role === 'user') ? `<div><button class="btn btn-default btn-sm" type="button" onclick="resendChatMessage()">${esc(t('chat.resend'))}</button></div>` : ''}</div>`;
    const parts = [];
    const timeStr = formatChatTime(m.at);
    parts.push(`<div class="chat-asst-head"><span class="chat-asst-avatar" aria-hidden="true">${avatarSvg}</span><span class="chat-asst-name">${esc(m.modelName || asstName)}</span>${timeStr ? `<span class="chat-asst-time">${esc(timeStr)}</span>` : ''}</div>`);

    let toolBuf = [];
    const flushTools = () => {
      if (!toolBuf.length) return;
      parts.push(`<div class="chat-tools-row">${toolBuf.join('')}</div>`);
      toolBuf = [];
    };
    let hasText = false;
    for (const seg of m.segments) {
      if (seg.type === 'tool') {
        if (chat.origin === 'home' && seg.ok && HOME_QUIET_TOOLS.has(seg.name)) continue;
        const st = seg.ok === undefined ? 'is-running' : seg.ok ? 'is-ok' : 'is-failed';
        const target = seg.target ? ` <span class="mono">${esc(seg.target)}</span>` : '';
        toolBuf.push(`<div class="chat-tool ${st}" title="${esc(seg.error || '')}"><span class="chat-tool-dot"></span><span>${esc(toolLabel(seg.name))}</span>${target}${seg.ok === false ? ` · ${esc(t('chat.toolFailed'))}` : ''}</div>`);
        if (seg.tests) {
          const warn = seg.tests.failed || seg.tests.errors || seg.tests.warned;
          toolBuf.push(`<div class="chat-test-result${warn ? ' has-warning' : ''}">${esc(t('chat.testResult', seg.tests))}</div>`);
        }
        continue;
      }
      flushTools();
      if (seg.type === 'text' && seg.text.trim()) {
        hasText = true;
        parts.push(`<div class="chat-text">${renderChatMarkdown(seg.text)}</div>`);
      }
      if (seg.type === 'proposal') parts.push(renderProposalCard(seg.proposal));
    }
    flushTools();
    if (m.pending) parts.push('<div class="chat-typing"><span></span><span></span><span></span></div><div class="chat-run-status"></div>');
    else if (hasText) {
      parts.push(`<div class="chat-msg-actions"><button class="chat-action-btn" type="button" title="${esc(t('chat.copy'))}" aria-label="${esc(t('chat.copy'))}" onclick="copyChatMessage(${idx}, this)">${copySvg}</button></div>`);
    }
    return `<div class="chat-msg chat-assistant" data-idx="${idx}">${parts.join('')}</div>`;
  });
  // Only touch the DOM nodes whose HTML changed; rebuilding every message on each streamed delta froze the page.
  const prev = box._renderedHtml || [];
  if (prev.length !== box.children.length) { box.innerHTML = ''; prev.length = 0; }
  const tmp = document.createElement('template');
  for (let i = 0; i < htmls.length; i++) {
    if (i < prev.length && prev[i] === htmls[i]) continue;
    tmp.innerHTML = htmls[i];
    const node = tmp.content.firstElementChild;
    if (!node) continue;
    if (i < box.children.length) box.children[i].replaceWith(node);
    else box.appendChild(node);
  }
  while (box.children.length > htmls.length) box.lastElementChild.remove();
  box._renderedHtml = htmls;
  if (nearBottom) box.scrollTop = box.scrollHeight;
  updateChatRunStatus();
  window.renderHome?.();
}

/* Live status under the typing dots: how long the turn has run, what the last event was and when, and which tools are still running.
   It tells a slow turn from a stalled one without waiting for the reply. */
let chatRunTimer = null;
function fmtChatSecs(ms) {
  const s = Math.max(0, Math.floor(ms / 1000));
  return s >= 60 ? `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}` : `${s}s`;
}
function updateChatRunStatus() {
  const run = chat.run;
  const el = run && chatEl('chatMessages')?.querySelector('.chat-run-status');
  if (!el) return;
  const now = Date.now();
  const parts = [t('chat.run.elapsed', { s: fmtChatSecs(now - run.startedAt) })];
  parts.push(run.lastType
    ? t('chat.run.last', { s: fmtChatSecs(now - run.lastAt), what: run.lastLabel })
    : t('chat.run.waiting'));
  for (const seg of run.assistant?.segments || []) {
    if (seg.type === 'tool' && seg.ok === undefined) {
      parts.push(t('chat.run.tool', { tool: toolLabel(seg.name) + (seg.target ? ' ' + seg.target : ''), s: fmtChatSecs(now - (seg.startedAt || run.startedAt)) }));
    }
  }
  const quiet = now - run.lastAt > 30000;
  el.classList.toggle('is-quiet', quiet);
  el.textContent = parts.join(' · ') + (quiet ? '\n' + t('chat.run.quiet') : '');
  el.style.whiteSpace = 'pre-line';
}

function proposalKindOf(p) {
  if (p?.proposalKind) return p.proposalKind;
  if (p?.filePath) return 'file';
  if (p?.pipeline) return 'pipeline';
  if (p?.contextText != null) return 'tryInput';
  return 'profile';
}

/* Connector steps of a proposed pipeline that would write or send without approval, nested and branch steps included. */
function unconfirmedConnectorSteps(pipeline) {
  const found = [];
  const walk = list => (Array.isArray(list) ? list : []).forEach(a => {
    if (!a) return;
    if (a.actionType === 'connector' && a.enabled !== false && a.requireConfirmation === false) found.push(a.id || a.connector?.id || '?');
    walk(a.postActions);
  });
  walk(pipeline?.postActions);
  (Array.isArray(pipeline?.branches) ? pipeline.branches : []).forEach(b => walk(b?.postActions));
  return found;
}

/* A question can be answered until the user has said something after it. */
function isOpenQuestion(p) {
  for (let i = chat.messages.length - 1; i >= 0; i--) {
    const m = chat.messages[i];
    if (m.role === 'user') return false;
    const asked = (m.segments || []).filter(s => s.type === 'proposal' && proposalKindOf(s.proposal) === 'question');
    if (asked.length) return asked[asked.length - 1].proposal === p;
  }
  return false;
}

function renderQuestionCard(p) {
  const q = p.question || {};
  const open = isOpenQuestion(p);
  const options = Array.isArray(q.options) ? q.options : [];
  return `<div class="chat-question" role="group" aria-label="${esc(q.question || p.text || '')}">
    <div class="chat-question-text">${esc(q.question || p.text || '')}</div>
    ${q.why ? `<div class="chat-question-why">${esc(q.why)}</div>` : ''}
    ${open ? options.map((o, i) => `<button class="chat-choice" type="button"${chat.running ? ' disabled' : ''} onclick="answerChatQuestion('${jsAttr(esc(p.toolId))}', ${i})">${esc(o.label)}${o.hint || o.attach ? `<small>${esc(o.hint || t('chat.answerAttach'))}</small>` : ''}</button>`).join('') : ''}
  </div>`;
}

let chatAnswerLabel = '';
function answerChatQuestion(toolId, index) {
  const option = chat.proposals.get(toolId)?.question?.options?.[index];
  if (!option || chat.running) return;
  if (!option.attach) { sendChatMessage(option.label); return; }
  chatAnswerLabel = option.label;
  chatEl('chatAnswerFile').click();
}
window.answerChatQuestion = answerChatQuestion;

async function onChatAnswerFiles(input) {
  const files = [...input.files];
  input.value = '';
  const before = chat.attachments.length;
  await addChatFiles(files);
  if (chat.attachments.length === before) return; // The upload failed and said so.
  const box = chatEl('chatInput');
  box.value = [chatAnswerLabel, box.value.trim()].filter(Boolean).join('\n');
  await sendChatMessage();
}
window.onChatAnswerFiles = onChatAnswerFiles;

/* A chat started on Home: the Home screen has the one button that saves and tries, so the chat only names what is ready. */
const HOME_QUIET_TOOLS = new Set(['ask_user_choice', 'propose_decision_profile', 'propose_decision_pipeline', 'propose_file_edit']);
function renderHomeProposalLine(p, kind) {
  const done = chat.appliedProposals.has(p.toolId);
  const name = kind === 'file' ? t('home.item.file', { name: fileBaseName(p.filePath) })
    : kind === 'pipeline' ? t('home.item.pipeline', { name: p.pipeline?.name || p.pipelineKey })
    : t('home.item.profile', { name: p.profile?.name || p.profileKey });
  return `<div class="chat-home-item"><span>${esc(name)}</span>${done ? `<span class="home-ok">${esc(t('home.saved'))}</span>` : `<button type="button" class="home-link" onclick="reviewChatProposal('${jsAttr(esc(p.toolId))}')">${esc(t('home.review'))}</button>`}</div>`;
}

/* propose_questions: questions to add to or change on the screen that is open (Ask in bulk, From past decisions).
   A screen takes them with window.questionTakers[view] = async questions => true | false, as unsaved or unjudged changes. */
window.questionTakers = window.questionTakers || {};
function renderQuestionsProposal(p) {
  const applied = chat.appliedProposals.has(p.toolId);
  const items = (p.question?.questions || []).map(q => `<li>${esc(q.instructions || q.name)}<small>${esc(t('chat.questionKind.' + (q.kind || 'boolean')))}${
    q.options?.length ? ': ' + esc(q.options.map(o => o.value).join(' / ')) : q.levels?.length ? ': ' + esc(q.levels.map(l => l.label).join(' / ')) : ''}</small></li>`).join('');
  return `<div class="chat-proposal${applied ? ' is-applied' : ''}">
    <div class="chat-proposal-head"><div class="chat-proposal-title">${esc(t('chat.proposalQuestions'))}</div></div>
    <div class="chat-proposal-body">
      ${p.text ? `<div class="chat-proposal-summary">${esc(p.text)}</div>` : ''}
      <ul class="chat-proposal-questions">${items}</ul>
    </div>
    <div class="chat-proposal-actions">${applied
      ? `<div class="chat-proposal-done">${esc(t('chat.proposalQuestionsDone'))}</div>`
      : `<button class="chat-proposal-accept" type="button" onclick="reviewChatProposal('${jsAttr(esc(p.toolId))}')">${esc(t('chat.proposalQuestionsTake'))}</button>`}</div>
  </div>`;
}

async function takeQuestionsProposal(p) {
  const take = window.questionTakers[state.view];
  if (!take) { showToast(t('chat.proposalQuestionsNoScreen'), true); return; }
  if (!(await take(cloneJson(p.question.questions || []), p.text || ''))) return;
  chat.appliedProposals.add(p.toolId);
  renderChatMessages();
}

function renderProposalCard(p) {
  const kind = proposalKindOf(p);
  if (kind === 'question') return renderQuestionCard(p);
  if (kind === 'questions') return renderQuestionsProposal(p);
  if (chat.origin === 'home' && ['file', 'pipeline', 'profile'].includes(kind)) return renderHomeProposalLine(p, kind);
  const inUse = window.useProposalCard?.(p);
  if (inUse) return inUse;
  const applied = chat.appliedProposals.has(p.toolId);

  if (kind === 'file') {
    const mode = p.copyFrom ? 'copy' : (p.fileEdits?.length ? 'edits' : 'content');
    const meta = mode === 'copy'
      ? t('chat.fileMetaCopy', { from: fileBaseName(p.copyFrom) })
      : mode === 'edits' ? t('chat.fileMetaEdits', { count: p.fileEdits.length })
      : t('chat.fileMetaContent', { chars: (p.fileContent || '').length });
    return `<div class="chat-proposal${applied ? ' is-applied' : ''}">
      <div class="chat-proposal-head">
        <div class="chat-proposal-title"><span class="mono">${esc(p.filePath)}</span></div>
        <span class="chat-proposal-tag">${esc(t('chat.proposalFile'))}</span>
      </div>
      <div class="chat-proposal-body">
        ${p.text ? `<div class="chat-proposal-summary">${esc(p.text)}</div>` : ''}
        <div class="chat-proposal-meta">${esc(meta)}</div>
      </div>
      <div class="chat-proposal-actions">
        ${applied
          ? `<div class="chat-proposal-done"><svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3.5 8.5l3 3 6-7"></path></svg>${esc(t('chat.proposalAppliedFile'))}</div>`
          : `<button class="chat-proposal-accept" type="button" onclick="reviewChatProposal('${jsAttr(esc(p.toolId))}')">${esc(t('chat.proposalReview'))}</button>`}
      </div>
    </div>`;
  }

  if (kind === 'pipeline') {
    const exists = !!window.chatPipelineBridge?.exists?.(p.pipelineKey);
    const src = p.pipeline?.input?.sourceType || 'folder';
    const pre = p.pipeline?.preprocess?.enabled ? `preprocess:${p.pipeline.preprocess.engine || 'powershell'}` : 'preprocess:off';
    const branches = Array.isArray(p.pipeline?.branches) ? p.pipeline.branches.length : 0;
    const branchActs = (p.pipeline?.branches || []).reduce((n, b) => n + (b?.postActions?.length || 0), 0);
    const acts = (p.pipeline?.postActions?.length ?? 0) + branchActs;
    const branchMeta = branches ? ` · branches ${branches}` : '';
    const unconfirmed = unconfirmedConnectorSteps(p.pipeline);
    return `<div class="chat-proposal${applied ? ' is-applied' : ''}">
      <div class="chat-proposal-head">
        <div class="chat-proposal-title">
          <span class="mono">${esc(p.pipelineKey)}</span>
          ${exists ? '' : `<span class="chat-proposal-new">${esc(t('chat.proposalNewPipeline'))}</span>`}
        </div>
        <span class="chat-proposal-tag">${esc(t('chat.proposalPipeline'))}</span>
      </div>
      <div class="chat-proposal-body">
        ${p.text ? `<div class="chat-proposal-summary">${esc(p.text)}</div>` : ''}
        <div class="chat-proposal-meta">input:${esc(src)} · ${esc(pre)}${branchMeta} · postActions ${acts}</div>
        ${unconfirmed.length ? `<div class="chat-proposal-warn">${esc(t('chat.proposalUnconfirmed', { steps: unconfirmed.join(', ') }))}</div>` : ''}
      </div>
      <div class="chat-proposal-actions">
        ${applied
          ? `<div class="chat-proposal-done"><svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3.5 8.5l3 3 6-7"></path></svg>${esc(t('chat.proposalApplied'))}</div>`
          : `<button class="chat-proposal-accept" type="button" onclick="reviewChatProposal('${jsAttr(esc(p.toolId))}')">${esc(t('chat.proposalReview'))}</button>`}
      </div>
    </div>`;
  }

  if (kind === 'tryInput') {
    const targetKey = p.profileKey || state.selectedKey || '';
    const cKind = p.contextKind || 'text';
    const len = (p.contextText || '').length;
    return `<div class="chat-proposal${applied ? ' is-applied' : ''}">
      <div class="chat-proposal-head">
        <div class="chat-proposal-title">
          <span class="mono">${esc(targetKey || 'Try')}</span>
        </div>
        <span class="chat-proposal-tag">${esc(t('chat.proposalTry'))}</span>
      </div>
      <div class="chat-proposal-body">
        ${p.text ? `<div class="chat-proposal-summary">${esc(p.text)}</div>` : ''}
        <div class="chat-proposal-meta">${esc(cKind)} · ${len} chars</div>
      </div>
      <div class="chat-proposal-actions">
        ${applied
          ? `<div class="chat-proposal-done"><svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3.5 8.5l3 3 6-7"></path></svg>${esc(t('chat.proposalAppliedTry'))}</div>`
          : `<button class="chat-proposal-accept" type="button" onclick="reviewChatProposal('${jsAttr(esc(p.toolId))}')">${esc(t('chat.proposalReview'))}</button>`}
      </div>
    </div>`;
  }

  const exists = !!findProfileInTree(state.tree, p.profileKey);
  const q = p.profile?.questions?.length ?? 0;
  const r = p.profile?.routes?.length ?? 0;
  const c = p.testSuite?.cases?.length ?? (exists ? null : 0);
  return `<div class="chat-proposal${applied ? ' is-applied' : ''}">
    <div class="chat-proposal-head">
      <div class="chat-proposal-title">
        <span class="mono">${esc(p.profileKey)}</span>
        ${exists ? '' : `<span class="chat-proposal-new">${esc(t('chat.proposalNew'))}</span>`}
      </div>
      <span class="chat-proposal-tag">${esc(t('chat.proposal'))}</span>
    </div>
    <div class="chat-proposal-body">
      ${p.text ? `<div class="chat-proposal-summary">${esc(p.text)}</div>` : ''}
      <div class="chat-proposal-meta">questions ${q} · routes ${r}${c == null ? '' : ' · tests ' + c}</div>
    </div>
    <div class="chat-proposal-actions">
      ${applied
        ? `<div class="chat-proposal-done"><svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3.5 8.5l3 3 6-7"></path></svg>${esc(t('chat.proposalApplied'))}</div>`
        : `<button class="chat-proposal-accept" type="button" onclick="reviewChatProposal('${jsAttr(esc(p.toolId))}')">${esc(t('chat.proposalReview'))}</button>`}
    </div>
  </div>`;
}

function lastAssistant() {
  let m = chat.messages[chat.messages.length - 1];
  if (!m || m.role !== 'assistant') {
    m = { role: 'assistant', segments: [], pending: true, at: new Date() };
    chat.messages.push(m);
  }
  return m;
}

function toolTarget(name, input) {
  if (!input || typeof input !== 'object') return '';
  if (input.path) return fileBaseName(input.path);
  return input.pipelineKey || input.profileKey || input.profileId || input.folder || input.template || '';
}

/* ---------- Sending ---------- */
// The portable export dialog (pipeline.js) is plain DOM; read its state from there.
function portableDialogContext() {
  const el = document.getElementById('pipelinePortableModal');
  if (!el || el.classList.contains('hidden')) return null;
  const mode = el.querySelector('input[name="portableMode"]:checked')?.value || 'full';
  const chk = id => !!el.querySelector('#' + id)?.checked;
  return `mode=${mode}; includeTests=${chk('portableTests')}; includeSampleInput=${chk('portableSample')}; createZip=${chk('portableZip')}`;
}

function editorContext() {
  const direct = chatEl('chatDirect').checked;
  const pCtx = window.chatPipelineBridge?.getContext?.() || null;
  const tryKindEl = document.getElementById('playContextKind');
  const tryTextEl = document.getElementById('playContextText');
  // On Home nothing is open: what was selected on the other screens counts only while it has unsaved edits.
  const onHome = state.view === 'home';
  const noProfile = !state.doc || (onHome && !state.dirty);
  const noPipeline = onHome && !pCtx?.dirty;
  return {
    view: state.view || 'profile',
    profileTab: state.profileMode || 'try',
    selectedKey: noProfile ? null : state.selectedKey,
    originPipelineKey: state.view === 'profile' ? state.pipelineOrigin?.key : undefined,
    referencingPipelines: state.view === 'profile' && state.doc && window.pipelineUsageKnown?.()
      ? pipelinesUsingProfile(state.selectedKey).map(d => d.pipelineKey) : undefined,
    dirty: !!(state.doc && state.dirty),
    profile: !noProfile && (state.dirty || (direct && state.view !== 'pipeline')) ? state.doc.profile : undefined,
    testSuite: !noProfile && (state.dirty || (direct && state.view !== 'pipeline')) ? state.doc.testSuite : undefined,
    tryContextKind: tryKindEl?.value || 'text',
    tryContextText: onHome ? '' : tryTextEl?.value ?? '',
    pipelineKey: noPipeline ? null : pCtx?.pipelineKey || null,
    pipelineDirty: !!pCtx?.dirty,
    pipeline: !noPipeline && pCtx?.pipeline && (pCtx.dirty || !pCtx.pipelineKey || (direct && state.view === 'pipeline')) ? pCtx.pipeline : undefined,
    pipelineSelection: noPipeline ? null : pCtx?.selection || null,
    pipelineScriptDependencies: pCtx?.scriptDependencies || null,
    pipelineInputCheck: noPipeline ? null : pCtx?.inputCheck || null,
    portableExportOpen: !!portableDialogContext(),
    portableExportOptions: portableDialogContext() || undefined,
    reviewContext: window.reviewChatContext?.() || undefined,
    useContext: window.useChatContext?.() || undefined,
    homeContext: window.homeChatContext?.() || undefined,
    connectorContext: window.connectorChatContext?.() || undefined,
    workContext: window[state.view + 'ChatContext'] && ['ask', 'learn', 'guard'].includes(state.view) ? window[state.view + 'ChatContext']() || undefined : undefined,
    versionContext: window.versionChatContext?.() || undefined,
    mcpContext: window.mcpChatContext?.() || undefined,
    decisionProvider: state.providerSettings?.provider || null,
    jevDefaultModel: state.providerSettings?.jevDefaultModel || null,
    openAiDefaultModel: state.providerSettings?.openAiDefaultModel || null,
    foundryDefaultDeployment: state.providerSettings?.foundryDefaultDeployment || null,
    testsSummary: (state.profileMode === 'tests' && typeof window.testsSummaryForChat === 'function') ? window.testsSummaryForChat() : null
  };
}

/* The AI service can fail for reasons the user cannot see; the same request usually goes through the second time. */
function resendChatMessage() {
  const last = chat.messages.filter(m => m.role === 'user').pop();
  if (!last || chat.running) return;
  chat.attachments = [...(last.attachments || []), ...chat.attachments];
  chatEl('chatInput').value = last.text;
  sendChatMessage();
}
window.resendChatMessage = resendChatMessage;

async function sendChatMessage(textOverride) {
  if (chat.running) { showToast(t('chat.busy'), true); return; }
  const input = chatEl('chatInput');
  let text = (textOverride ?? input.value).trim();
  const attachments = textOverride == null ? chat.attachments.filter(a => a.path) : [];
  if (textOverride == null && chat.attachments.some(a => a.uploading)) { showToast(t('chat.attachUploading'), true); return; }
  if (!text && attachments.length) text = t('chat.attachDefaultMessage');
  if (!text) return;
  const b = currentBackend();
  if (!b) return;
  input.value = '';
  if (textOverride == null) { chat.attachments = []; renderChatAttachments(); }
  autoSizeChatInput();
  chat.view = 'chat';
  renderChatView();
  if (!chat.messages.length) chat.origin = state.view;
  chat.messages.push({ role: 'user', text, attachments: attachments.map(a => ({ name: a.name, size: a.size, path: a.path })) });
  const assistant = { role: 'assistant', segments: [], pending: true };
  chat.messages.push(assistant);
  renderChatMessages();

  const ac = new AbortController();
  chat.running = ac;
  chat.run = { startedAt: Date.now(), lastAt: Date.now(), lastType: '', lastLabel: '', assistant };
  clearInterval(chatRunTimer);
  chatRunTimer = setInterval(updateChatRunStatus, 1000);
  setChatRunning(true);
  const body = {
    chatId: chat.chatId,
    backend: b.id,
    direct: chatEl('chatDirect').checked,
    allowLiveTests: chatEl('chatDirect').checked && chatEl('chatAllowLive').checked,
    model: selectedModel() || null,
    effort: chatEl('chatEffort').value || null,
    message: text,
    lang: getLang(),
    editor: editorContext(),
    attachments: attachments.map(a => ({ name: a.name, path: a.path, size: a.size }))
  };
  chatEl('chatAllowLive').checked = false;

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
    chat.run = null;
    clearInterval(chatRunTimer);
    setChatRunning(false);
    renderChatMessages();
    renderChatStatus();
  }
}

// Returns true when the turn is over.
function handleChatEvent(assistant, ev) {
  if (chat.run) {
    chat.run.lastAt = Date.now();
    chat.run.lastType = ev.type;
    const known = ['text', 'tool', 'toolResult', 'proposal', 'session'];
    chat.run.lastLabel = t('chat.run.ev.' + (known.includes(ev.type) ? ev.type : 'other')) + (ev.tool ? ': ' + toolLabel(ev.tool) : '');
  }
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
      assistant.segments.push({ type: 'tool', id: ev.toolId, name: ev.tool, target: toolTarget(ev.tool, ev.input), startedAt: Date.now() });
      break;
    case 'toolResult': {
      const seg = assistant.segments.find(s => s.type === 'tool' && s.id === ev.toolId);
      updateChatToolResult(seg, ev);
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
  // Streamed text arrives in many tiny deltas; rebuilding every message's markdown for each one freezes the page.
  if (ev.type === 'text') scheduleChatRender();
  else { cancelScheduledChatRender(); renderChatMessages(); }
  return false;
}

let chatRenderTimer = null;
function scheduleChatRender() {
  if (chatRenderTimer !== null) return;
  chatRenderTimer = setTimeout(() => { chatRenderTimer = null; renderChatMessages(); }, 100);
}
function cancelScheduledChatRender() {
  if (chatRenderTimer === null) return;
  clearTimeout(chatRenderTimer);
  chatRenderTimer = null;
}

function stopChat() {
  chat.running?.abort();
}

function setChatRunning(running) {
  chatEl('chatSendBtn').classList.toggle('hidden', running);
  chatEl('chatStopBtn').classList.toggle('hidden', !running);
  chatEl('chatDirect').disabled = running;
  chatEl('chatAllowLive').disabled = running;
  chatEl('chatBackend').disabled = running;
  chatEl('chatModel').disabled = running;
  chatEl('chatEffort').disabled = running;
}

function newChat() {
  if (chat.running) { showToast(t('chat.busy'), true); return; }
  chat.sessionSeq++;
  chat.logSeq++;
  chat.chatId = null;
  chat.origin = '';
  window.homeSessionChanged?.();
  chatEl('chatAllowLive').checked = false;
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

/** Opens the chat with a request for the user to finish and send. Text already typed there is kept. */
function askChat(message) {
  toggleChat(true);
  const input = chatEl('chatInput');
  if (!input.value.trim()) {
    input.value = message;
    autoSizeChatInput();
  }
  setTimeout(() => input.setSelectionRange(input.value.length, input.value.length), 60);
}

/* ---------- Applying a proposal ---------- */
function cloneJson(v) { return v == null ? v : JSON.parse(JSON.stringify(v)); }

async function reviewChatProposal(toolId) {
  const p = chat.proposals.get(toolId);
  if (!p) return;
  if (window.takeProposalInUse?.(p)) return;
  const kind = proposalKindOf(p);
  const popup = getTopOpenModal();
  if (popup?.hasAttribute('data-chat-modal') && kind !== 'file'
      && (kind !== 'pipeline' || p.pipelineKey !== window.chatPipelineBridge?.getContext()?.pipelineKey)) {
    // A different target must not inherit an open editor's action path.
    closeModal(popup.id);
  }

  if (kind === 'questions') {
    await takeQuestionsProposal(p);
    return;
  }
  if (kind === 'pipeline') {
    await reviewPipelineProposal(p);
    return;
  }
  if (kind === 'tryInput') {
    await reviewTryInputProposal(p);
    return;
  }
  if (kind === 'file') {
    await reviewFileProposal(p);
    return;
  }

  const key = p.profileKey;
  const exists = !!findProfileInTree(state.tree, key);

  // Switch to profile view and bring the target into the editor first (asks about unsaved edits when switching).
  if (state.view !== 'profile') {
    // The two editors are independent. Keep the pipeline draft mounted while reviewing the profile.
    showView('profile');
    syncHash();
  }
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

  const fullDiff = () => openConfirmModal(t('chat.proposalTitle', { key }), '', () => { closeChatReview(); applyChatProposal(p, proposedSuite, isNewDoc); }, {
    html: `<div class="json-diff-intro">${esc(t('chat.proposalIntro'))}</div><div class="json-diff">${buildLineDiff(before, after)}</div>`,
    wide: true,
    okLabel: t('chat.proposalApply'),
    okVariant: 'primary'
  });
  if (isNewDoc) {
    const original = state.doc;
    const snapshot = JSON.stringify(original);
    return showChatReview(p, null, JSON.parse(after),
      () => state.view === 'profile' && state.doc === original && JSON.stringify(state.doc) === snapshot,
      () => applyChatProposal(p, proposedSuite, true), fullDiff);
  }
  showChatReview(p, JSON.parse(before), JSON.parse(after),
      () => state.view === 'profile' && state.selectedKey === key && !!state.doc
        && JSON.stringify({ profile: state.doc.profile, testSuite: state.doc.testSuite ?? null }, null, 2) === before,
      () => applyChatProposal(p, proposedSuite, isNewDoc), fullDiff);
}

async function reviewPipelineProposal(p) {
  window.showPipelineSide?.('edit'); // The review points at the steps in the editor.
  const key = p.pipelineKey;
  await window.ensurePipelineList?.();
  const exists = !!window.chatPipelineBridge?.exists?.(key);

  if (state.view !== 'pipeline') {
    // Proposals for both are applied first and saved afterwards, so the profile draft stays.
    const ok = await navigateTo('pipeline', exists ? key : '', '', { keepProfileDraft: true });
    if (ok === false) return;
  }
  const curKey = window.chatPipelineBridge?.getContext?.()?.pipelineKey || '';
  if (exists && curKey !== key) {
    const ok = await window.openPipelineView?.(key);
    if (ok === false || window.chatPipelineBridge?.getContext?.()?.pipelineKey !== key) return;
  } else if (!exists && curKey && curKey !== key) {
    if (!(await window.confirmLeavePipeline?.())) return;
  }

  const curCtx = window.chatPipelineBridge?.getContext?.();
  const isNew = !exists && curCtx?.pipelineKey !== key;
  const before = isNew ? '' : JSON.stringify(curCtx?.pipeline ?? null, null, 2);
  const after = JSON.stringify(p.pipeline, null, 2);
  if (before === after) { showToast(t('chat.proposalNoChange')); return; }

  const fullDiff = () => openConfirmModal(t('chat.proposalPipelineTitle', { key }), '', () => { closeChatReview(); applyPipelineProposal(p, isNew); }, {
    html: `<div class="json-diff-intro">${esc(t('chat.proposalPipelineIntro'))}</div><div class="json-diff">${buildLineDiff(before, after)}</div>`,
    wide: true,
    okLabel: t('chat.proposalApply'),
    okVariant: 'primary'
  });
  if (isNew) {
    const snapshot = JSON.stringify(curCtx?.pipeline);
    return showChatReview(p, null, JSON.parse(after),
      () => state.view === 'pipeline' && JSON.stringify(window.chatPipelineBridge?.getContext?.()?.pipeline) === snapshot,
      () => applyPipelineProposal(p, true), fullDiff);
  }
  showChatReview(p, JSON.parse(before), JSON.parse(after),
      () => {
        const current = window.chatPipelineBridge?.getContext?.();
        return state.view === 'pipeline' && current?.pipelineKey === key && JSON.stringify(current.pipeline, null, 2) === before;
      },
      () => applyPipelineProposal(p, isNew), fullDiff);
}

function applyPipelineProposal(p, isNew, partial = false) {
  window.chatPipelineBridge?.applyProposal?.(p.pipelineKey, p.pipeline, isNew);
  if (!partial) chat.appliedProposals.add(p.toolId);
  renderChatMessages();
  renderChatContext();
  showToast(t('chat.proposalApplied'));
}

async function reviewTryInputProposal(p) {
  const targetKey = p.profileKey && findProfileInTree(state.tree, p.profileKey) ? p.profileKey : '';
  if (state.view !== 'profile' || (targetKey && state.selectedKey !== targetKey)) {
    const ok = await navigateTo('profile', targetKey);
    if (ok === false) return;
  }
  switchMode('try');
  const curKind = document.getElementById('playContextKind')?.value || 'text';
  const curText = document.getElementById('playContextText')?.value ?? '';
  const nextKind = p.contextKind === 'json' ? 'json' : 'text';
  const nextText = p.contextText ?? '';
  const before = `[${curKind}]\n${curText}`;
  const after = `[${nextKind}]\n${nextText}`;
  if (before === after) { showToast(t('chat.proposalNoChange')); return; }

  const fullDiff = () => openConfirmModal(t('chat.proposalTryTitle'), '', () => { closeChatReview(); applyTryInputProposal(p, nextKind, nextText); }, {
    html: `<div class="json-diff-intro">${esc(t('chat.proposalTryIntro'))}</div><div class="json-diff">${buildLineDiff(before, after)}</div>`,
    wide: true,
    okLabel: t('chat.proposalApplyTry'),
    okVariant: 'primary'
  });
  const reviewedKey = state.selectedKey;
  showChatReview(p, { contextKind: curKind, contextText: curText }, { contextKind: nextKind, contextText: nextText },
      () => state.view === 'profile' && state.selectedKey === reviewedKey
        && chatEl('playContextKind').value === curKind && chatEl('playContextText').value === curText,
      () => applyTryInputProposal(p, nextKind, nextText), fullDiff);
}

function applyTryInputProposal(p, nextKind, nextText, partial = false) {
  const kindEl = document.getElementById('playContextKind');
  const textEl = document.getElementById('playContextText');
  if (kindEl) kindEl.value = nextKind;
  if (textEl) textEl.value = nextText;
  if (typeof playInputChanged === 'function') playInputChanged();
  if (!partial) chat.appliedProposals.add(p.toolId);
  renderChatMessages();
  renderChatContext();
  showToast(t('chat.proposalAppliedTry'));
}

function applyChatProposal(p, suite, isNewDoc, partial = false) {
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
  if (partial) state.lastSuiteResult = null;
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
  if (!partial) autoRunTests();
  if (!partial) chat.appliedProposals.add(p.toolId);
  renderChatMessages();
  renderChatContext();
  showToast(t('chat.proposalApplied'));
}

/* ---------- File proposals ---------- */
function fileBaseName(path) {
  const s = String(path || '');
  return s.split(/[\\/]/).filter(Boolean).pop() || s;
}

function fileProposalRequest(p) {
  return {
    chatId: chat.chatId,
    path: p.filePath,
    content: p.copyFrom || p.fileEdits?.length ? null : (p.fileContent ?? ''),
    edits: p.fileEdits?.length ? p.fileEdits : null,
    copyFrom: p.copyFrom || null
  };
}

function formatBytes(n) {
  if (n == null) return '-';
  return n >= 1048576 ? `${(n / 1048576).toFixed(1)} MB` : n >= 1024 ? `${(n / 1024).toFixed(1)} KB` : `${n} B`;
}

// The diff is built from the file as it is on disk now; the write is refused if the file changes after this review.
async function reviewFileProposal(p) {
  let plan;
  try {
    plan = await api('/api/chat/files/preview', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(fileProposalRequest(p)) });
  } catch (e) {
    showToast(t('chat.failed', { msg: e.message }), true);
    return;
  }
  if (plan.error) { showToast(t('chat.fileCannotApply', { msg: plan.error }), true); return; }

  const intro = t(plan.exists ? 'chat.fileIntroOverwrite' : 'chat.fileIntroCreate', { path: plan.path });
  let body;
  if (plan.binary || plan.before == null && plan.after == null) {
    body = `<div class="chat-file-binary">
      ${plan.copyFrom ? `<div>${esc(t('chat.fileCopyFrom'))}: <span class="mono">${esc(plan.copyFrom)}</span></div>` : ''}
      <div>${esc(t('chat.fileCopyTo'))}: <span class="mono">${esc(plan.path)}</span></div>
      <div>${esc(t('chat.fileSize'))}: ${plan.exists ? `${esc(formatBytes(plan.beforeSize))} → ` : ''}${esc(formatBytes(plan.afterSize))}</div>
    </div>`;
  } else {
    if ((plan.before ?? '') === (plan.after ?? '') && plan.exists) { showToast(t('chat.proposalNoChange')); return; }
    body = `<div class="json-diff">${buildLineDiff(plan.before ?? '', plan.after ?? '')}</div>`;
  }
  const warnings = (plan.warnings || []).filter(w => !/^Outside the workspace/.test(w));
  const outside = plan.outside
    ? `<label class="chat-file-outside"><input type="checkbox" id="chatFileOutsideConfirm"><span>${esc(t('chat.fileOutsideConfirm', { path: plan.path }))}</span></label>`
    : '';
  const meta = plan.encoding ? `<div class="chat-proposal-meta">${esc(plan.encoding)}</div>` : '';

  openConfirmModal(t(plan.exists ? 'chat.fileTitleOverwrite' : 'chat.fileTitleCreate', { name: plan.displayPath || fileBaseName(plan.path) }), '',
    () => applyFileProposal(p, plan), {
      html: `<div class="json-diff-intro">${esc(intro)}</div>${body}${meta}${warnings.length ? `<ul class="chat-file-warnings">${warnings.map(w => `<li>${esc(w)}</li>`).join('')}</ul>` : ''}${outside}`,
      wide: true,
      okLabel: t(plan.exists ? 'chat.fileApplyOverwrite' : 'chat.fileApplyCreate'),
      okVariant: plan.exists || plan.outside ? 'danger' : 'primary'
    });
}

async function applyFileProposal(p, plan) {
  const confirmOutside = !!document.getElementById('chatFileOutsideConfirm')?.checked;
  if (plan.outside && !confirmOutside) { showToast(t('chat.fileOutsideRequired'), true); return; }
  const res = await fetch('/api/chat/files/apply', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ ...fileProposalRequest(p), expectedSha256: plan.currentSha256 || '', confirmOutside })
  });
  const result = await res.json().catch(() => ({}));
  if (!res.ok || !result.ok) {
    showToast(res.status === 409 ? t('chat.fileConflict') : t('chat.fileCannotApply', { msg: result.error || `HTTP ${res.status}` }), true);
    return;
  }
  chat.appliedProposals.add(p.toolId);
  renderChatMessages();
  if (state.view === 'connectors') window.openConnectorsView?.();
  showToast(t(result.created ? 'chat.fileCreated' : 'chat.fileSaved', { path: result.displayPath || result.path }));
}

/* ---------- Attachments ---------- */
function attachmentChip(a, idx) {
  const removable = typeof idx === 'number';
  const err = a.error ? ` title="${esc(a.error)}"` : (a.path ? ` title="${esc(a.path)}"` : '');
  return `<span class="chat-attach-chip${a.uploading ? ' is-uploading' : ''}"${err}>
    <svg viewBox="0 0 16 16" width="12" height="12" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><path d="M9.5 1.5H4a1 1 0 00-1 1v11a1 1 0 001 1h8a1 1 0 001-1V5z"></path><path d="M9.5 1.5V5H13"></path></svg>
    <span class="chat-attach-name">${esc(a.name)}</span>
    <span class="chat-attach-size">${a.uploading ? esc(t('chat.attachUploadingShort')) : a.error ? '⚠' : esc(formatBytes(a.size))}</span>
    ${removable ? `<button type="button" aria-label="${esc(t('chat.attachRemove'))}" title="${esc(t('chat.attachRemove'))}" onclick="removeChatAttachment(${idx})">✕</button>` : ''}
  </span>`;
}

function renderChatAttachments() {
  const box = chatEl('chatAttachments');
  if (!box) return;
  box.classList.toggle('hidden', !chat.attachments.length);
  box.innerHTML = chat.attachments.map((a, i) => attachmentChip(a, i)).join('');
  renderChatContext();
  window.renderHome?.();
}

function removeChatAttachment(idx) {
  chat.attachments.splice(idx, 1);
  renderChatAttachments();
}
window.removeChatAttachment = removeChatAttachment;

async function addChatFiles(files) {
  for (const file of Array.from(files || [])) {
    const item = { name: file.name, size: file.size, uploading: true };
    chat.attachments.push(item);
    renderChatAttachments();
    try {
      if (file.size > 20 * 1024 * 1024) throw new Error(t('chat.attachTooLarge'));
      const res = await fetch(`/api/chat/attachments?name=${encodeURIComponent(file.name)}`, { method: 'POST', headers: { 'Content-Type': 'application/octet-stream' }, body: file });
      const data = await res.json().catch(() => ({}));
      if (!res.ok) throw new Error(data.error || `HTTP ${res.status}`);
      Object.assign(item, { name: data.name, size: data.size, path: data.path, uploading: false });
    } catch (e) {
      chat.attachments.splice(chat.attachments.indexOf(item), 1);
      showToast(t('chat.attachFailed', { name: file.name, msg: e.message }), true);
    }
    renderChatAttachments();
  }
}

function onChatFilesPicked(input) {
  addChatFiles(input.files);
  input.value = '';
}
window.onChatFilesPicked = onChatFilesPicked;

/* ---------- Past chats ---------- */
function renderChatView() {
  closeChatReview();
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
        <button class="chat-session-main" type="button" onclick="openChatSession('${jsAttr(esc(s.chatId))}')">
          <span class="chat-session-title">${esc(s.title || s.chatId)}</span>
          <span class="chat-session-meta">${esc(formatHistoryTime(s.updatedAt))} · ${esc(s.backend)}${s.model ? ' · ' + esc(s.model) : ''} · ${esc(t('chat.sessionTurns', { turns: s.turns }))}</span>
        </button>
        <button class="icon-btn" type="button" title="${esc(t('chat.deleteSession'))}" aria-label="${esc(t('chat.deleteSession'))}" onclick="deleteChatSession('${jsAttr(esc(s.chatId))}', ${esc(JSON.stringify(s.title || s.chatId))})">✕</button>
      </div>`).join('');
  } catch (e) {
    box.innerHTML = `<div class="chat-notice is-error">${esc(e.message)}</div>`;
  }
}

async function openChatSession(chatId) {
  if (chat.running) { showToast(t('chat.busy'), true); return; }
  const seq = ++chat.sessionSeq;
  try {
    const res = await api(`/api/chat/sessions/${encodeURIComponent(chatId)}`);
    if (seq !== chat.sessionSeq || chat.running) return;
    chat.chatId = chatId;
    chat.origin = '';
    window.homeSessionChanged?.();
    chat.messages = [];
    chat.proposals.clear();
    chat.lastModel = null;
    chat.turnCost = null;
    chatEl('chatAllowLive').checked = false;
    chat.totalCost = res.summary.costUsd || 0;
    let assistant = null;
    const tools = new Map();
    for (const e of res.entries) {
      switch (e.kind) {
        case 'user':
          chat.messages.push({ role: 'user', text: e.text, attachments: e.attachments || [] });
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
          updateChatToolResult(seg, e);
          break;
        }
        case 'proposal': {
          const p = {
            toolId: e.toolId,
            proposalKind: e.proposalKind,
            profileKey: e.profileKey,
            text: e.text,
            profile: e.profile,
            testSuite: e.testSuite,
            pipelineKey: e.pipelineKey,
            pipeline: e.pipeline,
            contextKind: e.contextKind,
            contextText: e.contextText,
            filePath: e.filePath,
            fileContent: e.fileContent,
            fileEdits: e.fileEdits,
            copyFrom: e.copyFrom,
            question: e.question
          };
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
      if (seq !== chat.sessionSeq || chat.running) return;
    }
    chat.messages.push({ role: 'notice', text: t('chat.resumed') });
    chat.view = 'chat';
    renderChatView();
    renderChatMessages();
    renderChatStatus();
  } catch (e) {
    if (seq === chat.sessionSeq) showToast(e.message, true);
  }
}

function deleteChatSession(chatId, title) {
  openConfirmModal(t('chat.deleteSessionTitle', { title: title.length > 40 ? title.slice(0, 40) + '…' : title }), t('chat.deleteSessionMessage', { title }), async () => {
    await api(`/api/chat/sessions/${encodeURIComponent(chatId)}`, { method: 'DELETE' });
    if (chat.chatId === chatId) newChat();
    chat.view = 'chat';
    await showChatSessions();
  }, { destructive: true });
}

/* ---------- Log ---------- */
async function showChatLog(raw) {
  const seq = ++chat.logSeq;
  if (typeof raw === 'boolean') chat.logRaw = raw;
  else chat.view = chat.view === 'log' ? 'chat' : 'log';
  renderChatView();
  if (chat.view !== 'log') return;
  const chatId = chat.chatId;
  chatEl('chatLogConvBtn').classList.toggle('active', !chat.logRaw);
  chatEl('chatLogRawBtn').classList.toggle('active', chat.logRaw);
  const pre = chatEl('chatLogText');
  try {
    const folder = await api('/api/chat/log-folder');
    if (seq !== chat.logSeq || chat.view !== 'log') return;
    chatEl('chatLogFolder').textContent = t('chat.logFolder', { path: folder.path });
  } catch { /* folder hint is optional */ }
  if (seq !== chat.logSeq || chat.view !== 'log') return;
  if (!chatId) { pre.textContent = t('chat.logEmpty'); return; }
  try {
    const res = await fetch(`/api/chat/sessions/${encodeURIComponent(chatId)}/log?raw=${chat.logRaw}`);
    const text = res.ok ? prettyChatLog(await res.text(), chat.logRaw) : t('chat.logEmpty');
    if (seq !== chat.logSeq || chat.view !== 'log' || chat.chatId !== chatId) return;
    pre.textContent = text;
  } catch (e) {
    if (seq !== chat.logSeq || chat.view !== 'log' || chat.chatId !== chatId) return;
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

/* ---------- Available tools modal ---------- */
const CHAT_TOOL_CATEGORY_ORDER = ['profile', 'pipeline', 'file', 'guide'];

async function openChatToolsModal() {
  const modal = chatEl('chatToolsModal');
  if (!modal) return;
  const filterInput = chatEl('chatToolsFilter');
  if (filterInput) filterInput.value = '';
  modal.classList.remove('hidden');

  if (!chat.toolsCatalog) {
    const listEl = chatEl('chatToolsList');
    if (listEl) listEl.innerHTML = `<div class="chat-notice">${esc(t('chat.toolsLoading'))}</div>`;
    try {
      const items = await api('/api/chat/tools');
      chat.toolsCatalog = Array.isArray(items) ? items : [];
    } catch (e) {
      if (listEl) listEl.innerHTML = `<div class="chat-notice is-error">${esc(t('chat.failed', { msg: e.message }))}</div>`;
      return;
    }
  }
  renderChatToolsModal();
}
window.openChatToolsModal = openChatToolsModal;

function chatToolDescription(name) {
  const key = `chat.toolDesc.${name}`;
  const desc = t(key);
  if (desc !== key) return desc;
  const fallback = toolLabel(name);
  return fallback === name ? '' : fallback;
}

function renderChatToolsModal() {
  const listEl = chatEl('chatToolsList');
  if (!listEl || !Array.isArray(chat.toolsCatalog)) return;
  const q = (chatEl('chatToolsFilter')?.value || '').trim().toLowerCase();

  const direct = chatEl('chatDirect').checked;
  const catalog = direct ? chat.toolsCatalog.filter(tool => tool.direct) : chat.toolsCatalog;
  chatEl('chatToolsModal').querySelector('.chat-tools-intro').textContent = t(direct ? 'chat.directTools' : 'chat.toolsSubtitle');
  const filtered = catalog.filter(tool => {
    if (!q) return true;
    const desc = chatToolDescription(tool.name).toLowerCase();
    const catKey = `chat.toolsCat.${tool.category}`;
    const catLabel = (t(catKey) === catKey ? tool.category : t(catKey)).toLowerCase();
    const accKey = `chat.toolsAccess.${tool.access}`;
    const accLabel = (t(accKey) === accKey ? tool.access : t(accKey)).toLowerCase();
    return tool.name.toLowerCase().includes(q) || desc.includes(q) || catLabel.includes(q) || accLabel.includes(q);
  });

  const countEl = chatEl('chatToolsCount');
  if (countEl) {
    countEl.textContent = q
      ? t('chat.toolsCountFiltered', { shown: filtered.length, total: catalog.length })
      : t('chat.toolsCount', { count: catalog.length });
  }

  if (!filtered.length) {
    listEl.innerHTML = `<div class="chat-notice">${esc(t('chat.toolsEmpty'))}</div>`;
    return;
  }

  const groups = new Map();
  for (const tool of filtered) {
    const cat = tool.category || 'other';
    if (!groups.has(cat)) groups.set(cat, []);
    groups.get(cat).push(tool);
  }
  const orderedCats = Array.from(groups.keys()).sort((a, b) => {
    const ia = CHAT_TOOL_CATEGORY_ORDER.indexOf(a);
    const ib = CHAT_TOOL_CATEGORY_ORDER.indexOf(b);
    return (ia === -1 ? 99 : ia) - (ib === -1 ? 99 : ib);
  });

  listEl.innerHTML = orderedCats.map(cat => {
    const catKey = `chat.toolsCat.${cat}`;
    const catLabel = t(catKey) === catKey ? cat : t(catKey);
    const rows = groups.get(cat).map(tool => {
      const acc = tool.access || 'read';
      const accKey = `chat.toolsAccess.${acc}`;
      const accLabel = t(accKey) === accKey ? acc : t(accKey);
      const desc = chatToolDescription(tool.name);
      return `<div class="chat-tools-item">
        <div class="chat-tools-item-head">
          <code class="chat-tools-name">${esc(tool.name)}</code>
          <span class="chat-tools-badge is-${esc(acc)}">${esc(accLabel)}</span>
        </div>
        ${desc ? `<div class="chat-tools-desc">${esc(desc)}</div>` : ''}
      </div>`;
    }).join('');
    return `<section class="chat-tools-group">
      <h4 class="chat-tools-group-title">${esc(catLabel)} <span class="chat-tools-group-count">${groups.get(cat).length}</span></h4>
      <div class="chat-tools-group-items">${rows}</div>
    </section>`;
  }).join('');
}
window.renderChatToolsModal = renderChatToolsModal;

/* ---------- Slash commands (UI Stacks mention-prompt style) ---------- */
const chatSlashState = { open: false, activeIdx: 0, items: [] };

function getChatSlashCommands() {
  const ja = (document.documentElement.lang || '').startsWith('ja') || (typeof currentLang !== 'undefined' && currentLang === 'ja');
  return [
    {
      cmd: '/new',
      desc: ja ? '新しい判定プロファイルをゼロから作成' : 'Draft a new decision profile from scratch',
      prompt: ja ? '新しい判定プロファイルを作成してください。対象業務: ' : 'Create a new decision profile for: ',
      icon: '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round"><path d="M8 3v10M3 8h10"></path></svg>'
    },
    {
      cmd: '/tests',
      desc: ja ? '現在のプロファイルに境界ケースの単体テストを追加' : 'Add edge-case unit tests for the current profile',
      prompt: ja ? '現在のプロファイルに対して、境界値や迷いやすいケースを含む単体テストを追加してください。' : 'Add unit test cases covering boundary and ambiguous cases for the current profile.',
      icon: '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><path d="M3 4h10M3 8h7M3 12h5M11.5 10.5l1.5 1.5 2-2.5"></path></svg>'
    },
    {
      cmd: '/review',
      desc: ja ? '設問・しきい値・ルートの改善案を提案' : 'Review questions, thresholds, and routes for improvements',
      prompt: ja ? '現在のプロファイルの設問設計・しきい値・ルート優先順をレビューして改善案を提案してください。' : 'Review the current profile questions, threshold, and route order, and propose improvements.',
      icon: '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><path d="M8 2l1.6 3.6L13.5 7l-3.9 1.4L8 12l-1.6-3.6L2.5 7l3.9-1.4z"></path></svg>'
    },
    {
      cmd: '/route',
      desc: ja ? '新しい分岐ルートや複合条件 (AND/OR) を追加' : 'Add a new route or compound AND/OR condition',
      prompt: ja ? '現在のプロファイルに新しい分岐ルートを追加してください。条件: ' : 'Add a new route to the current profile with condition: ',
      icon: '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><circle cx="4" cy="4" r="1.5"></circle><circle cx="12" cy="4" r="1.5"></circle><circle cx="12" cy="12" r="1.5"></circle><path d="M5.5 4h5M4 5.5v4.5a2 2 0 002 2h4.5"></path></svg>'
    },
    {
      cmd: '/pipeline',
      desc: ja ? '開いているパイプラインの入力・前処理・後続処理を編集' : 'Edit the open pipeline input, preprocess script, or post-actions',
      prompt: ja ? '開いているパイプラインを編集してください。変更内容: ' : 'Edit the open pipeline to: ',
      icon: '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><rect x="2" y="3" width="3.5" height="3" rx="0.8"></rect><rect x="6.5" y="6.5" width="3.5" height="3" rx="0.8"></rect><rect x="11" y="10" width="3.5" height="3" rx="0.8"></rect><path d="M5.5 4.5h2v2M10 8h2v2"></path></svg>'
    },
    {
      cmd: '/try',
      desc: ja ? '「試す」タブ用のサンプル入力を作成してセット' : 'Draft sample input for the Try tab',
      prompt: ja ? '現在のプロファイルを試すためのサンプル入力を作って「試す」タブに提案してください。想定ケース: ' : 'Create sample input for the Try tab of the current profile for case: ',
      icon: '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><polygon points="4,3 13,8 4,13"></polygon></svg>'
    },
    {
      cmd: '/explain',
      desc: ja ? '現在の判定ロジックをわかりやすく説明' : 'Explain how the current decision profile evaluates inputs',
      prompt: ja ? '現在のプロファイルの判定ロジックと各ルートの条件をわかりやすく説明してください。' : 'Explain the current decision profile logic and route conditions clearly.',
      icon: '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round"><circle cx="8" cy="8" r="6"></circle><path d="M8 7.5v3.5M8 5h.01"></path></svg>'
    }
  ];
}

function closeChatSlashMenu() {
  chatSlashState.open = false;
  chatEl('chatSlashMenu')?.classList.add('hidden');
  chatEl('chatSlashBtn')?.classList.remove('is-open');
}

function renderChatSlashMenu(filterText = '') {
  const menu = chatEl('chatSlashMenu');
  if (!menu) return;
  const q = filterText.toLowerCase();
  const list = getChatSlashCommands().filter(c => !q || c.cmd.includes(q) || c.desc.toLowerCase().includes(q));
  chatSlashState.items = list;
  if (!list.length) { closeChatSlashMenu(); return; }
  if (chatSlashState.activeIdx >= list.length) chatSlashState.activeIdx = 0;
  chatSlashState.open = true;
  chatEl('chatSlashBtn')?.classList.add('is-open');
  menu.classList.remove('hidden');
  menu.innerHTML = `<div class="chat-slash-head">Commands</div>` +
    list.map((c, i) => `<button type="button" class="chat-slash-item${i === chatSlashState.activeIdx ? ' is-active' : ''}" role="option" aria-selected="${i === chatSlashState.activeIdx}" onmousedown="event.preventDefault(); pickChatSlashCommand(${i})">
      <span class="chat-slash-ico" aria-hidden="true">${c.icon}</span>
      <span class="chat-slash-copy"><span class="chat-slash-cmd">${esc(c.cmd)}</span><span class="chat-slash-desc">${esc(c.desc)}</span></span>
      <span class="chat-slash-enter" aria-hidden="true">↵</span>
    </button>`).join('') +
    `<div class="chat-slash-foot">↑↓ move · ↵ pick · esc close</div>`;
}

function toggleChatSlashMenu() {
  if (chatSlashState.open) { closeChatSlashMenu(); return; }
  chatSlashState.activeIdx = 0;
  renderChatSlashMenu('');
  chatEl('chatInput')?.focus();
}
window.toggleChatSlashMenu = toggleChatSlashMenu;

function pickChatSlashCommand(idx) {
  const item = chatSlashState.items[idx];
  if (!item) return;
  const input = chatEl('chatInput');
  input.value = item.prompt;
  closeChatSlashMenu();
  autoSizeChatInput();
  input.focus();
  input.setSelectionRange(input.value.length, input.value.length);
}
window.pickChatSlashCommand = pickChatSlashCommand;

/* ---------- Wiring ---------- */
function renderChatUi() {
  if (!chatEl('chatDrawer')) return;
  if (chat.backends.length) renderModelOptions();
  renderChatContext();
  renderChatStatus();
  renderChatMessages();
  if (!chatEl('chatToolsModal')?.classList.contains('hidden')) renderChatToolsModal();
}
window.renderChatUi = renderChatUi;

document.addEventListener('keydown', e => {
  const ctrl = e.ctrlKey || e.metaKey;
  if (ctrl && !e.shiftKey && e.key.toLowerCase() === 'j') {
    e.preventDefault();
    toggleChat();
  } else if (e.key === 'Escape' && !e.isComposing && !e.defaultPrevented && chat.open && document.activeElement?.closest('#chatDrawer')) {
    if (chatSlashState.open) { closeChatSlashMenu(); return; }
    toggleChat(false);
  }
});

document.addEventListener('DOMContentLoaded', () => {
  const direct = chatEl('chatDirect');
  function updateDirectOptions() {
    chatEl('chatDirectOptions').hidden = !direct.checked;
    chatEl('chatAllowLive').checked = false;
  }
  direct.checked = localStorage.getItem('decision.chat.direct') !== 'false';
  updateDirectOptions();
  direct.addEventListener('change', () => {
    localStorage.setItem('decision.chat.direct', String(direct.checked));
    updateDirectOptions();
  });

  const input = chatEl('chatInput');
  if (!input) return;
  input.addEventListener('input', () => {
    autoSizeChatInput();
    const val = input.value;
    if (val.startsWith('/') && !val.includes('\n') && !val.includes(' ')) {
      chatSlashState.activeIdx = 0;
      renderChatSlashMenu(val);
    } else if (chatSlashState.open) {
      closeChatSlashMenu();
    }
  });
  input.addEventListener('keydown', e => {
    if (chatSlashState.open && !isImeComposing(e)) {
      if (e.key === 'ArrowDown') {
        e.preventDefault();
        chatSlashState.activeIdx = (chatSlashState.activeIdx + 1) % chatSlashState.items.length;
        renderChatSlashMenu(input.value.startsWith('/') ? input.value : '');
        return;
      }
      if (e.key === 'ArrowUp') {
        e.preventDefault();
        chatSlashState.activeIdx = (chatSlashState.activeIdx - 1 + chatSlashState.items.length) % chatSlashState.items.length;
        renderChatSlashMenu(input.value.startsWith('/') ? input.value : '');
        return;
      }
      if ((e.key === 'Enter' || e.key === 'Tab') && !e.ctrlKey && !e.metaKey) {
        e.preventDefault();
        pickChatSlashCommand(chatSlashState.activeIdx);
        return;
      }
      if (e.key === 'Escape') {
        e.preventDefault();
        closeChatSlashMenu();
        return;
      }
    }
    if (e.key === 'Enter' && (e.ctrlKey || e.metaKey) && !isImeComposing(e)) {
      e.preventDefault();
      e.stopPropagation();
      closeChatSlashMenu();
      sendChatMessage();
    }
  });
  input.addEventListener('blur', () => setTimeout(closeChatSlashMenu, 120));
  chatEl('chatModelCustom').addEventListener('change', () => onChatModelChange());
  // Keep the context chip in step with the editor and pipeline screen.
  const dirtyBadge = document.getElementById('dirtyBadge');
  if (dirtyBadge) new MutationObserver(renderChatContext).observe(dirtyBadge, { attributes: true, attributeFilter: ['class'] });
  const pipeDirtyBadge = document.getElementById('pipelineDirtyBadge');
  if (pipeDirtyBadge) new MutationObserver(renderChatContext).observe(pipeDirtyBadge, { attributes: true, attributeFilter: ['class'] });
  const crumb = document.getElementById('headerBreadcrumb');
  if (crumb) new MutationObserver(renderChatContext).observe(crumb, { childList: true, characterData: true, subtree: true });

  // Files dropped on the drawer or pasted into the input become attachments.
  const drawer = chatEl('chatDrawer');
  if (drawer) {
    let depth = 0;
    const hasFiles = e => Array.from(e.dataTransfer?.types || []).includes('Files');
    drawer.addEventListener('dragenter', e => { if (!hasFiles(e)) return; e.preventDefault(); depth++; drawer.classList.add('is-dragover'); });
    drawer.addEventListener('dragover', e => { if (hasFiles(e)) e.preventDefault(); });
    drawer.addEventListener('dragleave', () => { depth = Math.max(0, depth - 1); if (!depth) drawer.classList.remove('is-dragover'); });
    drawer.addEventListener('drop', e => {
      if (!hasFiles(e)) return;
      e.preventDefault();
      depth = 0;
      drawer.classList.remove('is-dragover');
      addChatFiles(e.dataTransfer.files);
    });
  }
  input.addEventListener('paste', e => {
    const files = e.clipboardData?.files;
    if (files?.length) { e.preventDefault(); addChatFiles(files); }
  });

  initChatResizer();
});

function initChatResizer() {
  const handle = chatEl('chatResizer');
  if (!handle) return;
  const KEY = 'decision.chat.width';
  const maxWidth = () => Math.max(300, Math.min(820, window.innerWidth - 260));
  const clamp = px => Math.round(Math.max(300, Math.min(maxWidth(), px)));
  const apply = px => {
    const w = clamp(px);
    document.documentElement.style.setProperty('--chat-width', `${w}px`);
    handle.setAttribute('aria-valuemin', '300');
    handle.setAttribute('aria-valuemax', String(Math.round(maxWidth())));
    handle.setAttribute('aria-valuenow', String(w));
    return w;
  };
  try {
    const saved = Number(localStorage.getItem(KEY));
    if (saved >= 300) apply(saved);
    else {
      const current = parseInt(getComputedStyle(document.documentElement).getPropertyValue('--chat-width'), 10);
      handle.setAttribute('aria-valuenow', String(Number.isFinite(current) && current >= 300 ? clamp(current) : 380));
    }
  } catch { /* ignore */ }

  let dragging = false;
  handle.addEventListener('pointerdown', e => {
    if (e.button !== 0) return;
    dragging = true;
    handle.setPointerCapture(e.pointerId);
    document.documentElement.classList.add('chat-resizing');
    e.preventDefault();
  });
  handle.addEventListener('pointermove', e => {
    if (!dragging) return;
    apply(window.innerWidth - e.clientX);
  });
  const end = e => {
    if (!dragging) return;
    dragging = false;
    document.documentElement.classList.remove('chat-resizing');
    try {
      const w = apply(window.innerWidth - e.clientX);
      localStorage.setItem(KEY, String(w));
    } catch { /* ignore */ }
  };
  handle.addEventListener('pointerup', end);
  handle.addEventListener('pointercancel', end);
  handle.addEventListener('keydown', e => {
    if (window.isImeComposing?.(e)) return;
    const drawer = chatEl('chatDrawer');
    const current = drawer ? drawer.getBoundingClientRect().width : (parseInt(getComputedStyle(document.documentElement).getPropertyValue('--chat-width'), 10) || 380);
    let next = null;
    if (e.key === 'ArrowLeft') next = current + 16;
    else if (e.key === 'ArrowRight') next = current - 16;
    else if (e.key === 'Home') next = 300;
    else if (e.key === 'End') next = maxWidth();
    if (next === null) return;
    e.preventDefault();
    try {
      const w = apply(next);
      localStorage.setItem(KEY, String(w));
    } catch { /* ignore */ }
  });
  handle.addEventListener('dblclick', () => {
    document.documentElement.style.removeProperty('--chat-width');
    handle.removeAttribute('aria-valuenow');
    try { localStorage.removeItem(KEY); } catch { /* ignore */ }
  });
}
