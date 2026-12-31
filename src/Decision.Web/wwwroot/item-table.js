/* Yes / no items typed into fields instead of one line with colons: heading, question, what counts as yes and as no.
   Used by Ask in bulk and Home. How pasted text is split into the fields is decided by the server (AskService.ReadItems). */
(() => {
  const PARTS = ['label', 'question', 'whenTrue', 'whenFalse'];
  const has = (item, part) => !!String(item?.[part] || '').trim();
  const blank = item => !PARTS.some(p => has(item, p));

  /** The items in a text or a file: POST body { text } or { file }. from: the field it was pasted into. */
  async function read(body, from = null) {
    return (await api('/api/ask/checklist-file', { method: 'POST', body: JSON.stringify({ ...body, from }) })).items;
  }

  /**
   * rows is the caller's array and is changed in place, so what is typed outlives a redraw.
   * heading: whether the heading field is of use. disabled: () => bool. changed: called after every change.
   */
  function create(host, { rows, heading = true, disabled = () => false, changed = () => {} }) {
    const off = () => disabled() ? 'disabled' : '';
    const rowHtml = (item, i) => `<div class="item-row" data-i="${i}">${PARTS.map(p => `<label class="is-${p}"><span>${esc(t('items.' + p))}</span>
        <textarea rows="1" maxlength="${p === 'label' ? 16 : 500}" data-part="${p}" ${off()} placeholder="${i ? '' : esc(t('items.' + p + 'Example'))}">${esc(item[p] || '')}</textarea></label>`).join('')}
        <button type="button" class="btn btn-ghost btn-sm" data-item-remove ${off()} aria-label="${esc(t('items.remove'))}" title="${esc(t('items.remove'))}">✕</button></div>`;

    /** There is always an empty row at the end to go on with. */
    function render() {
      while (rows.length && blank(rows.at(-1))) rows.pop();
      do rows.push({}); while (rows.length < 3);
      host.innerHTML = `<div class="item-head" aria-hidden="true">${PARTS.map(p => `<span class="is-${p}">${esc(t('items.' + p))}</span>`).join('')}</div>` + rows.map(rowHtml).join('');
      changed();
    }

    const focus = (i, part = 'question') => host.querySelector(`[data-i="${i}"] [data-part=${part}]`)?.focus();

    /** A row that already has a question is never written over. */
    function put(items, at = rows.findLastIndex(i => !blank(i)) + 1, part = null) {
      const standards = part === 'whenTrue' || part === 'whenFalse';
      items.forEach((item, k) => {
        if (!rows[at + k]) rows.push({});
        else if (!standards && has(rows[at + k], 'question')) rows.splice(at + k, 0, {});
        for (const p of PARTS) if (item[p]) rows[at + k][p] = item[p];
      });
      render();
      focus(at, part || 'question');
    }

    const at = el => +el.closest('.item-row').dataset.i;
    host.classList.add('item-table');
    host.addEventListener('input', e => {
      const el = e.target, i = at(el);
      if (/[\r\n]/.test(el.value)) el.value = el.value.replace(/\s*[\r\n]+\s*/g, ' ');
      rows[i][el.dataset.part] = el.value;
      if (i === rows.length - 1 && !blank(rows[i])) {
        rows.push({});
        host.insertAdjacentHTML('beforeend', rowHtml({}, i + 1));
      }
      changed();
    });
    host.addEventListener('keydown', e => {
      if (e.key !== 'Enter' || isImeComposing(e) || e.ctrlKey || e.metaKey || !e.target.matches('textarea')) return;
      e.preventDefault(); // One line per field: Enter goes down, as in a spreadsheet.
      focus(at(e.target) + 1, e.target.dataset.part);
    });
    host.addEventListener('paste', async e => {
      const text = e.clipboardData?.getData('text/plain') || '', part = e.target.dataset.part, i = at(e.target);
      const oneLine = !/[\n\t]/.test(text.trim());
      if (oneLine && !(blank(rows[i]) && ['label', 'question'].includes(part) && /[:：]/.test(text))) return;
      e.preventDefault();
      try {
        const items = await read({ text }, part);
        if (host.isConnected) put(items, i, part);
      } catch (error) { showToast(error.message, true); }
    });
    host.addEventListener('click', e => {
      const button = e.target.closest('[data-item-remove]');
      if (!button) return;
      const i = at(button);
      rows.splice(i, 1);
      render();
      focus(Math.min(i, rows.length - 1));
    });

    const table = {
      render, put, focus,
      heading: on => host.classList.toggle('is-plain', !on),
      /** The rows that can be asked, and whether one is started without its question. */
      asked: () => rows.filter(i => has(i, 'question')).map(i => Object.fromEntries(PARTS.map(p => [p, String(i[p] || '').trim()]))),
      unfinished: () => rows.findIndex(i => !blank(i) && !has(i, 'question')),
      replace: items => { rows.splice(0, rows.length, ...items); render(); },
      enable: () => { for (const el of host.querySelectorAll('textarea, button')) el.disabled = !!disabled(); }
    };
    table.heading(heading);
    render();
    return table;
  }

  window.itemTable = { create, read, blank };
})();
