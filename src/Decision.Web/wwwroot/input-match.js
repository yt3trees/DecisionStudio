/* Decision Studio — does what reaches a profile have the shape its STEP 5 declares? The server compares them when it
   prepares the records (inputProblems); this shows the answer where the two are connected, and beside the results. */
window.inputMatch = (() => {
  const K = () => window.kitPipeline;
  const ps = () => K().state;
  const plain = () => window.plainWords;
  const isSchema = s => !!s && typeof s === 'object' && !!s.properties && Object.keys(s.properties).length > 0;
  /** "lines[2].amount" -> "lines[].amount": one row stands for every item. */
  const general = path => String(path).replace(/\[\d+\]/g, '[]');

  const targets = p => (p.branches?.length ? p.branches.map((b, i) => ({ index: i, id: b.id || `branch-${i + 1}`, profileKey: b.enabled === false ? '' : b.profileKey, label: b.label || b.id || `#${i + 1}`, template: b.contextTemplate || p.preprocess?.contextTemplate }))
    : [{ index: null, id: null, profileKey: p.profileKey, label: '', template: p.preprocess?.contextTemplate }]);

  /* What the comparison depends on. While it is the same, an earlier answer still holds. */
  function signature() {
    const p = ps().pipeline;
    return JSON.stringify([K().previewFingerprint(), p.profileKey, (p.branches || []).map(b => [b.id, b.enabled, b.condition, b.profileKey, b.contextKind, b.contextTemplate]),
      targets(p).map(x => { const f = K().getProfileByKey(x.profileKey); return f && [f.contextKind, f.inputSchema]; })]);
  }

  /** Keeps the records of a preview or a run for as long as nothing that shaped them changes. */
  function remember(records, sig) {
    ps().inputCheck = sig && records?.length ? { sig, records } : null;
  }

  const problemsOf = r => r.inputProblems || r.execution?.inputProblems || [];

  /** How one connection stands: free (takes text), undeclared, unchecked, stale, empty (nothing reached it), ok or bad. */
  function check(target) {
    const profile = K().getProfileByKey(target.profileKey);
    if (!profile) return null;
    const out = { profile, records: [], byPath: new Map() };
    if (profile.contextKind !== 'json') return { ...out, state: 'free' };
    if (!isSchema(profile.inputSchema)) return { ...out, state: 'undeclared' };
    const kept = ps().inputCheck;
    if (!kept) return { ...out, state: 'unchecked' };
    if (kept.sig !== signature()) return { ...out, state: 'stale' };
    out.records = kept.records.filter(r => target.id == null || plain().same(r.branchId, target.id));
    if (!out.records.length) return { ...out, state: 'empty' };
    for (const r of out.records) {
      for (const x of problemsOf(r)) {
        const at = general(x.path), had = out.byPath.get(at);
        if (!had) out.byPath.set(at, { ...x, at, record: r, ids: new Set([r.recordId]) });
        else had.ids.add(r.recordId);
      }
    }
    return { ...out, state: out.byPath.size ? 'bad' : 'ok' };
  }

  const targetAt = index => targets(ps().pipeline)[index ?? 0];
  const typeName = x => t(`step5.type.${x === 'null' ? 'null' : x}`);
  const typeNames = list => (list || []).filter((x, i, all) => x !== 'null' || all.length === 1).map(typeName).join(' / ');

  /** What is wrong with one field, without its name. */
  function told(x) {
    if (x.code === 'missing') return t('match.missing');
    if (x.code === 'type') return t('match.type', { want: typeNames(x.expected), got: typeName(x.actual) });
    if (x.code === 'enum') return t('match.enum', { list: (x.expected || []).join(', ') });
    return t(x.code === 'extra' ? 'match.extra' : 'match.notJson');
  }

  function nameAt(schema, path) {
    let at = schema;
    for (const seg of general(path).split('.')) {
      at = at?.properties?.[seg.replace(/(\[\])+$/, '')];
      if (seg.endsWith('[]')) at = at?.items;
    }
    return plain().lead(at?.description);
  }

  /** A whole sentence: "Over the limit (checks.overLimit): did not arrive". */
  function sentence(x, schema) {
    if (x.path === '$' || x.code === 'not_json') return told(x);
    const name = nameAt(schema, x.path);
    return t('match.line', { name: name ? `${name} (${x.path})` : x.path, what: told(x) });
  }

  /* ---------- Edit: the connection itself ---------- */

  /** The mark on the node of the diagram. Nothing for a profile that takes text or declares nothing. */
  function tag(index) {
    const c = check(targetAt(index));
    if (!c || c.state === 'free' || c.state === 'undeclared') return '';
    const [cls, text, hint] = c.state === 'ok' ? ['is-match', t('match.tagOk'), t('match.ok', { n: c.records.length })]
      : c.state === 'bad' ? ['is-confirm', t('match.tagBad', { n: c.byPath.size }), t('match.bad', { n: c.byPath.size })]
      : ['', t('match.tagUnknown'), t('match.' + c.state)];
    return `<span class="pc-tag ${cls}" data-match="${c.state}" title="${esc(hint)}">${esc(text)}</span>`;
  }

  /** Warnings for the check before a run. */
  function issues() {
    return targets(ps().pipeline).map(x => ({ x, c: check(x) })).filter(({ c }) => c?.state === 'bad').map(({ x, c }) => ({
      text: t('match.issue', { name: x.label || c.profile.name, n: c.byPath.size }),
      node: x.index == null ? { kind: 'step', step: 'decision' } : { kind: 'branch', path: `b${x.index}` }
    }));
  }

  function rowsOf(schema, path = '', depth = 0) {
    return Object.entries(schema.properties || {}).flatMap(([k, n]) => {
      const at = path ? `${path}.${k}` : k, item = isSchema(n.items) ? n.items : null;
      return [{ at, key: k, node: n, depth, group: isSchema(n) || !!item }, ...rowsOf(item || n, item ? at + '[]' : at, depth + 1)];
    });
  }

  function valueAt(data, path) {
    return path.split('.').reduce((v, seg) => {
      const list = seg.endsWith('[]'), x = v && typeof v === 'object' ? v[list ? seg.slice(0, -2) : seg] : undefined;
      return list ? x?.[0] : x;
    }, data);
  }

  const parsed = r => { try { return JSON.parse(r.contextText); } catch { return null; } };
  const shown = v => v === null ? t('pipe.detailUnknown') : v === '' || Array.isArray(v) && !v.length ? t('pipe.detailEmpty') : plain().plainValue(v);

  function panel(index) {
    const target = targetAt(index), c = check(target);
    if (!c) return '';
    const p = ps().pipeline, head = `<span class="pipe-branch-section-title">${esc(t('match.title'))}</span>`;
    const note = (text, cls = '') => `<p class="match-note ${cls}">${esc(text)}</p>`;
    if (c.state === 'free' || c.state === 'undeclared') return head + note(t('match.' + c.state));
    const known = c.state === 'ok' || c.state === 'bad';
    // A record with a problem says more than the first one.
    const sample = c.records.find(r => problemsOf(r).length) || c.records[0], data = sample && parsed(sample);
    const rows = rowsOf(c.profile.inputSchema), listed = new Set(rows.map(r => r.at));
    const other = [...c.byPath.values()].filter(x => !listed.has(x.at));
    const mark = r => {
      const x = c.byPath.get(r.at);
      if (x) return `<b class="is-bad">⚠ ${esc(told(x))}</b>${c.records.length > 1 ? `<small>${esc(t('match.count', { n: x.ids.size, all: c.records.length }))}</small>` : ''}`;
      if (r.group) return '';
      const from = c.byPath.get(r.at)?.record || sample, v = data && valueAt(from === sample ? data : parsed(from), r.at);
      if (v !== undefined) return '<b class="is-ok">✓</b>';
      // Inside a group or a list that did not arrive there is nothing to say again.
      return data && valueAt(data, r.at.replace(/(\[\])?\.[^.]*$/, '')) ? `<small>${esc(t('match.optional'))}</small>` : '';
    };
    return `${head}
      ${note(c.state === 'ok' ? '✓ ' + t('match.ok', { n: c.records.length }) : c.state === 'bad' ? '⚠ ' + t('match.bad', { n: c.byPath.size }) : t('match.' + c.state), c.state === 'ok' ? 'is-ok' : c.state === 'bad' ? 'is-bad' : '')}
      ${known ? '' : `<button type="button" class="btn btn-default btn-sm" onclick="runPipelinePreprocessOnly()">${esc(t('match.run'))}</button>`}
      ${other.length ? `<ul class="match-other">${other.map(x => `<li>${esc(sentence(x, c.profile.inputSchema))}</li>`).join('')}</ul>` : ''}
      <table class="match-table"><thead><tr><th>${esc(t('match.colField'))}</th><th>${esc(sample ? t('match.colValue', { name: sample.source || sample.recordId }) : t('match.colValueNone'))}</th><th>${esc(t('match.colState'))}</th></tr></thead><tbody>
      ${rows.map(r => {
        const x = c.byPath.get(r.at), own = x && x.record !== sample ? parsed(x.record) : data;
        const v = r.group || !own ? undefined : valueAt(own, r.at);
        return `<tr class="${r.group ? 'is-group' : ''}${x ? ' is-bad' : ''}" data-match-path="${esc(r.at)}"><td style="padding-left:${6 + r.depth * 14}px">${r.node.description ? `<span title="${esc(r.node.description)}">${esc(plain().lead(r.node.description))}</span><small class="mono" title="${esc(r.at)}">${esc(r.key)}</small>` : `<span class="mono" title="${esc(r.at)}">${esc(r.key)}</span>`}</td>
          <td>${v === undefined ? '' : `<span title="${esc(shown(v).slice(0, 400))}">${esc(shown(v).slice(0, 80))}</span>`}</td><td>${known ? mark(r) : ''}</td></tr>`;
      }).join('')}</tbody></table>
      <p class="match-note">${esc(t(p.preprocess?.enabled || p.input?.sourceType === 'script' ? 'match.madeByScript' : 'match.madeByTemplate'))}
        <button type="button" class="home-link" onclick="selectPipelineNode('step', 'preprocess')">${esc(t('match.openPre'))}</button>
        <button type="button" class="home-link" onclick="openPipelineProfile('${jsAttr(esc(target.profileKey))}')">${esc(t('match.openProfile'))}</button></p>`;
  }

  /** Fills the places in the editor that hold a comparison. */
  function refresh() {
    document.querySelectorAll('[data-input-match]').forEach(el => {
      const html = panel(el.dataset.inputMatch === '' ? null : Number(el.dataset.inputMatch));
      if (el.matchHtml !== html) el.innerHTML = el.matchHtml = html;
      el.classList.toggle('hidden', !html);
    });
  }

  /* ---------- Results ---------- */

  const badIn = run => (run?.records || []).filter(r => r.execution && problemsOf(r).length);

  /** One sentence over the results, or ''. */
  function runText(run) {
    const bad = badIn(run);
    if (!bad.length) return '';
    const first = bad[0], schema = K().getProfileByKey(first.execution.profileKey || first.profileKey)?.inputSchema;
    const kinds = new Set(bad.flatMap(r => problemsOf(r).map(x => general(x.path) + x.code)));
    return t('match.run' + (kinds.size > 1 ? 'More' : 'One'), { n: bad.length, first: sentence(problemsOf(first)[0], schema), more: kinds.size - 1 });
  }

  /** The node to repair, for a record that did not fit. */
  function openFix() {
    const bad = badIn(ps().runResult)[0];
    const at = (ps().pipeline.branches || []).findIndex((b, i) => plain().same(b.id || `branch-${i + 1}`, bad?.branchId));
    if (at >= 0) selectPipelineNode('branch', `b${at}`); else selectPipelineNode('step', 'decision');
  }

  function banner() {
    const el = document.getElementById('pipeResultsMatchBanner'), text = runText(ps().runResult);
    el.classList.toggle('hidden', !text);
    el.innerHTML = text ? `<span class="pipe-pending-banner-msg" title="${esc(text)}">⚠ ${esc(text)}</span><span class="panel-head-actions"><button type="button" class="btn btn-default btn-xs" onclick="inputMatch.openFix()">${esc(t('match.openFix'))}</button></span>` : '';
  }

  /** What did not fit in one judged record, as a list, or ''. */
  function recordHtml(ex, schema) {
    const list = ex?.inputProblems || [];
    return list.length ? `<div class="match-record"><b>⚠ ${esc(t('match.record'))}</b><ul>${list.slice(0, 8).map(x => `<li>${esc(sentence(x, schema))}</li>`).join('')}${list.length > 8 ? `<li>${esc(t('match.andMore', { n: list.length - 8 }))}</li>` : ''}</ul></div>` : '';
  }

  /** For the AI chat: how each connection of the open pipeline stands. */
  function context() {
    return targets(ps().pipeline).map(x => ({ x, c: check(x) })).filter(({ c }) => c).map(({ x, c }) =>
      `${x.id == null ? 'decision' : `branch ${x.id}`} -> ${x.profileKey}: ` + ({ free: 'takes text, nothing to compare', undeclared: 'no inputSchema', unchecked: 'not checked yet', stale: 'changed since the last check',
        empty: 'no record reached it', ok: `matches (${c.records.length} records)`,
        bad: 'does NOT match: ' + [...c.byPath.values()].slice(0, 12).map(p => `${p.at} ${p.code}${p.expected ? ` (expected ${p.expected.join('|')}, got ${p.actual})` : ''}`).join('; ') })[c.state]).join('\n');
  }

  return { signature, remember, tag, issues, refresh, banner, runText, openFix, recordHtml, context, problemsOf };
})();
