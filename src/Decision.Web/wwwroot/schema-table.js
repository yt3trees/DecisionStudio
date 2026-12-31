/* Decision Studio — STEP 5 of the profile editor: the fields of inputSchema as a table, so that a description can be
   changed without touching JSON. It edits the schema in place: keywords the table does not show stay as they are. */
window.schemaTable = (() => {
  const VIEW = 'ds.schemaView';
  const SIMPLE = ['string', 'number', 'integer', 'boolean'];
  const TYPES = ['string', 'number', 'integer', 'boolean', 'object', 'array:string', 'array:number', 'array:object', 'array', ''];
  const GROUP_KEYS = ['required', 'properties', 'additionalProperties'];
  const host = document.getElementById('inputContractEditor');

  const isNode = x => !!x && typeof x === 'object' && !Array.isArray(x);
  const sound = n => isNode(n)
    && (n.properties === undefined || isNode(n.properties) && Object.values(n.properties).every(sound))
    && (n.items === undefined || sound(n.items)) && (n.required === undefined || Array.isArray(n.required));
  const typeList = n => [].concat(n.type ?? []);
  const nullable = n => typeList(n).includes('null');

  /** One word for the type of a field: "string", "object", "array:object"; "number|string" for what the list does not offer. */
  function code(n) {
    const types = typeList(n).filter(x => x !== 'null');
    if (!types.length) return n.properties ? 'object' : '';
    if (types.length > 1) return types.join('|');
    if (types[0] !== 'array') return types[0];
    if (!n.items || !Object.keys(n.items).length) return 'array';
    const item = code(n.items);
    return [...SIMPLE, 'object'].includes(item) ? 'array:' + item : 'array|' + item;
  }

  /** The node that holds the fields inside: the field itself, or the items of a list. */
  const groupOf = n => code(n) === 'object' ? n : code(n) === 'array:object' ? n.items : null;

  /** Only an object with fields can be shown as rows. */
  const fits = schema => !schema || sound(schema) && code(schema) === 'object' || sound(schema) && !Object.keys(schema).length;
  const view = schema => fits(schema) && localStorage.getItem(VIEW) !== 'json' ? 'table' : 'json';

  function find(path) {
    let group = state.doc.profile.inputSchema, node = null;
    path.forEach((key, i) => {
      if (i) group = groupOf(node);
      node = group.properties[key];
    });
    return { group, node, key: path.at(-1) };
  }

  const typeName = c => TYPES.includes(c) || c === 'array:integer' || c === 'array:boolean' ? t('step5.type.' + (c || 'any')) : c.replaceAll('|', ' | ');

  function rowsHtml(group, path) {
    return Object.entries(group.properties || {}).map(([key, n]) => {
      const at = [...path, key], c = code(n), inner = groupOf(n);
      const options = (TYPES.includes(c) ? TYPES : [c, ...TYPES]).map(x => `<option value="${esc(x)}"${x === c ? ' selected' : ''}>${esc(typeName(x))}</option>`).join('');
      return `<tr data-schema-path="${esc(JSON.stringify(at))}"${inner ? ' class="is-group"' : ''}>
        <td style="padding-left:${6 + path.length * 20}px;"><input class="input mono" data-schema="name" value="${esc(key)}" spellcheck="false" autocomplete="off" aria-label="${esc(t('step5.colName'))}" title="${esc(t('step5.nameHint'))}"></td>
        <td><textarea class="input" data-schema="description" rows="1" aria-label="${esc(t('step5.colDesc'))}" placeholder="${esc(t('step5.descPh'))}">${esc(n.description || '')}</textarea>${Array.isArray(n.enum) ? `<small>${esc(t('step5.enum', { list: n.enum.join(', ') }))}</small>` : ''}</td>
        <td><select class="input" data-schema="type" aria-label="${esc(t('step5.colType'))}">${options}</select></td>
        <td><input type="checkbox" data-schema="null" ${nullable(n) ? 'checked' : ''} ${c ? '' : 'disabled'} aria-label="${esc(t('step5.colNull'))}"></td>
        <td><input type="checkbox" data-schema="required" ${group.required?.includes(key) ? 'checked' : ''} aria-label="${esc(t('step5.colRequired'))}"></td>
        <td class="schema-acts">${inner ? `<button type="button" class="icon-btn" data-schema="add" title="${esc(t('step5.addInside'))}" aria-label="${esc(t('step5.addInside'))}">＋</button>` : ''}<button type="button" class="icon-btn" data-schema="remove" title="${esc(t('step5.remove'))}" aria-label="${esc(t('step5.remove'))}">✕</button></td></tr>${inner ? rowsHtml(inner, at) : ''}`;
    }).join('');
  }

  function html(schema) {
    const rows = schema ? rowsHtml(schema, []) : '';
    return `<div class="schema-table-wrap">${rows ? `<table class="schema-table"><thead><tr>
        <th>${esc(t('step5.colName'))}</th><th>${esc(t('step5.colDesc'))}<small>${esc(t('step5.colDescHint'))}</small></th><th>${esc(t('step5.colType'))}</th>
        <th title="${esc(t('step5.colNullHint'))}">${esc(t('step5.colNull'))}</th><th title="${esc(t('step5.colRequiredHint'))}">${esc(t('step5.colRequired'))}</th><th></th></tr></thead>
        <tbody>${rows}</tbody></table>` : `<p class="muted small">${esc(t('step5.tableEmpty'))}</p>`}</div>`;
  }

  function switchHtml(schema, draft) {
    const now = draft ? 'json' : view(schema), blocked = draft || !fits(schema);
    return `<div class="rec-detail-view-seg" role="group" aria-label="${esc(t('step5.view'))}">${['table', 'json'].map(v =>
      `<button type="button" data-schema-view="${v}" class="${v === now ? 'is-on' : ''}" aria-pressed="${v === now}" ${v === 'table' && blocked ? `disabled title="${esc(t(draft ? 'step5.tableBroken' : 'step5.tableUnfit'))}"` : ''}>${esc(t(v === 'table' ? 'step5.viewTable' : 'step5.viewJson'))}</button>`).join('')}</div>`;
  }

  const rowOf = path => [...host.querySelectorAll('[data-schema-path]')].find(r => r.dataset.schemaPath === JSON.stringify(path));

  function commit(focus) {
    markDirty(true);
    renderProfileHeader();
    if (!focus) return renderInputContractWarnings();
    renderInputContractEditor(true);
    const el = (focus.path && rowOf(focus.path)?.querySelector(`[data-schema="${focus.field}"]`)) || host.querySelector('[data-schema="add-root"]');
    el?.focus();
    if (focus.select) el?.select?.();
  }

  function add(path) {
    const p = state.doc.profile;
    if (!p.inputSchema) p.inputSchema = { type: 'object', properties: {} };
    const group = path.length ? groupOf(find(path).node) : p.inputSchema;
    group.properties ??= {};
    let n = 1;
    while (Object.hasOwn(group.properties, 'field' + n)) n++;
    group.properties['field' + n] = { type: 'string', description: '' };
    commit({ path: [...path, 'field' + n], field: 'name', select: true });
  }

  const ask = (needed, title, message, ok, run, cancel, destructive = false) => needed ? openConfirmModal(title, message, run, { okLabel: ok, onCancel: cancel, destructive }) : run();

  function remove(path) {
    const { group, node, key } = find(path), inside = Object.keys(groupOf(node)?.properties || {}).length;
    ask(inside > 0, t('step5.removeTitle', { name: key }), t('step5.removeGroup', { name: key, n: inside }), t('step5.remove'), () => {
      delete group.properties[key];
      if (group.required) group.required = group.required.filter(x => x !== key);
      if (!group.required?.length) delete group.required;
      const p = state.doc.profile;
      if (!Object.keys(p.inputSchema.properties).length && Object.keys(p.inputSchema).every(k => ['type', 'properties'].includes(k))) delete p.inputSchema;
      commit({});
    }, null, true);
  }

  function setType(path, to) {
    const { node } = find(path), group = groupOf(node), keeps = to === 'object' || to === 'array:object';
    const inside = keeps ? 0 : Object.keys(group?.properties || {}).length;
    ask(inside > 0 || !!node.enum, t('step5.colType'), t(inside ? 'step5.typeGroup' : 'step5.typeEnum', { name: path.at(-1), n: inside }), t('step5.typeChange'), () => {
      const kept = Object.fromEntries(GROUP_KEYS.filter(k => group?.[k] !== undefined).map(k => [k, group[k]]));
      const [base, item] = to.split(':');
      const type = nullable(node) ? [base, 'null'] : base;
      for (const k of [...GROUP_KEYS, 'items', 'enum']) delete node[k];
      if (base) node.type = type; else delete node.type;
      if (to === 'object') Object.assign(node, { properties: {} }, kept);
      if (item) node.items = item === 'object' ? { type: 'object', properties: {}, ...kept } : { type: item };
      commit({ path, field: 'type' });
    }, () => renderInputContractEditor(true));
  }

  /* In place, without drawing the table again: the click that ends the typing may be on its way to a button here. */
  function rename(input, path) {
    const { group, key } = find(path), name = input.value.trim();
    if (name === key) { input.value = key; return; }
    const bad = !name ? 'step5.nameEmpty' : name.includes('.') || name === '__proto__' ? 'step5.nameDot' : Object.hasOwn(group.properties, name) ? 'step5.nameTaken' : '';
    if (bad) { input.value = key; showToast(t(bad, { name }), true); return; }
    group.properties = Object.fromEntries(Object.entries(group.properties).map(([k, v]) => [k === key ? name : k, v]));
    if (group.required) group.required = group.required.map(x => x === key ? name : x);
    const at = path.length - 1;
    for (const row of host.querySelectorAll('[data-schema-path]')) {
      const other = JSON.parse(row.dataset.schemaPath);
      if (path.every((k, i) => other[i] === k)) { other[at] = name; row.dataset.schemaPath = JSON.stringify(other); }
    }
    commit();
  }

  /** Adds the fields of a sample that the schema does not have yet. What is there keeps its type and description. */
  function addMissing(schema, sample) {
    let n = 0;
    const merge = (into, from) => {
      for (const [k, v] of Object.entries(from?.properties || {})) {
        into.properties ??= {};
        if (!Object.hasOwn(into.properties, k)) {
          into.properties[k] = v;
          if (from.required?.includes(k)) (into.required ??= []).push(k);
          n++;
        } else if (groupOf(into.properties[k]) && groupOf(v)) merge(groupOf(into.properties[k]), groupOf(v));
      }
    };
    merge(schema, sample);
    return n;
  }

  /** The row a change of the schema belongs to, or the field around it. For the review of AI proposals. */
  function rowFor(root, schemaPath) {
    const path = [];
    for (let i = 0; i < schemaPath.length; i++) {
      if (schemaPath[i] === 'properties' && schemaPath[i + 1] !== undefined) path.push(schemaPath[++i]);
      else if (schemaPath[i] !== 'items') break;
    }
    const rows = [...root.querySelectorAll('[data-schema-path]')];
    for (; path.length; path.pop()) {
      const row = rows.find(r => r.dataset.schemaPath === JSON.stringify(path));
      if (row) return row;
    }
    return null;
  }

  const pathOf = el => JSON.parse(el.closest('[data-schema-path]').dataset.schemaPath);
  host.addEventListener('input', e => {
    if (e.target.dataset.schema !== 'description') return;
    const { node } = find(pathOf(e.target));
    if (e.target.value) node.description = e.target.value; else delete node.description;
    commit();
  });
  host.addEventListener('change', e => {
    const el = e.target, field = el.dataset.schema;
    if (!field || field === 'description') return;
    const path = pathOf(el);
    if (field === 'name') return rename(el, path);
    if (field === 'type') return setType(path, el.value);
    const { group, node, key } = find(path);
    if (field === 'null') {
      const types = typeList(node).filter(x => x !== 'null');
      node.type = el.checked ? [...types, 'null'] : types.length === 1 ? types[0] : types;
    } else {
      const rest = (group.required || []).filter(x => x !== key);
      if (el.checked) rest.push(key);
      if (rest.length) group.required = rest; else delete group.required;
    }
    commit();
  });
  host.addEventListener('keydown', e => {
    if (e.key === 'Enter' && !isImeComposing(e) && e.target.dataset.schema === 'name') { e.preventDefault(); e.target.blur(); }
  });
  host.addEventListener('click', e => {
    const b = e.target.closest('button');
    if (b?.dataset.schemaView) {
      localStorage.setItem(VIEW, b.dataset.schemaView);
      renderInputContractEditor(true);
      host.querySelector(`[data-schema-view="${b.dataset.schemaView}"]`)?.focus();
    } else if (b?.dataset.schema === 'add-root') add([]);
    else if (b?.dataset.schema === 'add') add(pathOf(b));
    else if (b?.dataset.schema === 'remove') remove(pathOf(b));
  });

  return { view, html, switchHtml, addMissing, rowFor, isEditing: () => host.contains(document.activeElement) && !!document.activeElement.dataset.schema };
})();
