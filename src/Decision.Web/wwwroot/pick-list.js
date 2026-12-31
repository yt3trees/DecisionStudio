/* A text field that also shows what can go in it: <input data-pick="source">. Click, ↓ or typing opens the list.
   pickSources[source] = { items(input) -> { items, groups, foot, empty, loading }, pick(input, item) }
   An item is { path, group, description, typeText } or an item of the JSON input as collectInputItems builds it.
   Without pick(), the chosen text goes into the field as if it had been typed. */

const PICK_ATTRS = 'role="combobox" aria-autocomplete="list" aria-expanded="false" autocomplete="off" spellcheck="false"';
let pickOpen = null; // { input, items, active, query, top } while a list is open

const pickSources = {
  /** The options of a <datalist>: the browser's own list shows only what matches the text already there. */
  list: {
    items: input => ({ groups: {}, items: [...document.getElementById(input.dataset.pickList)?.options || []].map(o => ({ path: o.value, group: '', description: o.label !== o.value ? o.label : '' })) })
  },
  /** Values seen in the examples. */
  values: {
    items: input => ({ groups: {}, items: JSON.parse(input.dataset.pickValues).map(v => ({ path: v, group: '' })) })
  },
  /** STEP 3 of the profile editor: what a route condition reads. */
  route: {
    items: () => {
      const options = routeInputOptions();
      return { ...options, empty: `${esc(t('routes.pathNone'))}<button type="button" class="btn btn-default btn-sm" onclick="closePickList(); showProfileStep(5)">${esc(t('routes.pathToSchema'))}</button>` };
    },
    pick(input, item) {
      const { route, sub } = input.dataset;
      const cond = routeLeafCondition(Number(route), sub === 'null' ? null : Number(sub));
      cond.input = item.path;
      fitInputComparison(cond, item);
      refreshRouteConditionViews();
      focusAfterPick(document.querySelector(`#routesEditorList [data-pick="route"][data-route="${route}"][data-sub="${sub}"]`), '.form-grid-4', cond);
    }
  }
};

/* ---- The items of a JSON input ---- */

/**
 * Names, types and descriptions come from the schemas, examples from the samples.
 * Returns { items: [{ path, group, types, values, description, sample, samples, declared }], groups: { path: description } }.
 */
function collectInputItems({ schemas = [], samples = [], dotted = false }) {
  const items = new Map();
  const groups = {};
  // A dot in a name cannot be written as a path, except where the names of the top level are matched whole.
  const usable = (key, path) => key && key.trim() === key && (!key.includes('.') || (dotted && !path));

  const walkSchema = (node, path) => {
    for (const [key, child] of Object.entries(node.properties || {})) {
      if (!usable(key, path) || !child || typeof child !== 'object') continue;
      const at = path ? `${path}.${key}` : key;
      const types = [child.type].flat().filter(x => x && x !== 'null');
      if (child.properties && typeof child.properties === 'object') {
        groups[at] ||= child.description || '';
        walkSchema(child, at);
      } else if (!items.has(at) && !(types.length === 1 && types[0] === 'object')) {
        items.set(at, { path: at, group: path, types: types.map(x => x === 'integer' ? 'number' : x),
          values: Array.isArray(child.enum) ? child.enum.filter(x => x != null).map(String) : [], description: child.description || '', declared: true });
      }
    }
  };
  const walkSample = (value, path) => {
    for (const [key, child] of Object.entries(value)) {
      if (!usable(key, path)) continue;
      const at = path ? `${path}.${key}` : key;
      if (child && typeof child === 'object' && !Array.isArray(child)) { walkSample(child, at); continue; }
      if (!items.has(at)) items.set(at, { path: at, group: path, types: [], values: [], description: '', declared: false });
      const item = items.get(at);
      item.seen = true;
      if (child == null) continue;
      if (!item.types.length) item.types = [Array.isArray(child) ? 'array' : typeof child];
      if (item.sample == null || item.sample.length === 0) item.sample = child; // rather one that is not empty
      if (typeof child === 'string' && child.trim() && item.samples !== null) {
        item.samples ||= [];
        if (!item.samples.includes(child)) item.samples.push(child);
        if (child.length > 40 || child.includes('\n') || item.samples.length > 20) item.samples = null; // free text
      }
    }
  };

  for (const schema of schemas) if (schema && typeof schema === 'object') walkSchema(schema, '');
  for (const sample of samples) if (sample && typeof sample === 'object' && !Array.isArray(sample)) walkSample(sample, '');
  // Items of one group stay together, also those only a sample has.
  const all = [...items.values()];
  return { items: [...new Set(all.map(x => x.group))].flatMap(g => all.filter(x => x.group === g)), groups };
}

let routeInputCache = null; // valid for the current task only: rendering asks once per condition

function routeInputOptions() {
  const schema = state.doc?.profile?.inputSchema;
  if (routeInputCache?.doc === state.doc && routeInputCache.schema === schema) return routeInputCache.result;
  const texts = (state.doc?.testSuite?.cases || []).map(tc => tc.contextText);
  const samples = (texts.length ? texts : [inputSampleText()]).map(text => { try { return JSON.parse(text || ''); } catch { return null; } });
  const result = collectInputItems({ schemas: [schema], samples });
  if (schema) for (const item of result.items) if (!item.declared) item.remark = t('routes.pathOnlySample');
  routeInputCache = { doc: state.doc, schema, result };
  queueMicrotask(() => { routeInputCache = null; });
  return result;
}

function inputItemType(item) {
  if (item.typeText != null || !item.types) return item.typeText || '';
  if (item.values.length) return item.values.join(' / ');
  return item.types.map(x => ['boolean', 'number', 'string', 'array'].includes(x) ? t(`routes.pathType.${x}`) : x).join(' / ');
}

function inputItemSample(item) {
  const v = item.sample;
  if (v == null || v === '' || typeof v === 'boolean' || item.values.length) return '';
  const text = Array.isArray(v) ? t('common.count', { n: v.length }) : String(v).replace(/\s+/g, ' ');
  return t('routes.pathSample', { v: text.length > 40 ? text.slice(0, 40) + '…' : text });
}

const findInputItem = (options, path) => options.items.find(x => x.path === String(path || '').trim());

/** What the chosen path holds, under the condition. A path that nothing has is said to be one, unless the list is a guess. */
function inputNoteHtml(options, path, unknownText) {
  const { items, groups } = options;
  const at = String(path || '').trim();
  if (!at || !items.length) return '';
  const item = findInputItem(options, at);
  if (item) return esc([item.description, inputItemType(item), inputItemSample(item)].filter(Boolean).join(' · '));
  const warn = text => `<span class="pick-warn">⚠ ${esc(text)}</span>`;
  if (at in groups || items.some(x => x.path.startsWith(at.replace(/\.$/, '') + '.'))) return warn(t('routes.pathIsGroup'));
  return unknownText && !/\.\d+(\.|$)/.test(at) ? warn(unknownText) : ''; // "lines.0.amount" reads inside a list
}

function routeInputNoteHtml(path) {
  const declared = schemaDeclaresPath(state.doc.profile.inputSchema, String(path || '').trim());
  return inputNoteHtml(routeInputOptions(), path, declared ? '' : t('routes.pathUnknown'));
}

/** The field for the value to compare with: a choice when the item has only so many values. attrs carries the handler. */
function inputValueHtml(item, value, cls, handler, exact = true) {
  const choices = item?.values.length ? item.values : item?.types.length === 1 && item.types[0] === 'boolean' ? ['true', 'false'] : null;
  if (choices && exact) {
    const known = choices.includes(value);
    return `<select class="${cls}" data-compare-value onchange="${handler}">
      ${known ? '' : `<option value="${esc(value)}" selected>${esc(value || '—')}</option>`}${choices.map(v => `<option value="${esc(v)}"${v === value ? ' selected' : ''}>${esc(v)}</option>`).join('')}</select>`;
  }
  const seen = item?.samples?.length ? `data-pick="values" data-pick-values="${esc(JSON.stringify(item.samples))}" ${PICK_ATTRS}` : '';
  return `<input class="${cls}" data-compare-value ${seen} value="${esc(value)}" title="${esc(t('routes.inputValueHint'))}" oninput="${handler}" />`;
}

function routeInputValueHtml(i, subArg, cond) {
  const item = findInputItem(routeInputOptions(), cond.input);
  return inputValueHtml(item, String(cond.stringValue ?? cond.value ?? ''), 'input-sm mono', `updateRouteCustomCond(${i}, 'inputValue', this.value, ${subArg})`, cond.value == null);
}

/** Gives the condition an operator and a value the item can match, unless it already has them. */
function fitInputComparison(cond, item) {
  const has = x => item.types.includes(x);
  const text = cond.stringValue;
  const op = cond.operator || (text != null ? 'eq' : 'gte');
  const set = (operator, value) => {
    delete cond.stringValue;
    delete cond.value;
    Object.assign(cond, { operator }, typeof value === 'number' ? { value } : { stringValue: value });
  };
  const same = text != null && ['eq', 'neq'].includes(op);
  if (item.values.length) {
    if (!(same && item.values.includes(text)) && !(text == null && has('number'))) set('eq', item.values[0]);
  } else if (has('boolean')) {
    if (!(same && ['true', 'false'].includes(text))) set('eq', 'true');
  } else if (has('array') || has('number')) {
    if (text != null) set('gte', 1);
  } else if (has('string')) {
    if (text == null || ['true', 'false'].includes(text)) set('eq', '');
  }
}

/** The first thing a new input condition reads: a check, when there is one. */
function defaultInputItem() {
  const { items } = routeInputOptions();
  return items.find(x => x.types.includes('boolean')) || items[0] || null;
}

/** The form was drawn again. An empty value is the next thing to fill in. */
function focusAfterPick(field, row, cond) {
  (cond.stringValue === '' ? field?.closest(row).querySelector('[data-compare-value]') : field)?.focus({ preventScroll: true });
}

/* ---- The list ---- */

function openPickList(input, query = '') {
  const source = pickSources[input.dataset.pick];
  if (!source) return;
  if (pickOpen?.input !== input) closePickList();
  const { items: all, groups = {}, foot, empty, loading } = source.items(input);
  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  const items = all.filter(x => words.every(w => `${x.path} ${x.description || ''} ${groups[x.group] || ''}`.toLowerCase().includes(w)));
  // Nothing to say beyond what was typed: an address or a name of one's own.
  if (!items.length && !loading && !empty && !groupsShown(all)) { closePickList(); return; }

  let box = document.getElementById('pickList');
  if (!box) {
    box = document.createElement('div');
    box.id = 'pickList';
    box.className = 'pick-list';
    box.setAttribute('role', 'listbox');
    box.addEventListener('mousedown', e => e.preventDefault()); // the field keeps the focus
    box.addEventListener('click', e => {
      const row = e.target.closest('[data-pick-item]');
      if (row) pickItem(Number(row.dataset.pickItem));
    });
    document.body.append(box);
  }
  box.setAttribute('aria-label', input.getAttribute('aria-label') || input.closest('label')?.querySelector('span')?.textContent.trim() || t('routes.inputPath'));
  const current = input.value.trim();
  let html = '';
  let group = '';
  items.forEach((x, i) => {
    if (x.group !== group) {
      if (group) html += '</div>';
      group = x.group;
      if (group) html += `<div role="group" aria-label="${esc(group)}"><div class="pick-group" aria-hidden="true"><b class="mono">${esc(group)}</b>${groups[group] ? ` ${esc(groups[group])}` : ''}</div>`;
    }
    const details = [x.description, x.types ? inputItemSample(x) : ''].filter(Boolean).join(' · ');
    html += `<div class="pick-item" id="pickItem${i}" role="option" data-pick-item="${i}" aria-selected="${x.path === current}">
      <span class="pick-name mono">${esc(x.path)}</span><span class="pick-type">${esc(inputItemType(x))}</span>
      ${details ? `<span class="pick-desc">${esc(details)}</span>` : ''}${x.remark ? `<span class="pick-desc">${esc(x.remark)}</span>` : ''}
    </div>`;
  });
  if (group) html += '</div>';
  if (loading) html = `<div class="pick-empty">${esc(t('routes.pickLoading'))}</div>`;
  else if (!all.length) html = `<div class="pick-empty">${empty}</div>`;
  else if (!items.length) html = `<div class="pick-empty">${esc(t('routes.pathNoMatch'))}</div>`;
  else if (foot) html += `<div class="pick-foot">${esc(foot)}</div>`;
  box.innerHTML = html;

  const at = input.getBoundingClientRect();
  pickOpen = { input, items, active: -1, query, top: at.top };
  input.setAttribute('aria-expanded', 'true');
  input.setAttribute('aria-controls', 'pickList');
  const below = innerHeight - at.bottom - 12;
  const above = at.top - 12;
  const up = below < 220 && above > below;
  const width = Math.min(Math.max(at.width, items.some(x => x.types || x.description) || !items.length ? 460 : 0), innerWidth - 24);
  Object.assign(box.style, {
    width: `${width}px`, maxHeight: `${Math.min(360, up ? above : below)}px`,
    left: `${Math.max(12, Math.min(at.left, innerWidth - width - 12))}px`,
    top: up ? 'auto' : `${at.bottom + 4}px`, bottom: up ? `${innerHeight - at.top + 4}px` : 'auto'
  });
  const selected = items.findIndex(x => x.path === current);
  // Enter takes the first match only where a search is what one types; elsewhere the text itself may be meant.
  setActivePick(selected >= 0 ? selected : words.length && items[0]?.types ? 0 : -1, 'center');
}

/** The items of an input are listed even when nothing matches, to say so. */
const groupsShown = all => all.some(x => x.types);

/** The items arrived: draws the list again if it is still open on this field. */
function refreshPickList(id) {
  if (pickOpen?.input.id === id) openPickList(pickOpen.input, pickOpen.query);
}

function setActivePick(index, block = 'nearest') {
  const { input, items } = pickOpen;
  document.querySelector('#pickList .is-active')?.classList.remove('is-active');
  pickOpen.active = items.length ? index : -1;
  const row = index >= 0 ? document.getElementById(`pickItem${index}`) : null;
  if (!row) { input.removeAttribute('aria-activedescendant'); return; }
  row.classList.add('is-active');
  row.scrollIntoView({ block });
  input.setAttribute('aria-activedescendant', row.id);
}

function closePickList() {
  if (!pickOpen) return;
  const { input } = pickOpen;
  pickOpen = null;
  document.getElementById('pickList')?.remove();
  input.setAttribute('aria-expanded', 'false');
  input.removeAttribute('aria-activedescendant');
  input.removeAttribute('aria-controls');
}

let pickTyping = false; // text set from here must not open the list again

function setPickText(input, text) {
  pickTyping = true;
  try {
    input.value = text;
    input.dispatchEvent(new Event('input', { bubbles: true }));
  } finally { pickTyping = false; }
}

function pickItem(index) {
  const { input, items } = pickOpen;
  const source = pickSources[input.dataset.pick];
  closePickList();
  if (!input.isConnected) return;
  if (source.pick) { source.pick(input, items[index]); return; }
  setPickText(input, items[index].path);
  input.dataset.before = input.value;
  input.dispatchEvent(new Event('change', { bubbles: true }));
}

(() => {
  const fieldOf = e => e.target?.closest?.('input[data-pick]');
  document.addEventListener('click', e => { const input = fieldOf(e); if (input && pickOpen?.input !== input) openPickList(input); });
  document.addEventListener('input', e => { const input = fieldOf(e); if (input && !pickTyping) openPickList(input, input.value); });
  document.addEventListener('focusin', e => { const input = fieldOf(e); if (input) input.dataset.before = input.value; });
  document.addEventListener('focusout', e => { if (e.target === pickOpen?.input) closePickList(); });
  // The click that opened the list may have scrolled the field into view, and says so only now: close when the field moved since.
  document.addEventListener('scroll', () => { if (pickOpen && Math.abs(pickOpen.input.getBoundingClientRect().top - pickOpen.top) > 2) closePickList(); }, true);
  window.addEventListener('resize', closePickList);
  // Capture: Escape and Enter must not also reach the shortcuts and dialogs of the page.
  document.addEventListener('keydown', e => {
    const input = fieldOf(e);
    if (!input || isImeComposing(e) || e.ctrlKey || e.metaKey || e.altKey) return;
    const open = pickOpen?.input === input;
    const take = () => { e.preventDefault(); e.stopPropagation(); };
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      take();
      if (!open) { openPickList(input); return; }
      const n = pickOpen.items.length;
      if (!n) return;
      const at = pickOpen.active;
      setActivePick(e.key === 'ArrowDown' ? (at + 1) % n : (at <= 0 ? n : at) - 1);
    } else if (open && e.key === 'Escape') {
      take();
      closePickList();
      // What was typed may have been a search: back to the text from before.
      if (pickSources[input.dataset.pick].pick && input.dataset.before != null && input.dataset.before !== input.value) setPickText(input, input.dataset.before);
    } else if (open && e.key === 'Enter' && pickOpen.active >= 0) {
      take();
      pickItem(pickOpen.active);
    }
  }, true);
})();
