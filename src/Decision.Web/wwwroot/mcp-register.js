/* "MCP / CLI integration": puts this app into the .mcp.json of a project folder. The change is shown first; only the button writes it. */
(() => {
  const FOLDER_KEY = 'ds.mcpFolder';
  const el = id => document.getElementById(id);
  const reg = { plan: null, folder: '', remove: false, busy: false };
  const folder = () => el('mcpRegFolder').value.trim();
  const statusKey = { new: 'mcpReg.new', add: 'mcpReg.add', update: 'mcpReg.update', same: 'mcpReg.same', remove: 'mcpReg.removing', absent: 'mcpReg.absent' };

  function render() {
    const p = reg.plan, box = el('mcpRegResult');
    for (const id of ['mcpRegCheck', 'mcpRegRemove', 'mcpRegFolder']) el(id).disabled = reg.busy;
    box.classList.toggle('hidden', !p);
    if (p?.problem) {
      box.innerHTML = `<p class="form-error" role="alert">${esc(t('mcpReg.err.' + p.problem, { file: p.file, detail: p.detail || '' }))}</p>`;
    } else if (p?.written) {
      box.innerHTML = reg.remove ? `<p role="status">${esc(t('mcpReg.removed', { file: p.file }))}</p>`
        : `<p role="status"><b>${esc(t('mcpReg.done', { file: p.file }))}</b></p><ul class="small"><li>${esc(t('mcpReg.nextClaude'))}</li><li>${esc(t('mcpReg.nextCopilot'))}</li></ul>`;
    } else if (p) {
      const change = p.before !== p.after;
      box.innerHTML = `<p role="status">${esc(t(statusKey[p.status], { file: p.file, n: p.otherServers }))}</p>`
        + (change ? `<div class="json-diff code-pre" style="max-height:220px;overflow:auto;">${buildLineDiff(p.before.replace(/\r\n/g, '\n'), p.after.replace(/\r\n/g, '\n'))}</div>`
          + (reg.remove ? '' : `<p class="muted small">${esc(t('mcpReg.note'))}</p>`)
          + `<button id="mcpRegApply" class="btn ${reg.remove ? 'btn-danger' : 'btn-primary'} btn-sm" type="button"${reg.busy ? ' disabled' : ''}>${esc(t(reg.remove ? 'mcpReg.applyRemove' : 'mcpReg.apply'))}</button>` : '');
      el('mcpRegApply')?.addEventListener('click', () => send(true));
    } else box.innerHTML = '';
    window.renderChatContext?.();
  }

  async function send(apply) {
    if (reg.busy) return;
    const at = apply ? reg.folder : folder();
    if (!at) return el('mcpRegFolder').focus();
    reg.folder = at;
    reg.busy = true;
    render();
    try {
      reg.plan = await api('/api/mcp/register' + (apply ? '' : '/preview'), {
        method: 'POST', body: JSON.stringify({ folder: at, remove: reg.remove, token: apply ? reg.plan.token : null })
      });
      if (reg.plan.written) try { localStorage.setItem(FOLDER_KEY, at); } catch { /* storage may be blocked */ }
    } catch (e) {
      reg.plan = { problem: 'io', file: at, detail: e.message };
    } finally {
      reg.busy = false;
      render();
    }
  }

  function check(remove) {
    reg.remove = remove;
    return send(false);
  }

  async function browse() {
    try {
      const path = await desktopRequest('pickFolder', { initial: folder(), title: t('mcpReg.pickTitle') });
      if (!path) return;
      el('mcpRegFolder').value = path;
      await check(false);
    } catch (e) {
      showToast(t('toast.openFolderFailed', { msg: e.message }), true);
    }
  }

  el('mcpRegForm').addEventListener('submit', e => { e.preventDefault(); check(false); });
  el('mcpRegRemove').addEventListener('click', () => check(true));
  el('mcpRegBrowse').addEventListener('click', browse);
  // What was reviewed belongs to the folder it was reviewed for.
  el('mcpRegFolder').addEventListener('input', () => { if (reg.plan) { reg.plan = null; render(); } });

  window.resetMcpRegister = () => {
    if (reg.busy) return;
    reg.plan = null;
    try { el('mcpRegFolder').value ||= localStorage.getItem(FOLDER_KEY) || ''; } catch { /* storage may be blocked */ }
    render();
  };
  window.renderMcpRegister = render;
  window.mcpChatContext = () => {
    if (el('mcpModal').classList.contains('hidden')) return null;
    const p = reg.plan;
    return `project folder=${folder() || '(empty)'}` + (p ? `; file=${p.file}; ` + (p.problem ? `problem=${p.problem} ${p.detail || ''}`
      : p.written ? (reg.remove ? 'removed' : 'registered') : `reviewing, not written yet: ${p.status}`) : '; nothing checked yet');
  };
})();
