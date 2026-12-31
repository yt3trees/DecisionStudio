/* Decision Studio — AI watch screen: whether Claude Code is watched, what happened today, and what is always stopped.
   Only the person turns it on or off; the AI chat can read what is here and nothing more. */
(() => {
  const FOLDER_KEY = 'ds.guardFolder';
  const REFRESH_MS = 10000;
  const $ = id => document.getElementById(id);
  const api2 = (path, method, body) => api('/api/guard' + path, method ? { method, body: JSON.stringify(body) } : {});
  const gd = {
    status: null, failed: '', log: null, day: '', filter: '', open: new Set(),
    plan: null, asked: null, busy: false, saving: 0, tried: null, trying: false, built: '', seq: 0, saveSeq: 0, logSeq: 0
  };
  const EXAMPLES = ['git status', 'git push --force origin main', 'npm install left-pad'];
  const TONE = { pass: 'success', allow: 'success', ask: 'warn', deny: 'danger' };

  const chip = decision => `<span class="gd-tag" data-tone="${TONE[decision] || 'warn'}">${esc(t('guard.decision.' + (decision === 'allow' ? 'pass' : decision)))}</span>`;
  const ruleName = id => id?.startsWith('custom:')
    ? t('guard.rule.own') : id ? t('guard.rule.' + id) : '';
  const scopeName = target => target.scope === 'all' ? t('guard.scope.all') : target.folder;

  /* The frame is built once per language, so refreshing never takes away what is being typed. */
  function build() {
    const body = $('guardBody');
    if (gd.built === currentLang && body.firstElementChild) return;
    const kept = id => $(id)?.value ?? '';
    const scope = body.querySelector('[name=gdScope]:checked')?.value || 'project';
    const folder = kept('gdFolder') || stored();
    const command = kept('gdCommand'), tool = kept('gdTool') || 'Bash', tryFolder = kept('gdTryFolder'), own = kept('gdOwnText');
    body.innerHTML = `<div class="gd">
      <div id="gdError" class="gd-problem hidden" role="alert"></div>
      <section class="gd-card" aria-labelledby="gdStatusHead">
        <div id="gdStatus"></div>
        <form id="gdAdd" class="gd-add">
          <h3>${esc(t('guard.add.title'))}</h3>
          <div class="gd-row" role="radiogroup" aria-label="${esc(t('guard.add.where'))}">
            <label><input type="radio" name="gdScope" value="project"> ${esc(t('guard.add.project'))}</label>
            <label><input type="radio" name="gdScope" value="all"> ${esc(t('guard.scope.all'))}</label>
          </div>
          <div id="gdFolderRow" class="input-with-btn">
            <input id="gdFolder" class="input mono" autocomplete="off" spellcheck="false" placeholder="${esc(t('guard.folderPh'))}" aria-label="${esc(t('guard.add.folder'))}">
            <button id="gdBrowse" class="btn btn-default desktop-only" type="button">${esc(t('guard.browse'))}</button>
          </div>
          <button id="gdCheck" class="btn btn-primary" type="submit">${esc(t('guard.add.check'))}</button>
          <p class="muted small">${esc(t('guard.add.hint'))}</p>
        </form>
        <div id="gdPlan"></div>
      </section>

      <section class="gd-card" aria-labelledby="gdTryHead">
        <h2 id="gdTryHead">${esc(t('guard.try.title'))}</h2>
        <form id="gdTry">
          <textarea id="gdCommand" class="input mono" rows="2" spellcheck="false" aria-label="${esc(t('guard.try.command'))}" placeholder="${esc(t('guard.try.command'))}"></textarea>
          <div class="gd-row gd-examples"><span class="muted small">${esc(t('guard.try.examples'))}</span>
            ${EXAMPLES.map(x => `<button type="button" class="btn btn-default btn-sm mono" data-example="${esc(x)}">${esc(x)}</button>`).join('')}</div>
          <div class="gd-row">
            <label class="gd-field">${esc(t('guard.try.tool'))}<select id="gdTool" class="input-sm"><option value="Bash">Bash</option><option value="PowerShell">PowerShell</option></select></label>
            <label class="gd-field gd-grow">${esc(t('guard.try.folder'))}<input id="gdTryFolder" class="input-sm mono" spellcheck="false" placeholder="${esc(t('guard.try.folderPh'))}"></label>
          </div>
          <button id="gdTryRun" class="btn btn-primary" type="submit">${esc(t('guard.try.run'))}</button>
        </form>
        <div id="gdTried" aria-live="polite"></div>
      </section>

      <section class="gd-card" aria-labelledby="gdLogHead">
        <div class="gd-head"><h2 id="gdLogHead">${esc(t('guard.log.title'))}</h2>
          <select id="gdDay" class="input-sm" aria-label="${esc(t('guard.log.day'))}"></select></div>
        <div id="gdCounts" class="gd-counts" role="group" aria-label="${esc(t('guard.log.filter'))}"></div>
        <div id="gdLog"></div>
      </section>

      <section class="gd-card" aria-labelledby="gdRulesHead">
        <h2 id="gdRulesHead">${esc(t('guard.rules.title'))}</h2>
        <p class="muted small">${esc(t('guard.rules.lead'))}</p>
        <ul id="gdRules" class="gd-rules"></ul>
        <h3>${esc(t('guard.own.title'))}</h3>
        <ul id="gdOwn" class="gd-rules"></ul>
        <form id="gdOwnAdd" class="gd-row">
          <input id="gdOwnText" class="input-sm mono gd-grow" maxlength="200" spellcheck="false" placeholder="npm publish" aria-label="${esc(t('guard.own.text'))}">
          <select id="gdOwnAction" class="input-sm" aria-label="${esc(t('guard.rules.action'))}"><option value="ask">${esc(t('guard.action.ask'))}</option><option value="deny">${esc(t('guard.action.deny'))}</option></select>
          <button class="btn btn-default btn-sm" type="submit">${esc(t('guard.own.add'))}</button>
        </form>
        <p class="muted small">${esc(t('guard.own.hint'))}</p>
      </section>

      <section class="gd-card" aria-labelledby="gdSetHead">
        <h2 id="gdSetHead">${esc(t('guard.set.title'))}</h2>
        <div id="gdSettings"></div>
      </section>

      <ul class="gd-limits">
        <li>${esc(t('guard.limit.allow'))}</li>
        <li>${esc(t('guard.limit.complete'))}</li>
      </ul>
    </div>`;
    body.querySelector(`[name=gdScope][value="${scope}"]`).checked = true;
    Object.assign($('gdFolder'), { value: folder });
    $('gdCommand').value = command;
    $('gdTool').value = tool;
    $('gdTryFolder').value = tryFolder;
    $('gdOwnText').value = own;
    $('gdFolderRow').classList.toggle('hidden', scope === 'all');
    gd.built = currentLang;
  }

  function stored() {
    try { return localStorage.getItem(FOLDER_KEY) || ''; } catch { return ''; }
  }

  /* Replaces the content only when it changed, and gives the focus back to the same control. */
  function put(id, html) {
    const box = $(id);
    if (!box || box.gdHtml === html) return;
    const active = box.contains(document.activeElement) ? document.activeElement.dataset.key : null;
    box.innerHTML = html;
    box.gdHtml = html;
    if (active) box.querySelector(`[data-key="${CSS.escape(active)}"]`)?.focus({ preventScroll: true });
  }

  function renderStatus() {
    const s = gd.status;
    $('gdError').classList.toggle('hidden', !gd.failed);
    put('gdError', gd.failed ? `<p>${esc(t('guard.failed', { msg: gd.failed }))}</p><button type="button" class="btn btn-default btn-sm" data-key="retry" data-act="retry">${esc(t('guard.retry'))}</button>` : '');
    if (!s) { put('gdStatus', `<h2 id="gdStatusHead">${esc(t('guard.loading'))}</h2>`); return; }
    const on = s.watching > 0;
    const today = s.today;
    const total = today.pass + today.ask + today.deny;
    const rows = s.targets.map((x, i) => {
      const bad = x.state !== 'on' || x.hooksDisabled;
      return `<li><div class="gd-target"><strong class="mono">${esc(scopeName(x))}</strong><small class="mono muted">${esc(x.file || '')}</small>
          ${bad ? `<small class="gd-warn">${esc(t(x.hooksDisabled && x.state === 'on' ? 'guard.state.disabled' : 'guard.state.' + x.state))}</small>` : ''}</div>
        <button type="button" class="btn btn-default btn-sm" data-key="remove${i}" data-remove="${i}">${esc(t('guard.remove'))}</button></li>`;
    }).join('');
    put('gdStatus', `<div class="gd-head"><h2 id="gdStatusHead">${esc(on ? t('guard.on', { n: s.watching }) : t('guard.off'))}</h2>
        <span class="gd-tag" data-tone="${on ? 'success' : 'warn'}">${esc(t(on ? 'guard.tag.on' : 'guard.tag.off'))}</span></div>
      <p class="muted">${esc(total ? t('guard.today', { n: total, ask: today.ask, deny: today.deny }) : on ? t('guard.todayNone') : t('guard.offLead'))}</p>
      ${s.cliReady ? '' : `<p class="gd-problem">${esc(t('guard.noCli'))}</p>`}
      ${rows ? `<ul class="gd-targets">${rows}</ul>` : ''}`);
  }

  function renderPlan() {
    const p = gd.plan;
    for (const id of ['gdCheck', 'gdFolder', 'gdBrowse']) if ($(id)) $(id).disabled = gd.busy;
    if (!p) return put('gdPlan', '');
    if (p.problem) return put('gdPlan', `<p class="gd-problem" role="alert">${esc(t('guard.err.' + p.problem, { file: p.file, detail: p.detail || '' }))}</p>`);
    const remove = gd.asked.remove;
    const warn = p.hooksDisabled ? `<p class="gd-problem" role="alert">${esc(t('guard.state.disabled'))}</p>` : '';
    if (p.written) {
      return put('gdPlan', `<p class="gd-done" role="status">${esc(t(remove ? 'guard.removed' : 'guard.done', { file: p.file }))}</p>${remove ? '' : warn}`);
    }
    const change = p.before !== p.after;
    put('gdPlan', `<p role="status">${esc(t('guard.plan.' + p.status, { file: p.file }))}</p>${warn}`
      + (change ? `<div class="json-diff code-pre gd-diff" tabindex="0">${buildLineDiff(p.before.replace(/\r\n/g, '\n'), p.after.replace(/\r\n/g, '\n'))}</div>
        <div class="gd-row"><button type="button" class="btn ${remove ? 'btn-danger' : 'btn-primary'}" data-key="apply" data-act="apply"${gd.busy ? ' disabled' : ''}>${esc(t(remove ? 'guard.plan.applyRemove' : 'guard.plan.apply'))}</button>
        <button type="button" class="btn btn-default" data-key="cancel" data-act="cancel">${esc(t('guard.plan.cancel'))}</button></div>` : ''));
  }

  function renderTried() {
    for (const id of ['gdTryRun']) $(id).disabled = gd.trying;
    const v = gd.tried;
    if (gd.trying) return put('gdTried', `<p class="muted">${esc(t('guard.try.running'))}</p>`);
    if (!v) return put('gdTried', '');
    if (v.error) return put('gdTried', `<p class="gd-problem" role="alert">${esc(t('guard.failed', { msg: v.error }))}</p>`);
    put('gdTried', `<div class="gd-result" data-tone="${TONE[v.decision]}">${chip(v.decision)}
      <p>${esc(v.reason)}</p>
      <p class="muted small">${esc(t('guard.basis.' + v.basis))}${v.ruleId ? ' · ' + esc(ruleName(v.ruleId)) : ''} · ${esc(t('guard.try.notRun'))}</p></div>`);
  }

  function renderLog() {
    const log = gd.log;
    if (!log) return put('gdLog', `<p class="muted">${esc(t('guard.loading'))}</p>`);
    const days = [...new Set([localDay(), ...log.days])].sort().reverse();
    put('gdDay', days.map(d => `<option value="${esc(d)}"${d === log.date ? ' selected' : ''}>${esc(d === localDay() ? t('guard.log.today') : d)}</option>`).join(''));
    $('gdDay').value = log.date;
    put('gdCounts', ['', 'pass', 'ask', 'deny'].map(k => {
      const n = k ? log.counts[k] : log.counts.pass + log.counts.ask + log.counts.deny;
      return `<button type="button" class="gd-count" data-key="f${k}" data-filter="${k}" aria-pressed="${gd.filter === k}"${k ? ` data-tone="${TONE[k]}"` : ''}>
        <span>${esc(t(k ? 'guard.decision.' + k : 'guard.log.all'))}</span><strong>${n.toLocaleString()}</strong></button>`;
    }).join(''));
    const shown = log.entries.filter(e => !gd.filter || (e.decision === 'allow' ? 'pass' : e.decision) === gd.filter);
    if (!shown.length) {
      const why = log.entries.length ? 'guard.log.noneFiltered' : gd.status?.watching ? 'guard.log.noneYet' : 'guard.log.noneOff';
      return put('gdLog', `<p class="gd-empty">${esc(t(why))}</p>`);
    }
    put('gdLog', `<ul class="gd-ops">${shown.slice(0, 200).map(e => {
      const id = e.time + '|' + e.command;
      const open = gd.open.has(id);
      return `<li><button type="button" class="gd-op" data-key="${esc(id)}" data-entry="${esc(id)}" aria-expanded="${open}">
          <time>${esc(new Date(e.time).toLocaleTimeString(currentLang, { hour: '2-digit', minute: '2-digit' }))}</time>
          <code>${esc(e.command)}</code>${chip(e.decision)}
          ${e.decision === 'ask' || e.decision === 'deny' ? `<small>${esc(e.reason)}</small>` : ''}</button>
        ${open ? `<dl class="gd-detail">
          <dt>${esc(t('guard.detail.command'))}</dt><dd><code>${esc(e.command)}</code></dd>
          <dt>${esc(t('guard.detail.reason'))}</dt><dd>${esc(e.reason)}</dd>
          <dt>${esc(t('guard.detail.basis'))}</dt><dd>${esc(t('guard.basis.' + e.basis))}${e.ruleId ? ' · ' + esc(ruleName(e.ruleId)) : ''}</dd>
          <dt>${esc(t('guard.detail.tool'))}</dt><dd>${esc(e.tool)}</dd>
          <dt>${esc(t('guard.detail.folder'))}</dt><dd class="mono">${esc(e.folder)}</dd>
          <dt>${esc(t('guard.detail.took'))}</dt><dd>${esc(t('guard.detail.ms', { n: e.ms.toLocaleString() }))}</dd></dl>` : ''}</li>`;
    }).join('')}</ul>${shown.length > 200 ? `<p class="muted small">${esc(t('guard.log.more', { n: shown.length - 200 }))}</p>` : ''}`);
  }

  function renderRules() {
    const s = gd.status;
    if (!s) return;
    const actions = (value, key, name) => `<select class="input-sm" data-key="a${esc(key)}" data-action="${esc(key)}" aria-label="${esc(t('guard.rules.actionOf', { name }))}">
      ${['deny', 'ask'].map(a => `<option value="${a}"${a === value ? ' selected' : ''}>${esc(t('guard.action.' + a))}</option>`).join('')}</select>`;
    put('gdRules', s.rules.map(r => `<li><label><input type="checkbox" data-key="e${r.id}" data-enable="${r.id}"${r.enabled ? ' checked' : ''}> <span>${esc(t('guard.rule.' + r.id))}</span></label>${actions(r.action, r.id, t('guard.rule.' + r.id))}</li>`).join(''));
    const own = s.settings.custom;
    put('gdOwn', own.length ? own.map((c, i) => `<li><label><input type="checkbox" data-key="o${i}" data-own="${i}"${c.enabled ? ' checked' : ''}> <code>${esc(c.pattern)}</code></label>
      <span class="gd-row">${actions(c.action, 'own:' + i, c.pattern)}<button type="button" class="btn btn-default btn-sm" data-key="d${i}" data-delete="${i}">${esc(t('guard.own.delete'))}</button></span></li>`).join('')
      : `<li class="muted">${esc(t('guard.own.none'))}</li>`);
  }

  function renderSettings() {
    const s = gd.status;
    if (!s) return;
    const chosen = s.settings.profileKey;
    const options = [['', t('guard.set.auto')], ['builtin', t('guard.set.builtin')], ...s.profiles.map(p => [p.key, `${p.name} (${p.key})`])];
    if (chosen && !options.some(o => o[0] === chosen)) options.push([chosen, chosen]);
    put('gdSettings', `<label class="gd-field">${esc(t('guard.set.profile'))}
        <select id="gdProfile" class="input-sm" data-key="profile">${options.map(([v, l]) => `<option value="${esc(v)}"${v === chosen ? ' selected' : ''}>${esc(l)}</option>`).join('')}</select></label>
      ${s.effective.missing ? `<p class="gd-problem">${esc(t('guard.set.missing', { key: s.effective.key }))}</p>`
        : s.effective.builtIn ? `<p class="muted small">${esc(t('guard.set.usingBuiltin'))}</p>`
          : `<p class="muted small">${esc(t('guard.set.using', { name: s.effective.name }))} <button type="button" class="btn btn-default btn-sm" data-key="edit" data-act="edit">${esc(t('guard.set.edit'))}</button></p>`}
      <label class="gd-check"><input type="checkbox" data-key="skip" id="gdSkip"${s.settings.skipConfirm ? ' checked' : ''}> <span><strong>${esc(t('guard.set.skip'))}</strong><small>${esc(t('guard.set.skipHint'))}</small></span></label>
      <fieldset class="gd-fieldset"><legend>${esc(t('guard.set.closed'))}</legend>
        ${['leave', 'judge'].map(v => `<label class="gd-check"><input type="radio" name="gdClosed" data-key="c${v}" value="${v}"${s.settings.whenClosed === v ? ' checked' : ''}> <span><strong>${esc(t('guard.set.' + v))}</strong><small>${esc(t('guard.set.' + v + 'Hint'))}</small></span></label>`).join('')}
      </fieldset>`);
  }

  function render() {
    if (state.view !== 'guard') return;
    build();
    renderStatus();
    renderPlan();
    renderTried();
    renderLog();
    renderRules();
    renderSettings();
    window.renderChatContext?.();
  }

  const localDay = () => { const d = new Date(); return new Date(d - d.getTimezoneOffset() * 60000).toISOString().slice(0, 10); };

  async function load() {
    if (gd.saving > 0) return;
    const seq = ++gd.seq;
    const saveSeq = gd.saveSeq;
    try {
      let status = await api2('/status');
      if (seq !== gd.seq || saveSeq !== gd.saveSeq || gd.saving > 0) return;
      // Claude Code shows the reasons in the language the screen is in.
      if (status.targets.length && status.settings.language !== currentLang) {
        status = await api2('/settings', 'PUT', { language: currentLang });
        if (seq !== gd.seq || saveSeq !== gd.saveSeq || gd.saving > 0) return;
      }
      gd.status = status;
      gd.failed = '';
    } catch (e) {
      if (seq !== gd.seq || saveSeq !== gd.saveSeq || gd.saving > 0) return;
      gd.failed = e.message;
    }
    render();
  }

  async function loadLog() {
    const seq = ++gd.logSeq;
    try {
      const log = await api2('/log' + (gd.day ? '?date=' + encodeURIComponent(gd.day) : ''));
      if (seq !== gd.logSeq) return;
      gd.log = log;
    } catch (e) {
      if (seq !== gd.logSeq) return;
      gd.failed = e.message;
    }
    render();
  }

  const refresh = () => Promise.all([load(), loadLog()]);

  async function save(change) {
    const saveSeq = ++gd.saveSeq;
    gd.seq++;
    gd.saving++;
    try {
      const status = await api2('/settings', 'PUT', { ...change, language: currentLang });
      if (saveSeq !== gd.saveSeq) return;
      gd.status = status;
      gd.failed = '';
    } catch (e) {
      showToast(t('guard.failed', { msg: e.message }), true);
    } finally {
      gd.saving--;
    }
    if (saveSeq !== gd.saveSeq) return;
    // A control the person moved must show what is really saved.
    for (const id of ['gdRules', 'gdOwn', 'gdSettings']) if ($(id)) $(id).gdHtml = null;
    render();
  }

  /* Anything that lets more through is confirmed first. */
  function confirmWeaker(name, run) {
    openConfirmModal(t('guard.weaker.title'), t('guard.weaker.message', { name }), run,
      { okLabel: t('guard.weaker.ok'), destructive: true, onCancel: () => { $('gdRules').gdHtml = $('gdOwn').gdHtml = $('gdSettings').gdHtml = null; render(); } });
  }

  const savedRules = () => Object.fromEntries(gd.status.rules.map(r => [r.id, { enabled: r.enabled, action: r.action }]));

  function changeRule(id, patch, weaker) {
    const rules = savedRules();
    Object.assign(rules[id], patch);
    const run = () => save({ rules });
    if (weaker) confirmWeaker(t('guard.rule.' + id), run); else run();
  }

  function changeOwn(index, patch, weaker) {
    const custom = gd.status.settings.custom.map(c => ({ ...c }));
    const name = custom[index].pattern;
    if (patch) Object.assign(custom[index], patch); else custom.splice(index, 1);
    const run = () => save({ custom });
    if (weaker) confirmWeaker(name, run); else run();
  }

  async function register(asked, apply) {
    if (gd.busy) return;
    gd.busy = true;
    gd.asked = asked;
    renderPlan();
    try {
      const plan = await api2('/register' + (apply ? '' : '/preview'), 'POST',
        { ...asked, token: apply ? gd.plan.token : null, language: currentLang });
      gd.plan = plan;
      if (plan.written && asked.scope === 'project') try { localStorage.setItem(FOLDER_KEY, asked.folder); } catch { /* storage may be blocked */ }
    } catch (e) {
      gd.plan = { problem: 'io', file: asked.folder || '', detail: e.message };
    } finally {
      gd.busy = false;
    }
    render();
    if (gd.plan?.written) refresh();
  }

  function addAsked() {
    const scope = $('guardBody').querySelector('[name=gdScope]:checked').value;
    const folder = $('gdFolder').value.trim();
    if (scope === 'project' && !folder) { $('gdFolder').focus(); return null; }
    return { scope, folder: scope === 'all' ? null : folder, remove: false };
  }

  async function tryIt() {
    const command = $('gdCommand').value.trim();
    if (!command) return $('gdCommand').focus();
    if (gd.trying) return;
    gd.trying = true;
    gd.tried = null;
    renderTried();
    const folder = $('gdTryFolder').value.trim() || gd.status?.targets.find(x => x.folder)?.folder || '';
    try {
      gd.tried = await api2('/try', 'POST', { command, tool: $('gdTool').value, folder, mode: 'live' });
    } catch (e) {
      gd.tried = { error: e.message };
    } finally {
      gd.trying = false;
    }
    render();
  }

  const body = $('guardBody');
  body.addEventListener('submit', e => {
    e.preventDefault();
    if (e.target.id === 'gdAdd') {
      const asked = addAsked();
      if (asked) register(asked, false);
    } else if (e.target.id === 'gdTry') {
      tryIt();
    } else if (e.target.id === 'gdOwnAdd') {
      const pattern = $('gdOwnText').value.trim();
      if (!pattern || !gd.status) return $('gdOwnText').focus();
      const id = Date.now().toString(36) + Math.random().toString(36).slice(2, 6);
      save({ custom: [...gd.status.settings.custom, { id, pattern, action: $('gdOwnAction').value, enabled: true }] });
      $('gdOwnText').value = '';
    }
  });

  // Enter runs the trial, Shift+Enter makes a new line. Enter that ends a conversion is not a command.
  body.addEventListener('keydown', e => {
    if (e.target.id !== 'gdCommand' || e.key !== 'Enter' || e.shiftKey || isImeComposing(e)) return;
    e.preventDefault();
    tryIt();
  });

  body.addEventListener('click', async e => {
    const at = e.target.closest('button');
    if (!at) return;
    if (at.dataset.example) { $('gdCommand').value = at.dataset.example; tryIt(); }
    else if (at.dataset.filter !== undefined) { gd.filter = at.dataset.filter; renderLog(); }
    else if (at.dataset.entry) { gd.open[gd.open.has(at.dataset.entry) ? 'delete' : 'add'](at.dataset.entry); renderLog(); }
    else if (at.dataset.remove !== undefined) {
      const target = gd.status.targets[+at.dataset.remove];
      await register({ scope: target.scope, folder: target.folder, remove: true }, false);
      $('gdPlan').scrollIntoView({ block: 'nearest' });
    } else if (at.dataset.delete !== undefined) changeOwn(+at.dataset.delete, null, true);
    else if (at.dataset.act === 'apply') register(gd.asked, true);
    else if (at.dataset.act === 'cancel') { gd.plan = null; renderPlan(); }
    else if (at.dataset.act === 'retry') refresh();
    else if (at.dataset.act === 'edit') navigateTo('profile', gd.status.effective.key);
    else if (at.id === 'gdBrowse') {
      try {
        const path = await desktopRequest('pickFolder', { initial: $('gdFolder').value.trim(), title: t('guard.pickTitle') });
        if (path) { $('gdFolder').value = path; gd.plan = null; renderPlan(); }
      } catch (error) {
        showToast(t('toast.openFolderFailed', { msg: error.message }), true);
      }
    }
  });

  body.addEventListener('change', e => {
    const at = e.target;
    if (at.name === 'gdScope') { $('gdFolderRow').classList.toggle('hidden', at.value === 'all'); gd.plan = null; renderPlan(); }
    else if (at.id === 'gdDay') { gd.day = at.value === localDay() ? '' : at.value; gd.log = null; renderLog(); loadLog(); }
    else if (at.dataset.enable) changeRule(at.dataset.enable, { enabled: at.checked }, !at.checked);
    else if (at.dataset.own !== undefined) changeOwn(+at.dataset.own, { enabled: at.checked }, !at.checked);
    else if (at.dataset.action?.startsWith('own:')) changeOwn(+at.dataset.action.slice(4), { action: at.value }, at.value === 'ask');
    else if (at.dataset.action) changeRule(at.dataset.action, { action: at.value }, at.value === 'ask');
    else if (at.id === 'gdProfile') save({ profileKey: at.value });
    else if (at.id === 'gdSkip') {
      if (at.checked) confirmWeaker(t('guard.set.skip'), () => save({ skipConfirm: true }));
      else save({ skipConfirm: false });
    } else if (at.name === 'gdClosed') save({ whenClosed: at.value });
  });

  // What was reviewed belongs to the folder it was reviewed for.
  body.addEventListener('input', e => {
    if (e.target.id === 'gdFolder' && gd.plan) { gd.plan = null; renderPlan(); }
  });

  setInterval(() => { if (state.view === 'guard' && !document.hidden && !gd.busy && !gd.saving) refresh(); }, REFRESH_MS);
  document.addEventListener('visibilitychange', () => { if (state.view === 'guard' && !document.hidden && !gd.busy && !gd.saving) refresh(); });

  window.openGuardView = () => { render(); refresh(); };
  window.guardChatContext = () => {
    const s = gd.status;
    if (!s) return 'The screen is still loading.';
    const lines = [
      `watching=${s.watching} place(s): ${s.targets.map(x => `${scopeName(x)} [${x.state}${x.hooksDisabled ? ', all hooks disabled' : ''}]`).join('; ') || '(none)'}`,
      `today: passed=${s.today.pass} asked=${s.today.ask} stopped=${s.today.deny}`,
      `rules used: ${s.effective.key}; skip confirmation when safe=${s.settings.skipConfirm}; while the app is closed=${s.settings.whenClosed}`
    ];
    for (const e of (gd.log?.entries || []).filter(x => gd.open.has(x.time + '|' + x.command)).slice(0, 3)) {
      lines.push(`open entry: ${e.decision} by ${e.basis}${e.ruleId ? ' ' + e.ruleId : ''}: ${JSON.stringify(e.command)} (${e.reason})`);
    }
    return lines.join('\n');
  };
  window.guardChatTitle = () => gd.status ? (gd.status.watching ? t('guard.on', { n: gd.status.watching }) : t('guard.off')) : '';

  const setLanguageBase = window.setLanguage;
  window.setLanguage = (...args) => { const r = setLanguageBase(...args); if (state.view === 'guard') { render(); load(); } return r; };
  if (state.view === 'guard') window.openGuardView();
})();
