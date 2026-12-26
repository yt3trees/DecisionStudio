/* Decision Studio — "What is this?": a picture in three steps on Home, Ask in bulk, From past decisions and AI watch.
   Shown by itself on an empty screen until the user closes it once; the ? button in the header shows it again.
   Everything in the picture is a made-up example. */
(() => {
  const $ = id => document.getElementById(id);
  const KEY = 'ds.explained';
  const shown = {}; // view -> { atStart, forced: true | false | undefined, html }

  const closedOnce = () => { try { return JSON.parse(localStorage.getItem(KEY)) || {}; } catch { return {}; } };
  const remember = view => { try { localStorage.setItem(KEY, JSON.stringify({ ...closedOnce(), [view]: true })); } catch { /* not kept */ } };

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

  function draw(view) {
    const box = $(view + 'Explain'), button = $(view + 'ExplainBtn'), s = shown[view];
    if (!box || !button || !s) return;
    const open = s.forced ?? (s.atStart && !closedOnce()[view]);
    box.classList.toggle('hidden', !open);
    button.setAttribute('aria-expanded', String(open));
    const html = open ? `<div class="ex-head"><h2 id="${view}ExplainHead">${esc(t(`explain.${view}.title`))}</h2>
        <button type="button" class="btn btn-ghost btn-sm" data-explain="close">${esc(t('explain.close'))}</button></div>
      <ol class="ex-steps">${STEPS[view]()}</ol>
      <ul class="ex-notes">${t(`explain.${view}.notes`).split('\n').map(x => `<li>${esc(x)}</li>`).join('')}</ul>` : '';
    if (html !== s.html) { s.html = html; box.innerHTML = html; } // Screens redraw often; keep the focus.
  }

  /** Each screen calls this when it draws. atStart: nothing is open on it yet. */
  function sync(view, atStart) {
    const s = shown[view] ||= { atStart, html: '' };
    if (s.atStart && !atStart) s.forced = undefined; // Work has begun: out of the way.
    s.atStart = atStart;
    draw(view);
  }

  function set(view, open) {
    const s = shown[view] ||= { atStart: false, html: '' };
    s.forced = open;
    if (!open) remember(view);
    draw(view);
    if (open) $(view + 'Explain').scrollIntoView({ block: 'nearest' });
  }

  for (const view of Object.keys(STEPS)) {
    $(view + 'ExplainBtn').addEventListener('click', () => set(view, $(view + 'Explain').classList.contains('hidden')));
    $(view + 'Explain').addEventListener('click', e => {
      if (!e.target.closest('[data-explain=close]')) return;
      set(view, false);
      $(view + 'ExplainBtn').focus();
    });
  }

  const setLanguageBase = window.setLanguage;
  window.setLanguage = (...args) => { const r = setLanguageBase(...args); Object.keys(shown).forEach(draw); return r; };
  window.explainBox = { sync };
})();
