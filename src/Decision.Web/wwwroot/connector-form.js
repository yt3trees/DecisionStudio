/* The settings form of a connector (STEP 1 input and post-action). It writes the same settings JSON a person or the
   AI chat could write by hand; pipeline.js owns the pipeline and passes itself in through attach(). */
(() => {
  'use strict';

  let host = null;
  const $$ = (sel, root = document) => [...root.querySelectorAll(sel)];
  const low = v => String(v ?? '').toLowerCase();

  // Settings that say what to connect to. An output on the same system as the input follows the input's.
  const SHARED = {
    excel: ['path', 'sheet', 'headerRow'],
    sqlserver: ['server', 'database', 'user', 'password', 'trustServerCertificate'],
    github: ['repository', 'token', 'baseUrl'],
    jira: ['baseUrl', 'email', 'token'],
    outlook: ['mailbox']
  };
  const ADVANCED = {
    sqlserver: ['trustServerCertificate', 'mockRecords'],
    github: ['baseUrl', 'maxItems'],
    jira: ['extraFields', 'maxItems'],
    outlook: ['mailbox'],
    teams: ['maxItems'],
    slack: ['maxItems']
  };
  // Text a record's values can be mixed into, and settings that are one value of the record.
  const TEMPLATES = {
    github: ['title', 'body', 'labels'], jira: ['title', 'body', 'labels', 'transition'],
    outlook: ['reply'], teams: ['title', 'message', 'item'], slack: ['title', 'message', 'item']
  };
  const VALUES = { github: ['number'], jira: ['issueKey'], outlook: ['category'] };
  const TARGETS = ['number', 'issueKey'];
  // Changing one of these changes other parts of the form.
  const ORDER = ['action', 'number', 'issueKey', 'project', 'issueType', 'title', 'body', 'labels', 'transition'];
  // The form itself makes these clear; the manifest's description is for people writing JSON and for the AI chat.
  const NO_HINT = ['excel.sheet', 'github.number', 'jira.issueKey', 'jira.issueType', 'github.title', 'jira.title', 'github.body.create', 'jira.body.create', 'teams.item', 'slack.item', 'teams.message', 'slack.message'];
  const EXAMPLES = {
    jql: ['jqlOpen', 'jqlWeek', 'jqlMine'],
    query: ['sqlSelect'],
    statement: ['sqlUpdate', 'sqlInsert']
  };
  const REFRESH = ['query', 'mockRecords', 'statement', 'repository', 'baseUrl', 'extraFields'];
  const INPUT_FIELDS = {
    github: ['number', 'title', 'body', 'state', 'author', 'labels', 'assignees', 'comments', 'isPullRequest', 'createdAt', 'updatedAt', 'url'],
    jira: ['key', 'summary', 'description', 'status', 'issueType', 'priority', 'assignee', 'reporter', 'labels', 'created', 'updated', 'url'],
    outlook: ['subject', 'from', 'fromName', 'to', 'cc', 'receivedAt', 'body', 'attachments', 'unread']
  };

  const own = new WeakMap(); // per connector config: choices the settings alone cannot tell apart
  const flags = cfg => { if (!own.has(cfg)) own.set(cfg, new Set()); return own.get(cfg); };
  const opened = new Map();
  const books = new Map();
  let files = null;

  const inputCfg = () => host.pipeline()?.input?.sourceType === 'connector' ? host.pipeline().input.connector : null;
  const raw = (cfg, name) => { const v = cfg?.settings?.[name]; return v === undefined || v === null ? '' : String(v); };
  const def = (cfg, name) => String(host.find(cfg?.id)?.settings?.find(s => s.name === name)?.default ?? '');
  const val = (cfg, name) => raw(cfg, name).trim() ? raw(cfg, name) : def(cfg, name);
  const flag = (cfg, name) => low(val(cfg, name)) === 'true';

  // ---------------------------------------------------------------- the connection an output shares with the input

  const sameSystem = cfg => !!inputCfg() && low(inputCfg().id) === low(cfg?.id) && !!SHARED[low(cfg?.id)];
  const sameConnection = cfg => SHARED[low(cfg.id)].every(n => val(cfg, n).trim() === val(inputCfg(), n).trim());
  function isLinked(cfg, side) {
    if (side !== 'output' || !sameSystem(cfg) || flags(cfg).has('unlinked') || !sameConnection(cfg)) return false;
    return low(cfg.id) !== 'github' || !!val(cfg, 'token'); // reading a public repository needs no token, writing does
  }
  function copyConnection(cfg) {
    cfg.settings = cfg.settings || {};
    for (const n of SHARED[low(cfg.id)]) {
      const v = inputCfg().settings?.[n];
      if (v === undefined) delete cfg.settings[n]; else cfg.settings[n] = v;
    }
  }

  function write(cfg, patch) {
    const followers = cfg === inputCfg() ? host.outputs().filter(o => isLinked(o, 'output')) : [];
    cfg.settings = cfg.settings || {};
    for (const [name, value] of Object.entries(patch)) {
      if (value === '' || value === null || value === undefined || Number.isNaN(value)) delete cfg.settings[name];
      else cfg.settings[name] = value;
    }
    followers.forEach(copyConnection);
    host.changed();
  }

  // ---------------------------------------------------------------- workbook contents

  const bookKey = (path, sheet, row) => JSON.stringify([path.trim(), sheet, Number(row) || 0]);

  async function inspect(path, sheet, row) {
    const q = new URLSearchParams({ path: path.trim(), sheet: sheet || '', headerRow: String(Number(row) || 0) });
    try { return await api('/api/connectors/excel/inspect?' + q); } catch (e) { return { error: String(e?.message || e) }; }
  }

  /** The workbook of a config, or null while it is loading or when there is no path. */
  function book(cfg) {
    const path = val(cfg, 'path');
    if (!path.trim()) return null;
    const row = Number(val(cfg, 'headerRow')) || 1;
    const key = bookKey(path, raw(cfg, 'sheet'), row);
    const hit = books.get(key);
    if (hit) return hit === 'loading' ? null : hit;
    books.set(key, 'loading');
    inspect(path, raw(cfg, 'sheet'), row).then(data => { books.set(key, data); refresh(); host.fieldsChanged(); });
    return null;
  }

  /** A new workbook or sheet: find the headings and store the path relative when it can be. */
  async function openBook(cfg, path, sheet) {
    if (!path.trim()) { write(cfg, { path: '', sheet: '', headerRow: '' }); return refresh(); }
    write(cfg, { path, sheet });
    const data = await inspect(path, sheet, 0);
    if (raw(cfg, 'path') !== path || raw(cfg, 'sheet') !== (sheet || '')) return; // changed again meanwhile
    if (data.sheets) {
      const known = data.sheets.some(x => low(x) === low(sheet));
      write(cfg, { path: data.value || path, sheet: known ? sheet : '', headerRow: data.suggestedHeaderRow > 1 ? data.suggestedHeaderRow : '' });
    }
    refresh();
    host.fieldsChanged();
  }

  const headersOf = cfg => (book(cfg)?.columns || []).map(c => c.name);

  // ---------------------------------------------------------------- values to choose from

  const parseLines = text => String(text || '').split(/\r?\n/).filter(l => l.includes('=')).map(l => {
    const at = l.indexOf('=');
    return { name: l.slice(0, at).trim(), tpl: l.slice(at + 1).trim() };
  });
  // An emptied list keeps one unfinished line; without it the default would come back.
  const joinLines = rows => rows.length ? rows.map(r => `${r.name} = ${r.tpl}`).join('\n') : ' = ';

  /** Fields the input connector gives, known from its settings before any run. */
  function inputFields() {
    const cfg = inputCfg();
    const id = low(cfg?.id);
    if (!id) return [];
    if (id === 'excel') return headersOf(cfg);
    if (id === 'sqlserver') {
      try { return Object.keys(JSON.parse(raw(cfg, 'mockRecords') || '[]')[0] || {}); } catch { return []; }
    }
    const extra = id === 'jira' ? raw(cfg, 'extraFields').split(/[,、]/).map(x => x.trim()).filter(Boolean)
      : id === 'github' && val(cfg, 'kind') !== 'issues' && flag(cfg, 'includeDiff') ? ['diff'] : [];
    return [...(INPUT_FIELDS[id] || []), ...extra];
  }

  function valueGroups(path) {
    const v = (name, label) => ({ token: `{{${name}}}`, label });
    const groups = [{
      label: t('cf.g.result'),
      items: [v('_routeLabel', t('cf.v.routeLabel')), v('_primaryProbability', t('cf.v.probability')), v('_source', t('cf.v.source')), v('_route', t('cf.v.route'))]
    }];
    if (host.depth(path) > 1) groups[0].items.push(v('_chainedRouteLabel', t('cf.v.chained')));
    const questions = host.questions();
    if (questions.length) groups.push({ label: t('cf.g.answers'), items: questions.map(q => v('_answer.' + q.name, q.kind === 'boolean' ? t('cf.v.answerProb', { name: q.name }) : q.name)) });
    const fields = host.fields();
    if (fields.length) groups.push({ label: t('cf.g.fields'), items: fields.map(f => v(f, f)) });
    return groups;
  }

  const groupsFor = (cfg, name, path) => ['teams', 'slack'].includes(low(cfg.id)) && name !== 'item' && host.action(path)?.executionMode !== 'per-item'
    ? [{ label: t('cf.g.result'), items: [{ token: '{{_count}}', label: t('cf.v.count') }] }]
    : valueGroups(path);

  const optionsHtml = (groups, current) => groups.map(g => `<optgroup label="${esc(g.label)}">${g.items.map(i =>
    `<option value="${esc(i.token)}" ${i.token === current ? 'selected' : ''}>${esc(i.label)}</option>`).join('')}</optgroup>`).join('');
  const labelOf = (groups, token) => groups.flatMap(g => g.items).find(i => i.token === token)?.label;
  const normal = tpl => String(tpl || '').trim().replace(/^\{\{\s*([^{}]+?)\s*\}\}$/, '{{$1}}');

  const insertHtml = (groups, key) => `<select class="input cf-insert" data-cf-insert="${esc(key)}" aria-label="${esc(t('cf.insert'))}"><option value="">${esc(t('cf.insert'))}</option>${optionsHtml(groups)}</select>`;

  /** Choose one value of the record, or "write it yourself" for fixed text and mixtures. attrs identify the setting. */
  function valueHtml(cfg, tpl, key, groups, label) {
    const token = normal(tpl);
    const custom = flags(cfg).has('custom:' + key) || (!!token && !labelOf(groups, token));
    return `<select class="input input-sm" data-cf-value="${esc(key)}" data-cf-key="${esc(key)}.pick" aria-label="${esc(label)}">
        <option value="" ${!token && !custom ? 'selected' : ''}>${esc(t('cf.chooseValue'))}</option>
        ${optionsHtml(groups, custom ? null : token)}
        <option value="custom" ${custom ? 'selected' : ''}>${esc(t('cf.custom'))}</option>
      </select>
      ${custom ? `<div class="cf-custom"><input class="input input-sm" data-cf-text="${esc(key)}" data-cf-key="${esc(key)}.text" value="${esc(tpl)}" placeholder="${esc(t('cf.customPh'))}" aria-label="${esc(label)}" />${insertHtml(groups, key)}</div>` : ''}`;
  }

  // ---------------------------------------------------------------- html pieces

  const details = (id, summary, body, open = false) =>
    `<details class="cf-details" data-cf-open="${id}" ${(opened.get(id) ?? open) ? 'open' : ''}><summary>${esc(summary)}</summary><div class="cf-stack">${body}</div></details>`;
  const section = (title, body, extra = '') => `<section class="cf-section"><div class="cf-head"><h4>${esc(title)}</h4>${extra}</div>${body}</section>`;
  const note = (text, tone = '') => `<div class="cf-note" ${tone ? `data-tone="${tone}"` : ''}>${esc(text)}</div>`;
  const radio = (cfg, side, path, group, value, current, title, hint, body = '') => `<div class="cf-choice ${value === current ? 'is-on' : ''}">
      <label><input type="radio" name="cf-${esc(side + path + group)}" data-cf-radio="${group}" data-cf-key="${group}.${value}" value="${value}" ${value === current ? 'checked' : ''} />
      <span><strong>${esc(title)}</strong>${hint ? `<small>${esc(hint)}</small>` : ''}</span></label>${value === current ? body : ''}</div>`;

  function optionLabel(name, value) {
    const key = `cf.o.${name}.${value}`;
    return I18N.en[key] ? t(key) : value;
  }

  /** Wording for this side and action when the form has it, else the manifest's (which the AI chat reads too). */
  function wording(cfg, side, s, what) {
    const variant = side === 'output' && val(cfg, 'action') === 'create-issue' ? 'create' : side;
    if (what === 'h' && [`${low(cfg.id)}.${s.name}`, `${low(cfg.id)}.${s.name}.${variant}`].some(k => NO_HINT.includes(k))) return '';
    const key = [`cf.${what}.${low(cfg.id)}.${s.name}.${variant}`, `cf.${what}.${low(cfg.id)}.${s.name}`, `cf.${what}.${s.name}.${variant}`, `cf.${what}.${s.name}`].find(k => I18N.en[k] !== undefined);
    return key ? t(key) : host.text(s, what === 'l' ? 'label' : 'description');
  }

  /** The issue to write to defaults to the input's own; from any other input it has to be chosen. */
  const lacksTarget = (cfg, name) => TARGETS.includes(name) && !raw(cfg, name) && !!inputCfg() && !sameSystem(cfg)
    && !host.pipeline().preprocess?.enabled && !host.fields().some(f => `{{${low(f)}}}` === low(def(cfg, name)));

  function fieldHtml(cfg, side, path, s) {
    const id = low(cfg.id);
    const builtin = host.find(cfg.id)?.engine === 'builtin';
    const type = low(s.type || 'text');
    const current = builtin && type !== 'secret' ? val(cfg, s.name) : raw(cfg, s.name);
    const text = what => builtin ? wording(cfg, side, s, what) : host.text(s, what === 'l' ? 'label' : 'description');
    const label = (type === 'secret' ? text('l').replace(/\s*[(（][^()（）]*[)）]$/, '') : text('l')) || s.name;
    const hintText = text('h');
    const hint = hintText ? `<span class="muted small">${esc(hintText)}</span>` : '';
    const name = `<span title="${esc(s.name)}">${esc(label)}${s.required ? ` <span class="pipe-connector-required" title="${esc(t('pipe.connectorRequired'))}">*</span>` : ''}</span>`;
    const attrs = `data-cf-set="${esc(s.name)}" data-cf-key="${esc(s.name)}" data-cf-type="${type}"`;
    if (type === 'boolean') return `<div class="field"><label class="checkbox-inline"><input type="checkbox" ${attrs} ${flag(cfg, s.name) ? 'checked' : ''} />${name}</label>${hint}</div>`;
    if (type === 'secret') {
      const names = (host.pipeline().env || []).filter(e => e?.secret && e.name).map(e => e.name);
      const opts = [['', t('pipe.connectorSecretSelect')], ...names.map(n => [n, n])];
      if (current && !names.includes(current)) opts.push([current, t('pipe.connectorSecretMissing', { name: current })]);
      return `<div class="field">${name}<div class="pipe-connector-secret">
        ${names.length || current ? `<select class="input input-sm" ${attrs} aria-label="${esc(label)}">${opts.map(([v, l]) => `<option value="${esc(v)}" ${v === current ? 'selected' : ''}>${esc(l)}</option>`).join('')}</select>` : ''}
        <button type="button" class="btn btn-default btn-sm" onclick="openPipelineEnvModal()">${esc(t(names.length ? 'pipe.connectorSecretManage' : 'cf.secretAdd'))}</button></div>${hint}</div>`;
    }
    if (side === 'output' && builtin && (VALUES[id] || []).includes(s.name))
      return `<div class="field">${name}${valueHtml(cfg, lacksTarget(cfg, s.name) ? '' : val(cfg, s.name), s.name, valueGroups(path), label)}${hint}</div>`;
    if (type === 'select') {
      const chosen = val(cfg, s.name);
      const options = [...new Set([...(chosen ? [] : ['']), ...(s.options || []), chosen])].filter((o, i) => o || i === 0 && !chosen);
      return `<label class="field">${name}<select class="input input-sm" ${attrs}>${options.map(o => `<option value="${esc(o)}" ${o === chosen ? 'selected' : ''}>${esc(o ? (builtin ? optionLabel(s.name, o) : o) : '-')}</option>`).join('')}</select>${builtin && s.name === 'action' ? '' : hint}</label>`;
    }
    const ph = esc(!builtin ? s.placeholder || s.default || '' : s.placeholder ? t('cf.example', { text: s.placeholder }) : '');
    const code = ['query', 'statement', 'jql', 'mockRecords'].includes(s.name) || !builtin;
    const control = type === 'multiline' ? `<textarea class="input input-sm ${code ? 'mono' : ''}" rows="${s.name === 'query' || s.name === 'statement' || s.name === 'reply' ? 5 : 3}" spellcheck="false" ${attrs} placeholder="${ph}" aria-label="${esc(label)}">${esc(current)}</textarea>`
      : `<input ${type === 'number' ? 'type="number"' : ''} class="input input-sm" ${attrs} value="${esc(current)}" placeholder="${ph}" aria-label="${esc(label)}" />`;
    const insert = side === 'output' && builtin && (TEMPLATES[id] || []).includes(s.name) ? insertHtml(groupsFor(cfg, s.name, path), s.name)
      : builtin && EXAMPLES[s.name] && !current ? `<select class="input cf-insert" data-cf-example="${esc(s.name)}" aria-label="${esc(t('cf.fromExample'))}"><option value="">${esc(t('cf.fromExample'))}</option>${EXAMPLES[s.name].map(k => `<option value="${esc(t('cf.x.' + k + '.text'))}">${esc(t('cf.x.' + k))}</option>`).join('')}</select>` : '';
    return `<div class="field"><span class="cf-label">${name}${insert}</span>${control}${hint}</div>`;
  }

  const summaryOf = cfg => ({
    excel: () => [raw(cfg, 'path').split(/[\\/]/).pop(), raw(cfg, 'sheet') || book(cfg)?.sheet],
    sqlserver: () => [raw(cfg, 'server'), raw(cfg, 'database')],
    github: () => [raw(cfg, 'repository')],
    jira: () => [raw(cfg, 'baseUrl').replace(/^https?:\/\//, '')],
    outlook: () => [raw(cfg, 'mailbox') || t('cf.defaultMailbox')]
  })[low(cfg.id)]().filter(Boolean).join(' · ');

  function connectionHtml(cfg, side, fields) {
    if (isLinked(cfg, side)) {
      return `<div class="cf-linked"><span class="cf-linked-text"><strong>${esc(t(low(cfg.id) === 'excel' ? 'cf.sameBook' : 'cf.sameConnection'))}</strong><small>${esc(summaryOf(cfg))}</small></span>
        <button type="button" class="btn btn-default btn-sm" data-cf-act="unlink">${esc(t('cf.change'))}</button></div>`;
    }
    const back = side === 'output' && sameSystem(cfg)
      ? `<button type="button" class="btn btn-default btn-sm cf-start" data-cf-act="relink">${esc(t(low(cfg.id) === 'excel' ? 'cf.useSameBook' : 'cf.useSameConnection'))}</button>` : '';
    return back + fields();
  }

  // ---------------------------------------------------------------- every connector but Excel

  function visible(cfg, side, path, name) {
    const id = low(cfg.id);
    if (id === 'github' || id === 'jira') {
      const create = val(cfg, 'action') === 'create-issue';
      if (side === 'output' && ['title', 'project', 'issueType'].includes(name)) return create;
      if (side === 'output' && [...TARGETS, 'transition'].includes(name)) return !create;
      if (name === 'includeDiff') return val(cfg, 'kind') !== 'issues';
    }
    if ((id === 'teams' || id === 'slack') && name === 'item') return host.action(path)?.executionMode !== 'per-item';
    return true;
  }

  const sqlLogin = cfg => !!raw(cfg, 'user') || flags(cfg).has('login');

  /** @names a statement uses, without the ones it declares itself. */
  function sqlNames(statement) {
    const text = String(statement || '').replace(/'(?:[^']|'')*'/g, "''").replace(/--.*$/gm, '').replace(/\/\*[\s\S]*?\*\//g, '');
    const declared = new Set([...text.matchAll(/\bdeclare\s+@(\w+)/gi)].map(m => low(m[1])));
    const names = new Map();
    for (const m of text.matchAll(/(?<![@\w])@([A-Za-z_]\w*)/g)) if (!declared.has(low(m[1])) && !names.has(low(m[1]))) names.set(low(m[1]), m[1]);
    return [...names.values()];
  }

  function sqlParameters(cfg) {
    const lines = parseLines(raw(cfg, 'parameters'));
    return sqlNames(raw(cfg, 'statement')).map(name => ({ name, tpl: lines.find(l => low(l.name) === low(name))?.tpl || '' }));
  }

  /** After the statement changed: keep what was chosen and guess the value of a new @name from its name. */
  function syncParameters(cfg) {
    const fields = host.fields();
    const rows = sqlParameters(cfg).map(r => {
      if (r.tpl || flags(cfg).has('custom:p.' + low(r.name))) return r;
      const field = fields.find(f => low(f) === low(r.name));
      return { name: r.name, tpl: field ? `{{${field}}}` : /^(result|route|decision|judge?ment)$/i.test(r.name) ? '{{_routeLabel}}' : '' };
    });
    write(cfg, { parameters: rows.length ? joinLines(rows) : '' });
  }

  function parametersHtml(cfg, path) {
    const rows = sqlParameters(cfg);
    const groups = valueGroups(path);
    return section(t('cf.params'), rows.length ? `<div class="cf-map">${rows.map(r =>
      `<div class="cf-map-row"><code class="cf-map-name">@${esc(r.name)}</code><span class="cf-arrow" aria-hidden="true">←</span><div class="cf-map-value">${valueHtml(cfg, r.tpl, 'p.' + low(r.name), groups, '@' + r.name)}</div></div>`).join('')}</div>`
      : note(t('cf.paramsNone')));
  }

  function genericBody(cfg, side, path, manifest) {
    const id = low(cfg.id);
    const builtin = manifest.engine === 'builtin';
    const shared = builtin && SHARED[id] || [];
    const rank = s => (id === 'github' || id === 'jira') && side === 'output' ? ORDER.indexOf(s.name) : -1;
    const all = host.settings(manifest, side).filter(s => !builtin || visible(cfg, side, path, s.name)).sort((a, b) => rank(a) - rank(b));
    const advanced = s => builtin && ((ADVANCED[id] || []).includes(s.name) || (TARGETS.includes(s.name) && sameSystem(cfg)));
    const show = list => list.map(s => fieldHtml(cfg, side, path, s)).join('');
    const connection = () => {
      let list = all.filter(s => shared.includes(s.name) && !advanced(s));
      if (id !== 'sqlserver') return show(list);
      const login = sqlLogin(cfg);
      const credentials = show(list.filter(s => ['user', 'password'].includes(s.name)));
      list = list.filter(s => !['user', 'password'].includes(s.name));
      return `${show(list)}<div class="field"><span>${esc(t('cf.signIn'))}</span>
        ${radio(cfg, side, path, 'login', 'windows', login ? 'sql' : 'windows', t('cf.signInWindows'), t('cf.signInWindowsHint'))}
        ${radio(cfg, side, path, 'login', 'sql', login ? 'sql' : 'windows', t('cf.signInSql'), '', `<div class="cf-stack cf-indent">${credentials}</div>`)}</div>`;
    };
    const linked = isLinked(cfg, side);
    const rest = all.filter(s => !shared.includes(s.name) && !advanced(s) && !(id === 'sqlserver' && s.name === 'parameters'));
    const more = all.filter(s => advanced(s) && !(linked && shared.includes(s.name)));
    return (shared.length ? connectionHtml(cfg, side, connection) : '')
      + show(rest)
      + (id === 'sqlserver' && side === 'output' ? parametersHtml(cfg, path) : '')
      + (more.length ? details(`${side}|${path}|more`, t('cf.more'), show(more), more.some(s => raw(cfg, s.name) && TARGETS.includes(s.name) && raw(cfg, s.name) !== s.default)) : '');
  }

  // ---------------------------------------------------------------- Excel

  const letter = i => { let s = ''; for (let n = i + 1; n > 0; n = Math.floor((n - 1) / 26)) s = String.fromCharCode(65 + (n - 1) % 26) + s; return s; };

  function bookHtml(cfg, side) {
    const b = book(cfg);
    const path = raw(cfg, 'path');
    const listId = `cf-files-${side}`;
    if (!files) {
      files = [];
      api('/api/connectors/excel/files').then(r => { files = r.files || []; refresh(); }).catch(() => {});
    }
    let html = `<div class="field"><span title="path">${esc(t('cf.book'))} <span class="pipe-connector-required">*</span></span>
      <div class="cf-row"><input class="input input-sm" data-pick="list" data-pick-list="${listId}" ${PICK_ATTRS} data-cf-book data-cf-key="path" value="${esc(path)}" placeholder="${esc(t('cf.bookPh'))}" aria-label="${esc(t('cf.book'))}" />
      ${isDesktop ? `<button type="button" class="btn btn-default btn-sm" data-cf-act="browse">${esc(t('cf.browse'))}</button>` : ''}
      ${path ? `<button type="button" class="icon-btn" data-cf-act="reload" title="${esc(t('cf.reload'))}" aria-label="${esc(t('cf.reload'))}">↻</button>` : ''}</div>
      <datalist id="${listId}">${files.map(f => `<option value="${esc(f)}"></option>`).join('')}</datalist>
      ${path ? '' : `<span class="muted small">${esc(t(isDesktop ? 'cf.bookHintDesktop' : 'cf.bookHint'))}</span>`}</div>`;
    if (!path.trim()) return html;
    if (!b) return html + note(t('cf.loading'));
    if (!b.sheets) {
      // The file may appear later (a daily export), so the settings stay editable by hand.
      const s = host.find('excel').settings;
      return html + note(b.missing ? t('cf.bookMissing') : b.error, 'warn')
        + ['sheet', 'headerRow'].map(n => fieldHtml(cfg, side, '', s.find(x => x.name === n))).join('');
    }
    const wanted = raw(cfg, 'sheet');
    const known = !wanted || b.sheets.some(x => low(x) === low(wanted));
    html += `<label class="field"><span title="sheet">${esc(t('cf.sheet'))}</span><select class="input input-sm" data-cf-sheet data-cf-key="sheet">
      ${known ? '' : `<option value="${esc(wanted)}" selected>${esc(t('cf.sheetMissing', { name: wanted }))}</option>`}
      ${b.sheets.map(x => `<option value="${esc(x)}" ${known && low(x) === low(b.sheet) ? 'selected' : ''}>${esc(x)}</option>`).join('')}</select></label>`;
    if (!known) return html;
    const width = Math.min(12, Math.max(1, ...b.rows.map(r => r.cells.length)));
    html += `<div class="field"><span title="headerRow">${esc(t('cf.header'))}</span><span class="muted small">${esc(t('cf.headerHint'))}</span>
      <div class="cf-grid-wrap"><table class="cf-grid"><thead><tr><th></th>${Array.from({ length: width }, (_, i) => `<th>${letter(i)}</th>`).join('')}</tr></thead><tbody>
      ${b.rows.map(r => `<tr class="${r.number === b.headerRow ? 'is-header' : r.number < b.headerRow ? 'is-skipped' : ''}" data-cf-header="${r.number}">
        <th><button type="button" data-cf-key="h${r.number}" aria-pressed="${r.number === b.headerRow}" aria-label="${esc(t('cf.headerRow', { n: r.number }))}">${r.number}</button></th>
        ${Array.from({ length: width }, (_, i) => `<td title="${esc(r.cells[i] || '')}">${esc(r.cells[i] || '')}</td>`).join('')}</tr>`).join('')}
      </tbody></table></div></div>`;
    if (side === 'input') html += `<div class="muted small">${esc(t('cf.fieldsFound', { n: b.columns.length }))} ${b.columns.slice(0, 20).map(c => `<code>${esc(c.name)}</code>`).join(' ')}${b.columns.length > 20 ? ' …' : ''}</div>`;
    return html;
  }

  const columnRows = cfg => parseLines(val(cfg, 'columns'));

  function columnsHtml(cfg, path) {
    const rows = columnRows(cfg);
    const groups = valueGroups(path);
    const b = book(cfg);
    const headers = headersOf(cfg);
    const has = n => headers.some(h => low(h) === low(n));
    const list = `cf-cols-${path.replace(/\W/g, '_')}`;
    const map = `<datalist id="${list}">${headers.map(h => `<option value="${esc(h)}"></option>`).join('')}</datalist><div class="cf-map">${rows.map((r, i) =>
      `<div class="cf-map-row"><div class="cf-map-name"><input class="input input-sm" data-pick="list" data-pick-list="${list}" ${PICK_ATTRS} data-cf-col="${i}" data-cf-key="c${i}.name" value="${esc(r.name)}" placeholder="${esc(t('cf.colPh'))}" aria-label="${esc(t('cf.colPh'))}" />
        ${r.name && b?.sheets ? `<small class="cf-tag" ${has(r.name) ? 'data-tone="warn"' : ''}>${esc(t(has(r.name) ? 'cf.colReplace' : 'cf.colNew'))}</small>` : ''}</div>
        <span class="cf-arrow" aria-hidden="true">←</span><div class="cf-map-value">${valueHtml(cfg, r.tpl, 'c' + i, groups, t('cf.valueFor', { name: r.name || i + 1 }))}</div>
        <button type="button" class="icon-btn" data-cf-remove="${i}" aria-label="${esc(t('cf.colRemove', { name: r.name || i + 1 }))}">✕</button></div>`).join('')}</div>
      <button type="button" class="btn btn-default btn-sm cf-start" data-cf-act="addCol">${esc(t('cf.colAdd'))}</button>`;
    return section(t('cf.columns'), map + previewHtml(b, rows, groups));
  }

  /** The sheet as it will look: some of its columns, then the written ones. */
  function previewHtml(b, rows, groups) {
    const written = rows.filter(r => r.name);
    if (!b?.sheets || !written.length) return '';
    const cell = (row, col) => row.cells[col.index] || '';
    const mine = new Set(written.map(r => low(r.name)));
    const kept = b.columns.filter(c => !mine.has(low(c.name)));
    const shown = kept.slice(0, 2);
    const body = b.rows.filter(r => r.number > b.headerRow && r.cells.some(Boolean)).slice(0, 2);
    const sample = (tpl, row) => String(tpl).replace(/\{\{\s*([^{}]+?)\s*\}\}/g, (m, n) => {
      const col = b.columns.find(c => low(c.name) === low(n));
      return col ? cell(row, col) : `‹${labelOf(groups, `{{${n}}}`) || n}›`;
    });
    return `<div class="field"><span class="muted small">${esc(t('cf.preview'))}</span><div class="cf-grid-wrap"><table class="cf-grid cf-preview"><thead><tr>${shown.map(c => `<th>${esc(c.name)}</th>`).join('')}${kept.length > 2 ? '<th>…</th>' : ''}${written.map(r => `<th class="is-new">${esc(r.name)}</th>`).join('')}</tr></thead>
      <tbody>${body.map(row => `<tr>${shown.map(c => `<td>${esc(cell(row, c))}</td>`).join('')}${kept.length > 2 ? '<td>…</td>' : ''}${written.map(r => `<td class="is-new">${esc(sample(r.tpl, row))}</td>`).join('')}</tr>`).join('')}</tbody></table></div></div>`;
  }

  const saveMode = cfg => flag(cfg, 'overwriteSource') ? 'overwrite' : raw(cfg, 'outputPath').trim() || flags(cfg).has('fixed') ? 'fixed' : 'new';

  function saveHtml(cfg, side, path) {
    const mode = saveMode(cfg);
    const name = raw(cfg, 'path').split(/[\\/]/).pop() || 'book.xlsx';
    const dated = name.replace(/(\.\w+)$/, `-result-${t('cf.dateMark')}$1`);
    return section(t('cf.save'),
      radio(cfg, side, path, 'save', 'new', mode, t('cf.saveNew'), t('cf.saveNewHint', { name: dated }))
      + radio(cfg, side, path, 'save', 'fixed', mode, t('cf.saveFixed'), t('cf.saveFixedHint'),
        `<input class="input input-sm cf-indent" data-cf-set="outputPath" data-cf-key="outputPath" value="${esc(raw(cfg, 'outputPath'))}" aria-label="${esc(t('cf.saveFixed'))}" />`)
      + radio(cfg, side, path, 'save', 'overwrite', mode, t('cf.saveOver'), t('cf.saveOverHint')));
  }

  function matchHtml(cfg, side, path) {
    const fromBook = low(inputCfg()?.id) === 'excel';
    const byKey = !!raw(cfg, 'keyColumn') || flags(cfg).has('byKey') || !fromBook;
    const headers = headersOf(cfg);
    const fields = host.fields();
    const pick = (name, list, label, empty) => {
      const cur = raw(cfg, name);
      const options = cur && !list.some(x => low(x) === low(cur)) ? [cur, ...list] : list;
      return `<label class="field"><span title="${name}">${esc(label)}</span>${options.length
        ? `<select class="input input-sm" data-cf-set="${name}" data-cf-key="${name}"><option value="">${esc(empty)}</option>${options.map(o => `<option value="${esc(o)}" ${low(o) === low(cur) ? 'selected' : ''}>${esc(o)}</option>`).join('')}</select>`
        : `<input class="input input-sm" data-cf-set="${name}" data-cf-key="${name}" value="${esc(cur)}" />`}</label>`;
    };
    const keys = `<div class="cf-stack ${fromBook ? 'cf-indent' : ''}">${pick('keyColumn', headers, t('cf.keyColumn'), t('cf.choose'))}${pick('keyField', fields, t('cf.keyField'), t('cf.keySame'))}</div>`;
    const body = fromBook
      ? radio(cfg, side, path, 'match', 'row', byKey ? 'key' : 'row', t('cf.matchRow'), t('cf.matchRowHint')) + radio(cfg, side, path, 'match', 'key', byKey ? 'key' : 'row', t('cf.matchKey'), t('cf.matchKeyHint'), keys)
      : note(t('cf.matchNeeded')) + keys;
    return fromBook ? details(`${side}|${path}|match`, t('cf.match', { how: t(byKey ? 'cf.matchKey' : 'cf.matchRow') }), body, byKey) : section(t('cf.matchTitle'), body);
  }

  function excelBody(cfg, side, path) {
    if (side === 'input') return bookHtml(cfg, side);
    return connectionHtml(cfg, side, () => bookHtml(cfg, side)) + columnsHtml(cfg, path) + saveHtml(cfg, side, path) + matchHtml(cfg, side, path);
  }

  // ---------------------------------------------------------------- render

  function body(side, path) {
    const cfg = host.config(side, path);
    const manifest = host.find(cfg?.id);
    if (!cfg || !manifest) return '';
    return low(cfg.id) === 'excel' && manifest.engine === 'builtin' ? excelBody(cfg, side, path) : genericBody(cfg, side, path, manifest);
  }

  const html = (side, path) => `<div class="cf-root" data-side="${esc(side)}" data-path="${esc(path)}">${body(side, path)}</div>`;

  // Replacing the form during a click or while Japanese text is being composed would lose both, so it waits.
  let pressed = false, composing = false, waiting = false;
  function refresh() {
    if (pressed || composing) { waiting = true; return; }
    waiting = false;
    const active = document.activeElement;
    const root = active?.closest?.('.cf-root');
    const key = root && active.dataset.cfKey;
    const range = key && 'selectionStart' in active ? [active.selectionStart, active.selectionEnd] : null;
    const at = root && { side: root.dataset.side, path: root.dataset.path };
    $$('.cf-root').forEach(el => { el.innerHTML = body(el.dataset.side, el.dataset.path); });
    if (!key) return;
    const next = $$('.cf-root').filter(el => el.dataset.side === at.side && el.dataset.path === at.path)
      .flatMap(el => $$('[data-cf-key]', el)).find(el => el.dataset.cfKey === key && el.offsetParent);
    next?.focus({ preventScroll: true });
    if (next && range && range[0] !== null) try { next.setSelectionRange(...range); } catch { /* number inputs have no selection */ }
  }
  const settle = () => setTimeout(() => { if (waiting) refresh(); }, 0);

  // ---------------------------------------------------------------- events

  function target(el) {
    const root = el.closest?.('.cf-root');
    if (!root || !host) return null;
    const { side, path } = root.dataset;
    const cfg = host.config(side, path);
    return cfg ? { root, side, path, cfg } : null;
  }

  /** Writes a value picked or typed for "name", "c<row>" (a column) or "p.<name>" (an SQL parameter). */
  function writeValue(cfg, key, tpl) {
    const col = /^c(\d+)$/.exec(key);
    if (col) {
      const rows = columnRows(cfg);
      if (!rows[col[1]]) return;
      rows[col[1]].tpl = tpl.replace(/\r?\n/g, ' ');
      write(cfg, { columns: joinLines(rows) });
    } else if (key.startsWith('p.')) {
      write(cfg, { parameters: joinLines(sqlParameters(cfg).map(r => low(r.name) === key.slice(2) ? { name: r.name, tpl } : r)) });
    } else write(cfg, { [key]: tpl === def(cfg, key) ? '' : tpl });
  }

  /** Accepts a pasted page address where a name or the site is expected. */
  function tidy(cfg, name) {
    const v = raw(cfg, name).trim();
    if (low(cfg.id) === 'github' && name === 'repository') {
      const m = /^(?:https?:\/\/[^/]+\/)([\w.-]+\/[\w.-]+?)(?:\.git)?(?:[/?#].*)?$/.exec(v);
      if (m) write(cfg, { repository: m[1] });
    } else if (low(cfg.id) === 'jira' && name === 'baseUrl') {
      const m = /^(https:\/\/[^/]+\.atlassian\.net)\/.+$/i.exec(v);
      if (m) write(cfg, { baseUrl: m[1] });
    }
  }

  document.addEventListener('input', e => {
    const x = target(e.target);
    if (!x) return;
    const d = e.target.dataset, v = e.target.value;
    if (d.cfText !== undefined) writeValue(x.cfg, d.cfText, v);
    else if (d.cfCol !== undefined) {
      const rows = columnRows(x.cfg);
      if (rows[d.cfCol]) { rows[d.cfCol].name = v.replace(/[=\r\n]/g, '').trim(); write(x.cfg, { columns: joinLines(rows) }); }
    } else if (d.cfSet && e.target.matches('input:not([type=checkbox]), textarea')) {
      if (d.cfSet === 'outputPath') flags(x.cfg).add('fixed');
      write(x.cfg, { [d.cfSet]: d.cfType === 'number' && v !== '' ? Number(v) : v });
    }
  });

  document.addEventListener('change', e => {
    const x = target(e.target);
    if (!x) return;
    const { cfg } = x, el = e.target, d = el.dataset;
    if (d.cfBook !== undefined) { if (el.value.trim() !== raw(cfg, 'path')) openBook(cfg, el.value.trim(), ''); return; }
    if (d.cfSheet !== undefined) { openBook(cfg, raw(cfg, 'path'), el.value); return; }
    if (d.cfRadio) choose(cfg, d.cfRadio, el.value);
    else if (d.cfExample !== undefined) {
      if (!el.value) return;
      write(cfg, { [d.cfExample]: el.value });
      if (d.cfExample === 'statement') syncParameters(cfg);
      host.fieldsChanged();
    } else if (d.cfInsert !== undefined) { insert(x, d.cfInsert, el.value); el.value = ''; return; }
    else if (d.cfValue !== undefined) {
      const custom = 'custom:' + d.cfValue;
      if (el.value === 'custom') flags(cfg).add(custom);
      else { flags(cfg).delete(custom); writeValue(cfg, d.cfValue, el.value); }
    } else if (d.cfSet && el.type === 'checkbox') write(cfg, { [d.cfSet]: el.checked === (low(def(cfg, d.cfSet)) === 'true') ? '' : el.checked });
    else if (d.cfSet && el.tagName === 'SELECT') write(cfg, { [d.cfSet]: el.value === def(cfg, d.cfSet) ? '' : el.value });
    else if (REFRESH.includes(d.cfSet)) {
      tidy(cfg, d.cfSet);
      if (d.cfSet === 'statement' && low(cfg.id) === 'sqlserver') syncParameters(cfg);
      host.fieldsChanged();
    } else if (d.cfCol === undefined && d.cfText === undefined) return;
    refresh();
  });

  function choose(cfg, group, value) {
    const f = flags(cfg);
    if (group === 'login') {
      if (value === 'sql') f.add('login'); else { f.delete('login'); write(cfg, { user: '', password: '' }); }
    } else if (group === 'match') {
      if (value === 'key') f.add('byKey'); else { f.delete('byKey'); write(cfg, { keyColumn: '', keyField: '' }); }
    } else if (group === 'save') {
      f.delete('fixed');
      if (value === 'fixed') f.add('fixed');
      write(cfg, { overwriteSource: value === 'overwrite' ? true : '', outputPath: value === 'fixed' ? raw(cfg, 'path').replace(/(\.\w+)$/, t('cf.fixedSuffix') + '$1') : '' });
    }
  }

  function insert({ root }, key, token) {
    const field = token && $$('input, textarea', root).find(el => el.dataset.cfText === key || el.dataset.cfSet === key);
    if (!field) return;
    const at = field.selectionStart ?? field.value.length;
    field.setRangeText(token, at, field.selectionEnd ?? at, 'end');
    field.focus();
    field.dispatchEvent(new Event('input', { bubbles: true }));
  }

  document.addEventListener('click', async e => {
    const el = e.target.closest?.('[data-cf-act], [data-cf-remove], [data-cf-header]');
    const x = el && target(el);
    if (!x) return;
    const { cfg } = x, act = el.dataset.cfAct;
    if (el.dataset.cfHeader) {
      write(cfg, { headerRow: Number(el.dataset.cfHeader) > 1 ? Number(el.dataset.cfHeader) : '' });
      host.fieldsChanged();
    } else if (el.dataset.cfRemove !== undefined || act === 'addCol') {
      const rows = columnRows(cfg);
      if (act === 'addCol') rows.push({ name: '', tpl: '' });
      else {
        rows.splice(Number(el.dataset.cfRemove), 1);
        [...flags(cfg)].filter(f => /^custom:c\d+$/.test(f)).forEach(f => flags(cfg).delete(f)); // the row numbers moved
      }
      write(cfg, { columns: joinLines(rows) });
      refresh();
      if (act === 'addCol') $$('[data-cf-col]', x.root).at(-1)?.focus();
      return;
    } else if (act === 'unlink') flags(cfg).add('unlinked');
    else if (act === 'relink') { flags(cfg).delete('unlinked'); copyConnection(cfg); host.changed(); }
    else if (act === 'reload') { books.clear(); files = null; }
    else if (act === 'browse') {
      try {
        const picked = await desktopRequest('pickWorkbook', {});
        if (picked) await openBook(cfg, picked, '');
      } catch (err) { showToast(String(err?.message || err), true); }
      return;
    }
    refresh();
  });

  document.addEventListener('toggle', e => { if (e.target.dataset?.cfOpen) opened.set(e.target.dataset.cfOpen, e.target.open); }, true);
  document.addEventListener('pointerdown', e => { pressed = !!e.target.closest?.('.cf-root'); }, true);
  for (const type of ['pointerup', 'pointercancel']) document.addEventListener(type, () => { pressed = false; settle(); }, true);
  document.addEventListener('compositionstart', () => { composing = true; }, true);
  document.addEventListener('compositionend', () => { composing = false; settle(); }, true);

  /** Settings that are filled in but would do nothing or fail. Required settings are checked by pipeline.js. */
  function issues(cfg, side) {
    if (side !== 'output' || host.find(cfg.id)?.engine !== 'builtin') return [];
    const id = low(cfg.id), out = [];
    if (id === 'excel') {
      const rows = columnRows(cfg);
      if (!rows.some(r => r.name)) out.push(t('cf.i.columns'));
      if (low(inputCfg()?.id) !== 'excel' && !raw(cfg, 'keyColumn')) out.push(t('cf.i.key'));
    } else if (id === 'sqlserver') {
      const open = sqlParameters(cfg).filter(r => !r.tpl);
      if (raw(cfg, 'statement') && open.length) out.push(t('cf.i.params', { names: open.map(r => '@' + r.name).join(', ') }));
    } else if (id === 'github' || id === 'jira') {
      if (id === 'github' && !raw(cfg, 'token')) out.push(t('cf.i.token'));
      if (val(cfg, 'action') === 'create-issue') {
        if (!raw(cfg, 'title')) out.push(t('cf.i.title'));
        if (id === 'jira' && !raw(cfg, 'project')) out.push(t('cf.i.project'));
      } else if (lacksTarget(cfg, id === 'jira' ? 'issueKey' : 'number')) out.push(t('cf.i.target'));
      else if (!raw(cfg, 'body') && !raw(cfg, 'labels') && !raw(cfg, 'transition')) out.push(t('cf.i.nothing'));
    } else if (id === 'outlook' && !raw(cfg, 'reply') && !raw(cfg, 'category') && !raw(cfg, 'moveTo') && !flag(cfg, 'markRead')) out.push(t('cf.i.nothing'));
    return out;
  }

  window.connectorForm = { attach: h => { host = h; }, html, refresh, issues, inputFields, shared: id => SHARED[low(id)] || [] };
})();
