/* Decision Studio — "What is this?": a picture in three steps on Home, Ask in bulk, From past decisions and AI watch.
   The ? button beside the title (data-explain-view) opens it as a dialog. It never opens by itself.
   Everything in the picture is a made-up example. */
(() => {
  const $ = id => document.getElementById(id);

  /** Lines of cells: "a|b" per line. */
  const lines = key => t(key).split('\n').map(x => x.split('|'));
  const tag = (text, tone = '') => `<span class="ex-tag"${tone ? ` data-tone="${tone}"` : ''}>${esc(text)}</span>`;
  const table = (head, rows) => `<table class="ex-table"><thead><tr>${head.map(h => `<th scope="col">${esc(h)}</th>`).join('')}</tr></thead><tbody>${rows.map(r => `<tr>${r.map(c => `<td>${c}</td>`).join('')}</tr>`).join('')}</tbody></table>`;
  const step = (view, n, picture) => `<li><h3><span aria-hidden="true">${n}</span>${esc(t(`explain.${view}.s${n}`))}</h3><div>${picture}</div></li>`;

  /* Yes and No carry no good or bad colour: which one is welcome depends on the question. */
  function askSteps() {
    const head = t('explain.ask.head').split('|'), unsure = t('explain.ask.unsure');
    const rows = lines('explain.ask.rows');
    const answer = a => tag(a, a === unsure ? 'warn' : '');
    return step('ask', 1, table([head[0]], rows.map(r => [esc(r[0])])))
      + step('ask', 2, `<ul class="ex-asks">${head.slice(1).map((h, i) => `<li>${esc(t('explain.ask.q' + (i + 1)))}</li>`).join('')}</ul>`)
      + step('ask', 3, table(head, rows.map(([text, ...answers]) => [`<span class="ex-cut">${esc(text)}</span>`, ...answers.map(answer)])));
  }

  function learnSteps() {
    const mark = { '=': `<span aria-label="${esc(t('explain.learn.same'))}">✓</span>`, '!': `<span aria-label="${esc(t('explain.learn.differs'))}">✕</span>` };
    return step('learn', 1, table(t('explain.learn.head').split('|'), lines('explain.learn.rows').map(([text, d]) => [esc(text), tag(d)])))
      + step('learn', 2, `<dl class="ex-rules">${lines('explain.learn.rules').map(([d, why]) => `<div><dt>${tag(d)}</dt><dd>${esc(why)}</dd></div>`).join('')}</dl>`)
      + step('learn', 3, table(t('explain.learn.checkHead').split('|'), lines('explain.learn.check').map(([a, b, m]) => [tag(a), tag(b), mark[m]]))
        + `<div class="ex-share"><span>${esc(t('explain.learn.leave'))}</span><span>${esc(t('explain.learn.look'))}</span></div>`);
  }

  function guardSteps() {
    const rows = lines('explain.guard.rows');
    return step('guard', 1, `<ul class="ex-asks ex-mono">${rows.map(r => `<li>${esc(r[0])}</li>`).join('')}</ul>`)
      + step('guard', 2, `<ul class="ex-checks">${lines('explain.guard.checks').map(([x]) => `<li>${esc(x)}</li>`).join('')}</ul>`)
      + step('guard', 3, `<ul class="ex-ends">${rows.map(([, end, why], i) => `<li>${tag(end, ['success', 'warn', 'danger'][i])}<span>${esc(why)}</span></li>`).join('')}</ul>`);
  }

  const STEPS = { home: askSteps, ask: askSteps, learn: learnSteps, guard: guardSteps };

  let current = '';

  function draw() {
    $('explainTitle').textContent = t(`explain.${current}.title`);
    $('explainBody').innerHTML = `<ol class="ex-steps">${STEPS[current]()}</ol>
      <ul class="ex-notes">${t(`explain.${current}.notes`).split('\n').map(x => `<li>${esc(x)}</li>`).join('')}</ul>`;
  }

  document.querySelectorAll('[data-explain-view]').forEach(button => button.addEventListener('click', () => {
    current = button.dataset.explainView;
    draw();
    $('explainModal').classList.remove('hidden');
  }));

  const setLanguageBase = window.setLanguage;
  window.setLanguage = (...args) => { const r = setLanguageBase(...args); if (current) draw(); return r; };
})();
