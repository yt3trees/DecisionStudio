/* Decision Studio — Connectors screen: what can be used, where it is used, and adding it to a pipeline. */
(() => {
  const $ = id => document.getElementById(id);
  const con = { directory: '', connectors: [], errors: [], loaded: false, failed: '', open: new Set(), pick: null, seq: 0 };
  const text = (obj, field) => (currentLang === 'ja' && obj[field + 'Ja']) || obj[field] || '';
  const nameOf = c => text(c, 'name') || c.id;
  const has = (c, side) => (c.kinds || []).some(k => String(k).toLowerCase() === side);
  const isBuiltIn = c => c.engine === 'builtin';
  const find = id => con.connectors.find(c => c.id === id);

  const svg = path => '<svg viewBox="0 0 20 20" width="18" height="18" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">' + path + '</svg>';
  const ICONS = {
    excel: svg('<rect x="3" y="3.5" width="14" height="13" rx="2"></rect><path d="M3 8h14M3 12.2h14M8 3.5v13"></path>'),
    teams: svg('<path d="M4 4.5h12a1.5 1.5 0 011.5 1.5v6.5A1.5 1.5 0 0116 14H9.5L6 17v-3H4a1.5 1.5 0 01-1.5-1.5V6A1.5 1.5 0 014 4.5z"></path><path d="M6.5 8h7M6.5 10.8h4"></path>'),
    slack: svg('<path d="M8 3L6.5 17M13.5 3L12 17M3.5 7.5h13.5M3 12.5h13.5"></path>'),
    sqlserver: svg('<ellipse cx="10" cy="5" rx="6" ry="2.3"></ellipse><path d="M4 5v10c0 1.3 2.7 2.3 6 2.3s6-1 6-2.3V5M4 10c0 1.3 2.7 2.3 6 2.3s6-1 6-2.3"></path>'),
    github: svg('<circle cx="6" cy="4.5" r="2"></circle><circle cx="6" cy="15.5" r="2"></circle><circle cx="14" cy="7" r="2"></circle><path d="M6 6.5v7M14 9c0 3-4 2.5-7 4.8"></path>'),
    jira: svg('<rect x="3.5" y="3.5" width="13" height="13" rx="2"></rect><path d="M6.8 10.2l2.2 2.2 4.4-4.8"></path>'),
    outlook: svg('<rect x="2.5" y="4.5" width="15" height="11" rx="1.8"></rect><path d="M3 6l7 5 7-5"></path>'),
    custom: svg('<path d="M7.5 3v4M12.5 3v4M5 7h10v3a5 5 0 01-10 0zM10 15v2.5"></path>')
  };

  async function load() {
    const seq = ++con.seq;
    try {
      const [res] = await Promise.all([api('/api/connectors'), window.ensurePipelineList()]);
      if (seq !== con.seq) return;
      Object.assign(con, { directory: res.directory || '', connectors: res.connectors || [], errors: res.errors || [], failed: '', loaded: true });
    } catch (e) {
      if (seq !== con.seq) return;
      Object.assign(con, { failed: e.message, loaded: true });
    }
    render();
  }

  function usesHtml(c) {
    const uses = window.pipelinesUsingConnector(c.id);
    if (!uses.length) return '<p class="con-none">' + esc(t('con.unused')) + '</p>';
    const key = 'uses:' + c.id;
    return '<details class="con-more" data-more="' + esc(key) + '"' + (con.open.has(key) ? ' open' : '') + '><summary>' + esc(t('con.uses', { n: uses.length })) + '</summary><ul class="con-uses">'
      + uses.map(u => '<li><button type="button" data-open-pipeline="' + esc(u.key) + '"><span>' + esc(u.name) + '</span><span>'
        + esc([u.input && t('con.kind.input'), u.output && t('con.kind.output')].filter(Boolean).join(' · ')) + '</span></button></li>').join('') + '</ul></details>';
  }

  function settingsHtml(c) {
    if (!c.settings?.length) return '';
    const key = 'settings:' + c.id;
    return '<details class="con-more" data-more="' + esc(key) + '"' + (con.open.has(key) ? ' open' : '') + '><summary>' + esc(t('con.settings', { n: c.settings.length })) + '</summary><ul class="con-settings">'
      + c.settings.map(s => {
        const notes = [s.required && !s.default ? t('pipe.connectorRequired') : '', s.for && c.kinds.length > 1 ? t('con.only.' + s.for) : ''].filter(Boolean);
        const desc = text(s, 'description');
        return '<li>' + esc(text(s, 'label') || s.name) + ' <code>' + esc(s.name) + '</code>'
          + (notes.length || desc ? '<p>' + esc([...notes, desc].filter(Boolean).join(' · ')) + '</p>' : '') + '</li>';
      }).join('') + '</ul></details>';
  }

  function cardHtml(c) {
    const kinds = ['input', 'output'].filter(k => has(c, k));
    return '<article class="con-card" data-connector="' + esc(c.id) + '"><header class="con-card-head"><span class="con-icon">' + (isBuiltIn(c) && ICONS[c.id] || ICONS.custom) + '</span>'
      + '<div><h3>' + esc(nameOf(c)) + '</h3><code>' + esc(c.id) + '</code></div></header>'
      + '<div class="con-kinds">' + kinds.map(k => '<span class="kit-chip" data-tone="muted">' + esc(t('con.kind.' + k)) + '</span>').join('') + '</div>'
      + '<p class="con-desc">' + esc(text(c, 'description')) + '</p>'
      + '<div class="con-actions">' + kinds.map(k => '<button type="button" class="btn btn-default btn-sm" data-add="' + k + '" data-id="' + esc(c.id) + '">' + esc(t('con.add.' + k)) + '</button>').join('') + '</div>'
      + usesHtml(c) + settingsHtml(c) + '</article>';
  }

  const groupHtml = (title, items, extra = '') => '<div class="con-group"><h2>' + esc(title) + '</h2>' + extra + '</div>'
    + (items.length ? '<div class="con-grid">' + items.map(cardHtml).join('') + '</div>' : '');

  function render() {
    if (state.view !== 'connectors') return;
    const host = $('connectorList');
    window.renderChatContext?.();
    if (!con.loaded) { host.innerHTML = '<div class="rev-empty"><p>' + esc(t('con.loading')) + '</p></div>'; return; }
    if (con.failed) {
      host.innerHTML = '<div class="con-problem" role="alert"><strong>' + esc(t('con.failed')) + '</strong><ul><li>' + esc(con.failed) + '</li></ul><button type="button" class="btn btn-default btn-sm" data-act="reload">' + esc(t('con.retry')) + '</button></div>';
      return;
    }
    const problems = con.errors.length ? '<div class="con-problem" role="alert"><strong>' + esc(t('con.errors')) + '</strong><ul>' + con.errors.map(e => '<li>' + esc(e) + '</li>').join('')
      + '</ul><button type="button" class="btn btn-default btn-sm" data-act="fix">' + esc(t('con.fix')) + '</button></div>' : '';
    const custom = con.connectors.filter(c => !isBuiltIn(c));
    host.innerHTML = groupHtml(t('con.builtin'), con.connectors.filter(isBuiltIn))
      + groupHtml(t('con.custom'), custom, '<code>' + esc(con.directory) + '</code>') + problems
      + '<div class="con-custom"><p><strong>' + esc(t('con.makeTitle')) + '</strong>' + esc(t('con.makeBody')) + '</p><button type="button" class="btn btn-default" data-act="make">' + esc(t('con.make')) + '</button></div>';
  }

  /** Puts a request in the chat box for the user to finish and send. */
  function askChat(message) {
    toggleChat(true);
    const input = $('chatInput');
    if (!input.value.trim()) {
      input.value = message;
      autoSizeChatInput();
    }
    setTimeout(() => input.setSelectionRange(input.value.length, input.value.length), 60);
  }

  /* ---------- Add to a pipeline ---------- */
  async function openPicker(side, id) {
    con.pick = { side, id };
    try { await window.ensurePipelineList(); } catch (e) { showToast(e.message, true); return; }
    $('connectorPickTitle').textContent = t('con.pickTitle.' + side, { name: nameOf(find(id)) });
    $('connectorPickLead').textContent = t('con.pickLead.' + side);
    $('connectorPickSearch').value = '';
    renderPicker();
    $('connectorPickModal').classList.remove('hidden');
    $('connectorPickSearch').focus();
  }

  const SOURCES = { files: 'pipe.srcFiles', script: 'pipe.srcScript', 'previous-run': 'pipe.srcPrev' };
  const inputOf = p => p.sourceType === 'connector' ? (find(p.connectorId) ? nameOf(find(p.connectorId)) : p.connectorId || t('pipe.actConnector')) : t(SOURCES[p.sourceType] || 'pipe.srcFolder');

  function renderPicker() {
    const { side } = con.pick;
    const q = $('connectorPickSearch').value.trim().toLowerCase();
    const rows = window.connectorTargets().filter(p => !q || (p.name + ' ' + p.key).toLowerCase().includes(q));
    $('connectorPickList').innerHTML = rows.length ? rows.map(p => '<button type="button" class="con-pick-row" data-key="' + esc(p.key) + '"><strong>' + esc(p.name) + '</strong><span>'
      + esc(p.key) + (side === 'input' ? ' · ' + esc(t('con.currentInput', { name: inputOf(p) })) : '') + '</span></button>').join('')
      : '<div class="rev-empty"><p>' + esc(t(q ? 'con.noMatch' : 'con.noPipelines')) + '</p></div>';
  }

  async function pick(key) {
    const { side, id } = con.pick;
    const connector = find(id);
    closeModal('connectorPickModal');
    if (await window.addConnectorToPipeline(side, id, key)) showToast(t('con.added.' + side, { name: nameOf(connector) }));
  }

  window.openConnectorsView = () => { render(); load(); };
  window.connectorChatContext = () => {
    if (state.view !== 'connectors' || !con.loaded) return null;
    const list = con.connectors.map(c => c.id + ' (' + (isBuiltIn(c) ? 'built-in' : 'custom') + '; ' + c.kinds.join('+') + '; used by ' + window.pipelinesUsingConnector(c.id).length + ')').join(', ');
    return 'available: ' + list + (con.errors.length ? '; cannot load: ' + con.errors.join(' | ') : '');
  };

  /* ---------- Wiring ---------- */
  $('connectorList').addEventListener('click', e => {
    const b = e.target.closest('button');
    if (!b) return;
    if (b.dataset.add) openPicker(b.dataset.add, b.dataset.id);
    else if (b.dataset.openPipeline) navigateTo('pipeline', b.dataset.openPipeline);
    else if (b.dataset.act === 'reload') load();
    else if (b.dataset.act === 'make') askChat(t('con.makePrompt'));
    else if (b.dataset.act === 'fix') askChat(t('con.fixPrompt') + '\n' + con.errors.map(x => '- ' + x).join('\n'));
  });
  // "toggle" does not bubble, so listen while it is captured.
  $('connectorList').addEventListener('toggle', e => {
    const key = e.target.dataset?.more;
    if (key) con.open[e.target.open ? 'add' : 'delete'](key);
  }, true);
  $('connectorReload').addEventListener('click', async () => { await window.reloadPipelineList(); load(); });
  $('connectorPickSearch').addEventListener('input', renderPicker);
  $('connectorPickSearch').addEventListener('keydown', e => {
    if (e.key === 'ArrowDown') { e.preventDefault(); $('connectorPickList').querySelector('button')?.focus(); }
  });
  $('connectorPickList').addEventListener('keydown', e => {
    const step = { ArrowDown: 'nextElementSibling', ArrowUp: 'previousElementSibling' }[e.key];
    if (!step) return;
    e.preventDefault();
    (document.activeElement[step] || (e.key === 'ArrowUp' ? $('connectorPickSearch') : null))?.focus();
  });
  $('connectorPickList').addEventListener('click', e => { const row = e.target.closest('[data-key]'); if (row) pick(row.dataset.key); });
  $('connectorPickNew').addEventListener('click', () => pick(''));

  const setLanguageBase = window.setLanguage;
  window.setLanguage = (...args) => { const r = setLanguageBase(...args); render(); return r; };
  if (state.view === 'connectors') window.openConnectorsView();
})();
