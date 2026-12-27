/* The table of items against questions, as Ask in bulk and the Use side of a saved flow both show it:
   the sign of one answer, what the signs mean, and the arrow keys. Its look is in ask.css. */
(() => {
  /** What one cell says: a sign, never colour alone. a: { kind, probability, value, unsure }, or nothing when there is no answer. */
  function sign(a) {
    if (!a || a.kind === 'refused') return a?.unsettled ? { cls: 'unsure', sign: '？', word: t('ask.grid.unsure') } : { cls: 'failed', sign: '－', word: t('ask.grid.noAnswer') };
    if (a.kind === 'boolean') {
      if (a.unsure) return { cls: 'unsure', sign: '？', word: t('ask.grid.unsure') };
      return a.probability >= 0.5 ? { cls: 'yes', sign: '○', word: t('ask.yes') } : { cls: 'no', sign: '×', word: t('ask.no') };
    }
    return a.unsure ? { cls: 'unsure', sign: '？ ' + a.value, word: t('ask.grid.unsureValue', { v: a.value }) } : { cls: 'value', sign: a.value, word: a.value };
  }

  const legend = () => `<p class="ask-legend"><span><b class="ask-sign is-yes">○</b> ${esc(t('ask.yes'))}</span><span><b class="ask-sign is-no">×</b> ${esc(t('ask.no'))}</span><span><b class="ask-sign is-unsure">？</b> ${esc(t('ask.grid.unsure'))}</span><span><b class="ask-sign is-failed">－</b> ${esc(t('ask.grid.noAnswer'))}</span></p>`;

  /** The numbers under a row's name. */
  const counts = c => [c.no ? '× ' + c.no : '', c.unsure ? '？ ' + c.unsure : ''].filter(Boolean).join('  ');

  /** Moves the focus from one cell to the next. Returns whether the key was one of these. */
  function move(button, key) {
    const step = { ArrowUp: [-1, 0], ArrowDown: [1, 0], ArrowLeft: [0, -1], ArrowRight: [0, 1], Home: [0, -Infinity], End: [0, Infinity] }[key];
    if (!step) return false;
    const rows = [...button.closest('tbody').querySelectorAll('tr')];
    const cells = tr => [...tr.querySelectorAll('.ask-cell')];
    const tr = button.closest('tr');
    const y = Math.max(0, Math.min(rows.length - 1, rows.indexOf(tr) + step[0]));
    const x = Math.max(0, Math.min(cells(tr).length - 1, cells(tr).indexOf(button) + step[1]));
    cells(rows[y])[x]?.focus();
    return true;
  }

  /** The heading of a column: the short name, or the start of the question. */
  const heading = (label, question) => label || (question.length > 14 ? question.slice(0, 13) + '…' : question);

  window.answerTable = { sign, legend, counts, move, heading };
})();
