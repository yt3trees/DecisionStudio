/* Decision Studio — taking files from the user and asking before rows are sent. Used by Home, Ask in bulk and From past decisions. */
(() => {
  const MAX_BYTES = 50 * 1024 * 1024;
  let pending = null; // What another screen handed to the one being opened: { view, files, text, sample, questions }

  const base64 = file => new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result).split(',', 2)[1] || '');
    reader.onerror = () => reject(reader.error);
    reader.readAsDataURL(file);
  });

  /** [{ name, data }] as the API takes them (data is base64), or null when nothing usable was given. Tells the user what was left out. */
  async function readFiles(list) {
    const files = [...(list || [])], read = [], unread = [];
    let total = 0;
    for (const f of files) {
      total += f.size;
      if (total > MAX_BYTES) { showToast(t('hand.tooBig', { name: f.name }), true); return null; }
      try { read.push({ name: f.name, data: await base64(f) }); } catch { unread.push(f.name); } // A folder, or a file another program holds.
    }
    if (unread.length) showToast(t('hand.unread', { name: unread.join(', ') }), true);
    return read.length ? read : null;
  }

  /** Files dropped on el go to onFiles(FileList). */
  function dropZone(el, onFiles) {
    let depth = 0;
    const has = e => [...(e.dataTransfer?.types || [])].includes('Files');
    el.addEventListener('dragenter', e => { if (!has(e)) return; e.preventDefault(); depth++; el.classList.add('is-drop-target'); });
    el.addEventListener('dragover', e => { if (has(e)) e.preventDefault(); });
    el.addEventListener('dragleave', () => { depth = Math.max(0, depth - 1); if (!depth) el.classList.remove('is-drop-target'); });
    el.addEventListener('drop', e => {
      if (!has(e)) return;
      e.preventDefault();
      e.stopPropagation();
      depth = 0;
      el.classList.remove('is-drop-target');
      onFiles(e.dataTransfer.files);
    });
  }

  let activePicker = null;
  function pickFiles(onFiles, accept = '') {
    activePicker?.remove();
    const input = document.createElement('input');
    input.type = 'file';
    input.multiple = true;
    input.accept = accept;
    input.style.display = 'none';
    const cleanup = () => { input.remove(); if (activePicker === input) activePicker = null; };
    input.addEventListener('change', () => {
      const picked = input.files?.length ? [...input.files] : [];
      cleanup();
      if (picked.length) onFiles(picked);
    });
    input.addEventListener('cancel', cleanup);
    document.body.appendChild(input);
    activePicker = input;
    input.click();
  }

  /** Opens view ("ask" or "learn") with something to start from: files (File list), text, sample (path under samples/), questions (texts). */
  async function open(view, what) {
    pending = { view, ...what };
    if (await navigateTo(view)) return true;
    pending = null;
    return false;
  }

  /** The opened screen takes what was handed to it, once. */
  function take(view) {
    const mine = pending?.view === view ? pending : null;
    if (mine) pending = null;
    return mine;
  }

  /** The AI that writes text (questions, criteria): the one chosen in the chat. Null when none can be used. */
  async function writingAi() {
    if (!chat.backends.length) await loadChatBackends();
    const b = currentBackend();
    return b?.available && (b.id === 'claude' || b.id === 'copilot') ? { engine: b.id, model: selectedModel() === 'auto' ? '' : selectedModel() || '' } : null;
  }

  const duration = ms => ms < 90_000 ? t('send.sec', { n: Math.max(1, Math.round(ms / 1000)) }) : t('send.min', { n: Math.round(ms / 60_000) });

  /** How much goes and how long it takes, in the same words wherever it is asked. */
  const sendFacts = ({ count, estimateMs = null, docs = false }) => ({
    what: t(docs ? 'send.docs' : 'send.rows', { n: count.toLocaleString() }),
    time: estimateMs == null ? t('send.timeUnknown') : t('send.timeAbout', { time: duration(estimateMs) })
  });

  /**
   * Asks before rows leave this PC. "Ask in bulk" asks the same in the bar above its table instead. Resolves to the ticked column names, or null when the user backs out.
   * columns: [{ name, sample, personal, on }]; estimateMs: null until the speed is known; docs: the rows are documents.
   */
  function confirmSend({ engine, count, columns, estimateMs = null, docs = false }) {
    return new Promise(resolve => {
      const rawName = t('send.engine.' + (engine || state.providerSettings?.provider || 'copilot'));
      const to = t('send.judgeSuffix', { name: rawName });
      const facts = sendFacts({ count, estimateMs, docs });
      const html = `<dl class="send-facts"><dt>${esc(t('send.to'))}</dt><dd>${esc(to)}</dd>
          <dt>${esc(t('send.what'))}</dt><dd>${esc(facts.what)}</dd>
          <dt>${esc(t('send.time'))}</dt><dd>${esc(facts.time)}</dd></dl>
        <p>${esc(t('send.columns'))}</p>
        <ul class="send-columns">${columns.map((c, i) => `<li><label><input type="checkbox" data-send="${i}" ${c.on === false ? '' : 'checked'}><b>${esc(c.name)}</b><small>${esc(c.sample || '')}</small>${c.personal ? `<em>${esc(t('send.personal'))}</em>` : '<span></span>'}</label></li>`).join('')}</ul>
        <p class="send-problem" role="alert"></p>`;
      const box = document.getElementById('confirmModalMessage');
      const chosen = () => [...box.querySelectorAll('[data-send]:checked')].map(x => columns[+x.dataset.send].name);
      openConfirmModal(t('send.title'), '', () => resolve(chosen()), { html, okLabel: t('send.ok'), okVariant: 'primary', wide: true, onCancel: () => resolve(null) });
      const ok = document.getElementById('confirmModalOkBtn');
      const check = () => {
        ok.disabled = !chosen().length;
        box.querySelector('.send-problem').textContent = ok.disabled ? t('send.none') : '';
      };
      box.querySelector('.send-columns').addEventListener('change', check);
      check();
    });
  }

  window.handOver = { readFiles, dropZone, pickFiles, open, take, writingAi, sendFacts, confirmSend, duration };
})();
